using System.Text.Json;
using System.Data;
using System.Data.Common;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public static class MovieShotExecutionOperations
{
    public const string ImageToVideo = "image-to-video";
}

internal static class MovieShotExecutionIntentFingerprint
{
    public static string Compute(string inputJson) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(inputJson)));
}

public sealed class MovieShotExecutionRequest
{
    public Guid KeyframeVersionId { get; set; }
    public string? Title { get; set; }
    public string? Label { get; set; }
    public string QualityLevel { get; set; } = MovieQualityLevels.Standard;
    public string? SourceResolution { get; set; }
    public string MasterResolution { get; set; } = MovieResolutionTiers.P1080;
    public string ProcessingPath { get; set; } = MovieResolutionPathKinds.Native;
    public int TakeCount { get; set; } = 1;
    public bool AllowReferenceReadinessOverride { get; set; }
    public string? ReferenceReadinessOverrideReason { get; set; }
    /// <summary>
    /// Paid generation is fail-closed: the server evaluates the shared cost
    /// guardrail before queueing and requires an explicit confirmation for an
    /// expensive or unestimable request.
    /// </summary>
    public bool ConfirmationAccepted { get; set; }
}

public sealed record MovieShotExecutionResolutionDto(
    string SourceResolution,
    string MasterResolution,
    string ProcessingPath,
    bool UpscalingRequested);

public sealed record MovieShotExecutionCandidateDto(
    Guid TakeId,
    Guid ClipId,
    Guid GenerationJobId,
    int TakeNumber,
    int TakeCount,
    string Status,
    GenerationJobDto Job);

public sealed record MovieShotExecutionResponse(
    Guid ShotId,
    Guid KeyframeVersionId,
    int DurationSeconds,
    string AspectRatio,
    MovieShotExecutionResolutionDto Resolution,
    IReadOnlyList<MovieShotExecutionCandidateDto> Candidates);

public interface IMovieShotExecutionService
{
    Task<MovieShotExecutionResponse?> QueueAsync(
        Guid userId,
        Guid shotId,
        MovieShotExecutionRequest request,
        CancellationToken cancellationToken,
        string? idempotencyKey = null);
}

/// <summary>
/// Queues image-to-video candidates from an approved keyframe without changing
/// the selected/final take pointers. Each candidate is an independent canonical
/// MovieTake tied to its own MovieClip and GenerationJob.
/// </summary>
public sealed class MovieShotExecutionService(
    TaslimDbContext db,
    MovieCollaborationAccess collaboration,
    IGenerationJobService jobs,
    IMovieVideoProvider provider,
    IMovieCharacterContinuityService continuity,
    MovieWorldContinuityProjector worldContinuity,
    IMovieGenerationCostEstimator costEstimator,
    IMovieReferenceReadinessService referenceReadiness,
    IGenerationCostGuardrailService costGuardrails) : IMovieShotExecutionService
{
    private const int MaximumTakes = 8;
    private static readonly TimeSpan AbandonedPlaceholderAge = TimeSpan.FromHours(1);
    private const int MaximumReferencePackageCharacters = 50_000;
    private static readonly TimeSpan BatchIdempotencyLockTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BatchIdempotencyLockPollInterval = TimeSpan.FromMilliseconds(25);

    public async Task<MovieShotExecutionResponse?> QueueAsync(
        Guid userId,
        Guid shotId,
        MovieShotExecutionRequest request,
        CancellationToken cancellationToken,
        string? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var shot = await db.MovieShots
            .Include(item => item.Scene)
                .ThenInclude(item => item.MovieProject)
            .FirstOrDefaultAsync(item => item.Id == shotId, cancellationToken);
        if (shot is null || !await collaboration.HasPermissionAsync(userId, shot.Scene.MovieProjectId, MoviePermissions.Generate, cancellationToken)) return null;

        var keyframe = await db.MovieProductionVersions
            .Include(item => item.AssetReferences)
            .FirstOrDefaultAsync(item => item.Id == request.KeyframeVersionId && item.MovieShotId == shotId, cancellationToken);
        if (keyframe is null)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_KEYFRAME_NOT_FOUND", "The approved keyframe was not found for this shot.");
        if (keyframe.Stage != MovieProductionStages.ApprovedKeyframe || keyframe.Status != MovieProductionVersionStatuses.Approved)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_KEYFRAME_NOT_APPROVED", "Production can only start from an approved keyframe.");

        var durationSeconds = shot.DurationSeconds;
        if (durationSeconds is null or < 1 or > 3600)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_DURATION_INVALID", "The shot must have a duration between 1 second and 60 minutes before production can start.");
        if (string.IsNullOrWhiteSpace(shot.Scene.MovieProject.AspectRatio))
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_ASPECT_INVALID", "The movie aspect ratio is required before production can start.");
        var qualityLevel = request.QualityLevel?.Trim() ?? string.Empty;
        if (!MovieQualityLevels.Supported.Contains(qualityLevel))
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_QUALITY_INVALID", "Choose a supported quality level.");
        if (request.Title?.Trim().Length > 160 || request.Label?.Trim().Length > 160)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_LABEL_TOO_LARGE", "Execution title and label must be 160 characters or fewer.");
        var resolution = NormalizeResolutionPlan(request);
        var referencePackageJson = BuildReferencePackage(keyframe);
        if (referencePackageJson.Length > MaximumReferencePackageCharacters)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_REFERENCE_PACKAGE_TOO_LARGE", "The approved keyframe reference package is too large to execute safely.");

        var takeCount = request.TakeCount;
        if (takeCount is < 1 or > MaximumTakes)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_TAKE_COUNT_INVALID", $"Choose between 1 and {MaximumTakes} takes.");
        var providerModelKey = MovieStudioHelpers.Clean(provider.SceneClipPricingModelKey);
        var normalizedIdempotencyKey = NormalizeIdempotencyKey(idempotencyKey);
        var normalizedLabel = string.IsNullOrWhiteSpace(request.Label) ? null : request.Label.Trim();
        var candidateKeys = Enumerable.Range(1, takeCount).Select(index => CandidateIdempotencyKey(normalizedIdempotencyKey, index)).ToArray();
        var movie = shot.Scene.MovieProject;
        // A session-level lock on this request-scoped DbContext connection spans
        // the shared job service's per-job transactions without leasing a second
        // pooled connection that could starve the job writer under contention.
        await using var idempotencyLock = await AcquireBatchIdempotencyLockAsync(
            userId, normalizedIdempotencyKey, cancellationToken);
        if (normalizedIdempotencyKey is not null)
        {
            var allCandidateKeys = Enumerable.Range(1, MaximumTakes)
                .Select(index => CandidateIdempotencyKey(normalizedIdempotencyKey, index)!)
                .ToArray();
            var existing = await db.MovieTakes
                .Include(item => item.GenerationJob)
                .Include(item => item.MovieClip)
                .Where(item => item.MovieShotId == shotId
                    && item.GenerationJob != null
                    && item.GenerationJob.CreatedByUserId == userId
                    && allCandidateKeys.Contains(item.GenerationJob.IdempotencyKey!))
                .ToListAsync(cancellationToken);
            int? StoredTakeCount(MovieTake take)
            {
                if (take.GenerationJob is null) return null;
                try { return JsonSerializer.Deserialize<MovieGenerationInput>(take.GenerationJob.InputJson)?.TakeCount; }
                catch (JsonException) { return null; }
            }
            bool MatchesCandidate(MovieTake take)
            {
                var job = take.GenerationJob;
                var clip = take.MovieClip;
                if (job is null || clip is null) return false;
                MovieGenerationInput? input;
                try { input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
                catch (JsonException) { return false; }
                if (input is null || input.TakeNumber is not { } takeNumber
                    || takeNumber < 1 || takeNumber > takeCount)
                    return false;
                var expectedTitle = string.IsNullOrWhiteSpace(request.Title)
                    ? $"{movie.Title} — Take {takeNumber}"
                    : request.Title.Trim();
                return string.Equals(job.IdempotencyKey, candidateKeys[takeNumber - 1], StringComparison.Ordinal)
                    && input.Operation == MovieStudioOperations.SceneClip
                    && input.MovieProjectId == movie.Id
                    && input.MovieClipId == take.MovieClipId
                    && input.MovieSceneId == shot.Scene.Id
                    && input.MovieShotId == shot.Id
                    && input.DurationSeconds == durationSeconds.Value
                    && input.AspectRatio == movie.AspectRatio
                    && input.Description == shot.Description
                    && input.SceneJson == SceneSnapshot(shot.Scene)
                    && input.ShotJson == ShotSnapshot(shot)
                    && input.ContinuityGuideJson == clip.ContinuitySnapshotJson
                    && input.ContinuitySnapshotHash == clip.ContinuitySnapshotHash
                    && input.Style == movie.Style
                    && input.Language == movie.Language
                    && input.AdditionalInstructions == movie.AdditionalInstructions
                    && input.SourceProductionVersionId == keyframe.Id
                    && input.ReferencePackageJson == referencePackageJson
                    && input.SourceResolution == resolution.SourceResolution
                    && input.TargetResolution == resolution.MasterResolution
                    && input.MasterResolution is null
                    && input.QualityTier == qualityLevel
                    && input.ProcessingPath == resolution.ProcessingPath
                    && !input.UpscalingRequested
                    && string.IsNullOrWhiteSpace(input.SourceImageUri)
                    && string.IsNullOrWhiteSpace(input.ContinuationProviderJobId)
                    && input.SelectiveRegenerationId is null
                    && string.IsNullOrWhiteSpace(input.ChangedInputsJson)
                    && string.IsNullOrWhiteSpace(input.SelectiveActionType)
                    && string.IsNullOrWhiteSpace(input.SelectiveReason)
                    && string.IsNullOrWhiteSpace(input.CharacterContinuityJson)
                    && string.IsNullOrWhiteSpace(input.FirstFrameImageUri)
                    && string.IsNullOrWhiteSpace(input.LastFrameImageUri)
                    && input.ReferenceImages is not { Count: > 0 }
                    && input.SelectedProviderKey == provider.Key
                    && string.Equals(input.SelectedProviderModelKey, providerModelKey, StringComparison.OrdinalIgnoreCase)
                    && input.TakeCount == takeCount
                    && job.Title == expectedTitle
                    && IdempotencyLabelMatches(take.MetadataJson, normalizedLabel);
            }

            var storedBatchCounts = existing.Select(StoredTakeCount).Distinct().ToArray();
            if (storedBatchCounts.Length == 1
                && storedBatchCounts[0] is { } storedBatchCount
                && storedBatchCount is >= 1 and <= MaximumTakes
                && existing.Count == storedBatchCount)
            {
                if (storedBatchCount == takeCount && existing.All(MatchesCandidate))
                    return ToResponse(shot, keyframe.Id, durationSeconds.Value, resolution, existing.OrderBy(item => item.VersionNumber).ToArray());
                throw new MovieShotExecutionValidationException(
                    "SHOT_EXECUTION_IDEMPOTENCY_REUSED",
                    "This idempotency key was already used for a different shot execution request.");
            }
            if (existing.Count > 0)
                throw new MovieShotExecutionValidationException("SHOT_EXECUTION_IDEMPOTENCY_PARTIAL", "The requested take batch was only partially created; use the original idempotency key to retrieve it.");

            // A generation job commits before its MovieTake link is saved. Also
            // inspect the user/key boundary directly so a job-first replay or a
            // cross-shot key reuse cannot create a second speculative clip.
            var existingJobs = await db.GenerationJobs.AsNoTracking()
                .Where(item => item.CreatedByUserId == userId && allCandidateKeys.Contains(item.IdempotencyKey!))
                .ToListAsync(cancellationToken);
            if (existingJobs.Count > 0)
            {
                int? StoredJobTakeCount(GenerationJob job)
                {
                    try { return JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson)?.TakeCount; }
                    catch (JsonException) { return null; }
                }
                bool MatchesPendingRequest(GenerationJob job)
                {
                    MovieGenerationInput? input;
                    try { input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
                    catch (JsonException) { return false; }
                    if (input is null || input.TakeNumber is not { } takeNumber
                        || takeNumber < 1 || takeNumber > takeCount)
                        return false;
                    var expectedTitle = string.IsNullOrWhiteSpace(request.Title)
                        ? $"{movie.Title} — Take {takeNumber}"
                        : request.Title.Trim();
                    return string.Equals(job.IdempotencyKey, candidateKeys[takeNumber - 1], StringComparison.Ordinal)
                        && input.Operation == MovieStudioOperations.SceneClip
                        && input.MovieProjectId == movie.Id
                        && input.MovieSceneId == shot.Scene.Id
                        && input.MovieShotId == shot.Id
                        && input.DurationSeconds == durationSeconds.Value
                        && input.AspectRatio == movie.AspectRatio
                        && input.Description == shot.Description
                        && input.SceneJson == SceneSnapshot(shot.Scene)
                        && input.ShotJson == ShotSnapshot(shot)
                        && input.Style == movie.Style
                        && input.Language == movie.Language
                        && input.AdditionalInstructions == movie.AdditionalInstructions
                        && input.SourceProductionVersionId == keyframe.Id
                        && input.ReferencePackageJson == referencePackageJson
                        && input.SourceResolution == resolution.SourceResolution
                        && input.TargetResolution == resolution.MasterResolution
                        && input.MasterResolution is null
                        && input.QualityTier == qualityLevel
                        && input.ProcessingPath == resolution.ProcessingPath
                        && !input.UpscalingRequested
                        && string.IsNullOrWhiteSpace(input.SourceImageUri)
                        && string.IsNullOrWhiteSpace(input.ContinuationProviderJobId)
                        && input.SelectiveRegenerationId is null
                        && string.IsNullOrWhiteSpace(input.ChangedInputsJson)
                        && string.IsNullOrWhiteSpace(input.SelectiveActionType)
                        && string.IsNullOrWhiteSpace(input.SelectiveReason)
                        && string.IsNullOrWhiteSpace(input.CharacterContinuityJson)
                        && string.IsNullOrWhiteSpace(input.FirstFrameImageUri)
                        && string.IsNullOrWhiteSpace(input.LastFrameImageUri)
                        && input.ReferenceImages is not { Count: > 0 }
                        && input.SelectedProviderKey == provider.Key
                        && string.Equals(input.SelectedProviderModelKey, providerModelKey, StringComparison.OrdinalIgnoreCase)
                        && input.TakeCount == takeCount
                        && job.Title == expectedTitle;
                }

                var storedJobBatchCounts = existingJobs.Select(StoredJobTakeCount).Distinct().ToArray();
                if (storedJobBatchCounts.Length == 1
                    && storedJobBatchCounts[0] is { } storedJobBatchCount
                    && storedJobBatchCount is >= 1 and <= MaximumTakes
                    && existingJobs.Count == storedJobBatchCount)
                {
                    var pendingBatchMatchesRequest = storedJobBatchCount == takeCount
                        && existingJobs.All(MatchesPendingRequest);
                    if (pendingBatchMatchesRequest)
                    {
                        foreach (var job in existingJobs)
                        {
                            var input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson)!;
                            var canonicalClip = await db.MovieClips.AsNoTracking()
                                .SingleOrDefaultAsync(item => item.Id == input.MovieClipId, cancellationToken);
                            if (canonicalClip is null
                                || canonicalClip.MovieProjectId != movie.Id
                                || canonicalClip.MovieSceneId != shot.Scene.Id
                                || canonicalClip.MovieShotId != shot.Id
                                || canonicalClip.ContinuitySnapshotJson != input.ContinuityGuideJson
                                || canonicalClip.ContinuitySnapshotHash != input.ContinuitySnapshotHash
                                || (canonicalClip.GenerationJobId.HasValue && canonicalClip.GenerationJobId.Value != job.Id))
                            {
                                pendingBatchMatchesRequest = false;
                                break;
                            }
                        }
                    }
                    if (pendingBatchMatchesRequest)
                    {
                        if (existingJobs.All(job => job.Status is GenerationJobStatus.Pending or GenerationJobStatus.Queued or GenerationJobStatus.Running))
                            throw new MovieShotExecutionValidationException(
                                "SHOT_EXECUTION_IDEMPOTENCY_IN_PROGRESS",
                                "A generation batch with this key is being linked. Retry the same request shortly.");
                        if (existingJobs.All(job => job.Status is GenerationJobStatus.Succeeded or GenerationJobStatus.Failed or GenerationJobStatus.Cancelled))
                            throw new MovieShotExecutionValidationException(
                                "SHOT_EXECUTION_IDEMPOTENCY_TERMINAL",
                                "The generation batch has already reached a terminal state. Review it before submitting a new request.");
                        throw new MovieShotExecutionValidationException(
                            "SHOT_EXECUTION_IDEMPOTENCY_PARTIAL",
                            "The generation batch has mixed job states and requires reconciliation before retrying.");
                    }
                    throw new MovieShotExecutionValidationException(
                        "SHOT_EXECUTION_IDEMPOTENCY_REUSED",
                        "This idempotency key was already used for a different shot execution request.");
                }
                throw new MovieShotExecutionValidationException(
                    "SHOT_EXECUTION_IDEMPOTENCY_PARTIAL",
                    "The requested take batch was only partially created; use the original idempotency key to retrieve it.");
            }
        }

        if (await ReconcilePendingShotPlaceholdersAsync(shot.Id, candidateKeys, cancellationToken))
            throw new MovieShotExecutionValidationException(
                "SHOT_EXECUTION_IDEMPOTENCY_IN_PROGRESS",
                "A candidate with this idempotency key is being prepared. Retry the same request shortly.");

        if (!provider.IsAvailable
            || !provider.SupportedOperations.Contains(MovieStudioOperations.SceneClip, StringComparer.OrdinalIgnoreCase))
            throw new MovieShotExecutionValidationException(
                "MOVIE_PROVIDER_UNAVAILABLE",
                "The selected video provider is unavailable for shot execution.");
        if (provider.SceneClipDurationRange is not { } clipDurationRange
            || !clipDurationRange.Supports(durationSeconds.Value))
            throw new MovieShotExecutionValidationException(
                "MOVIE_CLIP_DURATION_UNSUPPORTED",
                "The selected video provider cannot generate a single clip of this duration.");
        if (!provider.SupportsSceneClipCostIntent(
                resolution.SourceResolution,
                resolution.MasterResolution,
                qualityLevel,
                resolution.ProcessingPath,
                movie.AspectRatio))
            throw new MovieShotExecutionValidationException(
                "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED",
                "The selected video provider cannot guarantee the requested shot resolution and processing profile.");
        if (!provider.SupportsReferencePackageCostIntent)
            throw new MovieShotExecutionValidationException(
                "SHOT_EXECUTION_REFERENCE_PACKAGE_UNSUPPORTED",
                "The selected video provider has not verified priced execution from an approved keyframe reference package.");
        if (string.IsNullOrWhiteSpace(providerModelKey))
            throw new MovieShotExecutionValidationException(
                "MOVIE_PROVIDER_MODEL_UNVERIFIED",
                "The selected video adapter has not declared an exact model key for pricing this shot execution.");

        var estimate = await costEstimator.EstimateAsync(
            new MovieGenerationCostRequest(
                durationSeconds.Value,
                resolution.SourceResolution,
                resolution.MasterResolution,
                qualityLevel,
                resolution.ProcessingPath,
                RetryAttempts: 0,
                UpscalingRequested: false,
                UpscalePasses: 0),
            provider.Key,
            selectedModelKey: providerModelKey,
            cancellationToken: cancellationToken);
        var costPreflight = await costGuardrails.EvaluateAsync(
            userId,
            movie.WorkspaceId,
            movie.ProjectId,
            estimate.ToGenerationCostEstimate(),
            request.ConfirmationAccepted,
            cancellationToken);
        if (!costPreflight.CanProceed)
            throw new MovieShotExecutionValidationException(
                costPreflight.RejectionCode ?? "GENERATION_CONFIRMATION_REQUIRED",
                costPreflight.RejectionMessage ?? "Confirm the generation cost before queueing these takes.");
        await referenceReadiness.EnsureCanGenerateAsync(
            userId,
            shot.Id,
            request.AllowReferenceReadinessOverride,
            request.ReferenceReadinessOverrideReason,
            MovieReferenceReadinessOverrideSources.ShotExecution,
            cancellationToken);
        var worldSnapshot = await worldContinuity.ProjectAsync(movie.Id, shot.Scene.Id, shot.Id, cancellationToken);
        var worldContextJson = worldSnapshot?.ToJson();
        var sceneJson = SceneSnapshot(shot.Scene);
        var shotJson = ShotSnapshot(shot);
        var minimumPromptCharacters = (long)(shot.Description?.Trim().Length ?? 0)
            + (movie.Style?.Trim().Length ?? 0)
            + (movie.AdditionalInstructions?.Trim().Length ?? 0)
            + sceneJson.Trim().Length
            + shotJson.Trim().Length
            + (provider.SceneClipWorldContextInPrompt ? (worldContextJson?.Trim().Length ?? 0) : 0)
            + Math.Max(0, provider.SceneClipPromptFormattingOverheadCharacters);
        var maximumContinuityPromptCharacters = provider.SceneClipPromptMaxCharacters is { } promptLimit
            ? (int)Math.Max(0L, (long)promptLimit - minimumPromptCharacters)
            : (int?)null;
        MovieCharacterContinuitySnapshotDto continuitySnapshot;
        try
        {
            continuitySnapshot = await BuildContinuitySnapshotWithConcurrencyRetryAsync(
                movie.Id, shot.Scene.Id, shot.Id, maximumContinuityPromptCharacters, cancellationToken);
        }
        catch (MovieContinuityPromptLimitException)
        {
            throw new MovieShotExecutionValidationException(
                "MOVIE_CLIP_PROMPT_UNSUPPORTED",
                "The shot's character-continuity context exceeds this provider's prompt limit. Shorten the continuity details before queueing.");
        }
        var now = DateTime.UtcNow;
        var candidates = new List<MovieTake>(takeCount);

        for (var index = 1; index <= takeCount; index++)
        {
            var clip = new MovieClip
            {
                Id = Guid.NewGuid(),
                MovieProjectId = movie.Id,
                MovieSceneId = shot.Scene.Id,
                MovieShotId = shot.Id,
                Status = MovieClipStatuses.Queued,
                DurationSeconds = durationSeconds.Value,
                ContinuitySnapshotJson = continuitySnapshot.SnapshotJson,
                ContinuitySnapshotId = continuitySnapshot.SnapshotId,
                ContinuitySnapshotVersion = continuitySnapshot.Version,
                ContinuitySnapshotHash = continuitySnapshot.SnapshotHash,
                CreatedAt = now,
                UpdatedAt = now,
            };
            MovieGenerationInput input;
            string inputJson;
            var take = new MovieTake
            {
                Id = Guid.NewGuid(),
                MovieShotId = shot.Id,
                Status = MovieTakeStatuses.Queued,
                QualityLevel = qualityLevel,
                AutoDirectorEnabled = movie.AutoDirectorEnabled,
                MovieClipId = clip.Id,
                GenerationJobId = null,
                StatusChangedAt = now,
                StatusChangedByUserId = userId,
                CreatedAt = now,
                UpdatedAt = now,
            };
            try
            {
                input = new MovieGenerationInput(
                    MovieStudioOperations.SceneClip,
                    movie.Id,
                    clip.Id,
                    shot.Scene.Id,
                    shot.Id,
                    shot.Description,
                    durationSeconds.Value,
                    movie.AspectRatio,
                    movie.Style,
                    movie.Language,
                    movie.AdditionalInstructions,
                    continuitySnapshot.SnapshotJson,
                    sceneJson,
                    shotJson,
                    WorldContextJson: worldContextJson,
                    ContinuitySnapshotHash: continuitySnapshot.SnapshotHash,
                    SourceProductionVersionId: keyframe.Id,
                    ReferencePackageJson: referencePackageJson,
                    SourceResolution: resolution.SourceResolution,
                    TargetResolution: resolution.MasterResolution,
                    QualityTier: qualityLevel,
                    ProcessingPath: resolution.ProcessingPath,
                    MasterResolution: null,
                    UpscalingRequested: false,
                    TakeNumber: index,
                    TakeCount: takeCount,
                    SelectedProviderKey: provider.Key,
                    SelectedProviderModelKey: providerModelKey);
                inputJson = JsonSerializer.Serialize(input);
                var versionNumber = (await db.MovieTakes.Where(item => item.MovieShotId == shot.Id).MaxAsync(item => (int?)item.VersionNumber, cancellationToken) ?? 0) + 1;
                take.VersionNumber = versionNumber;
                take.Label = normalizedLabel is null ? $"Take {versionNumber}" : $"{normalizedLabel} {versionNumber}";
                take.MetadataJson = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    execution = MovieShotExecutionOperations.ImageToVideo,
                    sourceProductionVersionId = keyframe.Id,
                    takeNumber = index,
                    takeCount,
                    idempotencyKey = candidateKeys[index - 1],
                    queuedInputFingerprint = MovieShotExecutionIntentFingerprint.Compute(inputJson),
                    resolution,
                    idempotencyLabel = normalizedLabel,
                    automaticUpscale = false,
                });
                for (var allocationAttempt = 0; allocationAttempt < MaximumTakes * 2; allocationAttempt++)
                {
                    db.MovieClips.Add(clip);
                    db.MovieTakes.Add(take);
                    try
                    {
                        await db.SaveChangesAsync(cancellationToken);
                        break;
                    }
                    catch (DbUpdateException)
                    {
                        db.Entry(take).State = EntityState.Detached;
                        db.Entry(clip).State = EntityState.Detached;
                        var conflictingTake = await db.MovieTakes.AsNoTracking()
                            .Where(item => item.MovieShotId == shot.Id && item.VersionNumber == versionNumber)
                            .Select(item => new { item.Id, item.MetadataJson })
                            .SingleOrDefaultAsync(cancellationToken);
                        if (conflictingTake is null) throw;
                        if (HasCandidateIdempotencyKey(conflictingTake.MetadataJson, candidateKeys[index - 1]))
                            throw new MovieShotExecutionValidationException(
                                "SHOT_EXECUTION_IDEMPOTENCY_IN_PROGRESS",
                                "A candidate with this idempotency key is being prepared. Retry the same request shortly.");
                        if (allocationAttempt == MaximumTakes * 2 - 1) throw;
                        versionNumber = (await db.MovieTakes.Where(item => item.MovieShotId == shot.Id).MaxAsync(item => (int?)item.VersionNumber, cancellationToken) ?? 0) + 1;
                        take.VersionNumber = versionNumber;
                        take.Label = string.IsNullOrWhiteSpace(request.Label) ? $"Take {versionNumber}" : $"{request.Label.Trim()} {versionNumber}";
                    }
                }
            }
            catch (Exception placeholderException)
            {
                bool committedJobReferencesClip;
                try { committedJobReferencesClip = await RemoveSpeculativeClipAsync(clip, take, candidateKeys[index - 1]); }
                catch (Exception cleanupException)
                {
                    throw new AggregateException("Shot-execution placeholder persistence and speculative MovieClip cleanup both failed.", placeholderException, cleanupException);
                }
                if (committedJobReferencesClip)
                    throw new MovieShotExecutionValidationException(
                        "SHOT_EXECUTION_IDEMPOTENCY_IN_PROGRESS",
                        "A generation job for this candidate already committed. Retry the same request shortly.");
                throw;
            }
            GenerationJob job;
            try
            {
                job = await jobs.CreateAsync(userId, new CreateGenerationJobRequest
                {
                    WorkspaceId = movie.WorkspaceId,
                    ProjectId = movie.ProjectId,
                    JobType = GenerationJobTypes.MovieClipGenerate,
                    Title = string.IsNullOrWhiteSpace(request.Title) ? $"{movie.Title} — Take {index}" : request.Title.Trim(),
                    ConfirmationAccepted = request.ConfirmationAccepted,
                    EstimatedProviderCostUsd = estimate.MaximumAmountUsd,
                    InternalCostEstimate = estimate.ToGenerationCostEstimate(),
                    InternalCostEstimateJson = estimate.ToJson(),
                    InputJson = inputJson,
                    InternalMovieClipPublicationTarget = new MovieClipPublicationTarget(clip.Id, take),
                }, cancellationToken, candidateKeys[index - 1]);
            }
            catch (GenerationJobValidationException exception) when (exception.Code == "IDEMPOTENCY_KEY_REUSED")
            {
                bool committedJobReferencesClip;
                try { committedJobReferencesClip = await RemoveSpeculativeClipAsync(clip, take, candidateKeys[index - 1]); }
                catch (Exception cleanupException)
                {
                    throw new AggregateException("The idempotency collision and speculative MovieClip cleanup both failed.", exception, cleanupException);
                }
                if (committedJobReferencesClip)
                    throw new MovieShotExecutionValidationException(
                        "SHOT_EXECUTION_IDEMPOTENCY_IN_PROGRESS",
                        "A generation job for this candidate already committed. Retry the same request shortly.");
                throw new MovieShotExecutionValidationException(
                    "SHOT_EXECUTION_IDEMPOTENCY_REUSED",
                    "This idempotency key was already used for a different shot execution request.");
            }
            catch (Exception creationException)
            {
                bool committedJobReferencesClip;
                try { committedJobReferencesClip = await RemoveSpeculativeClipAsync(clip, take, candidateKeys[index - 1]); }
                catch (Exception cleanupException)
                {
                    throw new AggregateException("Generation job creation and speculative MovieClip cleanup both failed.", creationException, cleanupException);
                }
                if (committedJobReferencesClip)
                    throw new MovieShotExecutionValidationException(
                        "SHOT_EXECUTION_IDEMPOTENCY_IN_PROGRESS",
                        "A generation job for this candidate already committed. Retry the same request shortly.");
                var committedJobOwnsRequestKey = candidateKeys[index - 1] is { } candidateKey
                    && await db.GenerationJobs.AsNoTracking().AnyAsync(
                        item => item.CreatedByUserId == userId && item.IdempotencyKey == candidateKey,
                        CancellationToken.None);
                if (committedJobOwnsRequestKey)
                    throw new MovieShotExecutionValidationException(
                        "SHOT_EXECUTION_IDEMPOTENCY_IN_PROGRESS",
                        "A generation job with this request key committed during reconciliation. Retry the same request shortly.");
                throw;
            }

            // The shared job service committed clip/take ownership before making the
            // job claimable. Detach its returned entity, then mirror those links in
            // memory for the response without issuing a post-enqueue database write.
            db.Entry(job).State = EntityState.Detached;
            db.Entry(clip).State = EntityState.Detached;
            db.Entry(take).State = EntityState.Detached;
            clip.GenerationJobId = job.Id;
            take.GenerationJobId = job.Id;
            take.GenerationJob = job;
            candidates.Add(take);
        }
        return ToResponse(shot, keyframe.Id, durationSeconds.Value, resolution, candidates.ToArray());
    }

    private static MovieShotExecutionResponse ToResponse(
        MovieShot shot,
        Guid keyframeVersionId,
        int durationSeconds,
        MovieShotExecutionResolutionDto resolution,
        IReadOnlyList<MovieTake> takes)
    {
        var candidates = takes.OrderBy(item => item.VersionNumber).Select((take, position) =>
        {
            var job = take.GenerationJob ?? throw new InvalidOperationException("A shot execution take must reference its generation job.");
            var total = takes.Count;
            return new MovieShotExecutionCandidateDto(take.Id, take.MovieClipId!.Value, job.Id, position + 1, total, take.Status, GenerationJobContractMapper.ToMovieDto(job));
        }).ToArray();
        return new MovieShotExecutionResponse(shot.Id, keyframeVersionId, durationSeconds, shot.Scene.MovieProject.AspectRatio, resolution, candidates);
    }

    private async Task<bool> RemoveSpeculativeClipAsync(MovieClip clip, MovieTake take, string? candidateKey)
    {
        foreach (var entry in db.ChangeTracker.Entries<GenerationJob>()
            .Where(entry => entry.State == EntityState.Added
                && ((candidateKey is not null && entry.Entity.IdempotencyKey == candidateKey)
                    || (entry.Entity.JobType == GenerationJobTypes.MovieClipGenerate
                        && InputReferencesClip(entry.Entity.InputJson, clip.Id))))
            .ToArray())
            entry.State = EntityState.Detached;

        foreach (var entry in db.ChangeTracker.Entries<MovieTake>()
            .Where(entry => entry.Entity.Id == take.Id)
            .ToArray())
            entry.State = EntityState.Detached;
        foreach (var entry in db.ChangeTracker.Entries<MovieClip>()
            .Where(entry => entry.Entity.Id == clip.Id)
            .ToArray())
            entry.State = EntityState.Detached;

        Exception? lastCleanupFailure = null;
        const int maximumCleanupAttempts = 3;
        for (var attempt = 0; attempt < maximumCleanupAttempts; attempt++)
        {
            var before = await ReadSpeculativeCandidatePersistenceStateAsync(clip, take);
            if (before.IsOwned) return true;

            try
            {
                var clipIdText = clip.Id.ToString();
                await using var transaction = await db.Database.BeginTransactionAsync(
                    IsolationLevel.Serializable, CancellationToken.None);

                // The job-input, take-link and clip-link predicates are repeated in
                // the deletes. A publisher winning the durable write therefore
                // either blocks this cleanup or makes its exact candidate survive.
                await db.MovieTakes
                    .Where(item => item.Id == take.Id
                        && item.MovieShotId == take.MovieShotId
                        && item.MovieClipId == clip.Id
                        && item.GenerationJobId == null
                        && item.Status == MovieTakeStatuses.Queued
                        && item.MetadataJson == take.MetadataJson
                        && item.MovieProductionVersionId == null
                        && item.AssetId == null
                        && item.SelectedAt == null
                        && item.FinalizedAt == null
                        && !db.MovieTakeApprovals.Any(reference => reference.MovieTakeId == item.Id)
                        && !db.MovieTakeSelects.Any(reference => reference.MovieTakeId == item.Id)
                        && !db.MovieTakeUpscaleAudits.Any(reference => reference.MovieTakeId == item.Id)
                        && !db.MovieRegenerationRequests.Any(reference => reference.ResultingTakeId == item.Id)
                        && !db.MovieTakes.Any(reference => reference.RetryOfTakeId == item.Id)
                        && !db.MovieShots.Any(reference => reference.SelectedTakeId == item.Id || reference.FinalTakeId == item.Id)
                        && !db.GenerationJobs.Any(job => job.JobType == GenerationJobTypes.MovieClipGenerate
                            && job.InputJson.Contains(clipIdText)))
                    .ExecuteDeleteAsync(CancellationToken.None);

                await db.MovieClips
                    .Where(item => item.Id == clip.Id
                        && item.MovieProjectId == clip.MovieProjectId
                        && item.MovieSceneId == clip.MovieSceneId
                        && item.MovieShotId == take.MovieShotId
                        && item.ContinuitySnapshotId == clip.ContinuitySnapshotId
                        && item.GenerationJobId == null
                        && (item.Status == MovieClipStatuses.Queued
                            || item.Status == MovieStudioService.SpeculativeCleanupPendingStatus)
                        && item.AssetId == null
                        && item.StoredFileId == null
                        && item.ProviderClipId == null
                        && !db.MovieTakes.Any(candidate => candidate.MovieClipId == clip.Id)
                        && !db.GenerationJobs.Any(job => job.JobType == GenerationJobTypes.MovieClipGenerate
                            && job.InputJson.Contains(clipIdText)))
                    .ExecuteDeleteAsync(CancellationToken.None);

                await DeleteUnreferencedContinuitySnapshotAsync(clip.ContinuitySnapshotId);
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception cleanupFailure)
            {
                // A commit acknowledgement can be lost after the transaction has
                // committed. Read back all durable ownership before retrying.
                lastCleanupFailure = cleanupFailure;
            }

            var after = await ReadSpeculativeCandidatePersistenceStateAsync(clip, take);
            if (after.IsOwned) return true;
            var snapshotIsOrphaned = await HasUnreferencedContinuitySnapshotAsync(clip.ContinuitySnapshotId);
            if (!after.ClipExists && !after.TakeExists && !snapshotIsOrphaned) return false;

            lastCleanupFailure ??= new InvalidOperationException(
                "The speculative shot-execution rows or batch snapshot changed before conditional cleanup could remove them.");
            if (attempt + 1 < maximumCleanupAttempts)
                await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), CancellationToken.None);
        }

        var finalState = await ReadSpeculativeCandidatePersistenceStateAsync(clip, take);
        if (finalState.IsOwned) return true;
        if (finalState.ClipExists)
            await MarkSpeculativeClipCleanupPendingAsync(clip);

        throw new InvalidOperationException(
            "Could not safely remove the unowned speculative shot-execution rows after bounded retries.",
            lastCleanupFailure);
    }

    private async Task<(bool IsOwned, bool ClipExists, bool TakeExists)> ReadSpeculativeCandidatePersistenceStateAsync(
        MovieClip expectedClip,
        MovieTake expectedTake)
    {
        var clip = await db.MovieClips.AsNoTracking()
            .Where(item => item.Id == expectedClip.Id)
            .Select(item => new
            {
                item.GenerationJobId, item.MovieProjectId, item.MovieSceneId, item.MovieShotId,
                item.ContinuitySnapshotId, item.Status, item.AssetId, item.StoredFileId,
                item.ProviderKey, item.ProviderClipId,
            })
            .SingleOrDefaultAsync(CancellationToken.None);
        var take = await db.MovieTakes.AsNoTracking()
            .Where(item => item.Id == expectedTake.Id)
            .Select(item => new
            {
                item.GenerationJobId, item.MovieShotId, item.MovieClipId, item.VersionNumber,
                item.Label, item.Status, item.MetadataJson, item.MovieProductionVersionId,
                item.AssetId, item.SelectedAt, item.FinalizedAt, item.ArchivedAt,
            })
            .SingleOrDefaultAsync(CancellationToken.None);
        var clipIdText = expectedClip.Id.ToString();
        var possibleOwners = await db.GenerationJobs.AsNoTracking()
            .Where(job => job.JobType == GenerationJobTypes.MovieClipGenerate
                && job.InputJson.Contains(clipIdText))
            .Select(job => job.InputJson)
            .ToListAsync(CancellationToken.None);
        // Keep malformed or otherwise unknown durable job references rather than
        // treating an unparseable possible owner as proof that the clip was lost.
        var jobMayOwnClip = possibleOwners.Count > 0;
        var takeHasOtherReferences = take is not null && (
            take.MovieShotId != expectedTake.MovieShotId
            || take.MovieClipId != expectedClip.Id
            || take.GenerationJobId is not null
            || take.Status != MovieTakeStatuses.Queued
            || take.VersionNumber != expectedTake.VersionNumber
            || take.Label != expectedTake.Label
            || take.MetadataJson != expectedTake.MetadataJson
            || take.MovieProductionVersionId is not null
            || take.AssetId is not null
            || take.SelectedAt is not null
            || take.FinalizedAt is not null
            || take.ArchivedAt is not null
            || await db.MovieTakeApprovals.AsNoTracking().AnyAsync(item => item.MovieTakeId == expectedTake.Id, CancellationToken.None)
            || await db.MovieTakeSelects.AsNoTracking().AnyAsync(item => item.MovieTakeId == expectedTake.Id, CancellationToken.None)
            || await db.MovieTakeUpscaleAudits.AsNoTracking().AnyAsync(item => item.MovieTakeId == expectedTake.Id, CancellationToken.None)
            || await db.MovieRegenerationRequests.AsNoTracking().AnyAsync(item => item.ResultingTakeId == expectedTake.Id, CancellationToken.None)
            || await db.MovieTakes.AsNoTracking().AnyAsync(item => item.RetryOfTakeId == expectedTake.Id, CancellationToken.None)
            || await db.MovieShots.AsNoTracking().AnyAsync(item => item.SelectedTakeId == expectedTake.Id || item.FinalTakeId == expectedTake.Id, CancellationToken.None));
        var clipHasOtherReferences = clip is not null && (
            clip.GenerationJobId is not null
            || clip.MovieProjectId != expectedClip.MovieProjectId
            || clip.MovieSceneId != expectedClip.MovieSceneId
            || clip.MovieShotId != expectedClip.MovieShotId
            || clip.ContinuitySnapshotId != expectedClip.ContinuitySnapshotId
            || (clip.Status != MovieClipStatuses.Queued
                && clip.Status != MovieStudioService.SpeculativeCleanupPendingStatus)
            || clip.AssetId is not null
            || clip.StoredFileId is not null
            || clip.ProviderKey is not null
            || clip.ProviderClipId is not null);
        return (jobMayOwnClip || takeHasOtherReferences || clipHasOtherReferences,
            clip is not null, take is not null);
    }

    private async Task DeleteUnreferencedContinuitySnapshotAsync(Guid? snapshotId)
    {
        if (!snapshotId.HasValue) return;
        await db.MovieCharacterContinuitySnapshots
            .Where(item => item.Id == snapshotId.Value
                && !db.MovieClips.Any(clip => clip.ContinuitySnapshotId == item.Id)
                && !db.MovieProductionVersions.Any(version => version.ContinuitySnapshotId == item.Id
                    || (version.ContinuitySnapshotReferenceJson != null
                        && version.ContinuitySnapshotReferenceJson.Contains(item.Id.ToString())))
                && !db.MovieProductionKitReferences.Any(reference =>
                    reference.ReferenceType == MovieProductionKitReferenceTypes.ContinuitySnapshot
                    && reference.SourceId == item.Id))
            .ExecuteDeleteAsync(CancellationToken.None);
    }

    private async Task<bool> HasUnreferencedContinuitySnapshotAsync(Guid? snapshotId)
    {
        if (!snapshotId.HasValue) return false;
        var exists = await db.MovieCharacterContinuitySnapshots.AsNoTracking()
            .AnyAsync(item => item.Id == snapshotId.Value, CancellationToken.None);
        if (!exists) return false;
        var referenced = await db.MovieClips.AsNoTracking()
                .AnyAsync(item => item.ContinuitySnapshotId == snapshotId.Value, CancellationToken.None)
            || await db.MovieProductionVersions.AsNoTracking()
                .AnyAsync(item => item.ContinuitySnapshotId == snapshotId.Value
                    || (item.ContinuitySnapshotReferenceJson != null
                        && item.ContinuitySnapshotReferenceJson.Contains(snapshotId.Value.ToString())), CancellationToken.None)
            || await db.MovieProductionKitReferences.AsNoTracking()
                .AnyAsync(item => item.ReferenceType == MovieProductionKitReferenceTypes.ContinuitySnapshot
                    && item.SourceId == snapshotId.Value, CancellationToken.None);
        return !referenced;
    }

    private async Task MarkSpeculativeClipCleanupPendingAsync(MovieClip clip)
    {
        var clipIdText = clip.Id.ToString();
        await db.MovieClips
            .Where(item => item.Id == clip.Id
                && item.MovieProjectId == clip.MovieProjectId
                && item.MovieSceneId == clip.MovieSceneId
                && item.MovieShotId == clip.MovieShotId
                && item.ContinuitySnapshotId == clip.ContinuitySnapshotId
                && item.GenerationJobId == null
                && item.Status == MovieClipStatuses.Queued
                && item.AssetId == null
                && item.StoredFileId == null
                && item.ProviderClipId == null
                && !db.GenerationJobs.Any(job => job.JobType == GenerationJobTypes.MovieClipGenerate
                    && job.InputJson.Contains(clipIdText)))
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.Status, MovieStudioService.SpeculativeCleanupPendingStatus)
                .SetProperty(item => item.UpdatedAt, DateTime.UtcNow), CancellationToken.None);
    }

    private static bool InputReferencesClip(string inputJson, Guid clipId)
    {
        try { return JsonSerializer.Deserialize<MovieGenerationInput>(inputJson)?.MovieClipId == clipId; }
        catch (JsonException) { return false; }
    }

    private static bool HasCandidateIdempotencyKey(string? metadataJson, string? candidateKey)
    {
        if (string.IsNullOrWhiteSpace(metadataJson) || string.IsNullOrWhiteSpace(candidateKey)) return false;
        try
        {
            using var metadata = JsonDocument.Parse(metadataJson);
            return metadata.RootElement.TryGetProperty("idempotencyKey", out var keyElement)
                && keyElement.ValueKind == JsonValueKind.String
                && string.Equals(keyElement.GetString(), candidateKey, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<MovieCharacterContinuitySnapshotDto> BuildContinuitySnapshotWithConcurrencyRetryAsync(
        Guid movieProjectId,
        Guid sceneId,
        Guid shotId,
        int? maximumPromptCharacters,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return await continuity.BuildSnapshotForTargetAsync(
                    movieProjectId,
                    sceneId,
                    shotId,
                    persist: true,
                    cancellationToken: cancellationToken,
                    maximumPromptCharacters: maximumPromptCharacters);
            }
            catch (DbUpdateException) when (attempt < maxAttempts - 1)
            {
                // Concurrent requests can read the same next snapshot version.
                // Detach only the failed snapshot insert, then re-read the now
                // committed version before retrying this short-form queue path.
                foreach (var entry in db.ChangeTracker.Entries<MovieCharacterContinuitySnapshot>()
                    .Where(entry => entry.State == EntityState.Added)
                    .ToArray())
                    entry.State = EntityState.Detached;
            }
        }

        throw new InvalidOperationException("Continuity snapshot persistence retry was exhausted.");
    }

    private async Task<bool> ReconcilePendingShotPlaceholdersAsync(
        Guid shotId,
        IReadOnlyCollection<string?> candidateKeys,
        CancellationToken cancellationToken)
    {
        var pendingTakes = await db.MovieTakes
            .Where(item => item.MovieShotId == shotId
                && item.GenerationJobId == null
                && item.MovieClipId.HasValue
                && item.MetadataJson != null)
            .ToListAsync(cancellationToken);
        var staleBefore = DateTime.UtcNow - AbandonedPlaceholderAge;
        var hasMatchingPendingPlaceholder = false;
        var removedPlaceholder = false;

        foreach (var take in pendingTakes)
        {
            if (!IsShotExecutionPlaceholder(take.MetadataJson)) continue;
            var storedKey = ReadCandidateIdempotencyKey(take.MetadataJson);
            var keyMatchesRequest = storedKey is not null
                && candidateKeys.Any(candidateKey => string.Equals(candidateKey, storedKey, StringComparison.Ordinal));
            var clipId = take.MovieClipId;
            var clip = clipId.HasValue
                ? await db.MovieClips.SingleOrDefaultAsync(item => item.Id == clipId.Value, cancellationToken)
                : null;
            var referencedByJob = clipId.HasValue && await db.GenerationJobs.AsNoTracking()
                .AnyAsync(job => job.JobType == GenerationJobTypes.MovieClipGenerate
                    && job.InputJson.Contains(clipId.Value.ToString()), cancellationToken);

            // A crash before GenerationJobService.CreateAsync leaves only this
            // unlinked placeholder. Reclaim it after a generous lease only if
            // no persisted job references the clip and neither row is linked.
            if (take.CreatedAt < staleBefore
                && take.Status == MovieTakeStatuses.Queued
                && !referencedByJob
                && (clip is null || clip.GenerationJobId is null))
            {
                db.MovieTakes.Remove(take);
                if (clip is not null) db.MovieClips.Remove(clip);
                removedPlaceholder = true;
                continue;
            }

            if (keyMatchesRequest) hasMatchingPendingPlaceholder = true;
        }

        if (removedPlaceholder) await db.SaveChangesAsync(cancellationToken);
        return hasMatchingPendingPlaceholder;
    }

    private static bool IsShotExecutionPlaceholder(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return false;
        try
        {
            using var metadata = JsonDocument.Parse(metadataJson);
            return metadata.RootElement.TryGetProperty("execution", out var execution)
                && execution.ValueKind == JsonValueKind.String
                && string.Equals(execution.GetString(), MovieShotExecutionOperations.ImageToVideo, StringComparison.Ordinal)
                && metadata.RootElement.TryGetProperty("queuedInputFingerprint", out var fingerprint)
                && fingerprint.ValueKind == JsonValueKind.String
                && fingerprint.GetString() is { Length: 64 };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadCandidateIdempotencyKey(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var metadata = JsonDocument.Parse(metadataJson);
            return metadata.RootElement.TryGetProperty("idempotencyKey", out var key)
                && key.ValueKind == JsonValueKind.String
                ? key.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static MovieShotExecutionResolutionDto NormalizeResolutionPlan(MovieShotExecutionRequest request)
    {
        var master = NormalizeResolution(request.MasterResolution);
        if (!MovieResolutionTiers.TryGet(master, out _))
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_MASTER_RESOLUTION_INVALID", "Choose a supported master resolution.");
        var path = request.ProcessingPath?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!MovieResolutionPathKinds.Supported.Contains(path))
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_PATH_INVALID", "Choose a supported source/master resolution path.");
        var source = string.IsNullOrWhiteSpace(request.SourceResolution) ? master : NormalizeResolution(request.SourceResolution);
        if (!MovieResolutionTiers.TryGet(source, out var sourceTier))
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_SOURCE_RESOLUTION_INVALID", "Choose a supported source resolution.");
        var masterTier = MovieResolutionTiers.All.Single(item => item.Code == master);
        if (path == MovieResolutionPathKinds.Native && source != master)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_NATIVE_RESOLUTION_MISMATCH", "Native execution requires source and master resolutions to match.");
        if (path == MovieResolutionPathKinds.SourceToMaster && sourceTier.Order >= masterTier.Order)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_SOURCE_MASTER_INVALID", "A source-to-master plan requires a source resolution below the master resolution.");
        return new MovieShotExecutionResolutionDto(source, master, path, UpscalingRequested: false);
    }

    private static string BuildReferencePackage(MovieProductionVersion keyframe)
    {
        var references = new List<MovieShotExecutionAssetReference>();
        AddReference(references, keyframe.AssetId, MovieProductionAssetRoles.Composition);
        AddReference(references, keyframe.FirstFrameAssetId, MovieProductionAssetRoles.FirstFrame);
        AddReference(references, keyframe.LastFrameAssetId, MovieProductionAssetRoles.LastFrame);
        foreach (var reference in keyframe.AssetReferences.OrderBy(item => item.Role).ThenBy(item => item.AssetId))
            AddReference(references, reference.AssetId, reference.Role);
        return JsonSerializer.Serialize(new MovieShotExecutionReferencePackage(
            2,
            keyframe.Id,
            keyframe.CompositionJson,
            keyframe.ContinuitySnapshotReferenceJson,
            keyframe.CinematographyReferenceJson,
            keyframe.FirstFrameNotes,
            keyframe.LastFrameNotes,
            references));
    }

    private static void AddReference(ICollection<MovieShotExecutionAssetReference> references, Guid? assetId, string role)
    {
        if (assetId.HasValue && !references.Any(item => item.AssetId == assetId.Value && item.Role == role))
            references.Add(new MovieShotExecutionAssetReference(assetId.Value, role));
    }

    private static string NormalizeResolution(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "2k" => MovieResolutionTiers.P1440,
        "4k" => MovieResolutionTiers.P2160,
        var normalized => normalized ?? string.Empty,
    };

    private static string? NormalizeIdempotencyKey(string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized)) return null;
        if (normalized.Length > 70)
            throw new MovieShotExecutionValidationException("SHOT_EXECUTION_IDEMPOTENCY_INVALID", "The idempotency key must be 70 characters or fewer when queuing a take batch.");
        return normalized;
    }

    private static string? CandidateIdempotencyKey(string? value, int index) => value is null ? null : $"{value}:{index}";

    private static void EnsureIdempotencyRequestMatches(
        IReadOnlyCollection<MovieTake> existing,
        string idempotencyKey,
        MovieShot shot,
        MovieProductionVersion keyframe,
        int durationSeconds,
        MovieShotExecutionResolutionDto resolution,
        string qualityLevel,
        int takeCount,
        string? requestedTitle,
        string? requestedLabel)
    {
        foreach (var take in existing)
        {
            var job = take.GenerationJob;
            MovieGenerationInput? input = null;
            if (job is not null)
            {
                try { input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
                catch (JsonException) { }
            }

            var candidateIndex = CandidateIndex(job?.IdempotencyKey, idempotencyKey);
            var expectedTitle = candidateIndex.HasValue && string.IsNullOrWhiteSpace(requestedTitle)
                ? $"{shot.Scene.MovieProject.Title} — Take {candidateIndex.Value}"
                : requestedTitle?.Trim();
            if (job is null
                || input is null
                || candidateIndex is null
                || input.MovieShotId != shot.Id
                || input.SourceProductionVersionId != keyframe.Id
                || input.DurationSeconds != durationSeconds
                || !string.Equals(input.SourceResolution, resolution.SourceResolution, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(input.MasterResolution, resolution.MasterResolution, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(input.ProcessingPath, resolution.ProcessingPath, StringComparison.OrdinalIgnoreCase)
                || input.TakeCount != takeCount
                || input.TakeNumber != candidateIndex
                || input.QualityTier is not null && !string.Equals(input.QualityTier, qualityLevel, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(job.Title, expectedTitle, StringComparison.Ordinal)
                || !IdempotencyLabelMatches(take.MetadataJson, requestedLabel))
                throw new MovieShotExecutionValidationException(
                    "SHOT_EXECUTION_IDEMPOTENCY_REUSED",
                    "This idempotency key was already used for a different shot-execution request.");
        }
    }

    private static bool IdempotencyLabelMatches(string? metadataJson, string? requestedLabel)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return true;
        try
        {
            using var metadata = JsonDocument.Parse(metadataJson);
            if (metadata.RootElement.ValueKind != JsonValueKind.Object) return true;
            // Rows created before this field existed retain the prior replay
            // contract; their mutable display label is not evidence of intent.
            if (!metadata.RootElement.TryGetProperty("idempotencyLabel", out var storedLabel)) return true;
            if (storedLabel.ValueKind == JsonValueKind.Null) return requestedLabel is null;
            return storedLabel.ValueKind == JsonValueKind.String
                && string.Equals(storedLabel.GetString(), requestedLabel, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            // Malformed legacy metadata follows the pre-field comparison path.
            return true;
        }
    }

    private static int? CandidateIndex(string? candidateKey, string idempotencyKey)
    {
        var prefix = idempotencyKey + ":";
        if (candidateKey is null || !candidateKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        return int.TryParse(candidateKey[prefix.Length..], out var index) && index > 0 ? index : null;
    }

    private async Task<MovieShotExecutionIdempotencyLock?> AcquireBatchIdempotencyLockAsync(
        Guid userId,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (idempotencyKey is null || !db.Database.IsNpgsql()) return null;

        var connection = db.Database.GetDbConnection();
        var lockKey = BatchIdempotencyLockKey(userId, idempotencyKey);
        var connectionOpened = false;
        var lockCommandAttempted = false;
        using var acquisitionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        acquisitionTimeout.CancelAfter(BatchIdempotencyLockTimeout);
        try
        {
            await db.Database.OpenConnectionAsync(acquisitionTimeout.Token);
            connectionOpened = true;
            while (true)
            {
                acquisitionTimeout.Token.ThrowIfCancellationRequested();
                lockCommandAttempted = true;
                var acquired = await db.Database.SqlQueryRaw<bool>(
                    "SELECT pg_try_advisory_lock({0}) AS \"Value\"", lockKey)
                    .SingleAsync(acquisitionTimeout.Token);
                if (acquired)
                    return new MovieShotExecutionIdempotencyLock(db, connection, lockKey);
                await Task.Delay(BatchIdempotencyLockPollInterval, acquisitionTimeout.Token);
            }
        }
        catch (Exception error)
        {
            if (connectionOpened || connection.State == ConnectionState.Open)
            {
                if (lockCommandAttempted)
                {
                    try
                    {
                        _ = await db.Database.SqlQueryRaw<bool>(
                            "SELECT pg_advisory_unlock({0}) AS \"Value\"", lockKey)
                            .SingleAsync(CancellationToken.None);
                    }
                    catch
                    {
                        ClearNpgsqlConnectionPool(connection);
                    }
                }
                try { await db.Database.CloseConnectionAsync(); }
                catch { ClearNpgsqlConnectionPool(connection); }
            }
            // A caller that is still connected can safely retry its original key.
            // Preserve request cancellation when the caller itself has gone away.
            if (!cancellationToken.IsCancellationRequested
                && (error is OperationCanceledException && acquisitionTimeout.IsCancellationRequested
                    || error is TimeoutException or NpgsqlException { InnerException: TimeoutException }))
                throw new MovieShotExecutionBusyException();
            throw;
        }
    }

    private static void ClearNpgsqlConnectionPool(DbConnection connection)
    {
        if (connection is NpgsqlConnection postgresConnection)
            NpgsqlConnection.ClearPool(postgresConnection);
    }

    private static long BatchIdempotencyLockKey(Guid userId, string idempotencyKey)
    {
        var scope = Encoding.UTF8.GetBytes($"movie-shot-execution-batch:v1:{userId:N}:{idempotencyKey}");
        return BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(scope));
    }

    private static string SceneSnapshot(MovieScene scene) => JsonSerializer.Serialize(new
    {
        scene.Id,
        scene.Sequence,
        scene.Title,
        scene.Summary,
        scene.DurationSeconds,
        scene.ContinuityNotes,
        scene.Narration,
        scene.Dialogue,
    });

    private static string ShotSnapshot(MovieShot shot) => JsonSerializer.Serialize(new
    {
        shot.Id,
        shot.Sequence,
        shot.Description,
        shot.Purpose,
        shot.Subjects,
        subjectCharacterIds = MovieShotReadiness.ParseSubjectCharacterIds(shot.SubjectCharacterIdsJson),
        shot.LocationSet,
        shot.DurationSeconds,
        shot.ProductionRequirements,
        shot.ContinuityReferences,
        shot.CameraAndFraming,
        shot.CameraMotion,
        shot.CinematographyJson,
        shot.Narration,
        shot.Dialogue,
        shot.VisualContinuityNotes,
        screenDirection = MovieScreenDirectionPlanCodec.FromJson(shot.ScreenDirectionJson),
    });

    private sealed record MovieShotExecutionAssetReference(Guid AssetId, string Role);
    private sealed record MovieShotExecutionReferencePackage(
        int SchemaVersion,
        Guid ApprovedKeyframeVersionId,
        string CompositionJson,
        string? ContinuityReferenceJson,
        string? CinematographyReferenceJson,
        string? FirstFrameNotes,
        string? LastFrameNotes,
        IReadOnlyList<MovieShotExecutionAssetReference> References,
        string? ScreenDirectionJson = null);

    private sealed class MovieShotExecutionIdempotencyLock(
        TaslimDbContext dbContext,
        DbConnection connection,
        long lockKey) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                var released = await dbContext.Database.SqlQueryRaw<bool>(
                    "SELECT pg_advisory_unlock({0}) AS \"Value\"", lockKey)
                    .SingleAsync(CancellationToken.None);
                if (!released) ClearNpgsqlConnectionPool(connection);
            }
            catch
            {
                // If the unlock result is uncertain, discard this physical
                // session rather than returning a possibly locked one to Npgsql.
                ClearNpgsqlConnectionPool(connection);
            }
            try { await dbContext.Database.CloseConnectionAsync(); }
            catch
            {
                ClearNpgsqlConnectionPool(connection);
                throw;
            }
        }
    }
}

public sealed class MovieShotExecutionValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class MovieShotExecutionBusyException : Exception { }
