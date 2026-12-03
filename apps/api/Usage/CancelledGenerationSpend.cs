using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

internal sealed record CancelledGenerationSpendExposure(decimal KnownCostUsd, bool Unknown);

internal static class CancelledGenerationSpend
{
    // A cancelled reservation is outside the normal pending/completed/failed aggregation. Rebuild
    // its possible provider exposure from durable attempts, trusting only a valid persisted receipt;
    // otherwise retain the attempt's conservative estimate or mark the exposure unknown.
    internal static async Task<IReadOnlyList<CancelledGenerationSpendExposure>> ForCancelledReservationsAsync(
        TaslimDbContext db,
        IQueryable<UsageTransaction> reservations,
        DateTime? attemptStartedAtFrom = null,
        DateTime? attemptStartedAtBefore = null,
        CancellationToken cancellationToken = default)
    {
        // NotDispatched releases exposure only when it is a complete, internally consistent
        // proof that nothing was dispatched and no actual-cost or receipt evidence exists.
        var possibleAttempts = db.GenerationProviderAttempts.AsNoTracking().Where(attempt =>
            attempt.GenerationJob.Status == GenerationJobStatus.Cancelled
            && (attemptStartedAtFrom == null || attempt.StartedAt >= attemptStartedAtFrom.Value)
            && (attemptStartedAtBefore == null || attempt.StartedAt < attemptStartedAtBefore.Value)
            && (attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                || attempt.ActualProviderCostKnown
                || attempt.ActualProviderCostUsd.HasValue
                || attempt.ProviderSpendReceiptVerified
                || attempt.ProviderSpendReceiptId != null
                || attempt.ProviderSpendReceiptDigest != null
                || attempt.ProviderSpendReceiptKind != null
                || attempt.ProviderSpendReceiptCurrency != null
                || attempt.ProviderSpendReceiptSource != null
                || attempt.ProviderSpendReceiptVerifiedAt.HasValue
                || attempt.ProviderExecutionId != null));

        IQueryable<GenerationProviderAttempt>? matchedAttempts = null;
        foreach (var mapping in GenerationJobUsageFeatureMapper.ExplicitMappings)
        {
            var normalizedJobType = mapping.JobType.ToLowerInvariant();
            var expectedFeature = mapping.Feature;
            var mappedAttempts = possibleAttempts.Where(attempt =>
                attempt.GenerationJob.JobType.ToLower() == normalizedJobType
                && reservations.Any(row =>
                    row.Status == UsageTransactionStatus.Cancelled
                    && row.Feature == expectedFeature
                    && row.GenerationJobId == attempt.GenerationJobId
                    && row.RequestId == "generation:" + attempt.GenerationJobId.ToString().Replace("-", "").ToLower()
                    && row.WorkspaceId == attempt.GenerationJob.WorkspaceId
                    && row.UserId == attempt.GenerationJob.CreatedByUserId
                    && row.ProjectId == attempt.GenerationJob.ProjectId));
            matchedAttempts = matchedAttempts is null ? mappedAttempts : matchedAttempts.Concat(mappedAttempts);
        }

        var genericFeatureAttempts = possibleAttempts.Where(attempt =>
            !GenerationJobUsageFeatureMapper.NormalizedExplicitJobTypes.Contains(attempt.GenerationJob.JobType.ToLower())
            && reservations.Any(row =>
                row.Status == UsageTransactionStatus.Cancelled
                && row.Feature == UsageFeature.Generation
                && row.GenerationJobId == attempt.GenerationJobId
                && row.RequestId == "generation:" + attempt.GenerationJobId.ToString().Replace("-", "").ToLower()
                && row.WorkspaceId == attempt.GenerationJob.WorkspaceId
                && row.UserId == attempt.GenerationJob.CreatedByUserId
                && row.ProjectId == attempt.GenerationJob.ProjectId));
        matchedAttempts = matchedAttempts is null
            ? genericFeatureAttempts
            : matchedAttempts.Concat(genericFeatureAttempts);

        var attempts = await matchedAttempts.ToListAsync(cancellationToken);
        return attempts.Select(attempt =>
        {
            var verifiedActual = attempt.Currency == UsageCurrencies.Usd
                && ProviderSpendReceiptValidation.IsPersistedAndValid(attempt);
            var estimateKnown = attempt.EstimatedProviderCostKnown
                && attempt.EstimatedProviderCostUsd is >= 0m;
            var knownCost = verifiedActual
                ? attempt.ActualProviderCostUsd!.Value
                : estimateKnown ? attempt.EstimatedProviderCostUsd!.Value : 0m;
            return new CancelledGenerationSpendExposure(knownCost, !verifiedActual && !estimateKnown);
        }).ToArray();
    }
}
