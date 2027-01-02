using System.Diagnostics;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

public sealed class MovieVideoOptions
{
    public bool Enabled { get; set; }
    public string ProviderKey { get; set; } = "unconfigured";
    public string ApiBaseUrl { get; set; } = "https://api.dev.runwayml.com/v1/";
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "gen4.5";
    public int ProviderTimeoutSeconds { get; set; } = 30;
    public decimal CreditUsd { get; set; } = 0.01m;
    public int StatusPollIntervalSeconds { get; set; } = 5;
    public int MaxStatusPolls { get; set; } = 120;
    public int MaxTransientRetries { get; set; } = 3;
    public int RetryBaseDelaySeconds { get; set; } = 2;
    public int RetryMaxDelaySeconds { get; set; } = 30;
    public int ClaimLeaseMinutes { get; set; } = 15;
    public long MaxOutputBytes { get; set; } = 250 * 1024 * 1024;
    public ManusMovieVideoOptions Manus { get; set; } = new();
}

/// <summary>
/// Manus API settings are bound only on the API process. They are never part
/// of movie request/result DTOs or sent to the browser.
/// </summary>
public sealed class ManusMovieVideoOptions
{
    public bool Enabled { get; set; }
    public string ApiBaseUrl { get; set; } = "https://api.manus.ai/";
    public string ApiKey { get; set; } = string.Empty;
    public string AgentProfile { get; set; } = "standard";
    public decimal? CreditUsdPerCredit { get; set; }
    public int MaxPromptCharacters { get; set; } = 12_000;
    public int MaxTaskMessages { get; set; } = 50;
}

public static class MovieVideoExecutionStatuses
{
    public const string Submitted = "Submitted";
    public const string SubmissionInFlight = "SubmissionInFlight";
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
    public const string TimedOut = "TimedOut";
    public const string ProviderUnavailable = "ProviderUnavailable";
    public const string Generating = "Generating";
    public const string Completed = "Completed";
}

public sealed class MovieVideoProviderExecution
{
    public Guid Id { get; set; }
    public Guid GenerationJobId { get; set; }
    public Guid MovieClipId { get; set; }
    public string ProviderKey { get; set; } = string.Empty;
    public string? ProviderJobId { get; set; }
    public string Status { get; set; } = MovieVideoExecutionStatuses.Submitted;
    public int AttemptCount { get; set; }
    public int PollCount { get; set; }
    public int ProgressPercent { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTime? NextPollAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    public GenerationJob GenerationJob { get; set; } = null!;
    public MovieClip MovieClip { get; set; } = null!;
}

public sealed partial class MovieVideoExecutionStore(TaslimDbContext db, IOptions<MovieVideoOptions> options,
    IMovieVideoProvider? selectedProvider = null, IMovieVideoProviderRegistry? providerRegistry = null,
    ILogger<MovieVideoExecutionStore>? cleanupLogger = null)
{
    private readonly MovieVideoOptions settings = options.Value;
    private const string ApprovedProductionClaimEvent = "provider_submission_claimed";
    private const string SubmissionClaimConflictCode = "MOVIE_PRODUCTION_SUBMISSION_CLAIM_CONFLICT";

    public async Task<MovieVideoProviderExecution> GetOrCreateAsync(GenerationJob job, Guid movieClipId, string providerKey, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize creation with the irreversible submit marker and expired-claim handoff.
        // An old worker must not insert an execution after its replacement verified absence.
        var owned = await db.GenerationJobs.Where(row => row.Id == job.Id && row.Status == GenerationJobStatus.Running
                && row.ConcurrencyToken == job.ConcurrencyToken)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ConcurrencyToken, row => row.ConcurrencyToken), cancellationToken);
        if (owned != 1) throw new MovieVideoStaleWorkerException();
        // Later status transitions use fenced, set-based updates. Keep their working copy untracked.
        var existing = await db.MovieVideoProviderExecutions.AsNoTracking().FirstOrDefaultAsync(item => item.GenerationJobId == job.Id, cancellationToken);
        if (existing is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }

        var now = DateTime.UtcNow;
        var execution = new MovieVideoProviderExecution
        {
            Id = Guid.NewGuid(),
            GenerationJobId = job.Id,
            MovieClipId = movieClipId,
            ProviderKey = providerKey,
            Status = MovieVideoExecutionStatuses.Submitted,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MovieVideoProviderExecutions.Add(execution);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.Entry(execution).State = EntityState.Detached;
        return execution;
    }

    public async Task TouchAsync(Guid jobId, Guid concurrencyToken, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var renewed = await db.GenerationJobs.Where(item => item.Id == jobId && item.Status == GenerationJobStatus.Running && item.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ClaimExpiresAt, now.AddMinutes(Math.Clamp(settings.ClaimLeaseMinutes, 1, 120))), cancellationToken);
        if (renewed == 0) throw new MovieVideoStaleWorkerException();
    }

    public async Task MarkRunningAsync(Guid jobId, Guid concurrencyToken, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var running = await db.MovieTakes
            .Where(item => item.GenerationJobId == jobId
                && (item.Status == MovieTakeStatuses.Planned || item.Status == MovieTakeStatuses.Queued || item.Status == MovieTakeStatuses.Generating || item.Status == MovieTakeStatuses.LegacyDraft || item.Status == MovieTakeStatuses.LegacyGenerating)
                && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MovieTakeStatuses.Running)
                .SetProperty(item => item.StatusChangedAt, now)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (running > 0)
        {
            await db.MovieClips
                .Where(item => item.GenerationJobId == jobId
                    && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, MovieClipStatuses.Generating)
                    .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        }
    }

    /// <summary>
    /// Reserve the one permitted provider submission durably before sending the
    /// request. A crashed worker can lose a provider response (and job id), so a
    /// later claimant must not assume it is safe to submit the same billable job.
    /// Existing provider ids remain resumable through read-only polling.
    /// </summary>
    public async Task MarkSubmissionAttemptAsync(MovieVideoProviderExecution execution, Guid concurrencyToken, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await using var ownedTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var owned = await db.GenerationJobs.Where(job => job.Id == execution.GenerationJobId
                && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken
                && (job.ClaimExpiresAt == null || job.ClaimExpiresAt > now) && !job.CancellationRequested)
            .ExecuteUpdateAsync(update => update.SetProperty(job => job.ConcurrencyToken, job => job.ConcurrencyToken), cancellationToken);
        if (owned != 1) throw new MovieVideoStaleWorkerException();
        var marked = await db.MovieVideoProviderExecutions
            .Where(item => item.Id == execution.Id
                && item.GenerationJobId == execution.GenerationJobId
                && item.ProviderJobId == null
                && item.AttemptCount == 0
                && item.GenerationJob.Status == GenerationJobStatus.Running
                && item.GenerationJob.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.AttemptCount, 1)
                .SetProperty(item => item.Status, MovieVideoExecutionStatuses.SubmissionInFlight)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (marked == 1)
        {
            execution.AttemptCount = 1;
            execution.Status = MovieVideoExecutionStatuses.SubmissionInFlight;
            execution.UpdatedAt = now;
            if (ownedTransaction is not null) await ownedTransaction.CommitAsync(cancellationToken);
            return;
        }

        // No confirmed provider id exists. Reconciliation is required; another
        // paid submit could produce a duplicate even if the first worker failed.
        throw new MovieVideoProviderException(
            GenerationJobErrorCodes.ProviderSpendReceiptRequired, false,
            "An earlier video submission may already be active. Reconcile its outcome before retrying.");
    }

    public async Task PersistSubmittedAsync(MovieVideoProviderExecution execution, Guid concurrencyToken, string providerJobId, CancellationToken cancellationToken)
    {
        execution.ProviderJobId = providerJobId;
        var now = DateTime.UtcNow;
        await using var ownedTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var owned = await db.GenerationJobs.Where(job => job.Id == execution.GenerationJobId && job.Status == GenerationJobStatus.Running
                && job.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(update => update.SetProperty(job => job.ConcurrencyToken, job => job.ConcurrencyToken), cancellationToken);
        if (owned != 1) throw new MovieVideoStaleWorkerException();
        var persisted = await db.MovieVideoProviderExecutions
            .Where(item => item.Id == execution.Id && item.GenerationJobId == execution.GenerationJobId
                && item.MovieClipId == execution.MovieClipId && item.ProviderKey == execution.ProviderKey
                && item.AttemptCount > 0
                && (item.ProviderJobId == null || item.ProviderJobId == providerJobId))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ProviderJobId, providerJobId)
                .SetProperty(item => item.Status, MovieVideoExecutionStatuses.Queued)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (persisted != 1) throw new MovieVideoStaleWorkerException();
        var attempts = db.GenerationProviderAttempts.Where(row => row.GenerationJobId == execution.GenerationJobId
            && row.JobConcurrencyToken == concurrencyToken && row.Status == GenerationProviderAttemptStatus.Started);
        var attemptCount = await attempts.CountAsync(cancellationToken);
        if (attemptCount == 0 && await db.GenerationProviderAttempts.AsNoTracking()
                .AnyAsync(row => row.GenerationJobId == execution.GenerationJobId && row.JobConcurrencyToken == concurrencyToken, cancellationToken))
            throw new MovieVideoStaleWorkerException();
        if (attemptCount > 1) throw new MovieVideoStaleWorkerException();
        if (attemptCount == 1)
        {
            var providerKey = execution.ProviderKey.ToLowerInvariant();
            var bound = await attempts.Where(row => row.Capability == row.GenerationJob.JobType
                    && (row.Provider == "selected" || row.Provider.ToLower() == providerKey)
                    && (row.ProviderExecutionId == null || row.ProviderExecutionId == providerJobId))
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Provider, execution.ProviderKey)
                    .SetProperty(row => row.ProviderExecutionId, providerJobId), cancellationToken);
            if (bound != 1) throw new MovieVideoStaleWorkerException();
        }
        await db.MovieClips.Where(item => item.Id == execution.MovieClipId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MovieClipStatuses.Generating)
                .SetProperty(item => item.ProviderKey, execution.ProviderKey)
                .SetProperty(item => item.ProviderClipId, providerJobId)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (ownedTransaction is not null) await ownedTransaction.CommitAsync(cancellationToken);
    }

    // Both entry points use the same durable one-shot submission marker.
    public Task BeginSubmissionAttemptAsync(MovieVideoProviderExecution execution, Guid concurrencyToken, CancellationToken cancellationToken) =>
        MarkSubmissionAttemptAsync(execution, concurrencyToken, cancellationToken);

    internal async Task CancelProviderIfOwnedAsync(GenerationJob job, MovieVideoProviderExecution execution,
        IMovieVideoProvider provider, bool submittedHere, bool requireCancellationRequest, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(execution.ProviderJobId)) return;
        var durable = await db.MovieVideoProviderExecutions.AsNoTracking().AnyAsync(row =>
            row.Id == execution.Id && row.ProviderKey == provider.Key && row.ProviderJobId == execution.ProviderJobId);
        if (!durable)
        {
            // This worker received an ID that it never committed. Its successor has no
            // operation to poll. Clean up just that known response.
            if (submittedHere) await MovieVideoProviderCleanup.TryCancelAsync(provider, execution.ProviderJobId, job.Id, logger);
            return;
        }
        // User cancellation of a durable ID is dispatched only after the winning terminal
        // transaction commits. A stopped or stale poller leaves the operation for its successor.
        if (requireCancellationRequest) return;
        var now = DateTime.UtcNow;
        var owned = await db.GenerationJobs.Where(row => row.Id == job.Id && row.Status == GenerationJobStatus.Running
                && row.ConcurrencyToken == job.ConcurrencyToken && (row.ClaimExpiresAt == null || row.ClaimExpiresAt > now))
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimExpiresAt,
                now.AddMinutes(Math.Clamp(settings.ClaimLeaseMinutes, 1, 120))));
        if (owned == 1) await MovieVideoProviderCleanup.TryCancelAsync(provider, execution.ProviderJobId, job.Id, logger);
    }

    public async Task PersistStatusAsync(MovieVideoProviderExecution execution, Guid concurrencyToken, MovieVideoProviderStatus status, CancellationToken cancellationToken)
    {
        var executionStatus = status.Status switch
        {
            MovieVideoProviderJobStatus.Submitted => MovieVideoExecutionStatuses.Queued,
            MovieVideoProviderJobStatus.Queued => MovieVideoExecutionStatuses.Queued,
            MovieVideoProviderJobStatus.Running => MovieVideoExecutionStatuses.Generating,
            MovieVideoProviderJobStatus.Succeeded => MovieVideoExecutionStatuses.Completed,
            MovieVideoProviderJobStatus.Failed => MovieVideoExecutionStatuses.Failed,
            MovieVideoProviderJobStatus.Cancelled => MovieVideoExecutionStatuses.Cancelled,
            _ => MovieVideoExecutionStatuses.Generating,
        };
        var now = DateTime.UtcNow;
        var terminalStatus = status.Status == MovieVideoProviderJobStatus.Succeeded || status.Status == MovieVideoProviderJobStatus.Failed || status.Status == MovieVideoProviderJobStatus.Cancelled;
        var persisted = await db.MovieVideoProviderExecutions
            .Where(item => item.Id == execution.Id && item.GenerationJobId == execution.GenerationJobId && item.GenerationJob.Status == GenerationJobStatus.Running && item.GenerationJob.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, executionStatus)
                .SetProperty(item => item.ProgressPercent, Math.Clamp(status.ProgressPercent, 0, 100))
                .SetProperty(item => item.PollCount, item => item.PollCount + 1)
                .SetProperty(item => item.LastErrorCode, item => status.Status == MovieVideoProviderJobStatus.Failed ? GenerationJobErrorCodes.MovieGenerationFailed : status.Status == MovieVideoProviderJobStatus.Cancelled ? GenerationJobErrorCodes.MovieCancelled : item.LastErrorCode)
                .SetProperty(item => item.NextPollAt, item => terminalStatus ? null : now.AddSeconds(Math.Clamp(settings.StatusPollIntervalSeconds, 1, 300)))
                .SetProperty(item => item.CompletedAt, item => terminalStatus ? now : item.CompletedAt)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (persisted == 0) throw new MovieVideoStaleWorkerException();
    }

    public async Task MarkFailedAsync(Guid jobId, Guid concurrencyToken, string code, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var executionStatus = code == GenerationJobErrorCodes.MovieProviderUnavailable ? MovieVideoExecutionStatuses.ProviderUnavailable : code == GenerationJobErrorCodes.MovieProviderTimeout ? MovieVideoExecutionStatuses.TimedOut : MovieVideoExecutionStatuses.Failed;
        await db.MovieVideoProviderExecutions.Where(item => item.GenerationJobId == jobId && item.GenerationJob.Status == GenerationJobStatus.Running && item.GenerationJob.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, executionStatus).SetProperty(item => item.LastErrorCode, code).SetProperty(item => item.CompletedAt, now).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        await db.MovieClips.Where(item => item.GenerationJobId == jobId && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieClipStatuses.Failed).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        await db.MovieTakes.Where(item => item.GenerationJobId == jobId && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken)).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.Status, MovieTakeStatuses.Failed)
            .SetProperty(item => item.StatusChangedAt, now)
            .SetProperty(item => item.UpdatedAt, now), cancellationToken);
    }

    public async Task MarkCancelledAsync(Guid jobId, Guid concurrencyToken, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await db.MovieVideoProviderExecutions.Where(item => item.GenerationJobId == jobId && item.GenerationJob.Status == GenerationJobStatus.Running && item.GenerationJob.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieVideoExecutionStatuses.Cancelled).SetProperty(item => item.CompletedAt, now).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        await db.MovieClips.Where(item => item.GenerationJobId == jobId && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieClipStatuses.Cancelled).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        await db.MovieTakes.Where(item => item.GenerationJobId == jobId && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken)).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.Status, MovieTakeStatuses.Cancelled)
            .SetProperty(item => item.StatusChangedAt, now)
            .SetProperty(item => item.UpdatedAt, now), cancellationToken);
    }

    /// <summary>
    /// Serializes the first provider submission for an approved Movie ProductionRender
    /// against the review-side conditional version update. Legacy and unmarked Movie
    /// jobs retain their existing execution behavior.
    /// A successful return confirms only that the exact durable claim exists; it does not
    /// authorize this call to submit. Every provider submission must next pass through the
    /// one-shot MarkSubmissionAttemptAsync gate before SubmitAsync.
    /// </summary>
    public async Task ClaimApprovedProductionSubmissionAsync(
        Guid generationJobId,
        Guid workerConcurrencyToken,
        CancellationToken cancellationToken)
    {
        var initialJob = await db.GenerationJobs.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == generationJobId, cancellationToken);
        if (initialJob is null) throw new MovieVideoStaleWorkerException();

        var initialMarker = GenerationJobPublicationContract.ReadMarker(initialJob.InputJson);
        if (!initialMarker.HasMarker) return;
        if (!initialMarker.IsApprovedMovieProduction
            || !string.Equals(initialJob.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
            throw SubmissionClaimConflict();

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var job = await db.GenerationJobs.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == generationJobId, cancellationToken);
            if (job is null
                || job.Status != GenerationJobStatus.Running
                || job.ConcurrencyToken != workerConcurrencyToken)
                throw new MovieVideoStaleWorkerException();

            var marker = GenerationJobPublicationContract.ReadMarker(job.InputJson);
            if (!marker.IsApprovedMovieProduction
                || !string.Equals(job.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase)
                || !await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(db, job, cancellationToken))
                throw SubmissionClaimConflict();

            MovieGenerationInput? input;
            try { input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
            catch (JsonException) { input = null; }
            if (input is null
                || !input.MovieShotId.HasValue
                || !input.SourceProductionVersionId.HasValue
                || !input.MovieSceneId.HasValue)
                throw SubmissionClaimConflict();

            var executions = await db.MovieVideoProviderExecutions.AsNoTracking()
                .Where(item => item.GenerationJobId == job.Id)
                .Take(2)
                .ToListAsync(cancellationToken);
            if (executions.Count != 1
                || executions[0].MovieClipId != input.MovieClipId
                || !string.IsNullOrWhiteSpace(executions[0].ProviderJobId))
                throw SubmissionClaimConflict();

            var versions = await db.MovieProductionVersions.AsNoTracking()
                .Where(version => version.GenerationJobId == job.Id
                    && version.MovieShotId == input.MovieShotId.Value
                    && version.SourceVersionId == input.SourceProductionVersionId.Value
                    && version.Stage == MovieProductionStages.ProductionRender
                    && version.Status == MovieProductionVersionStatuses.PendingApproval
                    && version.CreatedByUserId == job.CreatedByUserId)
                .Take(2)
                .ToListAsync(cancellationToken);
            if (versions.Count != 1) throw SubmissionClaimConflict();
            var version = versions[0];

            var claimEvents = await db.MovieProductionStageTransitions.AsNoTracking()
                .Where(item => item.MovieProductionVersionId == version.Id
                    && item.EventType == ApprovedProductionClaimEvent)
                .Take(2)
                .ToListAsync(cancellationToken);
            if (claimEvents.Count > 0)
            {
                if (claimEvents.Count == 1 && IsMatchingSubmissionClaim(claimEvents[0], job, version)) return;
                throw SubmissionClaimConflict();
            }
            if (executions[0].AttemptCount != 0) throw SubmissionClaimConflict();

            var observedUpdatedAt = version.UpdatedAt;
            DateTime nextUpdatedAt;
            try
            {
                var minimumNext = observedUpdatedAt.AddMilliseconds(1);
                var utcNow = DateTime.UtcNow;
                nextUpdatedAt = utcNow > minimumNext ? utcNow : minimumNext;
            }
            catch (ArgumentOutOfRangeException)
            {
                throw SubmissionClaimConflict();
            }

            var updated = await db.MovieProductionVersions
                .Where(item => item.Id == version.Id
                    && item.MovieShotId == input.MovieShotId.Value
                    && item.GenerationJobId == job.Id
                    && item.SourceVersionId == input.SourceProductionVersionId.Value
                    && item.Stage == MovieProductionStages.ProductionRender
                    && item.Status == MovieProductionVersionStatuses.PendingApproval
                    && item.CreatedByUserId == job.CreatedByUserId
                    && item.UpdatedAt == observedUpdatedAt)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, nextUpdatedAt), cancellationToken);
            if (updated != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                await transaction.DisposeAsync();
                db.ChangeTracker.Clear();
                if (await HasCommittedSubmissionClaimAsync(generationJobId, workerConcurrencyToken, CancellationToken.None)) return;
                throw SubmissionClaimConflict();
            }

            var persistedUpdatedAt = await db.MovieProductionVersions.AsNoTracking()
                .Where(item => item.Id == version.Id)
                .Select(item => item.UpdatedAt)
                .SingleAsync(cancellationToken);
            if (persistedUpdatedAt <= observedUpdatedAt) throw SubmissionClaimConflict();

            db.MovieProductionStageTransitions.Add(new MovieProductionStageTransition
            {
                Id = Guid.NewGuid(),
                MovieShotId = input.MovieShotId.Value,
                MovieProductionVersionId = version.Id,
                FromStage = MovieProductionStages.ProductionRender,
                ToStage = MovieProductionStages.ProductionRender,
                EventType = ApprovedProductionClaimEvent,
                SourceVersionId = input.SourceProductionVersionId.Value,
                GenerationJobId = job.Id,
                ActorUserId = job.CreatedByUserId,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(cancellationToken);

            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception)
            {
                // A transport error can arrive after the database committed. Submit
                // only when a fresh read proves the exact job's claim event exists.
                await transaction.DisposeAsync();
                db.ChangeTracker.Clear();
                if (await HasCommittedSubmissionClaimAsync(generationJobId, workerConcurrencyToken, CancellationToken.None)) return;
                throw SubmissionClaimConflict();
            }
        }
        catch (Exception exception) when (exception is DbException or DbUpdateException)
        {
            db.ChangeTracker.Clear();
            try
            {
                if (await HasCommittedSubmissionClaimAsync(generationJobId, workerConcurrencyToken, CancellationToken.None)) return;
            }
            catch (Exception) { }
            throw SubmissionClaimConflict();
        }
    }

    private async Task<bool> HasCommittedSubmissionClaimAsync(
        Guid generationJobId,
        Guid workerConcurrencyToken,
        CancellationToken cancellationToken)
    {
        var job = await db.GenerationJobs.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == generationJobId, cancellationToken);
        if (job is null
            || job.Status != GenerationJobStatus.Running
            || job.ConcurrencyToken != workerConcurrencyToken
            || !GenerationJobPublicationContract.ReadMarker(job.InputJson).IsApprovedMovieProduction
            || !await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(db, job, cancellationToken))
            return false;

        MovieGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
        catch (JsonException) { input = null; }
        if (input?.MovieShotId is not Guid shotId || input.SourceProductionVersionId is not Guid sourceVersionId)
            return false;

        var version = await db.MovieProductionVersions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.GenerationJobId == job.Id
                && item.MovieShotId == shotId
                && item.SourceVersionId == sourceVersionId
                && item.Stage == MovieProductionStages.ProductionRender
                && item.Status == MovieProductionVersionStatuses.PendingApproval
                && item.CreatedByUserId == job.CreatedByUserId,
                cancellationToken);
        if (version is null) return false;

        var matchingEvents = await db.MovieProductionStageTransitions.AsNoTracking()
            .Where(item => item.MovieProductionVersionId == version.Id
                && item.GenerationJobId == job.Id
                && item.EventType == ApprovedProductionClaimEvent
                && item.MovieShotId == shotId
                && item.SourceVersionId == sourceVersionId
                && item.FromStage == MovieProductionStages.ProductionRender
                && item.ToStage == MovieProductionStages.ProductionRender
                && item.ActorUserId == job.CreatedByUserId)
            .Take(2)
            .CountAsync(cancellationToken);
        return matchingEvents == 1;
    }

    private static bool IsMatchingSubmissionClaim(
        MovieProductionStageTransition transition,
        GenerationJob job,
        MovieProductionVersion version) =>
        transition.GenerationJobId == job.Id
        && transition.MovieShotId == version.MovieShotId
        && transition.MovieProductionVersionId == version.Id
        && transition.SourceVersionId == version.SourceVersionId
        && transition.FromStage == MovieProductionStages.ProductionRender
        && transition.ToStage == MovieProductionStages.ProductionRender
        && transition.EventType == ApprovedProductionClaimEvent
        && transition.ActorUserId == job.CreatedByUserId;

    private static GenerationJobValidationException SubmissionClaimConflict() =>
        new(SubmissionClaimConflictCode, "The approved Movie production submission claim could not be confirmed.");

    public async Task MarkReadyAsync(Guid jobId, Guid concurrencyToken, Guid? assetId, Guid? storedFileId, int? durationSeconds, string? metadataJson, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await db.MovieVideoProviderExecutions.Where(item => item.GenerationJobId == jobId && item.GenerationJob.Status == GenerationJobStatus.Succeeded && item.GenerationJob.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieVideoExecutionStatuses.Completed).SetProperty(item => item.ProgressPercent, 100).SetProperty(item => item.CompletedAt, now).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        await db.MovieClips.Where(item => item.GenerationJobId == jobId && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Succeeded && job.ConcurrencyToken == concurrencyToken))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieClipStatuses.Ready).SetProperty(item => item.AssetId, assetId).SetProperty(item => item.StoredFileId, storedFileId).SetProperty(item => item.DurationSeconds, item => durationSeconds ?? item.DurationSeconds).SetProperty(item => item.MetadataJson, metadataJson).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        // The first worker can finish before QueueClipAsync has saved GenerationJobId.
        // The provider execution already durably identifies the canonical clip.
        // Publish only to that exact unlinked clip in the job's workspace and
        // under the winning execution token; do not adopt a clip linked elsewhere.
        await db.MovieClips.Where(item => item.GenerationJobId == null
            && db.MovieVideoProviderExecutions.Any(execution => execution.MovieClipId == item.Id
                && execution.GenerationJobId == jobId
                && execution.GenerationJob.Status == GenerationJobStatus.Succeeded
                && execution.GenerationJob.ConcurrencyToken == concurrencyToken
                && execution.GenerationJob.WorkspaceId == item.MovieProject.WorkspaceId))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.GenerationJobId, (Guid?)jobId)
                .SetProperty(item => item.Status, MovieClipStatuses.Ready)
                .SetProperty(item => item.AssetId, assetId)
                .SetProperty(item => item.StoredFileId, storedFileId)
                .SetProperty(item => item.DurationSeconds, item => durationSeconds ?? item.DurationSeconds)
                .SetProperty(item => item.MetadataJson, metadataJson)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (assetId.HasValue)
        {
            await db.MovieTakes.Where(item => item.GenerationJobId == jobId && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Succeeded && job.ConcurrencyToken == concurrencyToken)).ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MovieTakeStatuses.Succeeded)
                .SetProperty(item => item.StatusChangedAt, now)
                .SetProperty(item => item.AssetId, assetId)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
            await db.MovieProductionVersions.Where(item => item.GenerationJobId == jobId && db.GenerationJobs.Any(job => job.Id == jobId && job.Status == GenerationJobStatus.Succeeded && job.ConcurrencyToken == concurrencyToken)).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.AssetId, assetId).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        }
    }
}

internal static class MovieVideoProviderCleanup
{
    public static async Task TryCancelAsync(
        IMovieVideoProvider provider,
        string? providerJobId,
        Guid jobId,
        ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(providerJobId)) return;
        try
        {
            // Cleanup must not inherit a cancelled worker token. Otherwise a
            // local timeout/cancellation can leave a remote operation running
            // after the local job has reached a terminal state.
            await provider.CancelAsync(providerJobId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The local failure remains authoritative; do not surface provider
            // response details in the user-visible generation result.
            logger.LogWarning("Movie provider cleanup could not be completed. JobId={JobId}; ExceptionType={ExceptionType}", jobId, exception.GetType().Name);
        }
    }
}

public sealed class MovieVideoGenerationJobHandler(
    TaslimDbContext db,
    IMovieVideoProvider provider,
    MovieVideoExecutionStore executions,
    IOptions<MovieVideoOptions> options,
    ILogger<MovieVideoGenerationJobHandler> logger,
    IMovieVideoProviderRegistry? providerRegistry = null, IAssetService? frameAssets = null,
    Taslim.Api.Files.IFileStorageService? frameStorage = null,
    IOptions<MovieFinalAssemblyOptions>? assembly = null) : IGenerationJobHandler
{
    private readonly MovieVideoOptions settings = options.Value;

    public bool CanHandle(string jobType) =>
        string.Equals(jobType, GenerationJobTypes.MovieQuickGenerate, StringComparison.OrdinalIgnoreCase)
        || string.Equals(jobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase);

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        var input = Deserialize(job.InputJson);
        var clip = await db.MovieClips.Include(item => item.MovieProject).FirstOrDefaultAsync(item => item.Id == input.MovieClipId && item.MovieProjectId == input.MovieProjectId, cancellationToken)
            ?? throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false, "The movie clip could not be found.");
        // A recovered worker may legitimately see an unlinked clip while the
        // original queue request is still publishing its job. It must never
        // submit or poll a paid operation for a clip already owned by another
        // job or belonging to a different workspace.
        if (clip.MovieProject.WorkspaceId != job.WorkspaceId
            || (clip.GenerationJobId.HasValue && clip.GenerationJobId.Value != job.Id))
            throw new MovieVideoProviderException(
                GenerationJobErrorCodes.MovieGenerationFailed, false,
                "The video job no longer owns its clip and workspace. Reconcile the job before retrying.");
        // Resolve prior work before applying fresh-submission admission rules.
        // A recovered paid task remains bound to its original clip/provider and
        // must be polled rather than rejected by newer quote metadata.
        var priorExecution = await db.MovieVideoProviderExecutions.AsNoTracking()
            .FirstOrDefaultAsync(item => item.GenerationJobId == job.Id, cancellationToken);
        if (priorExecution is not null && priorExecution.MovieClipId != clip.Id)
            throw new MovieVideoProviderException(
                GenerationJobErrorCodes.MovieGenerationFailed, false,
                "The video execution no longer matches its original clip. Reconcile the job before retrying.");
        var hasSubmittedProviderJob = !string.IsNullOrWhiteSpace(priorExecution?.ProviderJobId);
        var hasPriorSubmissionMarker = priorExecution?.AttemptCount > 0;
        var executionProvider = input.RoutingRevision.HasValue && input.RoutingRevision == job.ProviderRoutingRevision
            && providerRegistry != null && (input.ApprovedFrameAssetId.HasValue ||
                (input.Operation == MovieStudioOperations.QuickMovie && MovieOutputProfile.Find(input.SelectedProviderKey) != null))
            ? providerRegistry.Resolve(input.SelectedProviderKey) : provider;
        if (priorExecution is not null
            && !string.Equals(priorExecution.ProviderKey, executionProvider.Key, StringComparison.OrdinalIgnoreCase))
        {
            // Only a durable provider job id authorizes adapter recovery. Route
            // that read-only poll/retrieve to the recorded adapter; an unsubmitted
            // attempt never changes providers or becomes a fresh submission.
            if (!hasSubmittedProviderJob || providerRegistry is null)
                throw new MovieVideoProviderException(
                    GenerationJobErrorCodes.MovieProviderUnavailable, false,
                    "This video job belongs to another provider. Restore the original provider or reconcile its execution.");
            var originalProvider = providerRegistry.Resolve(priorExecution.ProviderKey);
            if (!originalProvider.IsAvailable
                || !string.Equals(originalProvider.Key, priorExecution.ProviderKey, StringComparison.OrdinalIgnoreCase))
                throw new MovieVideoProviderException(
                    GenerationJobErrorCodes.MovieProviderUnavailable, false,
                    "The original video provider is unavailable for read-only recovery.");
            executionProvider = originalProvider;
        }
        // Recreate the approved shot's model-specific adapter for both submission
        // and polling. The pinned provider/model and cost intent are checked below.
        if (input.SourceProductionVersionId.HasValue && input.SelectedProviderModelKey is not null
            && input.Operation == MovieStudioOperations.SceneClip)
            executionProvider = executionProvider.ForProductionProfile(input.TargetResolution, input.QualityTier);

        // Provider availability is an independent service condition, not a price
        // intent failure. Preserve the stable provider-disabled error before
        // requiring trusted quote fields for fresh submissions.
        if (!executionProvider.IsAvailable
            || !executionProvider.SupportedOperations.Contains(input.Operation, StringComparer.OrdinalIgnoreCase))
            throw new MovieProviderUnavailableException(wasDispatched: hasSubmittedProviderJob || hasPriorSubmissionMarker);
        // Shot-execution persists the canonical take before queueing the job.
        // Recover the narrow job-commit/link-save crash window only when that
        // take proves it was created for this exact queued input. Never submit
        // a paid provider request for an unlinked or mismatched shot candidate.
        await EnsureShotExecutionTakeLinkedAsync(job, input, clip, cancellationToken);
        if (!hasSubmittedProviderJob)
        {
            // Public generic-job JSON cannot bind a trusted cost estimate. Every
            // fresh paid submission therefore needs a server-persisted USD amount
            // and the provider/model selected by the internal Movie admission path.
            // Missing quote fields do not prove a row is historical; only a durable
            // provider job id qualifies for read-only recovery above.
            if (job.EstimatedProviderCostKnown != true
                || job.EstimatedProviderCostUsd is not { } estimatedProviderCostUsd
                || estimatedProviderCostUsd < 0m
                || !MovieClipPricedIntent.HasCompleteSelectedPricingProvider(input))
            {
                await executions.MarkFailedAsync(job.Id, job.ConcurrencyToken,
                    GenerationJobErrorCodes.MovieProviderUnsupportedRequest, CancellationToken.None);
                throw new MovieVideoProviderException(
                    GenerationJobErrorCodes.MovieProviderUnsupportedRequest,
                    false,
                    "A fresh Movie video submission requires a trusted USD estimate and selected provider/model.");
            }
            // A new priced job must not silently move to another provider or
            // model after admission. Existing provider tasks remain bound to
            // their recorded adapter and are read-only polled.
            if (!string.IsNullOrWhiteSpace(input.SelectedProviderKey)
                && !string.Equals(input.SelectedProviderKey, executionProvider.Key, StringComparison.OrdinalIgnoreCase))
                throw new MovieVideoProviderException(
                    GenerationJobErrorCodes.MovieProviderUnavailable, false,
                    "The selected video provider changed since this job was queued. Restore the original provider or reconcile the job.");
            if (!string.IsNullOrWhiteSpace(input.SelectedProviderModelKey)
                && !string.Equals(
                    MovieStudioHelpers.Clean(input.SelectedProviderModelKey),
                    MovieStudioHelpers.Clean(executionProvider.SceneClipPricingModelKey),
                    StringComparison.OrdinalIgnoreCase))
            {
                await executions.MarkFailedAsync(job.Id, job.ConcurrencyToken,
                    GenerationJobErrorCodes.MovieProviderUnsupportedRequest, CancellationToken.None);
                throw new MovieVideoProviderException(
                    GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false,
                    "The selected video model changed since this job was queued. Restore the quoted model or reconcile the job.");
            }
            if (string.Equals(input.Operation, MovieStudioOperations.SceneClip, StringComparison.OrdinalIgnoreCase))
            {
                var intent = MovieClipPricedIntent.FromInput(input, clip.MovieProject.QualityLevel);
                if (!MovieClipPricedIntent.HasCompletePricedProfile(input)
                    || !string.IsNullOrWhiteSpace(input.MasterResolution)
                    || intent.UpscalingRequested
                    || !executionProvider.SupportsSceneClipCostIntent(
                        intent.SourceResolution,
                        intent.TargetResolution,
                        intent.QualityTier,
                        intent.ProcessingPath,
                        input.DurationSeconds,
                        input.AspectRatio))
                {
                    await executions.MarkFailedAsync(job.Id, job.ConcurrencyToken,
                        GenerationJobErrorCodes.MovieProviderUnsupportedRequest, CancellationToken.None);
                    throw new MovieVideoProviderException(
                        GenerationJobErrorCodes.MovieProviderUnsupportedRequest,
                        false,
                        "The selected video provider cannot honor the priced scene-clip profile.");
                }
            }
        }
        // Enforce the same fail-closed scene/shot capabilities at execution time.
        // Older queued jobs and other admission routes must not bypass the
        // provider's priced-output contract or submit unsupported paid work.
        // This check intentionally precedes execution-record creation.
        if ((string.Equals(input.Operation, MovieStudioOperations.SceneClip, StringComparison.OrdinalIgnoreCase)
            && (executionProvider.SceneClipDurationRange is not { } range
                || !range.Supports(input.DurationSeconds)
                || input.UpscalingRequested
                // Distinct frame and multi-reference input requires explicit
                // provider capability; all current adapters fail closed here.
                // SourceImageUri selects an image-to-video mode and is not
                // covered by the base scene-clip cost intent.
                || (!string.IsNullOrWhiteSpace(input.SourceImageUri)
                    && !executionProvider.SupportsSceneClipSourceImageCostIntent)
                || (!executionProvider.SupportsSceneClipFrameReferences
                    && (!string.IsNullOrWhiteSpace(input.FirstFrameImageUri)
                        || !string.IsNullOrWhiteSpace(input.LastFrameImageUri)
                        || input.ReferenceImages is { Count: > 0 }))
                // Older queued jobs can predate admission guards. Include
                // required continuity, scene and shot JSON in the lower bound:
                // an apparently short description may still carry structured
                // direction too large to send. Reject before recording or
                // attempting an irreversible potentially billable submission.
                || !MovieProductionPrompt.FitsExecution(executionProvider, input)
                // The neutral request carries a separate master output tier, but
                // no scene-clip adapter declares a verified mastering step.
                // Never silently drop an older queued job's mastering intent.
                || !string.IsNullOrWhiteSpace(input.MasterResolution)
                || !executionProvider.SupportsSceneClipCostIntent(
                    input.SourceResolution ?? string.Empty,
                    input.TargetResolution ?? string.Empty,
                    input.QualityTier ?? string.Empty,
                    input.ProcessingPath ?? string.Empty,
                    input.AspectRatio)))
            || (!string.IsNullOrWhiteSpace(input.ReferencePackageJson)
                && !executionProvider.SupportsReferencePackageCostIntent))
        {
            // A prior worker may already have submitted a provider operation.
            // Continue polling that *existing* job instead of abandoning paid
            // work remotely. Never permit a new unsupported submission.
            var submittedProviderJobId = await db.MovieVideoProviderExecutions.AsNoTracking()
                .Where(item => item.GenerationJobId == job.Id)
                .Select(item => item.ProviderJobId)
                .FirstOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(submittedProviderJobId))
            {
                // Admission on older paths may have persisted a queued clip.
                // Fail that clip/take under this worker claim without leaving
                // a speculative provider-execution record or a remote job.
                await executions.MarkFailedAsync(job.Id, job.ConcurrencyToken,
                    GenerationJobErrorCodes.MovieProviderUnsupportedRequest, CancellationToken.None);
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
            }
        }

        var request = new MovieVideoGenerationRequest(
            input.Operation,
            job.Id,
            input.MovieProjectId,
            input.MovieClipId,
            input.MovieSceneId,
            input.MovieShotId,
            input.Description,
            input.DurationSeconds,
            input.AspectRatio,
            input.Style,
            input.Language,
            input.AdditionalInstructions,
            input.ContinuityGuideJson,
            input.SceneJson,
            input.ShotJson,
            input.SourceImageUri,
            input.ContinuationProviderJobId,
            input.WorldContextJson,
            input.ReferencePackageJson,
            input.SourceResolution,
            input.MasterResolution,
            input.ProcessingPath,
            input.UpscalingRequested,
            input.FirstFrameImageUri,
            input.LastFrameImageUri,
            input.ReferenceImages,
            input.TargetResolution,
            input.QualityTier,
            CharacterContinuityJson: input.CharacterContinuityJson,
            SelectedProviderKey: input.SelectedProviderKey,
            SelectedProviderModelKey: input.SelectedProviderModelKey,
            ExpectedPriceIntent: input.ExpectedPriceIntent,
            QuoteFingerprint: input.QuoteFingerprint,
            ProductionShotPrompt: input.ProductionShotPrompt, ApprovedFrameAssetId: input.ApprovedFrameAssetId, GenerateAudio: input.GenerateAudio);
        var execution = await executions.GetOrCreateAsync(job, clip.Id, executionProvider.Key, cancellationToken);
        // A persisted provider id belongs to the original adapter. After a
        // configuration change, polling or cancelling it through another adapter
        // can misroute a paid operation; even an unsubmitted execution must not
        // silently change the priced provider. Reconcile with the original
        // adapter instead of sending a second request.
        // The execution record is durably owned by one canonical clip. A
        // recovered job whose input points to a different clip must not poll
        // an earlier paid task or publish its output under the wrong clip.
        if (execution.MovieClipId != clip.Id)
            throw new MovieVideoProviderException(
                GenerationJobErrorCodes.MovieGenerationFailed, false,
                "The video execution no longer matches its original clip. Reconcile the job before retrying.");
        if (!string.Equals(execution.ProviderKey, executionProvider.Key, StringComparison.OrdinalIgnoreCase))
            throw new MovieVideoProviderException(
                GenerationJobErrorCodes.MovieProviderUnavailable, false,
                "This video job belongs to another provider. Restore the original provider or reconcile its execution.");
        var started = Stopwatch.GetTimestamp();
        var providerOperationMayBeActive = !string.IsNullOrWhiteSpace(execution.ProviderJobId);
        var submittedHere = false;
        byte[]? referenceAudio = null;
        progress.Report(5);

        try
        {
            if (string.IsNullOrWhiteSpace(execution.ProviderJobId))
            {
                var approvedProduction = GenerationJobPublicationContract.ReadMarker(job.InputJson).IsApprovedMovieProduction;
                if (input.ApprovedFrameAssetId.HasValue && !approvedProduction)
                    throw MovieApprovedRenderFrame.Missing();
                if (approvedProduction)
                {
                    if (input.ApprovedFrameAssetId is not Guid approvedId || input.MovieShotId is not Guid shotId
                        || !executionProvider.SupportsApprovedProductionFrame || string.IsNullOrWhiteSpace(input.ProductionShotPrompt)
                        || frameAssets is null || frameStorage is null
                        || await MovieApprovedRenderFrame.ResolveAsync(db, clip.MovieProject, shotId, input.SourceProductionVersionId, cancellationToken) != approvedId)
                        throw MovieApprovedRenderFrame.Missing();
                    var image = await MovieApprovedRenderFrame.ReadAsync(frameAssets, frameStorage, job.CreatedByUserId, approvedId, clip.MovieProject, cancellationToken,
                        executionProvider is SeedanceMovieVideoProvider ? assembly?.Value : null);
                    request = request with { SourceImageUri = image };
                }
                // A legacy draft must never send an automatic speech request.
                if (input.GenerateAudio || (input.ProductionDialogue != null && !approvedProduction) ||
                    (input.SoundLayers != null && (assembly == null || frameAssets == null || frameStorage == null)))
                    throw new MovieVideoProviderException("DIALOGUE_APPROVAL_REQUIRED", false);
                if (input.Operation == MovieStudioOperations.QuickMovie && clip.MovieProject.OutputSettingsJson != null)
                {
                    var plan = JsonSerializer.Deserialize<MovieOutputSettings>(clip.MovieProject.OutputSettingsJson);
                    if (plan is not { Valid: true } || (input.SoundLayers != null && input.SoundLayers !=
                        MovieLayerMix.From(plan, clip.MovieProject.Description + " " + clip.MovieProject.AdditionalInstructions))
                        || plan.Voiceover != (input.QuickDialogue is { Length: > 0 })
                        || frameAssets == null || frameStorage == null || assembly == null)
                        throw new MovieVideoProviderException("DIALOGUE_APPROVAL_REQUIRED", false);
                }
                MovieAssemblyDialogueCue[]? approvedCues = null;
                if (input.Operation == MovieStudioOperations.QuickMovie && input.QuickDialogue != null)
                {
                    var speech = await QuickMovieSpeech.ReviewAsync(db, clip.MovieProjectId, input.DurationSeconds, cancellationToken);
                    if (!speech.Recorded || speech.Revision != input.SpeechRevision || speech.Cues == null ||
                        !speech.Cues.SequenceEqual(input.QuickDialogue) || input.GenerateAudio ||
                        frameAssets == null || frameStorage == null || assembly == null)
                        throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false,
                            "The approved recordings changed. Review the voice and cost again.");
                    approvedCues = speech.Cues;
                }
                // Legacy picture-only jobs can precede audio editing. Recheck all production renders and cast-bound jobs.
                if (input.MovieShotId is Guid spokenShot && (approvedProduction || input.SoundLayers != null || input.GenerateAudio ||
                    input.SpeechRevision != null || await MovieSpeech.HasCastAsync(db, spokenShot, input.MovieProjectId, cancellationToken)))
                {
                    var spoken = await db.MovieShots.AsNoTracking().Include(s => s.Scene).ThenInclude(s => s.MovieProject)
                        .SingleOrDefaultAsync(s => s.Id == spokenShot && s.Scene.MovieProjectId == input.MovieProjectId, cancellationToken);
                    if (spoken == null) throw MovieApprovedRenderFrame.Missing();
                    var layers = approvedProduction || input.SoundLayers != null
                        ? MovieLayerMix.ForShot(spoken.Scene.MovieProject, spoken) : null;
                    var speech = await MovieLayerMix.PerformanceAsync(db, spoken, layers, cancellationToken);
                    if (layers != input.SoundLayers || (layers != null &&
                        !(speech.Cues ?? []).SequenceEqual(input.ProductionDialogue ?? [])))
                        throw new MovieVideoProviderException("DIALOGUE_APPROVAL_REQUIRED", false);
                    if (speech.Error != null || speech.Revision != input.SpeechRevision || (speech.NativeApproved && !input.GenerateAudio))
                        throw new MovieVideoProviderException("DIALOGUE_APPROVAL_REQUIRED", false);
                    // Avoid a second voice in the bed when preview and assembly mix in the selected assets.
                    if (speech.Recorded) request = request with { GenerateAudio = false };
                    if (approvedProduction) approvedCues = speech.Cues;
                }
                if (input.SyncDialogue is { } sync)
                {
                    if (executionProvider.Key != "sand" || approvedCues == null || !approvedCues.SequenceEqual(sync)
                        || request.GenerateAudio || frameAssets == null || frameStorage == null || assembly == null)
                        throw new MovieVideoProviderException("DIALOGUE_APPROVAL_REQUIRED", false);
                    referenceAudio = await MovieVoiceTiming.ReferenceAsync(job.CreatedByUserId, clip.MovieProject,
                        input.DurationSeconds, sync, frameAssets, frameStorage, assembly.Value, cancellationToken);
                    request = request with { VoiceReferenceData = "data:audio/wav;base64," + Convert.ToBase64String(referenceAudio) };
                }
                // Persist the irreversible submit attempt before any outbound call.
                // A fresh worker can poll a known provider id but cannot safely
                // re-submit after an ambiguous crash or lost HTTP response.
                await executions.MarkSubmissionAttemptAsync(
                    execution, job.ConcurrencyToken, cancellationToken);
                // A generation submit may have reached a billable provider even if
                // its HTTP response was lost. Without a provider-confirmed
                // idempotency contract, retrying here could create a second task.
                // Retry only status polls and output retrieval, never submit.
                MovieVideoSubmission submission;
                try
                {
                    submission = await executionProvider.SubmitAsync(request, cancellationToken);
                }
                catch (MovieVideoProviderException exception) when (exception.IsTransient)
                {
                    // An ambiguous remote submission is not safe to retry by
                    // this worker or by any upstream transient-failure policy.
                    throw new MovieVideoProviderException(exception.Code, false);
                }
                if (string.IsNullOrWhiteSpace(submission.ProviderJobId) || submission.ProviderJobId.Length > 240)
                    throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false);
                providerOperationMayBeActive = true;
                submittedHere = true;
                await executions.PersistSubmittedAsync(execution, job.ConcurrencyToken, submission.ProviderJobId, cancellationToken);
            }

            MovieVideoProviderStatus? terminal = null;
            for (var poll = 0; poll < Math.Clamp(settings.MaxStatusPolls, 1, 10_000); poll++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await executions.TouchAsync(job.Id, job.ConcurrencyToken, cancellationToken);
                var status = await WithTransientRetriesAsync(token => executionProvider.GetStatusAsync(execution.ProviderJobId!, token), cancellationToken);
                await executions.PersistStatusAsync(execution, job.ConcurrencyToken, status, cancellationToken);
                progress.Report(Math.Clamp(10 + (int)Math.Round(status.ProgressPercent * 0.8), 10, 90));
                if (status.Status is MovieVideoProviderJobStatus.Succeeded or MovieVideoProviderJobStatus.Failed or MovieVideoProviderJobStatus.Cancelled)
                {
                    providerOperationMayBeActive = false;
                    terminal = status;
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.StatusPollIntervalSeconds, 1, 300)), cancellationToken);
            }

            if (terminal is null)
                throw new MovieVideoProviderTimeoutException();
            if (terminal.Status == MovieVideoProviderJobStatus.Cancelled)
                throw new MovieVideoProviderCancelledException();
            if (terminal.Status == MovieVideoProviderJobStatus.Failed)
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false);

            if (MovieOutputProfile.Find(executionProvider.Key) != null)
            {
                using var delivered = JsonDocument.Parse(terminal.MetadataJson ?? "{}");
                var info = delivered.RootElement;
                if (terminal.DurationSeconds != input.DurationSeconds ||
                    !info.TryGetProperty("res",out var size) ||
                    !string.Equals(size.GetString(),input.TargetResolution == "2160p" ? "4k" : input.TargetResolution,StringComparison.OrdinalIgnoreCase) ||
                    (info.TryGetProperty("ratio",out var ratio) && ratio.GetString() is { } actual &&
                     actual != "adaptive" && actual != input.AspectRatio)) throw new MovieVideoProviderOutputException();
            }
            var output = await WithTransientRetriesAsync(token => executionProvider.RetrieveAsync(execution.ProviderJobId!, terminal, token), cancellationToken);
            var usage = new AiUsageMetadata(
                executionProvider.Key,
                output.ProviderModelKey ?? "video",
                null,
                null,
                null,
                output.EstimatedCostUsd,
                output.ActualCostUsd,
                (int)Math.Clamp(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, int.MaxValue),
                "completed",
                false,
                PricingVersion: null,
                PricingSnapshotJson: null,
                Currency: output.Currency,
                CostBasis: output.CostBasis,
                SafeMetadataJson: output.SafeMetadataJson);
            try
            {
                ValidateOutput(output);
            }
            catch (MovieVideoProviderOutputException exception)
            {
                throw new MovieVideoProviderOutputException(usage, exception);
            }
            string timing;
            (output, timing) = await FinishPictureAsync(output, input, clip.MovieProject, job.CreatedByUserId,
                job.Id, frameAssets, frameStorage, assembly?.Value, settings.MaxOutputBytes, referenceAudio,
                logger, usage, cancellationToken);
            progress.Report(92);
            var metadata = JsonSerializer.Serialize(new
            {
                assetType = AssetTypes.Video,
                contentType = output.ContentType,
                durationSeconds = output.DurationSeconds,
                voiceTiming = timing,
                movieSoundLayers = input.SoundLayers,
                referenceImageApplied = input.ApprovedFrameAssetId.HasValue || !string.IsNullOrWhiteSpace(input.SourceImageUri),
                unsupportedFeatures = new[] { "continuation" },
            });
            var artifact = new GeneratedStreamFileArtifact(
                string.IsNullOrWhiteSpace(output.FileName) ? $"movie-{job.Id:N}.mp4" : output.FileName,
                output.ContentType,
                output.SizeBytes,
                output.OpenReadAsync,
                metadata);
            var result = JsonSerializer.Serialize(new
            {
                assetType = AssetTypes.Video,
                contentType = output.ContentType,
                durationSeconds = output.DurationSeconds,
                movieClipId = clip.Id,
                continuityPreserved = true,
            });
            progress.Report(98);
            logger.LogInformation("Movie provider job completed. JobId={JobId}; ClipId={ClipId}", job.Id, clip.Id);
            return new GenerationHandlerResult(
                result,
                [new GenerationHandlerOutput(
                    GenerationJobOutputTypes.StoredFile,
                    null,
                    metadata,
                    Asset: new GeneratedAssetDescriptor(job.Title ?? "Generated movie", "Generated movie clip.", AssetTypes.Video, metadata),
                    StreamArtifact: artifact)],
                usage);
        }
        catch (OperationCanceledException exception)
        {
            // Ownership can be lost after provider submission but before the
            // provider job ID is durably persisted; cancel before rethrowing.
            if (providerOperationMayBeActive)
                await executions.CancelProviderIfOwnedAsync(job, execution, executionProvider, submittedHere, requireCancellationRequest: true, logger);
            if (exception is MovieVideoProviderCancelledException || await db.GenerationJobs.AsNoTracking()
                    .AnyAsync(row => row.Id == job.Id && row.ConcurrencyToken == job.ConcurrencyToken && row.CancellationRequested))
                await executions.MarkCancelledAsync(job.Id, job.ConcurrencyToken, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            // A provider/API failure after submission does not prove that the
            // remote operation stopped. Best-effort cancellation prevents a
            // locally failed job from leaving billable remote work running.
            if (providerOperationMayBeActive)
                await executions.CancelProviderIfOwnedAsync(job, execution, executionProvider, submittedHere, requireCancellationRequest: false, logger);
            var code = exception switch
            {
                MovieVideoProviderException providerException => providerException.Code,
                MovieVideoProviderTimeoutException => GenerationJobErrorCodes.MovieProviderTimeout,
                MovieVideoStaleWorkerException => GenerationJobErrorCodes.MovieCancelled,
                _ => GenerationJobErrorCodes.MovieGenerationFailed,
            };
            await executions.MarkFailedAsync(job.Id, job.ConcurrencyToken, code, CancellationToken.None);
            throw;
        }
    }

    private async Task<T> WithTransientRetriesAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        var maxRetries = Math.Clamp(settings.MaxTransientRetries, 0, 8);
        for (var attempt = 0; ; attempt++)
        {
            try { return await operation(cancellationToken); }
            catch (MovieVideoProviderException exception) when (exception.IsTransient && attempt < maxRetries)
            {
                var seconds = Math.Min(Math.Max(1, settings.RetryMaxDelaySeconds), Math.Max(1, settings.RetryBaseDelaySeconds) * Math.Pow(2, attempt));
                await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
            }
        }
    }

    private async Task EnsureShotExecutionTakeLinkedAsync(
        GenerationJob job,
        MovieGenerationInput input,
        MovieClip clip,
        CancellationToken cancellationToken)
    {
        // Other Movie production and selective-regeneration jobs can carry a
        // source production version/reference package without creating a
        // MovieTake. The paired take markers are specific to shot execution.
        var hasShotExecutionIntent = input.TakeNumber.HasValue || input.TakeCount.HasValue;
        if (!hasShotExecutionIntent) return;
        if (input.Operation != MovieStudioOperations.SceneClip
            || input.MovieSceneId is not { } sceneId
            || input.MovieShotId is not { } shotId
            || input.SourceProductionVersionId is not { } sourceProductionVersionId
            || input.TakeCount is not { } takeCount
            || input.TakeNumber is not { } takeNumber
            || takeCount is < 1 or > 8
            || takeNumber < 1 || takeNumber > takeCount
            || clip.MovieSceneId != sceneId
            || clip.MovieShotId != shotId
            || clip.DurationSeconds != input.DurationSeconds)
        {
            await executions.MarkFailedAsync(job.Id, job.ConcurrencyToken,
                GenerationJobErrorCodes.MovieProviderUnsupportedRequest, CancellationToken.None);
            throw new MovieVideoProviderException(
                GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false,
                "The queued shot-execution candidate is missing its canonical target identity.");
        }

        var take = await db.MovieTakes.SingleOrDefaultAsync(
            item => item.MovieShotId == shotId && item.MovieClipId == clip.Id,
            cancellationToken);
        if (take is null
            || (take.GenerationJobId.HasValue && take.GenerationJobId.Value != job.Id)
            || (clip.GenerationJobId.HasValue && clip.GenerationJobId.Value != job.Id)
            || take.QualityLevel != input.QualityTier
            || take.Status is not (MovieTakeStatuses.Queued or MovieTakeStatuses.Running)
            || !HasMatchingShotTakeMetadata(take.MetadataJson, job, input, sourceProductionVersionId, takeNumber, takeCount))
        {
            await executions.MarkFailedAsync(job.Id, job.ConcurrencyToken,
                GenerationJobErrorCodes.MovieProviderUnsupportedRequest, CancellationToken.None);
            throw new MovieVideoProviderException(
                GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false,
                "The queued shot-execution candidate could not be linked safely. Reconcile the candidate before retrying.");
        }

        take.GenerationJobId = job.Id;
        clip.GenerationJobId = job.Id;
        await db.SaveChangesAsync(cancellationToken);
        await executions.MarkRunningAsync(job.Id, job.ConcurrencyToken, cancellationToken);
    }

    private static bool HasMatchingShotTakeMetadata(
        string? metadataJson,
        GenerationJob job,
        MovieGenerationInput input,
        Guid sourceProductionVersionId,
        int takeNumber,
        int takeCount)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return false;
        try
        {
            using var metadata = JsonDocument.Parse(metadataJson);
            var root = metadata.RootElement;
            var execution = root.TryGetProperty("execution", out var executionValue)
                && executionValue.ValueKind == JsonValueKind.String
                ? executionValue.GetString()
                : null;
            var sourceId = root.TryGetProperty("sourceProductionVersionId", out var sourceValue)
                && sourceValue.ValueKind == JsonValueKind.String
                && Guid.TryParse(sourceValue.GetString(), out var parsedSourceId)
                ? parsedSourceId
                : Guid.Empty;
            var storedTakeNumber = root.TryGetProperty("takeNumber", out var takeNumberValue)
                && takeNumberValue.TryGetInt32(out var parsedTakeNumber)
                ? parsedTakeNumber
                : 0;
            var storedTakeCount = root.TryGetProperty("takeCount", out var takeCountValue)
                && takeCountValue.TryGetInt32(out var parsedTakeCount)
                ? parsedTakeCount
                : 0;
            var storedKey = root.TryGetProperty("idempotencyKey", out var keyValue)
                && keyValue.ValueKind == JsonValueKind.String
                ? keyValue.GetString()
                : null;
            var storedInputFingerprint = root.TryGetProperty("queuedInputFingerprint", out var fingerprintValue)
                && fingerprintValue.ValueKind == JsonValueKind.String
                ? fingerprintValue.GetString()
                : null;

            return string.Equals(execution, MovieShotExecutionOperations.ImageToVideo, StringComparison.Ordinal)
                && sourceId == sourceProductionVersionId
                && storedTakeNumber == takeNumber
                && storedTakeCount == takeCount
                && string.Equals(storedKey, job.IdempotencyKey, StringComparison.Ordinal)
                && string.Equals(storedInputFingerprint, MovieShotExecutionIntentFingerprint.Compute(job.InputJson), StringComparison.Ordinal)
                && input.TakeNumber == takeNumber
                && input.TakeCount == takeCount;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static MovieGenerationInput Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<MovieGenerationInput>(json)
                ?? throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false);
        }
        catch (JsonException)
        {
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false);
        }
    }

    internal static async Task<(MovieVideoProviderOutput Output, string Timing)> FinishPictureAsync(
        MovieVideoProviderOutput output, MovieGenerationInput input, MovieProject movie, Guid actor, Guid jobId,
        IAssetService? frameAssets, Taslim.Api.Files.IFileStorageService? frameStorage, MovieFinalAssemblyOptions? assembly,
        long maxBytes, byte[]? referenceAudio, ILogger? logger, AiUsageMetadata? usage, CancellationToken cancellationToken)
    {
        var timing = "off";
        // Only an owner-authorized reference is sent off-site. Other routes
        // compare the finished picture to the approved take on this worker.
        var dialogue = input.QuickDialogue ?? input.ProductionDialogue;
        if ((input.SyncDialogue ?? dialogue) is { Length: > 0 and <= 24 } synced && assembly != null &&
            frameAssets != null && frameStorage != null)
        {
            timing = input.SyncDialogue != null ? "reference" : "script";
            try
            {
                referenceAudio ??= await MovieVoiceTiming.ReferenceAsync(actor, movie,
                    input.DurationSeconds, synced, frameAssets, frameStorage, assembly, cancellationToken);
                var aligned = await MovieVoiceTiming.AlignAsync(output, referenceAudio, input.DurationSeconds,
                    assembly, maxBytes, cancellationToken);
                if (aligned != null) { output = aligned; timing = "picture-adjusted"; }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning("Picture timing skipped for job {JobId} ({Reason})", jobId, ex.GetType().Name);
            }
        }
        if (input.SoundLayers != null || (input.Operation == MovieStudioOperations.QuickMovie &&
            (input.QuickDialogue != null || movie.OutputSettingsJson != null)))
        {
            try
            {
                var cues = dialogue ?? [];
                if (cues.Length > 24 || frameAssets == null || frameStorage == null || assembly == null)
                    throw new MovieVideoProviderOutputException();
                output = await QuickMovieSpeech.MixAsync(output, cues, movie, frameAssets,
                    frameStorage, assembly, maxBytes, cancellationToken,
                    input.SoundLayers, input.DurationSeconds, actor);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (usage != null) throw new MovieVideoProviderOutputException(usage, ex);
                throw;
            }
        }
        return (output, timing);
    }

    private void ValidateOutput(MovieVideoProviderOutput output)
    {
        if (output.SizeBytes <= 0 || output.SizeBytes > Math.Min(2L * 1024 * 1024 * 1024, Math.Max(1, settings.MaxOutputBytes)))
            throw new MovieVideoProviderOutputException();
        if (!output.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            throw new MovieVideoProviderOutputException();
        if (string.IsNullOrWhiteSpace(output.FileName) || output.FileName.Length > 255)
            throw new MovieVideoProviderOutputException();
        // A clip cannot enter the ready state without measured temporal evidence.
        // Otherwise downstream timeline/QC work silently trusts the requested
        // duration even when the provider returned no usable duration.
        if (output.DurationSeconds is null or <= 0 or > 3_600)
            throw new MovieVideoProviderOutputException();
    }
}
