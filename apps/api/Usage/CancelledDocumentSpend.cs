using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

/// <summary>
/// Provider cost for cancelled Document jobs is preserved on the attempt even though cancellation
/// clears customer-billing fields from the usage reservation. The canonical reservation supplies
/// workspace ownership and the original daily/monthly window; each eligible attempt is counted once.
/// </summary>
internal static class CancelledDocumentSpend
{
    internal static IQueryable<decimal> ReportedUsd(IQueryable<GenerationProviderAttempt> attempts) =>
        attempts.Where(attempt => attempt.GenerationJob.JobType == GenerationJobTypes.DocumentGenerate
                && attempt.GenerationJob.Status == GenerationJobStatus.Cancelled
                && attempt.Status == GenerationProviderAttemptStatus.Cancelled
                && attempt.ActualProviderCostKnown && attempt.ActualProviderCostUsd.HasValue
                && attempt.ActualProviderCostUsd >= 0m && attempt.Currency == UsageCurrencies.Usd)
            .Select(attempt => attempt.ActualProviderCostUsd!.Value);

    internal static IQueryable<decimal> ForCancelledReservations(
        TaslimDbContext db, IQueryable<UsageTransaction> reservations)
    {
        var cancelled = reservations.Where(row => row.Feature == UsageFeature.Document
            && row.Status == UsageTransactionStatus.Cancelled
            && row.GenerationJobId.HasValue
            && row.RequestId == "generation:" + row.GenerationJobId.Value.ToString().Replace("-", "").ToLower());

        // Use EXISTS rather than joining reservations to attempts: an old alias reservation must
        // not multiply a receipt, and the job's owner/scope must match the canonical ledger row.
        return ReportedUsd(db.GenerationProviderAttempts.AsNoTracking().Where(attempt =>
            cancelled.Any(row => row.GenerationJobId == attempt.GenerationJobId
                && row.WorkspaceId == attempt.GenerationJob.WorkspaceId
                && row.UserId == attempt.GenerationJob.CreatedByUserId)));
    }
}
