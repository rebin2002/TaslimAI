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

public sealed class MovieVideoExecutionStore(TaslimDbContext db, IOptions<MovieVideoOptions> options)
{
    private readonly MovieVideoOptions settings = options.Value;
    private const string ApprovedProductionClaimEvent = "provider_submission_claimed";
    private const string SubmissionClaimConflictCode = "MOVIE_PRODUCTION_SUBMISSION_CLAIM_CONFLICT";

    public async Task<MovieVideoProviderExecution> GetOrCreateAsync(GenerationJob job, Guid movieClipId, string providerKey, CancellationToken cancellationToken)
    {
        // Later status transitions use fenced, set-based updates. Keep their working copy untracked.
        var existing = await db.MovieVideoProviderExecutions.AsNoTracking().FirstOrDefaultAsync(item => item.GenerationJobId == job.Id, cancellationToken);
        if (existing is not null) return existing;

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

    public async Task BeginSubmissionAttemptAsync(MovieVideoProviderExecution execution, Guid concurrencyToken, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var armed = await db.MovieVideoProviderExecutions
            .Where(item => item.Id == execution.Id
                && item.GenerationJobId == execution.GenerationJobId
                && item.ProviderJobId == null
                && item.AttemptCount == 0
                && item.GenerationJob.Status == GenerationJobStatus.Running
                && item.GenerationJob.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MovieVideoExecutionStatuses.SubmissionInFlight)
                .SetProperty(item => item.AttemptCount, item => item.AttemptCount + 1)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (armed == 0)
        {
            var stillOwned = await db.MovieVideoProviderExecutions.AsNoTracking()
                .AnyAsync(item => item.Id == execution.Id
                    && item.GenerationJobId == execution.GenerationJobId
                    && item.GenerationJob.Status == GenerationJobStatus.Running
                    && item.GenerationJob.ConcurrencyToken == concurrencyToken, cancellationToken);
            if (!stillOwned) throw new MovieVideoStaleWorkerException();
            throw new MovieVideoProviderException(
                GenerationJobErrorCodes.ProviderSpendReceiptRequired,
                false,
                "A prior movie provider submission has no durable execution ID; its outcome is unknown and it will not be submitted again.");
        }

        execution.AttemptCount++;
        execution.Status = MovieVideoExecutionStatuses.SubmissionInFlight;
        execution.UpdatedAt = now;
    }

    public async Task PersistSubmittedAsync(MovieVideoProviderExecution execution, Guid concurrencyToken, string providerJobId, CancellationToken cancellationToken)
    {
        execution.ProviderJobId = providerJobId;
        var now = DateTime.UtcNow;
        await using var ownedTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var persisted = await db.MovieVideoProviderExecutions
            .Where(item => item.Id == execution.Id && item.GenerationJobId == execution.GenerationJobId
                && item.ProviderJobId == null && item.AttemptCount > 0
                && item.GenerationJob.Status == GenerationJobStatus.Running && item.GenerationJob.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ProviderJobId, providerJobId)
                .SetProperty(item => item.Status, MovieVideoExecutionStatuses.Queued)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (persisted == 0) throw new MovieVideoStaleWorkerException();
        var hasRootAttempt = await db.GenerationProviderAttempts.AsNoTracking()
            .AnyAsync(item => item.GenerationJobId == execution.GenerationJobId
                && item.JobConcurrencyToken == concurrencyToken, cancellationToken);
        if (hasRootAttempt)
        {
            var attached = await db.GenerationProviderAttempts
                .Where(item => item.GenerationJobId == execution.GenerationJobId
                    && item.JobConcurrencyToken == concurrencyToken
                    && item.Status == GenerationProviderAttemptStatus.Started
                    && (item.ProviderExecutionId == null || item.ProviderExecutionId == providerJobId))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.ProviderExecutionId, providerJobId), cancellationToken);
            if (attached == 0) throw new MovieVideoStaleWorkerException();
        }
        await db.MovieClips.Where(item => item.Id == execution.MovieClipId && db.GenerationJobs.Any(job => job.Id == execution.GenerationJobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MovieClipStatuses.Generating)
                .SetProperty(item => item.ProviderKey, execution.ProviderKey)
                .SetProperty(item => item.ProviderClipId, providerJobId)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (ownedTransaction is not null) await ownedTransaction.CommitAsync(cancellationToken);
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
    ILogger<MovieVideoGenerationJobHandler> logger) : IGenerationJobHandler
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
        if (!provider.IsAvailable || !provider.SupportedOperations.Contains(input.Operation, StringComparer.OrdinalIgnoreCase))
            throw new MovieProviderUnavailableException(wasDispatched: false);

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
            input.ReferenceImages);
        var execution = await executions.GetOrCreateAsync(job, clip.Id, provider.Key, cancellationToken);
        var started = Stopwatch.GetTimestamp();
        var providerOperationMayBeActive = !string.IsNullOrWhiteSpace(execution.ProviderJobId);
        progress.Report(5);

        try
        {
            if (string.IsNullOrWhiteSpace(execution.ProviderJobId))
            {
                await executions.BeginSubmissionAttemptAsync(execution, job.ConcurrencyToken, cancellationToken);
                // Submission is a one-shot billable POST. A timeout or lost response is
                // ambiguous; only a provider-issued execution ID can resume polling.
                var submission = await provider.SubmitAsync(request, cancellationToken);
                if (string.IsNullOrWhiteSpace(submission.ProviderJobId) || submission.ProviderJobId.Length > 240)
                    throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false);
                providerOperationMayBeActive = true;
                await executions.PersistSubmittedAsync(execution, job.ConcurrencyToken, submission.ProviderJobId, cancellationToken);
            }

            MovieVideoProviderStatus? terminal = null;
            for (var poll = 0; poll < Math.Clamp(settings.MaxStatusPolls, 1, 10_000); poll++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await executions.TouchAsync(job.Id, job.ConcurrencyToken, cancellationToken);
                var status = await WithTransientRetriesAsync(token => provider.GetStatusAsync(execution.ProviderJobId!, token), cancellationToken);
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

            var output = await WithTransientRetriesAsync(token => provider.RetrieveAsync(execution.ProviderJobId!, terminal, token), cancellationToken);
            var usage = new AiUsageMetadata(
                provider.Key,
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
            progress.Report(92);
            var metadata = JsonSerializer.Serialize(new
            {
                assetType = AssetTypes.Video,
                contentType = output.ContentType,
                durationSeconds = output.DurationSeconds,
                referenceImageApplied = !string.IsNullOrWhiteSpace(input.SourceImageUri),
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
                await MovieVideoProviderCleanup.TryCancelAsync(provider, execution.ProviderJobId, job.Id, logger);
            if (exception is MovieVideoStaleWorkerException) throw;
            await executions.MarkCancelledAsync(job.Id, job.ConcurrencyToken, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            // A provider/API failure after submission does not prove that the
            // remote operation stopped. Best-effort cancellation prevents a
            // locally failed job from leaving billable remote work running.
            if (providerOperationMayBeActive)
                await MovieVideoProviderCleanup.TryCancelAsync(provider, execution.ProviderJobId, job.Id, logger);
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
