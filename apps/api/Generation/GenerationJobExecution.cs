using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Activity;
using Taslim.Api.Assets;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Documents;
using Taslim.Api.Files;
using Taslim.Api.Infrastructure;
using Taslim.Api.Images;
using Taslim.Api.Music;
using Taslim.Api.Movies;
using Taslim.Api.Notifications;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Taslim.Api.Presentations;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Usage;
using Taslim.Api.Voice;
using Taslim.Api.Video;

namespace Taslim.Api.Generation;

public sealed class GenerationJobOptions
{
    public int WorkerConcurrency { get; set; } = 1;
    public bool WorkerEnabled { get; set; } = true;
    public int PollIntervalMilliseconds { get; set; } = 1000;
    public int CancellationPollMilliseconds { get; set; } = 100;
    public int ClaimRecoveryIntervalMilliseconds { get; set; } = 30000;
    public int ClaimLeaseMinutes { get; set; } = 30;
    public int LeaseRenewalIntervalMilliseconds { get; set; } = 60000;
    public int MaxAutomaticRetries { get; set; } = 3;
    public int HeartbeatStaleAfterSeconds { get; set; } = 120;
}

public sealed class GenerationJobPollingSchedule(GenerationJobOptions options)
{
    public DateTime NextRecoveryAt { get; private set; } = DateTime.MinValue;
    public TimeSpan IdleDelay => TimeSpan.FromMilliseconds(Math.Max(1, options.PollIntervalMilliseconds));

    public bool RecoveryDue(DateTime now) => now >= NextRecoveryAt;

    public void ScheduleNextRecovery(DateTime now) =>
        NextRecoveryAt = now.AddMilliseconds(Math.Max(1000, options.ClaimRecoveryIntervalMilliseconds));
}

public interface IGenerationJobQueue
{
    Task EnqueueAsync(Guid jobId, CancellationToken cancellationToken = default);
}

public sealed class DatabaseGenerationJobQueue(TaslimDbContext db) : IGenerationJobQueue
{
    public async Task EnqueueAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        await db.GenerationJobs
            .Where(job => job.Id == jobId && job.Status == GenerationJobStatus.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.Status, GenerationJobStatus.Queued)
                .SetProperty(job => job.QueuedAt, now), cancellationToken);
    }
}

public sealed record GenerationHandlerOutput(
    string OutputType,
    Guid? StoredFileId,
    string? MetadataJson,
    GeneratedFileArtifact? FileArtifact = null,
    GeneratedAssetDescriptor? Asset = null,
    GeneratedStreamFileArtifact? StreamArtifact = null);
public sealed record GenerationHandlerResult(string ResultJson, IReadOnlyList<GenerationHandlerOutput> Outputs, AiUsageMetadata? Usage = null);

public interface IGenerationJobHandler
{
    bool CanHandle(string jobType);
    string? ProviderKeyForAttempt(GenerationJob job) => job.Provider;
    string? ProviderModelForAttempt(GenerationJob job) => job.ProviderModel;
    GenerationCostEstimate EstimateProviderCostForAttempt(GenerationJob job) =>
        job.EstimatedProviderCostKnown == true && job.EstimatedProviderCostUsd.HasValue
            ? new GenerationCostEstimate(true, job.EstimatedProviderCostUsd, UsageCurrencies.Usd, null, null, null, [])
            : GenerationCostEstimate.Unknown("job_estimate_missing");
    Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken);
}

public sealed class SystemTestGenerationJobHandler : IGenerationJobHandler
{
    public bool CanHandle(string jobType) => string.Equals(jobType, GenerationJobTypes.SystemTest, StringComparison.OrdinalIgnoreCase);

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        foreach (var stage in new[] { 20, 40, 60, 80, 100 })
        {
            await Task.Delay(45, cancellationToken);
            progress.Report(stage);
        }

        var result = JsonSerializer.Serialize(new
        {
            jobType = GenerationJobTypes.SystemTest,
            message = "Generation job completed.",
            version = 1,
        });
        var metadata = JsonSerializer.Serialize(new { deterministic = true, stageCount = 5 });
        var artifact = new GeneratedFileArtifact("generation-result.json", "application/json", System.Text.Encoding.UTF8.GetBytes(result));
        var asset = new GeneratedAssetDescriptor(job.Title ?? "Generation result", "Deterministic system test output.", AssetTypes.File, metadata);
        return new GenerationHandlerResult(result, [new GenerationHandlerOutput(GenerationJobOutputTypes.StoredFile, null, metadata, artifact, asset)], new AiUsageMetadata("system", "system.test", null, null, null, 0m, 0m, 0, "completed", true));
    }
}

public interface IGenerationJobUsageService
{
    Task<UsageTransaction> BeginAsync(GenerationJob job, decimal? estimatedProviderCostUsd = null, CancellationToken cancellationToken = default);
    Task CompleteAsync(UsageTransaction transaction, AiUsageMetadata usage, bool hasBillableAsset = true, CancellationToken cancellationToken = default);
    Task RecordPendingTelemetryAsync(UsageTransaction transaction, AiUsageMetadata? usage, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task FailAsync(UsageTransaction transaction, string failureCode, AiUsageMetadata? usage = null, CancellationToken cancellationToken = default);
    Task CancelAsync(UsageTransaction transaction, string cancellationCode, CancellationToken cancellationToken = default);
    Task CancelAsync(UsageTransaction transaction, string cancellationCode, AiUsageMetadata? usage, CancellationToken cancellationToken = default) =>
        CancelAsync(transaction, cancellationCode, cancellationToken);
}

public sealed class GenerationJobUsageService(IUsageLedgerService ledger) : IGenerationJobUsageService
{
    public Task<UsageTransaction> BeginAsync(GenerationJob job, decimal? estimatedProviderCostUsd = null, CancellationToken cancellationToken = default) =>
        ledger.GetOrCreatePendingAsync(
            job.WorkspaceId,
            job.CreatedByUserId,
            job.ProjectId,
            null,
            $"generation:{job.Id:N}",
            GenerationJobUsageFeatureMapper.ForJobType(job.JobType),
            cancellationToken,
            job.Id,
            estimatedProviderCostUsd,
            job.CostEstimateJson);

    public Task CompleteAsync(UsageTransaction transaction, AiUsageMetadata usage, bool hasBillableAsset = true, CancellationToken cancellationToken = default) =>
        hasBillableAsset
            ? ledger.CompleteAsync(transaction, usage, cancellationToken)
            : ledger.FailAsync(transaction, GenerationJobErrorCodes.NoBillableAsset, usage, cancellationToken);

    public Task RecordPendingTelemetryAsync(UsageTransaction transaction, AiUsageMetadata? usage, CancellationToken cancellationToken = default) =>
        transaction.Feature is UsageFeature.Research or UsageFeature.Social
            ? ledger.RecordPendingTelemetryAsync(transaction, usage, cancellationToken)
            : Task.CompletedTask;

    public Task FailAsync(UsageTransaction transaction, string failureCode, AiUsageMetadata? usage = null, CancellationToken cancellationToken = default) =>
        ledger.FailAsync(transaction, failureCode, usage, cancellationToken);

    public Task CancelAsync(UsageTransaction transaction, string cancellationCode, CancellationToken cancellationToken = default) =>
        ledger.CancelAsync(transaction, cancellationCode, cancellationToken);

    public Task CancelAsync(UsageTransaction transaction, string cancellationCode, AiUsageMetadata? usage, CancellationToken cancellationToken = default) =>
        ledger.CancelAsync(transaction, cancellationCode, usage, cancellationToken);
}

public interface IGenerationJobService
{
    Task<GenerationJob> CreateAsync(Guid userId, CreateGenerationJobRequest request, CancellationToken cancellationToken = default, string? idempotencyKey = null, string? requestId = null, Guid? retryOfJobId = null);
    Task<GenerationJob?> FindExistingSocialReplayAsync(Guid userId, CreateGenerationJobRequest request, string? idempotencyKey, CancellationToken cancellationToken = default) =>
        Task.FromResult<GenerationJob?>(null);
    Task<GenerationJob?> FindExistingSocialRetryReplayAsync(Guid userId, Guid jobId, string? idempotencyKey, CancellationToken cancellationToken = default) =>
        Task.FromResult<GenerationJob?>(null);
    Task<GenerationJob> CreatePendingMovieProductionAsync(Guid userId, CreateGenerationJobRequest request, string idempotencyKey, CancellationToken cancellationToken = default, string? requestId = null);
    Task<GenerationJob?> PublishPendingMovieProductionAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default);
    Task<bool> AbortPendingMovieProductionAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default);
    Task<GenerationJob?> RetryAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default, string? idempotencyKey = null, string? requestId = null);
    Task<GenerationJob?> RetrySocialAsync(Guid userId, Guid jobId, decimal? estimatedProviderCostUsd, CancellationToken cancellationToken = default, string? idempotencyKey = null, string? requestId = null) =>
        throw new NotSupportedException("Social retry admission requires a current cost preflight.");
    Task<GenerationJob?> GetAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default);
    /// <summary>
    /// <see cref="GetAsync"/> plus the live downloadability of exactly the renditions this job's
    /// published <c>ResultJson</c> snapshot advertises, so the studio read path can answer each
    /// advertised format from the current stored-file state instead of from the immutable
    /// publication-time record (issue #1049).
    ///
    /// The production service resolves the live facts. The default keeps the historical payload
    /// byte-for-byte intact for implementations that carry no availability data of their own: it
    /// performs the same authorized read and pairs it with <c>null</c>, which the contract mapper
    /// renders as the contract exactly as it is served today.
    /// </summary>
    Task<GenerationJobPublishedReadModel?> GetPublishedAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default) =>
        ToReadModelWithoutAvailabilityAsync(GetAsync(userId, jobId, cancellationToken));

    private static async Task<GenerationJobPublishedReadModel?> ToReadModelWithoutAvailabilityAsync(Task<GenerationJob?> read)
    {
        var job = await read;
        return job is null ? null : new GenerationJobPublishedReadModel(job, null);
    }
    Task<GenerationJobListDto?> ListAsync(Guid userId, GenerationJobFilter filter, CancellationToken cancellationToken = default);
    Task<GenerationJobCancelResult> CancelAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default);
}

/// <summary>
/// An authorized generation-job read paired with the live availability of the renditions its
/// published snapshot advertises.
///
/// The dictionary maps representation identity to "the download route would serve this rendition
/// right now", the same fact <c>AssetService.GetDownloadAsync</c> enforces with
/// <c>representation.StoredFile is { Status: StoredFileStatus.Ready }</c>. It is <c>null</c> when the
/// snapshot advertises no renditions at all, which keeps the served contract byte-for-byte what it
/// was before this seam existed, and is populated - failing closed per identity - as soon as the
/// snapshot promises at least one download. The job's <c>ResultJson</c> is never rewritten here.
/// </summary>
public sealed record GenerationJobPublishedReadModel(GenerationJob Job, IReadOnlyDictionary<Guid, bool>? RepresentationAvailability);


internal static class GenerationJobPublicationContract
{
    public const string MarkerProperty = "_taslimPublicationContract";
    public const string ApprovedMovieProductionV1 = "approved-movie-production/v1";
    public const string LinkageIncompleteErrorCode = "MOVIE_PRODUCTION_LINK_INCOMPLETE";

    public static string AddApprovedMovieProductionMarker(string inputJson, bool normalizeMovieClipId)
    {
        JsonObject? input;
        try { input = JsonNode.Parse(inputJson) as JsonObject; }
        catch (JsonException) { input = null; }
        if (input is null)
            throw new GenerationJobValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved movie production input is invalid.");

        foreach (var key in input.Select(property => property.Key)
                     .Where(key => string.Equals(key, MarkerProperty, StringComparison.OrdinalIgnoreCase))
                     .ToArray())
            input.Remove(key);

        if (normalizeMovieClipId)
        {
            var clipIdProperty = input.Select(property => property.Key)
                .FirstOrDefault(key => string.Equals(key, nameof(MovieGenerationInput.MovieClipId), StringComparison.OrdinalIgnoreCase));
            if (clipIdProperty is null)
                throw new GenerationJobValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved movie production clip is missing.");
            input[clipIdProperty] = Guid.Empty;
        }

        input[MarkerProperty] = ApprovedMovieProductionV1;
        return input.ToJsonString();
    }

    public static (bool HasMarker, bool IsApprovedMovieProduction) ReadMarker(string inputJson)
    {
        try
        {
            using var document = JsonDocument.Parse(inputJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (false, false);
            var found = false;
            var isApproved = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, MarkerProperty, StringComparison.OrdinalIgnoreCase)) continue;
                if (found) return (true, false);
                found = true;
                isApproved = property.Value.ValueKind == JsonValueKind.String
                    && string.Equals(property.Value.GetString(), ApprovedMovieProductionV1, StringComparison.Ordinal);
            }
            return (found, isApproved);
        }
        catch (JsonException) { return (false, false); }
    }

    public static async Task<bool> HasDurableApprovedMovieLinksAsync(
        TaslimDbContext db,
        GenerationJob job,
        CancellationToken cancellationToken)
    {
        var marker = ReadMarker(job.InputJson);
        if (!marker.HasMarker || !marker.IsApprovedMovieProduction
            || !string.Equals(job.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
            return false;

        MovieGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null
            || !string.Equals(input.Operation, MovieStudioOperations.SceneClip, StringComparison.OrdinalIgnoreCase)
            || input.MovieProjectId == Guid.Empty
            || input.MovieClipId == Guid.Empty
            || !input.MovieSceneId.HasValue || input.MovieSceneId.Value == Guid.Empty
            || !input.MovieShotId.HasValue || input.MovieShotId.Value == Guid.Empty
            || !input.SourceProductionVersionId.HasValue || input.SourceProductionVersionId.Value == Guid.Empty)
            return false;

        var clip = await db.MovieClips.AsNoTracking()
            .Where(clip => clip.Id == input.MovieClipId
                && clip.GenerationJobId == job.Id
                && clip.MovieProjectId == input.MovieProjectId
                && clip.MovieSceneId == input.MovieSceneId
                && clip.MovieShotId == input.MovieShotId
                && clip.MovieProject.WorkspaceId == job.WorkspaceId
                && clip.MovieProject.ProjectId == job.ProjectId)
            .Select(clip => new
            {
                clip.ContinuitySnapshotId,
                clip.ContinuitySnapshotVersion,
                clip.ContinuitySnapshotHash,
                clip.ContinuitySnapshotJson,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (clip?.ContinuitySnapshotId is not Guid snapshotId
            || clip.ContinuitySnapshotVersion is not int snapshotVersion
            || string.IsNullOrWhiteSpace(clip.ContinuitySnapshotHash)
            || string.IsNullOrWhiteSpace(clip.ContinuitySnapshotJson)) return false;

        var snapshotExists = await db.MovieCharacterContinuitySnapshots.AsNoTracking().AnyAsync(snapshot =>
            snapshot.Id == snapshotId
            && snapshot.MovieProjectId == input.MovieProjectId
            && snapshot.MovieSceneId == input.MovieSceneId
            && snapshot.MovieShotId == input.MovieShotId
            && snapshot.Version == snapshotVersion
            && snapshot.SnapshotHash == clip.ContinuitySnapshotHash
            && snapshot.SnapshotJson == clip.ContinuitySnapshotJson,
            cancellationToken);
        if (!snapshotExists) return false;

        var sourceExists = await db.MovieProductionVersions.AsNoTracking().AnyAsync(source =>
            source.Id == input.SourceProductionVersionId.Value
            && source.MovieShotId == input.MovieShotId.Value
            && source.Status == MovieProductionVersionStatuses.Approved
            && source.MovieShot.Scene.Id == input.MovieSceneId.Value
            && source.MovieShot.Scene.MovieProjectId == input.MovieProjectId
            && source.MovieShot.Scene.MovieProject.WorkspaceId == job.WorkspaceId
            && source.MovieShot.Scene.MovieProject.ProjectId == job.ProjectId,
            cancellationToken);
        if (!sourceExists) return false;

        var linkedVersions = await db.MovieProductionVersions.AsNoTracking()
            .Where(version => version.GenerationJobId == job.Id
                && version.MovieShotId == input.MovieShotId.Value
                && version.SourceVersionId == input.SourceProductionVersionId.Value
                && version.Stage == MovieProductionStages.ProductionRender
                && version.Status == MovieProductionVersionStatuses.PendingApproval
                && version.CreatedByUserId == job.CreatedByUserId)
            .Select(version => new
            {
                version.Id,
                version.ContinuitySnapshotId,
                version.ContinuitySnapshotVersion,
                version.ContinuitySnapshotHash,
            })
            .Take(2)
            .ToListAsync(cancellationToken);
        if (linkedVersions.Count != 1
            || linkedVersions[0].ContinuitySnapshotId != snapshotId
            || linkedVersions[0].ContinuitySnapshotVersion != snapshotVersion
            || !string.Equals(linkedVersions[0].ContinuitySnapshotHash, clip.ContinuitySnapshotHash, StringComparison.Ordinal)) return false;

        var expectedFromStage = await db.MovieShots.AsNoTracking()
            .Where(shot => shot.Id == input.MovieShotId.Value
                && shot.MovieSceneId == input.MovieSceneId.Value
                && shot.Scene.MovieProjectId == input.MovieProjectId
                && shot.Scene.MovieProject.WorkspaceId == job.WorkspaceId
                && shot.Scene.MovieProject.ProjectId == job.ProjectId)
            .Select(shot => shot.ProductionStage)
            .SingleOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedFromStage)) return false;

        return await db.MovieProductionStageTransitions.AsNoTracking().AnyAsync(transition =>
            transition.GenerationJobId == job.Id
            && transition.MovieShotId == input.MovieShotId.Value
            && transition.MovieProductionVersionId == linkedVersions[0].Id
            && transition.SourceVersionId == input.SourceProductionVersionId.Value
            && transition.FromStage == expectedFromStage
            && transition.ToStage == MovieProductionStages.ProductionRender
            && transition.EventType == "created"
            && transition.ActorUserId == job.CreatedByUserId,
            cancellationToken);
    }
}

public enum GenerationJobCancelResult
{
    Cancelled,
    CancellationRequested,
    NotFound,
    Forbidden,
    Conflict,
}

internal static class GenerationProviderRecovery
{
    internal static bool AppliesTo(string jobType) =>
        string.Equals(jobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)
        || string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase);

    internal static async Task<bool> HasUnconfirmedAttemptsAsync(
        TaslimDbContext db, Guid jobId, CancellationToken cancellationToken)
    {
        var attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJobId == jobId)
            .ToListAsync(cancellationToken);
        return attempts.Any(attempt => !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt)
            && (attempt.Status == GenerationProviderAttemptStatus.NotDispatched
                || !ProviderSpendReceiptValidation.IsPersistedAndValid(attempt)));
    }

    internal static async Task<bool> HasDurableProofForRetryAsync(
        TaslimDbContext db, Guid jobId, CancellationToken cancellationToken)
    {
        var attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJobId == jobId)
            .ToListAsync(cancellationToken);
        return attempts.Count > 0 && attempts.All(attempt =>
            ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt)
            || (attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                && ProviderSpendReceiptValidation.IsPersistedAndValid(attempt)));
    }

    // The caller holds a database transaction until the attempt reservation or recovery write
    // is durable. Both paths lock the same parent before checking the attempt ledger.
    internal static async Task<bool> LockClaimAsync(TaslimDbContext db, GenerationJob job, bool expired, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var claim = db.GenerationJobs.Where(item => item.Id == job.Id
            && item.Status == GenerationJobStatus.Running && item.ConcurrencyToken == job.ConcurrencyToken);
        claim = expired ? claim.Where(item => item.ClaimExpiresAt < now)
            : claim.Where(item => !item.CancellationRequested && item.ClaimExpiresAt > now);
        return await claim.ExecuteUpdateAsync(setters =>
            setters.SetProperty(item => item.ConcurrencyToken, item => item.ConcurrencyToken), cancellationToken) == 1;
    }
}

public sealed class GenerationJobService(
    TaslimDbContext db,
    WorkspaceAccessService access,
    IGenerationJobQueue queue,
    IGenerationJobUsageService usage,
    IGenerationCostGuardrailService costGuardrails,
    IHttpContextAccessor httpContextAccessor,
    IOptions<ImageGenerationOptions> imageOptions,
    IOptions<DocumentGenerationOptions> documentOptions,
    IOptions<ResearchGenerationOptions> researchOptions,
    IOptions<SocialGenerationOptions> socialOptions,
    IOptions<VoiceGenerationOptions> voiceOptions,
    IOptions<MusicGenerationOptions> musicOptions,
    IOptions<GenerationBudgetOptions> budgetOptions,
    IGenerationBudgetService budget,
    MovieCollaborationAccess? movieCollaboration = null,
    MovieVideoExecutionStore? movieExecutions = null) : IGenerationJobService
{
    private readonly GenerationBudgetOptions budgetSettings = budgetOptions.Value;
    private bool SerializesBudgetAdmission => budgetSettings.Enabled
        && (budgetSettings.UserEstimatedCostCeilingUsd.HasValue
            || budgetSettings.UserInternalSafetyCeilingUsd.HasValue
            || budgetSettings.WorkspaceInternalSafetyCeilingUsd.HasValue
            || budgetSettings.ProjectEstimatedCostCeilingUsd.HasValue);

    private async Task LockBudgetAdmissionAsync(Guid userId, Guid workspaceId, Guid? projectId, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A transaction is required before locking generation budget admission.");

        // Match GenerationBudgetService's global lock order across admission paths.
        if (budgetSettings.UserEstimatedCostCeilingUsd.HasValue || budgetSettings.UserInternalSafetyCeilingUsd.HasValue)
        {
            var lockedUsers = await db.Users
                .Where(user => user.Id == userId)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.UpdatedAt, user => user.UpdatedAt), cancellationToken);
            if (lockedUsers != 1)
                throw new InvalidOperationException("The generation budget user could not be locked for admission.");
        }

        if (budgetSettings.WorkspaceInternalSafetyCeilingUsd.HasValue)
        {
            var lockedWorkspaces = await db.Workspaces
                .Where(workspace => workspace.Id == workspaceId)
                .ExecuteUpdateAsync(update => update.SetProperty(workspace => workspace.UpdatedAt, workspace => workspace.UpdatedAt), cancellationToken);
            if (lockedWorkspaces != 1)
                throw new InvalidOperationException("The generation budget workspace could not be locked for admission.");
        }

        if (budgetSettings.ProjectEstimatedCostCeilingUsd.HasValue && projectId.HasValue)
        {
            var lockedProjects = await db.Projects
                .Where(project => project.Id == projectId && project.WorkspaceId == workspaceId)
                .ExecuteUpdateAsync(update => update.SetProperty(project => project.UpdatedAt, project => project.UpdatedAt), cancellationToken);
            if (lockedProjects != 1)
                throw new InvalidOperationException("The generation budget project could not be locked for admission.");
        }
    }

    public async Task<GenerationJob?> FindExistingSocialReplayAsync(
        Guid userId,
        CreateGenerationJobRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(request.JobType.Trim(), GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase))
            return null;
        if (!await access.IsMemberAsync(userId, request.WorkspaceId, cancellationToken))
            throw new GenerationJobForbiddenException();
        if (GenerationStudioAvailability.ForJobType(request.JobType, researchOptions.Value, socialOptions.Value, voiceOptions.Value, musicOptions.Value) is { } unavailable)
            throw new GenerationJobValidationException(unavailable.Code, unavailable.Message);
        if (request.ProjectId.HasValue && !await db.Projects.AnyAsync(project => project.Id == request.ProjectId && project.WorkspaceId == request.WorkspaceId, cancellationToken))
            throw new GenerationJobValidationException("PROJECT_NOT_IN_WORKSPACE", "The selected project is not in this workspace.");

        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        if (normalizedKey is null) return null;
        try
        {
            using var document = JsonDocument.Parse(request.InputJson);
        }
        catch (JsonException)
        {
            throw new GenerationJobValidationException("INVALID_INPUT_JSON", "The job input is not valid JSON.");
        }

        var existingJob = await db.GenerationJobs.AsNoTracking()
            .FirstOrDefaultAsync(item => item.CreatedByUserId == userId && item.IdempotencyKey == normalizedKey, cancellationToken);
        if (existingJob is null) return null;

        var normalizedTitle = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        var requestFingerprint = ComputeRequestFingerprint(
            request.WorkspaceId,
            request.ProjectId,
            GenerationJobTypes.SocialGenerate,
            normalizedTitle,
            request.InputJson,
            request.EstimatedProviderCostUsd,
            retryOfJobId: null);
        return IsRequestReplay(
            existingJob,
            requestFingerprint,
            request,
            GenerationJobTypes.SocialGenerate,
            normalizedTitle,
            retryOfJobId: null)
            ? existingJob
            : null;
    }

    public async Task<GenerationJob?> FindExistingSocialRetryReplayAsync(
        Guid userId,
        Guid jobId,
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var source = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);
        if (source is null
            || !await access.IsMemberAsync(userId, source.WorkspaceId, cancellationToken)
            || IsPrivateExecutionRecord(source, userId)) return null;
        if (!string.Equals(source.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)) return null;
        if (source.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled))
            throw new GenerationJobValidationException("RETRY_SOURCE_NOT_TERMINAL", "Only failed or cancelled jobs can be retried.");
        if (GenerationStudioAvailability.ForJobType(source.JobType, researchOptions.Value, socialOptions.Value, voiceOptions.Value, musicOptions.Value) is { } unavailable)
            throw new GenerationJobValidationException(unavailable.Code, unavailable.Message);
        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        if (normalizedKey is null)
            throw new GenerationJobValidationException("RETRY_IDEMPOTENCY_REQUIRED", "A retry idempotency key is required.");

        var existingJob = await db.GenerationJobs.AsNoTracking()
            .FirstOrDefaultAsync(item => item.CreatedByUserId == userId && item.IdempotencyKey == normalizedKey, cancellationToken);
        if (existingJob is null) return null;
        if (!IsSocialRetryReplay(existingJob, source))
            throw new GenerationJobValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different generation request.");
        return existingJob;
    }

    public async Task<GenerationJob> CreateAsync(Guid userId, CreateGenerationJobRequest request, CancellationToken cancellationToken = default, string? idempotencyKey = null, string? requestId = null, Guid? retryOfJobId = null)
    {
        if (!GenerationJobTypes.Supported.Contains(request.JobType.Trim()))
            throw new GenerationJobValidationException(GenerationJobErrorCodes.TypeNotSupported, "This job type is not available.");
        if (!await access.IsMemberAsync(userId, request.WorkspaceId, cancellationToken))
            throw new GenerationJobForbiddenException();
        if (GenerationStudioAvailability.ForJobType(request.JobType, researchOptions.Value, socialOptions.Value, voiceOptions.Value, musicOptions.Value) is { } unavailable)
            throw new GenerationJobValidationException(unavailable.Code, unavailable.Message);
        if (request.ProjectId.HasValue && !await db.Projects.AnyAsync(project => project.Id == request.ProjectId && project.WorkspaceId == request.WorkspaceId, cancellationToken))
            throw new GenerationJobValidationException("PROJECT_NOT_IN_WORKSPACE", "The selected project is not in this workspace.");
        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        var existingJob = normalizedKey is null ? null : await db.GenerationJobs.AsNoTracking()
            .FirstOrDefaultAsync(item => item.CreatedByUserId == userId && item.IdempotencyKey == normalizedKey, cancellationToken);
        MovieAssembly? assembly = null;
        (MovieClip Clip, MovieGenerationInput Input)? movieClipPublication = null;
        if (GenerationJobTypes.MovieTypes.Contains(request.JobType.Trim()))
        {
            var allowedLinkedJobId = request.InternalMovieClipPublicationTarget is not null
                ? existingJob?.Id ?? retryOfJobId
                : string.Equals(request.JobType.Trim(), GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase)
                    ? existingJob?.Id
                    : null;
            assembly = await ValidateMovieJobTargetAsync(userId, request, cancellationToken, retryOfJobId, allowedLinkedJobId);
            if (request.InternalMovieClipPublicationTarget is { } clipPublicationTarget)
                movieClipPublication = await ValidateMovieClipPublicationTargetAsync(
                    request, clipPublicationTarget, existingJob?.Id, retryOfJobId, cancellationToken);
        }
        else if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(request.JobType.Trim()))
            await ValidateMovieDialogueVoiceJobTargetAsync(userId, request, cancellationToken);
        else if (GenerationJobTypes.MovieSoundTypes.Contains(request.JobType.Trim()))
            await ValidateMovieSoundJobTargetAsync(userId, request, cancellationToken, retryOfJobId, existingJob?.Id);

        try
        {
            using var document = JsonDocument.Parse(request.InputJson);
        }
        catch (JsonException)
        {
            throw new GenerationJobValidationException("INVALID_INPUT_JSON", "The job input is not valid JSON.");
        }

        var normalizedJobType = GenerationJobTypes.Supported.First(type => string.Equals(type, request.JobType.Trim(), StringComparison.OrdinalIgnoreCase));
        var normalizedTitle = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        GenerationJob? retryOf = null;
        if (retryOfJobId.HasValue)
        {
            retryOf = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == retryOfJobId.Value, cancellationToken);
            if (retryOf is null || retryOf.WorkspaceId != request.WorkspaceId || retryOf.JobType != normalizedJobType)
                throw new GenerationJobValidationException("RETRY_SOURCE_NOT_FOUND", "The retry source is not available.");
            if (retryOf.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled))
                throw new GenerationJobValidationException("RETRY_SOURCE_NOT_TERMINAL", "Only failed or cancelled jobs can be retried.");
            if (GenerationProviderRecovery.AppliesTo(retryOf.JobType)
                && !request.InternalResearchSocialRetryProofValidated)
                throw new GenerationJobValidationException(
                    ResearchSocialRetryAdmissionService.DedicatedRetryRouteRequiredCode,
                    "Research and Social retries must use their dedicated quote and confirmation route.");
            if (existingJob is null)
                await EnsureProviderSpendReceiptResolvedForRetryAsync(retryOf, cancellationToken);
        }
        var requestFingerprint = ComputeRequestFingerprint(request.WorkspaceId, request.ProjectId, normalizedJobType, normalizedTitle, request.InputJson, request.EstimatedProviderCostUsd, retryOfJobId);
        if (existingJob is not null)
        {
            if (!IsRequestReplay(existingJob, requestFingerprint, request, normalizedJobType, normalizedTitle, retryOfJobId))
                throw new GenerationJobValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different generation request.");
            return existingJob;
        }

        // Cost preflight and its pending UsageTransaction must share a transaction with a
        // cross-workspace user lock. Without it, two simultaneous HTTP submissions can both
        // read the same remaining allowance and persist reservations beyond the user's cap.
        await using var admissionTransaction = SerializesBudgetAdmission && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (SerializesBudgetAdmission)
        {
            await LockBudgetAdmissionAsync(userId, request.WorkspaceId, request.ProjectId, cancellationToken);

            // Another request with the same key may have committed while this request waited
            // for the user lock. Replay it before applying a fresh-work cost check.
            if (normalizedKey is not null)
            {
                var lockedReplay = await db.GenerationJobs.AsNoTracking()
                    .FirstOrDefaultAsync(item => item.CreatedByUserId == userId && item.IdempotencyKey == normalizedKey, cancellationToken);
                if (lockedReplay is not null)
                {
                    if (!IsRequestReplay(lockedReplay, requestFingerprint, request, normalizedJobType, normalizedTitle, retryOfJobId))
                        throw new GenerationJobValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different generation request.");
                    if (admissionTransaction is not null)
                        await admissionTransaction.CommitAsync(cancellationToken);
                    return lockedReplay;
                }
            }
        }

        var estimate = request.InternalCostEstimate
            ?? (request.EstimatedProviderCostUsd.HasValue
                ? new GenerationCostEstimate(true, Math.Max(0m, request.EstimatedProviderCostUsd.Value), UsageCurrencies.Usd, null, null, null, [])
                : GenerationCostEstimate.Unknown("job_estimate_missing"));
        var preflight = await costGuardrails.EvaluateAsync(
            userId,
            request.WorkspaceId,
            request.ProjectId,
            estimate,
            request.ConfirmationAccepted,
            cancellationToken);
        if (!preflight.Allowed)
            throw new GenerationJobValidationException(preflight.RejectionCode ?? "GENERATION_COST_CAP_EXCEEDED", preflight.RejectionMessage ?? "This generation exceeds a configured safety limit.");
        if (preflight.ConfirmationRequired && !request.ConfirmationAccepted)
            throw new GenerationJobValidationException("GENERATION_CONFIRMATION_REQUIRED", "Explicit confirmation is required before queueing this generation.");

        var now = DateTime.UtcNow;
        requestId ??= httpContextAccessor.HttpContext?.TraceIdentifier;
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = request.WorkspaceId,
            ProjectId = request.ProjectId,
            CreatedByUserId = userId,
            JobType = normalizedJobType,
            Status = GenerationJobStatus.Pending,
            Title = normalizedTitle,
            InputJson = request.InputJson,
            IdempotencyKey = normalizedKey,
            RequestFingerprint = requestFingerprint,
            RequestId = requestId,
            RetryOfJobId = retryOfJobId,
            RetryCount = retryOf is null ? 0 : retryOf.RetryCount + 1,
            EstimatedProviderCostUsd = request.EstimatedProviderCostUsd,
            EstimatedProviderCostKnown = request.EstimatedProviderCostUsd.HasValue,
            CostEstimateJson = request.InternalCostEstimateJson ?? request.InternalCostEstimate?.ToJson(),
            ProgressPercent = 0,
            CreatedAt = now,
        };
        // Keep the job row, usage reservation, and queue transition in one
        // transaction even when the caller did not provide an idempotency key.
        // Otherwise a transient queue/database failure can strand a Pending job
        // with a live usage record that no worker will ever claim.
        var transaction = admissionTransaction ?? db.Database.CurrentTransaction;
        var ownsTransaction = admissionTransaction is not null || transaction is null;
        if (transaction is null)
            transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await using var ownedTransaction = admissionTransaction is null && ownsTransaction ? transaction : null;
        try
        {
            if (retryOf is not null && GenerationProviderRecovery.AppliesTo(retryOf.JobType)
                && (await GenerationProviderRecovery.HasUnconfirmedAttemptsAsync(db, retryOf.Id, cancellationToken)
                    || retryOf.ErrorCode == GenerationJobErrorCodes.ProviderOutcomeUnconfirmed
                        && !await GenerationProviderRecovery.HasDurableProofForRetryAsync(db, retryOf.Id, cancellationToken)))
                throw new GenerationJobValidationException(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked,
                    GenerationJobErrorMessages.For(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked)!);
            db.GenerationJobs.Add(job);
            await db.SaveChangesAsync(cancellationToken);
            if (assembly is not null)
                await LinkMovieAssemblyForPublicationAsync(assembly, job, cancellationToken);
            else if (movieClipPublication is { } clipPublication)
                await LinkMovieClipForPublicationAsync(
                    clipPublication.Clip,
                    clipPublication.Input,
                    request.InternalMovieClipPublicationTarget!.Take,
                    job,
                    cancellationToken);
            else if (request.InternalMovieSoundTrackPublicationTarget is { } soundTrackTarget)
                await LinkMovieSoundTrackForPublicationAsync(job, soundTrackTarget, cancellationToken);
            else if (retryOfJobId.HasValue && GenerationJobTypes.MovieSoundTypes.Contains(normalizedJobType))
                await LinkMovieSoundTrackForRetryAsync(job, retryOfJobId.Value, cancellationToken);
            await usage.BeginAsync(job, request.EstimatedProviderCostUsd, cancellationToken);
            await queue.EnqueueAsync(job.Id, cancellationToken);
            var queuedAt = DateTime.UtcNow;
            if (ownsTransaction)
                await transaction!.CommitAsync(cancellationToken);
            // The queue wrote these columns in SQL. Returning an entity with a pending
            // tracked update could re-queue a worker's already claimed assembly job.
            if (assembly is not null || movieClipPublication is not null) db.Entry(job).State = EntityState.Detached;
            job.Status = GenerationJobStatus.Queued;
            job.QueuedAt = queuedAt;
            return job;
        }
        catch (DbUpdateException) when (normalizedKey is not null && ownsTransaction)
        {
            await transaction!.RollbackAsync(CancellationToken.None);
            db.Entry(job).State = EntityState.Detached;
            if (request.InternalMovieClipPublicationTarget?.Take is { } candidateTake)
                db.Entry(candidateTake).State = EntityState.Detached;
            var existing = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.CreatedByUserId == userId && item.IdempotencyKey == normalizedKey, cancellationToken);
            if (existing is null) throw;
            if (!IsRequestReplay(existing, requestFingerprint, request, normalizedJobType, normalizedTitle, retryOfJobId))
                throw new GenerationJobValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different generation request.");
            return existing;
        }
        catch
        {
            if (ownsTransaction) await transaction!.RollbackAsync(CancellationToken.None);
            db.Entry(job).State = EntityState.Detached;
            if (request.InternalMovieClipPublicationTarget?.Take is { } candidateTake
                && db.Entry(candidateTake).State != EntityState.Detached)
                db.Entry(candidateTake).State = EntityState.Detached;
            throw;
        }
    }

    public Task<GenerationJob?> RetryAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default, string? idempotencyKey = null, string? requestId = null) =>
        RetryCoreAsync(userId, jobId, cancellationToken, idempotencyKey, requestId, currentSocialEstimateUsd: null, socialPreflightCompleted: false);

    public Task<GenerationJob?> RetrySocialAsync(Guid userId, Guid jobId, decimal? estimatedProviderCostUsd, CancellationToken cancellationToken = default, string? idempotencyKey = null, string? requestId = null) =>
        RetryCoreAsync(userId, jobId, cancellationToken, idempotencyKey, requestId, estimatedProviderCostUsd, socialPreflightCompleted: true);

    private async Task<GenerationJob?> RetryCoreAsync(
        Guid userId,
        Guid jobId,
        CancellationToken cancellationToken,
        string? idempotencyKey,
        string? requestId,
        decimal? currentSocialEstimateUsd,
        bool socialPreflightCompleted)
    {
        var source = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);
        if (source is null || !await access.IsMemberAsync(userId, source.WorkspaceId, cancellationToken) || IsPrivateExecutionRecord(source, userId)) return null;
        var isSocialRetry = string.Equals(source.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase);
        var retryProjectId = source.ProjectId;
        if (MovieJobAccess.IsMovie(source.JobType))
        {
            var candidate = db.GenerationJobs.Where(item => item.Id == jobId);
            var permitted = await MovieJobAccess.WithPermissionAsync(db, candidate,
                userId, MovieJobAccess.ControlPermission(source.JobType), cancellationToken, source);
            if (!await permitted.AnyAsync(cancellationToken))
            {
                var visible = await MovieJobAccess.WithPermissionAsync(db, candidate, userId, MoviePermissions.View, cancellationToken, source);
                if (await visible.AnyAsync(cancellationToken)) throw new GenerationJobForbiddenException();
                return null;
            }
            // Historical jobs may omit the regular project FK. Admission still validates
            // the immutable input against the actual Movie sidecar and current permissions.
            if (!retryProjectId.HasValue && MovieJobAccess.ReadMovieId(source.InputJson) is Guid movieId)
                retryProjectId = await db.MovieProjects.Where(movie => movie.Id == movieId && movie.WorkspaceId == source.WorkspaceId)
                    .Select(movie => movie.ProjectId).SingleOrDefaultAsync(cancellationToken);
        }
        if (source.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled))
            throw new GenerationJobValidationException("RETRY_SOURCE_NOT_TERMINAL", "Only failed or cancelled jobs can be retried.");
        if (GenerationStudioAvailability.ForJobType(source.JobType, researchOptions.Value, socialOptions.Value, voiceOptions.Value, musicOptions.Value) is { } unavailable)
            throw new GenerationJobValidationException(unavailable.Code, unavailable.Message);
        if (GenerationProviderRecovery.AppliesTo(source.JobType))
            throw new GenerationJobValidationException(
                ResearchSocialRetryAdmissionService.DedicatedRetryRouteRequiredCode,
                "Research and Social retries must use their dedicated quote and confirmation route.");
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new GenerationJobValidationException("RETRY_IDEMPOTENCY_REQUIRED", "A retry idempotency key is required.");
        if (string.Equals(source.JobType, GenerationJobTypes.ImageGenerate, StringComparison.OrdinalIgnoreCase) && !imageOptions.Value.Enabled)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.ImageStudioUnavailable, "Image generation is not available right now.");
        // Same fail-closed boundary as the Image gate above. Every retry entry
        // point inherits it, so a caller that bypasses the Document Studio route
        // still cannot resume provider spend while the studio is disabled.
        if (string.Equals(source.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase) && !documentOptions.Value.Enabled)
            throw new GenerationJobValidationException(DocumentStudioAvailability.UnavailableCode, DocumentStudioAvailability.UnavailableMessage);
        if (isSocialRetry && !socialPreflightCompleted)
            throw new GenerationJobValidationException("SOCIAL_RETRY_PREFLIGHT_REQUIRED", "Social retry work requires current cost preflight.");
        if (!isSocialRetry && socialPreflightCompleted)
            throw new GenerationJobValidationException("RETRY_SOURCE_TYPE_MISMATCH", "This retry is not a Social generation job.");
        if (isSocialRetry && socialPreflightCompleted
            && await FindExistingSocialRetryReplayAsync(userId, jobId, idempotencyKey, cancellationToken) is { } socialReplay)
            return socialReplay;

        var normalizedRetryKey = NormalizeIdempotencyKey(idempotencyKey);
        var retryKeyAlreadyUsed = normalizedRetryKey is not null && await db.GenerationJobs.AsNoTracking()
            .AnyAsync(item => item.CreatedByUserId == userId && item.IdempotencyKey == normalizedRetryKey, cancellationToken);
        if (!retryKeyAlreadyUsed)
            await EnsureProviderSpendReceiptResolvedForRetryAsync(source, cancellationToken);

        var retryInputJson = source.InputJson;
        MovieDialogueTake? pendingDialogueTake = null;
        MovieClipPublicationTarget? pendingClipPublication = null;
        if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(source.JobType))
        {
            MovieDialogueVoiceInput? dialogueInput;
            try { dialogueInput = JsonSerializer.Deserialize<MovieDialogueVoiceInput>(source.InputJson); }
            catch (JsonException) { dialogueInput = null; }
            var previousTake = dialogueInput is null
                ? null
                : await db.MovieDialogueTakes.SingleOrDefaultAsync(item => item.Id == dialogueInput.MovieDialogueTakeId && item.GenerationJobId == source.Id, cancellationToken);
            if (dialogueInput is null || previousTake is null)
                throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieDialogueVoiceRequestInvalid, "The dialogue retry source is no longer available.");
            var now = DateTime.UtcNow;
            pendingDialogueTake = new MovieDialogueTake
            {
                Id = Guid.NewGuid(), MovieDialogueLineId = previousTake.MovieDialogueLineId, MovieClipId = previousTake.MovieClipId,
                VersionNumber = (await db.MovieDialogueTakes.Where(item => item.MovieDialogueLineId == previousTake.MovieDialogueLineId).MaxAsync(item => (int?)item.VersionNumber, cancellationToken) ?? 0) + 1,
                Label = $"Retry {previousTake.VersionNumber + 1}", Status = MovieDialogueTakeStatuses.Planned, CreatedAt = now, UpdatedAt = now,
            };
            db.MovieDialogueTakes.Add(pendingDialogueTake);
            await db.SaveChangesAsync(cancellationToken);
            retryInputJson = JsonSerializer.Serialize(dialogueInput with { MovieDialogueTakeId = pendingDialogueTake.Id });
        }
        else if (string.Equals(source.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
        {
            // Approved production publishes a version and stage transition for each job.
            // A generic clip retry has neither and cannot take ownership of this clip.
            if (GenerationJobPublicationContract.ReadMarker(source.InputJson).HasMarker
                || await db.MovieProductionVersions.AnyAsync(version => version.GenerationJobId == source.Id
                    && version.Stage == MovieProductionStages.ProductionRender, cancellationToken))
                throw new GenerationJobValidationException("MOVIE_JOB_TARGET_INVALID", "This movie production job cannot be retried through the ordinary clip queue.");

            MovieGenerationInput? input;
            try { input = JsonSerializer.Deserialize<MovieGenerationInput>(source.InputJson); }
            catch (JsonException) { input = null; }
            if (input is not null)
            {
                var previousTake = input.MovieShotId.HasValue
                    ? await db.MovieTakes.FirstOrDefaultAsync(item => item.GenerationJobId == source.Id
                        && item.MovieShotId == input.MovieShotId.Value, cancellationToken)
                    : null;
                MovieTake? retryTake = null;
                if (input.MovieShotId.HasValue && previousTake is not null)
                {
                    var now = DateTime.UtcNow;
                    var versionNumber = (await db.MovieTakes.Where(item => item.MovieShotId == input.MovieShotId.Value)
                        .MaxAsync(item => (int?)item.VersionNumber, cancellationToken) ?? 0) + 1;
                    retryTake = new MovieTake
                    {
                        Id = Guid.NewGuid(),
                        MovieShotId = input.MovieShotId.Value,
                        VersionNumber = versionNumber,
                        Label = $"Retry {versionNumber}",
                        Status = MovieTakeStatuses.Queued,
                        QualityLevel = previousTake.QualityLevel,
                        AutoDirectorEnabled = previousTake.AutoDirectorEnabled,
                        MovieClipId = input.MovieClipId,
                        RetryOfTakeId = previousTake.Id,
                        CreatedAt = now,
                        UpdatedAt = now,
                    };
                }
                pendingClipPublication = new MovieClipPublicationTarget(input.MovieClipId, retryTake);
            }
        }
        GenerationJob retry;
        try
        {
            retry = await CreateAsync(userId, new CreateGenerationJobRequest
            {
                WorkspaceId = source.WorkspaceId,
                ProjectId = retryProjectId,
                JobType = source.JobType,
                Title = source.Title,
                InputJson = retryInputJson,
                EstimatedProviderCostUsd = isSocialRetry ? currentSocialEstimateUsd : source.EstimatedProviderCostUsd,
                InternalCostEstimate = isSocialRetry ? null : ParseCostEstimate(source.CostEstimateJson),
                InternalMovieClipPublicationTarget = pendingClipPublication,
            }, cancellationToken, idempotencyKey, requestId, jobId);
        }
        catch
        {
            if (pendingDialogueTake is not null)
            {
                db.MovieDialogueTakes.Remove(pendingDialogueTake);
                await db.SaveChangesAsync(CancellationToken.None);
            }
            if (pendingClipPublication?.Take is { } candidateTake
                && db.Entry(candidateTake).State != EntityState.Detached)
                db.Entry(candidateTake).State = EntityState.Detached;
            throw;
        }
        if (pendingDialogueTake is not null)
        {
            pendingDialogueTake.GenerationJobId = retry.Id;
            pendingDialogueTake.Status = MovieDialogueTakeStatuses.Queued;
            pendingDialogueTake.UpdatedAt = DateTime.UtcNow;
            await db.MovieDialogueLines.Where(item => item.Id == pendingDialogueTake.MovieDialogueLineId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieDialogueLineStatuses.Queued).SetProperty(item => item.UpdatedAt, DateTime.UtcNow), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        if (GenerationJobTypes.MovieTypes.Contains(source.JobType))
        {
            if (string.Equals(source.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase))
                return retry;
            if (string.Equals(source.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
                return retry;
            MovieGenerationInput? input;
            try { input = JsonSerializer.Deserialize<MovieGenerationInput>(source.InputJson); }
            catch (JsonException) { input = null; }
            if (input is not null)
            {
                var clip = await db.MovieClips.FirstOrDefaultAsync(item => item.Id == input.MovieClipId && item.MovieProjectId == input.MovieProjectId, cancellationToken);
                if (clip is not null && !await db.MovieTakes.AnyAsync(item => item.GenerationJobId == retry.Id, cancellationToken))
                {
                    var previousTake = await db.MovieTakes.FirstOrDefaultAsync(item => item.GenerationJobId == source.Id && item.MovieShotId == input.MovieShotId, cancellationToken);
                    var now = DateTime.UtcNow;
                    clip.GenerationJobId = retry.Id;
                    clip.AssetId = null;
                    clip.StoredFileId = null;
                    clip.ProviderKey = null;
                    clip.ProviderClipId = null;
                    clip.Status = MovieClipStatuses.Queued;
                    clip.UpdatedAt = now;
                    if (input.MovieShotId.HasValue && previousTake is not null)
                    {
                        var versionNumber = (await db.MovieTakes.Where(item => item.MovieShotId == input.MovieShotId.Value).MaxAsync(item => (int?)item.VersionNumber, cancellationToken) ?? 0) + 1;
                        db.MovieTakes.Add(new MovieTake
                        {
                            Id = Guid.NewGuid(),
                            MovieShotId = input.MovieShotId.Value,
                            VersionNumber = versionNumber,
                            Label = $"Retry {versionNumber}",
                            Status = MovieTakeStatuses.Queued,
                            QualityLevel = previousTake?.QualityLevel ?? MovieQualityLevels.Standard,
                            AutoDirectorEnabled = previousTake?.AutoDirectorEnabled ?? false,
                            MovieClipId = clip.Id,
                            GenerationJobId = retry.Id,
                            RetryOfTakeId = previousTake?.Id,
                            CreatedAt = now,
                            UpdatedAt = now,
                        });
                    }
                    await db.SaveChangesAsync(cancellationToken);
                }
            }
        }
        return retry;
    }

    private async Task EnsureProviderSpendReceiptResolvedForRetryAsync(GenerationJob source, CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid>();
        var current = source;
        while (visited.Add(current.Id))
        {
            var attempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(attempt => attempt.GenerationJobId == current.Id)
                .OrderBy(attempt => attempt.AttemptNumber)
                .ToListAsync(cancellationToken);
            var unresolved = attempts.Any(item => item.Status == GenerationProviderAttemptStatus.NotDispatched
                && !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item));
            foreach (var attempt in attempts.Where(item => item.Status != GenerationProviderAttemptStatus.NotDispatched
                    && !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item)))
            {
                if (ProviderSpendReceiptValidation.IsPersistedAndValid(attempt)) continue;
                if (budget is null)
                {
                    unresolved = true;
                    continue;
                }

                var verified = await budget.VerifyProviderSpendReceiptAsync(current, attempt, null, cancellationToken);
                if (verified is null
                    || !await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                        attempt,
                        verified,
                        current.Status == GenerationJobStatus.Cancelled
                            ? GenerationProviderAttemptStatus.Cancelled
                            : GenerationProviderAttemptStatus.Failed,
                        current.ErrorCode,
                        cancellationToken))
                {
                    unresolved = true;
                    continue;
                }
            }

            attempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(attempt => attempt.GenerationJobId == current.Id)
                .OrderBy(attempt => attempt.AttemptNumber)
                .ToListAsync(cancellationToken);
            if (attempts.Any(attempt => !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt)
                    && (attempt.Status == GenerationProviderAttemptStatus.NotDispatched
                        || !ProviderSpendReceiptValidation.IsPersistedAndValid(attempt))))
                unresolved = true;

            if (unresolved)
                throw new GenerationJobValidationException(
                    GenerationJobErrorCodes.ProviderSpendReceiptRequired,
                    "A matching provider receipt proving final cost or no spend is unavailable. The reservation remains held and this job cannot be retried.");

            var settledAttempts = attempts.Where(attempt =>
                !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt)
                && attempt.Status != GenerationProviderAttemptStatus.NotDispatched).ToArray();
            if (settledAttempts.Length > 0)
            {
                var representative = settledAttempts[^1];
                var receipt = ReceiptFromPersistedAttempt(representative);
                var totalFinalCost = settledAttempts.Sum(attempt => attempt.ActualProviderCostUsd.GetValueOrDefault());
                var verifiedUsage = ProviderSpendReceiptValidation.WithVerifiedCost(
                    null, representative, receipt, totalFinalCost);
                var transaction = await usage.BeginAsync(current, cancellationToken: cancellationToken);
                if (current.Status == GenerationJobStatus.Cancelled)
                    await usage.CancelAsync(transaction, current.ErrorCode ?? "GENERATION_CANCELLED", verifiedUsage, cancellationToken);
                else
                    await usage.FailAsync(transaction, current.ErrorCode ?? "GENERATION_FAILED", verifiedUsage, cancellationToken);
            }

            if (current.RetryOfJobId is not Guid parentId)
                return;
            var parent = await db.GenerationJobs.AsNoTracking()
                .SingleOrDefaultAsync(job => job.Id == parentId, cancellationToken);
            if (parent is null)
                break;
            current = parent;
        }

        // A missing or cyclic retry ancestor is also not safe evidence for another
        // paid attempt. Do not turn malformed lineage into an implicit settlement.
        throw new GenerationJobValidationException(
            GenerationJobErrorCodes.ProviderSpendReceiptRequired,
            "A matching provider receipt proving final cost or no spend is unavailable. The reservation remains held and this job cannot be retried.");
    }

    private static VerifiedProviderSpendReceipt ReceiptFromPersistedAttempt(GenerationProviderAttempt attempt) => new(
        attempt.GenerationJobId,
        attempt.Id,
        attempt.JobConcurrencyToken,
        attempt.Provider,
        attempt.ProviderAccountKey!,
        attempt.ProviderExecutionId,
        attempt.ProviderSpendReceiptId!,
        attempt.ProviderSpendReceiptCurrency!,
        Enum.Parse<ProviderSpendReceiptKind>(attempt.ProviderSpendReceiptKind!, ignoreCase: false),
        attempt.ActualProviderCostUsd!.Value,
        attempt.ProviderSpendReceiptDigest!,
        Enum.Parse<ProviderSpendReceiptSource>(attempt.ProviderSpendReceiptSource!, ignoreCase: false));

    private static string? NormalizeIdempotencyKey(string? idempotencyKey)
    {
        var normalized = idempotencyKey?.Trim();
        if (string.IsNullOrEmpty(normalized)) return null;
        if (normalized.Length > 80)
            throw new GenerationJobValidationException("IDEMPOTENCY_KEY_INVALID", "The idempotency key is too long.");
        return normalized;
    }

    private static string ComputeRequestFingerprint(Guid workspaceId, Guid? projectId, string jobType, string? title, string inputJson, decimal? estimatedProviderCostUsd, Guid? retryOfJobId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            workspaceId,
            projectId,
            jobType,
            title,
            inputJson,
            estimatedProviderCostUsd,
            retryOfJobId,
        }))));

    private static bool IsRequestReplay(
        GenerationJob existingJob,
        string requestedFingerprint,
        CreateGenerationJobRequest request,
        string normalizedJobType,
        string? normalizedTitle,
        Guid? retryOfJobId)
    {
        if (string.Equals(existingJob.RequestFingerprint, requestedFingerprint, StringComparison.Ordinal)) return true;
        if (!string.Equals(normalizedJobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
            || retryOfJobId.HasValue
            || existingJob.RetryOfJobId.HasValue
            || existingJob.WorkspaceId != request.WorkspaceId
            || existingJob.ProjectId != request.ProjectId
            || !string.Equals(existingJob.JobType, normalizedJobType, StringComparison.OrdinalIgnoreCase)
            || !SocialGenerationContractMapper.TryDeserializeRequestInput(existingJob.InputJson, out var storedInput)
            || storedInput is null
            || !SocialGenerationContractMapper.TryDeserializeRequestInput(request.InputJson, out var requestedInput)
            || requestedInput is null)
        {
            return false;
        }

        // Historical generic Social rows may have stored request-shaped JSON, may
        // have no request fingerprint, or may have fingerprinted a different server
        // estimate. Compare normalized provider intent rather than letting that
        // metadata force a second reservation; malformed or changed input still fails closed.
        var sameInput = string.Equals(
            SocialGenerationContractMapper.SerializeInput(storedInput),
            SocialGenerationContractMapper.SerializeInput(requestedInput),
            StringComparison.Ordinal);
        if (!sameInput) return false;

        var derivedTitle = SocialGenerationContractMapper.BuildJobTitle(requestedInput.Prompt);
        return string.Equals(existingJob.Title, normalizedTitle, StringComparison.Ordinal)
            || (existingJob.Title is null && string.Equals(normalizedTitle, derivedTitle, StringComparison.Ordinal))
            || (normalizedTitle is null && string.Equals(existingJob.Title, derivedTitle, StringComparison.Ordinal));
    }

    private static bool IsSocialRetryReplay(GenerationJob existingJob, GenerationJob sourceJob) =>
        existingJob.RetryOfJobId == sourceJob.Id
        && existingJob.WorkspaceId == sourceJob.WorkspaceId
        && existingJob.ProjectId == sourceJob.ProjectId
        && string.Equals(existingJob.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
        && string.Equals(existingJob.Title, string.IsNullOrWhiteSpace(sourceJob.Title) ? null : sourceJob.Title.Trim(), StringComparison.Ordinal)
        && string.Equals(existingJob.InputJson, sourceJob.InputJson, StringComparison.Ordinal);

    private static GenerationCostEstimate? ParseCostEstimate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<GenerationCostEstimate>(json); }
        catch (JsonException) { return null; }
    }

    private async Task<(MovieClip Clip, MovieGenerationInput Input)> ValidateMovieClipPublicationTargetAsync(
        CreateGenerationJobRequest request,
        MovieClipPublicationTarget publication,
        Guid? existingJobId,
        Guid? retryOfJobId,
        CancellationToken cancellationToken)
    {
        MovieGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(request.InputJson); }
        catch (JsonException) { input = null; }
        if (!string.Equals(request.JobType.Trim(), GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase)
            || input is null
            || input.Operation != MovieStudioOperations.SceneClip
            || input.MovieProjectId == Guid.Empty
            || input.MovieClipId == Guid.Empty
            || input.MovieSceneId is not Guid sceneId
            || sceneId == Guid.Empty
            || publication.MovieClipId == Guid.Empty
            || publication.MovieClipId != input.MovieClipId)
            throw new GenerationJobValidationException("MOVIE_CLIP_TARGET_INVALID", "The clip publication target is invalid or outside the validated generation input.");

        var clip = await db.MovieClips.Include(item => item.MovieProject)
            .SingleOrDefaultAsync(item => item.Id == publication.MovieClipId, cancellationToken);
        if (clip is null
            || clip.MovieProjectId != input.MovieProjectId
            || clip.MovieSceneId != input.MovieSceneId
            || clip.MovieShotId != input.MovieShotId
            || clip.MovieProject.WorkspaceId != request.WorkspaceId
            || clip.MovieProject.ProjectId != request.ProjectId)
            throw new GenerationJobValidationException("MOVIE_CLIP_TARGET_INVALID", "The clip publication target is invalid or outside the validated project, workspace, scene, or shot.");

        var replayAlreadyOwnsClip = existingJobId.HasValue && clip.GenerationJobId == existingJobId;
        if (!replayAlreadyOwnsClip)
        {
            if (retryOfJobId.HasValue)
            {
                var sourceIsTerminal = await db.GenerationJobs.AsNoTracking().AnyAsync(item => item.Id == retryOfJobId.Value
                    && item.WorkspaceId == request.WorkspaceId
                    && (!item.ProjectId.HasValue || item.ProjectId == request.ProjectId)
                    && item.JobType == GenerationJobTypes.MovieClipGenerate
                    && item.InputJson == request.InputJson
                    && (item.Status == GenerationJobStatus.Failed || item.Status == GenerationJobStatus.Cancelled), cancellationToken);
                if (!sourceIsTerminal
                    || (clip.GenerationJobId.HasValue && clip.GenerationJobId != retryOfJobId)
                    || clip.Status is not (MovieClipStatuses.Failed or MovieClipStatuses.Cancelled))
                    throw new GenerationJobValidationException("MOVIE_CLIP_TARGET_INVALID", "The clip is not available for transfer from this failed or cancelled retry source.");
            }
            else if (clip.GenerationJobId is not null || clip.Status != MovieClipStatuses.Queued)
            {
                throw new GenerationJobValidationException("MOVIE_CLIP_TARGET_INVALID", "The clip is already owned or is not queued for this generation.");
            }
        }

        if (publication.Take is { } take)
        {
            if (!input.MovieShotId.HasValue
                || take.Id == Guid.Empty
                || take.MovieShotId != input.MovieShotId.Value
                || take.MovieClipId != clip.Id
                || take.GenerationJobId.HasValue
                || take.Status != MovieTakeStatuses.Queued
                || take.VersionNumber < 1
                || take.AssetId.HasValue
                || take.MovieProductionVersionId.HasValue)
                throw new GenerationJobValidationException("MOVIE_TAKE_TARGET_INVALID", "The take publication target is invalid or outside the validated shot and clip.");

            var persistedTake = await db.MovieTakes.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == take.Id, cancellationToken);
            var isExactQueuedPlaceholder = persistedTake is not null
                && persistedTake.MovieShotId == take.MovieShotId
                && persistedTake.VersionNumber == take.VersionNumber
                && persistedTake.Label == take.Label
                && persistedTake.Status == MovieTakeStatuses.Queued
                && persistedTake.MovieClipId == clip.Id
                && persistedTake.GenerationJobId is null
                && persistedTake.RetryOfTakeId == take.RetryOfTakeId
                && persistedTake.QualityLevel == take.QualityLevel
                && persistedTake.AssetId is null
                && persistedTake.MovieProductionVersionId is null
                && string.Equals(persistedTake.MetadataJson, take.MetadataJson, StringComparison.Ordinal);
            if (persistedTake is not null && !isExactQueuedPlaceholder)
                throw new GenerationJobValidationException("MOVIE_TAKE_TARGET_INVALID", "The take publication target is invalid or outside the validated shot and clip.");

            if (retryOfJobId.HasValue)
            {
                if (!take.RetryOfTakeId.HasValue || !await db.MovieTakes.AsNoTracking().AnyAsync(item => item.Id == take.RetryOfTakeId.Value
                    && item.GenerationJobId == retryOfJobId
                    && item.MovieShotId == input.MovieShotId.Value
                    && item.MovieClipId == clip.Id, cancellationToken))
                    throw new GenerationJobValidationException("MOVIE_TAKE_TARGET_INVALID", "The retry take does not belong to the validated failed or cancelled shot execution.");
            }
            else if (take.RetryOfTakeId.HasValue)
            {
                throw new GenerationJobValidationException("MOVIE_TAKE_TARGET_INVALID", "A new shot take cannot claim another take as its retry source.");
            }

            if (!replayAlreadyOwnsClip && await db.MovieTakes.AsNoTracking().AnyAsync(item => item.Id != take.Id
                && item.MovieShotId == take.MovieShotId && item.VersionNumber == take.VersionNumber, cancellationToken))
                throw new GenerationJobValidationException("MOVIE_TAKE_TARGET_INVALID", "The take version is already owned by another shot execution.");
        }

        return (clip, input);
    }

    private async Task LinkMovieClipForPublicationAsync(
        MovieClip clip,
        MovieGenerationInput input,
        MovieTake? take,
        GenerationJob job,
        CancellationToken cancellationToken)
    {
        var target = db.MovieClips.Where(item => item.Id == clip.Id
            && item.MovieProjectId == input.MovieProjectId
            && item.MovieSceneId == input.MovieSceneId
            && item.MovieShotId == input.MovieShotId
            && item.MovieProject.WorkspaceId == job.WorkspaceId
            && item.MovieProject.ProjectId == job.ProjectId);
        if (job.RetryOfJobId is Guid retryOfJobId)
        {
            // A historical terminal clip may predate persistence of its owning job FK.
            // Its unchanged source input, exact target and terminal states are checked again
            // by the conditional transfer so two retries cannot acquire the same clip.
            target = target.Where(item => (item.GenerationJobId == retryOfJobId || !item.GenerationJobId.HasValue)
                && (item.Status == MovieClipStatuses.Failed || item.Status == MovieClipStatuses.Cancelled)
                && db.GenerationJobs.Any(source => source.Id == retryOfJobId
                    && source.WorkspaceId == job.WorkspaceId
                    && (!source.ProjectId.HasValue || source.ProjectId == job.ProjectId)
                    && source.JobType == GenerationJobTypes.MovieClipGenerate
                    && source.InputJson == job.InputJson
                    && (source.Status == GenerationJobStatus.Failed || source.Status == GenerationJobStatus.Cancelled)));
        }
        else
        {
            target = target.Where(item => item.GenerationJobId == null && item.Status == MovieClipStatuses.Queued);
        }

        var linked = await target.ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.GenerationJobId, job.Id)
            .SetProperty(item => item.Status, MovieClipStatuses.Queued)
            .SetProperty(item => item.AssetId, item => job.RetryOfJobId.HasValue ? (Guid?)null : item.AssetId)
            .SetProperty(item => item.StoredFileId, item => job.RetryOfJobId.HasValue ? (Guid?)null : item.StoredFileId)
            .SetProperty(item => item.ProviderKey, item => job.RetryOfJobId.HasValue ? null : item.ProviderKey)
            .SetProperty(item => item.ProviderClipId, item => job.RetryOfJobId.HasValue ? null : item.ProviderClipId)
            .SetProperty(item => item.UpdatedAt, job.CreatedAt), cancellationToken);
        if (linked != 1)
            throw new GenerationJobValidationException("MOVIE_CLIP_TARGET_INVALID", "The clip is outside the validated scope or its ownership changed before publication.");

        if (take is null) return;
        var existingPlaceholder = await db.MovieTakes.AsNoTracking()
            .AnyAsync(item => item.Id == take.Id, cancellationToken);
        if (existingPlaceholder)
        {
            var linkedTake = await db.MovieTakes.Where(item => item.Id == take.Id
                    && item.MovieShotId == take.MovieShotId
                    && item.VersionNumber == take.VersionNumber
                    && item.Label == take.Label
                    && item.MovieClipId == clip.Id
                    && item.GenerationJobId == null
                    && item.Status == MovieTakeStatuses.Queued
                    && item.RetryOfTakeId == take.RetryOfTakeId
                    && item.QualityLevel == take.QualityLevel
                    && item.AssetId == null
                    && item.MovieProductionVersionId == null
                    && item.MetadataJson == take.MetadataJson)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.GenerationJobId, (Guid?)job.Id), cancellationToken);
            if (linkedTake != 1)
                throw new GenerationJobValidationException("MOVIE_TAKE_TARGET_INVALID", "The take placeholder changed before publication.");
            return;
        }
        if (await db.MovieTakes.AsNoTracking().AnyAsync(item => item.Id == take.Id
            || (item.MovieShotId == take.MovieShotId && item.VersionNumber == take.VersionNumber), cancellationToken))
            throw new GenerationJobValidationException("MOVIE_TAKE_TARGET_INVALID", "The take version is already owned by another shot execution.");

        take.GenerationJobId = job.Id;
        take.MovieClipId = clip.Id;
        db.MovieTakes.Add(take);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task LinkMovieAssemblyForPublicationAsync(MovieAssembly assembly, GenerationJob job, CancellationToken cancellationToken)
    {
        // Only the original planned target or the terminal job being retried can transfer
        // ownership. The queue row and usage reservation become visible in this same commit.
        var target = db.MovieAssemblies.Where(item => item.Id == assembly.Id
            && item.MovieProjectId == assembly.MovieProjectId
            && item.RequestFingerprint == assembly.RequestFingerprint
            && item.GenerationJobId == job.RetryOfJobId);
        if (!job.RetryOfJobId.HasValue)
            target = target.Where(item => item.Status == MovieAssemblyStatuses.Planned);
        else
            target = target.Where(item => item.GenerationJob != null
                && (item.GenerationJob.Status == GenerationJobStatus.Failed || item.GenerationJob.Status == GenerationJobStatus.Cancelled));
        var checkpoint = JsonSerializer.Serialize(new { phase = job.RetryOfJobId.HasValue ? "retry_resume" : "queued", progressPercent = 0 });
        var updated = await target.ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.GenerationJobId, job.Id)
            .SetProperty(item => item.Status, MovieAssemblyStatuses.Queued)
            .SetProperty(item => item.AssetId, (Guid?)null)
            .SetProperty(item => item.QcStatus, MovieFinalAssemblyQcStatuses.NotRun)
            .SetProperty(item => item.QcResultJson, (string?)null)
            .SetProperty(item => item.LastErrorCode, (string?)null)
            .SetProperty(item => item.ProgressPercent, 0)
            .SetProperty(item => item.CheckpointJson, checkpoint)
            .SetProperty(item => item.UpdatedAt, job.CreatedAt), cancellationToken);
        if (updated != 1)
            throw new GenerationJobValidationException("MOVIE_ASSEMBLY_TARGET_INVALID", "The final assembly target is invalid or already claimed.");
    }

    private async Task LinkMovieSoundTrackForRetryAsync(GenerationJob job, Guid retryOfJobId, CancellationToken cancellationToken)
    {
        MovieSoundGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieSoundGenerationInput>(job.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieSoundRequestInvalid, "The movie sound retry target is invalid.");

        var generatedProvenance = MovieSoundTrackProjection.Provenance(
            MovieSoundSourceKinds.Generated, null, job.Id, job.CreatedByUserId);
        var linked = await db.MovieSoundTracks.Where(track => track.Id == input.MovieSoundTrackId
                && track.MovieProjectId == input.MovieProjectId
                && track.MovieSceneId == input.MovieSceneId
                && track.MovieShotId == input.MovieShotId
                && track.MovieProject.WorkspaceId == job.WorkspaceId
                && track.MovieProject.ProjectId == job.ProjectId
                && track.GenerationJobId == retryOfJobId
                && track.AssetId == null
                && (track.Status == MovieSoundStatuses.Failed || track.Status == MovieSoundStatuses.Cancelled)
                && db.GenerationJobs.Any(source => source.Id == retryOfJobId
                    && source.WorkspaceId == job.WorkspaceId
                    && source.ProjectId == job.ProjectId
                    && source.JobType == job.JobType
                    && source.InputJson == job.InputJson
                    && (source.Status == GenerationJobStatus.Failed || source.Status == GenerationJobStatus.Cancelled)))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(track => track.GenerationJobId, job.Id)
                .SetProperty(track => track.Status, MovieSoundStatuses.Queued)
                .SetProperty(track => track.AssetId, (Guid?)null)
                .SetProperty(track => track.SourceKind, MovieSoundSourceKinds.Generated)
                .SetProperty(track => track.ProvenanceJson, generatedProvenance)
                .SetProperty(track => track.ApprovedByUserId, (Guid?)null)
                .SetProperty(track => track.ApprovedAt, (DateTime?)null)
                .SetProperty(track => track.UpdatedAt, job.CreatedAt), cancellationToken);
        if (linked != 1)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieSoundRequestInvalid, "The movie sound track is outside the validated retry source or its ownership changed before queueing.");
    }

    private async Task LinkMovieSoundTrackForPublicationAsync(
        GenerationJob job,
        MovieSoundTrackPublicationTarget target,
        CancellationToken cancellationToken)
    {
        MovieSoundGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieSoundGenerationInput>(job.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null || input.MovieSoundTrackId != target.MovieSoundTrackId)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieSoundRequestInvalid, "The movie sound publication target does not match the validated job input.");

        var generatedProvenance = MovieSoundTrackProjection.Provenance(
            MovieSoundSourceKinds.Generated, null, job.Id, job.CreatedByUserId);
        var linked = await db.MovieSoundTracks.Where(track => track.Id == target.MovieSoundTrackId
                && track.MovieProjectId == input.MovieProjectId
                && track.MovieSceneId == input.MovieSceneId
                && track.MovieShotId == input.MovieShotId
                && track.MovieProject.WorkspaceId == job.WorkspaceId
                && track.MovieProject.ProjectId == job.ProjectId
                && track.GenerationJobId == null
                && track.AssetId == null
                && track.Status == MovieSoundStatuses.Queued
                && track.SourceKind == MovieSoundSourceKinds.Generated)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(track => track.GenerationJobId, job.Id)
                .SetProperty(track => track.ProvenanceJson, generatedProvenance)
                .SetProperty(track => track.UpdatedAt, job.CreatedAt), cancellationToken);
        if (linked != 1)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieSoundRequestInvalid, "The movie sound track is outside the validated scope or its ownership changed before queueing.");
    }

    private async Task<MovieAssembly?> ValidateMovieJobTargetAsync(
        Guid userId,
        CreateGenerationJobRequest request,
        CancellationToken cancellationToken,
        Guid? retryOfJobId = null,
        Guid? allowedLinkedGenerationJobId = null)
    {
        var isAssembly = string.Equals(request.JobType.Trim(), GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase);
        var isQuickMovie = string.Equals(request.JobType.Trim(), GenerationJobTypes.MovieQuickGenerate, StringComparison.OrdinalIgnoreCase);
        if (isAssembly)
        {
            MovieFinalAssemblyInput? assemblyInput;
            try { assemblyInput = JsonSerializer.Deserialize<MovieFinalAssemblyInput>(request.InputJson); }
            catch (JsonException) { assemblyInput = null; }
            var assembly = assemblyInput is null
                ? null
                : await db.MovieAssemblies.AsNoTracking().Include(item => item.MovieProject).FirstOrDefaultAsync(item => item.Id == assemblyInput.AssemblyId, cancellationToken);
            if (assemblyInput is null || assemblyInput.MovieProjectId == Guid.Empty || assemblyInput.AssemblyId == Guid.Empty || assembly is null
                || assembly.MovieProjectId != assemblyInput.MovieProjectId
                || assembly.MovieProject.WorkspaceId != request.WorkspaceId
                || request.ProjectId != assembly.MovieProject.ProjectId
                || (assembly.GenerationJobId != retryOfJobId && assembly.GenerationJobId != allowedLinkedGenerationJobId)
                || !string.Equals(assembly.RequestFingerprint, assemblyInput.RequestFingerprint, StringComparison.Ordinal)
                || !string.Equals(assembly.IdempotencyKey, assemblyInput.IdempotencyKey, StringComparison.Ordinal))
                throw new GenerationJobValidationException("MOVIE_ASSEMBLY_TARGET_INVALID", "The final assembly target is invalid or already claimed.");
            if (assembly.MovieProject.CreatedByUserId != userId && (movieCollaboration is null || !await movieCollaboration.HasPermissionAsync(userId, assembly.MovieProjectId, MoviePermissions.FinalApproval, cancellationToken)))
                throw new GenerationJobForbiddenException();
            return assembly;
        }
        if (!isQuickMovie && !string.Equals(request.JobType.Trim(), GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
            throw new GenerationJobValidationException("MOVIE_JOB_TARGET_INVALID", "Movie jobs must be created through a validated movie clip target.");

        MovieGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(request.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null || input.MovieProjectId == Guid.Empty || input.MovieClipId == Guid.Empty || (!isQuickMovie && input.MovieSceneId == Guid.Empty))
            throw new GenerationJobValidationException("MOVIE_JOB_TARGET_INVALID", "The movie job target is invalid.");

        var clip = db.MovieClips.Local.FirstOrDefault(item => item.Id == input.MovieClipId)
            ?? await db.MovieClips
                .Include(item => item.MovieProject)
                .FirstOrDefaultAsync(item => item.Id == input.MovieClipId, cancellationToken);
        var movieProject = clip is null
            ? null
            : clip.MovieProject ?? await db.MovieProjects.FirstOrDefaultAsync(
                item => item.Id == clip.MovieProjectId, cancellationToken);
        if (clip is null || movieProject is null || clip.MovieProjectId != input.MovieProjectId || movieProject.WorkspaceId != request.WorkspaceId
            || (isQuickMovie ? input.Operation != MovieStudioOperations.QuickMovie || input.MovieSceneId.HasValue || input.MovieShotId.HasValue
                : input.Operation != MovieStudioOperations.SceneClip || clip.MovieSceneId != input.MovieSceneId || clip.MovieShotId != input.MovieShotId)
            || request.ProjectId != movieProject.ProjectId
            || (clip.GenerationJobId is not null && clip.GenerationJobId != allowedLinkedGenerationJobId))
            throw new GenerationJobValidationException("MOVIE_JOB_TARGET_INVALID", "The movie job target does not belong to the selected project or is no longer available.");
        if (movieProject.CreatedByUserId != userId && (movieCollaboration is null || !await movieCollaboration.HasPermissionAsync(userId, clip.MovieProjectId, MoviePermissions.Generate, cancellationToken)))
            throw new GenerationJobForbiddenException();
        return null;
    }

    private async Task ValidateMovieDialogueVoiceJobTargetAsync(Guid userId, CreateGenerationJobRequest request, CancellationToken cancellationToken)
    {
        MovieDialogueVoiceInput? input;
        try { input = JsonSerializer.Deserialize<MovieDialogueVoiceInput>(request.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null || input.MovieProjectId == Guid.Empty || input.MovieClipId == Guid.Empty || input.MovieDialogueLineId == Guid.Empty || input.MovieDialogueTakeId == Guid.Empty)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieDialogueVoiceRequestInvalid, "The dialogue voice target is invalid.");
        var clip = await db.MovieClips.Include(item => item.MovieProject).SingleOrDefaultAsync(item => item.Id == input.MovieClipId, cancellationToken);
        var line = await db.MovieDialogueLines.SingleOrDefaultAsync(item => item.Id == input.MovieDialogueLineId && item.MovieClipId == input.MovieClipId, cancellationToken);
        var take = await db.MovieDialogueTakes.SingleOrDefaultAsync(item => item.Id == input.MovieDialogueTakeId && item.MovieDialogueLineId == input.MovieDialogueLineId, cancellationToken);
        if (clip is null || line is null || take is null || clip.MovieProjectId != input.MovieProjectId || clip.MovieProject.WorkspaceId != request.WorkspaceId
            || request.ProjectId != clip.MovieProject.ProjectId || take.GenerationJobId is not null || take.Status != MovieDialogueTakeStatuses.Planned)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieDialogueVoiceRequestInvalid, "The dialogue voice target is no longer available.");
        if (clip.MovieProject.CreatedByUserId != userId && (movieCollaboration is null || !await movieCollaboration.HasPermissionAsync(userId, clip.MovieProjectId, MoviePermissions.Generate, cancellationToken)))
            throw new GenerationJobForbiddenException();
    }

    private async Task ValidateMovieSoundJobTargetAsync(
        Guid userId,
        CreateGenerationJobRequest request,
        CancellationToken cancellationToken,
        Guid? retryOfJobId = null,
        Guid? existingJobId = null)
    {
        MovieSoundGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieSoundGenerationInput>(request.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null || input.MovieProjectId == Guid.Empty || input.MovieSoundTrackId == Guid.Empty)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieSoundRequestInvalid, "The movie sound target is invalid.");
        if (request.InternalMovieSoundTrackPublicationTarget is { } publicationTarget
            && (retryOfJobId.HasValue || publicationTarget.MovieSoundTrackId != input.MovieSoundTrackId))
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieSoundRequestInvalid, "The movie sound publication target does not match the validated job input.");

        var track = await db.MovieSoundTracks
            .Include(item => item.MovieProject)
            .FirstOrDefaultAsync(item => item.Id == input.MovieSoundTrackId, cancellationToken);
        if (track is null || track.MovieProjectId != input.MovieProjectId || track.MovieProject.WorkspaceId != request.WorkspaceId
            || track.MovieSceneId != input.MovieSceneId || track.MovieShotId != input.MovieShotId
            || request.ProjectId != track.MovieProject.ProjectId)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieSoundRequestInvalid, "The movie sound target is no longer available.");

        var sourceOwnsFailedTrack = retryOfJobId.HasValue
            && track.GenerationJobId == retryOfJobId
            && track.AssetId is null
            && (track.Status == MovieSoundStatuses.Failed || track.Status == MovieSoundStatuses.Cancelled)
            && await db.GenerationJobs.AsNoTracking().AnyAsync(source => source.Id == retryOfJobId.Value
                && source.WorkspaceId == request.WorkspaceId
                && source.ProjectId == request.ProjectId
                && source.JobType == request.JobType.Trim()
                && source.InputJson == request.InputJson
                && (source.Status == GenerationJobStatus.Failed || source.Status == GenerationJobStatus.Cancelled), cancellationToken);
        // Replaying an already-created retry is read-only and remains idempotent even
        // after a later retry has transferred the track to a descendant job.
        var existingRetryReplayMatchesRequest = retryOfJobId.HasValue
            && existingJobId.HasValue
            && await db.GenerationJobs.AsNoTracking().AnyAsync(existing => existing.Id == existingJobId.Value
                && existing.CreatedByUserId == userId
                && existing.RetryOfJobId == retryOfJobId.Value
                && existing.WorkspaceId == request.WorkspaceId
                && existing.ProjectId == request.ProjectId
                && existing.JobType == request.JobType.Trim()
                && existing.InputJson == request.InputJson, cancellationToken);
        var validOwner = retryOfJobId.HasValue
            ? sourceOwnsFailedTrack || existingRetryReplayMatchesRequest
            : track.GenerationJobId is null;
        if (!validOwner)
            throw new GenerationJobValidationException(GenerationJobErrorCodes.MovieSoundRequestInvalid, "The movie sound target is already owned or is not linked to this failed retry source.");
        if (track.CreatedByUserId != userId && (movieCollaboration is null || !await movieCollaboration.HasPermissionAsync(userId, track.MovieProjectId, MoviePermissions.Generate, cancellationToken)))
            throw new GenerationJobForbiddenException();
    }

    public async Task<GenerationJob?> GetAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = await db.GenerationJobs.AsNoTracking().Include(item => item.Outputs).FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);
        if (job is null || !await access.IsMemberAsync(userId, job.WorkspaceId, cancellationToken) || IsPrivateExecutionRecord(job, userId)) return null;
        if (MovieJobAccess.IsMovie(job.JobType))
        {
            var visible = await MovieJobAccess.WithPermissionAsync(db, db.GenerationJobs.Where(item => item.Id == jobId),
                userId, MoviePermissions.View, cancellationToken, job);
            if (!await visible.AnyAsync(cancellationToken)) return null;
        }
        return job;
    }

    public async Task<GenerationJobPublishedReadModel?> GetPublishedAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default)
    {
        // Authorization stays exactly where it was: the availability half below only ever runs on a
        // job this caller has already been allowed to read.
        var job = await GetAsync(userId, jobId, cancellationToken);
        if (job is null) return null;
        return new GenerationJobPublishedReadModel(job, await ReadPublishedRepresentationAvailabilityAsync(userId, job, cancellationToken));
    }

    /// <summary>
    /// Answers every rendition the published <c>ResultJson</c> snapshot advertises with the answer the
    /// download route would give <em>this</em> viewer right now, in ONE projected query regardless of
    /// how many renditions the snapshot names (issue #1049: the snapshot is baked at completion and is
    /// never rewritten, so after a retention prune it still promises a download the route refuses with
    /// <c>409 ASSET_FILE_UNAVAILABLE</c>).
    ///
    /// The answer comes from <see cref="AssetService.CanDownloadRepresentation"/>, the same predicate
    /// <c>AssetService.GetDownloadAsync</c> enforces and <c>AssetContractMapper.ToDto</c> reports, so
    /// the studio half of the contract cannot advertise a rendition the route refuses. File status is
    /// only one of its three branches: a Ready file the viewer may not read (conversation-scoped or
    /// non-shared) and a Ready document rendition whose stored metadata disagrees with the file are
    /// both refusals, and the studio views have to withdraw for them exactly as the library lane does
    /// (#1041 / #1092 invariant, applied to the studio path it did not cover).
    ///
    /// The set is bounded by construction: the identities come from this authorized job's snapshot and
    /// nothing else is asked for, only the columns the shared predicate reads are projected (no bytes,
    /// storage keys, hashes or neighbouring rows), and each identity is additionally pinned to the
    /// authorized job's own workspace so a stale or foreign identity inside a snapshot fails closed
    /// instead of reporting another workspace's file state.
    ///
    /// Returns <c>null</c> when the snapshot advertises no rendition at all, which leaves the served
    /// contract byte-for-byte unchanged; a job that promises downloads gets a complete, fail-closed
    /// answer for each of them.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, bool>?> ReadPublishedRepresentationAvailabilityAsync(Guid userId, GenerationJob job, CancellationToken cancellationToken)
    {
        var advertised = GenerationJobContractMapper.AdvertisedRepresentationIds(job.ResultJson);
        if (advertised.Count == 0) return null;
        var advertisedIds = advertised.ToList();
        var workspaceId = job.WorkspaceId;
        var rows = await db.AssetRepresentations.AsNoTracking()
            .Where(representation => advertisedIds.Contains(representation.Id)
                && representation.Asset.WorkspaceId == workspaceId)
            .Select(representation => new
            {
                representation.Id,
                representation.AssetId,
                representation.StoredFileId,
                representation.RepresentationType,
                representation.FileName,
                RepresentationContentType = representation.ContentType,
                representation.SizeBytes,
                AssetWorkspaceId = representation.Asset.WorkspaceId,
                AssetType = representation.Asset.AssetType,
                // StoredFile is a required relationship (inner join), so these are always present in
                // a returned row; Project is optional, hence the explicit null branch that EF can
                // translate to a CASE instead of dereferencing a missing join partner.
                FileId = representation.StoredFile.Id,
                FileStatus = representation.StoredFile.Status,
                FileWorkspaceId = representation.StoredFile.WorkspaceId,
                FileUserId = representation.StoredFile.UserId,
                FileProjectId = representation.StoredFile.ProjectId,
                FileConversationId = representation.StoredFile.ConversationId,
                FileProjectWorkspaceId = representation.StoredFile.Project == null
                    ? (Guid?)null
                    : representation.StoredFile.Project.WorkspaceId,
                FileContentType = representation.StoredFile.ContentType,
                FileExtension = representation.StoredFile.Extension,
                FileSizeBytes = representation.StoredFile.SizeBytes,
            })
            .ToListAsync(cancellationToken);

        // Seeded unavailable, then confirmed from the loaded state: an advertised rendition whose row
        // is gone entirely, and one whose stored file row is gone, is a rendition the route cannot
        // serve either, so both stay false.
        var availability = new Dictionary<Guid, bool>(advertisedIds.Count);
        foreach (var id in advertisedIds) availability[id] = false;
        foreach (var row in rows)
        {
            // Rebuilt from the projection rather than loaded as tracked graph entities: the predicate
            // reads exactly these members, and only its own answer leaves this method.
            var asset = new Asset { Id = row.AssetId, WorkspaceId = row.AssetWorkspaceId, AssetType = row.AssetType };
            var representation = new AssetRepresentation
            {
                Id = row.Id,
                AssetId = row.AssetId,
                StoredFileId = row.StoredFileId,
                RepresentationType = row.RepresentationType,
                FileName = row.FileName,
                ContentType = row.RepresentationContentType,
                SizeBytes = row.SizeBytes,
            };
            var file = new StoredFile
            {
                Id = row.FileId,
                WorkspaceId = row.FileWorkspaceId,
                UserId = row.FileUserId,
                ProjectId = row.FileProjectId,
                ConversationId = row.FileConversationId,
                Project = row.FileProjectWorkspaceId is null
                    ? null
                    : new Project { Id = row.FileProjectId ?? Guid.Empty, WorkspaceId = row.FileProjectWorkspaceId.Value },
                Status = row.FileStatus,
                ContentType = row.FileContentType,
                Extension = row.FileExtension,
                SizeBytes = row.FileSizeBytes,
            };
            availability[row.Id] = AssetService.CanDownloadRepresentation(asset, representation, file, userId);
        }
        return availability;
    }

    public async Task<GenerationJobListDto?> ListAsync(Guid userId, GenerationJobFilter filter, CancellationToken cancellationToken = default)
    {
        if (!await access.IsMemberAsync(userId, filter.WorkspaceId, cancellationToken)) return null;
        var page = ApiPagination.NormalizePage(filter.Page);
        var pageSize = ApiPagination.NormalizePageSize(filter.PageSize);
        // Keep list visibility on the same SQL-translatable policy as the Activity Center and
        // project overview, including provider-specific deterministic JobType folding.
        var query = db.GenerationJobs.AsNoTracking().Where(job => job.WorkspaceId == filter.WorkspaceId);
        if (filter.Status.HasValue) query = query.Where(job => job.Status == filter.Status.Value);
        if (!string.IsNullOrWhiteSpace(filter.JobType)) query = query.Where(job => job.JobType == filter.JobType);
        if (!string.IsNullOrWhiteSpace(filter.JobType) && !MovieJobAccess.IsMovie(filter.JobType))
        {
            if (filter.ProjectId.HasValue) query = query.Where(job => job.ProjectId == filter.ProjectId);
            query = CreatorPrivacyFence.VisibleToMember(query, userId, db.Database.ProviderName);
        }
        else
        {
            query = await CreatorPrivacyFence.VisibleJobsAsync(db, query, userId, cancellationToken, filter.ProjectId);
        }
        var totalCount = await query.CountAsync(cancellationToken);
        var jobs = await query.Include(job => job.Outputs)
            .OrderByDescending(job => job.CreatedAt)
            .ThenByDescending(job => job.Id)
            .Skip(ApiPagination.GetOffset(page, pageSize))
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        return new GenerationJobListDto(jobs.Select(GenerationJobContractMapper.ToDto).ToArray(), page, pageSize, totalCount, (int)Math.Ceiling(totalCount / (double)pageSize));
    }

    public async Task<GenerationJobCancelResult> CancelAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);
        if (job is null) return GenerationJobCancelResult.NotFound;
        if (!await access.IsMemberAsync(userId, job.WorkspaceId, cancellationToken) || IsPrivateExecutionRecord(job, userId)) return GenerationJobCancelResult.Forbidden;
        var cancellable = db.GenerationJobs.Where(item => item.Id == jobId);
        if (MovieJobAccess.IsMovie(job.JobType))
        {
            cancellable = await MovieJobAccess.WithPermissionAsync(db, cancellable, userId,
                MovieJobAccess.ControlPermission(job.JobType), cancellationToken, job);
            if (!await cancellable.AnyAsync(cancellationToken)) return GenerationJobCancelResult.Forbidden;
        }
        var isMovieClip = string.Equals(job.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase);
        var movieVideo = MovieVideoBudgetAttempt.IsVideoJob(job.JobType);
        await using var cancellationTransaction = movieVideo && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var now = DateTime.UtcNow;
        var immediate = await cancellable
            .Where(item => item.Status == GenerationJobStatus.Pending || item.Status == GenerationJobStatus.Queued)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, GenerationJobStatus.Cancelled)
                .SetProperty(item => item.ErrorCode, CancellationCode(job))
                .SetProperty(item => item.ErrorMessage, "The job was cancelled.")
                .SetProperty(item => item.ProgressPercent, 0)
                .SetProperty(item => item.CancelledAt, now), cancellationToken);
        if (immediate > 0)
        {
            if (GenerationJobTypes.MovieTypes.Contains(job.JobType))
            {
                if (string.Equals(job.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase))
                    await db.MovieAssemblies.Where(item => item.GenerationJobId == job.Id)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieAssemblyStatuses.Cancelled).SetProperty(item => item.LastErrorCode, GenerationJobErrorCodes.MovieAssemblyCancelled).SetProperty(item => item.UpdatedAt, now), cancellationToken);
                else
                    await db.MovieClips.Where(clip => clip.GenerationJobId == job.Id)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(clip => clip.Status, MovieClipStatuses.Cancelled).SetProperty(clip => clip.UpdatedAt, now), cancellationToken);
            }
            if (isMovieClip)
            {
                // A user-editable take reference alone cannot authorize a side effect on another
                // shot. Only cancel the active take on the clip this job actually owns.
                await db.MovieTakes.Where(take => take.GenerationJobId == job.Id
                        && (take.Status == MovieTakeStatuses.Queued || take.Status == MovieTakeStatuses.Planned
                            || take.Status == MovieTakeStatuses.Running || take.Status == MovieTakeStatuses.LegacyDraft
                            || take.Status == MovieTakeStatuses.LegacyGenerating)
                        && db.MovieClips.Any(clip => clip.Id == take.MovieClipId && clip.GenerationJobId == job.Id
                            && clip.MovieShotId == take.MovieShotId))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(take => take.Status, MovieTakeStatuses.Cancelled)
                        .SetProperty(take => take.StatusChangedAt, now)
                        .SetProperty(take => take.StatusChangedByUserId, userId)
                        .SetProperty(take => take.UpdatedAt, now), cancellationToken);
            }
            if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(job.JobType))
                await db.MovieDialogueTakes.Where(take => take.GenerationJobId == job.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(take => take.Status, MovieDialogueTakeStatuses.Cancelled).SetProperty(take => take.UpdatedAt, now), cancellationToken);
            if (GenerationJobTypes.MovieSoundTypes.Contains(job.JobType))
                await db.MovieSoundTracks.Where(track => track.GenerationJobId == job.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(track => track.Status, MovieSoundStatuses.Cancelled).SetProperty(track => track.UpdatedAt, now), cancellationToken);
            if (movieVideo)
            {
                // The job may have been requeued with a new ownership token while this request was waiting.
                var cancelledJob = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == job.Id, cancellationToken);
                var provenNotDispatched = await MovieVideoBudgetAttempt.CompleteOwnedAsync(db, budget, cancelledJob,
                    CancellationCode(job), cancellationToken);
                var unresolved = await db.GenerationProviderAttempts.AsNoTracking()
                    .Where(row => row.GenerationJobId == job.Id
                        && row.Status != GenerationProviderAttemptStatus.NotDispatched
                        && row.Status != GenerationProviderAttemptStatus.Rejected
                        && row.ResultClassification != GenerationBudgetService.MovieNotSubmitted)
                    .OrderByDescending(row => row.AttemptNumber)
                    .Take(2)
                    .ToListAsync(cancellationToken);
                if (!provenNotDispatched && unresolved.Count > 0)
                {
                    foreach (var attempt in unresolved.Where(row => row.Status == GenerationProviderAttemptStatus.Started))
                        await budget.CompleteAttemptAsync(attempt, null, false,
                            GenerationProviderAttemptStatus.SpendPending, CancellationCode(job), cancellationToken);
                    var heldReservation = await usage.BeginAsync(cancelledJob, cancellationToken: cancellationToken);
                    heldReservation.FailureCode = CancellationCode(job);
                    await db.SaveChangesAsync(cancellationToken);
                }
                else
                {
                    await CancelUsageAsync(job, CancellationCode(job), cancellationToken);
                }
                // Mark the exact provider execution only after the attempt is either
                // proven not dispatched or durably held as SpendPending in this transaction.
                if (movieExecutions is not null)
                    await movieExecutions.ScheduleCancellationAsync(job.Id, cancellationToken);
            }
            else
            {
                await CancelUsageAsync(job, CancellationCode(job), cancellationToken);
            }
            if (cancellationTransaction is not null) await cancellationTransaction.CommitAsync(cancellationToken);
            if (movieVideo && movieExecutions is not null) await movieExecutions.TryCancelPendingAsync(job.Id, CancellationToken.None);
            return GenerationJobCancelResult.Cancelled;
        }

        var running = await cancellable
            .Where(item => item.Id == jobId && item.Status == GenerationJobStatus.Running)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.CancellationRequested, true), cancellationToken);
        if (cancellationTransaction is not null) await cancellationTransaction.CommitAsync(cancellationToken);
        return running > 0 ? GenerationJobCancelResult.CancellationRequested : GenerationJobCancelResult.Conflict;
    }

    // Execution records that describe creator-private output must not disclose the output's
    // identifiers. Research records embed report text derived from private uploads; unscoped
    // Presentation exports and Social posts also carry creator-private result data. Project-scoped
    // Presentation and Social jobs keep the intentional workspace-sharing surface.
    private static bool IsPrivateExecutionRecord(GenerationJob job, Guid userId) =>
        job.CreatedByUserId != userId
        && (string.Equals(job.JobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)
            || IsUnscopedPresentationExportRecord(job)
            || IsUnscopedSocialRecord(job));

    private static bool IsUnscopedPresentationExportRecord(GenerationJob job) =>
        string.Equals(job.JobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase)
        && job.ProjectId is null;

    private static bool IsUnscopedSocialRecord(GenerationJob job) =>
        string.Equals(job.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
        && job.ProjectId is null;

    private async Task CancelUsageAsync(GenerationJob job, string code, CancellationToken cancellationToken)
    {
        var attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJobId == job.Id)
            .OrderBy(attempt => attempt.AttemptNumber)
            .ToListAsync(cancellationToken);
        foreach (var attempt in attempts.Where(item => item.Status != GenerationProviderAttemptStatus.NotDispatched
                    && item.Status != GenerationProviderAttemptStatus.Rejected
                    && item.ResultClassification != GenerationBudgetService.MovieNotSubmitted))
        {
            if (ProviderSpendReceiptValidation.IsPersistedAndValid(attempt)) continue;
            if (MovieVideoBudgetAttempt.IsVideoJob(job.JobType)
                && await MovieVideoBudgetAttempt.IsProvenUnsubmittedAsync(db, job, attempt, cancellationToken))
            {
                await budget.CompleteAttemptAsync(attempt, null, false,
                    GenerationProviderAttemptStatus.NotDispatched, code, cancellationToken);
                continue;
            }

            var verified = await budget.VerifyProviderSpendReceiptAsync(job, attempt, null, cancellationToken);
            if (verified is null
                || !await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                    attempt, verified, GenerationProviderAttemptStatus.Cancelled, code, cancellationToken))
                continue;
        }

        attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJobId == job.Id)
            .OrderBy(attempt => attempt.AttemptNumber)
            .ToListAsync(cancellationToken);
        var unresolved = attempts.Any(attempt => attempt.Status != GenerationProviderAttemptStatus.NotDispatched
            && attempt.Status != GenerationProviderAttemptStatus.Rejected
            && attempt.ResultClassification != GenerationBudgetService.MovieNotSubmitted
            && !ProviderSpendReceiptValidation.IsPersistedAndValid(attempt));
        var settled = attempts.Where(attempt => attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                && attempt.Status != GenerationProviderAttemptStatus.Rejected
                && attempt.ResultClassification != GenerationBudgetService.MovieNotSubmitted)
            .ToArray();
        var transaction = await usage.BeginAsync(job, cancellationToken: cancellationToken);
        if (unresolved)
        {
            // A cancelled job may still have an unresolved paid operation. Preserve the
            // durable reservation and block retries rather than interpreting cancellation
            // or adapter metadata as no-spend evidence.
            transaction.FailureCode = code;
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        if (settled.Length > 0)
        {
            var representative = settled[^1];
            var receipt = ReceiptFromPersistedAttempt(representative);
            var totalFinalCost = settled.Sum(attempt => attempt.ActualProviderCostUsd.GetValueOrDefault());
            var verifiedUsage = ProviderSpendReceiptValidation.WithVerifiedCost(null, representative, receipt, totalFinalCost);
            await usage.CancelAsync(transaction, code, verifiedUsage, cancellationToken);
            return;
        }
        await usage.CancelAsync(transaction, code, cancellationToken);
    }

    private static string CancellationCode(GenerationJob job) =>
        GenerationJobTypes.MovieDialogueVoiceTypes.Contains(job.JobType)
            ? GenerationJobErrorCodes.MovieDialogueVoiceCancelled
            : GenerationJobTypes.MovieTypes.Contains(job.JobType)
            ? GenerationJobErrorCodes.MovieCancelled
            : GenerationJobTypes.MovieSoundTypes.Contains(job.JobType)
                ? GenerationJobErrorCodes.MovieSoundCancelled
            : string.Equals(job.JobType, GenerationJobTypes.ImageGenerate, StringComparison.OrdinalIgnoreCase)
            ? GenerationJobErrorCodes.ImageCancelled
            : string.Equals(job.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase)
                ? GenerationJobErrorCodes.DocumentCancelled
                : string.Equals(job.JobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase)
                    ? GenerationJobErrorCodes.PresentationCancelled
                    : string.Equals(job.JobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)
                        ? GenerationJobErrorCodes.ResearchCancelled
                        : string.Equals(job.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
                            ? GenerationJobErrorCodes.SocialCancelled
                            : string.Equals(job.JobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase)
            ? GenerationJobErrorCodes.MusicCancelled
            : string.Equals(job.JobType, GenerationJobTypes.VoiceGenerate, StringComparison.OrdinalIgnoreCase)
                ? GenerationJobErrorCodes.VoiceCancelled
                : GenerationJobErrorCodes.Cancelled;

    public async Task<GenerationJob> CreatePendingMovieProductionAsync(
        Guid userId,
        CreateGenerationJobRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default,
        string? requestId = null)
    {
        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        if (normalizedKey is null)
            throw new GenerationJobValidationException("IDEMPOTENCY_KEY_REQUIRED", "An idempotency key is required for approved movie production.");

        var requestedJobType = request.JobType?.Trim();
        if (string.IsNullOrWhiteSpace(requestedJobType) || !GenerationJobTypes.Supported.Contains(requestedJobType))
            throw new GenerationJobValidationException(GenerationJobErrorCodes.TypeNotSupported, "This job type is not available.");
        if (!string.Equals(requestedJobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
            throw new GenerationJobValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "Deferred publication is only available for approved movie production clips.");
        if (!await access.IsMemberAsync(userId, request.WorkspaceId, cancellationToken))
            throw new GenerationJobForbiddenException();
        if (request.ProjectId.HasValue && !await db.Projects.AnyAsync(project => project.Id == request.ProjectId && project.WorkspaceId == request.WorkspaceId, cancellationToken))
            throw new GenerationJobValidationException("PROJECT_NOT_IN_WORKSPACE", "The selected project is not in this workspace.");

        var estimate = ValidatePendingMovieProductionEstimate(request);

        MovieGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(request.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null
            || !string.Equals(input.Operation, MovieStudioOperations.SceneClip, StringComparison.OrdinalIgnoreCase)
            || !input.MovieSceneId.HasValue || input.MovieSceneId.Value == Guid.Empty
            || !input.MovieShotId.HasValue || input.MovieShotId.Value == Guid.Empty
            || !input.SourceProductionVersionId.HasValue || input.SourceProductionVersionId.Value == Guid.Empty)
            throw new GenerationJobValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved movie production target is invalid.");

        var sourceIsApprovedForShot = await db.MovieProductionVersions.AsNoTracking().AnyAsync(source =>
            source.Id == input.SourceProductionVersionId.Value
            && source.MovieShotId == input.MovieShotId.Value
            && source.Status == MovieProductionVersionStatuses.Approved
            && source.MovieShot.Scene.Id == input.MovieSceneId.Value
            && source.MovieShot.Scene.MovieProjectId == input.MovieProjectId
            && source.MovieShot.Scene.MovieProject.WorkspaceId == request.WorkspaceId
            && source.MovieShot.Scene.MovieProject.ProjectId == request.ProjectId,
            cancellationToken);
        if (!sourceIsApprovedForShot)
            throw new GenerationJobValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved movie production source is no longer available.");

        var normalizedJobType = GenerationJobTypes.Supported.First(type => string.Equals(type, requestedJobType, StringComparison.OrdinalIgnoreCase));
        var normalizedTitle = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        GenerationJob? retryOf = null;
        if (request.InternalRetryOfJobId is { } retryOfJobId)
        {
            retryOf = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(
                item => item.Id == retryOfJobId, cancellationToken);
            var retryMarker = retryOf is null
                ? (HasMarker: false, IsApprovedMovieProduction: false)
                : GenerationJobPublicationContract.ReadMarker(retryOf.InputJson);
            if (retryOf is null
                || retryOf.WorkspaceId != request.WorkspaceId
                || !string.Equals(retryOf.JobType, normalizedJobType, StringComparison.OrdinalIgnoreCase)
                || retryOf.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled)
                || !retryMarker.HasMarker || !retryMarker.IsApprovedMovieProduction)
                throw new GenerationJobValidationException(
                    "RETRY_SOURCE_NOT_FOUND",
                    "The approved movie production retry source is not available.");
        }
        var inputJson = GenerationJobPublicationContract.AddApprovedMovieProductionMarker(request.InputJson, normalizeMovieClipId: false);
        var fingerprintInputJson = GenerationJobPublicationContract.AddApprovedMovieProductionMarker(request.InputJson, normalizeMovieClipId: true);
        var requestFingerprint = ComputePendingMovieProductionFingerprint(
            request, normalizedJobType, normalizedTitle, fingerprintInputJson);

        // Keep Movie admission on the same transaction/lock order as CreateAsync: begin the
        // transaction, lock the authenticated user's row, recheck idempotency, evaluate the
        // shared cap, then persist the pending job and durable reservation before commit.
        await using var admissionTransaction = SerializesBudgetAdmission && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (SerializesBudgetAdmission)
            await LockBudgetAdmissionAsync(userId, request.WorkspaceId, request.ProjectId, cancellationToken);

        var existing = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(
            item => item.CreatedByUserId == userId && item.IdempotencyKey == normalizedKey,
            cancellationToken);
        await ValidateMovieJobTargetAsync(
            userId,
            request,
            cancellationToken,
            allowedLinkedGenerationJobId: request.InternalGenerationJobId ?? existing?.Id);
        if (existing is not null)
        {
            var existingMarker = GenerationJobPublicationContract.ReadMarker(existing.InputJson);
            if (!string.Equals(existing.RequestFingerprint, requestFingerprint, StringComparison.Ordinal)
                || !existingMarker.HasMarker || !existingMarker.IsApprovedMovieProduction)
                throw new GenerationJobValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different generation request.");
            if (admissionTransaction is not null)
                await admissionTransaction.CommitAsync(cancellationToken);
            return existing;
        }

        var preflight = await costGuardrails.EvaluateAsync(
            userId,
            request.WorkspaceId,
            request.ProjectId,
            estimate,
            request.ConfirmationAccepted,
            cancellationToken);
        if (!preflight.Allowed)
            throw new GenerationJobValidationException(preflight.RejectionCode ?? "GENERATION_COST_CAP_EXCEEDED", preflight.RejectionMessage ?? "This generation exceeds a configured safety limit.");
        if (preflight.ConfirmationRequired && !request.ConfirmationAccepted)
            throw new GenerationJobValidationException("GENERATION_CONFIRMATION_REQUIRED", "Explicit confirmation is required before queueing this generation.");

        requestId ??= httpContextAccessor.HttpContext?.TraceIdentifier;
        var now = DateTime.UtcNow;
        var job = new GenerationJob
        {
            Id = request.InternalGenerationJobId is { } preallocatedId && preallocatedId != Guid.Empty
                ? preallocatedId
                : Guid.NewGuid(),
            WorkspaceId = request.WorkspaceId,
            ProjectId = request.ProjectId,
            CreatedByUserId = userId,
            JobType = normalizedJobType,
            Status = GenerationJobStatus.Pending,
            Title = normalizedTitle,
            InputJson = inputJson,
            IdempotencyKey = normalizedKey,
            RequestFingerprint = requestFingerprint,
            RequestId = requestId,
            RetryOfJobId = request.InternalRetryOfJobId,
            RetryCount = retryOf is null ? 0 : retryOf.RetryCount + 1,
            EstimatedProviderCostUsd = request.EstimatedProviderCostUsd,
            EstimatedProviderCostKnown = request.EstimatedProviderCostUsd.HasValue,
            CostEstimateJson = request.InternalCostEstimateJson ?? request.InternalCostEstimate?.ToJson(),
            ProgressPercent = 0,
            CreatedAt = now,
        };
        db.GenerationJobs.Add(job);

        var transaction = admissionTransaction ?? db.Database.CurrentTransaction;
        var ownsTransaction = admissionTransaction is not null || transaction is null;
        if (transaction is null)
            transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await using var creationTransaction = admissionTransaction is null && ownsTransaction ? transaction : null;
        try
        {
            var targetClip = db.MovieClips.Local.FirstOrDefault(item => item.Id == input.MovieClipId)
                ?? await db.MovieClips.FirstOrDefaultAsync(item => item.Id == input.MovieClipId, cancellationToken);
            if (targetClip is null
                || (targetClip.GenerationJobId is not null && targetClip.GenerationJobId != job.Id))
                throw new GenerationJobValidationException(
                    "MOVIE_PRODUCTION_TARGET_INVALID",
                    "The approved movie production clip is no longer available.");
            targetClip.GenerationJobId = job.Id;

            // The orchestrator stages the clip, continuity snapshot, production version, and
            // transition in this context. Save them atomically with the pending job.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    break;
                }
                catch (DbUpdateException exception) when (attempt < 3
                    && (MovieProductionGenerationOrchestrator.IsVersionNumberUniqueViolation(exception)
                        || MovieProductionGenerationOrchestrator.IsContinuitySnapshotVersionUniqueViolation(exception)))
                {
                    if (MovieProductionGenerationOrchestrator.IsVersionNumberUniqueViolation(exception))
                    {
                        var candidateVersion = db.ChangeTracker.Entries<MovieProductionVersion>()
                            .FirstOrDefault(entry => entry.Entity.GenerationJobId == job.Id)?.Entity
                            ?? throw new InvalidOperationException("The pending approved-render production version was not tracked during version-conflict recovery.");
                        candidateVersion.VersionNumber = (await db.MovieProductionVersions.AsNoTracking()
                            .Where(item => item.MovieShotId == candidateVersion.MovieShotId)
                            .MaxAsync(item => (int?)item.VersionNumber, cancellationToken) ?? 0) + 1;
                    }

                    if (MovieProductionGenerationOrchestrator.IsContinuitySnapshotVersionUniqueViolation(exception))
                    {
                        var candidateSnapshot = db.ChangeTracker.Entries<MovieCharacterContinuitySnapshot>()
                            .FirstOrDefault(entry => entry.Entity.Id == targetClip.ContinuitySnapshotId)?.Entity
                            ?? throw new InvalidOperationException("The pending approved-render continuity snapshot was not tracked during snapshot-version recovery.");
                        var candidateVersion = db.ChangeTracker.Entries<MovieProductionVersion>()
                            .FirstOrDefault(entry => entry.Entity.GenerationJobId == job.Id)?.Entity
                            ?? throw new InvalidOperationException("The pending approved-render production version was not tracked during snapshot-version recovery.");
                        candidateSnapshot.Version = (await db.MovieCharacterContinuitySnapshots.AsNoTracking()
                            .Where(item => item.MovieProjectId == candidateSnapshot.MovieProjectId
                                && item.MovieSceneId == candidateSnapshot.MovieSceneId
                                && item.MovieShotId == candidateSnapshot.MovieShotId)
                            .MaxAsync(item => (int?)item.Version, cancellationToken) ?? 0) + 1;
                        targetClip.ContinuitySnapshotVersion = candidateSnapshot.Version;
                        candidateVersion.ContinuitySnapshotVersion = candidateSnapshot.Version;
                        candidateVersion.ContinuitySnapshotReferenceJson = JsonSerializer.Serialize(new
                        {
                            snapshotId = candidateSnapshot.Id,
                            candidateSnapshot.Version,
                            candidateSnapshot.SnapshotHash,
                        });
                    }
                }
            }
            await usage.BeginAsync(job, request.EstimatedProviderCostUsd, cancellationToken);
            if (ownsTransaction) await transaction.CommitAsync(cancellationToken);
            return job;
        }
        catch (DbUpdateException) when (normalizedKey is not null && ownsTransaction)
        {
            try { await transaction.RollbackAsync(CancellationToken.None); }
            catch { /* A commit may already have completed; the caller performs durable read-back. */ }
            db.Entry(job).State = EntityState.Detached;
            var collisionExisting = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(
                item => item.CreatedByUserId == userId && item.IdempotencyKey == normalizedKey,
                cancellationToken);
            if (collisionExisting is null) throw;
            var existingMarker = GenerationJobPublicationContract.ReadMarker(collisionExisting.InputJson);
            if (!string.Equals(collisionExisting.RequestFingerprint, requestFingerprint, StringComparison.Ordinal)
                || !existingMarker.HasMarker || !existingMarker.IsApprovedMovieProduction)
                throw new GenerationJobValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different generation request.");
            return collisionExisting;
        }
        catch
        {
            if (ownsTransaction)
            {
                try { await transaction.RollbackAsync(CancellationToken.None); }
                catch { /* Preserve the persistence exception after an uncertain commit. */ }
            }
            db.Entry(job).State = EntityState.Detached;
            throw;
        }
    }

    public async Task<GenerationJob?> PublishPendingMovieProductionAsync(
        Guid userId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var job = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);
        if (job is null || job.CreatedByUserId != userId
            || !await access.IsMemberAsync(userId, job.WorkspaceId, cancellationToken))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return null;
        }

        var marker = GenerationJobPublicationContract.ReadMarker(job.InputJson);
        if (!marker.HasMarker || !marker.IsApprovedMovieProduction
            || !string.Equals(job.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
            throw new GenerationJobValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved movie production job is invalid.");

        if (job.Status is GenerationJobStatus.Cancelled or GenerationJobStatus.Failed)
        {
            await transaction.CommitAsync(cancellationToken);
            return job;
        }

        if (!await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(db, job, cancellationToken))
            throw new GenerationJobValidationException(GenerationJobPublicationContract.LinkageIncompleteErrorCode, "The approved movie production links are not durably complete.");

        if (job.Status == GenerationJobStatus.Pending)
            await queue.EnqueueAsync(job.Id, cancellationToken);
        else if (job.Status is not (GenerationJobStatus.Queued or GenerationJobStatus.Running or GenerationJobStatus.Succeeded))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return null;
        }

        var published = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == job.Id, cancellationToken);
        if (published is null)
            throw new GenerationJobValidationException("MOVIE_PRODUCTION_TARGET_INVALID", "The approved movie production job is no longer available.");

        await transaction.CommitAsync(cancellationToken);
        return published;
    }

    public async Task<bool> AbortPendingMovieProductionAsync(
        Guid userId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var job = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);
        if (job is null || job.CreatedByUserId != userId
            || !await access.IsMemberAsync(userId, job.WorkspaceId, cancellationToken))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return false;
        }

        var marker = GenerationJobPublicationContract.ReadMarker(job.InputJson);
        if (!marker.HasMarker || !marker.IsApprovedMovieProduction
            || !string.Equals(job.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return false;
        }

        var now = DateTime.UtcNow;
        var cancelled = await db.GenerationJobs
            .Where(item => item.Id == jobId && item.CreatedByUserId == userId && item.Status == GenerationJobStatus.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, GenerationJobStatus.Cancelled)
                .SetProperty(item => item.ErrorCode, GenerationJobErrorCodes.MovieCancelled)
                .SetProperty(item => item.ErrorMessage, "Approved movie production was aborted before publication.")
                .SetProperty(item => item.ProgressPercent, 0)
                .SetProperty(item => item.CancelledAt, now), cancellationToken);
        if (cancelled == 0)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return false;
        }

        var reservation = await usage.BeginAsync(job, cancellationToken: cancellationToken);
        await usage.CancelAsync(reservation, GenerationJobErrorCodes.MovieCancelled, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal static string ComputePendingMovieProductionFingerprint(
        CreateGenerationJobRequest request,
        string jobType,
        string? title,
        string normalizedInputJson)
    {
        var baseFingerprint = ComputeRequestFingerprint(
            request.WorkspaceId,
            request.ProjectId,
            jobType,
            title,
            normalizedInputJson,
            request.EstimatedProviderCostUsd,
            retryOfJobId: request.InternalRetryOfJobId);
        var trustedEstimateJson = request.InternalCostEstimateJson ?? request.InternalCostEstimate?.ToJson();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            baseFingerprint,
            trustedEstimateJson,
            request.ConfirmationAccepted,
        }))));
    }

    private static GenerationCostEstimate ValidatePendingMovieProductionEstimate(CreateGenerationJobRequest request)
    {
        var estimate = request.InternalCostEstimate;
        if (estimate is null
            || !estimate.IsKnown
            || !estimate.AmountUsd.HasValue
            || !request.EstimatedProviderCostUsd.HasValue
            || !string.Equals(estimate.Currency, UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase))
            throw new GenerationJobValidationException(
                "COST_ESTIMATE_UNKNOWN",
                "Approved movie production requires a known USD cost estimate.");

        var maximumUsd = request.EstimatedProviderCostUsd.Value;
        if (estimate.AmountUsd.Value < 0m || maximumUsd < 0m || estimate.AmountUsd.Value != maximumUsd)
            throw new GenerationJobValidationException(
                "COST_ESTIMATE_UNKNOWN",
                "The approved movie production cost estimate does not match its persisted USD maximum.");

        if (request.InternalCostEstimateJson is not null
            && !PersistedMovieCostEstimateMatches(request.InternalCostEstimateJson, maximumUsd))
            throw new GenerationJobValidationException(
                "COST_ESTIMATE_UNKNOWN",
                "The persisted approved movie cost estimate does not match its USD maximum.");

        return estimate;
    }

    private static bool PersistedMovieCostEstimateMatches(string json, decimal maximumUsd)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(nameof(MovieGenerationCostEstimate.State), out var state)
                && state.ValueKind == JsonValueKind.String
                && string.Equals(state.GetString(), MovieGenerationCostEstimateStates.Estimated, StringComparison.Ordinal)
                && root.TryGetProperty(nameof(MovieGenerationCostEstimate.MaximumAmountUsd), out var maximum)
                && maximum.ValueKind == JsonValueKind.Number
                && maximum.TryGetDecimal(out var persistedMaximumUsd)
                && persistedMaximumUsd == maximumUsd
                && root.TryGetProperty(nameof(MovieGenerationCostEstimate.Currency), out var currency)
                && currency.ValueKind == JsonValueKind.String
                && string.Equals(currency.GetString(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed class GenerationJobValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class GenerationJobForbiddenException : Exception;
public sealed class GenerationNoBillableAssetException(AiUsageMetadata? usage) : Exception
{
    public AiUsageMetadata? Usage { get; } = usage;
}

public sealed class GenerationJobWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<GenerationJobOptions> options,
    ILogger<GenerationJobWorker> logger) : BackgroundService
{
    private const string PoisonJobMessage = "The generation could not be recovered safely. Please try again.";
    private readonly GenerationJobOptions settings = options.Value;
    private readonly string instanceId = Guid.NewGuid().ToString("N");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = Enumerable.Range(0, Math.Max(1, settings.WorkerConcurrency)).Select(index => RunWorkerAsync(index, stoppingToken));
        await Task.WhenAll(workers);
    }

    private async Task RunWorkerAsync(int workerIndex, CancellationToken stoppingToken)
    {
        var schedule = new GenerationJobPollingSchedule(settings);
        var workerId = $"{instanceId}:{workerIndex}";
        var consecutiveFailures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var notifications = scope.ServiceProvider.GetRequiredService<INotificationEventWriter>();
                var usage = scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>();
                var movieExecutions = scope.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>();
                var now = DateTime.UtcNow;
                await TouchWorkerHeartbeatSafelyAsync(db, workerId, workerIndex, null, null, consecutiveFailures, now, stoppingToken);
                if (schedule.RecoveryDue(now))
                {
                    await movieExecutions.TryCancelPendingAsync(null, stoppingToken);
                    await RecoverExpiredClaimsAsync(db, usage, movieExecutions, notifications, scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>(), stoppingToken);
                    schedule.ScheduleNextRecovery(now);
                }
                var job = await ClaimAsync(db, stoppingToken);
                if (job is null)
                {
                    await Task.Delay(schedule.IdleDelay, stoppingToken);
                    continue;
                }
                consecutiveFailures = 0;
                await TouchWorkerHeartbeatSafelyAsync(db, workerId, workerIndex, job.Id, now, consecutiveFailures, now, stoppingToken);
                using (GenerationJobOperationalScope.Begin(logger, job))
                {
                    logger.LogInformation(
                        "Generation job claimed. JobId={JobId}; WorkspaceId={WorkspaceId}; JobType={JobType}; RequestId={RequestId}; RetryCount={RetryCount}; ClaimExpiresAt={ClaimExpiresAt}",
                        job.Id, job.WorkspaceId, job.JobType, job.RequestId, job.RetryCount, job.ClaimExpiresAt);
                    await ExecuteJobAsync(job, workerId, workerIndex, stoppingToken);
                }
                await TouchWorkerHeartbeatSafelyAsync(db, workerId, workerIndex, null, now, consecutiveFailures, DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                consecutiveFailures = Math.Min(consecutiveFailures + 1, 1000);
                logger.LogError(exception, "Generation job worker iteration failed safely.");
                await Task.Delay(schedule.IdleDelay, stoppingToken);
            }
        }
    }

    internal async Task RecoverExpiredClaimsAsync(
        TaslimDbContext db,
        IGenerationJobUsageService usage,
        MovieVideoExecutionStore movieExecutions,
        INotificationEventWriter notifications,
        IGenerationBudgetService budget,
        CancellationToken cancellationToken,
        Guid? jobId = null)
    {
        var now = DateTime.UtcNow;
        var expiredClaims = await db.GenerationJobs.AsNoTracking()
            .Where(job => !jobId.HasValue || job.Id == jobId)
            .Where(job => job.Status == GenerationJobStatus.Running && job.ClaimExpiresAt.HasValue && job.ClaimExpiresAt < now)
            .OrderBy(job => job.ClaimExpiresAt)
            .ThenBy(job => job.CreatedAt)
            .Select(job => new { job.Id, job.ConcurrencyToken })
            .ToListAsync(cancellationToken);

        foreach (var expired in expiredClaims)
        {
            // Attempt admission and recovery serialize on the same durable job row. Keep
            // this single transaction open through the unresolved-spend decision and terminal write.
            await using var recoveryFence = await db.Database.BeginTransactionAsync(cancellationToken);
            var fenced = await db.GenerationJobs
                .Where(item => item.Status == GenerationJobStatus.Running && item.ConcurrencyToken == expired.ConcurrencyToken
                    && item.Id == expired.Id && item.ClaimExpiresAt.HasValue && item.ClaimExpiresAt < now)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.ConcurrencyToken, item => item.ConcurrencyToken), cancellationToken);
            if (fenced == 0)
            {
                await recoveryFence.RollbackAsync(cancellationToken);
                continue;
            }

            var job = await db.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == expired.Id, cancellationToken);
            if (job is null || job.Status != GenerationJobStatus.Running || job.ConcurrencyToken != expired.ConcurrencyToken
                || job.ClaimExpiresAt is null || job.ClaimExpiresAt >= now)
            {
                await recoveryFence.RollbackAsync(cancellationToken);
                continue;
            }

            var protectedProvider = GenerationProviderRecovery.AppliesTo(job.JobType);
            if (protectedProvider && !await GenerationProviderRecovery.LockClaimAsync(db, job, expired: true, cancellationToken))
            {
                await recoveryFence.RollbackAsync(cancellationToken);
                continue;
            }
            var movieVideo = MovieVideoBudgetAttempt.IsVideoJob(job.JobType);
            var allAttempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == job.Id)
                .OrderBy(item => item.AttemptNumber)
                .ThenBy(item => item.Id)
                .ToListAsync(cancellationToken);
            var movieAttemptCandidates = allAttempts
                .Where(item => !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item)
                    && item.Status != GenerationProviderAttemptStatus.Rejected
                    && item.ResultClassification != GenerationBudgetService.MovieNotSubmitted)
                .Take(2)
                .ToList();
            var canRetryUnsubmittedMovie = movieVideo && movieAttemptCandidates.Count == 1
                && await MovieVideoBudgetAttempt.CanRecoverUnsubmittedAsync(db, job, cancellationToken);
            var canResumeSubmittedMovie = movieVideo && movieAttemptCandidates.Count == 1
                && await MovieVideoBudgetAttempt.CanResumeSubmittedAsync(db, job, movieAttemptCandidates[0], cancellationToken);
            var safeMovieRecovery = movieVideo && (canRetryUnsubmittedMovie || canResumeSubmittedMovie);
            var movieHasUnmatchedSubmission = movieVideo && await db.MovieVideoProviderExecutions.AsNoTracking()
                .AnyAsync(item => item.GenerationJobId == job.Id
                    && (item.AttemptCount > 0 || (item.ProviderJobId != null && item.ProviderJobId != "")), cancellationToken);

            var possiblyDispatched = allAttempts.Any(item =>
                !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item));
            var unresolvedAttempts = allAttempts.Where(item =>
                !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item)
                && (item.Status == GenerationProviderAttemptStatus.NotDispatched
                    || !ProviderSpendReceiptValidation.IsPersistedAndValid(item))).ToList();
            var unresolved = protectedProvider && unresolvedAttempts.Count > 0;

            async Task MarkUnresolvedSpendPendingAsync(string failureCode)
            {
                foreach (var attempt in unresolvedAttempts)
                {
                    await db.GenerationProviderAttempts
                        .Where(item => item.Id == attempt.Id && item.Status == attempt.Status)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.Status, GenerationProviderAttemptStatus.SpendPending)
                            .SetProperty(item => item.ActualProviderCostUsd,
                                item => item.ProviderSpendReceiptVerified ? item.ActualProviderCostUsd : (decimal?)null)
                            .SetProperty(item => item.ActualProviderCostKnown,
                                item => item.ProviderSpendReceiptVerified && item.ActualProviderCostKnown)
                            .SetProperty(item => item.FailureCode, failureCode)
                            .SetProperty(item => item.ResultClassification, GenerationProviderAttemptStatus.SpendPending.ToString())
                            .SetProperty(item => item.CompletedAt, now), cancellationToken);
                }
            }

            // Preserve the claim and reservation until the Movie operation can be matched.
            // An unmatched remote operation must not be polled, cancelled, or submitted again.
            var unboundMovieDispatch = movieVideo && !safeMovieRecovery
                && (movieAttemptCandidates.Count > 0 || movieHasUnmatchedSubmission);
            if (unboundMovieDispatch || (!movieVideo && !protectedProvider && possiblyDispatched))
            {
                await recoveryFence.CommitAsync(cancellationToken);
                logger.LogWarning(
                    "Expired generation lease recovery was deferred because a provider attempt or Movie dispatch identity is unresolved. JobId={JobId}; RetryCount={RetryCount}",
                    job.Id, job.RetryCount);
                continue;
            }

            AiUsageMetadata? SettlementUsage()
            {
                var verified = allAttempts.Where(item => item.Status != GenerationProviderAttemptStatus.NotDispatched
                    && ProviderSpendReceiptValidation.IsPersistedAndValid(item)).ToList();
                if (verified.Count == 0)
                    return protectedProvider ? NoSpendUsage(job) : null;
                var latest = verified[^1];
                var receipt = ProviderSpendReceiptValidation.TryGetPersistedReceipt(latest);
                if (receipt is null) return null;
                var total = verified.Sum(item => string.Equals(item.ProviderSpendReceiptKind,
                        nameof(ProviderSpendReceiptKind.FinalCost), StringComparison.Ordinal)
                    ? item.ActualProviderCostUsd.GetValueOrDefault() : 0m);
                return ProviderSpendReceiptValidation.WithVerifiedCost(null, latest, receipt, total);
            }

            if (job.CancellationRequested)
            {
                var cancellationCode = unresolved ? GenerationJobErrorCodes.ProviderOutcomeUnconfirmed : CancellationCode(job);
                var cancellationMessage = unresolved
                    ? GenerationJobErrorMessages.For(cancellationCode)!
                    : "The job was cancelled.";
                var cancellationTerminalToken = Guid.NewGuid();
                await movieExecutions.MarkCancelledAsync(job.Id, expired.ConcurrencyToken, cancellationToken);
                var cancelled = await db.GenerationJobs
                    .Where(item => item.Id == job.Id && item.Status == GenerationJobStatus.Running
                        && item.ConcurrencyToken == expired.ConcurrencyToken && item.CancellationRequested
                        && item.ClaimExpiresAt.HasValue && item.ClaimExpiresAt < now)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.Status, GenerationJobStatus.Cancelled)
                        .SetProperty(item => item.ErrorCode, cancellationCode)
                        .SetProperty(item => item.ErrorMessage, cancellationMessage)
                        .SetProperty(item => item.CancelledAt, now)
                        .SetProperty(item => item.ClaimExpiresAt, (DateTime?)null)
                        .SetProperty(item => item.ConcurrencyToken, cancellationTerminalToken), cancellationToken);
                if (cancelled == 0)
                {
                    await recoveryFence.RollbackAsync(cancellationToken);
                    continue;
                }
                if (movieVideo && canRetryUnsubmittedMovie)
                    await budget.CompleteAttemptAsync(movieAttemptCandidates[0], null, false,
                        GenerationProviderAttemptStatus.NotDispatched, cancellationCode, cancellationToken);
                var cancellationUsage = await usage.BeginAsync(job, cancellationToken: cancellationToken);
                if (unresolved)
                {
                    // Keep the attempt and reservation pending until trusted receipt evidence arrives.
                    await MarkUnresolvedSpendPendingAsync(cancellationCode);
                    cancellationUsage.FailureCode = cancellationCode;
                    await db.SaveChangesAsync(cancellationToken);
                }
                else if (canResumeSubmittedMovie)
                {
                    await budget.CompleteAttemptAsync(movieAttemptCandidates[0], null, false,
                        GenerationProviderAttemptStatus.SpendPending, cancellationCode, cancellationToken);
                    cancellationUsage.FailureCode = cancellationCode;
                    await db.SaveChangesAsync(cancellationToken);
                }
                else
                {
                    await usage.CancelAsync(cancellationUsage, cancellationCode, SettlementUsage(), cancellationToken);
                }
                if (movieVideo && canResumeSubmittedMovie)
                    await movieExecutions.ScheduleCancellationAsync(job.Id, cancellationToken);
                await recoveryFence.CommitAsync(cancellationToken);
                if (movieVideo && canResumeSubmittedMovie)
                    await movieExecutions.TryCancelPendingAsync(job.Id, CancellationToken.None);
                logger.LogInformation("Expired cancelled generation lease finalized. JobId={JobId}; RetryReason={RetryReason}", job.Id, "cancellation_requested");
                continue;
            }

            var maxAutomaticRetries = Math.Max(0, settings.MaxAutomaticRetries);
            if ((!possiblyDispatched || safeMovieRecovery) && job.RetryCount < maxAutomaticRetries)
            {
                var recoveryToken = Guid.NewGuid();
                var recovered = await db.GenerationJobs
                    .Where(item => item.Id == job.Id && item.Status == GenerationJobStatus.Running
                        && item.ConcurrencyToken == expired.ConcurrencyToken && !item.CancellationRequested
                        && item.ClaimExpiresAt.HasValue && item.ClaimExpiresAt < now)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.Status, GenerationJobStatus.Queued)
                        .SetProperty(item => item.QueuedAt, now)
                        .SetProperty(item => item.StartedAt, (DateTime?)null)
                        .SetProperty(item => item.ProgressPercent, 0)
                        .SetProperty(item => item.ClaimExpiresAt, (DateTime?)null)
                        .SetProperty(item => item.RetryCount, item => item.RetryCount + 1)
                        .SetProperty(item => item.ConcurrencyToken, recoveryToken), cancellationToken);
                if (recovered == 0)
                {
                    await recoveryFence.RollbackAsync(cancellationToken);
                    continue;
                }
                if (movieVideo)
                    await MovieVideoBudgetAttempt.BindLegacyBeforeRequeueAsync(db, job, recoveryToken, cancellationToken);
                await recoveryFence.CommitAsync(cancellationToken);
                var retryReason = canResumeSubmittedMovie ? "matching_submitted_movie_resume" : "proven_not_submitted";
                logger.LogWarning("Expired generation lease recovered on a durably reconciled attempt. JobId={JobId}; RetryReason={RetryReason}; RetryCount={RetryCount}; MaxAutomaticRetries={MaxAutomaticRetries}",
                    job.Id, retryReason, job.RetryCount + 1, maxAutomaticRetries);
                await TryNotifyAsync(() => notifications.CreateGenerationAttentionAsync(job.Id, cancellationToken), job.Id, cancellationToken);
                continue;
            }

            var terminalCode = unresolved ? GenerationJobErrorCodes.ProviderOutcomeUnconfirmed
                : movieVideo && (canRetryUnsubmittedMovie || canResumeSubmittedMovie)
                    ? GenerationJobErrorCodes.MovieGenerationFailed : GenerationJobErrorCodes.Poisoned;
            var terminalMessage = unresolved ? GenerationJobErrorMessages.For(terminalCode)! : PoisonJobMessage;
            var poisonTerminalToken = Guid.NewGuid();
            await movieExecutions.MarkFailedAsync(job.Id, expired.ConcurrencyToken, terminalCode, cancellationToken);
            var poisoned = await db.GenerationJobs
                .Where(item => item.Id == job.Id && item.Status == GenerationJobStatus.Running
                    && item.ConcurrencyToken == expired.ConcurrencyToken && !item.CancellationRequested
                    && item.ClaimExpiresAt.HasValue && item.ClaimExpiresAt < now)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, GenerationJobStatus.Failed)
                    .SetProperty(item => item.ErrorCode, terminalCode)
                    .SetProperty(item => item.ErrorMessage, terminalMessage)
                    .SetProperty(item => item.FailedAt, now)
                    .SetProperty(item => item.ClaimExpiresAt, (DateTime?)null)
                    .SetProperty(item => item.ConcurrencyToken, poisonTerminalToken), cancellationToken);
            if (poisoned == 0)
            {
                await recoveryFence.RollbackAsync(cancellationToken);
                continue;
            }
            if (movieVideo && canRetryUnsubmittedMovie)
                await budget.CompleteAttemptAsync(movieAttemptCandidates[0], null, false,
                    GenerationProviderAttemptStatus.NotDispatched, terminalCode, cancellationToken);
            var poisonUsage = await usage.BeginAsync(job, cancellationToken: cancellationToken);
            if (unresolved)
            {
                // Keep the attempt and reservation pending until trusted receipt evidence arrives.
                await MarkUnresolvedSpendPendingAsync(terminalCode);
                poisonUsage.FailureCode = terminalCode;
                await db.SaveChangesAsync(cancellationToken);
                logger.LogWarning("Expired generation claim has an unresolved provider outcome. JobId={JobId}; JobType={JobType}", job.Id, job.JobType);
            }
            else if (movieVideo && canResumeSubmittedMovie)
            {
                await budget.CompleteAttemptAsync(movieAttemptCandidates[0], null, false,
                    GenerationProviderAttemptStatus.SpendPending, terminalCode, cancellationToken);
                poisonUsage.FailureCode = terminalCode;
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                await usage.FailAsync(poisonUsage, terminalCode, SettlementUsage(), cancellationToken);
                logger.LogError("Generation job moved to poison terminal state after bounded lease recovery. JobId={JobId}; RetryCount={RetryCount}; MaxAutomaticRetries={MaxAutomaticRetries}",
                    job.Id, job.RetryCount, maxAutomaticRetries);
            }
            await recoveryFence.CommitAsync(cancellationToken);
            await TryNotifyAsync(() => notifications.CreateGenerationFailedAsync(job.Id, cancellationToken), job.Id, cancellationToken);
        }
    }

    private static AiUsageMetadata NoSpendUsage(GenerationJob job) =>
        new("system", $"{job.JobType}.not-dispatched", null, null, null, 0m, 0m, 0,
            "not_dispatched", false, Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual);

    internal async Task<GenerationJob?> ClaimAsync(TaslimDbContext db, CancellationToken cancellationToken)
    {
        var isSqlite = db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;
        if (isSqlite)
        {
            var candidate = await db.GenerationJobs.AsNoTracking()
                .Where(item => item.Status == GenerationJobStatus.Queued)
                .OrderBy(item => item.QueuedAt)
                .ThenBy(item => item.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (candidate is null) return null;
            var startedAt = DateTime.UtcNow;
            var claimExpiresAt = startedAt.AddMinutes(Math.Max(2, settings.ClaimLeaseMinutes));
            var concurrencyToken = Guid.NewGuid();
            var claimed = await db.GenerationJobs
                .Where(item => item.Id == candidate.Id && item.Status == GenerationJobStatus.Queued)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, GenerationJobStatus.Running)
                    .SetProperty(item => item.StartedAt, startedAt)
                    .SetProperty(item => item.ClaimExpiresAt, claimExpiresAt)
                    .SetProperty(item => item.ConcurrencyToken, concurrencyToken), cancellationToken);
            return claimed == 0 ? null : await db.GenerationJobs.AsNoTracking().FirstAsync(item => item.Id == candidate.Id, cancellationToken);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var job = await db.GenerationJobs.FromSqlInterpolated($"SELECT * FROM \"GenerationJobs\" WHERE \"Status\" = {GenerationJobStatus.Queued.ToString()} ORDER BY \"QueuedAt\", \"CreatedAt\" FOR UPDATE SKIP LOCKED LIMIT 1").FirstOrDefaultAsync(cancellationToken);
        if (job is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        job.Status = GenerationJobStatus.Running;
        job.StartedAt = DateTime.UtcNow;
        job.ClaimExpiresAt = DateTime.UtcNow.AddMinutes(Math.Max(2, settings.ClaimLeaseMinutes));
        job.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return job;
    }

    private static int? ReadDurationMilliseconds(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.TryGetProperty("durationMilliseconds", out var value) && value.TryGetInt32(out var duration) && duration > 0 ? duration : null;
        }
        catch (JsonException) { return null; }
    }

    internal static decimal? ReportedAttemptUsd(AiUsageMetadata? usage)
    {
        if (usage?.ProviderReport is { } report)
            return report.Amount >= 0m && string.Equals(report.Currency?.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase)
                ? report.Amount : null;
        return usage?.ActualCost >= 0m && string.Equals(usage.Currency?.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase)
            && string.Equals(usage.CostBasis, UsageCostBasis.Actual, StringComparison.OrdinalIgnoreCase) ? usage.ActualCost : null;
    }

    internal static AiUsageMetadata? NormalizeMovieOutputFailureUsage(AiUsageMetadata? usage)
    {
        if (usage is null) return null;

        var isUsd = string.Equals(usage.Currency?.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase);
        var actual = isUsd && usage.ActualCost is >= 0m
            && string.Equals(usage.CostBasis, UsageCostBasis.Actual, StringComparison.OrdinalIgnoreCase)
            ? usage.ActualCost : null;
        var estimate = isUsd && usage.EstimatedCost is >= 0m ? usage.EstimatedCost : null;

        return usage with
        {
            ActualCost = actual,
            EstimatedCost = estimate,
            Currency = isUsd ? UsageCurrencies.Usd : null,
            CostBasis = actual.HasValue ? UsageCostBasis.Actual
                : estimate.HasValue ? UsageCostBasis.Estimated : UsageCostBasis.Unknown,
        };
    }

    private static int? ReadDurationSeconds(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("durationSeconds", out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var duration)
                && duration is > 0 and <= 3_600
                ? duration
                : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task ExecuteJobAsync(GenerationJob claimedJob, string workerId, int workerIndex, CancellationToken stoppingToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var notifications = scope.ServiceProvider.GetRequiredService<INotificationEventWriter>();
        var usage = scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>();
        var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
        var publisher = scope.ServiceProvider.GetRequiredService<IGeneratedAssetPublisher>();
        var retentionHook = scope.ServiceProvider.GetRequiredService<IGeneratedMediaRetentionHook>();
        var movieExecutions = scope.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>();
        var dialogueExecutions = scope.ServiceProvider.GetRequiredService<MovieDialogueVoiceExecutionStore>();
        var assemblyExecutions = scope.ServiceProvider.GetRequiredService<MovieFinalAssemblyExecutionStore>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var monitor = MonitorCancellationAndLeaseAsync(claimedJob.Id, claimedJob.ConcurrencyToken, workerId, workerIndex, cancellation, stoppingToken);
        var publications = new List<PreparedGenerationOutput>();
        var publicationCommitted = false;
        var publicationOutcomeUnknown = false;
        string? expectedPublicationResultJson = null;
        AiUsageMetadata? providerUsage = null;
        GenerationProviderAttempt? providerAttempt = null;
        VerifiedProviderSpendReceipt? providerSpendReceipt = null;
        var presentation = claimedJob.JobType == GenerationJobTypes.PresentationGenerate;
        var researchOrSocial = GenerationProviderRecovery.AppliesTo(claimedJob.JobType);
        var movieVideo = MovieVideoBudgetAttempt.IsVideoJob(claimedJob.JobType);
        async Task CompletePublishedAttemptAsync(CancellationToken cancellationToken)
        {
            if (providerAttempt is null) return;
            if (providerSpendReceipt is not null
                && await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                    providerAttempt, providerSpendReceipt, GenerationProviderAttemptStatus.Succeeded,
                    cancellationToken: cancellationToken))
                return;

            // Adapter metadata and provider execution IDs alone are not authenticated
            // spend proof. Without a unique matching receipt, keep the reservation held.
            await budget.CompleteAttemptAsync(providerAttempt, null, false,
                GenerationProviderAttemptStatus.SpendPending, cancellationToken: cancellationToken);
        }
        async Task RefreshMovieProviderAttemptAsync(GenerationProviderAttempt attempt, CancellationToken cancellationToken)
        {
            // Movie submission persists the provider execution ID with a set-based update.
            // Refresh the tracked row before authenticated readback so verification binds
            // the concrete remote operation rather than a stale pre-submit null ID.
            if (movieVideo) await db.Entry(attempt).ReloadAsync(cancellationToken);
        }
        async Task CancelExecutionAsync(CancellationToken token, OperationCanceledException? error = null)
        {
            var unresolvedAttempt = providerAttempt is not null && !publicationCommitted ? providerAttempt : null;
            if (unresolvedAttempt is not null && providerSpendReceipt is null)
            {
                await RefreshMovieProviderAttemptAsync(unresolvedAttempt, CancellationToken.None);
                providerSpendReceipt = ProviderSpendReceiptValidation.TryGetPersistedReceipt(unresolvedAttempt)
                    ?? await budget.VerifyProviderSpendReceiptAsync(
                        claimedJob, unresolvedAttempt, providerUsage, CancellationToken.None);
            }
            if (researchOrSocial)
                await RecoverExpiredClaimsAsync(db, usage, movieExecutions, notifications, budget, CancellationToken.None, claimedJob.Id);
            await CancelRunningAsync(db, usage, claimedJob, claimedJob.ConcurrencyToken,
                presentation || researchOrSocial || movieVideo ? CancellationToken.None : token,
                budget, movieExecutions, unresolvedAttempt, providerSpendReceipt, providerUsage,
                providerCancelled: error is MovieVideoProviderCancelledException);
            if (researchOrSocial && unresolvedAttempt is not null && providerSpendReceipt is not null
                && await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                    unresolvedAttempt, providerSpendReceipt, GenerationProviderAttemptStatus.Cancelled,
                    CancellationCode(claimedJob), CancellationToken.None))
                await ResearchSocialProviderReceipt.RecordAsync(
                    db, claimedJob, unresolvedAttempt, providerSpendReceipt, CancellationToken.None);
        }
        async Task<bool?> ReadCommittedPublicationOutcomeAsync()
        {
            if (expectedPublicationResultJson is null || publications.Count == 0)
                return false;

            try
            {
                using var verificationScope = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>().CreateScope();
                var verificationDb = verificationScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var durableJob = await verificationDb.GenerationJobs.AsNoTracking()
                    .Where(item => item.Id == claimedJob.Id)
                    .Select(item => new { item.Status, item.ConcurrencyToken, item.CancellationRequested, item.ResultJson })
                    .SingleOrDefaultAsync(CancellationToken.None);
                if (durableJob is null)
                    return null;

                var expectedOutputIds = publications.Select(item => item.Output.Id).ToHashSet();
                var persistedOutputIds = await verificationDb.GenerationJobOutputs.AsNoTracking()
                    .Where(item => item.GenerationJobId == claimedJob.Id)
                    .Select(item => item.Id)
                    .ToListAsync(CancellationToken.None);
                var expectedAssetIds = publications.Where(item => item.Asset is not null).Select(item => item.Asset!.Id).ToHashSet();
                var persistedAssetIds = await verificationDb.Assets.AsNoTracking()
                    .Where(item => item.SourceGenerationJobId == claimedJob.Id)
                    .Select(item => item.Id)
                    .ToListAsync(CancellationToken.None);
                var expectedProvenanceIds = publications.Where(item => item.Provenance is not null).Select(item => item.Provenance!.Id).ToHashSet();
                var persistedProvenanceIds = await verificationDb.GeneratedMediaProvenance.AsNoTracking()
                    .Where(item => item.GenerationJobId == claimedJob.Id)
                    .Select(item => item.Id)
                    .ToListAsync(CancellationToken.None);
                var expectedFileIds = publications.Where(item => item.CreatedFile is not null).Select(item => item.CreatedFile!.Id).ToHashSet();
                var persistedFiles = await verificationDb.StoredFiles.AsNoTracking()
                    .Where(item => expectedFileIds.Contains(item.Id))
                    .Select(item => new { item.Id, item.Status })
                    .ToListAsync(CancellationToken.None);
                var durableUsage = await verificationDb.UsageTransactions.AsNoTracking()
                    .Where(item => item.RequestId == $"generation:{claimedJob.Id:N}")
                    .Select(item => new { item.Status, item.ChargedAmount })
                    .SingleOrDefaultAsync(CancellationToken.None);

                var outputIdsMatch = expectedOutputIds.SetEquals(persistedOutputIds);
                var assetIdsMatch = expectedAssetIds.SetEquals(persistedAssetIds);
                var provenanceIdsMatch = expectedProvenanceIds.SetEquals(persistedProvenanceIds);
                var filesRemainAvailable = expectedFileIds.SetEquals(persistedFiles.Select(item => item.Id))
                    && persistedFiles.All(item => item.Status != StoredFileStatus.Deleted);
                var durableSuccess = durableJob.Status == GenerationJobStatus.Succeeded
                    && durableJob.ConcurrencyToken == claimedJob.ConcurrencyToken
                    && string.Equals(durableJob.ResultJson, expectedPublicationResultJson, StringComparison.Ordinal)
                    && outputIdsMatch
                    && assetIdsMatch
                    && provenanceIdsMatch
                    && filesRemainAvailable
                    && (durableUsage?.Status == UsageTransactionStatus.Completed
                        || (providerAttempt is not null && durableUsage?.Status == UsageTransactionStatus.Pending));
                if (durableSuccess)
                    return true;

                var hasPublicationReference = string.Equals(durableJob.ResultJson, expectedPublicationResultJson, StringComparison.Ordinal)
                    || persistedOutputIds.Any(expectedOutputIds.Contains)
                    || persistedAssetIds.Any(expectedAssetIds.Contains)
                    || persistedProvenanceIds.Any(expectedProvenanceIds.Contains)
                    || durableUsage?.Status == UsageTransactionStatus.Completed;
                if (!hasPublicationReference
                    && durableJob.ConcurrencyToken == claimedJob.ConcurrencyToken
                    && ((durableJob.Status == GenerationJobStatus.Running && durableUsage?.Status == UsageTransactionStatus.Pending)
                        || (durableJob.Status == GenerationJobStatus.Cancelled
                            && ((providerAttempt is not null && durableUsage?.Status == UsageTransactionStatus.Pending)
                                || (durableUsage?.Status == UsageTransactionStatus.Cancelled && durableUsage.ChargedAmount == 0m)))
                        || (durableJob.Status == GenerationJobStatus.Failed
                            && ((providerAttempt is not null && durableUsage?.Status == UsageTransactionStatus.Pending)
                                || (durableUsage?.Status == UsageTransactionStatus.Failed && durableUsage.ChargedAmount == 0m)))))
                    return false;

                return null;
            }
            catch (Exception readException)
            {
                logger.LogError(readException,
                    "Generation publication outcome could not be reconciled after a commit acknowledgement error. JobId={JobId}; JobType={JobType}",
                    claimedJob.Id, claimedJob.JobType);
                return null;
            }
        }
        async Task<bool> TryRecoverCommittedPublicationAsync(Exception exception)
        {
            if (!publicationCommitted)
            {
                var outcome = await ReadCommittedPublicationOutcomeAsync();
                if (outcome == false)
                {
                    try
                    {
                        var trackedUsage = db.UsageTransactions.Local.FirstOrDefault(item => item.RequestId == $"generation:{claimedJob.Id:N}");
                        if (trackedUsage is not null)
                            await db.Entry(trackedUsage).ReloadAsync(CancellationToken.None);
                    }
                    catch (Exception refreshException)
                    {
                        publicationOutcomeUnknown = true;
                        logger.LogError(refreshException,
                            "Usage state could not be refreshed after a verified publication rollback; generation finalization is deferred. JobId={JobId}",
                            claimedJob.Id);
                        return false;
                    }
                }
                if (outcome != true)
                {
                    if (outcome is null)
                    {
                        publicationOutcomeUnknown = true;
                        logger.LogError(exception,
                            "Generation publication remains non-terminal because its durable outcome is unknown; prepared output is retained for recovery. JobId={JobId}; JobType={JobType}",
                            claimedJob.Id, claimedJob.JobType);
                    }
                    return false;
                }
                publicationCommitted = true;
            }

            logger.LogWarning(exception,
                "Recovered a committed generation publication after its commit acknowledgement was lost. JobId={JobId}; JobType={JobType}",
                claimedJob.Id, claimedJob.JobType);
            foreach (var publication in publications.Where(item => item.Provenance is not null))
            {
                try
                {
                    var provenance = publication.Provenance!;
                    await retentionHook.OnStoredAsync(new GeneratedMediaRetentionContext(
                        provenance.WorkspaceId,
                        provenance.StoredFileId,
                        provenance.GenerationJobId,
                        provenance.AssetId,
                        provenance.MovieTakeId,
                        provenance.RetainUntil,
                        "generation_succeeded"), CancellationToken.None);
                }
                catch (Exception retentionException)
                {
                    logger.LogWarning(retentionException,
                        "Generated media retention registration was skipped safely after publication recovery. JobId={JobId}", claimedJob.Id);
                }
            }
            if (providerAttempt is not null)
                await CompletePublishedAttemptAsync(CancellationToken.None);
            await TryNotifyAsync(() => notifications.CreateGenerationCompletedAsync(claimedJob.Id, CancellationToken.None),
                claimedJob.Id, CancellationToken.None);
            return true;        }

        var executionStarted = Stopwatch.GetTimestamp();
        logger.LogInformation(
            "Generation job execution started. JobId={JobId}; WorkspaceId={WorkspaceId}; JobType={JobType}; RequestId={RequestId}; RetryCount={RetryCount}",
            claimedJob.Id, claimedJob.WorkspaceId, claimedJob.JobType, claimedJob.RequestId, claimedJob.RetryCount);
        try
        {
            // Defense-in-depth after queue claim: approved Movie jobs reach Queued only through
            // PublishPendingMovieProductionAsync after the durable-link check succeeds.
            var publicationMarker = GenerationJobPublicationContract.ReadMarker(claimedJob.InputJson);
            if (publicationMarker.HasMarker
                && (!publicationMarker.IsApprovedMovieProduction
                    || !string.Equals(claimedJob.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase)
                    || !await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(db, claimedJob, stoppingToken)))
            {
                if (await FailAsync(
                    db,
                    usage,
                    claimedJob,
                    GenerationJobPublicationContract.LinkageIncompleteErrorCode,
                    "The approved movie production links are not durably complete.",
                    null,
                    claimedJob.ConcurrencyToken,
                    stoppingToken, budget, movieExecutions))
                    await TryNotifyAsync(() => notifications.CreateGenerationFailedAsync(claimedJob.Id, stoppingToken), claimedJob.Id, stoppingToken);
                return;
            }

            var unavailable = GenerationStudioAvailability.ForJobType(
                claimedJob.JobType,
                scope.ServiceProvider.GetRequiredService<IOptions<ResearchGenerationOptions>>().Value,
                scope.ServiceProvider.GetRequiredService<IOptions<SocialGenerationOptions>>().Value,
                scope.ServiceProvider.GetRequiredService<IOptions<VoiceGenerationOptions>>().Value,
                scope.ServiceProvider.GetRequiredService<IOptions<MusicGenerationOptions>>().Value);
            if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(claimedJob.JobType))
                unavailable ??= GenerationStudioAvailability.ForMovieDialogueVoice(
                    scope.ServiceProvider.GetRequiredService<IOptions<MovieDialogueVoiceOptions>>().Value);
            if (string.Equals(claimedJob.JobType, GenerationJobTypes.MovieQuickGenerate, StringComparison.OrdinalIgnoreCase)
                || string.Equals(claimedJob.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase))
                unavailable ??= GenerationStudioAvailability.ForMovieVideo(
                    scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
            if (unavailable is not null)
                throw new GenerationStudioUnavailableException(unavailable.Code, unavailable.Message);
            var handlers = scope.ServiceProvider.GetServices<IGenerationJobHandler>();
            var handler = handlers.FirstOrDefault(item => item.CanHandle(claimedJob.JobType));
            if (handler is null)
            {
                if (await FailAsync(db, usage, claimedJob, GenerationJobErrorCodes.TypeNotSupported, "This job type is not available.", null, claimedJob.ConcurrencyToken, stoppingToken, budget, movieExecutions))
                    await TryNotifyAsync(() => notifications.CreateGenerationFailedAsync(claimedJob.Id, stoppingToken), claimedJob.Id, stoppingToken);
                return;
            }
            if (string.Equals(claimedJob.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase))
                await assemblyExecutions.MarkRunningAsync(claimedJob.Id, claimedJob.ConcurrencyToken, stoppingToken);
            else if (GenerationJobTypes.MovieTypes.Contains(claimedJob.JobType))
                await movieExecutions.MarkRunningAsync(claimedJob.Id, claimedJob.ConcurrencyToken, stoppingToken);
            if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(claimedJob.JobType))
                await dialogueExecutions.MarkRunningAsync(claimedJob.Id, claimedJob.ConcurrencyToken, stoppingToken);
            var estimate = handler.EstimateProviderCostForAttempt(claimedJob);
            // System tests and Movie assembly run locally. Movie video reuses its original
            // operation on recovery and checks the provider quote before first submission.
            var providerFreeLocalJob = string.Equals(claimedJob.JobType, GenerationJobTypes.SystemTest, StringComparison.OrdinalIgnoreCase)
                || string.Equals(claimedJob.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase);
            if (researchOrSocial)
            {
                // Research/Social admission owns the job-row transaction so confirmation,
                // budget validation, and the durable Started attempt cannot race recovery.
                await using var reservation = await db.Database.BeginTransactionAsync(stoppingToken);
                if (!await GenerationProviderRecovery.LockClaimAsync(db, claimedJob, expired: false, stoppingToken))
                    return;
                if (!providerFreeLocalJob)
                    providerAttempt = await budget.BeginAttemptAsync(
                        claimedJob,
                        handler.ProviderKeyForAttempt(claimedJob) ?? claimedJob.Provider ?? "unknown",
                        handler.ProviderModelForAttempt(claimedJob) ?? claimedJob.ProviderModel,
                        estimate,
                        stoppingToken);
                await reservation.CommitAsync(stoppingToken);
            }
            else if (!providerFreeLocalJob)
            {
                providerAttempt = movieVideo
                    ? await MovieVideoBudgetAttempt.BeginOrResumeAsync(db, budget, claimedJob, estimate,
                        scope.ServiceProvider.GetRequiredService<IMovieGenerationCostEstimator>(), stoppingToken)
                    : await budget.BeginAttemptAsync(
                        claimedJob,
                        handler.ProviderKeyForAttempt(claimedJob) ?? claimedJob.Provider ?? "unknown",
                        handler.ProviderModelForAttempt(claimedJob) ?? claimedJob.ProviderModel,
                        estimate,
                        stoppingToken);
            }
            var progress = new SerializedProgress(value => UpdateProgressSafelyAsync(claimedJob.Id, claimedJob.ConcurrencyToken, value, stoppingToken));
            var result = await handler.ExecuteAsync(claimedJob, progress, cancellation.Token);
            providerUsage = result.Usage;
            if (providerAttempt is not null)
            {
                await RefreshMovieProviderAttemptAsync(providerAttempt, stoppingToken);
                providerSpendReceipt = await budget.VerifyProviderSpendReceiptAsync(
                    claimedJob, providerAttempt, providerUsage, stoppingToken);
            }
            await progress.DrainAsync();
            if ((GenerationJobTypes.MovieTypes.Contains(claimedJob.JobType) || GenerationJobTypes.MovieDialogueVoiceTypes.Contains(claimedJob.JobType))
                && !result.Outputs.Any(output => output.Asset is not null
                    && (output.StoredFileId.HasValue || output.FileArtifact is not null || output.StreamArtifact is not null)))
                throw new MovieVideoProviderOutputException();
            if (GenerationJobTypes.MovieTypes.Contains(claimedJob.JobType)
                && !string.Equals(claimedJob.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase))
            {
                var movieOutput = result.Outputs.FirstOrDefault(output => output.Asset is not null);
                if (ReadDurationSeconds(movieOutput?.MetadataJson) is null)
                    throw new MovieVideoProviderOutputException();
            }
            var current = await db.GenerationJobs.FirstOrDefaultAsync(item => item.Id == claimedJob.Id, stoppingToken);
            if (current is null || current.Status != GenerationJobStatus.Running || current.ConcurrencyToken != claimedJob.ConcurrencyToken || current.CancellationRequested || cancellation.IsCancellationRequested)
            {
                await CancelExecutionAsync(stoppingToken);
                return;
            }
            foreach (var output in result.Outputs)
            {
                try
                {
                    publications.Add(await publisher.PrepareAsync(current, output, stoppingToken));
                }
                catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.ImageGenerate, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ImageOutputStorageException(exception);
                }
                catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase))
                {
                    var stage = output.FileArtifact?.RepresentationType?.Equals(AssetRepresentationTypes.Pdf, StringComparison.OrdinalIgnoreCase) == true
                        ? DocumentGenerationStages.StoragePdf
                        : DocumentGenerationStages.StorageDocx;
                    throw new DocumentGenerationStageException(stage, DocumentGenerationFailureCodes.ForStage(stage), "The generated document could not be stored.", providerUsage, exception);
                }
                catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PresentationGenerationStageException(PresentationGenerationStages.StoragePptx, GenerationJobErrorCodes.PresentationStorageFailed, "The generated presentation could not be stored.", providerUsage, exception);
                }
                catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ResearchGenerationStageException(ResearchGenerationStages.StorageDocx, GenerationJobErrorCodes.ResearchStorageFailed, "The generated research report could not be stored.", providerUsage, exception);
                }
                catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SocialGenerationStageException(SocialGenerationStages.Storage, GenerationJobErrorCodes.SocialStorageFailed, "The generated social content could not be stored.", providerUsage, exception);
                }
            }
            AttachAssetRepresentations(publications);
            if (!publications.Any(item => item.Asset is not null))
                throw new GenerationNoBillableAssetException(providerUsage);
            var resultJson = AddPublishedAssetReference(result.ResultJson, publications);
            expectedPublicationResultJson = resultJson;
            if (result.Usage is not null)
            {
                current.Provider = result.Usage.ProviderKey;
                current.ProviderModel = result.Usage.ModelKey;
            }
            int completed;
            try
            {
                await using (var completionTransaction = await db.Database.BeginTransactionAsync(stoppingToken))
                {
                    var completedAt = DateTime.UtcNow;
                    completed = await db.GenerationJobs
                        .Where(item => item.Id == current.Id && item.Status == GenerationJobStatus.Running && item.ConcurrencyToken == claimedJob.ConcurrencyToken && !item.CancellationRequested)
                        .Where(item => (!(researchOrSocial || movieVideo) || item.ClaimExpiresAt > completedAt))
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.Status, GenerationJobStatus.Succeeded)
                            .SetProperty(item => item.ProgressPercent, 100)
                            .SetProperty(item => item.ResultJson, resultJson)
                            .SetProperty(item => item.Provider, result.Usage == null ? null : result.Usage.ProviderKey)
                            .SetProperty(item => item.ProviderModel, result.Usage == null ? null : result.Usage.ModelKey)
                        .SetProperty(item => item.CompletedAt, completedAt)
                        .SetProperty(item => item.ClaimExpiresAt, (DateTime?)null), stoppingToken);
                    if (completed == 0)
                    {
                        await completionTransaction.RollbackAsync(stoppingToken);
                    }
                    else
                    {
                        db.Entry(current).State = EntityState.Detached;
                        if (result.Usage is not null)
                        {
                            current.Provider = result.Usage.ProviderKey;
                            current.ProviderModel = result.Usage.ModelKey;
                        }
                        foreach (var publication in publications)
                        {
                            db.GenerationJobOutputs.Add(publication.Output);
                            if (publication.Asset is not null) db.Assets.Add(publication.Asset);
                            if (publication.Provenance is not null) db.GeneratedMediaProvenance.Add(publication.Provenance);
                        }
                        // Persist publication explicitly so its outcome and any authenticated
                        // provider settlement become durable in one transaction.
                        await db.SaveChangesAsync(stoppingToken);
                        // Movie clip and final-assembly projections must not lag the
                        // canonical job state. Persist the generated asset first, then
                        // update the movie sidecar in this same transaction so readers
                        // can never observe Succeeded with a missing private asset link.
                        if (GenerationJobTypes.MovieTypes.Contains(claimedJob.JobType))
                        {
                            var publication = publications.FirstOrDefault(item => item.Asset is not null);
                            if (string.Equals(claimedJob.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase))
                            {
                                if (publication?.Asset is not null)
                                    await assemblyExecutions.MarkReadyAsync(current.Id, claimedJob.ConcurrencyToken, publication.Asset.Id, publication.Output.MetadataJson, JsonSerializer.Serialize(new { contract = MovieFinalAssemblyQualityControl.ContractVersion, status = MovieFinalAssemblyQcStatuses.Passed }), stoppingToken);
                            }
                            else
                            {
                                await movieExecutions.MarkReadyAsync(current.Id, claimedJob.ConcurrencyToken, publication?.Asset?.Id, publication?.CreatedFile?.Id, ReadDurationSeconds(publication?.Output.MetadataJson), publication?.Output.MetadataJson, stoppingToken);
                            }
                        }
                        if (providerAttempt is null)
                        {
                            await usage.CompleteAsync(await usage.BeginAsync(current, cancellationToken: stoppingToken), result.Usage ?? new AiUsageMetadata("system", "unknown", null, null, null, 0m, 0m, 0, "completed", true), hasBillableAsset: true, cancellationToken: stoppingToken);
                        }
                        else
                        {
                            // Ensure the pending reservation exists even for internally seeded or
                            // recovered jobs; BeginAsync is idempotent for API-created reservations.
                            var usageTransaction = await usage.BeginAsync(current, cancellationToken: stoppingToken);
                            var receiptSettled = providerSpendReceipt is not null
                                && await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                                    providerAttempt, providerSpendReceipt, GenerationProviderAttemptStatus.Succeeded,
                                    cancellationToken: stoppingToken);
                            if (receiptSettled)
                            {
                                var verifiedUsage = ProviderSpendReceiptValidation.WithVerifiedCost(
                                    result.Usage, providerAttempt, providerSpendReceipt!);
                                await usage.CompleteAsync(usageTransaction, verifiedUsage, hasBillableAsset: true, cancellationToken: stoppingToken);
                            }
                            else
                            {
                                // Missing or mismatched proof is not a settlement signal.
                                await budget.CompleteAttemptAsync(providerAttempt, null, false,
                                    GenerationProviderAttemptStatus.SpendPending,
                                    cancellationToken: stoppingToken);
                                await usage.RecordPendingTelemetryAsync(usageTransaction, result.Usage, stoppingToken);
                                logger.LogWarning("Generation output was published with provider spend still unresolved; reservation remains held. JobId={JobId}; AttemptId={AttemptId}; Provider={Provider}",
                                    current.Id, providerAttempt.Id, providerAttempt.Provider);
                            }
                        }
                        await completionTransaction.CommitAsync(stoppingToken);
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase))
            {
                throw new DocumentGenerationStageException(DocumentGenerationStages.AssetPublish, GenerationJobErrorCodes.DocumentStorageFailed, "The generated document could not be published.", providerUsage, exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase))
            {
                throw new PresentationGenerationStageException(PresentationGenerationStages.AssetPublish, GenerationJobErrorCodes.PresentationStorageFailed, "The generated presentation could not be published.", providerUsage, exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase))
            {
                throw new ResearchGenerationStageException(ResearchGenerationStages.AssetPublish, GenerationJobErrorCodes.ResearchStorageFailed, "The generated research report could not be published.", providerUsage, exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && string.Equals(claimedJob.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase))
            {
                throw new SocialGenerationStageException(SocialGenerationStages.AssetPublish, GenerationJobErrorCodes.SocialStorageFailed, "The generated social content could not be published.", providerUsage, exception);
            }
            if (completed == 0)
            {
                foreach (var publication in publications) await publisher.DiscardAsync(publication, stoppingToken);
                await CancelExecutionAsync(stoppingToken);
                return;
            }
            publicationCommitted = true;
            foreach (var publication in publications.Where(item => item.Provenance is not null))
            {
                try
                {
                    var provenance = publication.Provenance!;
                    await retentionHook.OnStoredAsync(new GeneratedMediaRetentionContext(
                        provenance.WorkspaceId,
                        provenance.StoredFileId,
                        provenance.GenerationJobId,
                        provenance.AssetId,
                        provenance.MovieTakeId,
                        provenance.RetainUntil,
                        "generation_succeeded"), stoppingToken);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Generated media retention registration was skipped safely. JobId={JobId}", claimedJob.Id);
                }
            }
            if (providerAttempt is not null)
                await CompletePublishedAttemptAsync(stoppingToken);
            logger.LogInformation(
                "Generation job execution completed. JobId={JobId}; JobType={JobType}; RequestId={RequestId}; ProviderKey={ProviderKey}; ProviderModel={ProviderModel}; ElapsedMs={ElapsedMs}; ProviderSpendReceiptPending={ProviderSpendReceiptPending}",
                claimedJob.Id, claimedJob.JobType, claimedJob.RequestId, result.Usage?.ProviderKey, result.Usage?.ModelKey,
                (long)Stopwatch.GetElapsedTime(executionStarted).TotalMilliseconds, providerAttempt is not null);
            await TryNotifyAsync(() => notifications.CreateGenerationCompletedAsync(claimedJob.Id, stoppingToken), claimedJob.Id, stoppingToken);
            if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(claimedJob.JobType))
            {
                var publication = publications.FirstOrDefault(item => item.Asset is not null);
                await dialogueExecutions.MarkReadyAsync(current.Id, claimedJob.ConcurrencyToken, publication?.Asset?.Id, publication?.CreatedFile?.Id, ReadDurationMilliseconds(publication?.Output.MetadataJson), publication?.Output.MetadataJson, result.Usage?.SafeMetadataJson, stoppingToken);
            }
            if (GenerationJobTypes.MovieSoundTypes.Contains(claimedJob.JobType))
            {
                var publication = publications.FirstOrDefault(item => item.Asset is not null);
                await db.MovieSoundTracks.Where(track => track.GenerationJobId == claimedJob.Id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(track => track.Status, MovieSoundStatuses.ReadyForReview)
                        .SetProperty(track => track.AssetId, publication == null ? (Guid?)null : publication.Asset!.Id)
                        .SetProperty(track => track.UpdatedAt, DateTime.UtcNow), stoppingToken);
            }
        }
        catch (GenerationAttemptStartRejectedException)
        {
            if (!publicationCommitted)
                foreach (var publication in publications) await publisher.DiscardAsync(publication, CancellationToken.None);
            logger.LogInformation(
                "Generation worker stopped before provider dispatch because its claim was no longer current. JobId={JobId}; RequestId={RequestId}",
                claimedJob.Id, claimedJob.RequestId);
        }
        catch (MovieVideoStaleWorkerException)
        {
            if (!publicationCommitted)
                foreach (var publication in publications) await publisher.DiscardAsync(publication, CancellationToken.None);
            if (movieVideo) await CancelExecutionAsync(CancellationToken.None);
            logger.LogWarning("Stale movie worker stopped without mutating the recovered execution. JobId={JobId}; RequestId={RequestId}", claimedJob.Id, claimedJob.RequestId);
        }
        catch (MovieVideoProviderCancelledException exception)
        {
            if (!publicationCommitted)
                foreach (var publication in publications) await publisher.DiscardAsync(publication, CancellationToken.None);
            if (GenerationJobTypes.MovieTypes.Contains(claimedJob.JobType))
            {
                if (string.Equals(claimedJob.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase))
                    await assemblyExecutions.MarkCancelledAsync(claimedJob.Id, claimedJob.ConcurrencyToken, CancellationToken.None);
                else if (!movieVideo)
                    await movieExecutions.MarkCancelledAsync(claimedJob.Id, claimedJob.ConcurrencyToken, CancellationToken.None);
            }
            if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(claimedJob.JobType))
                await dialogueExecutions.MarkCancelledAsync(claimedJob.Id, CancellationToken.None);
            await CancelExecutionAsync(stoppingToken, exception);
        }
        catch (OperationCanceledException exception) when (cancellation.IsCancellationRequested)
        {
            if (await TryRecoverCommittedPublicationAsync(exception))
                return;
            if (publicationOutcomeUnknown)
                return;
            if (!publicationCommitted)
                foreach (var publication in publications) await publisher.DiscardAsync(publication, CancellationToken.None);
            if (GenerationJobTypes.MovieTypes.Contains(claimedJob.JobType))
            {
                if (string.Equals(claimedJob.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase))
                    await assemblyExecutions.MarkCancelledAsync(claimedJob.Id, claimedJob.ConcurrencyToken, CancellationToken.None);
                else if (!movieVideo)
                    await movieExecutions.MarkCancelledAsync(claimedJob.Id, claimedJob.ConcurrencyToken, CancellationToken.None);
            }
            if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(claimedJob.JobType))
                await dialogueExecutions.MarkCancelledAsync(claimedJob.Id, CancellationToken.None);
            // The monitor also cancels a worker that lost its claim. Presentation spend,
            // the job update and the zero-charge ledger settle only for the winning owner.
            await CancelExecutionAsync(CancellationToken.None, exception);
            logger.LogInformation(
                "Generation job execution cancelled. JobId={JobId}; JobType={JobType}; RequestId={RequestId}; ElapsedMs={ElapsedMs}; ProviderSpendReceiptPending={ProviderSpendReceiptPending}",
                claimedJob.Id, claimedJob.JobType, claimedJob.RequestId, (long)Stopwatch.GetElapsedTime(executionStarted).TotalMilliseconds, providerAttempt is not null && !publicationCommitted);
        }
        catch (Exception exception)
        {
            if (await TryRecoverCommittedPublicationAsync(exception))
                return;
            if (publicationOutcomeUnknown)
                return;
            if (!publicationCommitted)
                foreach (var publication in publications) await publisher.DiscardAsync(publication, CancellationToken.None);
            var failureCode = MapFailureCode(exception, claimedJob.JobType);
            var failureClassification = GenerationFailureClassifier.Classify(failureCode);
            if (GenerationJobTypes.MovieTypes.Contains(claimedJob.JobType))
            {
                if (string.Equals(claimedJob.JobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase))
                    await assemblyExecutions.MarkFailedAsync(claimedJob.Id, claimedJob.ConcurrencyToken, failureCode, CancellationToken.None);
                else if (!movieVideo)
                    await movieExecutions.MarkFailedAsync(claimedJob.Id, claimedJob.ConcurrencyToken, failureCode, CancellationToken.None);
            }
            if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(claimedJob.JobType))
                await dialogueExecutions.MarkFailedAsync(claimedJob.Id, failureCode, CancellationToken.None);
            var failureUsage = providerUsage ?? (exception as DocumentGenerationStageException)?.Usage;
            failureUsage ??= (exception as MovieSoundOutputInvalidException)?.Usage;
            failureUsage ??= (exception as MovieVideoProviderOutputException)?.Usage;
            failureUsage ??= (exception as PresentationGenerationStageException)?.Usage;
            failureUsage ??= (exception as ResearchGenerationStageException)?.Usage;
            failureUsage ??= (exception as SocialGenerationStageException)?.Usage;
            failureUsage ??= ResolveMovieDialogueFailureUsage(exception);
            if (exception is MovieVideoProviderOutputException
                && GenerationJobTypes.MovieTypes.Contains(claimedJob.JobType))
                failureUsage = NormalizeMovieOutputFailureUsage(failureUsage);
            var qualityFailure = exception as GenerationQualityControlException ?? exception.InnerException as GenerationQualityControlException;
            if (qualityFailure is not null)
            {
                var qualityMetadata = JsonSerializer.Serialize(new
                {
                    qualityControl = new
                    {
                        outcome = qualityFailure.Classification.ToString(),
                        reasonCode = qualityFailure.ReasonCode,
                        category = qualityFailure.Result.Findings.FirstOrDefault()?.Category,
                    },
                });
                failureUsage = (failureUsage ?? new AiUsageMetadata("system", "unknown", null, null, null, 0m, 0m, 0, "quality_failed", true)) with
                {
                    SafeMetadataJson = qualityMetadata,
                };
            }
            if (providerAttempt is not null
                && providerSpendReceipt is null
                && !IsProvenPreDispatchFailure(exception))
            {
                await RefreshMovieProviderAttemptAsync(providerAttempt, CancellationToken.None);
                providerSpendReceipt = ProviderSpendReceiptValidation.TryGetPersistedReceipt(providerAttempt)
                    ?? await budget.VerifyProviderSpendReceiptAsync(
                        claimedJob, providerAttempt, failureUsage, CancellationToken.None);
            }
            if (string.Equals(claimedJob.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase))
            {
                var stage = (exception as DocumentGenerationStageException)?.Stage ?? DocumentGenerationStages.Execution;
                var providerException = exception as AiProviderException ?? exception.InnerException as AiProviderException;
                logger.LogError("Document generation failed. JobId={JobId}; RequestId={RequestId}; Stage={Stage}; ErrorCode={ErrorCode}; FailureCategory={FailureCategory}; Retryable={Retryable}; ExceptionType={ExceptionType}; ProviderFailureCategory={ProviderFailureCategory}; ProviderHttpStatus={ProviderHttpStatus}; ProviderErrorCode={ProviderErrorCode}; ModelKey={ModelKey}; StructuredOutput={StructuredOutput}; Streaming={Streaming}; ElapsedMs={ElapsedMs}",
                    claimedJob.Id,
                    claimedJob.RequestId,
                    stage,
                    failureCode,
                    failureClassification.Category,
                    failureClassification.Retryable,
                    exception.GetType().Name,
                    providerException?.FailureCategory,
                    providerException?.HttpStatusCode,
                    providerException?.ProviderErrorCode,
                    providerException?.ModelKey,
                    providerException?.StructuredOutputRequested,
                    providerException?.StreamingRequested,
                    (long)Stopwatch.GetElapsedTime(executionStarted).TotalMilliseconds);
            }
            else if (string.Equals(claimedJob.JobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase))
            {
                var stage = (exception as PresentationGenerationStageException)?.Stage ?? PresentationGenerationStages.Execution;
                var providerException = exception as AiProviderException ?? exception.InnerException as AiProviderException;
                logger.LogError("Presentation generation failed. JobId={JobId}; RequestId={RequestId}; Stage={Stage}; ErrorCode={ErrorCode}; FailureCategory={FailureCategory}; Retryable={Retryable}; ExceptionType={ExceptionType}; ProviderFailureCategory={ProviderFailureCategory}; ProviderHttpStatus={ProviderHttpStatus}; ProviderErrorCode={ProviderErrorCode}; ModelKey={ModelKey}; StructuredOutput={StructuredOutput}; Streaming={Streaming}; ElapsedMs={ElapsedMs}",
                    claimedJob.Id,
                    claimedJob.RequestId,
                    stage,
                    failureCode,
                    failureClassification.Category,
                    failureClassification.Retryable,
                    exception.GetType().Name,
                    providerException?.FailureCategory,
                    providerException?.HttpStatusCode,
                    providerException?.ProviderErrorCode,
                    providerException?.ModelKey,
                    providerException?.StructuredOutputRequested,
                    providerException?.StreamingRequested,
                    (long)Stopwatch.GetElapsedTime(executionStarted).TotalMilliseconds);
            }
            else if (string.Equals(claimedJob.JobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase))
            {
                var stage = (exception as ResearchGenerationStageException)?.Stage ?? ResearchGenerationStages.Report;
                var providerException = exception as AiProviderException ?? exception.InnerException as AiProviderException;
                var searchDetails = exception.InnerException switch
                {
                    ResearchSearchFailedException failed => failed.Details,
                    ResearchSearchUnavailableException unavailable => unavailable.Details,
                    _ => null,
                };
                logger.LogError("Research generation failed. JobId={JobId}; RequestId={RequestId}; Stage={Stage}; ErrorCode={ErrorCode}; FailureCategory={FailureCategory}; Retryable={Retryable}; ExceptionType={ExceptionType}; ProviderFailureCategory={ProviderFailureCategory}; ProviderHttpStatus={ProviderHttpStatus}; ProviderErrorCode={ProviderErrorCode}; SearchHttpStatus={SearchHttpStatus}; SearchErrorType={SearchErrorType}; SearchErrorCode={SearchErrorCode}; SearchErrorParam={SearchErrorParam}; ModelKey={ModelKey}; ElapsedMs={ElapsedMs}",
                    claimedJob.Id,
                    claimedJob.RequestId,
                    stage,
                    failureCode,
                    failureClassification.Category,
                    failureClassification.Retryable,
                    exception.GetType().Name,
                    providerException?.FailureCategory,
                    providerException?.HttpStatusCode,
                    providerException?.ProviderErrorCode,
                    searchDetails?.HttpStatusCode,
                    searchDetails?.ErrorType,
                    searchDetails?.ErrorCode,
                    searchDetails?.ErrorParam,
                    providerException?.ModelKey,
                    (long)Stopwatch.GetElapsedTime(executionStarted).TotalMilliseconds);
            }
            else if (string.Equals(claimedJob.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase))
            {
                var stage = (exception as SocialGenerationStageException)?.Stage ?? SocialGenerationStages.Execution;
                var providerException = exception as AiProviderException ?? exception.InnerException as AiProviderException;
                logger.LogError("Social generation failed. JobId={JobId}; RequestId={RequestId}; Stage={Stage}; ErrorCode={ErrorCode}; FailureCategory={FailureCategory}; Retryable={Retryable}; ExceptionType={ExceptionType}; ProviderFailureCategory={ProviderFailureCategory}; ProviderHttpStatus={ProviderHttpStatus}; ProviderErrorCode={ProviderErrorCode}; ModelKey={ModelKey}; StructuredOutput={StructuredOutput}; ElapsedMs={ElapsedMs}",
                    claimedJob.Id,
                    claimedJob.RequestId,
                    stage,
                    failureCode,
                    failureClassification.Category,
                    failureClassification.Retryable,
                    exception.GetType().Name,
                    providerException?.FailureCategory,
                    providerException?.HttpStatusCode,
                    providerException?.ProviderErrorCode,
                    providerException?.ModelKey,
                    providerException?.StructuredOutputRequested,
                    (long)Stopwatch.GetElapsedTime(executionStarted).TotalMilliseconds);
            }
            else
            {
                logger.LogError("Generation job execution failed. JobId={JobId}; WorkspaceId={WorkspaceId}; JobType={JobType}; RequestId={RequestId}; FailureCode={FailureCode}; FailureCategory={FailureCategory}; Retryable={Retryable}; ExceptionType={ExceptionType}; ElapsedMs={ElapsedMs}; ProviderSpendReceiptPending={ProviderSpendReceiptPending}",
                    claimedJob.Id, claimedJob.WorkspaceId, claimedJob.JobType, claimedJob.RequestId, failureCode, failureClassification.Category, failureClassification.Retryable, exception.GetType().Name,
                    (long)Stopwatch.GetElapsedTime(executionStarted).TotalMilliseconds, providerAttempt is not null);
            }
            var settled = await FailAsync(db, usage, claimedJob, failureCode, FailureMessage(failureCode), failureUsage,
                claimedJob.ConcurrencyToken, stoppingToken, budget, movieExecutions, providerAttempt,
                providerWasDispatched: !IsProvenPreDispatchFailure(exception),
                verifiedReceipt: providerSpendReceipt);
            if (!settled)
            {
                if (researchOrSocial)
                {
                    // A losing Research/Social claim must stop local work without notifying or mutating the winner's state.
                    providerUsage = failureUsage;
                    await CancelExecutionAsync(CancellationToken.None);
                }
                return;
            }
            if (!settled)
                return;
            logger.LogInformation(
                "Generation job failure finalized. JobId={JobId}; JobType={JobType}; RequestId={RequestId}; FailureCode={FailureCode}; ProviderSpendReceiptPending={ProviderSpendReceiptPending}",
                claimedJob.Id, claimedJob.JobType, claimedJob.RequestId, failureCode, providerAttempt is not null);
            await TryNotifyAsync(() => notifications.CreateGenerationFailedAsync(claimedJob.Id, stoppingToken), claimedJob.Id, stoppingToken);
        }
        finally
        {
            cancellation.Cancel();
            try { await monitor; } catch (OperationCanceledException) { }
        }
    }

    private async Task MonitorCancellationAndLeaseAsync(Guid jobId, Guid concurrencyToken, string workerId, int workerIndex, CancellationTokenSource cancellation, CancellationToken stoppingToken)
    {
        var nextRenewalAt = DateTime.UtcNow;
        var nextHeartbeatAt = DateTime.UtcNow;
        try
        {
            while (!stoppingToken.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var now = DateTime.UtcNow;
                var current = await db.GenerationJobs.AsNoTracking()
                    .Where(job => job.Id == jobId)
                    .Select(job => new { job.Status, job.ConcurrencyToken, job.CancellationRequested, job.RequestId })
                    .FirstOrDefaultAsync(stoppingToken);
                if (current is null || current.Status != GenerationJobStatus.Running || current.ConcurrencyToken != concurrencyToken || current.CancellationRequested)
                {
                    logger.LogWarning(
                        "Generation job lease or cancellation state changed during execution. JobId={JobId}; RequestId={RequestId}; Status={Status}; CancellationRequested={CancellationRequested}",
                        jobId, current?.RequestId, current?.Status, current?.CancellationRequested);
                    cancellation.Cancel();
                    return;
                }

                if (now >= nextHeartbeatAt)
                {
                    await TouchWorkerHeartbeatSafelyAsync(db, workerId, workerIndex, jobId, null, 0, now, stoppingToken);
                    nextHeartbeatAt = now.AddSeconds(Math.Clamp(settings.HeartbeatStaleAfterSeconds / 2, 15, 60));
                }

                if (now >= nextRenewalAt)
                {
                    var claimExpiresAt = now.AddMinutes(Math.Max(2, settings.ClaimLeaseMinutes));
                    var renewed = await db.GenerationJobs
                        .Where(job => job.Id == jobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.ClaimExpiresAt, claimExpiresAt), stoppingToken);
                    if (renewed == 0)
                    {
                        logger.LogWarning("Generation job lease renewal lost. JobId={JobId}; RequestId={RequestId}", jobId, current.RequestId);
                        cancellation.Cancel();
                        return;
                    }
                    logger.LogDebug("Generation job heartbeat renewed. JobId={JobId}; RequestId={RequestId}; ClaimExpiresAt={ClaimExpiresAt}", jobId, current.RequestId, claimExpiresAt);
                    nextRenewalAt = now.AddMilliseconds(Math.Max(1000, settings.LeaseRenewalIntervalMilliseconds));
                }
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(10, settings.CancellationPollMilliseconds)), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Generation job heartbeat monitor stopped safely. JobId={JobId}", jobId);
            cancellation.Cancel();
        }
    }

    private async Task TouchWorkerHeartbeatSafelyAsync(
        TaslimDbContext db,
        string workerId,
        int workerIndex,
        Guid? activeJobId,
        DateTime? claimedAt,
        int consecutiveFailures,
        DateTime now,
        CancellationToken cancellationToken)
    {
        try
        {
            await TouchWorkerHeartbeatAsync(db, workerId, workerIndex, activeJobId, claimedAt, consecutiveFailures, now, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Generation worker heartbeat was skipped safely. WorkerId={WorkerId}", workerId);
        }
    }

    private async Task TouchWorkerHeartbeatAsync(
        TaslimDbContext db,
        string workerId,
        int workerIndex,
        Guid? activeJobId,
        DateTime? claimedAt,
        int consecutiveFailures,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var heartbeat = await db.GenerationWorkerHeartbeats.SingleOrDefaultAsync(item => item.WorkerId == workerId, cancellationToken);
        if (heartbeat is null)
        {
            heartbeat = new GenerationWorkerHeartbeat
            {
                Id = Guid.NewGuid(),
                WorkerId = workerId,
                InstanceId = instanceId,
                WorkerIndex = workerIndex,
                WorkerConcurrency = Math.Max(1, settings.WorkerConcurrency),
                Status = GenerationWorkerStatuses.Running,
                StartedAt = now,
            };
            db.GenerationWorkerHeartbeats.Add(heartbeat);
        }
        heartbeat.Status = GenerationWorkerStatuses.Running;
        heartbeat.LastSeenAt = now;
        heartbeat.ActiveJobId = activeJobId;
        heartbeat.ConsecutiveIterationFailures = consecutiveFailures;
        if (claimedAt.HasValue) heartbeat.LastClaimedAt = claimedAt;
        if (!activeJobId.HasValue) heartbeat.LastCompletedAt = now;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<int> UpdateProgressAsync(Guid jobId, Guid concurrencyToken, int progress, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.GenerationJobs.Where(job => job.Id == jobId && job.Status == GenerationJobStatus.Running && job.ConcurrencyToken == concurrencyToken)
            .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.ProgressPercent, Math.Clamp(progress, 0, 100)), cancellationToken);
    }

    private async Task UpdateProgressSafelyAsync(Guid jobId, Guid concurrencyToken, int progress, CancellationToken cancellationToken)
    {
        try
        {
            await UpdateProgressAsync(jobId, concurrencyToken, progress, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning("Generation job progress update was skipped. JobId={JobId}; ExceptionType={ExceptionType}", jobId, exception.GetType().Name);
        }
    }

    private async Task TryNotifyAsync(Func<Task> action, Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            if (await NotificationDeliveryRetry.TryExecuteAsync(action, cancellationToken: cancellationToken)) return;
            logger.LogWarning("Generation notification delivery failed after bounded retries. JobId={JobId}; MaxAttempts={MaxAttempts}",
                jobId, NotificationDeliveryRetry.DefaultMaxAttempts);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Generation notification delivery was skipped safely after retry handling. JobId={JobId}", jobId);
        }
    }

    private sealed class SerializedProgress(Func<int, Task> writer) : IProgress<int>
    {
        private readonly object gate = new();
        private Task pending = Task.CompletedTask;

        public void Report(int value)
        {
            lock (gate)
            {
                pending = pending.ContinueWith(_ => writer(value), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
            }
        }

        public Task DrainAsync()
        {
            lock (gate) return pending;
        }
    }

    private static string AddPublishedAssetReference(string resultJson, IReadOnlyList<PreparedGenerationOutput> publications)
    {
        var asset = publications.Select(item => item.Asset).FirstOrDefault(item => item is not null);
        if (asset is null) return resultJson;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return resultJson;
            var values = new Dictionary<string, object?>();
            foreach (var property in document.RootElement.EnumerateObject()) values[property.Name] = property.Value.Clone();
            values["assetId"] = asset.Id;
            values["representations"] = asset.Representations.OrderBy(item => item.RepresentationType).Select(item => new
            {
                id = item.Id,
                type = item.RepresentationType,
                fileName = item.FileName,
                contentType = item.ContentType,
            }).ToArray();
            return JsonSerializer.Serialize(values);
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new { assetId = asset.Id });
        }
    }

    private static void AttachAssetRepresentations(IReadOnlyList<PreparedGenerationOutput> publications)
    {
        var asset = publications.Select(item => item.Asset).FirstOrDefault(item => item is not null);
        if (asset is null) return;
        foreach (var publication in publications)
        {
            var file = publication.CreatedFile;
            if (file is null) continue;
            var representationType = file.Extension.TrimStart('.').ToLowerInvariant();
            if (representationType is not (AssetRepresentationTypes.Docx or AssetRepresentationTypes.Pdf or AssetRepresentationTypes.Pptx)) continue;
            asset.Representations.Add(new AssetRepresentation
            {
                Id = Guid.NewGuid(),
                AssetId = asset.Id,
                StoredFileId = file.Id,
                RepresentationType = representationType,
                FileName = file.OriginalFileName,
                ContentType = file.ContentType,
                SizeBytes = file.SizeBytes,
                CreatedAt = DateTime.UtcNow,
            });
        }
    }

    private static async Task<GenerationProviderAttempt?> FindUnresolvedProviderAttemptAsync(
        TaslimDbContext db,
        Guid jobId,
        GenerationProviderAttempt? currentAttempt,
        CancellationToken cancellationToken)
    {
        if (currentAttempt is not null)
            return ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(currentAttempt)
                || currentAttempt.Status == GenerationProviderAttemptStatus.Rejected ? null : currentAttempt;
        return await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == jobId && item.Status != GenerationProviderAttemptStatus.Rejected)
            .Where(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression)
            .OrderByDescending(item => item.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static async Task<bool> CancelRunningAsync(TaslimDbContext db, IGenerationJobUsageService usage,
        GenerationJob job, Guid concurrencyToken, CancellationToken cancellationToken, IGenerationBudgetService budget,
        MovieVideoExecutionStore movieExecutions, GenerationProviderAttempt? unresolvedAttempt,
        VerifiedProviderSpendReceipt? verifiedReceipt = null, AiUsageMetadata? providerUsage = null,
        bool providerCancelled = false)
    {
        var now = DateTime.UtcNow;
        var movieVideo = MovieVideoBudgetAttempt.IsVideoJob(job.JobType);
        var presentation = job.JobType == GenerationJobTypes.PresentationGenerate;
        var researchOrSocial = GenerationProviderRecovery.AppliesTo(job.JobType);
        await using var finalization = await db.Database.BeginTransactionAsync(cancellationToken);
        var current = db.GenerationJobs
            .Where(item => item.Id == job.Id && item.Status == GenerationJobStatus.Running && item.ConcurrencyToken == concurrencyToken)
            .Where(item => (!(presentation || researchOrSocial || movieVideo) || item.ClaimExpiresAt > now))
            .Where(item => !movieVideo || providerCancelled || item.CancellationRequested);
        if (movieVideo)
        {
            // Fence the Movie sidecar update with the winning claim. A shutdown/takeover
            // that did not receive provider cancellation leaves the job and hold recoverable.
            if (await current.ExecuteUpdateAsync(update => update.SetProperty(row => row.ConcurrencyToken, row => row.ConcurrencyToken), cancellationToken) == 0)
                return false;
            await movieExecutions.MarkCancelledAsync(job.Id, concurrencyToken, cancellationToken);
        }
        var cancelled = await current.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, GenerationJobStatus.Cancelled)
                .SetProperty(item => item.ErrorCode, CancellationCode(job))
                .SetProperty(item => item.ErrorMessage, "The job was cancelled.")
                .SetProperty(item => item.CancelledAt, now)
                .SetProperty(item => item.ClaimExpiresAt, (DateTime?)null), cancellationToken);
        if (cancelled == 0)
        {
            await finalization.RollbackAsync(cancellationToken);
            return false;
        }
        if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(job.JobType))
        {
            await db.MovieDialogueTakes.Where(take => take.GenerationJobId == job.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(take => take.Status, MovieDialogueTakeStatuses.Cancelled).SetProperty(take => take.UpdatedAt, now), cancellationToken);
            await db.MovieDialogueLines.Where(line => line.Takes.Any(take => take.GenerationJobId == job.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(line => line.Status, MovieDialogueLineStatuses.Draft).SetProperty(line => line.UpdatedAt, now), cancellationToken);
        }
        if (GenerationJobTypes.MovieSoundTypes.Contains(job.JobType))
            await db.MovieSoundTracks.Where(track => track.GenerationJobId == job.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(track => track.Status, MovieSoundStatuses.Cancelled).SetProperty(track => track.UpdatedAt, now), cancellationToken);

        unresolvedAttempt = await FindUnresolvedProviderAttemptAsync(db, job.Id, unresolvedAttempt, cancellationToken);
        if (movieVideo && unresolvedAttempt is not null && verifiedReceipt is null
            && await MovieVideoBudgetAttempt.IsProvenUnsubmittedAsync(db, job, unresolvedAttempt, cancellationToken))
        {
            // Only the durable absence of the submission marker together with matching
            // attempt, quote-reservation and canonical clip ownership proves no spend.
            await budget.CompleteAttemptAsync(unresolvedAttempt, null, false,
                GenerationProviderAttemptStatus.NotDispatched, CancellationCode(job), cancellationToken);
            unresolvedAttempt = null;
        }

        var transaction = await usage.BeginAsync(job, cancellationToken: cancellationToken);
        if (unresolvedAttempt is not null)
        {
            var receiptSettled = verifiedReceipt is not null
                && await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                    unresolvedAttempt, verifiedReceipt, GenerationProviderAttemptStatus.Cancelled,
                    CancellationCode(job), cancellationToken);
            if (receiptSettled)
            {
                var verifiedUsage = ProviderSpendReceiptValidation.WithVerifiedCost(
                    providerUsage, unresolvedAttempt, verifiedReceipt!);
                await usage.CancelAsync(transaction, CancellationCode(job), verifiedUsage, cancellationToken);
            }
            else
            {
                await budget.CompleteAttemptAsync(unresolvedAttempt, null, false,
                    GenerationProviderAttemptStatus.SpendPending, GenerationJobErrorCodes.Cancelled, cancellationToken);
                await usage.RecordPendingTelemetryAsync(transaction, providerUsage, cancellationToken);
                transaction.FailureCode = CancellationCode(job);
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        else
        {
            var evidence = GenerationProviderRecovery.AppliesTo(job.JobType) ? NoSpendUsage(job) : null;
            await usage.CancelAsync(transaction, CancellationCode(job), evidence, cancellationToken);
        }
        if (movieVideo && !providerCancelled)
            await movieExecutions.ScheduleCancellationAsync(job.Id, cancellationToken);
        await finalization.CommitAsync(cancellationToken);
        if (movieVideo && !providerCancelled)
            await movieExecutions.TryCancelPendingAsync(job.Id, CancellationToken.None);
        return true;
    }

    private static bool IsProvenPreDispatchFailure(Exception exception) =>
        exception is MovieProviderUnavailableException { WasDispatched: false }
        || exception is MovieSoundProviderUnavailableException { WasDispatched: false }
        || exception is GenerationStudioUnavailableException
        || exception is MovieDialogueVoiceProviderUnavailableException
        || exception is VoiceProviderConfigurationException
        || exception is DocumentGenerationStageException { Stage: DocumentGenerationStages.Validation };

    internal static async Task<bool> FailAsync(TaslimDbContext db, IGenerationJobUsageService usage,
        GenerationJob job, string code, string message, AiUsageMetadata? providerUsage, Guid concurrencyToken,
        CancellationToken cancellationToken, IGenerationBudgetService budget, MovieVideoExecutionStore movieExecutions,
        GenerationProviderAttempt? unresolvedAttempt = null, bool providerWasDispatched = true,
        VerifiedProviderSpendReceipt? verifiedReceipt = null)
    {
        var now = DateTime.UtcNow;
        var movieVideo = MovieVideoBudgetAttempt.IsVideoJob(job.JobType);
        var fenced = GenerationProviderRecovery.AppliesTo(job.JobType) || movieVideo;
        await using var finalization = await db.Database.BeginTransactionAsync(cancellationToken);
        // A durable cancellation outranks a later provider failure. Let the database elect the
        // outcome before classifying the attempt or settling its ledger entry.
        var current = db.GenerationJobs
            .Where(item => item.Id == job.Id && item.Status == GenerationJobStatus.Running
                && item.ConcurrencyToken == concurrencyToken && !item.CancellationRequested)
            .Where(item => !fenced || item.ClaimExpiresAt > now);
        if (movieVideo && await current.ExecuteUpdateAsync(update => update.SetProperty(row => row.ConcurrencyToken, row => row.ConcurrencyToken), cancellationToken) == 1)
            await movieExecutions.MarkFailedAsync(job.Id, concurrencyToken, code, cancellationToken);
        var failed = await current.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, GenerationJobStatus.Failed)
                .SetProperty(item => item.ErrorCode, code)
                .SetProperty(item => item.ErrorMessage, message)
                .SetProperty(item => item.FailedAt, now)
                .SetProperty(item => item.ClaimExpiresAt, (DateTime?)null), cancellationToken);
        if (failed == 0)
        {
            await finalization.RollbackAsync(cancellationToken);
            await finalization.DisposeAsync();
            // Cancellation may have won immediately before the failure write. The existing
            // finalizer checks the claim token and (for Presentation) the live lease again.
            var cancellationRecorded = await db.GenerationJobs.AsNoTracking().AnyAsync(item =>
                item.Id == job.Id && item.CancellationRequested &&
                item.Status == GenerationJobStatus.Running && item.ConcurrencyToken == concurrencyToken, cancellationToken);
            if (cancellationRecorded && await CancelRunningAsync(db, usage, job, concurrencyToken, cancellationToken,
                    budget, movieExecutions, unresolvedAttempt, verifiedReceipt, providerUsage))
                return false;
            return false;
        }
        if (GenerationJobTypes.MovieSoundTypes.Contains(job.JobType))
            await db.MovieSoundTracks.Where(track => track.GenerationJobId == job.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(track => track.Status, MovieSoundStatuses.Failed).SetProperty(track => track.UpdatedAt, now), cancellationToken);

        unresolvedAttempt = await FindUnresolvedProviderAttemptAsync(db, job.Id, unresolvedAttempt, cancellationToken);
        if (unresolvedAttempt is not null && movieVideo
            && await MovieVideoBudgetAttempt.IsProvenUnsubmittedAsync(db, job, unresolvedAttempt, cancellationToken))
        {
            await budget.CompleteAttemptAsync(unresolvedAttempt, null, false,
                GenerationProviderAttemptStatus.NotDispatched, code, cancellationToken);
            unresolvedAttempt = null;
        }
        else if (unresolvedAttempt is not null && !movieVideo && !providerWasDispatched)
        {
            await budget.CompleteAttemptAsync(unresolvedAttempt, null, false,
                GenerationProviderAttemptStatus.NotDispatched, code, cancellationToken);
            unresolvedAttempt = null;
        }

        var transaction = await usage.BeginAsync(job, cancellationToken: cancellationToken);
        if (unresolvedAttempt is not null)
        {
            var receiptSettled = verifiedReceipt is not null
                && await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                    unresolvedAttempt, verifiedReceipt, GenerationProviderAttemptStatus.Failed, code, cancellationToken);
            if (receiptSettled)
            {
                var verifiedUsage = ProviderSpendReceiptValidation.WithVerifiedCost(
                    providerUsage, unresolvedAttempt, verifiedReceipt!);
                await usage.FailAsync(transaction, code, verifiedUsage, cancellationToken);
            }
            else
            {
                await budget.CompleteAttemptAsync(unresolvedAttempt, null, false,
                    GenerationProviderAttemptStatus.SpendPending, code, cancellationToken);
                // This API intentionally records pending telemetry only for the Research/Social ledger path.
                await usage.RecordPendingTelemetryAsync(transaction, providerUsage, cancellationToken);
                transaction.FailureCode = code;
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        else
        {
            var evidence = GenerationProviderRecovery.AppliesTo(job.JobType) ? NoSpendUsage(job)
                : job.JobType is GenerationJobTypes.SystemTest or GenerationJobTypes.MovieAssembly ? providerUsage : null;
            await usage.FailAsync(transaction, code, evidence, cancellationToken);
        }
        await finalization.CommitAsync(cancellationToken);
        return true;
    }

    private static string CancellationCode(GenerationJob job) =>
        GenerationJobTypes.MovieDialogueVoiceTypes.Contains(job.JobType)
            ? GenerationJobErrorCodes.MovieDialogueVoiceCancelled
            : GenerationJobTypes.MovieTypes.Contains(job.JobType)
            ? GenerationJobErrorCodes.MovieCancelled
            : GenerationJobTypes.MovieSoundTypes.Contains(job.JobType)
                ? GenerationJobErrorCodes.MovieSoundCancelled
            : string.Equals(job.JobType, GenerationJobTypes.ImageGenerate, StringComparison.OrdinalIgnoreCase)
            ? GenerationJobErrorCodes.ImageCancelled
            : string.Equals(job.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase)
                ? GenerationJobErrorCodes.DocumentCancelled
            : string.Equals(job.JobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase)
                ? GenerationJobErrorCodes.PresentationCancelled
            : string.Equals(job.JobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)
                ? GenerationJobErrorCodes.ResearchCancelled
            : string.Equals(job.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
                ? GenerationJobErrorCodes.SocialCancelled
            : string.Equals(job.JobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase)
                ? GenerationJobErrorCodes.MusicCancelled
            : string.Equals(job.JobType, GenerationJobTypes.VoiceGenerate, StringComparison.OrdinalIgnoreCase)
                ? GenerationJobErrorCodes.VoiceCancelled
            : GenerationJobErrorCodes.Cancelled;

    internal static AiUsageMetadata? ResolveMovieDialogueFailureUsage(Exception exception) =>
        (exception as MovieDialogueVoiceOutputInvalidException)?.Usage;

    private static string MapFailureCode(Exception exception, string jobType)
    {
        if (exception is GenerationStudioUnavailableException studioUnavailable) return studioUnavailable.Code;
        if (exception is GenerationNoBillableAssetException) return GenerationJobErrorCodes.NoBillableAsset;
        if (exception is GenerationBudgetRejectedException budgetRejected) return budgetRejected.Code;
        var qualityFailure = exception as GenerationQualityControlException ?? exception.InnerException as GenerationQualityControlException;
        if (qualityFailure is not null)
        {
            if (string.Equals(jobType, GenerationJobTypes.ImageGenerate, StringComparison.OrdinalIgnoreCase)) return GenerationJobErrorCodes.ImageOutputInvalid;
            if (string.Equals(jobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase)) return GenerationJobErrorCodes.DocumentOutputInvalid;
            if (string.Equals(jobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase)) return GenerationJobErrorCodes.PresentationOutputInvalid;
            if (string.Equals(jobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)) return GenerationJobErrorCodes.ResearchOutputInvalid;
            if (string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)) return GenerationJobErrorCodes.SocialOutputInvalid;
            if (GenerationJobTypes.MovieSoundTypes.Contains(jobType)) return GenerationJobErrorCodes.MovieSoundOutputInvalid;
            if (GenerationJobTypes.MovieTypes.Contains(jobType)) return GenerationJobErrorCodes.MovieOutputInvalid;
            if (string.Equals(jobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase)) return GenerationJobErrorCodes.MusicOutputInvalid;
            if (string.Equals(jobType, GenerationJobTypes.VoiceGenerate, StringComparison.OrdinalIgnoreCase)) return GenerationJobErrorCodes.VoiceOutputInvalid;
        }
        if (string.Equals(jobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase))
        {
            return exception switch
            {
                DocumentGenerationStageException staged => staged.Code,
                DocumentRequestValidationException validation => validation.Code,
                DocumentContextLimitException => GenerationJobErrorCodes.DocumentContextTooLarge,
                DocumentOutputValidationException => GenerationJobErrorCodes.DocumentOutputInvalid,
                AiProviderException providerException => DocumentGenerationFailureCodes.ForProvider(providerException),
                FileStorageUnavailableException => GenerationJobErrorCodes.DocumentStorageFailed,
                FileStorageOperationException => GenerationJobErrorCodes.DocumentStorageFailed,
                FileUploadValidationException => GenerationJobErrorCodes.DocumentStorageFailed,
                AiProviderUnavailableException => GenerationJobErrorCodes.DocumentProviderUnavailable,
                AiProviderTimeoutException => GenerationJobErrorCodes.DocumentProviderUnavailable,
                _ => GenerationJobErrorCodes.DocumentGenerationFailed,
            };
        }
        if (string.Equals(jobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase))
        {
            return exception switch
            {
                PresentationGenerationStageException staged => staged.Code,
                PresentationRequestValidationException validation => validation.Code,
                PresentationContextLimitException => GenerationJobErrorCodes.PresentationContextTooLarge,
                PresentationOutputValidationException => GenerationJobErrorCodes.PresentationOutputInvalid,
                AiProviderException providerException => PresentationGenerationFailureCodes.ForProvider(providerException),
                FileStorageUnavailableException or FileStorageOperationException or FileUploadValidationException => GenerationJobErrorCodes.PresentationStorageFailed,
                AiProviderUnavailableException or AiProviderTimeoutException => GenerationJobErrorCodes.PresentationProviderUnavailable,
                _ => GenerationJobErrorCodes.PresentationGenerationFailed,
            };
        }
        if (string.Equals(jobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase))
        {
            return exception switch
            {
                ResearchGenerationStageException staged => staged.Code,
                ResearchRequestValidationException validation => validation.Code,
                ResearchContextLimitException => GenerationJobErrorCodes.ResearchContextTooLarge,
                ResearchCitationValidationException => GenerationJobErrorCodes.ResearchCitationValidationFailed,
                ResearchOutputValidationException or ResearchOutputInvalidException => GenerationJobErrorCodes.ResearchOutputInvalid,
                ResearchSearchUnavailableException or ResearchSearchTimeoutException => GenerationJobErrorCodes.ResearchSearchUnavailable,
                ResearchSearchFailedException => GenerationJobErrorCodes.ResearchSearchFailed,
                AiProviderException or AiProviderUnavailableException or AiProviderTimeoutException => GenerationJobErrorCodes.ResearchProviderUnavailable,
                FileStorageUnavailableException or FileStorageOperationException or FileUploadValidationException => GenerationJobErrorCodes.ResearchStorageFailed,
                _ => GenerationJobErrorCodes.ResearchGenerationFailed,
            };
        }
        if (string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase))
        {
            return exception switch
            {
                SocialGenerationStageException staged => staged.Code,
                SocialRequestValidationException validation => validation.Code,
                SocialContextLimitException => GenerationJobErrorCodes.SocialContextTooLarge,
                SocialOutputValidationException => GenerationJobErrorCodes.SocialOutputInvalid,
                AiProviderException providerException => SocialGenerationFailureCodes.ForProvider(providerException),
                FileStorageUnavailableException or FileStorageOperationException or FileUploadValidationException => GenerationJobErrorCodes.SocialStorageFailed,
                AiProviderUnavailableException or AiProviderTimeoutException => GenerationJobErrorCodes.SocialProviderUnavailable,
                _ => GenerationJobErrorCodes.SocialGenerationFailed,
            };
        }
        if (GenerationJobTypes.MovieDialogueVoiceTypes.Contains(jobType))
        {
            return exception switch
            {
                MovieDialogueVoiceRequestValidationException validation => validation.Code,
                MovieDialogueVoiceProviderUnavailableException => GenerationJobErrorCodes.MovieDialogueVoiceProviderUnavailable,
                MovieDialogueVoiceOutputInvalidException => GenerationJobErrorCodes.MovieDialogueVoiceOutputInvalid,
                FileStorageUnavailableException or FileStorageOperationException or FileUploadValidationException => GenerationJobErrorCodes.VoiceOutputStorageFailed,
                _ => GenerationJobErrorCodes.MovieDialogueVoiceGenerationFailed,
            };
        }
        if (GenerationJobTypes.MovieSoundTypes.Contains(jobType))
        {
            return exception switch
            {
                MovieSoundRequestValidationException validation => validation.Code,
                MovieSoundProviderUnavailableException => GenerationJobErrorCodes.MovieSoundProviderUnavailable,
                MovieSoundOutputInvalidException => GenerationJobErrorCodes.MovieSoundOutputInvalid,
                FileStorageUnavailableException or FileStorageOperationException or FileUploadValidationException => GenerationJobErrorCodes.MovieSoundOutputStorageFailed,
                _ => GenerationJobErrorCodes.MovieSoundGenerationFailed,
            };
        }
        if (GenerationJobTypes.MovieTypes.Contains(jobType))
        {
            return exception switch
            {
                MovieFinalAssemblyUnavailableException => GenerationJobErrorCodes.MovieAssemblyProviderUnavailable,
                MovieFinalAssemblyQualityControlException => GenerationJobErrorCodes.MovieAssemblyQcFailed,
                MovieFinalAssemblyExecutionException assemblyException => assemblyException.Code,
                VideoGenerationAdapterExecutionException adapterException => adapterException.Category switch
                {
                    VideoGenerationFailureCategory.Unavailable or VideoGenerationFailureCategory.Authentication => GenerationJobErrorCodes.MovieProviderUnavailable,
                    VideoGenerationFailureCategory.TimedOut => GenerationJobErrorCodes.MovieProviderTimeout,
                    VideoGenerationFailureCategory.UnsupportedCapability or VideoGenerationFailureCategory.InvalidRequest => GenerationJobErrorCodes.MovieProviderUnsupportedRequest,
                    VideoGenerationFailureCategory.Cancelled or VideoGenerationFailureCategory.StaleEvent => GenerationJobErrorCodes.MovieCancelled,
                    VideoGenerationFailureCategory.ArtifactUnavailable or VideoGenerationFailureCategory.MalformedResponse => GenerationJobErrorCodes.MovieOutputInvalid,
                    _ => GenerationJobErrorCodes.MovieGenerationFailed,
                },
                MovieProviderUnavailableException => GenerationJobErrorCodes.MovieProviderUnavailable,
                MovieVideoProviderTimeoutException => GenerationJobErrorCodes.MovieProviderTimeout,
                MovieVideoStaleWorkerException => GenerationJobErrorCodes.MovieCancelled,
                MovieVideoProviderCancelledException => GenerationJobErrorCodes.MovieCancelled,
                MovieVideoProviderException providerException when providerException.Code == GenerationJobErrorCodes.MovieProviderUnavailable => GenerationJobErrorCodes.MovieProviderUnavailable,
                MovieVideoProviderException providerException when providerException.Code == GenerationJobErrorCodes.MovieProviderUnsupportedRequest => GenerationJobErrorCodes.MovieProviderUnsupportedRequest,
                MovieVideoProviderException => GenerationJobErrorCodes.MovieGenerationFailed,
                MovieVideoProviderOutputException => GenerationJobErrorCodes.MovieOutputInvalid,
                FileStorageUnavailableException or FileStorageOperationException or FileUploadValidationException => GenerationJobErrorCodes.MovieOutputStorageFailed,
                _ => GenerationJobErrorCodes.MovieGenerationFailed,
            };
        }
        if (string.Equals(jobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase))
        {
            return exception switch
            {
                MusicRequestValidationException validation => validation.Code,
                MusicProviderUnavailableException => GenerationJobErrorCodes.MusicProviderUnavailable,
                MusicProviderTimeoutException => GenerationJobErrorCodes.MusicProviderTimeout,
                MusicProviderRateLimitException => GenerationJobErrorCodes.MusicProviderRateLimited,
                MusicProviderRejectedException => GenerationJobErrorCodes.MusicPromptRejected,
                MusicProviderInvalidRequestException => GenerationJobErrorCodes.MusicProviderInvalidRequest,
                MusicOutputInvalidException => GenerationJobErrorCodes.MusicOutputInvalid,
                FileStorageUnavailableException or FileStorageOperationException or FileUploadValidationException => GenerationJobErrorCodes.MusicOutputStorageFailed,
                _ => GenerationJobErrorCodes.MusicGenerationFailed,
            };
        }
        if (string.Equals(jobType, GenerationJobTypes.VoiceGenerate, StringComparison.OrdinalIgnoreCase))
        {
            return exception switch
            {
                VoiceRequestValidationException validation => validation.Code,
                VoiceProviderUnsupportedRequestException => GenerationJobErrorCodes.VoiceProviderUnsupportedRequest,
                VoiceProviderAuthenticationException => GenerationJobErrorCodes.VoiceProviderAuthentication,
                VoiceProviderRateLimitException => GenerationJobErrorCodes.VoiceProviderRateLimited,
                VoiceProviderTimeoutException => GenerationJobErrorCodes.VoiceProviderTimeout,
                VoiceProviderInvalidInputException => GenerationJobErrorCodes.VoiceProviderInvalidInput,
                VoiceProviderUnavailableException or VoiceProviderConfigurationException => GenerationJobErrorCodes.VoiceProviderUnavailable,
                VoiceLanguageUnsupportedException => GenerationJobErrorCodes.VoiceLanguageUnsupported,
                VoiceProviderFailureException => GenerationJobErrorCodes.VoiceProviderFailed,
                VoiceOutputInvalidException => GenerationJobErrorCodes.VoiceOutputInvalid,
                FileStorageUnavailableException or FileStorageOperationException or FileUploadValidationException => GenerationJobErrorCodes.VoiceOutputStorageFailed,
                _ => GenerationJobErrorCodes.VoiceProviderFailed,
            };
        }
        if (!string.Equals(jobType, GenerationJobTypes.ImageGenerate, StringComparison.OrdinalIgnoreCase)) return GenerationJobErrorCodes.ExecutionFailed;
        return exception switch
        {
            ImageRequestValidationException validation => validation.Code,
            ImageProviderUnavailableException => GenerationJobErrorCodes.ImageProviderUnavailable,
            ImageProviderTimeoutException => GenerationJobErrorCodes.ImageProviderUnavailable,
            ImageProviderRateLimitException => GenerationJobErrorCodes.ImageProviderUnavailable,
            ImageProviderUnsupportedRequestException => GenerationJobErrorCodes.ImageRequestInvalid,
            ImageProviderSafetyException => GenerationJobErrorCodes.ImageSafetyRefusal,
            ImageOutputInvalidException => GenerationJobErrorCodes.ImageOutputInvalid,
            ImageProviderFailureException failure => failure.SafeCode,
            ImageOutputStorageException => GenerationJobErrorCodes.ImageOutputStorageFailed,
            FileStorageUnavailableException => GenerationJobErrorCodes.ImageOutputStorageFailed,
            FileStorageOperationException => GenerationJobErrorCodes.ImageOutputStorageFailed,
            FileUploadValidationException => GenerationJobErrorCodes.ImageOutputStorageFailed,
            _ => GenerationJobErrorCodes.ImageGenerationFailed,
        };
    }

    private static string FailureMessage(string code) => GenerationJobErrorMessages.For(code) ?? "The job could not be completed.";
}
