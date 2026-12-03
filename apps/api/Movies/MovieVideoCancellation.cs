using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;

namespace Taslim.Api.Movies;

public sealed partial class MovieVideoExecutionStore
{
    private const string CancellationPending = "MOVIE_PROVIDER_CANCELLATION_PENDING";

    // Local job, ledger and original financial attempt must already have won their terminal
    // transaction. Only a recorded operation owned by that same clip, workspace and attempt
    // is eligible for remote cleanup. An unknown charge remains unknown after cancellation.
    // SpendPending is intentionally eligible here: it keeps the charge hold while permitting
    // best-effort cancellation of the exact correlated provider execution ID.
    private IQueryable<MovieVideoProviderExecution> ConfirmedCancelledOperations() =>
        db.MovieVideoProviderExecutions.Where(row => EligibleCancellationIds().Contains(row.Id));

    // Keep the navigation joins inside the ID subquery. SQLite cannot reference the
    // UPDATE target in a JOIN condition of the generated UPDATE FROM statement.
    private IQueryable<Guid> EligibleCancellationIds() =>
        db.MovieVideoProviderExecutions.Where(execution => execution.GenerationJob.Status == GenerationJobStatus.Cancelled
            && (execution.GenerationJob.JobType == GenerationJobTypes.MovieClipGenerate
                || execution.GenerationJob.JobType == GenerationJobTypes.MovieQuickGenerate)
            && execution.ProviderJobId != null && execution.ProviderJobId != ""
            && execution.MovieClip.GenerationJobId == execution.GenerationJobId
            && (execution.MovieClip.ProviderClipId == null || execution.MovieClip.ProviderClipId == execution.ProviderJobId)
            && (execution.MovieClip.ProviderKey == null || execution.MovieClip.ProviderKey.ToLower() == execution.ProviderKey.ToLower())
            && !db.MovieVideoProviderExecutions.Any(other => other.GenerationJobId != execution.GenerationJobId
                && other.ProviderKey.ToLower() == execution.ProviderKey.ToLower() && other.ProviderJobId == execution.ProviderJobId)
            && execution.MovieClip.MovieProject.WorkspaceId == execution.GenerationJob.WorkspaceId
            && execution.MovieClip.MovieProject.ProjectId == execution.GenerationJob.ProjectId
            && db.GenerationProviderAttempts.Count(attempt => attempt.GenerationJobId == execution.GenerationJobId
                && attempt.Capability == execution.GenerationJob.JobType && attempt.Provider == execution.ProviderKey
                && attempt.ProviderExecutionId == execution.ProviderJobId
                && (attempt.Status == GenerationProviderAttemptStatus.Cancelled
                    || attempt.Status == GenerationProviderAttemptStatus.SpendPending)) == 1)
            .Select(execution => execution.Id);

    internal Task ScheduleCancellationAsync(Guid jobId, CancellationToken token) =>
        ConfirmedCancelledOperations().Where(row => row.GenerationJobId == jobId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, MovieVideoExecutionStatuses.Cancelled)
                .SetProperty(row => row.LastErrorCode, CancellationPending)
                .SetProperty(row => row.NextPollAt, DateTime.UtcNow), token);

    internal async Task TryCancelPendingAsync(Guid? jobId, CancellationToken token)
    {
        // An outer caller can own the local transaction. Its durable marker becomes visible
        // to the normal worker recovery pass after the outer commit.
        if (db.Database.CurrentTransaction is not null || selectedProvider is null || cleanupLogger is null) return;
        var now = DateTime.UtcNow;
        var pending = ConfirmedCancelledOperations().Where(row => row.Status == MovieVideoExecutionStatuses.Cancelled
            && row.LastErrorCode == CancellationPending && row.NextPollAt <= now);
        if (jobId.HasValue) pending = pending.Where(row => row.GenerationJobId == jobId.Value);
        var operation = await pending.OrderBy(row => row.NextPollAt).ThenBy(row => row.Id)
            .Select(row => new { row.Id, row.GenerationJobId, row.ProviderKey, row.ProviderJobId }).FirstOrDefaultAsync(token);
        if (operation is null) return;
        var lease = now.AddSeconds(Math.Clamp(settings.ProviderTimeoutSeconds, 1, 300) + 1);
        var exact = ConfirmedCancelledOperations().Where(row => row.Id == operation.Id
            && row.ProviderKey == operation.ProviderKey && row.ProviderJobId == operation.ProviderJobId
            && row.LastErrorCode == CancellationPending);
        if (await exact.Where(row => row.NextPollAt <= now).ExecuteUpdateAsync(update => update.SetProperty(row => row.NextPollAt, lease), token) != 1) return;

        // The lease claim is committed before any adapter call. Retain the pending marker
        // after a transport failure or process stop so a later worker can cancel this same ID.
        try
        {
            var adapter = string.Equals(selectedProvider.Key, operation.ProviderKey, StringComparison.OrdinalIgnoreCase)
                ? selectedProvider : providerRegistry?.Resolve(operation.ProviderKey);
            if (adapter is null || !adapter.IsAvailable || !string.Equals(adapter.Key, operation.ProviderKey, StringComparison.OrdinalIgnoreCase)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.ProviderTimeoutSeconds, 1, 300)));
            if (!await adapter.TryCancelConfirmedAsync(operation.ProviderJobId!, timeout.Token)) return;
        }
        catch (Exception exception)
        {
            cleanupLogger.LogWarning("Movie provider cancellation remains pending. JobId={JobId}; ExceptionType={ExceptionType}",
                operation.GenerationJobId, exception.GetType().Name);
            return;
        }

        await exact.Where(row => row.NextPollAt == lease).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.LastErrorCode, GenerationJobErrorCodes.MovieCancelled)
            .SetProperty(row => row.NextPollAt, (DateTime?)null)
            .SetProperty(row => row.Status, MovieVideoExecutionStatuses.Cancelled)
            .SetProperty(row => row.CompletedAt, row => row.CompletedAt ?? DateTime.UtcNow), CancellationToken.None);
    }
}
