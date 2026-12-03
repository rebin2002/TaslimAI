using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieFinalMasteringTests
{
    private const string ActiveMasterIndexMigration = "20261130081500_EnforceMovieFinalMasterActiveRequest";

    private const string FutureIndexSql = """
        CREATE UNIQUE INDEX IF NOT EXISTS "UX_MovieFinalMasters_ActiveTakeProfile" ON "MovieFinalMasters" ("SourceTakeId", "TargetProfile")
        WHERE "SupersededByMasterId" IS NULL
        """;

    [Fact]
    public async Task Approved_selected_1080p_take_creates_awaiting_master_without_fake_4k_success_or_provider_job()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var (userId, movieId, shotId, workspaceId) = await SeedAsync(db);
        var sourceAssetId = Guid.NewGuid();
        db.Assets.Add(new Asset
        {
            Id = sourceAssetId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            Name = "Source clip",
            AssetType = AssetTypes.Video,
            MetadataJson = "{\"width\":1920,\"height\":1080}",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var movies = new MovieV2Service(db, new WorkspaceAccessService(db));
        var take = await movies.AddTakeAsync(userId, shotId, new MovieV2TakeRequest { AssetId = sourceAssetId }, CancellationToken.None);
        await movies.ApproveTakeAsync(userId, take!.Id, new MovieV2ApprovalRequest { Decision = MovieApprovalDecisions.Approved }, CancellationToken.None);
        await movies.SelectTakeAsync(userId, take.Id, false, CancellationToken.None);
        var mastering = CreateService(db);

        var result = await mastering.RequestAsync(userId, take.Id, new MovieFinalMasteringRequest(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(movieId, result!.MovieProjectId);
        Assert.Equal(MovieFinalMasteringProfiles.Uhd4K, result.TargetProfile);
        Assert.Equal(1920, result.SourceWidth);
        Assert.Equal(1080, result.SourceHeight);
        Assert.Equal(MovieFinalMasteringProfiles.Uhd4KWidth, result.TargetWidth);
        Assert.Equal(MovieFinalMasteringProfiles.Uhd4KHeight, result.TargetHeight);
        Assert.Equal(MovieFinalMasteringStates.AwaitingProvider, result.State);
        Assert.Equal(MovieFinalMasteringQcStatuses.NotRun, result.QcStatus);
        Assert.Null(result.OutputAssetId);
        Assert.Null(result.GenerationJobId);
        Assert.Contains("no provider execution", result.StateReason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("movie_take", result.ProvenanceJson, StringComparison.Ordinal);
        Assert.Empty(await db.GenerationJobs.ToListAsync());
    }

    [Fact]
    public async Task Missing_source_dimensions_is_blocked_and_never_claims_completed_or_qc_passed()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var (userId, _, shotId, workspaceId) = await SeedAsync(db);
        var sourceAssetId = Guid.NewGuid();
        db.Assets.Add(new Asset
        {
            Id = sourceAssetId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            Name = "Metadata-free source",
            AssetType = AssetTypes.Video,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var movies = new MovieV2Service(db, new WorkspaceAccessService(db));
        var take = await movies.AddTakeAsync(userId, shotId, new MovieV2TakeRequest { AssetId = sourceAssetId }, CancellationToken.None);
        await movies.ApproveTakeAsync(userId, take!.Id, new MovieV2ApprovalRequest { Decision = MovieApprovalDecisions.Approved }, CancellationToken.None);
        await movies.SelectTakeAsync(userId, take.Id, false, CancellationToken.None);

        var result = await CreateService(db).RequestAsync(userId, take.Id, new MovieFinalMasteringRequest(), CancellationToken.None);

        Assert.Equal(MovieFinalMasteringStates.Blocked, result!.State);
        Assert.Contains("dimensions", result.StateReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MovieFinalMasteringQcStatuses.NotRun, result.QcStatus);
        Assert.Null(result.OutputAssetId);
        Assert.Null(result.CompletedAt);
    }

    [Fact]
    public async Task Unapproved_or_unselected_take_cannot_enter_final_mastering()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var (userId, _, shotId, _) = await SeedAsync(db);
        var take = await new MovieV2Service(db, new WorkspaceAccessService(db)).AddTakeAsync(userId, shotId, new MovieV2TakeRequest(), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<MovieFinalMasteringValidationException>(() =>
            CreateService(db).RequestAsync(userId, take!.Id, new MovieFinalMasteringRequest(), CancellationToken.None));

        Assert.Equal("MASTERING_SOURCE_NOT_APPROVED_OR_SELECTED", exception.Code);
        Assert.Empty(await db.MovieFinalMasters.ToListAsync());
    }

    [Fact]
    public async Task Replacement_marks_previous_master_superseded_and_request_is_idempotent_without_replacement()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var (userId, _, shotId, workspaceId) = await SeedAsync(db);
        var sourceAssetId = Guid.NewGuid();
        db.Assets.Add(new Asset
        {
            Id = sourceAssetId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            Name = "Source clip",
            AssetType = AssetTypes.Video,
            MetadataJson = "{\"resolution\":\"1920x1080\"}",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var movies = new MovieV2Service(db, new WorkspaceAccessService(db));
        var take = await movies.AddTakeAsync(userId, shotId, new MovieV2TakeRequest { AssetId = sourceAssetId }, CancellationToken.None);
        await movies.ApproveTakeAsync(userId, take!.Id, new MovieV2ApprovalRequest { Decision = MovieApprovalDecisions.Approved }, CancellationToken.None);
        await movies.SelectTakeAsync(userId, take.Id, false, CancellationToken.None);
        var mastering = CreateService(db);
        var first = await mastering.RequestAsync(userId, take.Id, new MovieFinalMasteringRequest(), CancellationToken.None);
        var same = await mastering.RequestAsync(userId, take.Id, new MovieFinalMasteringRequest(), CancellationToken.None);
        var replacement = await mastering.RequestAsync(userId, take.Id, new MovieFinalMasteringRequest { SupersedesMasterId = first!.Id }, CancellationToken.None);

        var old = await db.MovieFinalMasters.SingleAsync(item => item.Id == first.Id);
        Assert.Equal(first.Id, same!.Id);
        Assert.NotEqual(first.Id, replacement!.Id);
        Assert.Equal(MovieFinalMasteringStates.Superseded, old.State);
        Assert.Equal(replacement.Id, old.SupersededByMasterId);
        Assert.Equal(first.Id, replacement.SupersedesMasterId);
        Assert.Equal(MovieFinalMasteringStates.AwaitingProvider, replacement.State);
        Assert.Equal(replacement.Id, (await mastering.GetForShotAsync(userId, shotId, CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task Active_master_uniqueness_race_replays_the_canonical_winner()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync(FutureIndexSql);
        await VerifyActiveMasterRaceAsync(options);
        var active = await db.MovieFinalMasters.AsNoTracking().SingleAsync(item => item.SupersededByMasterId == null);
        await VerifySupersessionConflictsAsync(options, active);
    }

    [DisposablePostgresFact]
    public Task Postgres_concurrent_first_requests_return_one_master_on_the_deployed_schema() =>
        OnMigratedPostgresAsync(async options =>
        {
            await using var seed = new TaslimDbContext(options);
            var (userId, takeId) = await SeedReadyTakeAsync(seed, historicalSchema: true);
            var futureIndexCount = await seed.Database.SqlQueryRaw<int>("""
                SELECT count(*)::integer AS "Value" FROM pg_indexes
                WHERE schemaname = current_schema() AND indexname = 'UX_MovieFinalMasters_ActiveTakeProfile'
                """).SingleAsync();
            Assert.Equal(0, futureIndexCount);
            var rendezvous = new TwoTakeLocksAtOnceInterceptor();
            var writerOptions = new DbContextOptionsBuilder<TaslimDbContext>(options).AddInterceptors(rendezvous).Options;
            await using var first = new TaslimDbContext(writerOptions);
            await using var second = new TaslimDbContext(writerOptions);
            var requests = new[] { first, second }.Select(context =>
                CreateService(context).RequestAsync(userId, takeId, new MovieFinalMasteringRequest(), CancellationToken.None));
            var winners = await Task.WhenAll(requests);
            var master = Assert.Single(await seed.MovieFinalMasters.AsNoTracking().ToListAsync());
            Assert.All(winners, winner => Assert.Equal(master.Id, winner!.Id));
            Assert.Empty(await seed.GenerationJobs.ToListAsync());
        });

    [DisposablePostgresFact]
    public Task Postgres_future_index_replays_real_conflicts_and_preserves_supersession_history() =>
        OnMigratedPostgresAsync(async options =>
        {
            await using var db = new TaslimDbContext(options);
            await db.Database.ExecuteSqlRawAsync(FutureIndexSql);
            await VerifyActiveMasterRaceAsync(options, historicalSchema: true);
            var active = await db.MovieFinalMasters.AsNoTracking().SingleAsync(item => item.SupersededByMasterId == null);
            await VerifySupersessionConflictsAsync(options, active, historicalSchema: true);
        });

    [DisposablePostgresFact]
    public Task Postgres_upgrade_refuses_existing_duplicate_active_masters_without_changing_history() =>
        OnMigratedPostgresAsync(async options =>
        {
            await using var db = new TaslimDbContext(options);
            var (userId, takeId) = await SeedReadyTakeAsync(db, historicalSchema: true);
            var service = CreateService(db);
            var first = await service.RequestAsync(userId, takeId, new MovieFinalMasteringRequest(), CancellationToken.None);
            var successor = await service.RequestAsync(userId, takeId,
                new MovieFinalMasteringRequest { SupersedesMasterId = first!.Id }, CancellationToken.None);
            await db.MovieFinalMasters.Where(item => item.Id == first.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SupersededByMasterId, (Guid?)null));

            const string indexMigration = ActiveMasterIndexMigration;
            var migrator = db.GetService<IMigrator>();
            var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(indexMigration));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
            Assert.DoesNotContain(indexMigration, await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(2, await db.MovieFinalMasters.CountAsync(item => item.SupersededByMasterId == null));

            await db.MovieFinalMasters.Where(item => item.Id == first.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SupersededByMasterId, successor!.Id));
            await migrator.MigrateAsync(indexMigration);
            await migrator.MigrateAsync(indexMigration);
            Assert.Contains(indexMigration, await db.Database.GetAppliedMigrationsAsync());
            var active = await db.MovieFinalMasters.AsNoTracking().SingleAsync(item => item.SupersededByMasterId == null);
            Assert.Equal(successor!.Id, active.Id);
            await migrator.MigrateAsync("20261127200658_RecordProviderFinalizationOutcome");
            Assert.Equal(2, await db.MovieFinalMasters.CountAsync());
            Assert.DoesNotContain(indexMigration, await db.Database.GetAppliedMigrationsAsync());
        });

    private static async Task OnMigratedPostgresAsync(Func<DbContextOptions<TaslimDbContext>, Task> verify)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!);
        var schema = $"mastering_race_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA \"{schema}\"";
        await command.ExecuteNonQueryAsync();
        try
        {
            connection.SearchPath = schema;
            connection.Pooling = false;
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(connection.ConnectionString, provider => provider.MigrationsHistoryTable("__EFMigrationsHistory", schema))
                .Options;
            await using var db = new TaslimDbContext(options);
            // Rehearse the current migration chain first so the EF model and schema
            // include unrelated later additions such as MovieClips.IdempotencyKey.
            // Then remove only the active-master index and its history row, keeping
            // the pre-index state these compatibility tests exercise.
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS \"UX_MovieFinalMasters_ActiveTakeProfile\"");
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = {ActiveMasterIndexMigration}");
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Contains("20261202222038_AddMovieClipIdempotencyClaim", await db.Database.GetAppliedMigrationsAsync());
            Assert.DoesNotContain(ActiveMasterIndexMigration, await db.Database.GetAppliedMigrationsAsync());
            await verify(options);
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA \"{schema}\" CASCADE";
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class TwoTakeLocksAtOnceInterceptor : DbCommandInterceptor
    {
        private readonly TaskCompletionSource bothLockRequests = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int requests;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FOR NO KEY UPDATE", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref requests) == 2) bothLockRequests.TrySetResult();
                await bothLockRequests.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return result;
        }
    }

    private static async Task<(Guid UserId, Guid TakeId)> SeedReadyTakeAsync(TaslimDbContext db, bool historicalSchema = false)
    {
        var (userId, _, shotId, workspaceId) = await SeedAsync(db);
        var sourceAssetId = Guid.NewGuid();
        db.Assets.Add(new Asset
        {
            Id = sourceAssetId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            Name = "Race source",
            AssetType = AssetTypes.Video,
            MetadataJson = "{\"width\":1920,\"height\":1080}",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var take = await new MovieV2Service(db, new WorkspaceAccessService(db))
            .AddTakeAsync(userId, shotId, new MovieV2TakeRequest { AssetId = sourceAssetId }, CancellationToken.None);
        if (historicalSchema)
            await SeedApprovedTakeStateAsync(db, userId, take!.Id);
        else
            await new MovieV2Service(db, new WorkspaceAccessService(db))
                .ApproveTakeAsync(userId, take!.Id, new MovieV2ApprovalRequest { Decision = MovieApprovalDecisions.Approved }, CancellationToken.None);
        await new MovieV2Service(db, new WorkspaceAccessService(db))
            .SelectTakeAsync(userId, take!.Id, false, CancellationToken.None);
        return (userId, take.Id);
    }

    private static async Task SeedApprovedTakeStateAsync(TaslimDbContext db, Guid userId, Guid takeId)
    {
        var take = await db.MovieTakes.SingleAsync(item => item.Id == takeId);
        var approvedAt = DateTime.UtcNow;
        take.Status = MovieTakeStatuses.Approved;
        take.StatusChangedAt = approvedAt;
        take.StatusChangedByUserId = userId;
        take.UpdatedAt = approvedAt;
        db.MovieTakeApprovals.Add(new MovieTakeApproval
        {
            Id = Guid.NewGuid(),
            MovieTakeId = take.Id,
            UserId = userId,
            Decision = MovieApprovalDecisions.Approved,
            CreatedAt = approvedAt,
        });
        await db.SaveChangesAsync();
    }

    private static async Task VerifyActiveMasterRaceAsync(DbContextOptions<TaslimDbContext> options, bool historicalSchema = false)
    {
        await using var seedDb = new TaslimDbContext(options);
        var (userId, takeId) = await SeedReadyTakeAsync(seedDb, historicalSchema);
        var interceptor = new CanonicalWinnerOnSaveInterceptor(options);
        var racedOptions = new DbContextOptionsBuilder<TaslimDbContext>(options).AddInterceptors(interceptor).Options;
        await using var racedDb = new TaslimDbContext(racedOptions);

        var result = await CreateService(racedDb).RequestAsync(userId, takeId, new MovieFinalMasteringRequest(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(interceptor.WinnerId, result!.Id);
        Assert.Single(await racedDb.MovieFinalMasters.AsNoTracking().Where(item => item.SourceTakeId == takeId && item.SupersededByMasterId == null).ToListAsync());
        var replacement = await CreateService(racedDb).RequestAsync(userId, takeId,
            new MovieFinalMasteringRequest { SupersedesMasterId = result.Id }, CancellationToken.None);
        Assert.NotEqual(result.Id, replacement!.Id);
        Assert.Equal(result.Id, replacement.SupersedesMasterId);
        var history = await racedDb.MovieFinalMasters.AsNoTracking().Where(item => item.SourceTakeId == takeId).ToListAsync();
        Assert.Equal(2, history.Count);
        Assert.Equal(replacement.Id, history.Single(item => item.Id == result.Id).SupersededByMasterId);
        Assert.Equal(replacement.Id, history.Single(item => item.SupersededByMasterId == null).Id);
    }

    private static async Task VerifySupersessionConflictsAsync(
        DbContextOptions<TaslimDbContext> options, MovieFinalMaster active, bool historicalSchema = false)
    {
        await using var stale = new TaslimDbContext(options);
        var predecessor = await stale.MovieFinalMasters.SingleAsync(item => item.Id == active.Id);
        await using var writer = new TaslimDbContext(options);
        var service = CreateService(writer);
        var request = new MovieFinalMasteringRequest { SupersedesMasterId = active.Id };
        var winner = await service.RequestAsync(active.RequestedByUserId, active.SourceTakeId, request, CancellationToken.None);
        Assert.NotNull(winner);

        // This request already observed the predecessor as active before the other
        // writer committed. Its conditional UPDATE must fail inside the transaction.
        var conflict = await Assert.ThrowsAsync<MovieFinalMasteringValidationException>(() =>
            CreateService(stale).RequestAsync(active.RequestedByUserId, active.SourceTakeId, request, CancellationToken.None));
        Assert.Equal("MASTERING_SUPERSESSION_INVALID", conflict.Code);
        Assert.Equal(winner!.Id, predecessor.SupersededByMasterId);

        var movies = new MovieV2Service(writer, new WorkspaceAccessService(writer));
        var otherTake = await movies.AddTakeAsync(active.RequestedByUserId, active.MovieShotId,
            new MovieV2TakeRequest { AssetId = active.SourceAssetId }, CancellationToken.None);
        if (historicalSchema)
            await SeedApprovedTakeStateAsync(writer, active.RequestedByUserId, otherTake!.Id);
        else
            await movies.ApproveTakeAsync(active.RequestedByUserId, otherTake!.Id,
                new MovieV2ApprovalRequest { Decision = MovieApprovalDecisions.Approved }, CancellationToken.None);
        await movies.SelectTakeAsync(active.RequestedByUserId, otherTake!.Id, false, CancellationToken.None);
        var occupied = await service.RequestAsync(active.RequestedByUserId, otherTake.Id, new MovieFinalMasteringRequest(), CancellationToken.None);
        Assert.NotNull(occupied);

        // A different take in this shot already owns the target key. Reject the
        // requested replacement without retiring the original master.
        var rejected = await Assert.ThrowsAsync<MovieFinalMasteringValidationException>(() =>
            service.RequestAsync(active.RequestedByUserId, otherTake.Id,
                new MovieFinalMasteringRequest { SupersedesMasterId = winner.Id }, CancellationToken.None));
        Assert.Equal("MASTERING_SUPERSESSION_INVALID", rejected.Code);
        var masters = await writer.MovieFinalMasters.AsNoTracking().ToListAsync();
        Assert.Equal(4, masters.Count);
        Assert.Equal(winner.Id, masters.Single(item => item.SourceTakeId == active.SourceTakeId && item.SupersededByMasterId == null).Id);
        Assert.Equal(occupied!.Id, masters.Single(item => item.SourceTakeId == otherTake.Id && item.SupersededByMasterId == null).Id);
    }

    private static MovieFinalMasteringService CreateService(TaslimDbContext db) =>
        new(db, new MovieCollaborationAccess(db, new WorkspaceAccessService(db)));

    private static TaslimDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);

    private sealed class CanonicalWinnerOnSaveInterceptor(DbContextOptions<TaslimDbContext> options) : SaveChangesInterceptor
    {
        private int triggered;
        public Guid WinnerId { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref triggered, 1) == 0)
            {
                var pending = eventData.Context!.ChangeTracker.Entries<MovieFinalMaster>().Single().Entity;
                WinnerId = Guid.NewGuid();
                await using var winnerDb = new TaslimDbContext(options);
                winnerDb.MovieFinalMasters.Add(new MovieFinalMaster
                {
                    Id = WinnerId,
                    MovieProjectId = pending.MovieProjectId,
                    MovieShotId = pending.MovieShotId,
                    SourceTakeId = pending.SourceTakeId,
                    SourceMovieClipId = pending.SourceMovieClipId,
                    SourceAssetId = pending.SourceAssetId,
                    TargetProfile = pending.TargetProfile,
                    SourceWidth = pending.SourceWidth,
                    SourceHeight = pending.SourceHeight,
                    TargetWidth = pending.TargetWidth,
                    TargetHeight = pending.TargetHeight,
                    State = pending.State,
                    StateReason = pending.StateReason,
                    QcStatus = pending.QcStatus,
                    QcResultJson = pending.QcResultJson,
                    ProvenanceJson = pending.ProvenanceJson,
                    RequestedByUserId = pending.RequestedByUserId,
                    RequestedAt = pending.RequestedAt,
                    UpdatedAt = pending.UpdatedAt,
                });
                await winnerDb.SaveChangesAsync(cancellationToken);
                // Let the loser's actual INSERT reach the database and exercise its unique index.
            }

            return result;
        }
    }

    private static async Task<(Guid UserId, Guid MovieId, Guid ShotId, Guid WorkspaceId)> SeedAsync(TaslimDbContext db)
    {
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var sceneId = Guid.NewGuid();
        var shotId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        db.Database.EnsureCreated();
        db.Users.Add(new ApplicationUser { Id = userId, UserName = "master-owner", NormalizedUserName = "MASTER-OWNER", DisplayName = "Master Owner", CreatedAt = now, UpdatedAt = now });
        db.Workspaces.Add(new Workspace { Id = workspaceId, Name = "Master Workspace", Slug = $"master-{Guid.NewGuid():N}", Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Owner });
        db.MovieProjects.Add(new MovieProject { Id = movieId, WorkspaceId = workspaceId, CreatedByUserId = userId, Title = "Mastering Test", Description = "A movie.", DurationSeconds = 30, CreatedAt = now, UpdatedAt = now, Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now } });
        db.MovieTeamMembers.Add(new MovieTeamMember { Id = Guid.NewGuid(), MovieProjectId = movieId, UserId = userId, Role = MovieTeamRoles.Producer, IsProjectOwner = true, CreatedAt = now, UpdatedAt = now });
        db.MovieScenes.Add(new MovieScene { Id = sceneId, MovieProjectId = movieId, Sequence = 1, Title = "Scene", Summary = "Existing scene.", CreatedAt = now, UpdatedAt = now });
        db.MovieShots.Add(new MovieShot { Id = shotId, MovieSceneId = sceneId, Sequence = 1, Description = "Wide shot.", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return (userId, movieId, shotId, workspaceId);
    }
}
