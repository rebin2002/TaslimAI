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
    string? ExpectedQuoteFingerprint = null);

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
        if (request.ConfirmationAccepted && string.IsNullOrWhiteSpace(request.ExpectedQuoteFingerprint))
            throw new MovieProductionValidationException(
                "MOVIE_SCENE_QUOTE_REQUIRED",
                "A confirmed production render must include the quote fingerprint from its current preflight.");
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
        var existing = await FindExistingAsync(userId, request, normalizedKey, durationSeconds, cancellationToken);
        if (existing is not null)
            return existing;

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
        var providerModelKey = MovieStudioHelpers.Clean(provider.SceneClipPricingModelKey);
        if (!provider.IsAvailable
            || !provider.SupportedOperations.Contains(MovieStudioOperations.SceneClip, StringComparer.OrdinalIgnoreCase))
            throw new MovieProductionValidationException("MOVIE_PROVIDER_UNAVAILABLE", "The selected video provider cannot generate this production clip.");
        if (string.IsNullOrWhiteSpace(providerModelKey))
            throw new MovieProductionValidationException("MOVIE_PROVIDER_MODEL_UNVERIFIED", "The selected video adapter has not declared a model key for production pricing.");
        if (!provider.SupportsSceneClipCostIntent(
                plan.SourceResolution,
                plan.TargetResolution,
                plan.QualityTier,
                plan.ProcessingPath,
                durationSeconds,
                shot.Scene.MovieProject.AspectRatio))
            throw new MovieProductionValidationException(
                "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED",
                "The selected provider model cannot honor this production profile and clip duration.");
        var costRequest = new MovieGenerationCostRequest(
            durationSeconds,
            plan.SourceResolution,
            plan.TargetResolution,
            plan.QualityTier,
            plan.ProcessingPath);
        var estimate = await costEstimator.EstimateAsync(
            costRequest,
            selectedProviderKey: provider.Key,
            selectedModelKey: providerModelKey,
            cancellationToken: cancellationToken);
        var quoteFingerprint = estimate.MaximumAmountUsd is { } maximumAmountUsd
            ? MovieClipPricedIntent.CreateQuoteFingerprint(provider.Key, providerModelKey, costRequest, maximumAmountUsd)
            : null;
        if (!string.IsNullOrWhiteSpace(request.ExpectedQuoteFingerprint)
            && !string.Equals(request.ExpectedQuoteFingerprint, quoteFingerprint, StringComparison.Ordinal))
            throw new MovieProductionValidationException(
                "MOVIE_SCENE_QUOTE_STALE",
                "The production quote changed after preflight. Preview and confirm the current quote again.");
        if (request.ConfirmationAccepted && string.IsNullOrWhiteSpace(quoteFingerprint))
            throw new MovieProductionValidationException(
                "MOVIE_SCENE_QUOTE_STALE",
                "The current production request has no complete provider/model price quote.");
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

        var snapshot = await continuity.BuildSnapshotForTargetAsync(
            shot.Scene.MovieProjectId,
            shot.Scene.Id,
            shot.Id,
            persist: true,
            cancellationToken);
        var now = DateTime.UtcNow;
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
        db.MovieClips.Add(clip);
        await db.SaveChangesAsync(cancellationToken);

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
            snapshot.SnapshotHash,
            SelectedProviderKey: provider.Key,
            SelectedProviderModelKey: providerModelKey,
            QuoteFingerprint: quoteFingerprint);

        // Preallocate the canonical job ID so every durable link can be staged in
        // the same transaction that creates the unpublished, not-yet-queued job.
        var pendingJobId = Guid.NewGuid();
        var shotUpdatedAtBeforeRender = shot.UpdatedAt;
        clip.Status = MovieClipStatuses.Queued;
        clip.UpdatedAt = now;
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
            GenerationJobId = pendingJobId,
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
            GenerationJobId = pendingJobId,
            ActorUserId = userId,
            CreatedAt = now,
            MetadataJson = version.StageProvenanceJson,
        };
        db.MovieProductionVersions.Add(version);
        db.MovieProductionStageTransitions.Add(transition);
        shot.UpdatedAt = now;

        GenerationJob job;
        try
        {
            job = await jobs.CreatePendingMovieProductionAsync(userId, new CreateGenerationJobRequest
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
                InternalGenerationJobId = pendingJobId,
            }, idempotencyKey: normalizedKey ?? Guid.NewGuid().ToString("N"), cancellationToken: cancellationToken);
        }
        catch
        {
            await RemoveUnpublishedApprovedRenderRowsAsync(
                db, clip, version, transition, shot, shotUpdatedAtBeforeRender);
            throw;
        }

        // A concurrent idempotency winner owns a different clip. The pending-job
        // transaction rolled back this request's staged version and transition;
        // discard those tracked candidates and replay only the canonical records.
        if (normalizedKey is not null && !JobTargetsClip(job, clip.Id))
        {
            await RemoveUnpublishedApprovedRenderRowsAsync(
                db, clip, version, transition, shot, shotUpdatedAtBeforeRender);
            return await FindExistingAfterConcurrentCreateAsync(userId, request, normalizedKey, durationSeconds, cancellationToken);
        }

        clip.GenerationJob = job;
        version.GenerationJob = job;
        GenerationJob publishedJob;
        try
        {
            publishedJob = await jobs.PublishPendingMovieProductionAsync(userId, job.Id, cancellationToken)
                ?? throw new MovieProductionValidationException(
                    "MOVIE_PRODUCTION_TARGET_INVALID",
                    "The approved production job could not be published.");
        }
        catch
        {
            await jobs.AbortPendingMovieProductionAsync(userId, job.Id, CancellationToken.None);
            throw;
        }

        // Publication updates the durable queue state directly in SQL. Do not leave
        // a tracked Pending snapshot that could overwrite a fast worker claim.
        db.Entry(job).State = EntityState.Detached;
        job.Status = publishedJob.Status;
        job.QueuedAt = publishedJob.QueuedAt;

        // A worker may complete immediately after publication. Re-read
        // the canonical job state and reconcile the clip so a fast disabled/fake adapter
        // cannot leave a queued clip after a terminal job.
        await ReconcileFastTerminalAsync(clip, publishedJob.Id, cancellationToken);
        var state = MovieProductionOrchestrationStateMachine.From(publishedJob.Status);
        return new(version, job, clip, state, plan.SourceResolution, plan.TargetResolution, plan.ProcessingPath, estimate);
    }

    public async Task<GenerationJobCancelResult> RequestCancellationAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default)
    {
        return await jobs.CancelAsync(userId, jobId, cancellationToken);
    }

    public Task<GenerationJob?> RetryAsync(Guid userId, Guid jobId, string idempotencyKey, CancellationToken cancellationToken = default) =>
        jobs.RetryAsync(userId, jobId, cancellationToken, idempotencyKey);

    private static async Task RemoveUnpublishedApprovedRenderRowsAsync(
        TaslimDbContext db,
        MovieClip clip,
        MovieProductionVersion version,
        MovieProductionStageTransition transition,
        MovieShot shot,
        DateTime originalShotUpdatedAt)
    {
        db.Entry(version).State = EntityState.Detached;
        db.Entry(transition).State = EntityState.Detached;
        shot.UpdatedAt = originalShotUpdatedAt;
        db.Entry(shot).Property(item => item.UpdatedAt).IsModified = false;
        db.MovieClips.Remove(clip);
        await db.SaveChangesAsync(CancellationToken.None);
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
            || !string.Equals(input.TargetResolution, requestedTarget, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(input.QualityTier, requestedQuality, StringComparison.OrdinalIgnoreCase)
            || (requestedTitle is not null && !string.Equals(input.Description, requestedTitle, StringComparison.Ordinal)))
            throw new MovieProductionValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different production request.");
        if (!string.IsNullOrWhiteSpace(request.ExpectedQuoteFingerprint)
            && !string.Equals(input.QuoteFingerprint, request.ExpectedQuoteFingerprint, StringComparison.Ordinal))
            throw new MovieProductionValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different production quote.");
        if (request.ConfirmationAccepted && string.IsNullOrWhiteSpace(input.QuoteFingerprint))
            throw new MovieProductionValidationException("IDEMPOTENCY_KEY_REUSED", "The previous production request has no accepted quote binding.");
        var version = await db.MovieProductionVersions
            .Include(item => item.AssetReferences)
            .Include(item => item.GenerationJob).ThenInclude(item => item!.ProviderAttempts)
            .Include(item => item.GenerationJob).ThenInclude(item => item!.Assets)
            .FirstOrDefaultAsync(item => item.MovieShotId == request.MovieShotId && item.GenerationJobId == existingJob.Id, cancellationToken);
        var clip = await db.MovieClips.FirstOrDefaultAsync(item => item.MovieShotId == request.MovieShotId && item.GenerationJobId == existingJob.Id, cancellationToken);
        if (version is null || clip is null)
            throw new MovieProductionValidationException("IDEMPOTENCY_INCOMPLETE", "The previous production request is still being finalized; retry with the same idempotency key.");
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
        const int maxAttempts = 20;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return await FindExistingAsync(userId, request, idempotencyKey, requestedClipDurationSeconds, cancellationToken);
            }
            catch (MovieProductionValidationException exception)
                when (exception.Code == "IDEMPOTENCY_INCOMPLETE" && attempt + 1 < maxAttempts)
            {
                // The winning request commits its pending job and production links
                // atomically; allow a short visibility window for databases whose
                // concurrent idempotency winner has not finished committing yet.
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
        if (key.Length > 128) throw new MovieProductionValidationException("IDEMPOTENCY_KEY_INVALID", "The idempotency key is too long.");
        return key;
    }

    private static string? CleanBounded(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= max ? value.Trim() : throw new MovieProductionValidationException("PRODUCTION_LABEL_TOO_LARGE", "The production label is too long.");

    private sealed record ProductionPlan(string SourceResolution, string TargetResolution, string ProcessingPath, string QualityTier);
}
