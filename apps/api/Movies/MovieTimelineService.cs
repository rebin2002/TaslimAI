using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

internal sealed record MovieTimelineWriteSnapshot(Guid TimelineId, int CurrentRevisionNumber, Guid? CurrentRevisionId);

internal static class MovieTimelineWriteCoordination
{
    // All timeline writers lock this pointer row before reading revision/track/item state.
    // The shared order serializes in-place edits with publication without locking a revision first.
    public static Task<MovieTimelineWriteSnapshot?> ReadAsync(TaslimDbContext db, Guid movieProjectId, CancellationToken cancellationToken) =>
        db.MovieTimelines.AsNoTracking()
            .Where(item => item.MovieProjectId == movieProjectId)
            .Select(item => new MovieTimelineWriteSnapshot(item.Id, item.CurrentRevisionNumber, item.CurrentRevisionId))
            .SingleOrDefaultAsync(cancellationToken);

    public static async Task<MovieTimeline?> LockAsync(TaslimDbContext db, MovieTimelineWriteSnapshot snapshot, CancellationToken cancellationToken)
    {
        MovieTimeline? timeline;
        if (db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
        {
            timeline = await db.MovieTimelines
                .FromSqlInterpolated($"SELECT * FROM \"MovieTimelines\" WHERE \"Id\" = {snapshot.TimelineId} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            timeline = await db.MovieTimelines.SingleOrDefaultAsync(item => item.Id == snapshot.TimelineId, cancellationToken);
        }

        // Tracking queries do not overwrite an entity already held by a long-lived DbContext.
        // Refresh the locked row so the post-wait pointer comparison uses database state.
        if (timeline is not null)
            await db.Entry(timeline).ReloadAsync(cancellationToken);
        return timeline;
    }

    public static bool Matches(MovieTimeline timeline, MovieTimelineWriteSnapshot snapshot) =>
        timeline.Id == snapshot.TimelineId
        && timeline.CurrentRevisionNumber == snapshot.CurrentRevisionNumber
        && timeline.CurrentRevisionId == snapshot.CurrentRevisionId;
}

public interface IMovieTimelineService
{
    Task<MovieTimelineDto?> GetAsync(Guid userId, Guid movieProjectId, CancellationToken cancellationToken);
    Task<MovieTimelineRevisionDto?> CreateRevisionAsync(Guid userId, Guid movieProjectId, MovieTimelineRevisionRequest request, CancellationToken cancellationToken, bool requireCurrentRevision = false);
    Task<MovieTimelineTrackDto?> AddTrackAsync(Guid userId, Guid revisionId, MovieTimelineTrackRequest request, CancellationToken cancellationToken);
    Task<MovieTimelineItemDto?> AddItemAsync(Guid userId, Guid trackId, MovieTimelineItemRequest request, CancellationToken cancellationToken);
    Task<MovieTimelineRevisionDto?> LockRevisionAsync(Guid userId, Guid revisionId, CancellationToken cancellationToken);
    Task<MovieTimelineRevisionDto?> ApplyTransitionEditAsync(Guid userId, Guid movieProjectId, Taslim.Api.Contracts.MovieTimelineTransitionEditRequest request, CancellationToken cancellationToken);
}

public sealed class MovieTimelineService(TaslimDbContext db, MovieCollaborationAccess collaboration) : IMovieTimelineService
{
    public async Task<MovieTimelineDto?> GetAsync(Guid userId, Guid movieProjectId, CancellationToken cancellationToken)
    {
        var movie = await db.MovieProjects.AsNoTracking().FirstOrDefaultAsync(item => item.Id == movieProjectId, cancellationToken);
        if (movie is null || !await collaboration.HasPermissionAsync(userId, movieProjectId, MoviePermissions.View, cancellationToken)) return null;
        var timeline = await QueryTimeline().FirstOrDefaultAsync(item => item.MovieProjectId == movieProjectId, cancellationToken);
        return timeline is null ? null : ToDto(timeline);
    }

    public async Task<MovieTimelineRevisionDto?> CreateRevisionAsync(Guid userId, Guid movieProjectId, MovieTimelineRevisionRequest request, CancellationToken cancellationToken, bool requireCurrentRevision = false)
    {
        var movie = await db.MovieProjects.FirstOrDefaultAsync(item => item.Id == movieProjectId, cancellationToken);
        if (movie is null || !await collaboration.HasPermissionAsync(userId, movieProjectId, MoviePermissions.Edit, cancellationToken)) return null;
        ValidateBounded(request.Label, 160, "Timeline revision label");
        ValidateBounded(request.ChangeSummary, 2_000, "Timeline revision change summary");

        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var snapshot = await MovieTimelineWriteCoordination.ReadAsync(db, movieProjectId, cancellationToken);
        var isNewTimeline = snapshot is null;
        MovieTimeline timeline;
        if (snapshot is null)
        {
            var createdAt = DateTime.UtcNow;
            timeline = new MovieTimeline
            {
                Id = Guid.NewGuid(), MovieProjectId = movieProjectId, CurrentRevisionNumber = 0,
                CreatedAt = createdAt, UpdatedAt = createdAt,
            };
        }
        else
        {
            var locked = await MovieTimelineWriteCoordination.LockAsync(db, snapshot, cancellationToken);
            if (locked is null || !MovieTimelineWriteCoordination.Matches(locked, snapshot)) throw Stale();
            timeline = await db.MovieTimelines
                .Include(item => item.Revisions).ThenInclude(item => item.Tracks).ThenInclude(item => item.Items)
                .SingleAsync(item => item.Id == snapshot.TimelineId, cancellationToken);
        }
        var now = DateTime.UtcNow;

        var baseRevision = request.BaseRevisionId.HasValue
            ? timeline.Revisions.FirstOrDefault(item => item.Id == request.BaseRevisionId.Value)
            : timeline.CurrentRevisionId.HasValue
                ? timeline.Revisions.FirstOrDefault(item => item.Id == timeline.CurrentRevisionId.Value)
                : timeline.Revisions.OrderByDescending(item => item.RevisionNumber).FirstOrDefault();
        if (request.BaseRevisionId.HasValue && baseRevision is null)
            throw Invalid("The base timeline revision does not belong to this movie project.");

        if (requireCurrentRevision && request.BaseRevisionId != timeline.CurrentRevisionId)
            throw Stale();

        if (request.Tracks is not null && baseRevision is not null)
        {
            if (request.ExpectedBaseRevisionUpdatedAt is DateTime expectedBaseRevisionUpdatedAt)
            {
                if (expectedBaseRevisionUpdatedAt != baseRevision.UpdatedAt) throw Stale();
            }
            else if (!ContainsCurrentDraftContent(baseRevision, request.Tracks))
            {
                // Older clients have no snapshot token. Permit their non-destructive snapshots,
                // but never let one omit content already committed to this base revision.
                throw Stale();
            }
        }

        var revision = new MovieTimelineRevision
        {
            Id = Guid.NewGuid(), MovieTimelineId = timeline.Id, RevisionNumber = timeline.CurrentRevisionNumber + 1,
            BaseRevisionId = baseRevision?.Id, Status = MovieTimelineRevisionStatuses.Draft,
            Label = Clean(request.Label), ChangeSummary = Clean(request.ChangeSummary), CanonicalTimelineJson = Clean(request.CanonicalTimelineJson),
            CreatedByUserId = userId, CreatedAt = now, UpdatedAt = now, Timeline = timeline,
        };

        if (request.Tracks is null)
        {
            if (baseRevision is not null)
                foreach (var sourceTrack in baseRevision.Tracks.OrderBy(item => item.TrackNumber))
                    CloneTrack(revision, sourceTrack, now);
            revision.DurationMilliseconds = baseRevision?.DurationMilliseconds ?? 0;
        }
        else
        {
            if (request.Tracks.Count > 64 || request.Tracks.Sum(item => item.Items.Count) > MovieTimelineContract.MaxClips)
                throw Invalid("A timeline revision is limited to 64 tracks and 10,000 items.");
            await AddRequestedTracksAsync(revision, request.Tracks, movie.WorkspaceId, movie.ProjectId, movieProjectId, now, cancellationToken);
            revision.DurationMilliseconds = CalculateDuration(revision);
        }

        var published = await PublishRevisionAsync(timeline, revision, isNewTimeline, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return published;
    }

    public async Task<MovieTimelineRevisionDto?> ApplyTransitionEditAsync(Guid userId, Guid movieProjectId, Taslim.Api.Contracts.MovieTimelineTransitionEditRequest request, CancellationToken cancellationToken)
    {
        if (!await collaboration.HasPermissionAsync(userId, movieProjectId, MoviePermissions.Edit, cancellationToken)) return null;
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var snapshot = await MovieTimelineWriteCoordination.ReadAsync(db, movieProjectId, cancellationToken);
        if (snapshot is null) return null;
        var locked = await MovieTimelineWriteCoordination.LockAsync(db, snapshot, cancellationToken);
        if (locked is null || !MovieTimelineWriteCoordination.Matches(locked, snapshot)) throw Stale();
        var timeline = await db.MovieTimelines
            .Include(item => item.Revisions).ThenInclude(item => item.Tracks).ThenInclude(item => item.Items)
            .SingleAsync(item => item.Id == snapshot.TimelineId, cancellationToken);
        var baseRevision = request.BaseRevisionId.HasValue
            ? timeline.Revisions.FirstOrDefault(item => item.Id == request.BaseRevisionId.Value)
            : timeline.Revisions.FirstOrDefault(item => item.Id == timeline.CurrentRevisionId);
        if (baseRevision is null) throw Invalid("The base timeline revision does not belong to this movie project.");
        if (string.IsNullOrWhiteSpace(baseRevision.CanonicalTimelineJson)) throw Invalid("This timeline revision has no canonical transition snapshot to edit.");
        MovieCanonicalTimelineContract canonical;
        try { canonical = JsonSerializer.Deserialize<MovieCanonicalTimelineContract>(baseRevision.CanonicalTimelineJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new JsonException(); }
        catch (JsonException) { throw Invalid("The canonical transition snapshot is invalid."); }
        var next = MovieTimelineAuthority.ApplyUserOverride(canonical, request.Decision);
        var now = DateTime.UtcNow;
        var revision = new MovieTimelineRevision
        {
            Id = Guid.NewGuid(), MovieTimelineId = timeline.Id, RevisionNumber = timeline.CurrentRevisionNumber + 1,
            BaseRevisionId = baseRevision.Id, Status = MovieTimelineRevisionStatuses.Draft,
            Label = "Transition edit", ChangeSummary = "User-applied transition edit",
            CanonicalTimelineJson = JsonSerializer.Serialize(next, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            DurationMilliseconds = baseRevision.DurationMilliseconds, CreatedByUserId = userId, CreatedAt = now, UpdatedAt = now, Timeline = timeline,
        };
        foreach (var sourceTrack in baseRevision.Tracks.OrderBy(item => item.TrackNumber)) CloneTrack(revision, sourceTrack, now);
        var published = await PublishRevisionAsync(timeline, revision, false, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return published;
    }

    private async Task<MovieTimelineRevisionDto> PublishRevisionAsync(MovieTimeline timeline, MovieTimelineRevision revision,
        bool isNewTimeline, CancellationToken cancellationToken)
    {
        if (isNewTimeline)
        {
            var created = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "MovieTimelines" ("Id", "MovieProjectId", "CurrentRevisionNumber", "CreatedAt", "UpdatedAt")
                VALUES ({timeline.Id}, {timeline.MovieProjectId}, 0, {timeline.CreatedAt}, {timeline.UpdatedAt})
                ON CONFLICT ("MovieProjectId") DO NOTHING
                """, cancellationToken);
            if (created != 1) throw Stale();
            db.Entry(timeline).State = EntityState.Unchanged;
        }

        // Reserve the number before inserting the revision with its unique timeline/number key.
        // Only this transaction's winner can create children and advance the canonical pointer.
        var reserved = await db.MovieTimelines
            .Where(item => item.Id == timeline.Id && item.CurrentRevisionNumber == revision.RevisionNumber - 1
                && item.CurrentRevisionId == timeline.CurrentRevisionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.CurrentRevisionNumber, revision.RevisionNumber), cancellationToken);
        if (reserved != 1) throw Stale();

        foreach (var previous in timeline.Revisions.Where(item => item.Status == MovieTimelineRevisionStatuses.Draft))
            previous.Status = MovieTimelineRevisionStatuses.Superseded;
        db.MovieTimelineRevisions.Add(revision);
        await db.SaveChangesAsync(cancellationToken);
        timeline.CurrentRevisionNumber = revision.RevisionNumber;
        timeline.CurrentRevisionId = revision.Id;
        timeline.UpdatedAt = revision.UpdatedAt;
        await db.SaveChangesAsync(cancellationToken);
        await db.Entry(revision).ReloadAsync(cancellationToken);
        var result = ToDto(await QueryRevision().SingleAsync(item => item.Id == revision.Id, cancellationToken));
        return result;
    }

    private static MovieTimelineValidationException Stale() =>
        new(MovieTimelineErrors.Stale, "The canonical timeline or draft content changed. Reload the timeline before editing.");

    public async Task<MovieTimelineTrackDto?> AddTrackAsync(Guid userId, Guid revisionId, MovieTimelineTrackRequest request, CancellationToken cancellationToken)
    {
        var reference = await db.MovieTimelineRevisions.AsNoTracking()
            .Where(item => item.Id == revisionId)
            .Select(item => new { item.MovieTimelineId, MovieProjectId = item.Timeline.MovieProjectId })
            .SingleOrDefaultAsync(cancellationToken);
        if (reference is null || !await collaboration.HasPermissionAsync(userId, reference.MovieProjectId, MoviePermissions.Edit, cancellationToken)) return null;
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var snapshot = await MovieTimelineWriteCoordination.ReadAsync(db, reference.MovieProjectId, cancellationToken);
        if (snapshot is null || snapshot.TimelineId != reference.MovieTimelineId) throw Stale();
        var locked = await MovieTimelineWriteCoordination.LockAsync(db, snapshot, cancellationToken);
        if (locked is null || !MovieTimelineWriteCoordination.Matches(locked, snapshot)) throw Stale();
        var revision = await QueryRevision().FirstOrDefaultAsync(item => item.Id == revisionId, cancellationToken);
        if (revision is null) return null;
        EnsureDraft(revision);
        ValidateTrackKind(request.Kind);
        ValidateBounded(request.Name, 160, "Timeline track name");
        if (request.Items.Count > 0) throw Invalid("Create the track before adding timeline items.");
        var now = DateTime.UtcNow;
        var track = new MovieTimelineTrack
        {
            Id = Guid.NewGuid(), MovieTimelineRevisionId = revisionId,
            TrackNumber = request.TrackNumber ?? (revision.Tracks.Select(item => item.TrackNumber).DefaultIfEmpty(0).Max() + 1),
            Kind = NormalizeTrackKind(request.Kind), Name = Clean(request.Name), IsMuted = request.IsMuted,
            CreatedAt = now, UpdatedAt = now,
        };
        if (revision.Tracks.Any(item => item.TrackNumber == track.TrackNumber))
            throw Invalid("Track numbers must be unique within a revision.");
        // IDs are assigned by the service, so mark the new dependent explicitly Added rather
        // than relying on graph-attach key heuristics to distinguish it from an existing row.
        db.MovieTimelineTracks.Add(track);
        Touch(revision, now);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return ToDto(track);
    }

    public async Task<MovieTimelineItemDto?> AddItemAsync(Guid userId, Guid trackId, MovieTimelineItemRequest request, CancellationToken cancellationToken)
    {
        var reference = await db.MovieTimelineTracks.AsNoTracking()
            .Where(item => item.Id == trackId)
            .Select(item => new { item.Revision.MovieTimelineId, MovieProjectId = item.Revision.Timeline.MovieProjectId })
            .SingleOrDefaultAsync(cancellationToken);
        if (reference is null || !await collaboration.HasPermissionAsync(userId, reference.MovieProjectId, MoviePermissions.Edit, cancellationToken)) return null;
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var snapshot = await MovieTimelineWriteCoordination.ReadAsync(db, reference.MovieProjectId, cancellationToken);
        if (snapshot is null || snapshot.TimelineId != reference.MovieTimelineId) throw Stale();
        var locked = await MovieTimelineWriteCoordination.LockAsync(db, snapshot, cancellationToken);
        if (locked is null || !MovieTimelineWriteCoordination.Matches(locked, snapshot)) throw Stale();
        var track = await db.MovieTimelineTracks
            .Include(item => item.Revision).ThenInclude(item => item.Timeline)
            .Include(item => item.Items)
            .FirstOrDefaultAsync(item => item.Id == trackId, cancellationToken);
        if (track is null) return null;
        EnsureDraft(track.Revision);
        var movie = await db.MovieProjects.AsNoTracking().FirstAsync(item => item.Id == track.Revision.Timeline.MovieProjectId, cancellationToken);
        var now = DateTime.UtcNow;
        var materialized = await MaterializeItemAsync(track.Revision, track, request, movie.WorkspaceId, movie.ProjectId, now, cancellationToken);
        ValidateNoOverlaps(track.Items.Append(materialized));
        // As with tracks, these have non-default GUIDs; an explicit Add guarantees an INSERT.
        db.MovieTimelineItems.Add(materialized);
        track.UpdatedAt = now;
        Touch(track.Revision, now);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return ToDto(materialized);
    }

    public async Task<MovieTimelineRevisionDto?> LockRevisionAsync(Guid userId, Guid revisionId, CancellationToken cancellationToken)
    {
        var reference = await db.MovieTimelineRevisions.AsNoTracking()
            .Where(item => item.Id == revisionId)
            .Select(item => new { MovieProjectId = item.Timeline.MovieProjectId })
            .SingleOrDefaultAsync(cancellationToken);
        if (reference is null || !await collaboration.HasPermissionAsync(userId, reference.MovieProjectId, MoviePermissions.FinalApproval, cancellationToken)) return null;
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var snapshot = await MovieTimelineWriteCoordination.ReadAsync(db, reference.MovieProjectId, cancellationToken);
        if (snapshot is null) throw Stale();
        var locked = await MovieTimelineWriteCoordination.LockAsync(db, snapshot, cancellationToken);
        if (locked is null || !MovieTimelineWriteCoordination.Matches(locked, snapshot)) throw Stale();
        var revision = await QueryRevision().FirstOrDefaultAsync(item => item.Id == revisionId, cancellationToken);
        if (revision is null) return null;
        if (revision.Status == MovieTimelineRevisionStatuses.Locked)
        {
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return ToDto(revision);
        }
        EnsureDraft(revision);
        ValidateRevision(revision);
        var now = DateTime.UtcNow;
        revision.Status = MovieTimelineRevisionStatuses.Locked;
        revision.LockedAt = now;
        revision.LockedByUserId = userId;
        revision.UpdatedAt = now;
        var timeline = revision.Timeline;
        timeline.LockedRevisionNumber = revision.RevisionNumber;
        timeline.LockedRevisionId = revision.Id;
        timeline.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return ToDto(revision);
    }

    private async Task AddRequestedTracksAsync(
        MovieTimelineRevision revision,
        IReadOnlyList<MovieTimelineTrackRequest> requests,
        Guid workspaceId,
        Guid? projectId,
        Guid movieProjectId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var usedNumbers = new HashSet<int>();
        foreach (var request in requests)
        {
            ValidateTrackKind(request.Kind);
            ValidateBounded(request.Name, 160, "Timeline track name");
            var trackNumber = request.TrackNumber ?? (usedNumbers.Count == 0 ? 1 : usedNumbers.Max() + 1);
            if (!usedNumbers.Add(trackNumber) || trackNumber < 1) throw Invalid("Track numbers must be unique and start at 1.");
            var track = new MovieTimelineTrack
            {
                Id = Guid.NewGuid(), MovieTimelineRevisionId = revision.Id, TrackNumber = trackNumber,
                Kind = NormalizeTrackKind(request.Kind), Name = Clean(request.Name), IsMuted = request.IsMuted,
                CreatedAt = now, UpdatedAt = now,
            };
            revision.Tracks.Add(track);
            foreach (var itemRequest in request.Items)
            {
                var item = await MaterializeItemAsync(revision, track, itemRequest, workspaceId, projectId, now, cancellationToken);
                track.Items.Add(item);
            }
            ValidateNoOverlaps(track.Items);
        }
    }

    private static bool ContainsCurrentDraftContent(MovieTimelineRevision revision, IReadOnlyList<MovieTimelineTrackRequest> requests)
    {
        var requestedByNumber = new Dictionary<int, MovieTimelineTrackRequest>();
        var usedNumbers = new HashSet<int>();
        foreach (var request in requests)
        {
            var trackNumber = request.TrackNumber ?? (usedNumbers.Count == 0 ? 1 : usedNumbers.Max() + 1);
            if (!usedNumbers.Add(trackNumber)) return false;
            requestedByNumber.Add(trackNumber, request);
        }

        foreach (var currentTrack in revision.Tracks)
        {
            if (!requestedByNumber.TryGetValue(currentTrack.TrackNumber, out var requestedTrack)
                || !string.Equals(currentTrack.Kind, requestedTrack.Kind, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(currentTrack.Name, Clean(requestedTrack.Name), StringComparison.Ordinal)
                || currentTrack.IsMuted != requestedTrack.IsMuted)
                return false;

            var unmatchedItems = requestedTrack.Items.ToList();
            foreach (var currentItem in currentTrack.Items)
            {
                var matchingIndex = unmatchedItems.FindIndex(request =>
                    string.Equals(currentItem.Kind, request.Kind, StringComparison.OrdinalIgnoreCase)
                    && currentItem.SourceTakeId == request.SourceTakeId
                    && currentItem.SourceSelectId == request.SourceSelectId
                    && currentItem.SourceAssetId == request.SourceAssetId
                    && currentItem.TimelineInMilliseconds == request.TimelineInMilliseconds
                    && request.TimelineOutMilliseconds == currentItem.TimelineOutMilliseconds
                    && currentItem.SourceInMilliseconds == request.SourceInMilliseconds
                    && currentItem.SourceOutMilliseconds == request.SourceOutMilliseconds
                    && string.Equals(currentItem.Label, Clean(request.Label), StringComparison.Ordinal)
                    && string.Equals(currentItem.MetadataJson, request.MetadataJson?.Trim(), StringComparison.Ordinal));
                if (matchingIndex < 0) return false;
                unmatchedItems.RemoveAt(matchingIndex);
            }
        }
        return true;
    }

    private async Task<MovieTimelineItem> MaterializeItemAsync(
        MovieTimelineRevision revision,
        MovieTimelineTrack track,
        MovieTimelineItemRequest request,
        Guid workspaceId,
        Guid? projectId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var kind = NormalizeItemKind(request.Kind);
        ValidateKindForTrack(kind, track.Kind);
        ValidateBounded(request.Label, 160, "Timeline item label");
        ValidateMetadata(request.MetadataJson);
        if (request.TimelineInMilliseconds < 0 || request.TimelineInMilliseconds > 86_400_000 || request.TimelineOutMilliseconds is > 86_400_000)
            throw Invalid("Timeline points must be within the supported 24-hour range.");
        if (request.SourceInMilliseconds is < 0 or > 86_400_000 || request.SourceOutMilliseconds is < 0 or > 86_400_000)
            throw Invalid("Source in/out points cannot be negative.");
        if (kind == MovieTimelineItemKinds.Gap)
        {
            if (request.SourceTakeId.HasValue || request.SourceSelectId.HasValue || request.SourceAssetId.HasValue || request.SourceInMilliseconds.HasValue || request.SourceOutMilliseconds.HasValue)
                throw Invalid("A gap cannot reference a source take or asset.");
            if (!request.TimelineOutMilliseconds.HasValue || request.TimelineOutMilliseconds.Value <= request.TimelineInMilliseconds)
                throw Invalid("A gap requires a positive timeline in/out range.");
        }

        Guid? sourceTakeId = null;
        Guid? sourceSelectId = null;
        Guid? sourceAssetId = null;
        int? sourceIn = null;
        int? sourceOut = null;
        var sourceDuration = 0;
        if (kind == MovieTimelineItemKinds.VisualTake)
        {
            if (request.SourceSelectId.HasValue && request.SourceAssetId.HasValue)
                throw SourceInvalid("A visual timeline item cannot combine a select and an independent source asset.");

            MovieTake? take;
            MovieTakeSelect? select = null;
            if (request.SourceSelectId.HasValue)
            {
                select = await db.MovieTakeSelects
                    .Include(item => item.MovieTake).ThenInclude(item => item.MovieShot).ThenInclude(item => item.Scene)
                    .Include(item => item.MovieTake).ThenInclude(item => item.Asset)
                    .Include(item => item.MovieTake).ThenInclude(item => item.MovieClip).ThenInclude(item => item!.Asset)
                    .FirstOrDefaultAsync(item => item.Id == request.SourceSelectId.Value, cancellationToken);
                take = select?.MovieTake;
                if (select is null || take is null || select.Status != MovieTakeSelectStatuses.Approved
                    || (request.SourceTakeId.HasValue && request.SourceTakeId.Value != take.Id))
                    throw SourceInvalid("The timeline select must be an approved select belonging to the referenced take.");
            }
            else
            {
                if (!request.SourceTakeId.HasValue) throw SourceInvalid("A visual timeline item must reference a selected take.");
                take = await db.MovieTakes
                    .Include(item => item.MovieShot).ThenInclude(item => item.Scene)
                    .Include(item => item.Asset)
                    .Include(item => item.MovieClip).ThenInclude(item => item!.Asset)
                    .FirstOrDefaultAsync(item => item.Id == request.SourceTakeId.Value, cancellationToken);
            }

            if (take is null || take.MovieShot.Scene.MovieProjectId != revision.Timeline.MovieProjectId)
                throw SourceInvalid("The selected take does not belong to this movie project.");
            if (!(take.SelectedAt.HasValue || take.MovieShot.SelectedTakeId == take.Id || take.MovieShot.FinalTakeId == take.Id)
                || take.Status is not (MovieTakeStatuses.Approved or MovieTakeStatuses.Selected))
                throw SourceInvalid("Only an approved selected or finalized take can be placed on the timeline.");
            var asset = take.Asset ?? take.MovieClip?.Asset;
            if (asset is null || asset.WorkspaceId != workspaceId || asset.ProjectId.HasValue && asset.ProjectId != projectId || !MovieTimelineSourceRules.IsApprovedAsset(asset)
                || !string.Equals(asset.AssetType, AssetTypes.Video, StringComparison.OrdinalIgnoreCase))
                throw SourceInvalid("The selected take must have an approved active video asset.");
            sourceTakeId = take.Id;
            sourceSelectId = select?.Id;
            sourceAssetId = asset.Id;
            sourceDuration = await ResolveTakeDurationAsync(take, asset, cancellationToken);

            if (select is not null)
            {
                if ((request.SourceInMilliseconds.HasValue && request.SourceInMilliseconds.Value != select.StartMilliseconds)
                    || (request.SourceOutMilliseconds.HasValue && request.SourceOutMilliseconds.Value != select.EndMilliseconds))
                    throw Invalid("A timeline select uses its persisted trim boundaries.");
                sourceIn = select.StartMilliseconds;
                sourceOut = select.EndMilliseconds;
            }
        }
        else if (kind is MovieTimelineItemKinds.AudioAsset or MovieTimelineItemKinds.CaptionAsset)
        {
            if (request.SourceSelectId.HasValue) throw SourceInvalid("Only visual timeline items can reference a take select.");
            if (!request.SourceAssetId.HasValue) throw SourceInvalid("An audio or caption timeline item must reference an asset.");
            var asset = await db.Assets.FirstOrDefaultAsync(item => item.Id == request.SourceAssetId.Value && item.WorkspaceId == workspaceId, cancellationToken);
            if (asset is null || asset.ProjectId.HasValue && asset.ProjectId != projectId || !MovieTimelineSourceRules.IsApprovedAsset(asset)) throw SourceInvalid("The source asset must be active and approved in this movie project.");
            if (kind == MovieTimelineItemKinds.AudioAsset && !MovieTimelineSourceRules.IsAudioAsset(asset))
                throw SourceInvalid("The source asset is not an approved audio asset.");
            if (kind == MovieTimelineItemKinds.CaptionAsset && !MovieTimelineSourceRules.IsCaptionAsset(asset))
                throw SourceInvalid("The source asset is not a supported caption file.");
            sourceAssetId = asset.Id;
            sourceDuration = MovieTimelineSourceRules.TryReadDurationMilliseconds(asset, out var assetDuration) ? assetDuration : 0;
        }

        if (kind != MovieTimelineItemKinds.Gap && sourceIn is null)
        {
            sourceIn = request.SourceInMilliseconds ?? 0;
            sourceOut = request.SourceOutMilliseconds ?? (sourceDuration > 0 ? sourceDuration : null);
            if (!sourceOut.HasValue)
                throw SourceInvalid("The source duration is required to derive a deterministic out-point.");
            if (sourceOut <= sourceIn || (sourceDuration > 0 && sourceOut > sourceDuration))
                throw Invalid("Source in/out points must be positive, ordered, and within the source duration.");
        }

        var duration = kind == MovieTimelineItemKinds.Gap
            ? request.TimelineOutMilliseconds!.Value - request.TimelineInMilliseconds
            : sourceOut!.Value - sourceIn!.Value;
        var timelineOut = request.TimelineOutMilliseconds ?? checked(request.TimelineInMilliseconds + duration);
        if (timelineOut <= request.TimelineInMilliseconds || timelineOut - request.TimelineInMilliseconds != duration)
            throw Invalid("Timeline in/out points must match the trimmed source duration.");
        return new MovieTimelineItem
        {
                Id = Guid.NewGuid(), MovieTimelineTrackId = track.Id, Sequence = track.Items.Count + 1,
            Kind = kind, SourceTakeId = sourceTakeId, SourceSelectId = sourceSelectId, SourceAssetId = sourceAssetId,
            TimelineInMilliseconds = request.TimelineInMilliseconds, TimelineOutMilliseconds = timelineOut,
            SourceInMilliseconds = sourceIn, SourceOutMilliseconds = sourceOut, DurationMilliseconds = duration,
            Label = Clean(request.Label), MetadataJson = request.MetadataJson?.Trim(), CreatedAt = now, UpdatedAt = now,
        };
    }

    private async Task<int> ResolveTakeDurationAsync(MovieTake take, Asset asset, CancellationToken cancellationToken)
    {
        if (MovieTimelineSourceRules.TryReadDurationMilliseconds(asset, out var assetDuration)) return assetDuration;
        if (take.MovieClip?.DurationSeconds is > 0) return checked(take.MovieClip.DurationSeconds.Value * 1000);
        if (take.MetadataJson is not null && TryReadDuration(take.MetadataJson, out var takeDuration)) return takeDuration;
        var shotDuration = await db.MovieShots.Where(item => item.Id == take.MovieShotId).Select(item => item.DurationSeconds).SingleAsync(cancellationToken);
        if (shotDuration is > 0) return checked(shotDuration.Value * 1000);
        throw SourceInvalid("The selected take has no trusted duration metadata.");
    }

    private static bool TryReadDuration(string json, out int duration)
    {
        duration = 0;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("durationMilliseconds", out var milliseconds) && milliseconds.TryGetInt32(out duration) && duration > 0) return true;
            if (root.TryGetProperty("durationSeconds", out var seconds) && seconds.TryGetDouble(out var value) && value > 0 && value * 1000 <= int.MaxValue)
            {
                duration = checked((int)Math.Round(value * 1000, MidpointRounding.AwayFromZero));
                return duration > 0;
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static void ValidateRevision(MovieTimelineRevision revision)
    {
        foreach (var track in revision.Tracks) ValidateNoOverlaps(track.Items);
        revision.DurationMilliseconds = CalculateDuration(revision);
    }

    private static void ValidateNoOverlaps(IEnumerable<MovieTimelineItem> items)
    {
        var ordered = items.OrderBy(item => item.TimelineInMilliseconds).ThenBy(item => item.Sequence).ToArray();
        for (var index = 1; index < ordered.Length; index++)
            if (ordered[index].TimelineInMilliseconds < ordered[index - 1].TimelineOutMilliseconds)
                throw Invalid("Items may overlap across tracks, but not within the same track.");
    }

    private static int CalculateDuration(MovieTimelineRevision revision) =>
        revision.Tracks.SelectMany(item => item.Items).Select(item => item.TimelineOutMilliseconds).DefaultIfEmpty(0).Max();

    private static void CloneTrack(MovieTimelineRevision revision, MovieTimelineTrack source, DateTime now)
    {
        var track = new MovieTimelineTrack
        {
            Id = Guid.NewGuid(), MovieTimelineRevisionId = revision.Id, TrackNumber = source.TrackNumber,
            Kind = source.Kind, Name = source.Name, IsMuted = source.IsMuted, CreatedAt = now, UpdatedAt = now,
        };
        foreach (var sourceItem in source.Items.OrderBy(item => item.Sequence))
        {
            track.Items.Add(new MovieTimelineItem
            {
                Id = Guid.NewGuid(), MovieTimelineTrackId = track.Id, Sequence = sourceItem.Sequence,
                Kind = sourceItem.Kind, SourceTakeId = sourceItem.SourceTakeId, SourceSelectId = sourceItem.SourceSelectId, SourceAssetId = sourceItem.SourceAssetId,
                TimelineInMilliseconds = sourceItem.TimelineInMilliseconds, TimelineOutMilliseconds = sourceItem.TimelineOutMilliseconds,
                SourceInMilliseconds = sourceItem.SourceInMilliseconds, SourceOutMilliseconds = sourceItem.SourceOutMilliseconds,
                DurationMilliseconds = sourceItem.DurationMilliseconds, Label = sourceItem.Label, MetadataJson = sourceItem.MetadataJson,
                CreatedAt = now, UpdatedAt = now,
            });
        }
        revision.Tracks.Add(track);
    }

    private IQueryable<MovieTimeline> QueryTimeline() => db.MovieTimelines.AsNoTracking()
        .Include(item => item.Revisions).ThenInclude(item => item.Tracks).ThenInclude(item => item.Items)
        .Include(item => item.CurrentRevision)
        .Include(item => item.LockedRevision);

    private IQueryable<MovieTimelineRevision> QueryRevision() => db.MovieTimelineRevisions
        .Include(item => item.Timeline)
        .Include(item => item.Tracks).ThenInclude(item => item.Items);

    private static MovieTimelineDto ToDto(MovieTimeline timeline)
    {
        var revisions = timeline.Revisions.OrderBy(item => item.RevisionNumber).Select(ToDto).ToArray();
        return new(timeline.Id, timeline.MovieProjectId, timeline.CurrentRevisionNumber, timeline.CurrentRevisionId,
            timeline.LockedRevisionNumber, timeline.LockedRevisionId, revisions,
            revisions.FirstOrDefault(item => item.Id == timeline.CurrentRevisionId));
    }

    private static MovieTimelineRevisionDto ToDto(MovieTimelineRevision revision) => new(
        revision.Id, revision.Timeline.MovieProjectId, revision.RevisionNumber, revision.BaseRevisionId, revision.Status,
        revision.Label, revision.ChangeSummary, revision.DurationMilliseconds, revision.CreatedAt, revision.UpdatedAt,
        revision.LockedAt, revision.LockedByUserId, revision.Tracks.OrderBy(item => item.TrackNumber).Select(ToDto).ToArray());

    private static MovieTimelineTrackDto ToDto(MovieTimelineTrack track) => new(
        track.Id, track.TrackNumber, track.Kind, track.Name, track.IsMuted,
        track.Items.OrderBy(item => item.TimelineInMilliseconds).ThenBy(item => item.Sequence).Select(ToDto).ToArray());

    private static MovieTimelineItemDto ToDto(MovieTimelineItem item) => new(
        item.Id, item.Sequence, item.Kind, item.SourceTakeId, item.SourceSelectId, item.SourceAssetId, item.TimelineInMilliseconds,
        item.TimelineOutMilliseconds, item.SourceInMilliseconds, item.SourceOutMilliseconds, item.DurationMilliseconds,
        item.Label, item.MetadataJson, item.Kind == MovieTimelineItemKinds.Gap);

    private static void Touch(MovieTimelineRevision revision, DateTime now)
    {
        revision.DurationMilliseconds = CalculateDuration(revision);
        var contentUpdatedAt = NextContentUpdatedAt(revision.UpdatedAt, now);
        revision.UpdatedAt = contentUpdatedAt;
        revision.Timeline.UpdatedAt = contentUpdatedAt;
    }

    private static DateTime NextContentUpdatedAt(DateTime previous, DateTime now)
    {
        // PostgreSQL timestamps have microsecond precision; make the snapshot token advance
        // even when two in-place edits occur within the same stored timestamp quantum.
        var previousTicks = previous.ToUniversalTime().Ticks;
        var storedPrecisionPrevious = new DateTime(previousTicks - previousTicks % 10, DateTimeKind.Utc);
        var utcTicks = now.ToUniversalTime().Ticks;
        var storedPrecisionNow = new DateTime(utcTicks - utcTicks % 10, DateTimeKind.Utc);
        return storedPrecisionNow > storedPrecisionPrevious ? storedPrecisionNow : storedPrecisionPrevious.AddTicks(10);
    }

    private static void EnsureDraft(MovieTimelineRevision revision)
    {
        if (revision.Status != MovieTimelineRevisionStatuses.Draft)
            throw new MovieTimelineValidationException(MovieTimelineErrors.Locked, "Locked or superseded timeline revisions are immutable; create a new revision first.");
    }

    private static void ValidateTrackKind(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !MovieTimelineTrackKinds.Supported.Contains(value.Trim()))
            throw Invalid("Choose Video, Audio, or Captions for the track kind.");
    }

    private static string NormalizeTrackKind(string value) =>
        MovieTimelineTrackKinds.Supported.First(item => item.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string NormalizeItemKind(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !MovieTimelineItemKinds.Supported.Contains(value.Trim()))
            throw Invalid("Choose VisualTake, AudioAsset, CaptionAsset, or Gap for the item kind.");
        return MovieTimelineItemKinds.Supported.First(item => item.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static void ValidateKindForTrack(string itemKind, string trackKind)
    {
        if (itemKind == MovieTimelineItemKinds.Gap) return;
        var valid = (itemKind == MovieTimelineItemKinds.VisualTake && trackKind == MovieTimelineTrackKinds.Video)
            || (itemKind == MovieTimelineItemKinds.AudioAsset && trackKind == MovieTimelineTrackKinds.Audio)
            || (itemKind == MovieTimelineItemKinds.CaptionAsset && trackKind == MovieTimelineTrackKinds.Captions);
        if (!valid) throw Invalid("The item kind does not match the track kind.");
    }

    private static void ValidateBounded(string? value, int maximum, string field)
    {
        if (value is not null && value.Trim().Length > maximum) throw Invalid($"{field} must be {maximum} characters or fewer.");
    }

    private static void ValidateMetadata(string? json)
    {
        if (json is null) return;
        if (json.Length > 20_000) throw Invalid("Timeline item metadata must be 20,000 characters or fewer.");
        try { using var _ = JsonDocument.Parse(json); }
        catch (JsonException) { throw Invalid("Timeline item metadata must be valid JSON."); }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static MovieTimelineValidationException Invalid(string message) => new(MovieTimelineErrors.Invalid, message);
    private static MovieTimelineValidationException SourceInvalid(string message) => new(MovieTimelineErrors.SourceInvalid, message);
}
