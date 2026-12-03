using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

internal sealed record CancelledProviderSpendExposure(decimal CostUsd, bool Unknown);

internal static class CancelledGenerationSpend
{
    internal static IQueryable<GenerationProviderAttempt> ForCancelledReservations(
        TaslimDbContext db,
        IQueryable<UsageTransaction> reservations)
    {
        var cancelled = reservations.Where(row =>
            (row.Feature == UsageFeature.Presentation
                || row.Feature == UsageFeature.Document
                || row.Feature == UsageFeature.Social)
            && row.Status == UsageTransactionStatus.Cancelled
            && row.GenerationJobId.HasValue);

        // Correlate by job and accounting scope with EXISTS rather than joining reservation
        // aliases into the attempt stream. Historical aliases can therefore never multiply an
        // attempt, and the query remains translatable on both SQLite and PostgreSQL.
        return db.GenerationProviderAttempts.AsNoTracking().Where(attempt =>
            attempt.GenerationJob.Status == GenerationJobStatus.Cancelled
            && attempt.Status != GenerationProviderAttemptStatus.NotDispatched
            && cancelled.Any(row => row.GenerationJobId == attempt.GenerationJobId
                && row.WorkspaceId == attempt.GenerationJob.WorkspaceId
                && row.UserId == attempt.GenerationJob.CreatedByUserId
                && ((row.Feature == UsageFeature.Presentation && attempt.GenerationJob.JobType == GenerationJobTypes.PresentationGenerate)
                    || (row.Feature == UsageFeature.Document && attempt.GenerationJob.JobType == GenerationJobTypes.DocumentGenerate)
                    || (row.Feature == UsageFeature.Social && attempt.GenerationJob.JobType == GenerationJobTypes.SocialGenerate))));
    }

    internal static CancelledProviderSpendExposure Exposure(GenerationProviderAttempt attempt)
    {
        if (attempt.Currency == UsageCurrencies.Usd
            && ProviderSpendReceiptValidation.IsPersistedAndValid(attempt))
            return new CancelledProviderSpendExposure(attempt.ActualProviderCostUsd!.Value, false);

        if (attempt.EstimatedProviderCostKnown
            && attempt.EstimatedProviderCostUsd.HasValue
            && attempt.EstimatedProviderCostUsd.Value >= 0m)
            return new CancelledProviderSpendExposure(attempt.EstimatedProviderCostUsd.Value, false);

        return new CancelledProviderSpendExposure(0m, true);
    }
}
