using System.Runtime.ExceptionServices;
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
    decimal? ExpectedMaximumAmountUsd = null,
    string? ExpectedQuoteFingerprint = null,
    Guid? RetryOfJobId = null,
    bool GenerateAudio = false,
    bool EconomyRender = false);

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

internal sealed class MovieProductionPersistenceOutcomeUnknownException(string message, Exception innerException)
    : Exception(message, innerException);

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
    IMovieVideoProvider configuredProvider,
    IMovieGenerationCostEstimator costEstimator,
    IGenerationCostGuardrailService costGuardrails,
    IMovieProductionPreflightService productionPreflight,
    IMovieReferenceReadinessService referenceReadiness, MovieRouteSelector? routes = null) : IMovieProductionGenerationOrchestrator
{
    public async Task<MovieProductionOrchestrationResult?> QueueApprovedAsync(
        Guid userId,
        MovieProductionGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var normalizedKey = NormalizeIdempotencyKey(request.IdempotencyKey);
        var operationKey = normalizedKey;
        var isRetry = request.RetryOfJobId.HasValue;
        // Cheap caller-controlled bounds are independent of provider pricing and
        // must reject before a quote lookup or any speculative production state.
        var normalizedLabel = CleanBounded(request.Label, 160);
        if (!string.IsNullOrWhiteSpace(request.Title) && request.Title.Trim().Length > 160)
            throw new MovieProductionValidationException(
                "PRODUCTION_TITLE_TOO_LARGE", "The production title must be 160 characters or fewer.");
        if (request.EconomyRender && (!request.ConfirmationAccepted || isRetry))
            throw new MovieProductionValidationException("GENERATION_CONFIRMATION_REQUIRED",
                "Review the Economy Render price and wait time for this shot before confirming.");
        if ((request.ConfirmationAccepted || isRetry) && string.IsNullOrWhiteSpace(request.ExpectedQuoteFingerprint))
            throw new MovieProductionValidationException(
                "MOVIE_SCENE_QUOTE_REQUIRED",
                "A confirmed production render must include the quote fingerprint from its current preflight.");
        if (!request.ExpectedMaximumAmountUsd.HasValue || request.ExpectedMaximumAmountUsd.Value < 0
            || string.IsNullOrWhiteSpace(request.ExpectedQuoteFingerprint))
            throw new MovieProductionValidationException(
                "MOVIE_PRODUCTION_QUOTE_REQUIRED",
                "Run the read-only production preflight and provide its current maximum USD quote before queueing.");
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject).ThenInclude(item => item.Guide)
            .Include(item => item.ProductionVersions)
            .FirstOrDefaultAsync(item => item.Id == request.MovieShotId, cancellationToken);
        if (shot is null || !await collaboration.HasPermissionAsync(userId, shot.Scene.MovieProjectId, MoviePermissions.Generate, cancellationToken))
            return null;

        // Existing requests are checked against raw current timing first. If the
        // shot was edited beyond one-clip bounds, it is changed replay intent and
        // must conflict with its key instead of bypassing replay as a fresh request.
        var requestedClipDurationSeconds = shot.DurationSeconds
            ?? shot.Scene.DurationSeconds
            ?? Math.Min(shot.Scene.MovieProject.DurationSeconds, 60);
        var existing = await FindExistingAsync(
            userId, shot, request, normalizedKey, requestedClipDurationSeconds, cancellationToken);
        if (existing is not null)
            return existing;

        var durationSeconds = ResolveSingleClipDuration(
            shot.DurationSeconds, shot.Scene.DurationSeconds, shot.Scene.MovieProject.DurationSeconds);

        var source = await db.MovieProductionVersions.FirstOrDefaultAsync(
            item => item.Id == request.ApprovedSourceVersionId && item.MovieShotId == request.MovieShotId,
            cancellationToken);
        var workflowError = MovieProductionWorkflow.ValidateVersionCreation(MovieProductionStages.ProductionRender, source);
        if (workflowError is not null)
            throw new MovieProductionValidationException("PRODUCTION_RENDER_INVALID", workflowError);

        // Admission must use the selected adapter's declared single-clip capability,
        // not the total movie duration. Fail before cost preflight, continuity
        // persistence, clip/job creation or any usage reservation.
        var plan = BuildPlan(shot, request);
        var layers = MovieLayerMix.ForShot(shot.Scene.MovieProject, shot);
        var speech = await MovieLayerMix.PerformanceAsync(db, shot, layers, cancellationToken);
        var sceneKind = MovieSceneRouting.Shot(shot, speech);
        var route = routes == null ? MovieEconomyRender.Fallback(configuredProvider, plan, request.EconomyRender)
            : await routes.SelectAsync(configuredProvider, plan, durationSeconds, shot.Scene.MovieProject.AspectRatio,
                cancellationToken, userId, request.EconomyRender, sceneKind);
        var provider = route.Provider;
        if (route.VoiceSync && speech.Recorded) speech = speech.WithReference(true);
        if (MovieOutputProfile.Find(provider.Key) != null) plan = MovieRouteSelector.Native(plan);
        else if (shot.Scene.MovieProject.OutputSettingsJson != null)
            throw new MovieProductionValidationException("MOVIE_PROFILE_UNAVAILABLE","This shot cannot be generated within the current limits.");
        else if (request.GenerateAudio) throw new MovieProductionValidationException("MOVIE_AUDIO_UNSUPPORTED","This profile does not support native audio.");
        ValidateProductionClipAdmission(provider, durationSeconds, plan.SourceResolution,
            plan.TargetResolution, plan.QualityTier, plan.ProcessingPath,
            shot.Scene.MovieProject.AspectRatio);
        var providerModelKey = MovieStudioHelpers.Clean(provider.SceneClipPricingModelKey);
        if (string.IsNullOrWhiteSpace(providerModelKey))
            throw new MovieProductionValidationException(
                "MOVIE_PROVIDER_MODEL_UNVERIFIED",
                "A verified price is unavailable for this clip.");
        // Share the conservative prompt floor with the read-only preflight.
        // Queue admission still validates an optional custom render title.
        var renderDescription = string.IsNullOrWhiteSpace(request.Title)
            ? shot.Scene.MovieProject.Title : request.Title.Trim();
        var promptPayload = BuildProductionPromptPayloads(shot, renderDescription, provider);
        var minimumCreativePromptLength = promptPayload.MinimumCharacters;
        if (!provider.SupportsProductionShotPrompt && provider.SceneClipPromptMaxCharacters is { } limit
            && minimumCreativePromptLength > limit)
            throw new MovieProductionValidationException(
                "MOVIE_CLIP_PROMPT_UNSUPPORTED", "The shot description exceeds this provider's prompt limit. Shorten it before rendering.");
        var continuityPreview = await continuity.BuildSnapshotForTargetAsync(
            shot.Scene.MovieProjectId, shot.Scene.Id, shot.Id,
            persist: false, cancellationToken);
        if (speech.Error != null || request.GenerateAudio)
            throw new MovieProductionValidationException("DIALOGUE_APPROVAL_REQUIRED", speech.Error ?? "Use Dialogue for speech and the sound editor for effects.");
        if (!MovieProductionPrompt.Prepare(provider, shot, renderDescription, minimumCreativePromptLength, continuityPreview, request.GenerateAudio, speech).Fits)
            throw new MovieProductionValidationException(
                "MOVIE_CLIP_PROMPT_UNSUPPORTED", "The shot directions and required continuity exceed this provider's prompt limit.");

        var preflightResult = await productionPreflight.EvaluateAsync(
            userId,
            request.MovieShotId,
            new MovieProductionPreflightRequest(
                request.ApprovedSourceVersionId,
                request.TargetResolution,
                request.QualityTier,
                request.ConfirmationAccepted,
                request.ExpectedMaximumAmountUsd,
                request.ExpectedQuoteFingerprint,
                GenerateAudio: request.GenerateAudio,
                EconomyRender: request.EconomyRender),
            cancellationToken);
        if (preflightResult is null)
            return null;
        if (!preflightResult.CanProceed)
            throw new MovieProductionValidationException(
                preflightResult.RejectionCode ?? "PRODUCTION_PREFLIGHT_REQUIRED",
                preflightResult.RejectionMessage ?? preflightResult.Summary);
        if (!MovieProductionQuoteFingerprint.Matches(
                preflightResult.PriceIntent, request.ExpectedMaximumAmountUsd, request.ExpectedQuoteFingerprint))
            throw new MovieProductionValidationException(
                "MOVIE_PRODUCTION_QUOTE_STALE",
                "The selected adapter or maximum USD price changed after preview. Refresh the quote before queueing.");
        if (!request.ConfirmationAccepted && !isRetry)
            throw new MovieProductionValidationException(
                "GENERATION_CONFIRMATION_REQUIRED",
                "Review the current maximum USD quote and explicitly confirm before queueing this production render.");

        await referenceReadiness.EnsureCanGenerateAsync(
            userId,
            shot.Id,
            request.AllowReferenceReadinessOverride,
            request.ReferenceReadinessOverrideReason,
            MovieReferenceReadinessOverrideSources.ProductionRender,
            cancellationToken);

        plan = BuildPlan(shot, request);
        if (MovieOutputProfile.Find(provider.Key) != null) plan = MovieRouteSelector.Native(plan);
        providerModelKey = MovieStudioHelpers.Clean(provider.SceneClipPricingModelKey);
        if (!provider.IsAvailable
            || !provider.SupportedOperations.Contains(MovieStudioOperations.SceneClip, StringComparer.OrdinalIgnoreCase))
            throw new MovieProductionValidationException("MOVIE_PROVIDER_UNAVAILABLE", "The selected video provider cannot generate this production clip.");
        if (string.IsNullOrWhiteSpace(providerModelKey))
            throw new MovieProductionValidationException("MOVIE_PROVIDER_MODEL_UNVERIFIED", "A verified price is unavailable for these render settings.");
        if (!provider.SupportsSceneClipCostIntent(
                plan.SourceResolution,
                plan.TargetResolution,
                plan.QualityTier,
                plan.ProcessingPath,
                durationSeconds,
                shot.Scene.MovieProject.AspectRatio))
            throw new MovieProductionValidationException(
                "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED",
                "This combination of render settings and clip duration is unavailable.");
        var approvedFrameId = await MovieApprovedRenderFrame.ResolveAsync(db, shot.Scene.MovieProject, shot.Id, source!.Id, cancellationToken);
        if (approvedFrameId is null || !provider.SupportsApprovedProductionFrame || !provider.SupportsProductionShotPrompt)
            throw new MovieProductionValidationException("MOVIE_SOURCE_IMAGE_REQUIRED", "Approve a source image and choose a profile that supports image-to-video.");
        var quotedPrompt = MovieProductionPrompt.Prepare(provider, shot, renderDescription, minimumCreativePromptLength, continuityPreview, request.GenerateAudio, speech).Text;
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
        var priceIntent = MovieProductionQuoteFingerprint.Create(
            shot.Id,
            source!.Id,
            shot.Scene.MovieProject.AspectRatio,
            durationSeconds,
            provider.Key,
            providerModelKey,
            plan,
            estimate, approvedFrameId: approvedFrameId, shotPrompt: quotedPrompt,
            markupPercent: route.Markup, routingRevision: route.Revision, generateAudio: request.GenerateAudio, speechRevision: speech.Revision, soundLayers: layers);
        if (priceIntent is null || !MovieProductionQuoteFingerprint.Matches(
                priceIntent, request.ExpectedMaximumAmountUsd, request.ExpectedQuoteFingerprint))
            throw new MovieProductionValidationException(
                priceIntent is null ? "MOVIE_PRODUCTION_PRICE_UNAVAILABLE" : "MOVIE_PRODUCTION_QUOTE_STALE",
                priceIntent is null
                    ? "A verified USD price is unavailable for this render."
                    : "The selected adapter or maximum USD price changed after preview. Refresh the quote before queueing.");
        // Preserve the #1315 field while using #269's stronger amount/provider/model/profile-bound identity.
        var quoteFingerprint = priceIntent.QuoteFingerprint;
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

        var maximumContinuityPromptCharacters = !provider.SupportsProductionShotPrompt
            && provider.SceneClipPromptMaxCharacters is { } currentPromptLimit
            ? (int)Math.Max(0L, (long)currentPromptLimit - minimumCreativePromptLength)
            : (int?)null;
        var snapshotProjection = await continuity.BuildSnapshotForTargetAsync(
            shot.Scene.MovieProjectId,
            shot.Scene.Id,
            shot.Id,
            persist: false,
            cancellationToken: cancellationToken,
            maximumPromptCharacters: maximumContinuityPromptCharacters);
        var providerPrompt = MovieProductionPrompt.Prepare(provider, shot, renderDescription,
            minimumCreativePromptLength, snapshotProjection, request.GenerateAudio, speech);
        if (!providerPrompt.Fits || providerPrompt.Text != quotedPrompt)
            throw new MovieProductionValidationException(
                "MOVIE_CLIP_PROMPT_UNSUPPORTED", "The shot directions and required continuity exceed this provider's prompt limit.");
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
            MovieProject = shot.Scene.MovieProject,
            Status = MovieClipStatuses.Queued,
            DurationSeconds = durationSeconds,
            ContinuitySnapshotJson = snapshot.SnapshotJson,
            ContinuitySnapshotId = snapshot.SnapshotId,
            ContinuitySnapshotVersion = snapshot.Version,
            ContinuitySnapshotHash = snapshot.SnapshotHash,
            CreatedAt = now,
            UpdatedAt = now,
        };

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
            promptPayload.GuideJson,
            promptPayload.SceneJson,
            promptPayload.ShotJson,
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
            CharacterContinuityJson: snapshot.SnapshotJson,
            SelectedProviderModelKey: providerModelKey,
            SelectedProviderQuoteFingerprint: priceIntent.QuoteFingerprint,
            ExpectedPriceIntent: costRequest,
            QuoteFingerprint: quoteFingerprint,
            ApprovedFrameAssetId: approvedFrameId,
            ProductionShotPrompt: providerPrompt.Text,
            ConfirmedCustomerMaximumUsd: priceIntent.ExpectedMaximumAmountUsd,
            RoutingMarkup: route.Markup, RoutingRevision: route.Revision, GenerateAudio: request.GenerateAudio, SpeechRevision: speech.Revision, SyncDialogue: route.VoiceSync && speech.Recorded ? speech.Cues : null,
            SoundLayers: layers, ProductionDialogue: layers?.Voices == true ? speech.Cues : null);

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
            Label = normalizedLabel,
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
        // The clip and snapshot remain tracked but unpersisted until CreatePendingMovieProductionAsync
        // commits the complete render graph and its zero-charge reservation in one transaction.
        db.MovieCharacterContinuitySnapshots.Add(snapshotEntity);
        db.MovieClips.Add(clip);
        shot.UpdatedAt = now;

        var pendingRequest = new CreateGenerationJobRequest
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
            InternalRetryOfJobId = request.RetryOfJobId,
        };
        var expectedInputFingerprintJson = GenerationJobPublicationContract.AddApprovedMovieProductionMarker(
            pendingRequest.InputJson, normalizeMovieClipId: true);
        var expectedPendingFingerprint = GenerationJobService.ComputePendingMovieProductionFingerprint(
            pendingRequest,
            GenerationJobTypes.MovieClipGenerate,
            string.IsNullOrWhiteSpace(pendingRequest.Title) ? null : pendingRequest.Title.Trim(),
            expectedInputFingerprintJson);
        GenerationJob job;
        try
        {
            job = await jobs.CreatePendingMovieProductionAsync(
                userId, pendingRequest, operationKey, cancellationToken: cancellationToken);
        }
        catch (Exception creationException)
        {
            GenerationJob? durableJob;
            try
            {
                durableJob = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(
                    item => item.CreatedByUserId == userId && item.IdempotencyKey == operationKey,
                    CancellationToken.None);
            }
            catch (Exception readbackException)
            {
                throw new MovieProductionPersistenceOutcomeUnknownException(
                    "The approved-render pending commit outcome could not be read back; its provisional clip and continuity snapshot were retained.",
                    new AggregateException(creationException, readbackException));
            }

            if (durableJob is null)
            {
                await RemoveUnpublishedApprovedRenderRowsAsync(
                    db, clip, snapshotEntity, version, transition, shot, shotUpdatedAtBeforeRender);
                ExceptionDispatchInfo.Capture(creationException).Throw();
            }

            if (durableJob.Id != pendingJobId)
            {
                await RemoveUnpublishedApprovedRenderRowsAsync(
                    db, clip, snapshotEntity, version, transition, shot, shotUpdatedAtBeforeRender);
                return await FindExistingAfterConcurrentCreateAsync(
                    userId, shot, request, operationKey, durationSeconds, cancellationToken);
            }

            var expectedMarkedInputJson = GenerationJobPublicationContract.AddApprovedMovieProductionMarker(
                pendingRequest.InputJson, normalizeMovieClipId: false);
            if (!string.Equals(durableJob.RequestFingerprint, expectedPendingFingerprint, StringComparison.Ordinal)
                || !string.Equals(durableJob.InputJson, expectedMarkedInputJson, StringComparison.Ordinal)
                || !MovieProductionGenerationOrchestrator.JobTargetsClip(durableJob, clip.Id)
                || !await HasDurableApprovedRenderCommitAsync(durableJob, CancellationToken.None))
                throw new MovieProductionPersistenceOutcomeUnknownException(
                    "The approved-render pending commit was found, but its exact fingerprint, reservation, or durable links could not be verified.",
                    creationException);

            job = durableJob;
        }

        // A concurrent idempotency winner owns a different clip. The pending-job
        // transaction rolled back this request's staged version and transition;
        // discard those tracked candidates and replay only the canonical records.
        if (normalizedKey is not null && !JobTargetsClip(job, clip.Id))
        {
            await RemoveUnpublishedApprovedRenderRowsAsync(
                db, clip, snapshotEntity, version, transition, shot, shotUpdatedAtBeforeRender);
            return await FindExistingAfterConcurrentCreateAsync(userId, shot, request, normalizedKey, durationSeconds, cancellationToken);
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
        catch (Exception publicationException)
        {
            publishedJob = await RecoverPublicationOutcomeAsync(
                userId, job, publicationException);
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
            throw new GenerationJobValidationException(
                "MOVIE_JOB_TARGET_INVALID",
                "This movie production job cannot be retried through the approved-render workflow.");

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
            || string.IsNullOrWhiteSpace(input.QuoteFingerprint)
            || string.IsNullOrWhiteSpace(input.SelectedProviderQuoteFingerprint)
            || !string.Equals(input.QuoteFingerprint, input.SelectedProviderQuoteFingerprint, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(input.SelectedProviderKey)
            || string.IsNullOrWhiteSpace(input.SelectedProviderModelKey)
            || !sourceJob.EstimatedProviderCostUsd.HasValue
            || !await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(db, sourceJob, cancellationToken))
            throw new GenerationJobValidationException("MOVIE_JOB_TARGET_INVALID", "The approved render retry source is incomplete or has no durable quote binding.");

        if (MovieEconomyRender.IsBatch(input.SelectedProviderKey))
            throw new GenerationJobValidationException("GENERATION_CONFIRMATION_REQUIRED",
                "Open the shot and confirm a fresh Economy Render quote before retrying.");

        var versionLabel = await db.MovieProductionVersions.AsNoTracking()
            .Where(item => item.GenerationJobId == sourceJob.Id && item.Stage == MovieProductionStages.ProductionRender)
            .Select(item => item.Label)
            .SingleOrDefaultAsync(cancellationToken);
        var retry = await QueueApprovedAsync(userId, new MovieProductionGenerationRequest(
            input.MovieShotId.Value,
            input.SourceProductionVersionId.Value,
            versionLabel,
            sourceJob.Title,
            input.TargetResolution ?? MovieResolutionTiers.P1080,
            input.QualityTier ?? DirectorQualityLevels.Standard,
            ConfirmationAccepted: false,
            IdempotencyKey: idempotencyKey,
            ExpectedMaximumAmountUsd: input.ConfirmedCustomerMaximumUsd ?? sourceJob.EstimatedProviderCostUsd,
            ExpectedQuoteFingerprint: input.QuoteFingerprint,
            RetryOfJobId: sourceJob.Id, GenerateAudio: input.GenerateAudio), cancellationToken);
        return retry?.Job;
    }

    private static async Task RemoveUnpublishedApprovedRenderRowsAsync(
        TaslimDbContext db,
        MovieClip clip,
        MovieCharacterContinuitySnapshot snapshot,
        MovieProductionVersion version,
        MovieProductionStageTransition transition,
        MovieShot shot,
        DateTime originalShotUpdatedAt)
    {
        db.Entry(clip).State = EntityState.Detached;
        db.Entry(snapshot).State = EntityState.Detached;
        db.Entry(version).State = EntityState.Detached;
        db.Entry(transition).State = EntityState.Detached;
        shot.UpdatedAt = originalShotUpdatedAt;
        db.Entry(shot).Property(item => item.UpdatedAt).IsModified = false;
        await CleanupUnlinkedRenderAsync(db, clip, snapshot, CancellationToken.None);
    }

    internal static bool IsContinuitySnapshotVersionUniqueViolation(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException postgres
                && postgres.SqlState == "23505"
                && postgres.ConstraintName?.StartsWith(
                    "IX_MovieCharacterContinuitySnapshots_MovieProjectId_MovieScene", StringComparison.Ordinal) == true)
                return true;

            if (current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                && current.Message.Contains("MovieCharacterContinuitySnapshots", StringComparison.Ordinal)
                && current.Message.Contains("MovieProjectId", StringComparison.Ordinal)
                && current.Message.Contains("Version", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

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
            var provisionalStillExists = await db.MovieClips.AsNoTracking()
                .AnyAsync(item => item.Id == clip.Id && item.GenerationJobId == null, cancellationToken);
            var snapshotStillExists = await db.MovieCharacterContinuitySnapshots.AsNoTracking()
                .AnyAsync(item => item.Id == snapshot.Id, cancellationToken);
            var snapshotStillReferenced = await db.MovieClips.AsNoTracking().AnyAsync(item => item.ContinuitySnapshotId == snapshot.Id, cancellationToken)
                || await db.MovieProductionVersions.AsNoTracking().AnyAsync(item => item.ContinuitySnapshotId == snapshot.Id, cancellationToken);
            if (provisionalStillExists || (snapshotStillExists && !snapshotStillReferenced))
                throw new InvalidOperationException("The approved-render provisional clip/snapshot cleanup did not commit.", lastFailure);
        }
    }

    private async Task<bool> HasDurableApprovedRenderCommitAsync(
        GenerationJob job,
        CancellationToken cancellationToken)
    {
        if (!await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(db, job, cancellationToken))
            return false;

        var reservations = await db.UsageTransactions.AsNoTracking()
            .Where(item => item.GenerationJobId == job.Id
                && item.WorkspaceId == job.WorkspaceId
                && item.RequestId == $"generation:{job.Id:N}")
            .Take(2)
            .Select(item => new { item.ChargedAmount, item.ReversedAmount, item.IsBillable })
            .ToListAsync(cancellationToken);
        return reservations.Count == 1
            && reservations[0].ChargedAmount == 0m
            && reservations[0].ReversedAmount == 0m
            && !reservations[0].IsBillable;
    }

    private async Task<GenerationJob> RecoverPublicationOutcomeAsync(
        Guid userId,
        GenerationJob expectedJob,
        Exception publicationException)
    {
        var durableJob = await ReadBackApprovedRenderJobAsync(userId, expectedJob, publicationException);
        if (durableJob.Status != GenerationJobStatus.Pending) return durableJob;

        Exception? abortException = null;
        try
        {
            _ = await jobs.AbortPendingMovieProductionAsync(userId, expectedJob.Id, CancellationToken.None);
        }
        catch (Exception exception)
        {
            abortException = exception;
        }

        var afterAbort = await ReadBackApprovedRenderJobAsync(
            userId,
            expectedJob,
            abortException is null
                ? publicationException
                : new AggregateException(publicationException, abortException));
        if (afterAbort.Status == GenerationJobStatus.Pending)
            throw new MovieProductionPersistenceOutcomeUnknownException(
                "Publication remained pending after read-back and could not be safely cancelled; the clip, snapshot, and reservation were retained.",
                abortException is null ? publicationException : new AggregateException(publicationException, abortException));
        return afterAbort;
    }

    private async Task<GenerationJob> ReadBackApprovedRenderJobAsync(
        Guid userId,
        GenerationJob expectedJob,
        Exception cause)
    {
        GenerationJob? durableJob;
        try
        {
            durableJob = await db.GenerationJobs.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == expectedJob.Id && item.CreatedByUserId == userId,
                CancellationToken.None);
        }
        catch (Exception readbackException)
        {
            throw new MovieProductionPersistenceOutcomeUnknownException(
                "The approved-render publication outcome could not be read back; no abort or second dispatch was attempted.",
                new AggregateException(cause, readbackException));
        }

        if (durableJob is null
            || !string.Equals(durableJob.IdempotencyKey, expectedJob.IdempotencyKey, StringComparison.Ordinal)
            || !string.Equals(durableJob.RequestFingerprint, expectedJob.RequestFingerprint, StringComparison.Ordinal)
            || !string.Equals(durableJob.InputJson, expectedJob.InputJson, StringComparison.Ordinal)
            || !await HasDurableApprovedRenderCommitAsync(durableJob, CancellationToken.None))
            throw new MovieProductionPersistenceOutcomeUnknownException(
                "The approved-render publication outcome was not backed by the exact durable fingerprint, reservation, snapshot, and links; no cleanup or redispatch was attempted.",
                cause);

        return durableJob;
    }

    private async Task<MovieProductionOrchestrationResult?> FindExistingAsync(
        Guid userId,
        MovieShot shot,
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
        var expectedQuoteFingerprint = request.ExpectedQuoteFingerprint?.Trim();
        var provider = (input?.RoutingRevision != null && routes != null ? routes.Resolve(input.SelectedProviderKey) : configuredProvider)
            .ForProductionProfile(request.TargetResolution, request.QualityTier);
        var currentProviderModelKey = MovieStudioHelpers.Clean(provider.SceneClipPricingModelKey);
        // One key cannot adopt a different creative request, amount, adapter, model, or retry source.
        if (input is null || !MatchesProductionReplay(input, shot, request)
            || MovieEconomyRender.IsBatch(input.SelectedProviderKey) != request.EconomyRender
            || input.DurationSeconds != requestedClipDurationSeconds
            || existingJob.RetryOfJobId != request.RetryOfJobId
            || !string.Equals(input.SelectedProviderQuoteFingerprint, expectedQuoteFingerprint, StringComparison.Ordinal)
            || !string.Equals(input.QuoteFingerprint, expectedQuoteFingerprint, StringComparison.Ordinal)
            || (input.ConfirmedCustomerMaximumUsd ?? existingJob.EstimatedProviderCostUsd) != request.ExpectedMaximumAmountUsd
            || (!string.IsNullOrWhiteSpace(input.SelectedProviderKey)
                && !string.Equals(input.SelectedProviderKey, provider.Key, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(input.SelectedProviderModelKey)
                && !string.Equals(input.SelectedProviderModelKey, currentProviderModelKey, StringComparison.OrdinalIgnoreCase)))
            throw new MovieProductionValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different production request or quote.");
        // Continuity participates in creative replay identity; legacy inputs without the optional field remain readable.
        if (input.CharacterContinuityJson is not null)
        {
            var currentContinuity = await continuity.BuildSnapshotForTargetAsync(
                shot.Scene.MovieProjectId, shot.Scene.Id, shot.Id, persist: false, cancellationToken);
            var layers = MovieLayerMix.ForShot(shot.Scene.MovieProject, shot);
            var currentSpeech = await MovieLayerMix.PerformanceAsync(db, shot, layers, cancellationToken);
            if (input.SyncDialogue != null && currentSpeech.Recorded) currentSpeech = currentSpeech.WithReference(true);
            if (input.SoundLayers != layers || input.SpeechRevision != currentSpeech.Revision || currentSpeech.Error != null
                || !string.Equals(input.CharacterContinuityJson, currentContinuity.SnapshotJson, StringComparison.Ordinal)
                || (input.ApprovedFrameAssetId.HasValue && input.ProductionShotPrompt is not null && !string.Equals(input.ProductionShotPrompt,
                    MovieProductionPrompt.Prepare(provider, shot, input.Description,
                        BuildProductionPromptPayloads(shot, input.Description, provider).MinimumCharacters, currentContinuity, input.GenerateAudio, currentSpeech).Text,
                    StringComparison.Ordinal)))
                throw new MovieProductionValidationException("IDEMPOTENCY_KEY_REUSED",
                    "This idempotency key was already used for a different production request.");
        }
        var version = await db.MovieProductionVersions
            .Include(item => item.AssetReferences)
            .Include(item => item.GenerationJob).ThenInclude(item => item!.ProviderAttempts)
            .Include(item => item.GenerationJob).ThenInclude(item => item!.Assets)
            .FirstOrDefaultAsync(item => item.MovieShotId == request.MovieShotId && item.GenerationJobId == existingJob.Id, cancellationToken);
        var clip = await db.MovieClips.FirstOrDefaultAsync(item => item.MovieShotId == request.MovieShotId && item.GenerationJobId == existingJob.Id, cancellationToken);
        if (version is null || clip is null)
            throw new MovieProductionValidationException("IDEMPOTENCY_INCOMPLETE", "The previous production request is still being finalized; retry with the same idempotency key.");
        if (!string.Equals(version.Label, CleanBounded(request.Label, 160), StringComparison.Ordinal))
            throw new MovieProductionValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different production request.");
        if (existingJob.Status == GenerationJobStatus.Pending)
        {
            if (!HasCanonicalPendingFingerprint(existingJob, request.ConfirmationAccepted)
                || !await HasDurableApprovedRenderCommitAsync(existingJob, CancellationToken.None))
                throw new MovieProductionPersistenceOutcomeUnknownException(
                    "The existing approved-render job is still pending but its exact fingerprint, reservation, snapshot, or links cannot be verified.",
                    new InvalidOperationException("Durable pending approved-render verification failed."));
            try
            {
                existingJob = await jobs.PublishPendingMovieProductionAsync(userId, existingJob.Id, cancellationToken)
                    ?? throw new MovieProductionValidationException(
                        "MOVIE_PRODUCTION_TARGET_INVALID",
                        "The approved production job could not be published.");
            }
            catch (Exception publicationException)
            {
                existingJob = await RecoverPublicationOutcomeAsync(userId, existingJob, publicationException);
            }
            version.GenerationJob = existingJob;
            await ReconcileFastTerminalAsync(clip, existingJob.Id, CancellationToken.None);
        }
        var target = input.TargetResolution ?? MovieResolutionTiers.P1080;
        var source = input.SourceResolution ?? target;
        return new(version, existingJob, clip, MovieProductionOrchestrationStateMachine.From(existingJob.Status), source, target, input.ProcessingPath ?? MovieResolutionPathKinds.Native, MovieGenerationCostEstimate.Unevaluated("idempotent_replay"));
    }

    private static bool HasCanonicalPendingFingerprint(GenerationJob job, bool confirmationAccepted)
    {
        var request = new CreateGenerationJobRequest
        {
            WorkspaceId = job.WorkspaceId,
            ProjectId = job.ProjectId,
            JobType = job.JobType,
            Title = job.Title,
            InputJson = job.InputJson,
            EstimatedProviderCostUsd = job.EstimatedProviderCostUsd,
            InternalCostEstimateJson = job.CostEstimateJson,
            ConfirmationAccepted = confirmationAccepted,
            InternalRetryOfJobId = job.RetryOfJobId,
        };
        var normalizedInput = GenerationJobPublicationContract.AddApprovedMovieProductionMarker(
            job.InputJson, normalizeMovieClipId: true);
        var expectedFingerprint = GenerationJobService.ComputePendingMovieProductionFingerprint(
            request, job.JobType, job.Title, normalizedInput);
        return string.Equals(job.RequestFingerprint, expectedFingerprint, StringComparison.Ordinal);
    }

    private async Task<MovieProductionOrchestrationResult?> FindExistingAfterConcurrentCreateAsync(
        Guid userId,
        MovieShot shot,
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
                return await FindExistingAsync(userId, shot, request, idempotencyKey, requestedClipDurationSeconds, cancellationToken);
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

        return await FindExistingAsync(userId, shot, request, idempotencyKey, requestedClipDurationSeconds, cancellationToken);
    }

    // A production render's idempotency key binds its actual priced and creative
    // intent, not just the source version and output tier. A changed shot, scene,
    // guide, or movie must not silently adopt the previous billable job.
    private static bool MatchesProductionReplay(
        MovieGenerationInput input,
        MovieShot shot,
        MovieProductionGenerationRequest request)
    {
        var movie = shot.Scene.MovieProject;
        if (request.GenerateAudio != input.GenerateAudio) return false;
        var plan = BuildPlan(shot, request);
        if (MovieOutputProfile.Find(input.SelectedProviderKey) != null) plan = MovieRouteSelector.Native(plan);
        // A replay key binds the original priced clip duration. If a later
        // edit makes the selected shot invalid as a single provider clip,
        // treat this as changed replay intent, never as a successful replay.
        int duration;
        try
        {
            duration = ResolveSingleClipDuration(
                shot.DurationSeconds, shot.Scene.DurationSeconds, movie.DurationSeconds);
        }
        catch (MovieProductionValidationException error)
            when (error.Code == "MOVIE_CLIP_DURATION_UNSUPPORTED")
        {
            return false;
        }
        var title = string.IsNullOrWhiteSpace(request.Title) ? movie.Title : request.Title.Trim();
        var guide = movie.Guide is null ? null : JsonSerializer.Serialize(new
        {
            movie.Guide.VisualLanguage,
            movie.Guide.CameraLanguage,
            movie.Guide.ColorAndLighting,
            movie.Guide.SoundAndNarration,
            movie.Guide.ContinuityRules,
        });
        var scene = JsonSerializer.Serialize(new { shot.Scene.Title, shot.Scene.Summary, shot.Scene.DurationSeconds });
        var shotSnapshot = JsonSerializer.Serialize(new
        {
            shot.Description, shot.Purpose, shot.Subjects,
            shot.CameraAndFraming, shot.CameraMotion, shot.DurationSeconds,
        });

        return string.Equals(input.Operation, MovieStudioOperations.SceneClip, StringComparison.OrdinalIgnoreCase)
            && input.MovieProjectId == movie.Id
            && input.MovieSceneId == shot.Scene.Id
            && input.MovieShotId == shot.Id
            && input.SourceProductionVersionId == request.ApprovedSourceVersionId
            && input.DurationSeconds == duration
            && string.Equals(input.Description, title, StringComparison.Ordinal)
            && string.Equals(input.AspectRatio, movie.AspectRatio, StringComparison.Ordinal)
            && string.Equals(input.Style, movie.Style, StringComparison.Ordinal)
            && string.Equals(input.Language, movie.Language, StringComparison.Ordinal)
            && string.Equals(input.AdditionalInstructions, movie.AdditionalInstructions, StringComparison.Ordinal)
            && string.Equals(input.ContinuityGuideJson, guide, StringComparison.Ordinal)
            && string.Equals(input.SceneJson, scene, StringComparison.Ordinal)
            && string.Equals(input.ShotJson, shotSnapshot, StringComparison.Ordinal)
            && string.Equals(input.SourceResolution, plan.SourceResolution, StringComparison.OrdinalIgnoreCase)
            && string.Equals(input.TargetResolution, plan.TargetResolution, StringComparison.OrdinalIgnoreCase)
            && string.Equals(input.ProcessingPath, plan.ProcessingPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(input.QualityTier, plan.QualityTier, StringComparison.OrdinalIgnoreCase);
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

    // Movie/scene duration is timeline planning metadata, never permission to
    // truncate one billable render to an arbitrary shorter clip. Preserve the
    // selected shot's actual duration and reject invalid single-clip lengths
    // before cost estimation or job persistence. The adapter's stricter range
    // is checked separately by ValidateProductionClipAdmission.
    internal static int ResolveSingleClipDuration(int? shotSeconds, int? sceneSeconds, int movieSeconds)
    {
        var durationSeconds = shotSeconds ?? sceneSeconds ?? Math.Min(movieSeconds, 60);
        if (durationSeconds is < 1 or > 3600)
            throw new MovieProductionValidationException(
                "MOVIE_CLIP_DURATION_UNSUPPORTED",
                "The selected shot or scene duration cannot be sent as one production clip. Use shorter shots or a validated segmentation workflow.");
        return durationSeconds;
    }

    // Shared provider-neutral admission predicate for approved production renders.
    // The read-only preflight can inspect the same decision without throwing or
    // creating a clip/job; queue admission throws the exact same rejection.
    // Unknown adapters, unverified durations and unpriced profiles fail closed.
    internal static MovieProductionValidationException? EvaluateProductionClipAdmission(
        IMovieVideoProvider videoProvider,
        int durationSeconds,
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        string aspectRatio)
    {
        if (!videoProvider.IsAvailable
            || !videoProvider.SupportedOperations.Contains(MovieStudioOperations.SceneClip, StringComparer.OrdinalIgnoreCase))
            return new MovieProductionValidationException(
                "MOVIE_PROVIDER_UNAVAILABLE",
                "The selected video provider is unavailable for production clips.");

        if (videoProvider.SceneClipDurationRange is not { } durationRange
            || !durationRange.Supports(durationSeconds))
            return new MovieProductionValidationException(
                "MOVIE_CLIP_DURATION_UNSUPPORTED",
                "The selected video provider cannot generate a single clip of this duration. Use shorter shots or a validated segmentation workflow.");

        if (!videoProvider.SupportsSceneClipCostIntent(
                sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio))
            return new MovieProductionValidationException(
                "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED",
                "The selected video provider cannot deliver the requested resolution, quality and processing profile.");

        return null;
    }

    internal static void ValidateProductionClipAdmission(
        IMovieVideoProvider videoProvider,
        int durationSeconds,
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        string aspectRatio)
    {
        var rejection = EvaluateProductionClipAdmission(videoProvider, durationSeconds,
            sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);
        if (rejection is not null)
            throw rejection;
    }

    // Excludes character continuity, which both preflight and queue check
    // separately. The JSON properties and order match the video job payload.
    internal static (long MinimumCharacters, string? GuideJson, string SceneJson, string ShotJson)
        BuildProductionPromptPayloads(
            MovieShot shot, string renderDescription, IMovieVideoProvider videoProvider)
    {
        var movie = shot.Scene.MovieProject;
        var guide = movie.Guide;
        var guidePayload = guide is null ? null : JsonSerializer.Serialize(new
        {
            guide.VisualLanguage,
            guide.CameraLanguage,
            guide.ColorAndLighting,
            guide.SoundAndNarration,
            guide.ContinuityRules,
        });
        var scenePayload = JsonSerializer.Serialize(new
        {
            shot.Scene.Title, shot.Scene.Summary, shot.Scene.DurationSeconds,
        });
        var shotPayload = JsonSerializer.Serialize(new
        {
            shot.Description, shot.Purpose, shot.Subjects,
            shot.CameraAndFraming, shot.CameraMotion, shot.DurationSeconds,
        });
        var minimumCharacters = (long)renderDescription.Trim().Length
            + (movie.Style?.Trim().Length ?? 0)
            + (movie.AdditionalInstructions?.Trim().Length ?? 0)
            + (guidePayload?.Length ?? 0)
            + scenePayload.Length
            + shotPayload.Length
            + Math.Max(0, videoProvider.SceneClipPromptFormattingOverheadCharacters);
        return (minimumCharacters, guidePayload, scenePayload, shotPayload);
    }

    private static MovieProductionAdaptivePlan BuildPlan(MovieShot shot, MovieProductionGenerationRequest request) =>
        MovieProductionAdaptivePlanBuilder.Build(shot, request.TargetResolution, request.QualityTier);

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

    internal static string NormalizeIdempotencyKey(string? value)
    {
        var key = value?.Trim();
        if (string.IsNullOrWhiteSpace(key))
            throw new MovieProductionValidationException(
                "IDEMPOTENCY_KEY_REQUIRED",
                "Update your client to send an Idempotency-Key header. Use one key per render and reuse it when retrying the same render.");
        // GenerationJobService accepts at most 80 characters. Reject before
        // continuity snapshots or speculative clip/version persistence.
        if (key.Length > 80) throw new MovieProductionValidationException("IDEMPOTENCY_KEY_INVALID", "The idempotency key is too long.");
        return key;
    }

    private static string? CleanBounded(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= max ? value.Trim() : throw new MovieProductionValidationException("PRODUCTION_LABEL_TOO_LARGE", "The production label is too long.");

}
