using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies.AdaptiveResolution;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

/// <summary>
/// Durable orchestration states are intentionally separate from provider states. The
/// generation job remains the durable execution record; this state machine defines the
/// allowed movie-production hand-offs around that record.
/// </summary>
public enum MovieProductionOrchestrationState
{
    Requested,
    Validated,
    Queued,
    Running,
    QualityControlPending,
    Succeeded,
    Failed,
    CancellationRequested,
    Cancelled,
}

public static class MovieProductionOrchestrationStateMachine
{
    private static readonly IReadOnlyDictionary<MovieProductionOrchestrationState, IReadOnlySet<MovieProductionOrchestrationState>> Transitions =
        new Dictionary<MovieProductionOrchestrationState, IReadOnlySet<MovieProductionOrchestrationState>>
        {
            [MovieProductionOrchestrationState.Requested] = new HashSet<MovieProductionOrchestrationState> { MovieProductionOrchestrationState.Validated, MovieProductionOrchestrationState.Failed, MovieProductionOrchestrationState.Cancelled },
            [MovieProductionOrchestrationState.Validated] = new HashSet<MovieProductionOrchestrationState> { MovieProductionOrchestrationState.Queued, MovieProductionOrchestrationState.Failed, MovieProductionOrchestrationState.Cancelled },
            [MovieProductionOrchestrationState.Queued] = new HashSet<MovieProductionOrchestrationState> { MovieProductionOrchestrationState.Running, MovieProductionOrchestrationState.CancellationRequested, MovieProductionOrchestrationState.Failed, MovieProductionOrchestrationState.Cancelled },
            [MovieProductionOrchestrationState.Running] = new HashSet<MovieProductionOrchestrationState> { MovieProductionOrchestrationState.QualityControlPending, MovieProductionOrchestrationState.Succeeded, MovieProductionOrchestrationState.CancellationRequested, MovieProductionOrchestrationState.Failed, MovieProductionOrchestrationState.Cancelled },
            [MovieProductionOrchestrationState.QualityControlPending] = new HashSet<MovieProductionOrchestrationState> { MovieProductionOrchestrationState.Succeeded, MovieProductionOrchestrationState.Failed, MovieProductionOrchestrationState.Cancelled },
            [MovieProductionOrchestrationState.CancellationRequested] = new HashSet<MovieProductionOrchestrationState> { MovieProductionOrchestrationState.Cancelled, MovieProductionOrchestrationState.Failed },
            [MovieProductionOrchestrationState.Succeeded] = new HashSet<MovieProductionOrchestrationState>(),
            [MovieProductionOrchestrationState.Failed] = new HashSet<MovieProductionOrchestrationState>(),
            [MovieProductionOrchestrationState.Cancelled] = new HashSet<MovieProductionOrchestrationState>(),
        };

    public static bool CanTransition(MovieProductionOrchestrationState from, MovieProductionOrchestrationState to) =>
        from == to || Transitions.TryGetValue(from, out var allowed) && allowed.Contains(to);

    public static void EnsureTransition(MovieProductionOrchestrationState from, MovieProductionOrchestrationState to)
    {
        if (!CanTransition(from, to))
            throw new InvalidOperationException($"Movie production orchestration cannot transition from {from} to {to}.");
    }

    public static MovieProductionOrchestrationState From(GenerationJobStatus status, bool qualityControlPending = false) =>
        qualityControlPending ? MovieProductionOrchestrationState.QualityControlPending : status switch
        {
            GenerationJobStatus.Pending => MovieProductionOrchestrationState.Requested,
            GenerationJobStatus.Queued => MovieProductionOrchestrationState.Queued,
            GenerationJobStatus.Running => MovieProductionOrchestrationState.Running,
            GenerationJobStatus.Succeeded => MovieProductionOrchestrationState.Succeeded,
            GenerationJobStatus.Failed => MovieProductionOrchestrationState.Failed,
            GenerationJobStatus.Cancelled => MovieProductionOrchestrationState.Cancelled,
            _ => MovieProductionOrchestrationState.Failed,
        };
}

public sealed record MovieProductionGenerationRequest(
    Guid MovieShotId,
    Guid ApprovedSourceVersionId,
    string? Label,
    string? Title,
    string TargetResolution = MovieResolutionTiers.P1080,
    string QualityTier = DirectorQualityLevels.Standard,
    bool ConfirmationAccepted = false,
    string? IdempotencyKey = null,
    bool AllowReferenceReadinessOverride = false,
    string? ReferenceReadinessOverrideReason = null,
    Guid? RetryOfJobId = null);

/// <summary>
/// This result is internal to the movie service boundary. It carries the canonical
/// entities needed to build the existing user-safe response without exposing routing,
/// model, prompt, or credential details.
/// </summary>
public sealed record MovieProductionOrchestrationResult(
    MovieProductionVersion Version,
    GenerationJob Job,
    MovieClip Clip,
    MovieProductionOrchestrationState State,
    string SourceResolution,
    string TargetResolution,
    string ProcessingPath,
    MovieGenerationCostEstimate CostEstimate);

public interface IMovieProductionGenerationOrchestrator
{
    Task<MovieProductionOrchestrationResult?> QueueApprovedAsync(
        Guid userId,
        MovieProductionGenerationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Cancellation and retry policy stay with the canonical generation-job lifecycle.</summary>
    Task<GenerationJobCancelResult> RequestCancellationAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default);
    Task<GenerationJob?> RetryAsync(Guid userId, Guid jobId, string idempotencyKey, CancellationToken cancellationToken = default);
}

public sealed class MovieProductionGenerationOrchestrator(
    TaslimDbContext db,
    MovieCollaborationAccess collaboration,
    IGenerationJobService jobs,
    IMovieCharacterContinuityService continuity,
    IMovieVideoProvider provider,
    IMovieGenerationCostEstimator costEstimator,
    IGenerationCostGuardrailService costGuardrails,
    IMovieProductionPreflightService productionPreflight,
    IMovieReferenceReadinessService referenceReadiness) : IMovieProductionGenerationOrchestrator
{
    public async Task<MovieProductionOrchestrationResult?> QueueApprovedAsync(
        Guid userId,
        MovieProductionGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var normalizedKey = NormalizeIdempotencyKey(request.IdempotencyKey);
        // The deferred-publication service requires a stable key. Preserve the historical
        // no-header behavior by assigning a private per-request key when the caller omitted one.
        var operationKey = normalizedKey ?? Guid.NewGuid().ToString("N");
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject).ThenInclude(item => item.Guide)
            .Include(item => item.ProductionVersions)
            .FirstOrDefaultAsync(item => item.Id == request.MovieShotId, cancellationToken);
        if (shot is null || !await collaboration.HasPermissionAsync(userId, shot.Scene.MovieProjectId, MoviePermissions.Generate, cancellationToken))
            return null;

        // Resolve and validate the raw single-clip duration before either preflight or
        // idempotency replay. A two-hour project is legal, but one oversized shot is not
        // a shorter priced clip and cannot replay a previously queued short render.
        var durationSeconds = ResolveSingleClipDuration(
            shot.DurationSeconds, shot.Scene.DurationSeconds, shot.Scene.MovieProject.DurationSeconds);
        if (normalizedKey is not null)
        {
            var replay = await FindExistingAfterConcurrentCreateAsync(
                userId, request, normalizedKey, durationSeconds, cancellationToken);
            if (replay is not null) return replay;
        }

        var source = await db.MovieProductionVersions.FirstOrDefaultAsync(
            item => item.Id == request.ApprovedSourceVersionId && item.MovieShotId == request.MovieShotId,
            cancellationToken);
        var workflowError = MovieProductionWorkflow.ValidateVersionCreation(MovieProductionStages.ProductionRender, source);
        if (workflowError is not null)
            throw new MovieProductionValidationException("PRODUCTION_RENDER_INVALID", workflowError);

        var preflightResult = await productionPreflight.EvaluateAsync(
            userId,
            request.MovieShotId,
            new MovieProductionPreflightRequest(
                request.ApprovedSourceVersionId,
                request.TargetResolution,
                request.QualityTier,
                request.ConfirmationAccepted),
            cancellationToken);
        if (preflightResult is null)
            return null;
        if (!preflightResult.CanProceed)
            throw new MovieProductionValidationException(
                preflightResult.RejectionCode ?? "PRODUCTION_PREFLIGHT_REQUIRED",
                preflightResult.RejectionMessage ?? preflightResult.Summary);

        await referenceReadiness.EnsureCanGenerateAsync(
            userId,
            shot.Id,
            request.AllowReferenceReadinessOverride,
            request.ReferenceReadinessOverrideReason,
            MovieReferenceReadinessOverrideSources.ProductionRender,
            cancellationToken);

        var plan = BuildPlan(shot, request);
        var estimate = await costEstimator.EstimateAsync(
            new MovieGenerationCostRequest(
                durationSeconds,
                plan.SourceResolution,
                plan.TargetResolution,
                plan.QualityTier,
                plan.ProcessingPath),
            selectedProviderKey: provider.Key,
            cancellationToken: cancellationToken);
        var preflight = await costGuardrails.EvaluateAsync(
            userId,
            shot.Scene.MovieProject.WorkspaceId,
            shot.Scene.MovieProject.ProjectId,
            estimate.ToGenerationCostEstimate(),
            request.ConfirmationAccepted,
            cancellationToken);
        if (!preflight.CanProceed)
            throw new MovieProductionValidationException(
                preflight.RejectionCode ?? "GENERATION_CONFIRMATION_REQUIRED",
                preflight.RejectionMessage ?? "Confirm the generation cost before queueing this production request.");

        // Keep the continuity snapshot and provisional clip in one transaction. A lost
        // commit acknowledgement is resolved by reading both durable rows before cleanup.
        var snapshotProjection = await continuity.BuildSnapshotForTargetAsync(
            shot.Scene.MovieProjectId,
            shot.Scene.Id,
            shot.Id,
            persist: false,
            cancellationToken);
        var now = DateTime.UtcNow;
        var snapshotEntity = new MovieCharacterContinuitySnapshot
        {
            Id = Guid.NewGuid(),
            MovieProjectId = shot.Scene.MovieProjectId,
            MovieSceneId = shot.Scene.Id,
            MovieShotId = shot.Id,
            Version = (await db.MovieCharacterContinuitySnapshots
                .Where(item => item.MovieProjectId == shot.Scene.MovieProjectId
                    && item.MovieSceneId == shot.Scene.Id && item.MovieShotId == shot.Id)
                .MaxAsync(item => (int?)item.Version, cancellationToken) ?? 0) + 1,
            SnapshotJson = snapshotProjection.SnapshotJson,
            SnapshotHash = snapshotProjection.SnapshotHash,
            CreatedAt = now,
        };
        var snapshot = snapshotProjection with
        {
            SnapshotId = snapshotEntity.Id,
            Version = snapshotEntity.Version,
            CreatedAt = snapshotEntity.CreatedAt,
        };
        var clip = new MovieClip
        {
            Id = Guid.NewGuid(),
            MovieProjectId = shot.Scene.MovieProjectId,
            MovieSceneId = shot.Scene.Id,
            MovieShotId = shot.Id,
            Status = MovieClipStatuses.Queued,
            DurationSeconds = durationSeconds,
            ContinuitySnapshotJson = snapshot.SnapshotJson,
            ContinuitySnapshotId = snapshot.SnapshotId,
            ContinuitySnapshotVersion = snapshot.Version,
            ContinuitySnapshotHash = snapshot.SnapshotHash,
            CreatedAt = now,
            UpdatedAt = now,
        };
        try
        {
            await PersistProvisionalClipAndSnapshotAsync(db, snapshotEntity, clip, cancellationToken);
            snapshot = snapshot with { Version = snapshotEntity.Version };
        }
        catch
        {
            if (!await HasDurableProvisionalClipAndSnapshotAsync(db, clip.Id, snapshotEntity.Id, CancellationToken.None))
            {
                await CleanupUnlinkedRenderAsync(db, clip, snapshotEntity, CancellationToken.None);
                throw;
            }
        }

        var input = new MovieGenerationInput(
            MovieStudioOperations.SceneClip,
            shot.Scene.MovieProjectId,
            clip.Id,
            shot.Scene.Id,
            shot.Id,
            string.IsNullOrWhiteSpace(request.Title) ? shot.Scene.MovieProject.Title : request.Title.Trim(),
            durationSeconds,
            shot.Scene.MovieProject.AspectRatio,
            shot.Scene.MovieProject.Style,
            shot.Scene.MovieProject.Language,
            shot.Scene.MovieProject.AdditionalInstructions,
            shot.Scene.MovieProject.Guide is null ? null : JsonSerializer.Serialize(new
            {
                shot.Scene.MovieProject.Guide.VisualLanguage,
                shot.Scene.MovieProject.Guide.CameraLanguage,
                shot.Scene.MovieProject.Guide.ColorAndLighting,
                shot.Scene.MovieProject.Guide.SoundAndNarration,
                shot.Scene.MovieProject.Guide.ContinuityRules,
            }),
            JsonSerializer.Serialize(new { shot.Scene.Title, shot.Scene.Summary, shot.Scene.DurationSeconds }),
            JsonSerializer.Serialize(new { shot.Description, shot.Purpose, shot.Subjects, shot.CameraAndFraming, shot.CameraMotion, shot.DurationSeconds }),
            null,
            null,
            null,
            null,
            source!.Id,
            null,
            null,
            null,
            plan.SourceResolution,
            plan.TargetResolution,
            plan.ProcessingPath,
            plan.QualityTier,
            snapshot.SnapshotHash);

        GenerationJob job;
        var jobRequest = new CreateGenerationJobRequest
        {
            WorkspaceId = shot.Scene.MovieProject.WorkspaceId,
            ProjectId = shot.Scene.MovieProject.ProjectId,
            JobType = GenerationJobTypes.MovieClipGenerate,
            Title = string.IsNullOrWhiteSpace(request.Title) ? shot.Scene.MovieProject.Title : request.Title.Trim(),
            InputJson = JsonSerializer.Serialize(input),
            EstimatedProviderCostUsd = estimate.MaximumAmountUsd,
            InternalCostEstimate = estimate.ToGenerationCostEstimate(),
            InternalCostEstimateJson = estimate.ToJson(),
            ConfirmationAccepted = request.ConfirmationAccepted,
        };
        try
        {
            job = await jobs.CreatePendingMovieProductionAsync(
                userId, jobRequest, operationKey, cancellationToken, requestId: null, retryOfJobId: request.RetryOfJobId);
        }
        catch
        {
            // CreatePendingMovieProductionAsync commits the job and reservation together.
            // If its commit acknowledgement was lost, recover only the durable canonical
            // row; otherwise the provisional clip/snapshot are safe to remove.
            var canonical = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(
                item => item.CreatedByUserId == userId && item.IdempotencyKey == operationKey,
                CancellationToken.None);
            if (canonical is null)
            {
                await CleanupUnlinkedRenderAsync(db, clip, snapshotEntity, CancellationToken.None);
                throw;
            }
            if (!JobTargetsClip(canonical, clip.Id))
            {
                await CleanupUnlinkedRenderAsync(db, clip, snapshotEntity, CancellationToken.None);
                return await FindExistingAfterConcurrentCreateAsync(
                    userId, request, operationKey, durationSeconds, cancellationToken);
            }
            job = canonical;
        }

        // Unique-key contenders can each persist a provisional clip before the canonical
        // pending job exists. The loser never links its clip or production version.
        if (!JobTargetsClip(job, clip.Id))
        {
            await CleanupUnlinkedRenderAsync(db, clip, snapshotEntity, CancellationToken.None);
            return await FindExistingAfterConcurrentCreateAsync(
                userId, request, operationKey, durationSeconds, cancellationToken);
        }

        var version = new MovieProductionVersion
        {
            Id = Guid.NewGuid(),
            MovieShotId = shot.Id,
            VersionNumber = shot.ProductionVersions.Count == 0 ? 1 : shot.ProductionVersions.Max(item => item.VersionNumber) + 1,
            Stage = MovieProductionStages.ProductionRender,
            Status = MovieProductionVersionStatuses.PendingApproval,
            Label = CleanBounded(request.Label, 160),
            CompositionJson = source.CompositionJson,
            StageProvenanceJson = JsonSerializer.Serialize(new
            {
                sourceVersionId = source.Id,
                action = "production_render",
                orchestrationContract = "wave4.production-generation.v1",
                qualityControlContract = MovieProductionQualityControlService.ContractVersion,
                targetResolution = plan.TargetResolution,
                processingPath = plan.ProcessingPath,
            }),
            SourceVersionId = source.Id,
            GenerationJobId = job.Id,
            CreatedByUserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
            ContinuitySnapshotId = snapshot.SnapshotId,
            ContinuitySnapshotVersion = snapshot.Version,
            ContinuitySnapshotHash = snapshot.SnapshotHash,
            ContinuitySnapshotReferenceJson = JsonSerializer.Serialize(new { snapshotId = snapshot.SnapshotId, snapshot.Version, snapshot.SnapshotHash }),
        };
        var transition = new MovieProductionStageTransition
        {
            Id = Guid.NewGuid(),
            MovieShotId = shot.Id,
            MovieProductionVersionId = version.Id,
            FromStage = shot.ProductionStage,
            ToStage = MovieProductionStages.ProductionRender,
            EventType = "created",
            SourceVersionId = source.Id,
            GenerationJobId = job.Id,
            ActorUserId = userId,
            CreatedAt = now,
            MetadataJson = version.StageProvenanceJson,
        };

        try
        {
            await using (var linkTransaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                var status = await db.GenerationJobs.AsNoTracking()
                    .Where(item => item.Id == job.Id)
                    .Select(item => (GenerationJobStatus?)item.Status)
                    .SingleOrDefaultAsync(cancellationToken);
                if (status is not (GenerationJobStatus.Pending or GenerationJobStatus.Cancelled))
                    throw new GenerationJobValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved render is no longer awaiting publication.");

                clip.GenerationJobId = job.Id;
                clip.GenerationJob = job;
                clip.Status = status == GenerationJobStatus.Cancelled ? MovieClipStatuses.Cancelled : MovieClipStatuses.Queued;
                clip.UpdatedAt = DateTime.UtcNow;
                db.MovieProductionVersions.Add(version);
                db.MovieProductionStageTransitions.Add(transition);
                shot.UpdatedAt = DateTime.UtcNow;
                await PersistProductionVersionWithRetryAsync(db, version, cancellationToken);
                await linkTransaction.CommitAsync(cancellationToken);
            }
        }
        catch
        {
            // A commit acknowledgement can be lost after PostgreSQL committed. Read the
            // complete graph before aborting; never delete or unlink a canonical render.
            if (!await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(db, job, CancellationToken.None))
            {
                await jobs.AbortPendingMovieProductionAsync(userId, job.Id, CancellationToken.None);
                await CleanupUnlinkedRenderAsync(db, clip, snapshotEntity, CancellationToken.None);
                throw;
            }
        }

        // The generation service performs its existing durable completeness check, queue
        // transition and usage/job publication in one database transaction. No worker can
        // observe the job until the version and exact stage transition above are committed.
        var published = await jobs.PublishPendingMovieProductionAsync(userId, job.Id, cancellationToken);
        if (published is null)
            throw new MovieProductionValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved render could not be published.");

        await ReconcileFastTerminalAsync(clip, job.Id, cancellationToken);
        var state = MovieProductionOrchestrationStateMachine.From(published.Status);
        return new(version, published, clip, state, plan.SourceResolution, plan.TargetResolution, plan.ProcessingPath, estimate);
    }

    public Task<GenerationJobCancelResult> RequestCancellationAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default) =>
        jobs.CancelAsync(userId, jobId, cancellationToken);

    public async Task<GenerationJob?> RetryAsync(Guid userId, Guid jobId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var sourceJob = await db.GenerationJobs.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);
        if (sourceJob is null) return null;
        if (!string.Equals(sourceJob.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
            return await jobs.RetryAsync(userId, jobId, cancellationToken, idempotencyKey);

        var marker = GenerationJobPublicationContract.ReadMarker(sourceJob.InputJson);
        if (!marker.HasMarker)
            return await jobs.RetryAsync(userId, jobId, cancellationToken, idempotencyKey);
        if (!marker.IsApprovedMovieProduction)
            throw new GenerationJobValidationException("MOVIE_JOB_TARGET_INVALID", "This movie production job cannot be retried through the approved-render workflow.");
        var sourceMovieId = MovieJobAccess.ReadMovieId(sourceJob.InputJson);
        if (!sourceMovieId.HasValue
            || !await collaboration.HasPermissionAsync(userId, sourceMovieId.Value, MoviePermissions.Generate, cancellationToken))
            return null;
        if (sourceJob.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled))
            throw new GenerationJobValidationException("RETRY_SOURCE_NOT_TERMINAL", "Only failed or cancelled jobs can be retried.");
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new GenerationJobValidationException("RETRY_IDEMPOTENCY_REQUIRED", "A retry idempotency key is required.");

        MovieGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(sourceJob.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null || !input.MovieShotId.HasValue || !input.SourceProductionVersionId.HasValue
            || !await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(db, sourceJob, cancellationToken))
            throw new GenerationJobValidationException("MOVIE_JOB_TARGET_INVALID", "The approved render retry source is incomplete.");

        var versionLabel = await db.MovieProductionVersions.AsNoTracking()
            .Where(item => item.GenerationJobId == sourceJob.Id && item.Stage == MovieProductionStages.ProductionRender)
            .Select(item => item.Label)
            .SingleOrDefaultAsync(cancellationToken);
        var queued = await QueueApprovedAsync(userId, new MovieProductionGenerationRequest(
            input.MovieShotId.Value,
            input.SourceProductionVersionId.Value,
            versionLabel,
            sourceJob.Title,
            input.TargetResolution ?? MovieResolutionTiers.P1080,
            input.QualityTier ?? DirectorQualityLevels.Standard,
            ConfirmationAccepted: false,
            IdempotencyKey: idempotencyKey,
            RetryOfJobId: sourceJob.Id), cancellationToken);
        return queued?.Job;
    }

    private async Task<MovieProductionOrchestrationResult?> FindExistingAsync(
        Guid userId,
        MovieProductionGenerationRequest request,
        string? idempotencyKey,
        int requestedClipDurationSeconds,
        CancellationToken cancellationToken)
    {
        if (idempotencyKey is null) return null;
        var existingJob = await db.GenerationJobs
            .Include(item => item.Outputs)
            .FirstOrDefaultAsync(item => item.CreatedByUserId == userId && item.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existingJob is null) return null;
        MovieGenerationInput? input = null;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(existingJob.InputJson); } catch (JsonException) { }
        var requestedTarget = string.IsNullOrWhiteSpace(request.TargetResolution) ? MovieResolutionTiers.P1080 : request.TargetResolution.Trim();
        var requestedQuality = string.IsNullOrWhiteSpace(request.QualityTier) ? DirectorQualityLevels.Standard : request.QualityTier.Trim();
        var requestedTitle = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        if (input is null
            || input.MovieShotId != request.MovieShotId
            || input.DurationSeconds != requestedClipDurationSeconds
            || input.SourceProductionVersionId != request.ApprovedSourceVersionId
            || existingJob.RetryOfJobId != request.RetryOfJobId
            || !string.Equals(input.TargetResolution, requestedTarget, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(input.QualityTier, requestedQuality, StringComparison.OrdinalIgnoreCase)
            || (requestedTitle is not null && !string.Equals(input.Description, requestedTitle, StringComparison.Ordinal)))
            throw new MovieProductionValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different production request.");
        var version = await db.MovieProductionVersions
            .Include(item => item.AssetReferences)
            .Include(item => item.GenerationJob).ThenInclude(item => item!.ProviderAttempts)
            .Include(item => item.GenerationJob).ThenInclude(item => item!.Assets)
            .FirstOrDefaultAsync(item => item.MovieShotId == request.MovieShotId && item.GenerationJobId == existingJob.Id, cancellationToken);
        var clip = await db.MovieClips.FirstOrDefaultAsync(item => item.MovieShotId == request.MovieShotId && item.GenerationJobId == existingJob.Id, cancellationToken);
        if (version is null || clip is null)
            throw new MovieProductionValidationException("IDEMPOTENCY_INCOMPLETE", "The previous production request is still being finalized; retry with the same idempotency key.");
        if (existingJob.Status == GenerationJobStatus.Pending)
        {
            existingJob = await jobs.PublishPendingMovieProductionAsync(userId, existingJob.Id, cancellationToken)
                ?? throw new MovieProductionValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved render could not be published.");
        }
        var target = input.TargetResolution ?? MovieResolutionTiers.P1080;
        var source = input.SourceResolution ?? target;
        return new(version, existingJob, clip, MovieProductionOrchestrationStateMachine.From(existingJob.Status), source, target, input.ProcessingPath ?? MovieResolutionPathKinds.Native, MovieGenerationCostEstimate.Unevaluated("idempotent_replay"));
    }

    private async Task<MovieProductionOrchestrationResult?> FindExistingAfterConcurrentCreateAsync(
        Guid userId,
        MovieProductionGenerationRequest request,
        string idempotencyKey,
        int requestedClipDurationSeconds,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 80;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return await FindExistingAsync(userId, request, idempotencyKey, requestedClipDurationSeconds, cancellationToken);
            }
            catch (MovieProductionValidationException exception)
                when (exception.Code == "IDEMPOTENCY_INCOMPLETE" && attempt + 1 < maxAttempts)
            {
                // The winning request commits the job before its version/clip
                // relationship update. Give that short, durable write window a
                // bounded replay path instead of surfacing a false incomplete error.
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
            }
        }

        return await FindExistingAsync(userId, request, idempotencyKey, requestedClipDurationSeconds, cancellationToken);
    }

    internal static bool JobTargetsClip(GenerationJob job, Guid clipId)
    {
        try
        {
            var input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson);
            return clipId != Guid.Empty && input?.MovieClipId == clipId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task PersistProvisionalClipAndSnapshotAsync(
        TaslimDbContext db,
        MovieCharacterContinuitySnapshot snapshot,
        MovieClip clip,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.MovieCharacterContinuitySnapshots.Add(snapshot);
        db.MovieClips.Add(clip);
        try
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (IsContinuitySnapshotVersionUniqueViolation(exception))
            {
                snapshot.Version = (await db.MovieCharacterContinuitySnapshots.AsNoTracking()
                    .Where(item => item.MovieProjectId == snapshot.MovieProjectId
                        && item.MovieSceneId == snapshot.MovieSceneId && item.MovieShotId == snapshot.MovieShotId)
                    .MaxAsync(item => (int?)item.Version, cancellationToken) ?? 0) + 1;
                clip.ContinuitySnapshotVersion = snapshot.Version;
                await db.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            // Dispose rolls back an uncommitted transaction. In particular, do not
            // blindly delete here: CommitAsync can report an error after the database
            // made both rows durable, which the caller resolves by readback.
            throw;
        }
    }

    private static async Task<bool> HasDurableProvisionalClipAndSnapshotAsync(
        TaslimDbContext db,
        Guid clipId,
        Guid snapshotId,
        CancellationToken cancellationToken) =>
        await db.MovieClips.AsNoTracking().AnyAsync(item => item.Id == clipId
            && item.ContinuitySnapshotId == snapshotId && item.GenerationJobId == null, cancellationToken)
        && await db.MovieCharacterContinuitySnapshots.AsNoTracking().AnyAsync(item => item.Id == snapshotId, cancellationToken);

    private static async Task CleanupUnlinkedRenderAsync(
        TaslimDbContext db,
        MovieClip clip,
        MovieCharacterContinuitySnapshot snapshot,
        CancellationToken cancellationToken)
    {
        Exception? lastFailure = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await db.MovieClips.Where(item => item.Id == clip.Id && item.GenerationJobId == null)
                    .ExecuteDeleteAsync(cancellationToken);
                var snapshotStillUsed = await db.MovieClips.AnyAsync(item => item.ContinuitySnapshotId == snapshot.Id, cancellationToken)
                    || await db.MovieProductionVersions.AnyAsync(item => item.ContinuitySnapshotId == snapshot.Id, cancellationToken);
                if (!snapshotStillUsed)
                    await db.MovieCharacterContinuitySnapshots.Where(item => item.Id == snapshot.Id)
                        .ExecuteDeleteAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                lastFailure = null;
                break;
            }
            catch (Exception exception) when (attempt < 2)
            {
                lastFailure = exception;
                // A commit acknowledgement may be lost after the delete committed. A
                // second idempotent pass resolves that uncertainty without touching a
                // clip that another durable job has since acquired.
                await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken);
            }
            catch (Exception exception)
            {
                lastFailure = exception;
            }
        }

        if (db.Entry(clip).State != EntityState.Detached) db.Entry(clip).State = EntityState.Detached;
        if (db.Entry(snapshot).State != EntityState.Detached) db.Entry(snapshot).State = EntityState.Detached;

        if (lastFailure is not null)
        {
            var stillOwned = await db.MovieClips.AsNoTracking().AnyAsync(item => item.Id == clip.Id && item.GenerationJobId != null, cancellationToken);
            var provisionalStillExists = await db.MovieClips.AsNoTracking().AnyAsync(item => item.Id == clip.Id && item.GenerationJobId == null, cancellationToken);
            var snapshotStillExists = await db.MovieCharacterContinuitySnapshots.AsNoTracking().AnyAsync(item => item.Id == snapshot.Id, cancellationToken);
            var snapshotStillReferenced = await db.MovieClips.AsNoTracking().AnyAsync(item => item.ContinuitySnapshotId == snapshot.Id, cancellationToken)
                || await db.MovieProductionVersions.AsNoTracking().AnyAsync(item => item.ContinuitySnapshotId == snapshot.Id, cancellationToken);
            if (!stillOwned && (provisionalStillExists || (snapshotStillExists && !snapshotStillReferenced)))
                throw new InvalidOperationException("The approved-render provisional clip/snapshot cleanup did not commit.", lastFailure);
        }
    }

    private static bool IsContinuitySnapshotVersionUniqueViolation(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException postgres
                && postgres.SqlState == "23505"
                && postgres.ConstraintName?.StartsWith("IX_MovieCharacterContinuitySnapshots_MovieProjectId_MovieScene", StringComparison.Ordinal) == true)
                return true;

            if (current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                && current.Message.Contains("MovieCharacterContinuitySnapshots", StringComparison.Ordinal)
                && current.Message.Contains("MovieProjectId", StringComparison.Ordinal)
                && current.Message.Contains("Version", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal static async Task PersistProductionVersionWithRetryAsync(
        TaslimDbContext db,
        MovieProductionVersion version,
        CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsVersionNumberUniqueViolation(exception))
        {
            // VersionNumber is allocated from a read of the shot graph. The unique
            // database index is the authoritative concurrency boundary when another
            // render commits between that read and this insert.
            version.VersionNumber = (await db.MovieProductionVersions.AsNoTracking()
                .Where(item => item.MovieShotId == version.MovieShotId)
                .MaxAsync(item => (int?)item.VersionNumber, cancellationToken) ?? 0) + 1;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    internal static bool IsVersionNumberUniqueViolation(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException postgres
                && postgres.SqlState == "23505"
                && (string.Equals(postgres.ConstraintName, "IX_MovieProductionVersions_MovieShotId_VersionNumber", StringComparison.Ordinal)
                    || string.Equals(postgres.ConstraintName, "IX_MovieProductionVersions_MovieShotId_VersionNumber~", StringComparison.Ordinal)))
                return true;

            if (current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                && current.Message.Contains("MovieProductionVersions", StringComparison.Ordinal)
                && current.Message.Contains("MovieShotId", StringComparison.Ordinal)
                && current.Message.Contains("VersionNumber", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal static int ResolveSingleClipDuration(int? shotSeconds, int? sceneSeconds, int movieSeconds)
    {
        var durationSeconds = shotSeconds ?? sceneSeconds ?? Math.Min(movieSeconds, 60);
        if (!MovieDurationBudgetPolicy.IsSupportedSingleClipDuration(durationSeconds))
            throw new MovieProductionValidationException(
                MovieDurationBudgetPolicy.SingleClipDurationUnsupportedCode,
                MovieDurationBudgetPolicy.SingleClipDurationUnsupportedMessage);
        return durationSeconds;
    }

    private static ProductionPlan BuildPlan(MovieShot shot, MovieProductionGenerationRequest request)
    {
        var plan = MovieProductionAdaptivePlanBuilder.Build(shot, request.TargetResolution, request.QualityTier);
        return new(plan.SourceResolution, plan.TargetResolution, plan.ProcessingPath, plan.QualityTier);
    }

    private async Task ReconcileFastTerminalAsync(MovieClip clip, Guid jobId, CancellationToken cancellationToken)
    {
        var status = await db.GenerationJobs.AsNoTracking().Where(item => item.Id == jobId).Select(item => item.Status).FirstOrDefaultAsync(cancellationToken);
        if (status is GenerationJobStatus.Failed)
        {
            clip.Status = MovieClipStatuses.Failed;
            clip.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }
        else if (status is GenerationJobStatus.Cancelled)
        {
            clip.Status = MovieClipStatuses.Cancelled;
            clip.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static string? NormalizeIdempotencyKey(string? value)
    {
        var key = value?.Trim();
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (key.Length > 80) throw new MovieProductionValidationException("IDEMPOTENCY_KEY_INVALID", "The idempotency key is too long.");
        return key;
    }

    private static string? CleanBounded(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= max ? value.Trim() : throw new MovieProductionValidationException("PRODUCTION_LABEL_TOO_LARGE", "The production label is too long.");

    private sealed record ProductionPlan(string SourceResolution, string TargetResolution, string ProcessingPath, string QualityTier);
}
