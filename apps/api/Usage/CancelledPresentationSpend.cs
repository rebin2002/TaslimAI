using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

internal sealed record CancelledPresentationSpendExposure(decimal KnownCostUsd, bool Unknown);

internal static class CancelledPresentationSpend
{
    // Adapter-reported actual costs are not final settlement evidence. Prefer only a persisted,
    // receipt-backed USD amount; every other possibly-dispatched attempt keeps its durable estimate.
    internal static IQueryable<CancelledPresentationSpendExposure> ForCancelledReservations(
        TaslimDbContext db, IQueryable<UsageTransaction> reservations, DateTime? start = null, DateTime? end = null)
    {
        var cancelled = reservations.Where(row => row.Feature == UsageFeature.Presentation
            && row.Status == UsageTransactionStatus.Cancelled
            && row.GenerationJobId.HasValue
            && row.RequestId == "generation:" + row.GenerationJobId.Value.ToString().Replace("-", "").ToLower());
        // The ledger key includes both feature and request ID. An alias in another feature may have a different date.
        var attempts = db.GenerationProviderAttempts.AsNoTracking().Where(attempt =>
            attempt.GenerationJob.JobType == GenerationJobTypes.PresentationGenerate
            && attempt.GenerationJob.Status == GenerationJobStatus.Cancelled
            && attempt.Status != GenerationProviderAttemptStatus.NotDispatched
            && cancelled.Any(row => row.GenerationJobId == attempt.GenerationJobId
                && row.WorkspaceId == attempt.GenerationJob.WorkspaceId && row.UserId == attempt.GenerationJob.CreatedByUserId));

        // Spending windows follow the dispatch time even when the reservation was recreated later.
        if (start.HasValue) attempts = attempts.Where(attempt => attempt.StartedAt >= start.Value);
        if (end.HasValue) attempts = attempts.Where(attempt => attempt.StartedAt < end.Value);

        return attempts.Select(attempt => new
        {
            VerifiedActual = attempt.ProviderSpendReceiptVerified
                && attempt.ActualProviderCostKnown
                && attempt.ActualProviderCostUsd.HasValue
                && attempt.ActualProviderCostUsd.Value >= 0m
                && attempt.ActualProviderCostUsd.Value <= 9_999_999_999.99999999m
                && attempt.Currency == UsageCurrencies.Usd
                && attempt.ProviderAccountKey != null
                && attempt.ProviderAccountKey.Trim() != string.Empty
                && attempt.ProviderSpendReceiptId != null
                && attempt.ProviderSpendReceiptId != string.Empty
                && attempt.ProviderSpendReceiptId.Length <= 240
                && attempt.ProviderSpendReceiptDigest != null
                && attempt.ProviderSpendReceiptDigest.Length == 64
                && attempt.ProviderSpendReceiptCurrency == UsageCurrencies.Usd
                && attempt.ProviderSpendReceiptVerifiedAt.HasValue
                && (attempt.ProviderSpendReceiptKind == nameof(ProviderSpendReceiptKind.FinalCost)
                    || attempt.ProviderSpendReceiptKind == nameof(ProviderSpendReceiptKind.ExplicitNoSpend)
                        && attempt.ActualProviderCostUsd.Value == 0m)
                && (attempt.ProviderSpendReceiptSource == nameof(ProviderSpendReceiptSource.AuthenticatedProviderResponse)
                    || attempt.ProviderSpendReceiptSource == nameof(ProviderSpendReceiptSource.AuthenticatedReadback)
                        && attempt.ProviderExecutionId != null
                        && attempt.ProviderExecutionId.Trim() != string.Empty
                        && attempt.ProviderExecutionId.Length <= 240),
            ActualCost = attempt.ActualProviderCostUsd ?? 0m,
            EstimateKnown = attempt.EstimatedProviderCostKnown
                && attempt.EstimatedProviderCostUsd.HasValue
                && attempt.EstimatedProviderCostUsd.Value >= 0m,
            Estimate = attempt.EstimatedProviderCostUsd ?? 0m,
        }).Select(row => new CancelledPresentationSpendExposure(
            row.VerifiedActual ? row.ActualCost : row.EstimateKnown ? row.Estimate : 0m,
            !row.VerifiedActual && !row.EstimateKnown));
    }
}
