using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

internal static class CancelledPresentationSpend
{
    // Provider-reported actual costs are not final settlement evidence. Keep the estimate for
    // every possibly-dispatched attempt; only explicit NotDispatched proves that no spend occurred.
    internal static IQueryable<GenerationProviderAttempt> ForCancelledReservations(
        TaslimDbContext db, IQueryable<UsageTransaction> reservations)
    {
        var cancelled = reservations.Where(row => row.Feature == UsageFeature.Presentation
            && row.Status == UsageTransactionStatus.Cancelled
            && row.GenerationJobId.HasValue
            && row.RequestId == "generation:" + row.GenerationJobId.Value.ToString().Replace("-", "").ToLower());
        // The ledger key includes both feature and request ID. An alias in another feature may have a different date.
        return db.GenerationProviderAttempts.AsNoTracking().Where(attempt =>
                attempt.GenerationJob.JobType == GenerationJobTypes.PresentationGenerate
                && attempt.GenerationJob.Status == GenerationJobStatus.Cancelled
                && attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                && cancelled.Any(row => row.GenerationJobId == attempt.GenerationJobId
                    && row.WorkspaceId == attempt.GenerationJob.WorkspaceId && row.UserId == attempt.GenerationJob.CreatedByUserId));
    }
}
