using Microsoft.EntityFrameworkCore;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Generation;

/// <summary>
/// Settles provider spend that was unresolved when a successful job was published.
/// This service never infers cost or account identity: it requires a durable per-attempt
/// account scope and delegates evidence authentication and correlation to the configured
/// provider receipt verifier. The reservation is completed only after every possibly
/// dispatched or contradictory attempt for the successful job has a persisted authenticated receipt;
/// a canonical durable clean-nondispatch proof excludes that attempt from the receipt requirement.
/// </summary>
public sealed class ProviderSpendPendingSettlementService(
    TaslimDbContext db,
    IGenerationBudgetService budget,
    IGenerationJobUsageService usage,
    ILogger<ProviderSpendPendingSettlementService> logger)
{
    private const int BatchSize = 20;
    private const decimal MaximumStoredUsd = 9_999_999_999.99999999m;

    public async Task<int> ReconcileSuccessfulPendingAsync(CancellationToken cancellationToken = default)
    {
        // A durable check timestamp rotates unknown rows behind rows not yet examined. Since
        // the reconciler is scoped and recreated for each worker recovery sweep, fairness must
        // live on the attempt row rather than in process-local state.
        var candidateAttempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression)
            .Where(attempt => attempt.ProviderAccountKey != null
                && (attempt.Status == GenerationProviderAttemptStatus.SpendPending
                    || attempt.Status == GenerationProviderAttemptStatus.Started
                    || attempt.Status == GenerationProviderAttemptStatus.NotDispatched
                    || !attempt.ProviderSpendReceiptVerified)
                && attempt.GenerationJob.Status == GenerationJobStatus.Succeeded)
            .OrderBy(attempt => attempt.ProviderSpendReceiptLastCheckedAt)
            .ThenBy(attempt => attempt.StartedAt)
            .ThenBy(attempt => attempt.Id)
            .Take(BatchSize)
            .Select(attempt => new PendingSettlementCandidate(attempt.Id, attempt.GenerationJobId))
            .ToListAsync(cancellationToken);

        var settledCount = 0;
        foreach (var jobCandidates in candidateAttempts.GroupBy(item => item.GenerationJobId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = jobCandidates.First();
            var attemptIds = jobCandidates.Select(item => item.AttemptId).ToArray();

            try
            {
                var job = await db.GenerationJobs.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == candidate.GenerationJobId
                        && item.Status == GenerationJobStatus.Succeeded,
                        cancellationToken);
                if (job is null) continue;

                // Verify only the attempts selected by the fair, bounded sweep. Settlement
                // below still requires proof for every possibly dispatched attempt on the job.
                var observedAttempts = await db.GenerationProviderAttempts.AsNoTracking()
                    .Where(item => item.GenerationJobId == candidate.GenerationJobId
                        && attemptIds.Contains(item.Id))
                    .Where(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression)
                    .OrderBy(item => item.AttemptNumber)
                    .ThenBy(item => item.Id)
                    .ToListAsync(cancellationToken);
                var receiptsByAttemptId = new Dictionary<Guid, VerifiedProviderSpendReceipt>();
                foreach (var observedAttempt in observedAttempts)
                {
                    if (ProviderSpendReceiptValidation.IsPersistedAndValid(observedAttempt)) continue;

                    // A contradictory NotDispatched status cannot be authenticated as spend by
                    // the normal dispatch verifier; keep it unknown and hold the reservation.
                    if (observedAttempt.Status == GenerationProviderAttemptStatus.NotDispatched)
                    {
                        await MarkReceiptCheckAsync(observedAttempt, cancellationToken);
                        continue;
                    }

                    // A missing durable account scope is not inferable from provider metadata.
                    // Rotate the row for fairness, but do not call a verifier without scope.
                    if (string.IsNullOrWhiteSpace(observedAttempt.ProviderAccountKey))
                    {
                        await MarkReceiptCheckAsync(observedAttempt, cancellationToken);
                        continue;
                    }
                    var receipt = await budget.VerifyProviderSpendReceiptAsync(
                        job,
                        observedAttempt,
                        CreateUntrustedAdapterHint(observedAttempt),
                        cancellationToken);
                    await MarkReceiptCheckAsync(observedAttempt, cancellationToken);
                    if (receipt is not null && ProviderSpendReceiptValidation.Matches(observedAttempt, receipt))
                        receiptsByAttemptId[observedAttempt.Id] = receipt;
                }

                // Serialize attempt proof persistence and the single usage-ledger completion on
                // the durable successful parent job. Verification happens outside the lock; all
                // receipts are re-correlated to their fresh durable attempt before finalization.
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var fenced = await db.GenerationJobs
                    .Where(item => item.Id == candidate.GenerationJobId
                        && item.Status == GenerationJobStatus.Succeeded
                        && item.ConcurrencyToken == job.ConcurrencyToken)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.ConcurrencyToken, item => item.ConcurrencyToken), cancellationToken);
                if (fenced == 0)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    continue;
                }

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
                if (usageTransaction is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    continue;
                }

                var currentAttempts = await db.GenerationProviderAttempts.AsNoTracking()
                    .Where(item => item.GenerationJobId == candidate.GenerationJobId)
                    .Where(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression)
                    .OrderBy(item => item.AttemptNumber)
                    .ThenBy(item => item.Id)
                    .ToListAsync(cancellationToken);
                foreach (var attempt in currentAttempts)
                {
                    if (ProviderSpendReceiptValidation.IsPersistedAndValid(attempt)
                        || !receiptsByAttemptId.TryGetValue(attempt.Id, out var receipt))
                        continue;

                    // A receipt remains attached to its original attempt. A verified receipt for
                    // one provider/account/execution can never stand in for another attempt.
                    await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                        attempt,
                        receipt,
                        GenerationProviderAttemptStatus.Succeeded,
                        cancellationToken: cancellationToken);
                }

                var settledAttempts = await db.GenerationProviderAttempts.AsNoTracking()
                    .Where(item => item.GenerationJobId == candidate.GenerationJobId)
                    .Where(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression)
                    .OrderBy(item => item.AttemptNumber)
                    .ThenBy(item => item.Id)
                    .ToListAsync(cancellationToken);
                if (settledAttempts.Count == 0
                    || settledAttempts.Any(item => !ProviderSpendReceiptValidation.IsPersistedAndValid(item)))
                {
                    // Preserve any individually verified receipts while keeping the complete
                    // customer reservation pending until every attempt without clean-nondispatch proof is proven.
                    await transaction.CommitAsync(cancellationToken);
                    continue;
                }

                decimal totalFinalCostUsd = 0m;
                var totalFitsStorage = true;
                foreach (var attempt in settledAttempts)
                {
                    if (attempt.ActualProviderCostUsd is not { } attemptCostUsd)
                    {
                        totalFitsStorage = false;
                        break;
                    }
                    try
                    {
                        totalFinalCostUsd = checked(totalFinalCostUsd + attemptCostUsd);
                    }
                    catch (OverflowException)
                    {
                        totalFitsStorage = false;
                        break;
                    }
                    if (totalFinalCostUsd > MaximumStoredUsd)
                    {
                        totalFitsStorage = false;
                        break;
                    }
                }
                if (!totalFitsStorage)
                {
                    logger.LogWarning(
                        "Verified provider receipts exceed the supported aggregate USD range; the customer reservation remains held. JobId={JobId}",
                        candidate.GenerationJobId);
                    await transaction.CommitAsync(cancellationToken);
                    continue;
                }

                var representative = settledAttempts.FirstOrDefault(item =>
                    item.ProviderSpendReceiptKind == ProviderSpendReceiptKind.FinalCost.ToString())
                    ?? settledAttempts[0];
                var representativeReceipt = CreatePersistedReceipt(representative);
                var verifiedUsage = ProviderSpendReceiptValidation.WithVerifiedCost(
                    null,
                    representative,
                    representativeReceipt,
                    totalFinalCostUsd);
                await usage.CompleteAsync(usageTransaction, verifiedUsage, hasBillableAsset: true, cancellationToken: cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                settledCount++;
                logger.LogInformation(
                    "Late provider spend receipts settled for a successful generation. JobId={JobId}; AttemptCount={AttemptCount}; ProviderCostUsd={ProviderCostUsd}",
                    candidate.GenerationJobId,
                    settledAttempts.Count,
                    totalFinalCostUsd);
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

    private async Task MarkReceiptCheckAsync(GenerationProviderAttempt attempt, CancellationToken cancellationToken)
    {
        var checkedAt = DateTime.UtcNow;
        await db.GenerationProviderAttempts
            .Where(item => item.Id == attempt.Id
                && item.JobConcurrencyToken == attempt.JobConcurrencyToken
                && item.Status == attempt.Status)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ProviderSpendReceiptLastCheckedAt, checkedAt), cancellationToken);
    }

    private static VerifiedProviderSpendReceipt CreatePersistedReceipt(GenerationProviderAttempt attempt) => new(
        attempt.GenerationJobId,
        attempt.Id,
        attempt.JobConcurrencyToken,
        attempt.Provider,
        attempt.ProviderAccountKey!,
        attempt.ProviderExecutionId,
        attempt.ProviderSpendReceiptId!,
        attempt.ProviderSpendReceiptCurrency!,
        Enum.Parse<ProviderSpendReceiptKind>(attempt.ProviderSpendReceiptKind!, ignoreCase: false),
        attempt.ActualProviderCostUsd!.Value,
        attempt.ProviderSpendReceiptDigest!,
        Enum.Parse<ProviderSpendReceiptSource>(attempt.ProviderSpendReceiptSource!, ignoreCase: false));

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

    private sealed record PendingSettlementCandidate(Guid AttemptId, Guid GenerationJobId);
}
