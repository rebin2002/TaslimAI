using Microsoft.EntityFrameworkCore;
using Npgsql;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieTimelineSnapshotPostgresTests : IAsyncLifetime
{
    private readonly string schema = $"timeline_snapshot_{Guid.NewGuid():N}";
    private string? testConnectionString;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        if (!IsDisposablePostgres(connectionString)) return;
        testConnectionString = connectionString;
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var create = admin.CreateCommand();
        create.CommandText = $"CREATE SCHEMA \"{schema}\"";
        await create.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (testConnectionString is null) return;
        await using var admin = new NpgsqlConnection(testConnectionString);
        await admin.OpenAsync();
        await using var drop = admin.CreateCommand();
        drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
        await drop.ExecuteNonQueryAsync();
    }

    [DisposablePostgresFact]
    public async Task CreateRevision_rejects_a_stale_full_snapshot_after_an_in_place_track_edit()
    {
        var connection = GetTestConnectionString();
        TimelineFixture fixture;
        MovieTimelineRevisionDto snapshot;
        await using (var seedDb = CreateDb(connection))
        {
            fixture = await SeedAsync(seedDb);
            var service = CreateService(seedDb);
            snapshot = (await service.CreateRevisionAsync(fixture.UserId, fixture.MovieId, new MovieTimelineRevisionRequest
            {
                Tracks = [new MovieTimelineTrackRequest { Kind = MovieTimelineTrackKinds.Video, Name = "Picture" }],
            }, CancellationToken.None))!;
            Assert.Equal(0L, snapshot.UpdatedAt.Ticks % 10L);
            var persistedUpdatedAt = await seedDb.MovieTimelineRevisions.AsNoTracking()
                .Where(item => item.Id == snapshot.Id).Select(item => item.UpdatedAt).SingleAsync();
            Assert.Equal(persistedUpdatedAt, snapshot.UpdatedAt);
        }

        Guid addedTrackId;
        await using (var editDb = CreateDb(connection))
        {
            var service = CreateService(editDb);
            var addedTrack = await service.AddTrackAsync(fixture.UserId, snapshot.Id,
                new MovieTimelineTrackRequest { Kind = MovieTimelineTrackKinds.Video, Name = "In-place addition" }, CancellationToken.None);
            Assert.NotNull(addedTrack);
            addedTrackId = addedTrack!.Id;
            var editedRevision = await editDb.MovieTimelineRevisions.AsNoTracking().SingleAsync(item => item.Id == snapshot.Id);
            Assert.True(editedRevision.UpdatedAt > snapshot.UpdatedAt);
            Assert.Equal(0L, editedRevision.UpdatedAt.Ticks % 10L);
        }

        await AssertStaleSnapshotAsync(connection, fixture, snapshot, includeTimestamp: true);
        await AssertStaleSnapshotAsync(connection, fixture, snapshot, includeTimestamp: false);

        await using var verifyDb = CreateDb(connection);
        var timeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
        var current = await CreateService(verifyDb).GetAsync(fixture.UserId, fixture.MovieId, CancellationToken.None);
        Assert.Equal(snapshot.Id, timeline.CurrentRevisionId);
        Assert.Equal(1, timeline.CurrentRevisionNumber);
        Assert.Equal(1, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == timeline.Id));
        Assert.Contains(current!.CurrentRevision!.Tracks, item => item.Id == addedTrackId && item.Name == "In-place addition");
        Assert.Equal(2, current.CurrentRevision.Tracks.Count);
    }

    [DisposablePostgresFact]
    public async Task CreateRevision_rejects_a_stale_full_snapshot_after_an_in_place_item_edit()
    {
        var connection = GetTestConnectionString();
        TimelineFixture fixture;
        MovieTimelineRevisionDto snapshot;
        await using (var seedDb = CreateDb(connection))
        {
            fixture = await SeedAsync(seedDb);
            var service = CreateService(seedDb);
            snapshot = (await service.CreateRevisionAsync(fixture.UserId, fixture.MovieId, new MovieTimelineRevisionRequest
            {
                Tracks =
                [
                    new MovieTimelineTrackRequest
                    {
                        Kind = MovieTimelineTrackKinds.Video,
                        Name = "Picture",
                        Items = [new MovieTimelineItemRequest { Kind = MovieTimelineItemKinds.Gap, TimelineInMilliseconds = 0, TimelineOutMilliseconds = 1_000, Label = "Original gap" }],
                    },
                ],
            }, CancellationToken.None))!;
            Assert.Equal(0L, snapshot.UpdatedAt.Ticks % 10L);
        }

        Guid addedItemId;
        await using (var editDb = CreateDb(connection))
        {
            var service = CreateService(editDb);
            var addedItem = await service.AddItemAsync(fixture.UserId, snapshot.Tracks.Single().Id,
                new MovieTimelineItemRequest { Kind = MovieTimelineItemKinds.Gap, TimelineInMilliseconds = 1_000, TimelineOutMilliseconds = 2_000, Label = "In-place addition" },
                CancellationToken.None);
            Assert.NotNull(addedItem);
            addedItemId = addedItem!.Id;
            var editedRevision = await editDb.MovieTimelineRevisions.AsNoTracking().SingleAsync(item => item.Id == snapshot.Id);
            Assert.True(editedRevision.UpdatedAt > snapshot.UpdatedAt);
            Assert.Equal(0L, editedRevision.UpdatedAt.Ticks % 10L);
        }

        await AssertStaleSnapshotAsync(connection, fixture, snapshot, includeTimestamp: true);
        await AssertStaleSnapshotAsync(connection, fixture, snapshot, includeTimestamp: false);

        await using var verifyDb = CreateDb(connection);
        var timeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
        var current = await CreateService(verifyDb).GetAsync(fixture.UserId, fixture.MovieId, CancellationToken.None);
        Assert.Equal(snapshot.Id, timeline.CurrentRevisionId);
        Assert.Equal(1, timeline.CurrentRevisionNumber);
        Assert.Equal(1, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == timeline.Id));
        var currentTrack = Assert.Single(current!.CurrentRevision!.Tracks);
        Assert.Contains(currentTrack.Items, item => item.Id == addedItemId && item.Label == "In-place addition");
        Assert.Equal(2, currentTrack.Items.Count);
    }

    [DisposablePostgresFact]
    public async Task CreateRevision_accepts_a_fresh_timestamped_snapshot_after_an_in_place_edit()
    {
        var connection = GetTestConnectionString();
        TimelineFixture fixture;
        MovieTimelineRevisionDto original;
        await using (var seedDb = CreateDb(connection))
        {
            fixture = await SeedAsync(seedDb);
            original = (await CreateService(seedDb).CreateRevisionAsync(fixture.UserId, fixture.MovieId, new MovieTimelineRevisionRequest
            {
                Tracks = [new MovieTimelineTrackRequest { Kind = MovieTimelineTrackKinds.Video, Name = "Picture" }],
            }, CancellationToken.None))!;
        }

        await using var db = CreateDb(connection);
        var service = CreateService(db);
        await service.AddTrackAsync(fixture.UserId, original.Id,
            new MovieTimelineTrackRequest { Kind = MovieTimelineTrackKinds.Video, Name = "In-place addition" }, CancellationToken.None);
        var current = (await service.GetAsync(fixture.UserId, fixture.MovieId, CancellationToken.None))!.CurrentRevision!;
        Assert.True(current.UpdatedAt > original.UpdatedAt);
        Assert.Equal(0L, current.UpdatedAt.Ticks % 10L);

        var published = await service.CreateRevisionAsync(fixture.UserId, fixture.MovieId, FullSnapshot(current), CancellationToken.None);
        Assert.NotNull(published);
        Assert.Equal(2, published!.RevisionNumber);
        Assert.Equal(2, published.Tracks.Count);
        Assert.Contains(published.Tracks, item => item.Name == "In-place addition");
        var persistedTimeline = await db.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
        Assert.Equal(published.Id, persistedTimeline.CurrentRevisionId);
    }

    [DisposablePostgresFact]
    public async Task CreateRevision_accepts_a_tokenless_legacy_snapshot_that_contains_current_in_place_content()
    {
        var connection = GetTestConnectionString();
        TimelineFixture fixture;
        MovieTimelineRevisionDto original;
        await using (var seedDb = CreateDb(connection))
        {
            fixture = await SeedAsync(seedDb);
            original = (await CreateService(seedDb).CreateRevisionAsync(fixture.UserId, fixture.MovieId, new MovieTimelineRevisionRequest
            {
                Tracks = [new MovieTimelineTrackRequest { Kind = MovieTimelineTrackKinds.Video, Name = "Picture" }],
            }, CancellationToken.None))!;
        }

        await using var db = CreateDb(connection);
        var service = CreateService(db);
        var addedTrack = await service.AddTrackAsync(fixture.UserId, original.Id,
            new MovieTimelineTrackRequest { Kind = MovieTimelineTrackKinds.Video, Name = "In-place addition" }, CancellationToken.None);
        Assert.NotNull(addedTrack);
        var afterTrackEdit = await db.MovieTimelineRevisions.AsNoTracking().SingleAsync(item => item.Id == original.Id);
        Assert.True(afterTrackEdit.UpdatedAt > original.UpdatedAt);
        Assert.Equal(0L, afterTrackEdit.UpdatedAt.Ticks % 10L);
        await service.AddItemAsync(fixture.UserId, addedTrack!.Id,
            new MovieTimelineItemRequest { Kind = MovieTimelineItemKinds.Gap, TimelineInMilliseconds = 0, TimelineOutMilliseconds = 1_000, Label = "Second in-place edit" },
            CancellationToken.None);
        var afterItemEdit = await db.MovieTimelineRevisions.AsNoTracking().SingleAsync(item => item.Id == original.Id);
        Assert.True(afterItemEdit.UpdatedAt > afterTrackEdit.UpdatedAt);
        Assert.Equal(0L, afterItemEdit.UpdatedAt.Ticks % 10L);
        var current = (await service.GetAsync(fixture.UserId, fixture.MovieId, CancellationToken.None))!.CurrentRevision!;
        var legacyRequest = FullSnapshot(current);
        legacyRequest.ExpectedBaseRevisionUpdatedAt = null;

        var published = await service.CreateRevisionAsync(fixture.UserId, fixture.MovieId, legacyRequest, CancellationToken.None);
        Assert.NotNull(published);
        Assert.Equal(2, published!.RevisionNumber);
        Assert.Equal(2, published.Tracks.Count);
        Assert.Contains(published.Tracks, item => item.Name == "In-place addition");
        Assert.Contains(published.Tracks.Single(item => item.Name == "In-place addition").Items, item => item.Label == "Second in-place edit");
    }

    private async Task AssertStaleSnapshotAsync(string connection, TimelineFixture fixture, MovieTimelineRevisionDto snapshot, bool includeTimestamp)
    {
        await using var staleDb = CreateDb(connection);
        var request = FullSnapshot(snapshot);
        if (!includeTimestamp) request.ExpectedBaseRevisionUpdatedAt = null;
        var stale = await Assert.ThrowsAsync<MovieTimelineValidationException>(() =>
            CreateService(staleDb).CreateRevisionAsync(fixture.UserId, fixture.MovieId, request, CancellationToken.None));
        Assert.Equal(MovieTimelineErrors.Stale, stale.Code);
        Assert.Contains("Reload the timeline before editing", stale.Message);
    }

    private string GetTestConnectionString() => testConnectionString
        ?? throw new InvalidOperationException("The disposable taslim_tests PostgreSQL service is required for this test.");

    private static bool IsDisposablePostgres(string? connectionString)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(connectionString)) return false;
        try
        {
            return string.Equals(new NpgsqlConnectionStringBuilder(connectionString).Database, "taslim_tests", StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private TaslimDbContext CreateDb(string connectionString) => new(new DbContextOptionsBuilder<TaslimDbContext>()
        .UseNpgsql(new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString).Options);

    private static MovieTimelineService CreateService(TaslimDbContext db) =>
        new(db, new MovieCollaborationAccess(db, new WorkspaceAccessService(db)));

    private static async Task<TimelineFixture> SeedAsync(TaslimDbContext db)
    {
        db.Database.EnsureCreated();
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        db.Users.Add(new ApplicationUser
        {
            Id = userId, UserName = "timeline-snapshot-owner", NormalizedUserName = "TIMELINE-SNAPSHOT-OWNER",
            DisplayName = "Timeline Snapshot Owner", CreatedAt = now, UpdatedAt = now,
        });
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId, Name = "Timeline Snapshot Workspace", Slug = $"timeline-snapshot-{Guid.NewGuid():N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        });
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Owner, JoinedAt = now,
        });
        db.MovieProjects.Add(new MovieProject
        {
            Id = movieId, WorkspaceId = workspaceId, CreatedByUserId = userId, Title = "Timeline Snapshot Movie",
            Description = "A PostgreSQL full-snapshot race fixture.", DurationSeconds = 30, CreatedAt = now, UpdatedAt = now,
            Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now },
        });
        db.MovieTeamMembers.Add(new MovieTeamMember
        {
            Id = Guid.NewGuid(), MovieProjectId = movieId, UserId = userId, Role = MovieTeamRoles.Producer,
            IsProjectOwner = true, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return new TimelineFixture(userId, movieId);
    }

    private static MovieTimelineRevisionRequest FullSnapshot(MovieTimelineRevisionDto revision) => new()
    {
        BaseRevisionId = revision.Id,
        ExpectedBaseRevisionUpdatedAt = revision.UpdatedAt,
        Label = "Stale full snapshot",
        Tracks = revision.Tracks.Select(track => new MovieTimelineTrackRequest
        {
            Kind = track.Kind,
            Name = track.Name,
            TrackNumber = track.TrackNumber,
            IsMuted = track.IsMuted,
            Items = track.Items.Select(item => new MovieTimelineItemRequest
            {
                Kind = item.Kind,
                SourceTakeId = item.SourceTakeId,
                SourceSelectId = item.SourceSelectId,
                SourceAssetId = item.SourceAssetId,
                TimelineInMilliseconds = item.TimelineInMilliseconds,
                TimelineOutMilliseconds = item.TimelineOutMilliseconds,
                SourceInMilliseconds = item.SourceInMilliseconds,
                SourceOutMilliseconds = item.SourceOutMilliseconds,
                Label = item.Label,
                MetadataJson = item.MetadataJson,
            }).ToArray(),
        }).ToArray(),
    };

    private sealed record TimelineFixture(Guid UserId, Guid MovieId);
}
