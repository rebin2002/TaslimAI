using Microsoft.EntityFrameworkCore;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Generation;

/// <summary>
/// Settles provider spend that was unresolved when a successful job was published.
/// This service never infers cost or account identity: it requires the durable account
/// scope and delegates all evidence authentication and correlation to the configured
/// provider receipt verifier.
/// </summary>
public sealed class ProviderSpendPendingSettlementService(
    TaslimDbContext db,
    IGenerationBudgetService budget,
    IGenerationJobUsageService usage,
    ILogger<ProviderSpendPendingSettlementService> logger)
{
    private const int BatchSize = 20;

    public async Task<int> ReconcileSuccessfulPendingAsync(CancellationToken cancellationToken = default)
    {
        var candidates = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.Status == GenerationProviderAttemptStatus.SpendPending
                && attempt.ProviderAccountKey != null
                && attempt.GenerationJob.Status == GenerationJobStatus.Succeeded
                && attempt.GenerationJob.ConcurrencyToken == attempt.JobConcurrencyToken)
            .OrderBy(attempt => attempt.StartedAt)
            .ThenBy(attempt => attempt.Id)
            .Take(BatchSize)
            .Select(attempt => new PendingSettlementCandidate(
                attempt.Id,
                attempt.GenerationJobId,
                attempt.JobConcurrencyToken))
            .ToListAsync(cancellationToken);

        var settledCount = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var job = await db.GenerationJobs.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == candidate.GenerationJobId
                        && item.Status == GenerationJobStatus.Succeeded
                        && item.ConcurrencyToken == candidate.JobConcurrencyToken,
                        cancellationToken);
                var observedAttempt = await db.GenerationProviderAttempts.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == candidate.AttemptId
                        && item.GenerationJobId == candidate.GenerationJobId
                        && item.JobConcurrencyToken == candidate.JobConcurrencyToken
                        && item.Status == GenerationProviderAttemptStatus.SpendPending
                        && item.ProviderAccountKey != null,
                        cancellationToken);
                if (job is null || observedAttempt is null) continue;

                var receipt = await budget.VerifyProviderSpendReceiptAsync(
                    job,
                    observedAttempt,
                    CreateUntrustedAdapterHint(observedAttempt),
                    cancellationToken);
                if (receipt is null) continue;

                // Recheck and serialize on the durable parent job before receipt and usage
                // updates. Concurrent workers may perform readback together, but only the
                // worker that still sees a pending attempt and reservation commits settlement.
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var fenced = await db.GenerationJobs
                    .Where(item => item.Id == candidate.GenerationJobId
                        && item.Status == GenerationJobStatus.Succeeded
                        && item.ConcurrencyToken == candidate.JobConcurrencyToken)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.ConcurrencyToken, item => item.ConcurrencyToken), cancellationToken);
                if (fenced == 0)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    continue;
                }

                var attempt = await db.GenerationProviderAttempts
                    .SingleOrDefaultAsync(item => item.Id == candidate.AttemptId
                        && item.GenerationJobId == candidate.GenerationJobId
                        && item.JobConcurrencyToken == candidate.JobConcurrencyToken
                        && item.Status == GenerationProviderAttemptStatus.SpendPending
                        && item.ProviderAccountKey != null,
                        cancellationToken);
                var usageTransaction = await db.UsageTransactions
                    .SingleOrDefaultAsync(item => item.GenerationJobId == candidate.GenerationJobId
                        && item.WorkspaceId == job.WorkspaceId
                        && item.UserId == job.CreatedByUserId
                        && item.ProjectId == job.ProjectId
                        && item.RequestId == $"generation:{candidate.GenerationJobId:N}"
                        && item.Feature == GenerationJobUsageFeatureMapper.ForJobType(job.JobType)
                        && item.Status == UsageTransactionStatus.Pending
                        && item.Currency == UsageCurrencies.Usd
                        && item.ChargedUnit == UsageChargeUnit.Usd
                        && item.EstimatedProviderCostUsd.HasValue
                        && item.EstimatedProviderCostUsd.Value >= 0m
                        && !item.ProviderCostKnown
                        && item.ProviderCostUsd == 0m
                        && item.ChargedAmount == 0m
                        && item.ReversedAmount == 0m
                        && !item.IsBillable,
                        cancellationToken);
                if (attempt is null || usageTransaction is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    continue;
                }

                var finalized = await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                    attempt,
                    receipt,
                    GenerationProviderAttemptStatus.Succeeded,
                    cancellationToken: cancellationToken);
                if (!finalized)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    continue;
                }

                var verifiedUsage = ProviderSpendReceiptValidation.WithVerifiedCost(null, attempt, receipt);
                await usage.CompleteAsync(usageTransaction, verifiedUsage, hasBillableAsset: true, cancellationToken: cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                settledCount++;
                logger.LogInformation(
                    "Late provider spend receipt settled for a successful generation. JobId={JobId}; AttemptId={AttemptId}; Provider={Provider}",
                    candidate.GenerationJobId,
                    candidate.AttemptId,
                    attempt.Provider);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception,
                    "Late provider spend settlement failed closed; the reservation remains held. JobId={JobId}; AttemptId={AttemptId}",
                    candidate.GenerationJobId,
                    candidate.AttemptId);
            }
        }

        return settledCount;
    }

    private static AiUsageMetadata? CreateUntrustedAdapterHint(GenerationProviderAttempt attempt)
    {
        if (string.IsNullOrWhiteSpace(attempt.SafeMetadataJson)) return null;
        return new AiUsageMetadata(
            attempt.Provider,
            attempt.Model ?? "unknown",
            null,
            null,
            null,
            null,
            null,
            (int)Math.Clamp(attempt.LatencyMs ?? 0L, 0L, int.MaxValue),
            "late_reconciliation_hint",
            false,
            PricingVersion: attempt.PricingVersion,
            PricingSnapshotJson: attempt.PricingSnapshotJson,
            Currency: attempt.Currency,
            CostBasis: UsageCostBasis.Unknown,
            SafeMetadataJson: attempt.SafeMetadataJson);
    }

    private sealed record PendingSettlementCandidate(Guid AttemptId, Guid GenerationJobId, Guid JobConcurrencyToken);
}
