using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public static class MovieFinalAssemblyProfiles
{
    public const string Hd1080p = "hd-1080p";
    public const string Uhd4K = "uhd-4k";

    private static readonly IReadOnlyDictionary<string, MovieFinalAssemblyProfile> Profiles =
        new Dictionary<string, MovieFinalAssemblyProfile>(StringComparer.OrdinalIgnoreCase)
        {
            [Hd1080p] = new(Hd1080p, 1_920, 1_080),
            [Uhd4K] = new(Uhd4K, 3_840, 2_160),
        };

    public static bool TryGet(string? key, out MovieFinalAssemblyProfile profile) =>
        Profiles.TryGetValue(key?.Trim() ?? string.Empty, out profile!);
}

public sealed record MovieFinalAssemblyProfile(string Key, int Width, int Height);

public static class MovieAssemblyCaptionModes
{
    public const string None = "none";
    public const string BurnIn = "burn_in";
    public const string Embedded = "embedded";
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { None, BurnIn, Embedded };
}

public static class MovieFinalAssemblyQcStatuses
{
    public const string NotRun = "NotRun";
    public const string Passed = "Passed";
    public const string Failed = "Failed";
    public const string ReviewRequired = "ReviewRequired";
}

public sealed record MovieExportSound(bool ActionEffects, string? Ambience);

public sealed class MovieFinalAssemblyRequest
{
    public string ResolutionProfile { get; set; } = MovieFinalAssemblyProfiles.Uhd4K;
    public IReadOnlyList<MovieAssemblyTimelineItemRequest> Timeline { get; set; } = [];
    public IReadOnlyList<MovieAssemblyAudioMixInputRequest> AudioMixInputs { get; set; } = [];
    public bool IncludeSelectedDialogue { get; set; } = true;
    public MovieExportSound? Sound { get; set; }
    public bool IncludeApprovedSoundtrackCues { get; set; }
    public MovieAssemblyCaptionsRequest Captions { get; set; } = new();
}

public sealed class MovieAssemblyTimelineItemRequest
{
    public Guid TakeId { get; set; }
    public decimal InPointSeconds { get; set; }
    public decimal? OutPointSeconds { get; set; }
}

public sealed class MovieAssemblyAudioMixInputRequest
{
    public Guid AssetId { get; set; }
    public string Role { get; set; } = "music";
    public decimal GainDb { get; set; }
    public decimal? StartTimeSeconds { get; set; }
    public decimal? EndTimeSeconds { get; set; }
    public bool Required { get; set; } = true;
}

public sealed class MovieAssemblyCaptionsRequest
{
    public string Mode { get; set; } = MovieAssemblyCaptionModes.None;
    public Guid? AssetId { get; set; }
    public string? Language { get; set; }
}

public sealed record MovieAssemblyTimelineItem(
    Guid TakeId,
    Guid AssetId,
    int Sequence,
    decimal InPointSeconds,
    decimal? OutPointSeconds,
    string? ContinuitySnapshotHash)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MovieAssemblyDialogueCue>? Dialogue { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MovieLayerMix? Sound { get; init; }
}

public sealed record MovieAssemblyDialogueCue(Guid TakeId, Guid AssetId, int StartMilliseconds, int EndMilliseconds);

public sealed record MovieAssemblyAudioMixInput(
    Guid AssetId,
    string Role,
    decimal GainDb,
    decimal? StartTimeSeconds,
    decimal? EndTimeSeconds,
    bool Required);

public sealed record MovieAssemblyCaptions(
    string Mode,
    Guid? AssetId,
    string? Language);

public sealed record MovieFinalAssemblyInput(
    string Operation,
    Guid AssemblyId,
    Guid MovieProjectId,
    string ResolutionProfile,
    MovieFinalAssemblyProfile Profile,
    IReadOnlyList<MovieAssemblyTimelineItem> Timeline,
    IReadOnlyList<MovieAssemblyAudioMixInput> AudioMixInputs,
    MovieAssemblyCaptions Captions,
    string RequestFingerprint,
    string IdempotencyKey,
    int ExpectedDurationSeconds,
    IReadOnlyList<MovieTimelineTransitionContract>? Transitions = null);

public sealed record MovieFinalAssemblyDto(
    Guid Id,
    Guid MovieProjectId,
    Guid? GenerationJobId,
    Guid? OutputAssetId,
    string Status,
    string ResolutionProfile,
    int OutputWidth,
    int OutputHeight,
    int TimelineItemCount,
    IReadOnlyList<Guid> SourceTakeIds,
    int AudioMixInputCount,
    string CaptionsMode,
    string QcStatus,
    string? QcResultJson,
    string? ProvenanceJson,
    int ProgressPercent,
    int AttemptCount,
    bool CanResume,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? CompletedAt,
    GenerationJobDto? Job = null);

public interface IMovieFinalAssemblyService
{
    Task<MovieFinalAssemblyDto?> RequestAsync(Guid userId, Guid movieProjectId, MovieFinalAssemblyRequest request, string? idempotencyKey, CancellationToken cancellationToken);
    Task<MovieFinalAssemblyDto?> GetAsync(Guid userId, Guid assemblyId, CancellationToken cancellationToken);
}

public sealed class MovieFinalAssemblyService(
    TaslimDbContext db,
    MovieCollaborationAccess collaboration,
    IGenerationJobService jobs,
    IMovieTimelineTransitionService transitionEdits,
    IOptions<GenerationJobOptions>? generationOptions = null) : IMovieFinalAssemblyService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private const string AssemblyIdempotencyUniqueIndexName = "IX_MovieAssemblies_MovieProjectId_IdempotencyKey";
    // Issue #696 scenario (a): how many times an identical request may re-drive a
    // pre-publication queue failure that committed nothing durable. Bounded by design
    // (required behavior 4) so a recurring transient fault cannot spend queue capacity forever.
    private const int MaxQueueRedriveAttempts = 3;

    internal static bool IsAssemblyIdempotencyUniqueViolation(DbUpdateException exception)
    {
        var details = exception.ToString();
        var isUniqueViolation = details.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
            || details.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
            || details.Contains("Cannot insert duplicate key", StringComparison.OrdinalIgnoreCase);
        return isUniqueViolation
            && (details.Contains(AssemblyIdempotencyUniqueIndexName, StringComparison.OrdinalIgnoreCase)
                || details.Contains("MovieAssemblies.MovieProjectId", StringComparison.OrdinalIgnoreCase));
    }

    public async Task<MovieFinalAssemblyDto?> RequestAsync(Guid userId, Guid movieProjectId, MovieFinalAssemblyRequest request, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var movie = await db.MovieProjects.AsNoTracking().FirstOrDefaultAsync(item => item.Id == movieProjectId, cancellationToken);
        if (movie is null || !await collaboration.HasPermissionAsync(userId, movieProjectId, MoviePermissions.FinalApproval, cancellationToken)) return null;
        if (!MovieFinalAssemblyProfiles.TryGet(request.ResolutionProfile, out var profile))
            throw new MovieFinalAssemblyValidationException("ASSEMBLY_PROFILE_UNSUPPORTED", "Choose a supported final output profile.");

        var captions = NormalizeCaptions(request.Captions);
        var shots = await db.MovieShots.AsNoTracking()
            .Include(item => item.Scene)
            .Where(item => item.Scene.MovieProjectId == movieProjectId)
            .OrderBy(item => item.Scene.Sequence)
            .ThenBy(item => item.Sequence)
            .ToListAsync(cancellationToken);
        var selectedTakeIds = shots
            .Select(item => item.FinalTakeId ?? item.SelectedTakeId)
            .Where(item => item.HasValue)
            .Select(item => item!.Value)
            .ToArray();
        var requestedTimeline = request.Timeline ?? [];
        var timelineTakeIds = requestedTimeline.Count == 0 ? selectedTakeIds : requestedTimeline.Select(item => item.TakeId).ToArray();
        if (timelineTakeIds.Length == 0 || timelineTakeIds.Length > 500 || timelineTakeIds.Distinct().Count() != timelineTakeIds.Length)
            throw new MovieFinalAssemblyValidationException("ASSEMBLY_TIMELINE_INVALID", "The final timeline must contain between one and 500 unique selected takes.");

        var takes = await db.MovieTakes.AsNoTracking()
            .Include(item => item.MovieShot).ThenInclude(item => item.Scene)
            .Include(item => item.Asset).ThenInclude(item => item!.StoredFile)
            .Include(item => item.MovieClip).ThenInclude(item => item!.Asset).ThenInclude(item => item!.StoredFile)
            .Where(item => timelineTakeIds.Contains(item.Id) && item.MovieShot.Scene.MovieProjectId == movieProjectId)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        if (request.Sound != null && (movie.Mode != MovieProjectModes.Full ||
            request.Sound.Ambience is not (null or "room" or "street" or "wind" or "rain")))
            throw new MovieFinalAssemblyValidationException("ASSEMBLY_SOUND_INVALID", "Choose a valid background sound.");
        var canonicalTimeline = new List<MovieAssemblyTimelineItem>(timelineTakeIds.Length);
        for (var index = 0; index < timelineTakeIds.Length; index++)
        {
            var takeId = timelineTakeIds[index];
            if (!takes.TryGetValue(takeId, out var take))
                throw new MovieFinalAssemblyValidationException("ASSEMBLY_TIMELINE_SOURCE_NOT_FOUND", "Every timeline take must belong to this movie project.");
            var shot = take.MovieShot;
            var selected = shot.FinalTakeId == take.Id || shot.SelectedTakeId == take.Id || take.SelectedAt.HasValue;
            var approved = take.Status is MovieTakeStatuses.Approved or MovieTakeStatuses.Selected;
            if (!selected || !approved)
                throw new MovieFinalAssemblyValidationException("ASSEMBLY_TIMELINE_SOURCE_NOT_APPROVED", "Only approved selected takes can be assembled into a master.");
            var sourceAsset = take.Asset ?? take.MovieClip?.Asset;
            if (sourceAsset is null || !string.Equals(sourceAsset.AssetType, AssetTypes.Video, StringComparison.OrdinalIgnoreCase) || sourceAsset.StoredFile?.Status != StoredFileStatus.Ready)
                throw new MovieFinalAssemblyValidationException("ASSEMBLY_TIMELINE_SOURCE_UNAVAILABLE", "Every selected take must have a ready video asset.");
            var supplied = requestedTimeline.Count == 0 ? null : requestedTimeline[index];
            ValidateTrim(supplied?.InPointSeconds ?? 0m, supplied?.OutPointSeconds);
            var mix = MovieLayerMix.ForShot(movie, shot);
            if (request.Sound is { } sound)
                mix = new(request.IncludeSelectedDialogue, sound.Ambience,
                    sound.ActionEffects ? MovieActionAudio.Classify(MovieLayerMix.Directions(shot)) : null);
            else if (mix == null && movie.Mode == MovieProjectModes.Full)
                mix = MovieLayerMix.Rendered(sourceAsset.MetadataJson);
            if (mix != null && !request.IncludeSelectedDialogue) mix = mix with { Voices = false };
            canonicalTimeline.Add(new(
                take.Id,
                sourceAsset.Id,
                index,
                supplied?.InPointSeconds ?? 0m,
                supplied?.OutPointSeconds,
                take.MovieClip?.ContinuitySnapshotHash) { Sound = mix });
        }

        var requestedAudioInputs = request.AudioMixInputs ?? [];
        if (request.IncludeSelectedDialogue && canonicalTimeline.Any(i => i.Sound?.Voices != false))
        {
            var explicitDialogue = requestedAudioInputs.Select(i => i.AssetId).ToHashSet();
            await AttachSelectedDialogueAsync(movie, takes, canonicalTimeline, explicitDialogue, cancellationToken);
        }

        if (request.IncludeApprovedSoundtrackCues)
        {
            var explicitAssetIds = requestedAudioInputs.Select(item => item.AssetId).ToHashSet();
            var projected = await ProjectApprovedSoundtrackInputsAsync(movieProjectId, explicitAssetIds, cancellationToken);
            requestedAudioInputs = requestedAudioInputs.Concat(projected).ToArray();
        }
        var audioInputs = await NormalizeAudioInputsAsync(movie.WorkspaceId, movie.ProjectId, requestedAudioInputs, movie.DurationSeconds, cancellationToken);
        var captionAsset = await ValidateCaptionAssetAsync(movie.WorkspaceId, movie.ProjectId, captions, cancellationToken);
        var persistedTransitions = (await transitionEdits.GetLatestAsync(userId, movieProjectId, cancellationToken))?.Timeline.Transitions ?? [];
        var expectedDuration = Math.Max(1, movie.DurationSeconds);
        var canonicalPayload = new
        {
            schemaVersion = 1,
            movieProjectId,
            profile = profile.Key,
            timeline = canonicalTimeline,
            transitions = persistedTransitions,
            audioMixInputs = audioInputs,
            includeApprovedSoundtrackCues = request.IncludeApprovedSoundtrackCues,
            captions,
            expectedDuration,
        };
        var canonicalJson = JsonSerializer.Serialize(canonicalPayload, JsonOptions);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson))).ToLowerInvariant();
        var normalizedIdempotencyKey = NormalizeIdempotencyKey(idempotencyKey) ?? $"assembly:{fingerprint[..48]}";
        // The canonical job payload for this exact request, rebuilt against whichever assembly
        // row owns the idempotency key. A re-drive publishes what the failed attempt was already
        // publishing: the fingerprint is verified equal before this is ever used, and
        // MovieFinalAssemblyQueueRedrive696Tests pins the payload identity so the two
        // constructions cannot drift apart silently.
        MovieFinalAssemblyInput BuildCanonicalInput(Guid targetAssemblyId) => new(
            "final_assembly",
            targetAssemblyId,
            movieProjectId,
            profile.Key,
            profile,
            canonicalTimeline,
            audioInputs,
            captions,
            fingerprint,
            normalizedIdempotencyKey,
            expectedDuration,
            persistedTransitions);
        var jobTitle = MovieExportManifestNaming.ComposeExportLabel(movie.Title);
        var existing = await db.MovieAssemblies
            .Include(item => item.GenerationJob).ThenInclude(item => item!.Outputs)
            .FirstOrDefaultAsync(item => item.MovieProjectId == movieProjectId && item.IdempotencyKey == normalizedIdempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.RequestFingerprint, fingerprint, StringComparison.Ordinal))
                throw new MovieFinalAssemblyValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different assembly request.");
            // Issue #696: a transient pre-publication queue/link fault must never be
            // replayed forever. Reconcile the stranded pairing first; only an assembly
            // that stays terminal falls through to the canonical job projection.
            if (!await RecoverQueueLinkAsync(existing, normalizedIdempotencyKey, fingerprint, cancellationToken))
            {
                // Issue #696 scenario (a): nothing was durably committed, so this terminal row is
                // a transient pre-publication failure rather than a finished job. Re-drive it
                // under the same key; anything not safely re-drivable falls through unchanged.
                var redriven = await TryRedriveQueueAsync(existing, userId, movie.WorkspaceId, movie.ProjectId, jobTitle, normalizedIdempotencyKey, fingerprint, () => BuildCanonicalInput(existing.Id), cancellationToken);
                if (redriven is not null) return await ReadPublishedAsync(existing.Id, cancellationToken);
                await ReconcileTerminalJobAsync(existing, cancellationToken);
            }
            return ToDto(existing);
        }

        var now = DateTime.UtcNow;
        var assembly = new MovieAssembly
        {
            Id = Guid.NewGuid(),
            MovieProjectId = movieProjectId,
            Status = MovieAssemblyStatuses.Planned,
            OutputFormat = "mp4",
            ResolutionProfile = profile.Key,
            OutputWidth = profile.Width,
            OutputHeight = profile.Height,
            TimelineJson = JsonSerializer.Serialize(canonicalTimeline, JsonOptions),
            AudioMixJson = JsonSerializer.Serialize(audioInputs, JsonOptions),
            CaptionsJson = JsonSerializer.Serialize(captions, JsonOptions),
            IdempotencyKey = normalizedIdempotencyKey,
            RequestFingerprint = fingerprint,
            ProvenanceJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                contract = "movie-final-assembly.v1",
                movieProjectId,
                sourceTakeIds = canonicalTimeline.Select(item => item.TakeId).ToArray(),
                sourceAssetIds = canonicalTimeline.Select(item => item.AssetId).ToArray(),
                audioAssetIds = audioInputs.Select(item => item.AssetId).Concat(canonicalTimeline.SelectMany(i => i.Dialogue ?? []).Select(c => c.AssetId)).Distinct().ToArray(),
                dialogueTakeIds = canonicalTimeline.SelectMany(i => i.Dialogue ?? []).Select(c => c.TakeId).ToArray(),
                includeApprovedSoundtrackCues = request.IncludeApprovedSoundtrackCues,
                transitions = persistedTransitions,
                captionsAssetId = captionAsset?.Id,
                resolutionProfile = profile.Key,
                outputWidth = profile.Width,
                outputHeight = profile.Height,
            }, JsonOptions),
            CheckpointJson = JsonSerializer.Serialize(new { phase = "planned", progressPercent = 0 }, JsonOptions),
            QcStatus = MovieFinalAssemblyQcStatuses.NotRun,
            ProgressPercent = 0,
            RequestedByUserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MovieAssemblies.Add(assembly);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsAssemblyIdempotencyUniqueViolation(exception))
        {
            // The project/key unique index is the durable idempotency boundary.
            // A concurrent identical request may have committed the winner after
            // the initial lookup; discard the losing Added entity and replay it.
            db.ChangeTracker.Clear();
            var winner = await db.MovieAssemblies
                .Include(item => item.GenerationJob).ThenInclude(item => item!.Outputs)
                .FirstOrDefaultAsync(item => item.MovieProjectId == movieProjectId && item.IdempotencyKey == normalizedIdempotencyKey, cancellationToken);
            if (winner is null) throw;
            if (!string.Equals(winner.RequestFingerprint, fingerprint, StringComparison.Ordinal))
                throw new MovieFinalAssemblyValidationException("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different assembly request.");
            // The loser of the unique-index race replays the winner, whose link write
            // may itself have been the lost one (issue #696), so it gets the same
            // bounded reconciliation as the direct idempotent replay.
            if (!await RecoverQueueLinkAsync(winner, normalizedIdempotencyKey, fingerprint, cancellationToken))
            {
                // ... and the same bounded re-drive: the winner may have been stranded by a
                // pre-publication failure that committed nothing, which is exactly the case
                // issue #696 reports as permanently unrecoverable by retry.
                var redriven = await TryRedriveQueueAsync(winner, userId, movie.WorkspaceId, movie.ProjectId, jobTitle, normalizedIdempotencyKey, fingerprint, () => BuildCanonicalInput(winner.Id), cancellationToken);
                if (redriven is not null) return await ReadPublishedAsync(winner.Id, cancellationToken);
                await ReconcileTerminalJobAsync(winner, cancellationToken);
            }
            return ToDto(winner);
        }

        var input = new MovieFinalAssemblyInput(
            "final_assembly",
            assembly.Id,
            movieProjectId,
            profile.Key,
            profile,
            canonicalTimeline,
            audioInputs,
            captions,
            fingerprint,
            normalizedIdempotencyKey,
            expectedDuration,
            persistedTransitions);
        // Set only after the shared seam committed a durable canonical job row. It is
        // the evidence that a failure below is a lost link write rather than a missing
        // job, and it is what makes the compensation branch provably safe.
        GenerationJob? committedJob = null;
        try
        {
            var job = await jobs.CreateAsync(userId, new CreateGenerationJobRequest
            {
                WorkspaceId = movie.WorkspaceId,
                ProjectId = movie.ProjectId,
                JobType = GenerationJobTypes.MovieAssembly,
                // The manifest export label is bounded to the persisted job-title column,
                // so a project admitted at the full title bound still queues.
                Title = jobTitle,
                // Movie generation job payloads use the default System.Text.Json contract.
                // Every worker-side reader (GenerationJobExecution target validation and
                // MovieFinalAssemblyJobHandler) deserializes with default options, so the
                // producer must match. Serializing with web options here previously produced
                // camelCase payloads that read back as Guid.Empty and rejected every assembly.
                InputJson = JsonSerializer.Serialize(input),
                EstimatedProviderCostUsd = 0m,
                InternalCostEstimate = new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, null, null, null, []),
            }, cancellationToken, normalizedIdempotencyKey);
            db.Entry(job).State = EntityState.Detached;
            committedJob = job;
            // New jobs own their target at commit. Read both sides together because a worker
            // can already have advanced them before the submitter receives its acknowledgement.
            var published = await ReadPublishedAsync(assembly.Id, cancellationToken);
            if (published.GenerationJobId == job.Id) return published;
            if (!await TryRepairQueueLinkAsync(assembly, job))
                throw new MovieFinalAssemblyValidationException(GenerationJobErrorCodes.MovieAssemblyQueueFailed, "The assembly could not be linked to its job.");
            return ToDto(assembly, job);
        }
        catch
        {
            // Issue #696 scenario (b): the canonical job row is durable and still
            // executable, so reporting this assembly terminal right now would publish
            // exactly the contradictory pairing the issue forbids - a Failed master
            // export whose committed job a worker can still run and settle usage for.
            // Re-issue the link+status write once, so durability wins over the fault.
            if (committedJob is not null && await TryRepairQueueLinkAsync(assembly, committedJob))
            {
                // The published pair is consistent, but the caller still saw a real
                // transient fault: keep failing closed instead of pretending success.
                // A repeated identical request now replays the in-flight assembly.
                throw;
            }

            // Either the seam produced no durable job at all, or the repair write
            // failed too. Keep the terminal queue-failure compensation; a repeated
            // identical request then converges through RecoverQueueLinkAsync rather
            // than replaying this transient failure forever.
            await db.MovieAssemblies.Where(item => item.Id == assembly.Id
                    && item.GenerationJobId == null && item.Status == MovieAssemblyStatuses.Planned
                    && item.CheckpointJson == assembly.CheckpointJson && item.UpdatedAt == assembly.UpdatedAt)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, MovieAssemblyStatuses.Failed)
                    .SetProperty(item => item.LastErrorCode, GenerationJobErrorCodes.MovieAssemblyQueueFailed)
                    .SetProperty(item => item.UpdatedAt, DateTime.UtcNow), CancellationToken.None);
            await db.Entry(assembly).ReloadAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<MovieFinalAssemblyDto> ReadPublishedAsync(Guid assemblyId, CancellationToken cancellationToken)
    {
        var published = await db.MovieAssemblies.AsNoTracking()
            .Include(item => item.GenerationJob).ThenInclude(item => item!.Outputs)
            .SingleAsync(item => item.Id == assemblyId, cancellationToken);
        return ToDto(published, published.GenerationJob);
    }

    public async Task<MovieFinalAssemblyDto?> GetAsync(Guid userId, Guid assemblyId, CancellationToken cancellationToken)
    {
        var assembly = await db.MovieAssemblies
            .Include(item => item.GenerationJob).ThenInclude(item => item!.Outputs)
            .FirstOrDefaultAsync(item => item.Id == assemblyId, cancellationToken);
        if (assembly is null || !await collaboration.HasPermissionAsync(userId, assembly.MovieProjectId, MoviePermissions.View, cancellationToken)) return null;
        await ReconcileTerminalJobAsync(assembly, cancellationToken);
        return ToDto(assembly);
    }

    /// <summary>
    /// Repairs the movie-specific projection when the canonical generation job
    /// is already terminal but the worker's sidecar finalization was interrupted
    /// or lost a fenced update. Successful reconciliation requires the exact
    /// published asset and ready stored file, so an incomplete publication can
    /// never become downloadable by observation.
    /// </summary>
    private async Task ReconcileTerminalJobAsync(MovieAssembly assembly, CancellationToken cancellationToken)
    {
        var job = assembly.GenerationJob;
        if (job is null || IsTerminalAssemblyStatus(assembly.Status)) return;

        if (job.Status == GenerationJobStatus.Failed)
        {
            var errorCode = job.ErrorCode ?? GenerationJobErrorCodes.MovieAssemblyExecutionFailed;
            var updated = await db.MovieAssemblies
                .Where(item => item.Id == assembly.Id
                    && item.GenerationJobId == job.Id
                    && item.Status != MovieAssemblyStatuses.Ready
                    && item.Status != MovieAssemblyStatuses.Failed
                    && item.Status != MovieAssemblyStatuses.Cancelled)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, MovieAssemblyStatuses.Failed)
                    .SetProperty(item => item.LastErrorCode, errorCode)
                    .SetProperty(item => item.QcStatus, MovieFinalAssemblyQcStatuses.Failed)
                    .SetProperty(item => item.UpdatedAt, DateTime.UtcNow), cancellationToken);
            if (updated > 0)
            {
                assembly.Status = MovieAssemblyStatuses.Failed;
                assembly.LastErrorCode = errorCode;
                assembly.QcStatus = MovieFinalAssemblyQcStatuses.Failed;
                assembly.UpdatedAt = DateTime.UtcNow;
            }
            return;
        }

        if (job.Status == GenerationJobStatus.Cancelled)
        {
            var errorCode = job.ErrorCode ?? GenerationJobErrorCodes.MovieAssemblyCancelled;
            var updated = await db.MovieAssemblies
                .Where(item => item.Id == assembly.Id
                    && item.GenerationJobId == job.Id
                    && item.Status != MovieAssemblyStatuses.Ready
                    && item.Status != MovieAssemblyStatuses.Failed
                    && item.Status != MovieAssemblyStatuses.Cancelled)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, MovieAssemblyStatuses.Cancelled)
                    .SetProperty(item => item.LastErrorCode, errorCode)
                    .SetProperty(item => item.UpdatedAt, DateTime.UtcNow), cancellationToken);
            if (updated > 0)
            {
                assembly.Status = MovieAssemblyStatuses.Cancelled;
                assembly.LastErrorCode = errorCode;
                assembly.UpdatedAt = DateTime.UtcNow;
            }
            return;
        }

        if (job.Status != GenerationJobStatus.Succeeded || assembly.AssetId is not Guid assetId) return;

        var hasPublishedAsset = await db.Assets.AsNoTracking()
            .AnyAsync(item => item.Id == assetId
                && item.SourceGenerationJobId == job.Id
                && item.Status == AssetStatus.Active
                && item.StoredFile != null
                && item.StoredFile.Status == StoredFileStatus.Ready, cancellationToken);
        if (!hasPublishedAsset) return;

        var checkpoint = JsonSerializer.Serialize(new { phase = "published", progressPercent = 100 });
        var now = DateTime.UtcNow;
        var ready = await db.MovieAssemblies
            .Where(item => item.Id == assembly.Id
                && item.GenerationJobId == job.Id
                && item.Status != MovieAssemblyStatuses.Ready
                && item.Status != MovieAssemblyStatuses.Failed
                && item.Status != MovieAssemblyStatuses.Cancelled)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MovieAssemblyStatuses.Ready)
                .SetProperty(item => item.QcStatus, MovieFinalAssemblyQcStatuses.Passed)
                .SetProperty(item => item.ProgressPercent, 100)
                .SetProperty(item => item.CompletedAt, now)
                .SetProperty(item => item.UpdatedAt, now)
                .SetProperty(item => item.CheckpointJson, checkpoint), cancellationToken);
        if (ready > 0)
        {
            assembly.Status = MovieAssemblyStatuses.Ready;
            assembly.QcStatus = MovieFinalAssemblyQcStatuses.Passed;
            assembly.ProgressPercent = 100;
            assembly.CompletedAt = now;
            assembly.UpdatedAt = now;
            assembly.CheckpointJson = checkpoint;
        }
    }

    /// <summary>
    /// Re-issues the assembly-to-job link and in-flight status write after a transient fault
    /// lost it while the canonical job row had already committed, so the published pair can
    /// never be (terminal assembly, executable job). It never throws: a false result leaves
    /// the caller in the terminal queue-failure path, whose same-key retry is reconciled by
    /// <see cref="RecoverQueueLinkAsync"/>.
    /// </summary>
    private async Task<bool> TryRepairQueueLinkAsync(MovieAssembly assembly, GenerationJob job)
    {
        try
        {
            // A fenced UPDATE of the exact pre-image the faulting write was aiming at. It is
            // used instead of re-issuing SaveChanges because the change tracker can still be
            // holding other entities from the failed save, and because the compare-and-swap
            // keeps a concurrent claimant from being overwritten. Cancellation must not
            // abandon this durability write, since the fault itself may have been one.
            var now = DateTime.UtcNow;
            var checkpoint = JsonSerializer.Serialize(new { phase = "queued", progressPercent = 0 }, JsonOptions);
            await db.MovieAssemblies
                .Where(item => item.Id == assembly.Id
                    && item.Status == MovieAssemblyStatuses.Planned
                    && item.GenerationJobId == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.GenerationJobId, job.Id)
                    .SetProperty(item => item.Status, MovieAssemblyStatuses.Queued)
                    .SetProperty(item => item.LastErrorCode, (string?)null)
                    .SetProperty(item => item.CheckpointJson, checkpoint)
                    .SetProperty(item => item.UpdatedAt, now), CancellationToken.None);
            await db.Entry(assembly).ReloadAsync(CancellationToken.None);
            return assembly.GenerationJobId == job.Id;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Issue #696: converges an assembly that a transient pre-publication queue/link fault
    /// stranded, onto exactly one canonical assembly and one canonical job. Recovery is
    /// deliberately narrow and fail-closed:
    /// <list type="bullet">
    /// <item>only the <c>MOVIE_ASSEMBLY_QUEUE_FAILED</c> marker, or an assembly still in
    /// <c>Planned</c> whose link write was lost after the seam committed its job, is eligible,
    /// so a master export that genuinely failed while executing is never silently re-driven;</item>
    /// <item>the committed job row is reused, never recreated, and is adopted only when it is
    /// unambiguous and carries this exact canonical request fingerprint;</item>
    /// <item>a job that already started executing or reached a terminal state is left alone,
    /// because re-driving it requires the explicit job retry seam;</item>
    /// <item>the write is a fenced compare-and-swap on the stranded pairing, so simultaneous
    /// identical retries have exactly one owner.</item>
    /// </list>
    /// Returns false when no safe recovery applies, leaving the existing projection intact.
    /// </summary>
    private async Task<bool> RecoverQueueLinkAsync(MovieAssembly assembly, string idempotencyKey, string fingerprint, CancellationToken cancellationToken)
    {
        // Only the pre-publication queue marker, or an assembly that never got linked
        // after the seam committed its job, is eligible. Anything else - Ready, Cancelled,
        // or a terminal execution failure - stays exactly as reported.
        var strandedByQueueMarker = assembly.Status == MovieAssemblyStatuses.Failed
            && string.Equals(assembly.LastErrorCode, GenerationJobErrorCodes.MovieAssemblyQueueFailed, StringComparison.Ordinal);
        var committedButNeverLinked = assembly.Status == MovieAssemblyStatuses.Planned
            && assembly.GenerationJobId is null;
        if (!strandedByQueueMarker && !committedButNeverLinked)
        {
            return false;
        }

        var canonical = assembly.GenerationJob;
        if (canonical is null)
        {
            // The link write is the part that was lost, so look for the single durable job
            // the seam committed for this requester and idempotency key.
            if (assembly.RequestedByUserId is not Guid requesterId) return false;
            var candidates = await db.GenerationJobs.AsNoTracking()
                .Where(item => item.CreatedByUserId == requesterId
                    && item.IdempotencyKey == idempotencyKey
                    && item.JobType == GenerationJobTypes.MovieAssembly)
                .ToListAsync(cancellationToken);
            // Ambiguous durable state is never adopted automatically.
            if (candidates.Count != 1) return false;
            canonical = candidates[0];
        }

        // The payload must describe this exact canonical request. The worker reads the same
        // payload with default System.Text.Json options, so recovery has to match that
        // contract and refuse anything unreadable instead of publishing a foreign master.
        if (!IsCanonicalAssemblyInput(canonical.InputJson, assembly)) return false;

        // Concurrency ownership: Pending/Queued means nothing has claimed the job yet.
        // Running, Succeeded, Failed and Cancelled belong to execution, not to queueing.
        if (canonical.Status is not (GenerationJobStatus.Pending or GenerationJobStatus.Queued)) return false;

        // Fenced compare-and-swap on the exact stranded pairing, so two simultaneous
        // identical retries have exactly one owner.
        IQueryable<MovieAssembly> stranded = db.MovieAssemblies
            .Where(item => item.Id == assembly.Id && item.RequestFingerprint == fingerprint
                && item.IdempotencyKey == canonical.IdempotencyKey && item.RequestedByUserId == canonical.CreatedByUserId
                && item.MovieProject.WorkspaceId == canonical.WorkspaceId && item.MovieProject.ProjectId == canonical.ProjectId
                && db.GenerationJobs.Any(job => job.Id == canonical.Id && job.JobType == GenerationJobTypes.MovieAssembly
                    && (job.Status == GenerationJobStatus.Pending || job.Status == GenerationJobStatus.Queued)));
        if (strandedByQueueMarker)
        {
            var expectedLink = assembly.GenerationJobId;
            stranded = stranded.Where(item => item.Status == MovieAssemblyStatuses.Failed
                && item.LastErrorCode == GenerationJobErrorCodes.MovieAssemblyQueueFailed);
            stranded = expectedLink is null
                ? stranded.Where(item => item.GenerationJobId == null)
                : stranded.Where(item => item.GenerationJobId == expectedLink);
        }
        else
        {
            stranded = stranded.Where(item => item.Status == MovieAssemblyStatuses.Planned
                && item.GenerationJobId == null);
        }

        var now = DateTime.UtcNow;
        var checkpoint = JsonSerializer.Serialize(new { phase = "queue_link_recovered", progressPercent = 0 }, JsonOptions);
        var repaired = await stranded.ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.GenerationJobId, canonical.Id)
            .SetProperty(item => item.Status, MovieAssemblyStatuses.Queued)
            .SetProperty(item => item.LastErrorCode, (string?)null)
            .SetProperty(item => item.CheckpointJson, checkpoint)
            .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        // Reload either outcome so this request cannot flush a stale local projection
        // over a worker which advances the assembly after the fenced write.
        await db.Entry(assembly).ReloadAsync(cancellationToken);
        return repaired == 1;
    }

    /// <summary>
    /// Issue #696 scenario (a): re-drives a master export that a transient queue fault stranded
    /// before anything was durably committed. Deliberately narrow and fail-closed:
    /// <list type="bullet">
    /// <item>only the pre-publication marker on a row with no link at all is eligible, so an
    /// assembly whose job genuinely started or finished executing is never resurrected here -
    /// that belongs to the explicit job retry seam;</item>
    /// <item>zero durable jobs for this requester and key is additionally required. Exactly one
    /// committed candidate is the reconciliation case <see cref="RecoverQueueLinkAsync"/> owns,
    /// and any other count is ambiguous: re-driving beside either could publish the second
    /// canonical job this issue forbids;</item>
    /// <item>the attempt budget is durable in the row's checkpoint and is spent before the seam
    /// is touched, so a fault that keeps recurring converges on the bound instead of queueing
    /// forever (required behavior 4);</item>
    /// <item>the stranded row is claimed with a fenced compare-and-swap first, so simultaneous
    /// identical retries have exactly one owner;</item>
    /// <item>the seam is called with the original idempotency key, which the shared job service
    /// resolves to the existing job rather than a second one, so re-driving is safe by
    /// construction rather than by assumption.</item>
    /// </list>
    /// Returns the durable job once the assembly is back in flight, and null when no safe
    /// re-drive applies, leaving the caller's terminal projection untouched. It never throws for
    /// a transient fault: a re-drive that fails again restores the marker it consumed.
    /// </summary>
    private async Task<GenerationJob?> TryRedriveQueueAsync(
        MovieAssembly assembly,
        Guid userId,
        Guid workspaceId,
        Guid? projectId,
        string jobTitle,
        string idempotencyKey,
        string fingerprint,
        Func<MovieFinalAssemblyInput> buildInput,
        CancellationToken cancellationToken)
    {
        if (assembly.GenerationJobId is not null || assembly.RequestedByUserId != userId) return null;
        var requesterId = userId;
        var attempts = ReadQueueRedriveAttempts(assembly.CheckpointJson);
        var expectedClaim = attempts == 0
            ? JsonSerializer.Serialize(new { phase = "planned", progressPercent = 0 }, JsonOptions)
            : WriteQueueRedriveCheckpoint(attempts);
        if (assembly.Status == MovieAssemblyStatuses.Planned && assembly.CheckpointJson == expectedClaim)
        {
            // A process may stop after persisting the first plan or reserving a retry.
            // Preserve an active owner's window and fence an expired owner's compensation.
            var leaseMinutes = Math.Max(2, (generationOptions?.Value ?? new GenerationJobOptions()).ClaimLeaseMinutes);
            if (assembly.UpdatedAt > DateTime.UtcNow.AddMinutes(-leaseMinutes)) return null;
            await RestoreQueueFailureAsync(assembly, fingerprint, attempts, expectedClaim);
            attempts = ReadQueueRedriveAttempts(assembly.CheckpointJson);
        }
        if (assembly.Status != MovieAssemblyStatuses.Failed
            || assembly.GenerationJobId is not null
            || assembly.LastErrorCode != GenerationJobErrorCodes.MovieAssemblyQueueFailed
            || attempts >= MaxQueueRedriveAttempts) return null;
        // The distinguishing evidence of scenario (a): the fault happened before anything was
        // durable. One candidate is #807's reconcile case, and anything else is ambiguous.
        var durable = await db.GenerationJobs.AsNoTracking()
            .Where(item => item.CreatedByUserId == requesterId
                && item.IdempotencyKey == idempotencyKey
                && item.JobType == GenerationJobTypes.MovieAssembly)
            .ToListAsync(cancellationToken);
        if (durable.Count != 0) return null;
        // Claim before touching the seam. The attempt is spent up front so a re-drive that
        // faults again cannot spend the budget twice, and the fenced compare-and-swap gives
        // simultaneous identical retries exactly one owner.
        var checkpoint = WriteQueueRedriveCheckpoint(attempts + 1);
        var claimedAt = DateTime.UtcNow;
        var previousCheckpoint = assembly.CheckpointJson;
        var claimed = await db.MovieAssemblies
            .Where(item => item.Id == assembly.Id
                && item.Status == MovieAssemblyStatuses.Failed
                && item.LastErrorCode == GenerationJobErrorCodes.MovieAssemblyQueueFailed
                && item.GenerationJobId == null
                && item.CheckpointJson == previousCheckpoint
                && item.RequestFingerprint == fingerprint)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MovieAssemblyStatuses.Planned)
                .SetProperty(item => item.LastErrorCode, (string?)null)
                .SetProperty(item => item.CheckpointJson, checkpoint)
                .SetProperty(item => item.UpdatedAt, claimedAt), cancellationToken);
        if (claimed == 0)
        {
            // Another identical retry owns this row right now: never re-drive beside it, and
            // publish the durable state rather than this stale copy.
            await db.Entry(assembly).ReloadAsync(cancellationToken);
            return null;
        }
        await db.Entry(assembly).ReloadAsync(CancellationToken.None);
        GenerationJob job;
        try
        {
            job = await jobs.CreateAsync(userId, new CreateGenerationJobRequest
            {
                WorkspaceId = workspaceId,
                ProjectId = projectId,
                JobType = GenerationJobTypes.MovieAssembly,
                Title = jobTitle,
                // The same default-System.Text.Json payload contract as the original publish:
                // the caller verified this request's fingerprint equals the stranded row's
                // before reaching here, so the re-driven job is the very same master export.
                InputJson = JsonSerializer.Serialize(buildInput()),
                EstimatedProviderCostUsd = 0m,
                InternalCostEstimate = new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, null, null, null, []),
            }, cancellationToken, idempotencyKey);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Still transient, and still nothing durable. Keep the terminal marker and the
            // spent attempt so the next identical request is one attempt closer to the bound.
            await RestoreQueueFailureAsync(assembly, fingerprint, attempts + 1);
            return null;
        }
        catch (OperationCanceledException)
        {
            // The request itself went away: put the row back into the marker state this method
            // understands before propagating, so it can never orphan a claimed Planned row with
            // no durable job and no eligible recovery path.
            await RestoreQueueFailureAsync(assembly, fingerprint, attempts + 1);
            throw;
        }
        var trackedJob = db.ChangeTracker.Entries<GenerationJob>().FirstOrDefault(entry => ReferenceEquals(entry.Entity, job));
        if (trackedJob is not null) trackedJob.State = EntityState.Detached;
        // Publish through #807's fenced link+status repair so both recovery paths produce the
        // identical durable pairing, from exactly the claim state written above.
        if (await TryRepairQueueLinkAsync(assembly, job)) return job;
        // The job is durable but the link write faulted again. Restoring the marker stays
        // correct: the next identical request sees one committed candidate, which
        // RecoverQueueLinkAsync reconciles instead of re-queuing.
        await RestoreQueueFailureAsync(assembly, fingerprint, attempts + 1);
        return null;
    }

    /// <summary>
    /// Returns a claimed re-drive to the terminal pre-publication marker. Fenced on the exact
    /// claimed pre-image, so a concurrent owner that already put the assembly back in flight is
    /// never overwritten by a losing re-drive. Never throws: if the row cannot be reached, the
    /// durable state is whatever the fault left it as and the caller still reports honestly.
    /// </summary>
    private async Task RestoreQueueFailureAsync(MovieAssembly assembly, string fingerprint, int attempts, string? expectedClaim = null)
    {
        var checkpoint = WriteQueueRedriveCheckpoint(attempts);
        expectedClaim ??= checkpoint;
        var claimedAt = assembly.UpdatedAt;
        var now = DateTime.UtcNow;
        try
        {
            // Cancellation must not abandon this compensation: leaving a claimed Planned row with
            // no durable job and no marker is the stranding this issue is about.
            await db.MovieAssemblies
                .Where(item => item.Id == assembly.Id
                    && item.Status == MovieAssemblyStatuses.Planned
                    && item.GenerationJobId == null
                    && item.CheckpointJson == expectedClaim
                    && item.UpdatedAt == claimedAt
                    && item.RequestFingerprint == fingerprint)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, MovieAssemblyStatuses.Failed)
                    .SetProperty(item => item.LastErrorCode, GenerationJobErrorCodes.MovieAssemblyQueueFailed)
                    .SetProperty(item => item.CheckpointJson, checkpoint)
                    .SetProperty(item => item.UpdatedAt, now), CancellationToken.None);
            await db.Entry(assembly).ReloadAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // Keep the last observed state when the durable write could not be confirmed.
            return;
        }
    }

    /// <summary>
    /// Reads the durable re-drive budget from the checkpoint the recovery already maintains,
    /// deliberately without touching <see cref="MovieAssembly.AttemptCount"/>, which belongs to
    /// the execution seam. An unreadable checkpoint is treated as no attempts spent, because the
    /// eligibility gates above, not the counter, are what make a re-drive safe.
    /// </summary>
    private static int ReadQueueRedriveAttempts(string? checkpointJson)
    {
        if (string.IsNullOrWhiteSpace(checkpointJson)) return 0;
        try
        {
            using var document = JsonDocument.Parse(checkpointJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("queueRedriveAttempts", out var value)
                && value.TryGetInt32(out var attempts)
                ? attempts
                : 0;
        }
        catch (JsonException) { return 0; }
    }

    private static string WriteQueueRedriveCheckpoint(int attempts) =>
        JsonSerializer.Serialize(new { phase = "queue_redrive", progressPercent = 0, queueRedriveAttempts = attempts }, JsonOptions);

    private static bool IsCanonicalAssemblyInput(string? inputJson, MovieAssembly assembly)
    {
        if (string.IsNullOrWhiteSpace(inputJson)) return false;
        // Any unreadable or unexpected payload is treated as foreign work: recovery reads
        // the worker's contract, and a payload the worker could not trust must not be
        // adopted into an in-flight state either.
        try
        {
            var input = JsonSerializer.Deserialize<MovieFinalAssemblyInput>(inputJson);
            return input is not null && input.AssemblyId == assembly.Id && input.MovieProjectId == assembly.MovieProjectId
                && input.IdempotencyKey == assembly.IdempotencyKey && input.RequestFingerprint == assembly.RequestFingerprint;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsTerminalAssemblyStatus(string status) =>
        status is MovieAssemblyStatuses.Ready or MovieAssemblyStatuses.Failed or MovieAssemblyStatuses.Cancelled;

    private async Task<IReadOnlyList<MovieAssemblyAudioMixInput>> NormalizeAudioInputsAsync(Guid workspaceId, Guid? projectId, IReadOnlyList<MovieAssemblyAudioMixInputRequest> requests, int projectDurationSeconds, CancellationToken cancellationToken)
    {
        if (requests.Count > 64) throw new MovieFinalAssemblyValidationException("ASSEMBLY_AUDIO_MIX_INVALID", "A final mix can contain at most 64 audio inputs.");
        var ids = requests.Select(item => item.AssetId).ToArray();
        if (ids.Any(item => item == Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new MovieFinalAssemblyValidationException("ASSEMBLY_AUDIO_MIX_INVALID", "Audio mix inputs must use unique asset identifiers.");
        var assets = await db.Assets.AsNoTracking().Include(item => item.StoredFile)
            .Where(item => ids.Contains(item.Id) && item.WorkspaceId == workspaceId)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var normalized = new List<MovieAssemblyAudioMixInput>(requests.Count);
        var maxCueTime = Math.Clamp(projectDurationSeconds, 1, 7_200);
        foreach (var request in requests)
        {
            if (!assets.TryGetValue(request.AssetId, out var asset)
                || asset.Status != AssetStatus.Active
                || asset.ProjectId.HasValue && asset.ProjectId != projectId
                || (!string.Equals(asset.AssetType, AssetTypes.Audio, StringComparison.OrdinalIgnoreCase) && !string.Equals(asset.AssetType, AssetTypes.Music, StringComparison.OrdinalIgnoreCase))
                || asset.StoredFile?.Status != StoredFileStatus.Ready)
                throw new MovieFinalAssemblyValidationException("ASSEMBLY_AUDIO_SOURCE_UNAVAILABLE", "Every audio mix input must be a ready audio asset in the movie workspace.");
            if (request.GainDb is < -60m or > 12m
                || (request.StartTimeSeconds < 0m || request.StartTimeSeconds >= maxCueTime)
                || (request.EndTimeSeconds <= 0m || request.EndTimeSeconds > maxCueTime)
                || request.EndTimeSeconds <= request.StartTimeSeconds)
                throw new MovieFinalAssemblyValidationException("ASSEMBLY_AUDIO_MIX_INVALID", "Audio mix gain and time bounds are outside the supported range.");
            var role = string.IsNullOrWhiteSpace(request.Role) ? "music" : request.Role.Trim().ToLowerInvariant();
            if (role.Length > 40) throw new MovieFinalAssemblyValidationException("ASSEMBLY_AUDIO_MIX_INVALID", "Audio mix roles are limited to 40 characters.");
            normalized.Add(new(request.AssetId, role, request.GainDb, request.StartTimeSeconds, request.EndTimeSeconds, request.Required));
        }
        return normalized;
    }

    private async Task AttachSelectedDialogueAsync(MovieProject movie, IReadOnlyDictionary<Guid, MovieTake> pictures, List<MovieAssemblyTimelineItem> timeline, IReadOnlySet<Guid> explicitAudio, CancellationToken token)
    {
        var shotIds = pictures.Values.Select(p => p.MovieShotId).Distinct().ToArray();
        var clipIds = pictures.Values.Where(p => p.MovieClipId.HasValue).Select(p => p.MovieClipId!.Value).Distinct().ToArray();
        var rows = await db.MovieDialogueLines.AsNoTracking()
            .Where(l => l.SelectedTakeId.HasValue && ((l.MovieShotId.HasValue && shotIds.Contains(l.MovieShotId.Value))
                || (l.MovieClipId.HasValue && clipIds.Contains(l.MovieClipId.Value))))
            .Select(l => new { l.MovieShotId, l.MovieClipId, l.StartMilliseconds, l.EndMilliseconds, l.Sequence,
                Take = l.Takes.Where(t => t.Id == l.SelectedTakeId && t.Status == MovieDialogueTakeStatuses.Selected
                    && t.Asset != null && t.Asset.WorkspaceId == movie.WorkspaceId && t.Asset.ProjectId == movie.ProjectId
                    && t.Asset.Status == AssetStatus.Active && t.Asset.AssetType == AssetTypes.Audio
                    && t.Asset.StoredFileId == t.StoredFileId && t.Asset.StoredFile!.Status == StoredFileStatus.Ready)
                    .Select(t => new { t.Id, t.AssetId }).FirstOrDefault() })
            .OrderBy(l => l.StartMilliseconds).ThenBy(l => l.Sequence).ToListAsync(token);
        if (rows.Any(r => r.Take?.AssetId == null))
            throw new MovieFinalAssemblyValidationException("ASSEMBLY_DIALOGUE_UNAVAILABLE", "A selected dialogue take is unavailable. Review the shot before exporting.");
        var byShot = rows.Where(r => r.MovieShotId.HasValue).ToLookup(r => r.MovieShotId!.Value);
        var byClip = rows.Where(r => r.MovieClipId.HasValue).ToLookup(r => r.MovieClipId!.Value);
        for (var i = 0; i < timeline.Count; i++)
        {
            if (timeline[i].Sound is { Voices: false }) continue;
            var picture = pictures[timeline[i].TakeId];
            var cues = byShot[picture.MovieShotId].Concat(byClip[picture.MovieClipId.GetValueOrDefault()])
                .Where(r => !explicitAudio.Contains(r.Take!.AssetId!.Value)).DistinctBy(r => r.Take!.Id)
                .Select(r => new MovieAssemblyDialogueCue(r.Take!.Id, r.Take.AssetId!.Value, r.StartMilliseconds, r.EndMilliseconds)).ToArray();
            if (cues.Length > 0) timeline[i] = timeline[i] with { Dialogue = cues };
        }
    }

    private async Task<IReadOnlyList<MovieAssemblyAudioMixInputRequest>> ProjectApprovedSoundtrackInputsAsync(Guid movieProjectId, IReadOnlySet<Guid> explicitAssetIds, CancellationToken cancellationToken)
    {
        var cues = await db.MovieSoundtrackCues.AsNoTracking()
            .Include(item => item.Versions)
            .Where(item => item.MovieProjectId == movieProjectId && item.ApprovalState == MovieSoundtrackApprovalStates.Approved && item.ApprovedVersionId.HasValue)
            .ToListAsync(cancellationToken);
        return cues
            .OrderBy(item => item.TimelineStartSeconds)
            .ThenBy(item => item.Sequence)
            .Select(cue => (cue, version: cue.Versions.FirstOrDefault(version => version.Id == cue.ApprovedVersionId && version.AssetId.HasValue)))
            .Where(item => item.version?.AssetId is Guid assetId && !explicitAssetIds.Contains(assetId))
            .Select(item => new MovieAssemblyAudioMixInputRequest
            {
                AssetId = item.version!.AssetId!.Value,
                Role = "music",
                GainDb = 0m,
                StartTimeSeconds = item.cue.TimelineStartSeconds,
                EndTimeSeconds = item.cue.TimelineStartSeconds + item.cue.DurationSeconds,
                Required = true,
            })
            .ToArray();
    }

    private async Task<Asset?> ValidateCaptionAssetAsync(Guid workspaceId, Guid? projectId, MovieAssemblyCaptions captions, CancellationToken cancellationToken)
    {
        if (captions.Mode == MovieAssemblyCaptionModes.None) return null;
        if (!captions.AssetId.HasValue) throw new MovieFinalAssemblyValidationException("ASSEMBLY_CAPTIONS_SOURCE_REQUIRED", "A captions asset is required for the selected captions mode.");
        var asset = await db.Assets.AsNoTracking().Include(item => item.StoredFile)
            .FirstOrDefaultAsync(item => item.Id == captions.AssetId && item.WorkspaceId == workspaceId, cancellationToken);
        if (asset is null || asset.Status != AssetStatus.Active || asset.ProjectId.HasValue && asset.ProjectId != projectId || asset.StoredFile?.Status != StoredFileStatus.Ready || !string.Equals(asset.AssetType, AssetTypes.File, StringComparison.OrdinalIgnoreCase))
            throw new MovieFinalAssemblyValidationException("ASSEMBLY_CAPTIONS_SOURCE_UNAVAILABLE", "The captions asset is not available in the movie workspace.");
        return asset;
    }

    private static MovieAssemblyCaptions NormalizeCaptions(MovieAssemblyCaptionsRequest? request)
    {
        request ??= new();
        var mode = request.Mode?.Trim().ToLowerInvariant() ?? MovieAssemblyCaptionModes.None;
        if (!MovieAssemblyCaptionModes.Supported.Contains(mode)) throw new MovieFinalAssemblyValidationException("ASSEMBLY_CAPTIONS_MODE_INVALID", "Choose a supported captions option.");
        var language = string.IsNullOrWhiteSpace(request.Language) ? null : request.Language.Trim().ToLowerInvariant();
        if (language is not null && language.Length > 16) throw new MovieFinalAssemblyValidationException("ASSEMBLY_CAPTIONS_LANGUAGE_INVALID", "The captions language is too long.");
        return new(mode, mode == MovieAssemblyCaptionModes.None ? null : request.AssetId, language);
    }

    private static void ValidateTrim(decimal start, decimal? end)
    {
        if (start < 0m || start > 86_400m || end is < 0m or > 86_400m || end.HasValue && end <= start)
            throw new MovieFinalAssemblyValidationException("ASSEMBLY_TIMELINE_TRIM_INVALID", "Timeline trim points must be bounded and ordered.");
    }

    private static string? NormalizeIdempotencyKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var normalized = key.Trim();
        if (normalized.Length > 80) throw new MovieFinalAssemblyValidationException("IDEMPOTENCY_KEY_INVALID", "The idempotency key is too long.");
        return normalized;
    }

    public static MovieFinalAssemblyDto ToDto(MovieAssembly assembly, GenerationJob? job = null)
    {
        IReadOnlyList<Guid> takeIds = [];
        try
        {
            takeIds = JsonSerializer.Deserialize<List<MovieAssemblyTimelineItem>>(assembly.TimelineJson, JsonOptions)?.Select(item => item.TakeId).ToArray() ?? [];
        }
        catch (JsonException) { }
        MovieFinalAssemblyDto dto = new(
            assembly.Id,
            assembly.MovieProjectId,
            assembly.GenerationJobId,
            assembly.AssetId,
            assembly.Status,
            assembly.ResolutionProfile,
            assembly.OutputWidth,
            assembly.OutputHeight,
            takeIds.Count,
            takeIds,
            CountJsonArray(assembly.AudioMixJson),
            ReadCaptionMode(assembly.CaptionsJson),
            assembly.QcStatus,
            assembly.QcResultJson,
            assembly.ProvenanceJson,
            assembly.ProgressPercent,
            assembly.AttemptCount,
            assembly.Status is MovieAssemblyStatuses.Planned or MovieAssemblyStatuses.Queued or MovieAssemblyStatuses.Assembling or MovieAssemblyStatuses.Failed or MovieAssemblyStatuses.Cancelled,
            assembly.CreatedAt,
            assembly.UpdatedAt,
            assembly.CompletedAt,
            job is null ? null : GenerationJobContractMapper.ToMovieDto(job));
        return dto;
    }

    private static int CountJsonArray(string json)
    {
        try { using var document = JsonDocument.Parse(json); return document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.GetArrayLength() : 0; }
        catch (JsonException) { return 0; }
    }

    private static string ReadCaptionMode(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String ? mode.GetString() ?? MovieAssemblyCaptionModes.None : MovieAssemblyCaptionModes.None;
        }
        catch (JsonException) { return MovieAssemblyCaptionModes.None; }
    }
}

public sealed class MovieFinalAssemblyValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class MovieFinalAssemblyUnavailableException() : Exception("The local final assembly executor is disabled.");
public sealed class MovieFinalAssemblyExecutionException(string code, string message = "The final assembly could not be completed.") : Exception(message)
{
    public string Code { get; } = code;
}

public sealed record MovieFinalAssemblyQcResult(
    string ContractVersion,
    string Status,
    IReadOnlyList<string> Findings,
    int Width,
    int Height,
    int DurationSeconds,
    string? OutputSha256)
{
    public bool Passed => Status == MovieFinalAssemblyQcStatuses.Passed;
}

public sealed class MovieFinalAssemblyQualityControl
{
    public const string ContractVersion = "movie-final-assembly-qc.v1";

    public MovieFinalAssemblyQcResult Evaluate(MovieFinalAssemblyInput input, MovieFinalAssemblyExecutionResult output)
    {
        var findings = new List<string>();
        if (output.Resolution.Width != input.Profile.Width || output.Resolution.Height != input.Profile.Height) findings.Add("MOVIE_ASSEMBLY_QC_RESOLUTION_MISMATCH");
        // Invalid runtime plans must never be accepted as successful master exports.
        // The positive-duration fallback below is only for safe arithmetic.
        if (input.ExpectedDurationSeconds is <= 0 or > 7_200) findings.Add("MOVIE_ASSEMBLY_QC_EXPECTED_DURATION_INVALID");
        if (output.SizeBytes <= 0) findings.Add("MOVIE_ASSEMBLY_QC_OUTPUT_EMPTY");
        if (!output.DurationMeasured) findings.Add("MOVIE_ASSEMBLY_QC_DURATION_UNMEASURED");
        if (output.DurationSeconds <= 0) findings.Add("MOVIE_ASSEMBLY_QC_DURATION_INVALID");
        // A short but positive measured output must not pass final-master QC:
        // an accidentally truncated feature film would otherwise be published
        // as ready. Allow the same five-second container timing tolerance in
        // both directions, without rounding a missing/zero runtime into success.
        var expectedDuration = Math.Max(1L, input.ExpectedDurationSeconds);
        if (output.DurationSeconds > 0 && output.DurationSeconds < Math.Max(1L, expectedDuration - 5L))
            findings.Add("MOVIE_ASSEMBLY_QC_DURATION_TRUNCATED");
        if (output.DurationSeconds > expectedDuration + 5L) findings.Add("MOVIE_ASSEMBLY_QC_DURATION_EXCEEDED");
        return new(ContractVersion, findings.Count == 0 ? MovieFinalAssemblyQcStatuses.Passed : MovieFinalAssemblyQcStatuses.Failed, findings, output.Resolution.Width, output.Resolution.Height, output.DurationSeconds, output.OutputSha256);
    }
}

// Populated by the local executor after bounded ffprobe inspection.
// The request may exist before probing, but the command builder now refuses
// to render unless it has complete per-source duration/audio evidence.
public sealed record MovieFinalAssemblyVideoProbe(decimal DurationSeconds, bool HasAudio);

public sealed record MovieFinalAssemblyExecutionRequest(
    MovieFinalAssemblyInput Contract,
    IReadOnlyDictionary<Guid, string> SourcePaths,
    IReadOnlyDictionary<Guid, MovieFinalAssemblyVideoProbe>? VideoProbes = null,
    IReadOnlyDictionary<Guid, string>? VoicedTakePaths = null);

public sealed record MovieFinalAssemblyExecutionResult(
    string FileName,
    string ContentType,
    long SizeBytes,
    Func<CancellationToken, Task<Stream>> OpenReadAsync,
    MovieResolution Resolution,
    int DurationSeconds,
    string? OutputSha256,
    string? MetadataJson = null,
    bool DurationMeasured = true);

public interface IMovieFinalAssemblyExecutor
{
    string Key { get; }
    bool IsAvailable { get; }
    Task<MovieFinalAssemblyExecutionResult> ExecuteAsync(MovieFinalAssemblyExecutionRequest request, IProgress<int> progress, CancellationToken cancellationToken);
}

public sealed class UnavailableMovieFinalAssemblyExecutor : IMovieFinalAssemblyExecutor
{
    public string Key => "unconfigured";
    public bool IsAvailable => false;
    public Task<MovieFinalAssemblyExecutionResult> ExecuteAsync(MovieFinalAssemblyExecutionRequest request, IProgress<int> progress, CancellationToken cancellationToken) => Task.FromException<MovieFinalAssemblyExecutionResult>(new MovieFinalAssemblyUnavailableException());
}

public sealed class MovieFinalAssemblyOptions
{
    public bool Enabled { get; set; }
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    public long MaxOutputBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public int ProcessTimeoutSeconds { get; set; } = 3_600;
}

public static class FfmpegMovieFinalAssemblyCommandBuilder
{
    public static IReadOnlyList<string> Build(MovieFinalAssemblyExecutionRequest request, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("An output path is required.", nameof(outputPath));
        if (request.Contract.Timeline.Count == 0) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_TIMELINE_EMPTY");
        if (request.Contract.ExpectedDurationSeconds is <= 0 or > 7_200)
            throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DURATION_INVALID");
        // Background workers must never let FFmpeg consume the process stdin.
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-y" };
        foreach (var item in request.Contract.Timeline)
        {
            if (!request.SourcePaths.TryGetValue(item.AssetId, out var path)) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PATH_MISSING");
            if ((item.Dialogue is { Count: > 0 } || item.Sound != null) && (request.VoicedTakePaths == null || !request.VoicedTakePaths.TryGetValue(item.TakeId, out path)))
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DIALOGUE_MISSING");
            args.Add("-i"); args.Add(path);
        }
        foreach (var item in request.Contract.AudioMixInputs)
        {
            if (!request.SourcePaths.TryGetValue(item.AssetId, out var path)) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_AUDIO_PATH_MISSING");
            args.Add("-i"); args.Add(path);
        }
        // FFmpeg input options must precede filter/output mapping options. In
        // particular, registering an embedded subtitle input after -map causes
        // FFmpeg to reject the command before assembly starts.
        if (request.Contract.Captions.Mode == MovieAssemblyCaptionModes.Embedded
            && request.Contract.Captions.AssetId is Guid embeddedCaptionId)
        {
            if (!request.SourcePaths.TryGetValue(embeddedCaptionId, out var captionsPath))
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_CAPTIONS_PATH_MISSING");
            args.Add("-i"); args.Add(captionsPath);
        }
        var filters = new List<string>();
        for (var index = 0; index < request.Contract.Timeline.Count; index++)
        {
            var item = request.Contract.Timeline[index];
            var trim = item.OutPointSeconds.HasValue
                ? $"trim=start={Format(item.InPointSeconds)}:end={Format(item.OutPointSeconds.Value)}"
                : $"trim=start={Format(item.InPointSeconds)}";
            // Never guess that a source has an audio stream. The real executor
            // probes every distinct input before calling this builder; callers
            // without that evidence must fail closed rather than emit [i:a].
            if (request.VideoProbes is null
                || !request.VideoProbes.TryGetValue(item.AssetId, out var probe)
                || probe is null)
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_MISSING");
            if (probe.DurationSeconds <= 0m || probe.DurationSeconds > 86_400m
                || item.InPointSeconds >= probe.DurationSeconds
                || item.OutPointSeconds is decimal end && end > probe.DurationSeconds + 0.5m)
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_DURATION_INVALID");
            // FFmpeg concat requires matching geometry, pixel format and SAR
            // across every segment. Normalize *before* concat; scaling only
            // the concatenated master fails for mixed-resolution provider clips.
            var normalizedVideo = $"{trim},setpts=PTS-STARTPTS,scale={request.Contract.Profile.Width}:{request.Contract.Profile.Height}:force_original_aspect_ratio=decrease,pad={request.Contract.Profile.Width}:{request.Contract.Profile.Height}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,format=yuv420p";
            // Some generated MP4s have only a video stream. Never address a
            // nonexistent [i:a] pad: synthesize *bounded* timeline-length
            // silence only for those clips, preserving audio from other clips.
            if (item.Dialogue is not { Count: > 0 } && (item.Sound is { } layers
                ? layers.Ambience == null && layers.Actions == null : !probe.HasAudio))
            {
                var clipDuration = (item.OutPointSeconds ?? probe.DurationSeconds) - item.InPointSeconds;
                if (clipDuration <= 0m || clipDuration > 86_400m)
                    throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_DURATION_INVALID");
                filters.Add($"[{index}:v]{normalizedVideo}[v{index}];anullsrc=r=48000:cl=stereo,atrim=duration={Format(clipDuration)},asetpts=PTS-STARTPTS[a{index}]");
            }
            else
            {
                // FFmpeg's trim filter only accepts video. Audio from generated
                // clips must use atrim; applying trim to [i:a] fails the entire
                // graph before any master can be produced.
                var audioTrim = item.OutPointSeconds.HasValue
                    ? $"atrim=start={Format(item.InPointSeconds)}:end={Format(item.OutPointSeconds.Value)}"
                    : $"atrim=start={Format(item.InPointSeconds)}";
                filters.Add($"[{index}:v]{normalizedVideo}[v{index}];[{index}:a]{audioTrim},asetpts=PTS-STARTPTS[a{index}]");
            }
        }
        var videoInputs = string.Concat(request.Contract.Timeline.Select((_, index) => $"[v{index}][a{index}]"));
        filters.Add($"{videoInputs}concat=n={request.Contract.Timeline.Count}:v=1:a=1[videoBase][timelineAudio]");
        var videoLabel = "videoBase";
        if (request.Contract.Captions.Mode == MovieAssemblyCaptionModes.BurnIn)
        {
            if (!request.Contract.Captions.AssetId.HasValue || !request.SourcePaths.TryGetValue(request.Contract.Captions.AssetId.Value, out var captionsPath)) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_CAPTIONS_PATH_MISSING");
            filters.Add($"[videoBase]subtitles=filename={EscapeFilterValue(captionsPath)}[captioned]");
            videoLabel = "captioned";
        }
        filters.Add($"[{videoLabel}]format=yuv420p[video]");
        var audioLabel = "timelineAudio";
        if (request.Contract.AudioMixInputs.Count > 0)
        {
            var audioLabels = new List<string> { "[timelineAudio]" };
            for (var index = 0; index < request.Contract.AudioMixInputs.Count; index++)
            {
                var item = request.Contract.AudioMixInputs[index];
                var inputIndex = request.Contract.Timeline.Count + index;
                // A soundtrack cue's time bounds are positions on the master timeline,
                // not offsets into the source audio file. Trim its playable span first,
                // then delay it to the intended timeline position before mixing.
                // Prevent huge/untrusted decimal timing values from overflowing the
                // millisecond delay calculation or requesting an unbounded mix.
                var maxCueTime = Math.Clamp(request.Contract.ExpectedDurationSeconds, 1, 7_200);
                if ((item.StartTimeSeconds < 0m || item.StartTimeSeconds >= maxCueTime)
                    || (item.EndTimeSeconds <= 0m || item.EndTimeSeconds > maxCueTime)
                    || item.EndTimeSeconds <= item.StartTimeSeconds)
                    throw new MovieFinalAssemblyExecutionException("ASSEMBLY_AUDIO_MIX_INVALID");
                var start = item.StartTimeSeconds ?? 0m;
                var duration = item.EndTimeSeconds.HasValue
                    ? $",atrim=duration={Format(item.EndTimeSeconds.Value - start)}"
                    : string.Empty;
                var delay = start > 0m
                    ? $",adelay=delays={Math.Round(start * 1_000m, 0, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)}:all=1"
                    : string.Empty;
                filters.Add($"[{inputIndex}:a]asetpts=PTS-STARTPTS{duration},volume={Gain(item.GainDb)}{delay}[mix{index}]");
                audioLabels.Add($"[mix{index}]");
            }
            filters.Add($"{string.Concat(audioLabels)}amix=inputs={audioLabels.Count}:duration=first:dropout_transition=0[audio]");
            audioLabel = "audio";
        }
        args.Add("-filter_complex"); args.Add(string.Join(';', filters));
        args.Add("-map"); args.Add("[video]");
        args.Add("-map"); args.Add($"[{audioLabel}]");
        if (request.Contract.Captions.Mode == MovieAssemblyCaptionModes.Embedded && request.Contract.Captions.AssetId.HasValue)
        {
            var captionIndex = request.Contract.Timeline.Count + request.Contract.AudioMixInputs.Count;
            // The subtitle source is already declared with the other inputs.
            args.Add("-map"); args.Add($"{captionIndex}:0");
            args.Add("-c:s"); args.Add("mov_text");
        }
        args.Add("-c:v"); args.Add("libx264");
        args.Add("-pix_fmt"); args.Add("yuv420p");
        args.Add("-c:a"); args.Add("aac");
        args.Add("-movflags"); args.Add("+faststart");
        // -shortest is unsafe with embedded subtitles: a sparse VTT stream can
        // end at the last cue and silently truncate an otherwise complete film.
        // Bound the output by the approved project runtime, not the shortest
        // output stream; final-master QC still rejects truncated renders.
        args.Add("-t"); args.Add(request.Contract.ExpectedDurationSeconds.ToString(CultureInfo.InvariantCulture));
        args.Add("-f"); args.Add("mp4");
        args.Add(outputPath);
        return args;
    }

    private static string Format(decimal value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Gain(decimal gainDb) => Math.Pow(10d, (double)gainDb / 20d).ToString("0.######", CultureInfo.InvariantCulture);
    private static string EscapeFilterValue(string path)
    {
        // FFmpeg parses both the subtitles filename option and then the filter
        // graph. A single escaping pass (especially within single quotes) loses
        // literal apostrophes or colons in otherwise valid caption filenames.
        // Structured process arguments prevent shell interpolation, but do not
        // replace these two distinct FFmpeg escaping layers.
        static string Escape(string value, string special)
        {
            var result = new StringBuilder(value.Length);
            foreach (var character in value)
            {
                if (special.IndexOf(character) >= 0) result.Append('\\');
                result.Append(character);
            }
            return result.ToString();
        }

        return Escape(Escape(path, "\\':"), "\\'[],;");
    }
}

public sealed class FfmpegMovieFinalAssemblyExecutor(IOptions<MovieFinalAssemblyOptions> options) : IMovieFinalAssemblyExecutor
{
    private readonly MovieFinalAssemblyOptions settings = options.Value;
    public string Key => "local";
    public bool IsAvailable => settings.Enabled
        && IsConfiguredExecutable(settings.FfmpegPath)
        && IsConfiguredExecutable(settings.FfprobePath);

    // Both programs are required. Claiming availability with a missing
    // ffprobe executable queues a job that cannot pass source-media preflight.
    private static bool IsConfiguredExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Path.IsPathRooted(path) || path.Contains(Path.DirectorySeparatorChar) || path.Contains(Path.AltDirectorySeparatorChar))
            return IsExecutableFile(path);

        var searchPath = Environment.GetEnvironmentVariable("PATH");
        return searchPath?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => IsExecutableFile(Path.Combine(directory, path))) == true;
    }

    private static bool IsExecutableFile(string path)
    {
        if (OperatingSystem.IsWindows())
            return File.Exists(Path.HasExtension(path) ? path : path + ".exe");
        if (!File.Exists(path)) return false;
        try
        {
            const UnixFileMode executeBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & executeBits) != 0;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    public async Task<MovieFinalAssemblyExecutionResult> ExecuteAsync(MovieFinalAssemblyExecutionRequest request, IProgress<int> progress, CancellationToken cancellationToken)
    {
        if (!IsAvailable) throw new MovieFinalAssemblyUnavailableException();
        var directory = Path.Combine(Path.GetTempPath(), "taslim-final-assembly", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var outputPath = Path.Combine(directory, "master.mp4");
        try
        {
            var start = Stopwatch.GetTimestamp();
            // Probe each distinct source once; the builder must never infer
            // audio presence from a file extension or an assumed provider.
            var videoProbes = await ProbeVideoSourcesAsync(request, cancellationToken);
            var voiced = new Dictionary<Guid, string>();
            foreach (var item in request.Contract.Timeline.Where(i => i.Sound != null || i.Dialogue is { Count: > 0 }))
            {
                var probe = videoProbes[item.AssetId];
                var path = request.SourcePaths[item.AssetId];
                // A managed shot may already contain all three layers. Rebuild once
                // from its picture, so changed voices and export mutes never double.
                var hasAudio = item.Sound == null && probe.HasAudio;
                var ambient = item.Sound?.Ambience;
                var actions = item.Sound?.Actions is { } plan
                    ? await MovieActionAudio.RenderAsync(this, path, probe.DurationSeconds, plan, directory, cancellationToken)
                    : null;
                // Bound open inputs. Add ambience and action audio only on pass one.
                foreach (var group in (item.Dialogue ?? []).Chunk(24).DefaultIfEmpty([]))
                {
                    var output = Path.Combine(directory, $"{Guid.NewGuid():N}.mp4");
                    var arguments = MovieDialogueDub.Build(path, hasAudio, probe.DurationSeconds, group, request.SourcePaths, output, ambient, actions);
                    await RunFfmpegAsync(arguments, cancellationToken);
                    if (actions != null) File.Delete(actions);
                    actions = ambient = null;
                    if (path != request.SourcePaths[item.AssetId]) File.Delete(path);
                    path = output;
                    hasAudio = true;
                }
                voiced.Add(item.TakeId, path);
            }
            var probedRequest = request with { VideoProbes = videoProbes, VoicedTakePaths = voiced };
            progress.Report(35);
            await RunFfmpegAsync(FfmpegMovieFinalAssemblyCommandBuilder.Build(probedRequest, outputPath), cancellationToken);
            var info = new FileInfo(outputPath);
            if (!info.Exists || info.Length <= 0 || info.Length > Math.Min(2L * 1024 * 1024 * 1024, Math.Max(1, settings.MaxOutputBytes))) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_OUTPUT_INVALID");
            progress.Report(90);
            var hash = await ComputeSha256Async(outputPath, cancellationToken);
            var duration = await MeasureDurationAsync(outputPath, cancellationToken);
            return new(
                "master.mp4",
                "video/mp4",
                info.Length,
                _ => Task.FromResult<Stream>(new DeleteOnDisposeFileStream(outputPath, directory)),
                new MovieResolution(request.Contract.Profile.Width, request.Contract.Profile.Height),
                duration,
                hash,
                JsonSerializer.Serialize(new { width = request.Contract.Profile.Width, height = request.Contract.Profile.Height, durationSeconds = duration, durationMeasured = true, outputSha256 = hash, elapsedMilliseconds = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds }),
                true);
        }
        catch
        {
            TryDelete(directory);
            throw;
        }
    }

    internal async Task RunFfmpegAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo { FileName = settings.FfmpegPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = false };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_EXECUTION_FAILED");
        try
        {
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(Math.Clamp(settings.ProcessTimeoutSeconds, 1, 86_400)), cancellationToken);
            }
            catch (TimeoutException)
            {
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_EXECUTION_TIMEOUT");
            }
            var error = await errorTask;
            if (process.ExitCode != 0)
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_EXECUTION_FAILED", string.IsNullOrWhiteSpace(error) ? "The local assembly process failed." : "The local assembly process failed safely.");
        }
        finally
        {
            // WaitAsync does not stop its underlying process when it times out
            // or the caller cancels. Never strand an FFmpeg renderer holding
            // private inputs and CPU after the assembly job is abandoned.
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                catch (TimeoutException) { }
            }
        }
    }

    private async Task<IReadOnlyDictionary<Guid, MovieFinalAssemblyVideoProbe>> ProbeVideoSourcesAsync(
        MovieFinalAssemblyExecutionRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.FfprobePath)
            || (Path.IsPathRooted(settings.FfprobePath) && !File.Exists(settings.FfprobePath)))
            throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_FAILED");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Min(120, Math.Clamp(settings.ProcessTimeoutSeconds, 1, 86_400))));
        var probes = new Dictionary<Guid, MovieFinalAssemblyVideoProbe>();
        try
        {
            foreach (var item in request.Contract.Timeline)
            {
                if (probes.ContainsKey(item.AssetId)) continue;
                if (!request.SourcePaths.TryGetValue(item.AssetId, out var sourcePath) || !File.Exists(sourcePath))
                    throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PATH_MISSING");
                probes.Add(item.AssetId, await ProbeVideoSourceAsync(settings.FfprobePath, sourcePath, budget.Token));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_FAILED");
        }
        return probes;
    }

    internal static async Task<MovieFinalAssemblyVideoProbe> ProbeVideoSourceAsync(
        string ffprobePath, string path, CancellationToken cancellationToken, bool movOnly = false, string? audioFormat = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        if (audioFormat is not (null or "mp3" or "wav")) throw new ArgumentOutOfRangeException(nameof(audioFormat));
        if (movOnly || audioFormat is not null)
        {
            // Provider downloads must be self-contained MP4/MOV files. Restrict demuxing to the staged file.
            foreach (var argument in new[] { "-protocol_whitelist", "file", "-f", audioFormat ?? "mov" })
                startInfo.ArgumentList.Add(argument);
        }
        foreach (var argument in new[] { "-v", "error", "-show_entries", "stream=codec_type:format=duration", "-of", "json", path })
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_FAILED");
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            var output = await outputTask;
            _ = await errorTask; // Never include private source paths or probe stderr in errors.
            if (process.ExitCode != 0 || output.Length > 65_536)
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_FAILED");
            return ParseVideoProbeJson(output, audioFormat is not null);
        }
        catch (TimeoutException)
        {
            throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_FAILED");
        }
        finally
        {
            if (!process.HasExited)
            {
                // Reap a timed-out/cancelled ffprobe before removing the private
                // source directory. Kill alone is not an awaited process exit.
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                catch (TimeoutException) { }
            }
        }
    }

    internal static MovieFinalAssemblyVideoProbe ParseVideoProbeJson(string output, bool audioOnly = false)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array
                || !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.Object
                || !format.TryGetProperty("duration", out var durationValue) || durationValue.ValueKind != JsonValueKind.String
                || !decimal.TryParse(durationValue.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
                || duration <= 0m || duration > 86_400m)
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_FAILED");
            var hasVideo = false;
            var hasAudio = false;
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.ValueKind != JsonValueKind.Object
                    || !stream.TryGetProperty("codec_type", out var type) || type.ValueKind != JsonValueKind.String)
                    continue;
                hasVideo |= type.GetString() == "video";
                hasAudio |= type.GetString() == "audio";
            }
            if (audioOnly ? !hasAudio || hasVideo : !hasVideo) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_FAILED");
            return new(duration, hasAudio);
        }
        catch (JsonException)
        {
            throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_PROBE_FAILED");
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private async Task<int> MeasureDurationAsync(string path, CancellationToken cancellationToken)
    {
        if (Path.IsPathRooted(settings.FfprobePath) && !File.Exists(settings.FfprobePath))
            throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DURATION_MEASUREMENT_FAILED");
        if (string.IsNullOrWhiteSpace(settings.FfprobePath))
            throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DURATION_MEASUREMENT_FAILED");

        var startInfo = new ProcessStartInfo
        {
            FileName = settings.FfprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path })
            startInfo.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DURATION_MEASUREMENT_FAILED");
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                // A duration probe is a metadata operation, not a second render.
                // Keep its budget bounded even for a two-hour Movie project.
                await process.WaitForExitAsync(cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(Math.Min(15, Math.Clamp(settings.ProcessTimeoutSeconds, 1, 86_400))), cancellationToken);
            }
            catch (TimeoutException)
            {
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DURATION_MEASUREMENT_FAILED");
            }
            var output = (await outputTask).Trim();
            _ = await errorTask; // Do not disclose private output paths through probe diagnostics.
            if (process.ExitCode != 0 || output.Length > 64
                || !decimal.TryParse(output, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                || seconds <= 0m || seconds > int.MaxValue)
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DURATION_MEASUREMENT_FAILED");
            return Math.Max(1, checked((int)Math.Round(seconds, MidpointRounding.AwayFromZero)));
        }
        finally
        {
            // WaitAsync timeout/cancellation does not terminate ffprobe. Do not
            // strand a child process holding private master output and CPU.
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                catch (TimeoutException) { }
            }
        }
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch { }
    }

    private sealed class DeleteOnDisposeFileStream(string path, string directory) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, System.IO.FileOptions.Asynchronous)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) TryDelete(directory);
        }
    }
}

public sealed class MovieFinalAssemblyExecutionStore(TaslimDbContext db)
{
    public async Task MarkRunningAsync(Guid jobId, Guid token, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await db.MovieAssemblies.Where(item => item.GenerationJobId == jobId && item.GenerationJob!.Status == GenerationJobStatus.Running && item.GenerationJob.ConcurrencyToken == token)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieAssemblyStatuses.Assembling).SetProperty(item => item.AttemptCount, item => item.AttemptCount + 1).SetProperty(item => item.ProgressPercent, 5).SetProperty(item => item.LastErrorCode, (string?)null).SetProperty(item => item.UpdatedAt, now), cancellationToken);
    }

    public async Task TouchCheckpointAsync(Guid assemblyId, Guid jobId, Guid token, string phase, int progress, CancellationToken cancellationToken)
    {
        var checkpoint = JsonSerializer.Serialize(new { phase, progressPercent = Math.Clamp(progress, 0, 99), updatedAt = DateTime.UtcNow });
        var now = DateTime.UtcNow;
        await db.MovieAssemblies.Where(item => item.Id == assemblyId && item.GenerationJobId == jobId && item.GenerationJob!.Status == GenerationJobStatus.Running && item.GenerationJob.ConcurrencyToken == token)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.CheckpointJson, checkpoint).SetProperty(item => item.ProgressPercent, Math.Clamp(progress, 0, 99)).SetProperty(item => item.UpdatedAt, now), cancellationToken);
    }

    public async Task MarkReadyAsync(Guid jobId, Guid token, Guid assetId, string? metadataJson, string qcResultJson, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var checkpoint = JsonSerializer.Serialize(new { phase = "published", progressPercent = 100 });
        await db.MovieAssemblies.Where(item => item.GenerationJobId == jobId && item.GenerationJob!.Status == GenerationJobStatus.Succeeded && item.GenerationJob.ConcurrencyToken == token)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieAssemblyStatuses.Ready).SetProperty(item => item.AssetId, assetId).SetProperty(item => item.MetadataJson, metadataJson).SetProperty(item => item.QcStatus, MovieFinalAssemblyQcStatuses.Passed).SetProperty(item => item.QcResultJson, qcResultJson).SetProperty(item => item.ProgressPercent, 100).SetProperty(item => item.CompletedAt, now).SetProperty(item => item.UpdatedAt, now).SetProperty(item => item.CheckpointJson, checkpoint), cancellationToken);
    }

    public async Task MarkFailedAsync(Guid jobId, Guid token, string code, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await db.MovieAssemblies.Where(item => item.GenerationJobId == jobId && item.GenerationJob!.Status == GenerationJobStatus.Running && item.GenerationJob.ConcurrencyToken == token)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieAssemblyStatuses.Failed).SetProperty(item => item.LastErrorCode, code).SetProperty(item => item.QcStatus, MovieFinalAssemblyQcStatuses.Failed).SetProperty(item => item.UpdatedAt, now), cancellationToken);
    }

    public async Task MarkCancelledAsync(Guid jobId, Guid token, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await db.MovieAssemblies.Where(item => item.GenerationJobId == jobId && item.GenerationJob!.Status == GenerationJobStatus.Running && item.GenerationJob.ConcurrencyToken == token)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieAssemblyStatuses.Cancelled).SetProperty(item => item.LastErrorCode, GenerationJobErrorCodes.MovieAssemblyCancelled).SetProperty(item => item.UpdatedAt, now), cancellationToken);
    }
}

public sealed class MovieFinalAssemblyJobHandler(
    TaslimDbContext db,
    IMovieFinalAssemblyExecutor executor,
    MovieFinalAssemblyExecutionStore executions,
    MovieFinalAssemblyQualityControl qualityControl,
    IFileStorageService storage) : IGenerationJobHandler
{
    public bool CanHandle(string jobType) => string.Equals(jobType, GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase);

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        var input = Deserialize(job.InputJson);
        var assembly = await db.MovieAssemblies.FirstOrDefaultAsync(item => item.Id == input.AssemblyId && item.MovieProjectId == input.MovieProjectId, cancellationToken)
            ?? throw new MovieFinalAssemblyExecutionException(GenerationJobErrorCodes.MovieAssemblyTargetInvalid);
        if (assembly.GenerationJobId is null)
        {
            // A legacy queue row can predate atomic publication. Only its own canonical
            // input can adopt the unlinked target, even if a competing worker raced us.
            var activeClaim = db.GenerationJobs.Where(claim => claim.Id == job.Id && claim.Status == GenerationJobStatus.Running
                && claim.JobType == GenerationJobTypes.MovieAssembly && claim.ConcurrencyToken == job.ConcurrencyToken
                && claim.InputJson == job.InputJson && claim.RetryOfJobId == null);
            await db.MovieAssemblies.Where(item => item.Id == assembly.Id && item.GenerationJobId == null
                    && activeClaim.Any(claim => claim.IdempotencyKey == item.IdempotencyKey && claim.CreatedByUserId == item.RequestedByUserId
                        && claim.WorkspaceId == item.MovieProject.WorkspaceId && claim.ProjectId == item.MovieProject.ProjectId)
                    && item.RequestFingerprint == input.RequestFingerprint && item.IdempotencyKey == input.IdempotencyKey
                    && (item.Status == MovieAssemblyStatuses.Planned || item.Status == MovieAssemblyStatuses.Queued
                        || (item.Status == MovieAssemblyStatuses.Failed && item.LastErrorCode == GenerationJobErrorCodes.MovieAssemblyQueueFailed)))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.GenerationJobId, job.Id)
                    .SetProperty(item => item.UpdatedAt, DateTime.UtcNow), cancellationToken);
            await db.Entry(assembly).ReloadAsync(cancellationToken);
        }
        if (assembly.GenerationJobId != job.Id)
        {
            throw new MovieFinalAssemblyExecutionException(GenerationJobErrorCodes.MovieAssemblyTargetInvalid);
        }
        if (!executor.IsAvailable) throw new MovieFinalAssemblyUnavailableException();
        IReadOnlyDictionary<Guid, string> sourcePaths = new Dictionary<Guid, string>();
        try
        {
            await executions.TouchCheckpointAsync(assembly.Id, job.Id, job.ConcurrencyToken, "materializing_sources", 10, cancellationToken);
            // A Full Movie project owns a separate root Project record, and every generated
            // movie asset is scoped to that root project rather than to the MovieProject id.
            // Resolve the root project so approved sources can actually be materialized.
            var rootProjectId = await db.MovieProjects.AsNoTracking()
                .Where(item => item.Id == input.MovieProjectId)
                .Select(item => item.ProjectId)
                .FirstOrDefaultAsync(cancellationToken);
            sourcePaths = await MaterializeSourcesAsync(job.WorkspaceId, rootProjectId, input, cancellationToken);
            await executions.TouchCheckpointAsync(assembly.Id, job.Id, job.ConcurrencyToken, "rendering", 20, cancellationToken);
            var output = await executor.ExecuteAsync(new MovieFinalAssemblyExecutionRequest(input, sourcePaths), progress, cancellationToken);
            var qc = qualityControl.Evaluate(input, output);
            if (!qc.Passed)
            {
                await using var rejectedOutput = await output.OpenReadAsync(CancellationToken.None);
                throw new MovieFinalAssemblyQualityControlException(qc);
            }
            await executions.TouchCheckpointAsync(assembly.Id, job.Id, job.ConcurrencyToken, "qc_passed", 95, cancellationToken);
            var metadata = output.MetadataJson ?? JsonSerializer.Serialize(new { assetType = AssetTypes.Video, contentType = output.ContentType, width = output.Resolution.Width, height = output.Resolution.Height, durationSeconds = output.DurationSeconds, outputSha256 = output.OutputSha256 });
            var artifact = new GeneratedStreamFileArtifact(output.FileName, output.ContentType, output.SizeBytes, output.OpenReadAsync, metadata);
            var result = JsonSerializer.Serialize(new { assetType = AssetTypes.Video, assemblyId = input.AssemblyId, resolutionProfile = input.ResolutionProfile, width = output.Resolution.Width, height = output.Resolution.Height, durationSeconds = output.DurationSeconds, captionsMode = input.Captions.Mode, qcStatus = qc.Status });
            return new GenerationHandlerResult(result, [new GenerationHandlerOutput(GenerationJobOutputTypes.StoredFile, null, metadata, StreamArtifact: artifact, Asset: new GeneratedAssetDescriptor("Movie master", "Final movie master export.", AssetTypes.Video, metadata))], new AiUsageMetadata("local", "movie.final-assembly", null, null, null, 0m, 0m, 0, "completed", true, SafeMetadataJson: JsonSerializer.Serialize(new { contract = "movie-final-assembly.v1", qc = qc.Status })));
        }
        finally
        {
            foreach (var path in sourcePaths.Values.Distinct(StringComparer.Ordinal))
            {
                try { File.Delete(path); } catch { }
            }
            var directory = sourcePaths.Values.Select(Path.GetDirectoryName).FirstOrDefault(item => item is not null);
            try { if (directory is not null && Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
        }
    }

    private async Task<IReadOnlyDictionary<Guid, string>> MaterializeSourcesAsync(Guid workspaceId, Guid? rootProjectId, MovieFinalAssemblyInput input, CancellationToken cancellationToken)
    {
        var captionIds = input.Captions.AssetId is Guid captionAssetId ? new[] { captionAssetId } : Array.Empty<Guid>();
        var ids = input.Timeline.Select(item => item.AssetId).Concat(input.Timeline.SelectMany(item => item.Dialogue ?? []).Select(cue => cue.AssetId)).Concat(input.AudioMixInputs.Select(item => item.AssetId)).Concat(captionIds).Distinct().ToArray();
        var files = await db.Assets.AsNoTracking().Include(item => item.StoredFile)
            .Where(item => ids.Contains(item.Id) && item.WorkspaceId == workspaceId && item.Status == AssetStatus.Active && (!item.ProjectId.HasValue || item.ProjectId == rootProjectId))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        if (files.Count != ids.Length) throw new MovieFinalAssemblyExecutionException(GenerationJobErrorCodes.MovieAssemblySourceUnavailable);
        var directory = Path.Combine(Path.GetTempPath(), "taslim-final-assembly-inputs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var paths = new Dictionary<Guid, string>();
        try
        {
            foreach (var asset in files.Values)
            {
                if (asset.StoredFile is null || asset.StoredFile.Status != StoredFileStatus.Ready) throw new MovieFinalAssemblyExecutionException(GenerationJobErrorCodes.MovieAssemblySourceUnavailable);
                await using var source = await storage.OpenReadAsync(asset.StoredFile.StorageKey, cancellationToken) ?? throw new MovieFinalAssemblyExecutionException(GenerationJobErrorCodes.MovieAssemblySourceUnavailable);
                var path = Path.Combine(directory, $"{asset.Id:N}{asset.StoredFile.Extension}");
                await using var destination = File.Create(path);
                await source.CopyToAsync(destination, cancellationToken);
                paths.Add(asset.Id, path);
            }
            return paths;
        }
        catch
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
            throw;
        }
    }

    private static MovieFinalAssemblyInput Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<MovieFinalAssemblyInput>(json) ?? throw new MovieFinalAssemblyExecutionException(GenerationJobErrorCodes.MovieAssemblyInputInvalid); }
        catch (JsonException) { throw new MovieFinalAssemblyExecutionException(GenerationJobErrorCodes.MovieAssemblyInputInvalid); }
    }
}

public sealed class MovieFinalAssemblyQualityControlException(MovieFinalAssemblyQcResult result) : Exception("The assembled master did not pass deterministic quality checks.")
{
    public MovieFinalAssemblyQcResult Result { get; } = result;
}
