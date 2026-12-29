using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Taslim.Api.Movies.AdaptiveResolution;

namespace Taslim.Api.Movies;

public static class MovieProductionPreflightDecisionCodes
{
    public const string Ready = "ready";
    public const string ReferenceWorkRequired = "reference_work_required";
    public const string QualityReviewRequired = "quality_review_required";
    public const string CostConfirmationRequired = "cost_confirmation_required";
    public const string CostGuardrailBlocked = "cost_guardrail_blocked";
    public const string ProviderUnavailable = "provider_unavailable";
    public const string ClipDurationUnsupported = "clip_duration_unsupported";
    public const string ExecutionIntentUnsupported = "execution_intent_unsupported";
    public const string PromptCapacityUnsupported = "creative_text_capacity_unsupported";
    public const string PriceIntentUnsupported = "price_intent_unsupported";
    public const string PriceQuoteStale = "price_quote_stale";
}

public static class MovieProductionPreflightCheckKeys
{
    public const string ShotPlan = "shot_plan";
    public const string Storyboard = "approved_storyboard";
    public const string Keyframe = "approved_keyframe";
    public const string MotionPreview = "approved_motion_preview";
    public const string ReferencePackage = "reference_package";
    public const string AdaptiveQuality = "adaptive_quality";
    public const string CostGuardrails = "cost_guardrails";
    public const string ProviderAdmission = "provider_admission";
    public const string ClipDuration = "clip_duration";
    public const string PromptCapacity = "creative_text_capacity";
    public const string PriceIntent = "price_intent";
}

public sealed record MovieProductionPreflightRequest(
    Guid? SourceProductionVersionId = null,
    string? TargetResolution = null,
    string? QualityTier = null,
    bool ConfirmationAccepted = false,
    decimal? ExpectedMaximumAmountUsd = null,
    string? ExpectedQuoteFingerprint = null,
    bool GenerateAudio = false,
    bool EconomyRender = false);

public sealed record MovieProductionPreflightCheckDto(
    string Key,
    string Label,
    bool Satisfied,
    bool Required,
    string Detail);

public sealed record MovieProductionPreflightRecommendationDto(
    string Key,
    string Label,
    string Detail,
    string? SuggestedStage = null);

/// <summary>
/// Safe adaptive-resolution output for a production preflight. It contains no provider,
/// model, prompt, credential, or upstream execution identifiers.
/// </summary>
public sealed record MovieProductionAdaptiveResolutionDto(
    string SourceResolution,
    string TargetResolution,
    string ProcessingPath,
    string QualityTier,
    decimal QualityConfidence,
    decimal MinimumQualityConfidence,
    bool QcEscalationRequired,
    string? EscalateToSourceResolution,
    IReadOnlyList<string> ReasonCodes);

/// <summary>
/// User-safe quote identity. Provider and model keys remain server-side; the opaque
/// fingerprint binds the displayed maximum USD amount to the selected adapter/model,
/// adaptive profile, source version, duration and current pricing route.
/// </summary>
public sealed record MovieProductionPriceIntentDto(
    decimal ExpectedMaximumAmountUsd,
    string Currency,
    string QuoteFingerprint);

/// <summary>
/// User-safe, read-only production hand-off decision. This is a preview only: it never
/// creates a generation job, persists a production version, calls a provider, or charges a
/// customer. The same service is re-evaluated immediately before a render is queued.
/// </summary>
public sealed record MovieProductionPreflightDto(
    int SchemaVersion,
    Guid MovieShotId,
    Guid? SourceProductionVersionId,
    bool IsExpensiveProduction,
    bool CanProceed,
    string Decision,
    string Summary,
    IReadOnlyList<MovieProductionPreflightCheckDto> Checks,
    IReadOnlyList<MovieProductionPreflightRecommendationDto> Recommendations,
    MovieProductionAdaptiveResolutionDto AdaptiveResolution,
    GenerationCostPreviewDto CostGuardrails,
    string? RejectionCode = null,
    string? RejectionMessage = null,
    MovieProductionPriceIntentDto? PriceIntent = null,
    string? QuoteFingerprint = null)
{
    // Omitted for accounts that have never opted in. A null price means the
    // account opted in but this shot has no eligible lower-priced route.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MovieEconomyOfferDto? EconomyOffer { get; init; }
}

public sealed record MovieEconomyOfferDto(MovieProductionPriceIntentDto? PriceIntent);

public interface IMovieProductionPreflightService
{
    Task<MovieProductionPreflightDto?> EvaluateAsync(
        Guid userId,
        Guid shotId,
        MovieProductionPreflightRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record MovieProductionAdaptivePlan(
    string SourceResolution,
    string TargetResolution,
    string ProcessingPath,
    string QualityTier,
    AdaptiveResolution.AdaptiveResolutionDirectorRecommendation Recommendation);

/// <summary>
/// Creates a non-secret client round-trip fingerprint for a production price preview.
/// The raw adapter/model identifiers are included only in the hash input and never returned.
/// </summary>
public static class MovieProductionQuoteFingerprint
{
    public static MovieProductionPriceIntentDto? Create(
        Guid shotId,
        Guid? sourceProductionVersionId,
        string aspectRatio,
        int durationSeconds,
        string? providerKey,
        string? modelKey,
        MovieProductionAdaptivePlan plan,
        MovieGenerationCostEstimate estimate,
        bool legacyProviderQuote = false, Guid? approvedFrameId = null, string? shotPrompt = null,
        decimal markupPercent = 30m, Guid? routingRevision = null, bool generateAudio = false, string? speechRevision = null, MovieLayerMix? soundLayers = null)
    {
        if (string.IsNullOrWhiteSpace(providerKey)
            || string.IsNullOrWhiteSpace(modelKey)
            || !estimate.IsEstimated
            || estimate.MaximumAmountUsd is not { } maximumAmountUsd
            || !string.Equals(estimate.Currency, UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase))
            return null;

        var canonicalQuote = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "movie-production-quote-v1",
            shotId,
            sourceProductionVersionId,
            aspectRatio = aspectRatio.Trim(),
            durationSeconds,
            providerKey = providerKey.Trim().ToUpperInvariant(),
            modelKey = modelKey.Trim().ToUpperInvariant(),
            plan.SourceResolution,
            plan.TargetResolution,
            plan.ProcessingPath,
            plan.QualityTier,
            estimate.State,
            estimate.MinimumAmountUsd,
            estimate.MaximumAmountUsd,
            currency = estimate.Currency.Trim().ToUpperInvariant(),
            estimate.PricingVersion,
            estimate.PricingEffectiveAtUtc,
            estimate.PricingSource,
            components = estimate.Components
                .OrderBy(item => item.Dimension, StringComparer.Ordinal)
                .ThenBy(item => item.Quantity)
                .ThenBy(item => item.Unit, StringComparer.Ordinal)
                .ThenBy(item => item.MinimumUsd)
                .ThenBy(item => item.MaximumUsd)
                .Select(item => new
                {
                    item.Dimension,
                    item.Quantity,
                    item.Unit,
                    item.MinimumUsd,
                    item.MaximumUsd,
                })
                .ToArray(),
        });
        var providerFingerprint = Convert.ToHexString(SHA256.HashData(canonicalQuote)).ToLowerInvariant();
        // Existing admitted jobs retain their original provider-only confirmation during recovery.
        if (approvedFrameId.HasValue)
            providerFingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { providerFingerprint, approvedFrameId, shotPrompt }))).ToLowerInvariant();
        if (speechRevision != null)
            providerFingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { providerFingerprint, speechRevision }))).ToLowerInvariant();
        if (soundLayers != null)
            providerFingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { providerFingerprint, soundLayers }))).ToLowerInvariant();
        if (generateAudio)
            providerFingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { providerFingerprint, generateAudio }))).ToLowerInvariant();
        if (legacyProviderQuote)
            return new MovieProductionPriceIntentDto(maximumAmountUsd, UsageCurrencies.Usd, providerFingerprint);

        if (routingRevision.HasValue)
            providerFingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { providerFingerprint, routingRevision }))).ToLowerInvariant();
        var customerMaximum = decimal.Round(maximumAmountUsd * (1m + markupPercent / 100m), 8, MidpointRounding.AwayFromZero);
        var customerQuote = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "movie-customer-render-quote-v1",
            providerFingerprint,
            markupPercent,
            customerMaximum,
        });
        var fingerprint = Convert.ToHexString(SHA256.HashData(customerQuote)).ToLowerInvariant();
        return new MovieProductionPriceIntentDto(customerMaximum, UsageCurrencies.Usd, fingerprint);
    }

    public static bool Matches(
        MovieProductionPriceIntentDto? current,
        decimal? expectedMaximumAmountUsd,
        string? expectedQuoteFingerprint) =>
        current is not null
        && expectedMaximumAmountUsd == current.ExpectedMaximumAmountUsd
        && !string.IsNullOrWhiteSpace(expectedQuoteFingerprint)
        && string.Equals(expectedQuoteFingerprint.Trim(), current.QuoteFingerprint, StringComparison.Ordinal);
}

/// <summary>
/// Builds the exact adaptive plan used by both preflight and the render orchestrator.
/// Keeping this calculation shared prevents the preview and the server-trusted queue path
/// from silently choosing different source resolutions or mastering paths.
/// </summary>
public static class MovieProductionAdaptivePlanBuilder
{
    // Align adaptive quality with the very same inherited clip duration used
    // by queue admission and cost estimation. Timeline duration is not a
    // provider-sized clip; invalid values are rejected by admission separately.
    internal static int ResolveAdaptiveDurationSeconds(MovieShot shot) =>
        Math.Clamp(shot.DurationSeconds ?? shot.Scene.DurationSeconds
            ?? Math.Min(shot.Scene.MovieProject.DurationSeconds, 60), 1, 3_600);

    public static MovieProductionAdaptivePlan Build(MovieShot shot, string? targetResolution, string? qualityTier)
    {
        var target = string.IsNullOrWhiteSpace(targetResolution) ? MovieResolutionTiers.P1080 : targetResolution.Trim();
        if (!MovieResolutionTiers.TryGet(target, out var targetTier))
            throw new MovieProductionValidationException("PRODUCTION_TARGET_RESOLUTION_INVALID", "Choose a supported production resolution.");
        var quality = DirectorQualityLevels.QualityTiers.FirstOrDefault(item =>
            string.Equals(item, string.IsNullOrWhiteSpace(qualityTier) ? DirectorQualityLevels.Standard : qualityTier.Trim(), StringComparison.OrdinalIgnoreCase));
        if (quality is null)
            throw new MovieProductionValidationException("PRODUCTION_QUALITY_INVALID", "Choose a supported production quality level.");

        var director = new AdaptiveResolution.AdaptiveResolutionDirector();
        var recommendation = director.Recommend(new AdaptiveResolution.AdaptiveResolutionDirectorRequest
        {
            MasterTargetResolution = targetTier.Code,
            QualityTier = quality,
            DurationSeconds = ResolveAdaptiveDurationSeconds(shot),
            Importance = string.IsNullOrWhiteSpace(shot.Purpose) ? 50 : 70,
            MotionComplexity = string.IsNullOrWhiteSpace(shot.CameraMotion) ? 35 : 65,
            CameraComplexity = string.IsNullOrWhiteSpace(shot.CameraAndFraming) ? 35 : 60,
            ContinuitySensitivity = string.IsNullOrWhiteSpace(shot.ContinuityReferences) ? 40 : 75,
            RequiredQualityDimensions = [],
            Constraints = new AdaptiveResolutionWave3Constraints(false, null, true),
        });
        return new(recommendation.SourceResolution, recommendation.MasterTargetResolution, recommendation.PipelinePath, quality, recommendation);
    }
}

public sealed class MovieProductionPreflightService(
    TaslimDbContext db,
    MovieCollaborationAccess collaboration,
    IMovieProductionReferencePackageService references,
    IMovieCharacterContinuityService continuity,
    IMovieVideoProvider configuredProvider,
    IMovieGenerationCostEstimator costEstimator,
    IGenerationCostGuardrailService costGuardrails, MovieRouteSelector? routes = null) : IMovieProductionPreflightService
{
    internal static string SceneDirection(string sceneKind, bool syncRecording) =>
        $"Detected {sceneKind}." + (syncRecording
            ? " Your approved recording will be sent to the video service to guide lip movements. The first frame may differ from your approved image. Check timing after rendering."
            : "");

    public async Task<MovieProductionPreflightDto?> EvaluateAsync(
        Guid userId,
        Guid shotId,
        MovieProductionPreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = await EvaluateRouteAsync(userId, shotId, request, cancellationToken);
        // Only a fresh preview may offer a second price. A confirmed request
        // always validates the single exact route attached to its fingerprint.
        if (result?.PriceIntent == null || request.EconomyRender || request.ConfirmationAccepted
            || request.ExpectedMaximumAmountUsd.HasValue || request.ExpectedQuoteFingerprint != null
            || (!result.CanProceed && result.Decision != MovieProductionPreflightDecisionCodes.CostConfirmationRequired)
            || !await MovieEconomyRender.AllowedAsync(db, userId, cancellationToken))
            return result;

        MovieProductionPriceIntentDto? lower = null;
        if (!request.GenerateAudio && result.AdaptiveResolution.TargetResolution == MovieResolutionTiers.P1080
            && routes?.HasEconomyAdapter == true)
        {
            var batch = await EvaluateRouteAsync(userId, shotId, request with { EconomyRender = true }, cancellationToken);
            if (batch?.PriceIntent is { } quote && (batch.CanProceed || batch.Decision == MovieProductionPreflightDecisionCodes.CostConfirmationRequired)
                && quote.Currency == UsageCurrencies.Usd && quote.ExpectedMaximumAmountUsd > 0
                && quote.ExpectedMaximumAmountUsd < result.PriceIntent.ExpectedMaximumAmountUsd
                && quote.QuoteFingerprint != result.PriceIntent.QuoteFingerprint)
                lower = quote;
        }
        return result with { EconomyOffer = new(lower) };
    }

    private async Task<MovieProductionPreflightDto?> EvaluateRouteAsync(
        Guid userId, Guid shotId, MovieProductionPreflightRequest request, CancellationToken cancellationToken)
    {
        var shot = await db.MovieShots.AsNoTracking()
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject).ThenInclude(item => item.Guide)
            .Include(item => item.ProductionVersions)
            .FirstOrDefaultAsync(item => item.Id == shotId, cancellationToken);
        if (shot is null || !await collaboration.HasPermissionAsync(userId, shot.Scene.MovieProjectId, MoviePermissions.Generate, cancellationToken))
            return null;

        var plan = MovieProductionAdaptivePlanBuilder.Build(shot, request.TargetResolution, request.QualityTier);
        var selectedDuration = shot.DurationSeconds ?? shot.Scene.DurationSeconds
            ?? Math.Min(shot.Scene.MovieProject.DurationSeconds, 60);
        var layers = MovieLayerMix.ForShot(shot.Scene.MovieProject, shot);
        var speech = await MovieLayerMix.PerformanceAsync(db, shot, layers, cancellationToken);
        var sceneKind = MovieSceneRouting.Shot(shot, speech);
        var route = routes == null ? MovieEconomyRender.Fallback(configuredProvider, plan, request.EconomyRender)
            : await routes.SelectAsync(configuredProvider, plan, selectedDuration, shot.Scene.MovieProject.AspectRatio,
                cancellationToken, userId, request.EconomyRender, sceneKind);
        var provider = route.Provider;
        if (route.VoiceSync && speech.Recorded) speech = speech.WithReference(true);
        if (MovieOutputProfile.Find(provider.Key) != null) plan = MovieRouteSelector.Native(plan);
        else if (request.GenerateAudio || shot.Scene.MovieProject.OutputSettingsJson != null) provider = new UnavailableMovieVideoProvider();
        var package = await references.GetForShotAsync(userId, shotId, cancellationToken);
        var readiness = MovieShotReadiness.Evaluate(shot);
        var versions = shot.ProductionVersions;
        var approvedStoryboard = versions.Any(item =>
            item.Stage == MovieProductionStages.ApprovedStoryboard && item.Status == MovieProductionVersionStatuses.Approved);
        var source = request.SourceProductionVersionId.HasValue
            ? versions.FirstOrDefault(item => item.Id == request.SourceProductionVersionId.Value)
            : null;
        var approvedMotionPreview = source is not null
            && source.Stage == MovieProductionStages.MotionPreview
            && source.Status == MovieProductionVersionStatuses.Approved;

        var approvedFrameId = await MovieApprovedRenderFrame.ResolveAsync(db, shot.Scene.MovieProject, shotId, source?.Id, cancellationToken);
        var packageWarnings = package?.Warnings ?? [];
        var blockingPackageWarnings = packageWarnings.Where(IsBlockingReferenceWarning).ToArray();
        var checks = new List<MovieProductionPreflightCheckDto>
        {
            new(MovieProductionPreflightCheckKeys.ShotPlan, "Shot plan", readiness.Ready, false,
                readiness.Ready ? "The shot plan is complete." : readiness.Summary),
            new(MovieProductionPreflightCheckKeys.Storyboard, "Approved storyboard", approvedStoryboard, true,
                approvedStoryboard ? "An approved storyboard is available." : "Create and approve a storyboard before motion work."),
            new(MovieProductionPreflightCheckKeys.Keyframe, "Approved source keyframe", approvedFrameId.HasValue, true,
                approvedFrameId.HasValue ? "The approved source image is available." : "Choose and approve a source image for this motion check."),
            new(MovieProductionPreflightCheckKeys.MotionPreview, "Approved motion preview", approvedMotionPreview, true,
                approvedMotionPreview ? "The selected motion preview is approved." : "Create and approve a motion preview before the production render."),
            BuildReferencePackageCheck(package, blockingPackageWarnings),
        };

        var adaptiveSatisfied = !plan.Recommendation.QcEscalationRequired;
        checks.Add(new MovieProductionPreflightCheckDto(
            MovieProductionPreflightCheckKeys.AdaptiveQuality,
            "Adaptive quality confidence",
            adaptiveSatisfied,
            true,
            adaptiveSatisfied
                ? $"The {plan.SourceResolution} source plan meets the {plan.Recommendation.QualityRequirement.MinimumConfidence:0.##} quality floor."
                : $"Quality confidence {plan.Recommendation.QualityConfidence:0.##} is below the {plan.Recommendation.QualityRequirement.MinimumConfidence:0.##} floor; review the higher-source escalation."));

        // The queue checks the real selected adapter before creating a clip, job or
        // usage reservation. Use its exact provider-owned decision in this read-only
        // preview: a film timeline is not one provider-sized video clip.
        var durationInPlatformRange = selectedDuration is >= 1 and <= 3_600;
        var admissionError = durationInPlatformRange
            ? MovieProductionGenerationOrchestrator.EvaluateProductionClipAdmission(
                provider, selectedDuration, plan.SourceResolution, plan.TargetResolution,
                plan.QualityTier, plan.ProcessingPath, shot.Scene.MovieProject.AspectRatio)
            : new MovieProductionValidationException(
                "MOVIE_CLIP_DURATION_UNSUPPORTED",
                "The selected shot or scene duration cannot be rendered as one clip. Create shorter shots or use a validated segmentation workflow.");
        if (admissionError is null && (!provider.SupportsApprovedProductionFrame || !provider.SupportsProductionShotPrompt))
            admissionError = new MovieProductionValidationException("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED", "Choose a video profile that supports the approved image and shot directions.");
        // Duration support is independent of provider availability. An unavailable
        // adapter with no declared duration range must not be advertised as
        // supporting this clip merely because availability was checked first.
        var clipDurationAccepted = durationInPlatformRange
            && provider.SceneClipDurationRange is { } clipDurationRange
            && clipDurationRange.Supports(selectedDuration);
        checks.Add(new MovieProductionPreflightCheckDto(
            MovieProductionPreflightCheckKeys.ClipDuration,
            "Single production clip duration", clipDurationAccepted, true,
            clipDurationAccepted
                ? "The selected adapter accepts this single-clip duration."
                : provider.SceneClipDurationRange is null
                    ? "The selected adapter has not declared a verified single-clip duration range."
                    : "Create shorter shots or use a validated segmentation workflow; the selected clip is outside the supported duration."));
        checks.Add(new MovieProductionPreflightCheckDto(
            MovieProductionPreflightCheckKeys.ProviderAdmission,
            "Video provider output capability", admissionError is null, true,
            admissionError?.Message ?? "The selected adapter supports this output profile and scene-clip operation."));

        // A read-only, non-persisted continuity preview keeps the provider
        // prompt floor consistent with actual queue admission. Any custom title
        // supplied later remains subject to the queue's own validation.
        var minimumPromptCharacters = MovieProductionGenerationOrchestrator.BuildProductionPromptPayloads(
            shot, shot.Scene.MovieProject.Title, provider).MinimumCharacters;
        var continuityPreview = await continuity.BuildSnapshotForTargetAsync(
            shot.Scene.MovieProjectId, shot.Scene.Id, shot.Id,
            persist: false, cancellationToken);
        if (MovieOutputProfile.Find(provider.Key) != null)
            checks.Add(new MovieProductionPreflightCheckDto("scene_route", "Scene direction", true, false,
                SceneDirection(sceneKind, route.VoiceSync && speech.Recorded)));
        var speechError = speech.Error ?? (request.GenerateAudio
            ? "Use Dialogue for speech and the sound editor for effects." : null);
        if (speechError != null || speech.Revision != null)
            checks.Add(new MovieProductionPreflightCheckDto("dialogue_approval", "Dialogue approval", speechError == null, true,
                speechError ?? "Approved recordings will play in the voiced preview and final export."));
        var (promptFits, providerText) = MovieProductionPrompt.Prepare(provider, shot,
            shot.Scene.MovieProject.Title, minimumPromptCharacters, continuityPreview, request.GenerateAudio, speech);
        var promptLimitMessage = provider.SupportsProductionShotPrompt
            ? $"The shot action and locked character details must fit within {provider.SceneClipPromptMaxCharacters} characters for this provider."
            : "Shorten creative directions or character continuity to fit the video adapter.";
        checks.Add(new MovieProductionPreflightCheckDto(
            MovieProductionPreflightCheckKeys.PromptCapacity,
            "Creative text capacity", promptFits, true,
            providerText is not null && promptFits
                ? "The selected profile will use the approved image and this shot’s directions."
                : promptFits ? "The current creative directions and continuity context fit the selected adapter's declared limit."
                : promptLimitMessage));

        // Preserve the source duration when valid; any invalid value is a
        // read-only estimate placeholder and cannot authorize an actual render.
        var durationSeconds = Math.Clamp(selectedDuration, 1, 3_600);
        var providerModelKey = string.IsNullOrWhiteSpace(provider.SceneClipPricingModelKey)
            ? null
            : provider.SceneClipPricingModelKey.Trim();
        var estimate = providerModelKey is null
            ? MovieGenerationCostEstimate.Unevaluated(MovieGenerationCostEstimateReasons.CapabilityMetadataMissing)
            : await costEstimator.EstimateAsync(
                new MovieGenerationCostRequest(durationSeconds, plan.SourceResolution, plan.TargetResolution, plan.QualityTier, plan.ProcessingPath),
                selectedProviderKey: provider.Key,
                selectedModelKey: providerModelKey,
                cancellationToken: cancellationToken);
        var priceIntent = admissionError is null && clipDurationAccepted
            ? MovieProductionQuoteFingerprint.Create(
                shot.Id, request.SourceProductionVersionId, shot.Scene.MovieProject.AspectRatio,
                selectedDuration, provider.Key, providerModelKey, plan, estimate, approvedFrameId: approvedFrameId, shotPrompt: providerText,
                markupPercent: route.Markup, routingRevision: route.Revision, generateAudio: request.GenerateAudio, speechRevision: speech.Revision, soundLayers: layers)
            : null;
        var quoteWasProvided = request.ExpectedMaximumAmountUsd.HasValue
            || !string.IsNullOrWhiteSpace(request.ExpectedQuoteFingerprint);
        var quoteMatches = !quoteWasProvided
            || MovieProductionQuoteFingerprint.Matches(
                priceIntent, request.ExpectedMaximumAmountUsd, request.ExpectedQuoteFingerprint);
        var priceIntentSatisfied = priceIntent is not null && quoteMatches;
        checks.Add(new MovieProductionPreflightCheckDto(
            MovieProductionPreflightCheckKeys.PriceIntent,
            "Render price",
            priceIntentSatisfied,
            true,
            priceIntent is null
                ? "A verified USD price is unavailable for these settings."
                : quoteMatches
                    ? "The maximum USD estimate covers the selected render settings."
                    : "The price or render settings changed. Refresh the quote before rendering."));
        var guardrail = await costGuardrails.EvaluateAsync(
            userId,
            shot.Scene.MovieProject.WorkspaceId,
            shot.Scene.MovieProject.ProjectId,
            estimate.ToGenerationCostEstimate(),
            request.ConfirmationAccepted,
            cancellationToken);
        checks.Add(new MovieProductionPreflightCheckDto(
            MovieProductionPreflightCheckKeys.CostGuardrails,
            "Cost safety review",
            guardrail.CanProceed,
            true,
            guardrail.CanProceed
                ? priceIntent is not null
                    ? "The estimate is within the configured spending limits."
                    : "The request needs a verified USD quote before it can be queued."
                : guardrail.RejectionMessage ?? "Review the server-side cost safety decision before continuing."));

        var recommendations = BuildRecommendations(readiness, approvedStoryboard, approvedFrameId.HasValue, approvedMotionPreview, source, package, blockingPackageWarnings, plan, guardrail, request.ConfirmationAccepted, priceIntent, quoteMatches);
        if (!clipDurationAccepted && admissionError?.Code == "MOVIE_CLIP_DURATION_UNSUPPORTED")
            recommendations = recommendations.Concat([
                new MovieProductionPreflightRecommendationDto("shorten_production_shot",
                    "Create shorter shots", "Split the selected shot into adapter-supported clips before production.")]).ToArray();
        else if (admissionError?.Code == "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED")
            recommendations = recommendations.Concat([
                new MovieProductionPreflightRecommendationDto("choose_supported_video_profile",
                    "Choose a supported output profile", "The selected output quality or resolution cannot be executed as priced.")]).ToArray();
        if (!promptFits)
            recommendations = recommendations.Concat([
                new MovieProductionPreflightRecommendationDto("shorten_production_prompt",
                    "Review shot directions", promptLimitMessage)]).ToArray();
        if (speechError != null)
            recommendations = recommendations.Prepend(new MovieProductionPreflightRecommendationDto(
                "review_dialogue", "Review the shot dialogue", speechError)).ToArray();
        var requiredChecksPassed = checks.Where(item => item.Required).All(item => item.Satisfied);
        // An unavailable or incompatible video adapter is a hard production
        // blocker even when reference work is incomplete. Report the actionable
        // provider problem first rather than suggesting that completing reference
        // assets alone will make the render executable.
        var decision = requiredChecksPassed
            ? MovieProductionPreflightDecisionCodes.Ready
            : speechError != null ? "DIALOGUE_APPROVAL_REQUIRED"
            : admissionError?.Code == "MOVIE_PROVIDER_UNAVAILABLE"
                ? MovieProductionPreflightDecisionCodes.ProviderUnavailable
                : !clipDurationAccepted
                    ? MovieProductionPreflightDecisionCodes.ClipDurationUnsupported
                    : admissionError?.Code == "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED"
                        ? MovieProductionPreflightDecisionCodes.ExecutionIntentUnsupported
                        : approvedMotionPreview && !approvedFrameId.HasValue
                            ? MovieProductionPreflightDecisionCodes.ReferenceWorkRequired
                        : quoteWasProvided && !quoteMatches
                            ? MovieProductionPreflightDecisionCodes.PriceQuoteStale
                        : !promptFits
                            ? MovieProductionPreflightDecisionCodes.PromptCapacityUnsupported
                            : checks.Any(item => !item.Satisfied && item.Key is MovieProductionPreflightCheckKeys.Storyboard or MovieProductionPreflightCheckKeys.Keyframe or MovieProductionPreflightCheckKeys.MotionPreview or MovieProductionPreflightCheckKeys.ReferencePackage)
                            ? MovieProductionPreflightDecisionCodes.ReferenceWorkRequired
                            : !adaptiveSatisfied
                                ? MovieProductionPreflightDecisionCodes.QualityReviewRequired
                                : priceIntent is null
                                    ? MovieProductionPreflightDecisionCodes.PriceIntentUnsupported
                                : !guardrail.CanProceed && guardrail.ConfirmationRequired
                                    ? MovieProductionPreflightDecisionCodes.CostConfirmationRequired
                                    : MovieProductionPreflightDecisionCodes.CostGuardrailBlocked;
        var canProceed = requiredChecksPassed;
        var summary = speechError != null ? speechError : canProceed
            ? "Cheap reference work, adaptive quality, provider capability, and server-side cost safety checks are ready for production."
            : decision == MovieProductionPreflightDecisionCodes.ClipDurationUnsupported
                ? "Create shorter shots or use validated segmentation before production."
                : decision == MovieProductionPreflightDecisionCodes.PromptCapacityUnsupported
                    ? promptLimitMessage
                : decision == MovieProductionPreflightDecisionCodes.ReferenceWorkRequired
                    ? "Complete the recommended reference work before starting this expensive production pass."
                    : decision == MovieProductionPreflightDecisionCodes.PriceQuoteStale
                        ? "The selected adapter or maximum price changed after preview. Refresh the quote and review it again."
                        : decision == MovieProductionPreflightDecisionCodes.PriceIntentUnsupported
                            ? "Production requires a verified USD price for these settings."
                    : decision is MovieProductionPreflightDecisionCodes.ProviderUnavailable or MovieProductionPreflightDecisionCodes.ExecutionIntentUnsupported
                        ? admissionError!.Message
                        : decision == MovieProductionPreflightDecisionCodes.QualityReviewRequired
                            ? "Review the adaptive quality escalation before starting production."
                            : guardrail.RejectionMessage ?? "Review the production preflight before continuing.";
        var rejectionCode = speechError != null ? "DIALOGUE_APPROVAL_REQUIRED" : canProceed ? null
            : decision == MovieProductionPreflightDecisionCodes.ClipDurationUnsupported
                ? "MOVIE_CLIP_DURATION_UNSUPPORTED"
                : decision is MovieProductionPreflightDecisionCodes.ProviderUnavailable or MovieProductionPreflightDecisionCodes.ExecutionIntentUnsupported
                    ? admissionError!.Code
                : decision == MovieProductionPreflightDecisionCodes.PromptCapacityUnsupported
                    ? "MOVIE_CLIP_PROMPT_UNSUPPORTED"
                    : decision == MovieProductionPreflightDecisionCodes.PriceQuoteStale
                        ? "MOVIE_PRODUCTION_QUOTE_STALE"
                        : decision == MovieProductionPreflightDecisionCodes.PriceIntentUnsupported
                            ? "MOVIE_PRODUCTION_PRICE_UNAVAILABLE"
                    : decision == MovieProductionPreflightDecisionCodes.CostConfirmationRequired
                        ? "GENERATION_CONFIRMATION_REQUIRED"
                        : guardrail.RejectionCode ?? "PRODUCTION_PREFLIGHT_REQUIRED";
        var rejectionMessage = canProceed ? null : summary;

        return new MovieProductionPreflightDto(
            2,
            shot.Id,
            request.SourceProductionVersionId,
            true,
            canProceed,
            decision,
            summary,
            checks,
            recommendations,
            new MovieProductionAdaptiveResolutionDto(
                plan.SourceResolution,
                plan.TargetResolution,
                plan.ProcessingPath,
                plan.QualityTier,
                plan.Recommendation.QualityConfidence,
                plan.Recommendation.QualityRequirement.MinimumConfidence,
                plan.Recommendation.QcEscalationRequired,
                plan.Recommendation.Escalation.EscalateToSourceResolution,
                plan.Recommendation.ReasonCodes),
            GenerationCostPreviewMapper.ToDto(guardrail),
            rejectionCode,
            rejectionMessage,
            priceIntent,
            priceIntent?.QuoteFingerprint);
    }

    // A missing canonical reference package is a blocking condition even if the
    // warning list is empty: unavailable references cannot be treated as approved.
    internal static MovieProductionPreflightCheckDto BuildReferencePackageCheck(
        MovieProductionReferencePackageDto? package,
        IReadOnlyCollection<MovieProductionReferenceWarningDto> blockingWarnings)
    {
        var satisfied = package is not null && blockingWarnings.Count == 0;
        var detail = package is null
            ? "The reference package is unavailable; resolve the reference context before production."
            : blockingWarnings.Count == 0
                ? "No blocking reference conflicts were found."
                : $"Resolve {blockingWarnings.Count} blocking reference conflict{(blockingWarnings.Count == 1 ? "" : "s")} before production.";
        return new(MovieProductionPreflightCheckKeys.ReferencePackage, "Reference package", satisfied, true, detail);
    }

    internal static MovieProductionPreflightCheckDto BuildClipDurationCheck(
        int? shotDurationSeconds, int? sceneDurationSeconds, int movieDurationSeconds)
    {
        var selectedDuration = shotDurationSeconds ?? sceneDurationSeconds ?? Math.Min(movieDurationSeconds, 60);
        var valid = selectedDuration is >= 1 and <= 3_600;
        return new(MovieProductionPreflightCheckKeys.ClipDuration, "Single production clip duration", valid, true,
            valid
                ? "The selected shot is within the platform's single-clip duration ceiling. Provider-specific limits are checked separately."
                : "The selected shot or scene duration cannot be rendered as one clip. Create shorter shots or use a validated segmentation workflow.");
    }

    internal static MovieProductionPreflightCheckDto BuildProviderAdmissionCheck(bool available, bool supportsSceneClip)
    {
        var satisfied = available && supportsSceneClip;
        return new(MovieProductionPreflightCheckKeys.ProviderAdmission, "Video generation availability", satisfied, true,
            satisfied
                ? "An enabled video route supports scene clips. The queue still validates priced output and duration capabilities."
                : "No enabled video route can generate scene clips. Configure an approved video provider before production.");
    }

    private static IReadOnlyList<MovieProductionPreflightRecommendationDto> BuildRecommendations(
        MovieShotReadinessDto readiness,
        bool approvedStoryboard,
        bool approvedKeyframe,
        bool approvedMotionPreview,
        MovieProductionVersion? source,
        MovieProductionReferencePackageDto? package,
        IReadOnlyList<MovieProductionReferenceWarningDto> blockingWarnings,
        MovieProductionAdaptivePlan plan,
        GenerationCostPreflightResult guardrail,
        bool confirmationAccepted,
        MovieProductionPriceIntentDto? priceIntent,
        bool quoteMatches)
    {
        var recommendations = new List<MovieProductionPreflightRecommendationDto>();
        if (!readiness.Ready)
            recommendations.Add(new("complete_shot_plan", "Complete the shot plan", "Add the missing planning fields so the reference hand-off is explicit before production.", MovieProductionStages.ShotPlan));
        if (!approvedStoryboard)
            recommendations.Add(new("approve_storyboard", "Approve a storyboard", "Create a low-cost visual plan and approve it before generating motion.", MovieProductionStages.ApprovedStoryboard));
        if (!approvedKeyframe)
            recommendations.Add(new("approve_keyframe", "Approve a source keyframe", "Generate a single source frame, review continuity, and approve it before any expensive video pass.", MovieProductionStages.ApprovedKeyframe));
        if (!approvedMotionPreview || source is null)
            recommendations.Add(new("approve_motion_preview", "Approve a motion preview", "Use a short motion check to salvage framing and continuity before committing to a production render.", MovieProductionStages.MotionPreview));
        if (package is null)
            recommendations.Add(new("rebuild_reference_package", "Review the reference hand-off", "The canonical reference package could not be assembled; resolve the reference context before production."));
        else
        {
            foreach (var warning in package.Warnings.Where(item => !blockingWarnings.Contains(item)))
                recommendations.Add(new($"reference_warning:{warning.Code}", "Review a continuity reference", warning.Message));
            foreach (var warning in blockingWarnings)
                recommendations.Add(new($"resolve_reference:{warning.Code}", "Resolve a blocking reference conflict", warning.Message));
        }
        if (plan.Recommendation.QcEscalationRequired)
            recommendations.Add(new("review_adaptive_escalation", "Review the higher-source option", plan.Recommendation.Escalation.EscalateToSourceResolution is null
                ? "The selected source does not meet the adaptive quality floor; review QC before production."
                : $"Review {plan.Recommendation.Escalation.EscalateToSourceResolution} as the higher-source option before production."));
        if (priceIntent is null)
            recommendations.Add(new("verify_model_price", "Verify the render price", "Check the USD price for the selected settings before rendering."));
        else if (!quoteMatches)
            recommendations.Add(new("refresh_price_quote", "Refresh the production quote", "Re-run the read-only preflight and confirm the current maximum USD estimate."));
        if (!guardrail.CanProceed)
            recommendations.Add(new("review_cost_safety", confirmationAccepted ? "Resolve the cost safety block" : "Review the server-side cost safety decision", guardrail.RejectionMessage ?? "The request cannot proceed under the current cost safety settings."));
        else if (guardrail.ConfirmationRequired && !confirmationAccepted)
            recommendations.Add(new("confirm_cost_safety", "Confirm the production estimate", "The server-side cost safety review requires explicit confirmation before queueing."));
        return recommendations;
    }

    private static bool IsBlockingReferenceWarning(MovieProductionReferenceWarningDto warning) =>
        warning.Code.Contains("hard_continuity_conflict", StringComparison.OrdinalIgnoreCase)
        || warning.Code.Contains("blocking", StringComparison.OrdinalIgnoreCase)
        || warning.Code.Contains("critical", StringComparison.OrdinalIgnoreCase)
        || warning.Severity.Equals("error", StringComparison.OrdinalIgnoreCase)
        || warning.Severity.Equals("critical", StringComparison.OrdinalIgnoreCase)
        || warning.Severity.Equals("blocking", StringComparison.OrdinalIgnoreCase);
}
