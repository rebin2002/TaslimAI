using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Controllers;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieMissingInsertDecisionTests : IAsyncLifetime
{
    // PostgreSQL-backed cases get their own schema, exactly like the other isolated suites in this
    // project, so their EnsureCreated() cannot leave tables in the shared CI database's public
    // schema and make a later suite believe the schema already exists.
    private readonly string schema = $"movie_insert_decision_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            // SQLite-only run: the PostgreSQL case below returns early, so there is nothing to isolate.
            return;
        }

        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var create = admin.CreateCommand();
        create.CommandText = $"CREATE SCHEMA \"{schema}\"";
        await create.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var drop = admin.CreateCommand();
        drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
        await drop.ExecuteNonQueryAsync();
    }

    [Fact]
    public void Fresh_schema_contains_only_the_additive_durable_decision_record()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = CreateDb(connection);
        db.Database.EnsureCreated();

        Assert.NotNull(db.Model.FindEntityType(typeof(MovieMissingInsertDecision)));
        Assert.Contains("MovieMissingInsertDecisions", db.Model.GetEntityTypes().Select(item => item.GetTableName()));
    }

    [Fact]
    public async Task Decision_record_survives_reload_without_copying_movie_hierarchy()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var fixture = await SeedProjectAsync(db);
        var decisionId = Guid.NewGuid();
        db.MovieMissingInsertDecisions.Add(new MovieMissingInsertDecision
        {
            Id = decisionId, MovieProjectId = fixture.MovieId, ProposalId = Guid.NewGuid(), GapId = Guid.NewGuid(),
            TimelineRevisionId = Guid.NewGuid(), TimelineRevisionNumber = 2, TrackId = Guid.NewGuid(),
            TimelineInMilliseconds = 1_000, TimelineOutMilliseconds = 2_000, AnchorShotId = Guid.NewGuid(),
            AnchorTakeId = Guid.NewGuid(), ProductionKitHash = "kit-hash", ContractVersion = MovieMissingInsertPlanner.ContractVersion,
            InsertType = MovieMissingInsertProposalTypes.Detail, DurationMilliseconds = 1_000,
            Description = "Bounded proposal", Purpose = "Review-only insert", ProposalGroundingJson = "{}",
            ContinuityAnchorJson = "{}", ScreenDirectionAnchorJson = "{}", Status = MovieMissingInsertDecisionStatuses.PendingReview,
            CreatedByUserId = fixture.UserId, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var reloaded = await db.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == decisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.PendingReview, reloaded.Status);
        Assert.Equal("kit-hash", reloaded.ProductionKitHash);
        Assert.Equal(MovieMissingInsertPlanner.ContractVersion, reloaded.ContractVersion);
        Assert.Equal(Guid.Empty, reloaded.AppliedTimelineRevisionId ?? Guid.Empty);
    }

    [Fact]
    public async Task Decision_listing_is_workspace_authorized()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var fixture = await SeedProjectAsync(db);
        var unauthorizedUserId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = unauthorizedUserId, UserName = "outsider", NormalizedUserName = "OUTSIDER", DisplayName = "Outsider", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var access = new MovieCollaborationAccess(db, new WorkspaceAccessService(db));
        var service = new MovieMissingInsertDecisionService(db, access, null!, null!, null!);

        Assert.Null(await service.ListAsync(unauthorizedUserId, fixture.MovieId, CancellationToken.None));
    }

    [Fact]
    public async Task Decision_service_denies_an_outsider_at_each_mutation_boundary_without_changing_records()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var fixture = await SeedProjectAsync(db);
        var outsiderId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser
        {
            Id = outsiderId,
            UserName = $"outsider-{outsiderId:N}",
            NormalizedUserName = $"OUTSIDER-{outsiderId:N}".ToUpperInvariant(),
            DisplayName = "Unrelated outsider",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        var pending = NewDecision(MovieMissingInsertDecisionStatuses.PendingReview);
        var approved = NewDecision(MovieMissingInsertDecisionStatuses.Approved);
        db.MovieMissingInsertDecisions.AddRange(pending, approved);
        await db.SaveChangesAsync();

        var access = new MovieCollaborationAccess(db, new WorkspaceAccessService(db));
        var service = new MovieMissingInsertDecisionService(db, access, null!, null!, null!);

        Assert.Null(await service.MaterializeAsync(outsiderId, fixture.MovieId, new MovieMissingInsertMaterializeRequest(), CancellationToken.None));
        Assert.Null(await service.ReviewAsync(outsiderId, pending.Id, new MovieMissingInsertReviewRequest { Decision = MovieMissingInsertDecisionStatuses.Rejected }, CancellationToken.None));
        Assert.Null(await service.ApplyAsync(outsiderId, approved.Id, CancellationToken.None));

        db.ChangeTracker.Clear();
        var persisted = await db.MovieMissingInsertDecisions.AsNoTracking().OrderBy(item => item.Id).ToListAsync();
        Assert.Equal(2, persisted.Count);
        var persistedPending = persisted.Single(item => item.Id == pending.Id);
        Assert.Equal(MovieMissingInsertDecisionStatuses.PendingReview, persistedPending.Status);
        Assert.Null(persistedPending.ReviewedByUserId);
        Assert.Null(persistedPending.ReviewedAt);
        var persistedApproved = persisted.Single(item => item.Id == approved.Id);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, persistedApproved.Status);
        Assert.Null(persistedApproved.AppliedByUserId);
        Assert.Null(persistedApproved.AppliedAt);

        MovieMissingInsertDecision NewDecision(string status)
        {
            var now = DateTime.UtcNow;
            var anchorTakeId = Guid.NewGuid();
            return new MovieMissingInsertDecision
            {
                Id = Guid.NewGuid(),
                MovieProjectId = fixture.MovieId,
                ProposalId = Guid.NewGuid(),
                GapId = Guid.NewGuid(),
                TimelineRevisionId = Guid.NewGuid(),
                TimelineRevisionNumber = 1,
                TrackId = Guid.NewGuid(),
                TimelineInMilliseconds = 0,
                TimelineOutMilliseconds = 1_000,
                AnchorShotId = Guid.NewGuid(),
                AnchorTakeId = anchorTakeId,
                SelectedTakeId = status == MovieMissingInsertDecisionStatuses.Approved ? anchorTakeId : null,
                ProductionKitHash = "unit-test-kit-hash",
                ContractVersion = MovieMissingInsertPlanner.ContractVersion,
                InsertType = MovieMissingInsertProposalTypes.Detail,
                DurationMilliseconds = 1_000,
                Description = "Bounded unit-test proposal",
                Purpose = "Outsider denial regression",
                ProposalGroundingJson = "{}",
                ContinuityAnchorJson = "{}",
                ScreenDirectionAnchorJson = "{}",
                Status = status,
                CreatedByUserId = fixture.UserId,
                CreatedAt = now,
            };
        }
    }

    [Fact]
    public async Task Apply_rejects_a_stale_current_revision_before_any_provider_or_charge_path()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var fixture = await SeedProjectAsync(db);
        var currentRevision = new MovieTimelineRevision
        {
            Id = Guid.NewGuid(), MovieTimelineId = Guid.NewGuid(), RevisionNumber = 2,
            Status = MovieTimelineRevisionStatuses.Draft, CreatedByUserId = fixture.UserId,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var timeline = new MovieTimeline
        {
            Id = currentRevision.MovieTimelineId, MovieProjectId = fixture.MovieId, CurrentRevisionNumber = 2,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            Revisions = [currentRevision],
        };
        db.MovieTimelines.Add(timeline);
        await db.SaveChangesAsync();
        timeline.CurrentRevisionId = currentRevision.Id;
        await db.SaveChangesAsync();
        var decision = new MovieMissingInsertDecision
        {
            Id = Guid.NewGuid(), MovieProjectId = fixture.MovieId, ProposalId = Guid.NewGuid(), GapId = Guid.NewGuid(),
            TimelineRevisionId = Guid.NewGuid(), TimelineRevisionNumber = 1, TrackId = Guid.NewGuid(),
            TimelineInMilliseconds = 0, TimelineOutMilliseconds = 1_000, AnchorShotId = Guid.NewGuid(),
            AnchorTakeId = Guid.NewGuid(), SelectedTakeId = Guid.NewGuid(), ProductionKitHash = "kit-hash",
            ContractVersion = MovieMissingInsertPlanner.ContractVersion, InsertType = MovieMissingInsertProposalTypes.Detail,
            DurationMilliseconds = 1_000, Description = "Bounded", Purpose = "Bounded", ProposalGroundingJson = "{}",
            ContinuityAnchorJson = "{}", ScreenDirectionAnchorJson = "{}", Status = MovieMissingInsertDecisionStatuses.Approved,
            CreatedByUserId = fixture.UserId, CreatedAt = DateTime.UtcNow,
        };
        db.MovieMissingInsertDecisions.Add(decision);
        await db.SaveChangesAsync();
        var access = new MovieCollaborationAccess(db, new WorkspaceAccessService(db));
        var service = new MovieMissingInsertDecisionService(db, access, null!, null!, null!);

        var exception = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() => service.ApplyAsync(fixture.UserId, decision.Id, CancellationToken.None));
        Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", exception.Code);
        Assert.True(exception.IsConflict);
    }

    [Fact]
    public async Task Planner_uses_only_the_current_canonical_revision_when_history_exists()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var fixture = await SeedProjectAsync(db);
        var now = DateTime.UtcNow;
        var timelineId = Guid.NewGuid();
        var historical = new MovieTimelineRevision
        {
            Id = Guid.NewGuid(), MovieTimelineId = timelineId, RevisionNumber = 1, Status = MovieTimelineRevisionStatuses.Superseded,
            CreatedByUserId = fixture.UserId, CreatedAt = now, UpdatedAt = now,
        };
        var current = new MovieTimelineRevision
        {
            Id = Guid.NewGuid(), MovieTimelineId = timelineId, RevisionNumber = 2, Status = MovieTimelineRevisionStatuses.Draft,
            CreatedByUserId = fixture.UserId, CreatedAt = now, UpdatedAt = now,
        };
        var timeline = new MovieTimeline
        {
            Id = timelineId, MovieProjectId = fixture.MovieId, CurrentRevisionNumber = 2, CreatedAt = now, UpdatedAt = now,
            Revisions = [historical, current],
        };
        db.MovieTimelines.Add(timeline);
        await db.SaveChangesAsync();
        timeline.CurrentRevisionId = current.Id;
        await db.SaveChangesAsync();
        var access = new MovieCollaborationAccess(db, new WorkspaceAccessService(db));
        var planner = new MovieMissingInsertPlannerService(db, access, null!);

        var currentPlan = await planner.GetAsync(fixture.UserId, fixture.MovieId, current.Id, CancellationToken.None);
        var implicitCurrentPlan = await planner.GetAsync(fixture.UserId, fixture.MovieId, null, CancellationToken.None);
        Assert.Equal(current.Id, currentPlan!.TimelineRevisionId);
        Assert.Equal(current.Id, implicitCurrentPlan!.TimelineRevisionId);

        var stale = await Assert.ThrowsAsync<MovieMissingInsertPlannerException>(() =>
            planner.GetAsync(fixture.UserId, fixture.MovieId, historical.Id, CancellationToken.None));
        Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", stale.Code);
        Assert.True(stale.IsConflict);
    }

    [DisposablePostgresFact]
    public async Task Selects_planning_rejects_history_without_a_canonical_pointer_and_keeps_history_readable()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(seedDb);
            await seedDb.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MovieTimelines" SET "CurrentRevisionId" = NULL WHERE "MovieProjectId" = {fixture.MovieId}
                """);
        }

        await using var db = CreateApplyDb(connection);
        var access = new MovieCollaborationAccess(db, new WorkspaceAccessService(db));
        var planner = new MovieMissingInsertPlannerService(db, access,
            new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash"));
        var stalePlan = await Assert.ThrowsAsync<MovieMissingInsertPlannerException>(() =>
            planner.GetAsync(fixture.UserId, fixture.MovieId, null, CancellationToken.None));
        Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", stalePlan.Code);
        Assert.True(stalePlan.IsConflict);

        var decisions = new MovieMissingInsertDecisionService(db, access, planner,
            new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash"),
            new MovieTimelineService(db, access));
        var staleMaterialize = await Assert.ThrowsAsync<MovieMissingInsertPlannerException>(() =>
            decisions.MaterializeAsync(fixture.UserId, fixture.MovieId, new MovieMissingInsertMaterializeRequest(), CancellationToken.None));
        Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", staleMaterialize.Code);
        var persistedDecisions = await db.MovieMissingInsertDecisions.AsNoTracking().ToListAsync();
        Assert.Equal(fixture.DecisionId, Assert.Single(persistedDecisions).Id);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, persistedDecisions[0].Status);

        var historical = await new MovieTimelineService(db, access).GetAsync(fixture.UserId, fixture.MovieId, CancellationToken.None);
        Assert.Null(historical!.CurrentRevisionId);
        Assert.Single(historical.Revisions);
    }

    [DisposablePostgresFact]
    public async Task Apply_accepts_a_synthetic_gap_when_its_saved_neighbor_anchors_are_unchanged()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb, withNeighbors: true);

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var result = await service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, result!.Status);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var decision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, decision.Status);
        Assert.NotNull(decision.AppliedTimelineRevisionId);
        Assert.Equal(3, await verifyDb.MovieTimelineItems.CountAsync(item => item.Track.MovieTimelineRevisionId == decision.AppliedTimelineRevisionId));
    }

    [DisposablePostgresFact]
    public async Task Apply_replaces_every_explicit_segment_of_one_merged_gap()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb, segmentedGap: true);

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var applied = await service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, applied!.Status);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var appliedDecision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        var items = await verifyDb.MovieTimelineItems.AsNoTracking()
            .Where(item => item.Track.MovieTimelineRevisionId == appliedDecision.AppliedTimelineRevisionId)
            .ToArrayAsync();
        var inserted = Assert.Single(items);
        Assert.Equal(MovieTimelineItemKinds.VisualTake, inserted.Kind);
        Assert.Equal(fixture.TakeId, inserted.SourceTakeId);
        Assert.DoesNotContain(items, item => item.Kind == MovieTimelineItemKinds.Gap);
    }

    [DisposablePostgresFact]
    public async Task Apply_preserves_the_remainder_of_a_long_gap_and_its_timeline_duration()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb, gapDurationMilliseconds: 20_000, proposalDurationMilliseconds: 12_000);

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var applied = await service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, applied!.Status);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var decision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        var revision = await verifyDb.MovieTimelineRevisions.AsNoTracking().SingleAsync(item => item.Id == decision.AppliedTimelineRevisionId);
        var items = await verifyDb.MovieTimelineItems.AsNoTracking()
            .Where(item => item.Track.MovieTimelineRevisionId == revision.Id)
            .OrderBy(item => item.TimelineInMilliseconds)
            .ToArrayAsync();

        Assert.Equal(20_000, revision.DurationMilliseconds);
        var inserted = Assert.Single(items, item => item.Kind == MovieTimelineItemKinds.VisualTake);
        Assert.Equal(0, inserted.TimelineInMilliseconds);
        Assert.Equal(12_000, inserted.TimelineOutMilliseconds);
        var remainingGap = Assert.Single(items, item => item.Kind == MovieTimelineItemKinds.Gap);
        Assert.Equal(12_000, remainingGap.TimelineInMilliseconds);
        Assert.Equal(20_000, remainingGap.TimelineOutMilliseconds);
    }

    [DisposablePostgresFact]
    public async Task Review_rejects_a_mismatched_pinned_range_and_allows_only_a_compatible_grounded_replacement()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var setupDb = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(setupDb, withSelect: true, gapDurationMilliseconds: 20_000, proposalDurationMilliseconds: 12_000);
            var pending = await setupDb.MovieMissingInsertDecisions.SingleAsync(item => item.Id == fixture.DecisionId);
            pending.Status = MovieMissingInsertDecisionStatuses.PendingReview;
            pending.SelectedTakeId = null;
            pending.SelectedSelectId = null;
            pending.ReviewedByUserId = null;
            pending.ReviewedAt = null;
            await setupDb.SaveChangesAsync();
        }

        await using (var reviewDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(reviewDb, new WorkspaceAccessService(reviewDb));
            var service = new MovieMissingInsertDecisionService(reviewDb, access, null!, null!, null!);
            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() => service.ReviewAsync(
                fixture.UserId, fixture.DecisionId,
                new MovieMissingInsertReviewRequest { Decision = MovieMissingInsertDecisionStatuses.Approved, TakeId = fixture.TakeId, SelectId = fixture.SelectId },
                CancellationToken.None));
            Assert.Equal("MOVIE_INSERT_SOURCE_RANGE_STALE", stale.Code);
        }

        var replacementSelectId = await AddApprovedSelectAsync(connection, fixture, selectNumber: 2, endMilliseconds: 12_000);
        await using (var reviewDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(reviewDb, new WorkspaceAccessService(reviewDb));
            var service = new MovieMissingInsertDecisionService(reviewDb, access, null!, null!, null!);
            var approved = await service.ReviewAsync(fixture.UserId, fixture.DecisionId,
                new MovieMissingInsertReviewRequest
                {
                    Decision = MovieMissingInsertDecisionStatuses.Approved,
                    TakeId = fixture.TakeId,
                    SelectId = replacementSelectId,
                }, CancellationToken.None);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, approved!.Status);
            Assert.Equal(replacementSelectId, approved.AnchorSelectId);
            Assert.Equal(replacementSelectId, approved.SelectedSelectId);
        }
    }

    [DisposablePostgresFact]
    public async Task Apply_returns_a_legacy_duration_mismatch_to_review_and_recovers_with_a_current_compatible_select()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb, withSelect: true, gapDurationMilliseconds: 20_000, proposalDurationMilliseconds: 12_000);

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() =>
                service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None));
            Assert.Equal("MOVIE_INSERT_SOURCE_RANGE_STALE", stale.Code);
            Assert.True(stale.IsConflict);
        }

        await using (var verifyDb = CreateApplyDb(connection))
        {
            var pending = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
            Assert.Equal(MovieMissingInsertDecisionStatuses.PendingReview, pending.Status);
            Assert.Null(pending.AnchorSelectId);
            Assert.Null(pending.SelectedTakeId);
            Assert.Null(pending.SelectedSelectId);
            Assert.Null(pending.ReviewedByUserId);
            Assert.Null(pending.ReviewedAt);
            var timeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
            Assert.Equal(fixture.RevisionId, timeline.CurrentRevisionId);
            Assert.Equal(1, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == timeline.Id));
        }

        // Failure-first: the old approved 1-second range cannot be re-approved for a 12-second insert.
        await using (var oldRangeReviewDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(oldRangeReviewDb, new WorkspaceAccessService(oldRangeReviewDb));
            var service = new MovieMissingInsertDecisionService(oldRangeReviewDb, access, null!, null!, null!);
            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() => service.ReviewAsync(
                fixture.UserId, fixture.DecisionId,
                new MovieMissingInsertReviewRequest { Decision = MovieMissingInsertDecisionStatuses.Approved, TakeId = fixture.TakeId, SelectId = fixture.SelectId },
                CancellationToken.None));
            Assert.Equal("MOVIE_INSERT_SOURCE_RANGE_STALE", stale.Code);
        }

        var replacementSelectId = await AddApprovedSelectAsync(connection, fixture, selectNumber: 2, endMilliseconds: 12_000);
        await using (var reviewDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(reviewDb, new WorkspaceAccessService(reviewDb));
            var service = new MovieMissingInsertDecisionService(reviewDb, access, null!, null!, null!);
            var recovered = await service.ReviewAsync(fixture.UserId, fixture.DecisionId,
                new MovieMissingInsertReviewRequest
                {
                    Decision = MovieMissingInsertDecisionStatuses.Approved,
                    TakeId = fixture.TakeId,
                    SelectId = replacementSelectId,
                }, CancellationToken.None);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, recovered!.Status);
            Assert.Equal(replacementSelectId, recovered.AnchorSelectId);
            Assert.Equal(replacementSelectId, recovered.SelectedSelectId);
        }

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var applied = await service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, applied!.Status);
        }

        await using var finalDb = CreateApplyDb(connection);
        var decision = await finalDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        var revision = await finalDb.MovieTimelineRevisions.AsNoTracking().SingleAsync(item => item.Id == decision.AppliedTimelineRevisionId);
        var items = await finalDb.MovieTimelineItems.AsNoTracking()
            .Where(item => item.Track.MovieTimelineRevisionId == revision.Id)
            .OrderBy(item => item.TimelineInMilliseconds)
            .ToArrayAsync();
        Assert.Equal(20_000, revision.DurationMilliseconds);
        var inserted = Assert.Single(items, item => item.Kind == MovieTimelineItemKinds.VisualTake);
        Assert.Equal(replacementSelectId, inserted.SourceSelectId);
        Assert.Equal(0, inserted.TimelineInMilliseconds);
        Assert.Equal(12_000, inserted.TimelineOutMilliseconds);
        var remainingGap = Assert.Single(items, item => item.Kind == MovieTimelineItemKinds.Gap);
        Assert.Equal(12_000, remainingGap.TimelineInMilliseconds);
        Assert.Equal(20_000, remainingGap.TimelineOutMilliseconds);
    }

    [DisposablePostgresFact]
    public async Task Source_range_recovery_refuses_a_gap_after_its_current_timeline_anchors_change()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb, withSelect: true, gapDurationMilliseconds: 20_000, proposalDurationMilliseconds: 12_000);

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() =>
                service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None));
            Assert.Equal("MOVIE_INSERT_SOURCE_RANGE_STALE", stale.Code);
        }

        var replacementSelectId = await AddApprovedSelectAsync(connection, fixture, selectNumber: 2, endMilliseconds: 12_000);
        await using (var editDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(editDb, new WorkspaceAccessService(editDb));
            var timeline = new MovieTimelineService(editDb, access);
            var advanced = await timeline.AddItemAsync(fixture.UserId, fixture.TrackId, new MovieTimelineItemRequest
            {
                Kind = MovieTimelineItemKinds.Gap,
                TimelineInMilliseconds = 20_000,
                TimelineOutMilliseconds = 21_000,
            }, CancellationToken.None);
            Assert.NotNull(advanced);
        }

        await using (var reviewDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(reviewDb, new WorkspaceAccessService(reviewDb));
            var service = new MovieMissingInsertDecisionService(reviewDb, access, null!, null!, null!);
            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() => service.ReviewAsync(
                fixture.UserId, fixture.DecisionId,
                new MovieMissingInsertReviewRequest
                {
                    Decision = MovieMissingInsertDecisionStatuses.Approved,
                    TakeId = fixture.TakeId,
                    SelectId = replacementSelectId,
                }, CancellationToken.None));
            Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", stale.Code);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var pending = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.PendingReview, pending.Status);
        Assert.Null(pending.SelectedTakeId);
        Assert.Null(pending.SelectedSelectId);
        Assert.Null(pending.ReviewedByUserId);
        Assert.Null(pending.ReviewedAt);
    }

    [DisposablePostgresFact]
    public async Task Apply_rejects_a_decision_when_its_gap_has_merged_with_an_adjacent_range()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var editDb = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(editDb);
            var access = new MovieCollaborationAccess(editDb, new WorkspaceAccessService(editDb));
            var timeline = new MovieTimelineService(editDb, access);
            await timeline.AddItemAsync(fixture.UserId, fixture.TrackId, new MovieTimelineItemRequest
            {
                Kind = MovieTimelineItemKinds.Gap,
                TimelineInMilliseconds = 1_000,
                TimelineOutMilliseconds = 2_000,
            }, CancellationToken.None);
        }

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() =>
                service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None));
            Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", stale.Code);
            Assert.True(stale.IsConflict);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var timelineRow = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
        var persisted = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        Assert.Equal(fixture.RevisionId, timelineRow.CurrentRevisionId);
        Assert.Equal(1, timelineRow.CurrentRevisionNumber);
        Assert.Equal(1, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == timelineRow.Id));
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, persisted.Status);
        Assert.Null(persisted.AppliedTimelineRevisionId);
    }

    [DisposablePostgresFact]
    public async Task Review_endpoint_returns_conflict_instead_of_approving_a_stale_timeline_decision()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var setup = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(setup);
            var decision = await setup.MovieMissingInsertDecisions.SingleAsync(item => item.Id == fixture.DecisionId);
            decision.Status = MovieMissingInsertDecisionStatuses.PendingReview;
            decision.SelectedTakeId = null;
            decision.SelectedSelectId = null;
            await setup.SaveChangesAsync();
        }

        await using (var editDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(editDb, new WorkspaceAccessService(editDb));
            var timeline = new MovieTimelineService(editDb, access);
            var advanced = await timeline.CreateRevisionAsync(fixture.UserId, fixture.MovieId,
                new MovieTimelineRevisionRequest { BaseRevisionId = fixture.RevisionId, Label = "New current cut" },
                CancellationToken.None);
            Assert.NotNull(advanced);
        }

        await using (var reviewDb = CreateApplyDb(connection))
        {
            var result = await MovieController(reviewDb, fixture).ReviewMissingInsertDecision(fixture.DecisionId,
                new MovieMissingInsertReviewRequest { Decision = MovieMissingInsertDecisionStatuses.Approved, TakeId = fixture.TakeId },
                CancellationToken.None);
            var conflict = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
            Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", Assert.IsType<ErrorEnvelope>(conflict.Value).Error.Code);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var persisted = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.PendingReview, persisted.Status);
        Assert.Null(persisted.ReviewedByUserId);
        Assert.Null(persisted.SelectedTakeId);
    }

    [DisposablePostgresFact]
    public async Task Review_waiting_for_timeline_lock_conflicts_after_a_revision_writer_advances_first()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        ApplyFixture fixture;
        await using (var setup = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(setup);
            var decision = await setup.MovieMissingInsertDecisions.SingleAsync(item => item.Id == fixture.DecisionId, ct);
            decision.Status = MovieMissingInsertDecisionStatuses.PendingReview;
            decision.SelectedTakeId = null;
            decision.SelectedSelectId = null;
            await setup.SaveChangesAsync(ct);
        }

        var pause = new PauseBeforeTimelineLock();
        await using var reviewDb = CreateApplyDb(connection, pause);
        var controller = MovieController(reviewDb, fixture);
        var review = controller.ReviewMissingInsertDecision(fixture.DecisionId,
            new MovieMissingInsertReviewRequest { Decision = MovieMissingInsertDecisionStatuses.Approved, TakeId = fixture.TakeId }, ct);

        try
        {
            await pause.Arrived.Task.WaitAsync(ct);
            Assert.False(review.IsCompleted, "Approval must wait at the canonical timeline pointer lock.");

            await using var writerDb = CreateApplyDb(connection);
            var access = new MovieCollaborationAccess(writerDb, new WorkspaceAccessService(writerDb));
            var advanced = await new MovieTimelineService(writerDb, access).CreateRevisionAsync(fixture.UserId, fixture.MovieId,
                new MovieTimelineRevisionRequest { BaseRevisionId = fixture.RevisionId, Label = "Concurrent current cut" }, ct);
            Assert.NotNull(advanced);
        }
        finally
        {
            pause.Release.TrySetResult();
        }

        var conflict = Assert.IsType<ObjectResult>(await review.WaitAsync(ct));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", Assert.IsType<ErrorEnvelope>(conflict.Value).Error.Code);

        await using var verifyDb = CreateApplyDb(connection);
        var decisionRow = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId, ct);
        var timelineRow = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId, ct);
        Assert.Equal(MovieMissingInsertDecisionStatuses.PendingReview, decisionRow.Status);
        Assert.Null(decisionRow.ReviewedByUserId);
        Assert.NotEqual(fixture.RevisionId, timelineRow.CurrentRevisionId);
        Assert.Equal(2, timelineRow.CurrentRevisionNumber);
    }

    [DisposablePostgresFact]
    public async Task Apply_waits_for_source_range_revocation_and_then_fails_closed()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb, withSelect: true);

        await using var revokeDb = CreateApplyDb(connection);
        await using var revokeTransaction = await revokeDb.Database.BeginTransactionAsync(ct);
        var revokeAccess = new MovieCollaborationAccess(revokeDb, new WorkspaceAccessService(revokeDb));
        var revokedRange = await new MovieTakeSelectService(revokeDb, revokeAccess).ReviewAsync(
            fixture.UserId, fixture.MovieId, fixture.TakeId, fixture.SelectId!.Value,
            new MovieTakeSelectReviewRequest { Decision = MovieTakeSelectStatuses.Rejected, Comment = "Revoked during apply race test" }, ct);
        Assert.Equal(MovieTakeSelectStatuses.Rejected, revokedRange!.Status);
        var revocationCommitted = false;

        var observer = new ObserveSourceSelectLock();
        await using var applyDb = CreateApplyDb(connection, observer);
        var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
        var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
        var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
        var apply = service.ApplyAsync(fixture.UserId, fixture.DecisionId, ct);

        try
        {
            await observer.SelectLockAttempted.Task.WaitAsync(ct);
            var completedBeforeRevocation = await Task.WhenAny(apply, Task.Delay(TimeSpan.FromMilliseconds(200), ct)) == apply;
            Assert.False(completedBeforeRevocation, "Apply must wait for the source-range row whose revocation is being committed.");
            await revokeTransaction.CommitAsync(ct);
            revocationCommitted = true;

            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() => apply);
            Assert.Equal("MOVIE_INSERT_SELECT_STALE", stale.Code);
            Assert.True(stale.IsConflict);
        }
        finally
        {
            if (!revocationCommitted) await revokeTransaction.RollbackAsync(CancellationToken.None);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var persistedDecision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId, ct);
        var timeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId, ct);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, persistedDecision.Status);
        Assert.Null(persistedDecision.AppliedTimelineRevisionId);
        Assert.Equal(fixture.RevisionId, timeline.CurrentRevisionId);
        Assert.Equal(1, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == timeline.Id, ct));
    }

    [DisposablePostgresFact]
    public async Task Apply_waits_for_a_shot_planning_edit_then_rejects_changed_continuity_anchors()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb);

        var editGate = new HoldShotRowLockInterceptor();
        var applyObserver = new ObserveShotRowLockInterceptor();
        await using var editDb = CreateApplyDb(connection, editGate);
        await using var applyDb = CreateApplyDb(connection, applyObserver);
        var shotEdit = Task.Run(() => ShotPlanningService(editDb).UpdateShotPlanningAsync(
            fixture.UserId, fixture.ShotId, ChangedAnchorRequest(), ct));
        await editGate.ShotRowLocked.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
        var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
        var apply = Task.Run(() => new MovieMissingInsertDecisionService(applyDb, access, null!, references,
            new MovieTimelineService(applyDb, access)).ApplyAsync(fixture.UserId, fixture.DecisionId, ct));
        try
        {
            await applyObserver.ShotLockAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.NotSame(apply, await Task.WhenAny(apply, Task.Delay(TimeSpan.FromMilliseconds(200), ct)));
        }
        finally
        {
            editGate.ReleaseShotRow.TrySetResult();
        }

        Assert.NotNull(await shotEdit.WaitAsync(ct));
        var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() => apply);
        Assert.Equal("MOVIE_INSERT_CONTINUITY_STALE", stale.Code);
        Assert.True(stale.IsConflict);

        await using var verifyDb = CreateApplyDb(connection);
        var timeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId, ct);
        var decision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId, ct);
        var shot = await verifyDb.MovieShots.AsNoTracking().SingleAsync(item => item.Id == fixture.ShotId, ct);
        Assert.Equal(fixture.RevisionId, timeline.CurrentRevisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, decision.Status);
        Assert.Null(decision.AppliedTimelineRevisionId);
        Assert.Equal("Changed continuity reference", shot.ContinuityReferences);
        Assert.NotNull(shot.ScreenDirectionJson);
    }

    [DisposablePostgresFact]
    public async Task Shot_planning_edit_waits_for_apply_then_commits_after_the_validated_revision()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb);

        var applyGate = new HoldShotRowLockInterceptor();
        var editObserver = new ObserveShotRowLockInterceptor();
        await using var applyDb = CreateApplyDb(connection, applyGate);
        await using var editDb = CreateApplyDb(connection, editObserver);
        var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
        var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
        var apply = Task.Run(() => new MovieMissingInsertDecisionService(applyDb, access, null!, references,
            new MovieTimelineService(applyDb, access)).ApplyAsync(fixture.UserId, fixture.DecisionId, ct));
        await applyGate.ShotRowLocked.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var shotEdit = Task.Run(() => ShotPlanningService(editDb).UpdateShotPlanningAsync(
            fixture.UserId, fixture.ShotId, ChangedAnchorRequest(), ct));
        try
        {
            await editObserver.ShotLockAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.NotSame(shotEdit, await Task.WhenAny(shotEdit, Task.Delay(TimeSpan.FromMilliseconds(200), ct)));
        }
        finally
        {
            applyGate.ReleaseShotRow.TrySetResult();
        }

        var applied = await apply.WaitAsync(ct);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, applied!.Status);
        Assert.NotNull(await shotEdit.WaitAsync(ct));

        await using var verifyDb = CreateApplyDb(connection);
        var decision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId, ct);
        var timeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId, ct);
        var shot = await verifyDb.MovieShots.AsNoTracking().SingleAsync(item => item.Id == fixture.ShotId, ct);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, decision.Status);
        Assert.Equal(decision.AppliedTimelineRevisionId, timeline.CurrentRevisionId);
        Assert.Equal("Changed continuity reference", shot.ContinuityReferences);
        Assert.NotNull(shot.ScreenDirectionJson);
    }

    [DisposablePostgresFact]
    public async Task Apply_rejects_a_changed_approved_story_revision_without_publishing()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        StoryFixture story;
        await using (var seedDb = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(seedDb);
            story = await SeedApprovedStoryAsync(seedDb, fixture);
        }

        Guid newerApprovedRevisionId;
        await using (var approvalDb = CreateApplyDb(connection))
            newerApprovedRevisionId = await AdvanceApprovedStoryAsync(approvalDb, story, fixture.UserId);

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() =>
                service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None));
            Assert.Equal("MOVIE_INSERT_STORY_STALE", stale.Code);
            Assert.True(stale.IsConflict);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var unchangedTimeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
        var persistedDecision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        Assert.Equal(fixture.RevisionId, unchangedTimeline.CurrentRevisionId);
        Assert.Equal(1, unchangedTimeline.CurrentRevisionNumber);
        Assert.Equal(1, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == unchangedTimeline.Id));
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, persistedDecision.Status);
        Assert.Equal(story.ApprovedRevisionId, persistedDecision.ApprovedStoryRevisionId);
        Assert.Equal(newerApprovedRevisionId, await verifyDb.MovieStories.AsNoTracking()
            .Where(item => item.Id == story.StoryId).Select(item => item.ApprovedRevisionId).SingleAsync());
        Assert.Null(persistedDecision.AppliedAt);
        Assert.Null(persistedDecision.AppliedTimelineRevisionId);
    }

    [DisposablePostgresFact]
    public async Task Apply_accepts_the_recorded_approved_story_revision_while_it_remains_current()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        StoryFixture story;
        await using (var seedDb = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(seedDb);
            story = await SeedApprovedStoryAsync(seedDb, fixture);
        }

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var result = await service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, result!.Status);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var decision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        Assert.Equal(story.ApprovedRevisionId, decision.ApprovedStoryRevisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, decision.Status);
        Assert.NotNull(decision.AppliedTimelineRevisionId);
        var timelineId = await verifyDb.MovieTimelines.Where(item => item.MovieProjectId == fixture.MovieId).Select(item => item.Id).SingleAsync();
        Assert.Equal(2, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == timelineId));
    }

    [DisposablePostgresFact]
    public async Task Story_approval_waits_for_authorized_timeline_apply_and_preserves_both_commits()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        StoryFixture story;
        var applyEditorId = Guid.NewGuid();
        var approvalEditorId = Guid.NewGuid();
        var nextStoryRevisionId = Guid.NewGuid();
        await using (var seedDb = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(seedDb);
            story = await SeedApprovedStoryAsync(seedDb, fixture);
            var workspaceId = await seedDb.MovieProjects.Where(item => item.Id == fixture.MovieId)
                .Select(item => item.WorkspaceId).SingleAsync();
            AddEditor(seedDb, workspaceId, fixture.MovieId, applyEditorId, "timeline-editor");
            AddEditor(seedDb, workspaceId, fixture.MovieId, approvalEditorId, "story-editor");

            var now = DateTime.UtcNow;
            seedDb.MovieStoryRevisions.Add(new MovieStoryRevision
            {
                Id = nextStoryRevisionId, MovieStoryId = story.StoryId, ParentRevisionId = story.ApprovedRevisionId,
                CreatedByUserId = fixture.UserId, RevisionNumber = 2,
                Premise = "A second premise survives the concurrent edit.",
                Logline = "A second logline remains available after timeline publication.",
                Synopsis = "A second synthetic Story revision used for a concurrency regression.",
                Treatment = "The approved editor advances this revision without losing the timeline insert.",
                Status = MovieStoryRevisionStatuses.Submitted, Authorship = MovieStoryAuthorship.HumanEdited,
                CreatedAt = now, UpdatedAt = now, SubmittedAt = now,
            });
            await seedDb.SaveChangesAsync();
            var storyEntity = await seedDb.MovieStories.SingleAsync(item => item.Id == story.StoryId);
            storyEntity.CurrentRevisionId = nextStoryRevisionId;
            storyEntity.ApprovalState = MovieStoryApprovalStates.InReview;
            await seedDb.SaveChangesAsync();
        }

        var applyGate = new HoldStoryRowLockInterceptor();
        var approvalObserver = new ObserveStoryRowLockInterceptor();
        await using var applyDb = CreateApplyDb(connection, applyGate);
        await using var approvalDb = CreateApplyDb(connection, approvalObserver);
        var applyAccess = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
        var approvalAccess = new MovieCollaborationAccess(approvalDb, new WorkspaceAccessService(approvalDb));
        var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
        var applyService = new MovieMissingInsertDecisionService(applyDb, applyAccess, null!, references,
            new MovieTimelineService(applyDb, applyAccess));
        var storyService = new MovieStoryService(approvalDb, approvalAccess);

        Assert.True(await applyAccess.HasPermissionAsync(applyEditorId, fixture.MovieId, MoviePermissions.Edit, CancellationToken.None));
        Assert.True(await approvalAccess.HasPermissionAsync(approvalEditorId, fixture.MovieId, MoviePermissions.Approve, CancellationToken.None));

        var applyTask = Task.Run(() => applyService.ApplyAsync(applyEditorId, fixture.DecisionId, CancellationToken.None));
        await applyGate.StoryRowLocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var approvalTask = Task.Run(() => storyService.ApproveAsync(
            approvalEditorId, fixture.MovieId, nextStoryRevisionId, CancellationToken.None));

        try
        {
            await approvalObserver.StoryLockAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var approvalAcquiredBeforeApplyCommit = await Task.WhenAny(
                approvalObserver.StoryRowLocked.Task, Task.Delay(TimeSpan.FromMilliseconds(200)))
                == approvalObserver.StoryRowLocked.Task;
            Assert.False(approvalAcquiredBeforeApplyCommit,
                "Story approval must wait while apply holds the same Story pointer row lock.");
        }
        finally
        {
            applyGate.ReleaseStoryRow.TrySetResult();
        }

        var applied = await applyTask.WaitAsync(TimeSpan.FromSeconds(20));
        var approved = await approvalTask.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, applied!.Status);
        Assert.Equal(nextStoryRevisionId, approved!.Id);
        Assert.Equal(MovieStoryRevisionStatuses.Approved, approved.Status);

        await using var verifyDb = CreateApplyDb(connection);
        var persistedDecision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking()
            .SingleAsync(item => item.Id == fixture.DecisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, persistedDecision.Status);
        Assert.Equal(applyEditorId, persistedDecision.AppliedByUserId);
        Assert.Equal(story.ApprovedRevisionId, persistedDecision.ApprovedStoryRevisionId);
        Assert.NotNull(persistedDecision.AppliedTimelineRevisionId);

        var persistedStory = await verifyDb.MovieStories.AsNoTracking().SingleAsync(item => item.Id == story.StoryId);
        Assert.Equal(nextStoryRevisionId, persistedStory.ApprovedRevisionId);
        Assert.Equal(MovieStoryApprovalStates.Approved, persistedStory.ApprovalState);
        var approvedRevisions = await verifyDb.MovieStoryRevisions.AsNoTracking()
            .Where(item => item.Id == story.ApprovedRevisionId || item.Id == nextStoryRevisionId)
            .ToDictionaryAsync(item => item.Id);
        Assert.Equal(MovieStoryRevisionStatuses.Approved, approvedRevisions[story.ApprovedRevisionId].Status);
        Assert.Equal(MovieStoryRevisionStatuses.Approved, approvedRevisions[nextStoryRevisionId].Status);
        Assert.Equal(approvalEditorId, approvedRevisions[nextStoryRevisionId].ApprovedByUserId);

        var timeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
        Assert.Equal(persistedDecision.AppliedTimelineRevisionId, timeline.CurrentRevisionId);
        Assert.Equal(2, timeline.CurrentRevisionNumber);
        Assert.Equal(2, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == timeline.Id));
        var insertedItems = await verifyDb.MovieTimelineItems.AsNoTracking()
            .Where(item => item.Track.MovieTimelineRevisionId == persistedDecision.AppliedTimelineRevisionId)
            .ToListAsync();
        var inserted = Assert.Single(insertedItems);
        Assert.Equal(MovieTimelineItemKinds.VisualTake, inserted.Kind);
        Assert.Equal(fixture.TakeId, inserted.SourceTakeId);
        using var metadata = JsonDocument.Parse(inserted.MetadataJson!);
        Assert.Equal(fixture.DecisionId, metadata.RootElement.GetProperty("decisionId").GetGuid());
        Assert.Equal(1, await verifyDb.MovieMissingInsertDecisions.CountAsync(item => item.Status == MovieMissingInsertDecisionStatuses.Applied));
    }

    [DisposablePostgresFact]
    public async Task Apply_rejects_an_in_place_draft_edit_that_replaces_a_saved_neighbor_without_changing_revision_identity()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        ApplyFixture fixture;
        await using (var editDb = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(editDb, withNeighbors: true);
            var timelineBefore = await editDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
            var revisionBefore = await editDb.MovieTimelineRevisions.AsNoTracking().SingleAsync(item => item.Id == fixture.RevisionId);
            Assert.Equal(fixture.RevisionId, timelineBefore.CurrentRevisionId);
            Assert.Equal(1, timelineBefore.CurrentRevisionNumber);
            Assert.Equal(1, revisionBefore.RevisionNumber);

            var replacementNeighborId = Guid.NewGuid();
            await editDb.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "MovieTimelineItems"
                SET "Id" = {replacementNeighborId}
                WHERE "Id" = {fixture.AfterNeighborItemId}
                """);
        }

        await using (var applyDb = CreateApplyDb(connection))
        {
            var access = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var service = new MovieMissingInsertDecisionService(applyDb, access, null!, references, new MovieTimelineService(applyDb, access));
            var stale = await Assert.ThrowsAsync<MovieMissingInsertDecisionException>(() =>
                service.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None));
            Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", stale.Code);
            Assert.True(stale.IsConflict);
        }

        await using var verifyDb = CreateApplyDb(connection);
        var unchangedTimeline = await verifyDb.MovieTimelines.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieId);
        var persistedDecision = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == fixture.DecisionId);
        Assert.Equal(fixture.RevisionId, unchangedTimeline.CurrentRevisionId);
        Assert.Equal(1, unchangedTimeline.CurrentRevisionNumber);
        Assert.Equal(1, await verifyDb.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == unchangedTimeline.Id));
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, persistedDecision.Status);
        Assert.Null(persistedDecision.AppliedAt);
        Assert.Null(persistedDecision.AppliedTimelineRevisionId);
    }

    [Fact]
    public async Task Overlapping_apply_requests_share_one_atomic_result()
    {
        var postgresConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        if (string.IsNullOrWhiteSpace(postgresConnectionString))
        {
            // The full CI API job supplies the PostgreSQL service; local SQLite cannot hold
            // the overlapping write transactions needed to exercise this regression.
            return;
        }

        var timeline = new BlockingTimelineService();
        try
        {
            ApplyFixture fixture;
            await using (var seedDb = CreateApplyDb(postgresConnectionString!))
                fixture = await SeedApplyFixtureAsync(seedDb);

            await using var firstDb = CreateApplyDb(postgresConnectionString!);
            await using var secondDb = CreateApplyDb(postgresConnectionString!);
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var firstService = new MovieMissingInsertDecisionService(firstDb, new MovieCollaborationAccess(firstDb, new WorkspaceAccessService(firstDb)), null!, references, timeline);
            var secondService = new MovieMissingInsertDecisionService(secondDb, new MovieCollaborationAccess(secondDb, new WorkspaceAccessService(secondDb)), null!, references, timeline);

            var firstApply = firstService.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None);
            await timeline.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondApply = secondService.ApplyAsync(fixture.UserId, fixture.DecisionId, CancellationToken.None);
            var racedIntoTimelineBeforeRelease = await Task.WhenAny(timeline.SecondCallStarted.Task, Task.Delay(TimeSpan.FromSeconds(1))) == timeline.SecondCallStarted.Task;
            timeline.ReleaseFirstCall.TrySetResult(true);

            var results = await Task.WhenAll(firstApply, secondApply);
            Assert.False(racedIntoTimelineBeforeRelease);
            Assert.Equal(1, timeline.CallCount);
            Assert.All(results, result => Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, result!.Status));
            Assert.Equal(results[0]!.AppliedTimelineRevisionId, results[1]!.AppliedTimelineRevisionId);

            await using var verifyDb = CreateApplyDb(postgresConnectionString!);
            var persisted = await verifyDb.MovieMissingInsertDecisions.SingleAsync(item => item.Id == fixture.DecisionId);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, persisted.Status);
            Assert.Equal(timeline.AppliedRevisionId, persisted.AppliedTimelineRevisionId);
        }
        finally
        {
            timeline.ReleaseFirstCall.TrySetResult(true);
        }
    }

    [Fact]
    public void Materialize_request_cannot_carry_client_proposal_or_generation_fields()
    {
        var request = JsonSerializer.Deserialize<MovieMissingInsertMaterializeRequest>(
            "{\"timelineRevisionId\":\"00000000-0000-0000-0000-000000000001\",\"proposal\":{\"provider\":\"paid\"},\"generationQueued\":true}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(request);
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-000000000001"), request!.TimelineRevisionId);
        Assert.DoesNotContain(typeof(MovieMissingInsertMaterializeRequest).GetProperties(), item => item.Name.Contains("Proposal", StringComparison.OrdinalIgnoreCase) || item.Name.Contains("Generation", StringComparison.OrdinalIgnoreCase));
    }

    private static TaslimDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);

    [DisposablePostgresFact]
    public Task Editor_advances_while_approved_insert_is_applying() => CompeteForCurrentRevisionAsync(editorWins: true);

    [DisposablePostgresFact]
    public Task Approved_insert_advances_while_editor_is_saving() => CompeteForCurrentRevisionAsync(editorWins: false);

    [DisposablePostgresFact]
    public Task AddTrack_and_AddItem_committed_before_apply_are_carried_forward() => EditBeforeApplyIsPreservedAsync();

    [DisposablePostgresFact]
    public Task AddTrack_waiting_behind_apply_is_rejected_as_stale() => EditWaitingBehindApplyIsRejectedAsync(addItem: false);

    [DisposablePostgresFact]
    public Task AddItem_waiting_behind_apply_is_rejected_as_stale() => EditWaitingBehindApplyIsRejectedAsync(addItem: true);

    private async Task EditBeforeApplyIsPreservedAsync()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb);

        var paused = new PauseBeforeTimelineLock();
        await using var editorDb = CreateApplyDb(connection);
        await using var applyDb = CreateApplyDb(connection, paused);
        var access = new MovieCollaborationAccess(editorDb, new WorkspaceAccessService(editorDb));
        var editor = new MovieTimelineService(editorDb, access);
        var applyAccess = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
        var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
        var apply = new MovieMissingInsertDecisionService(applyDb, applyAccess, null!, references, new MovieTimelineService(applyDb, applyAccess));
        var applyTask = apply.ApplyAsync(fixture.UserId, fixture.DecisionId, ct);
        try
        {
            await Task.WhenAny(paused.Arrived.Task, applyTask).WaitAsync(ct);
            Assert.True(paused.Arrived.Task.IsCompletedSuccessfully, applyTask.Exception?.ToString() ?? "Apply did not reach the pre-lock coordination gate.");
            Assert.False(applyTask.IsCompleted);

            var addedTrack = await editor.AddTrackAsync(fixture.UserId, fixture.RevisionId,
                new MovieTimelineTrackRequest { Kind = MovieTimelineTrackKinds.Video, Name = "Secondary picture" }, ct);
            Assert.NotNull(addedTrack);
            var addedItem = await editor.AddItemAsync(fixture.UserId, addedTrack!.Id,
                new MovieTimelineItemRequest { Kind = MovieTimelineItemKinds.Gap, TimelineInMilliseconds = 0, TimelineOutMilliseconds = 1_000 }, ct);
            Assert.NotNull(addedItem);
            paused.Release.TrySetResult();

            var applied = await applyTask;
            Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, applied!.Status);
            Assert.NotNull(applied.AppliedTimelineRevisionId);
            await using var verify = CreateApplyDb(connection);
            var secondary = await verify.MovieTimelineTracks.AsNoTracking()
                .Include(item => item.Items)
                .SingleAsync(item => item.MovieTimelineRevisionId == applied.AppliedTimelineRevisionId && item.Name == "Secondary picture", ct);
            Assert.Equal(MovieTimelineItemKinds.Gap, Assert.Single(secondary.Items).Kind);
            Assert.Equal(2, await verify.MovieTimelineTracks.CountAsync(item => item.MovieTimelineRevisionId == applied.AppliedTimelineRevisionId, ct));
            var timelineId = await verify.MovieTimelines.Select(item => item.Id).SingleAsync(ct);
            Assert.Equal(2, await verify.MovieTimelineRevisions.CountAsync(item => item.MovieTimelineId == timelineId, ct));
        }
        finally
        {
            paused.Release.TrySetResult();
        }
    }

    private async Task EditWaitingBehindApplyIsRejectedAsync(bool addItem)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        ApplyFixture fixture;
        await using (var seedDb = CreateApplyDb(connection))
            fixture = await SeedApplyFixtureAsync(seedDb);

        var paused = new PauseBeforeTimelineLock();
        await using var editorDb = CreateApplyDb(connection, paused);
        await using var applyDb = CreateApplyDb(connection);
        var editorAccess = new MovieCollaborationAccess(editorDb, new WorkspaceAccessService(editorDb));
        var editor = new MovieTimelineService(editorDb, editorAccess);
        async Task LateAddTrack()
        {
            var result = await editor.AddTrackAsync(fixture.UserId, fixture.RevisionId,
                new MovieTimelineTrackRequest { Kind = MovieTimelineTrackKinds.Video, Name = "Too late" }, ct);
            Assert.NotNull(result);
        }
        async Task LateAddItem()
        {
            var result = await editor.AddItemAsync(fixture.UserId, fixture.TrackId,
                new MovieTimelineItemRequest { Kind = MovieTimelineItemKinds.Gap, TimelineInMilliseconds = 1_000, TimelineOutMilliseconds = 2_000 }, ct);
            Assert.NotNull(result);
        }

        var lateEdit = addItem ? LateAddItem() : LateAddTrack();
        try
        {
            await Task.WhenAny(paused.Arrived.Task, lateEdit).WaitAsync(ct);
            Assert.True(paused.Arrived.Task.IsCompletedSuccessfully, lateEdit.Exception?.ToString() ?? "The edit did not reach the pre-lock coordination gate.");
            Assert.False(lateEdit.IsCompleted);
            var applyAccess = new MovieCollaborationAccess(applyDb, new WorkspaceAccessService(applyDb));
            var references = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
            var apply = new MovieMissingInsertDecisionService(applyDb, applyAccess, null!, references, new MovieTimelineService(applyDb, applyAccess));
            var applied = await apply.ApplyAsync(fixture.UserId, fixture.DecisionId, ct);
            Assert.Equal(MovieMissingInsertDecisionStatuses.Applied, applied!.Status);
        }
        finally
        {
            paused.Release.TrySetResult();
        }

        var stale = await Assert.ThrowsAsync<MovieTimelineValidationException>(() => lateEdit);
        Assert.Equal(MovieTimelineErrors.Stale, stale.Code);
        await using var verify = CreateApplyDb(connection);
        Assert.Equal(1, await verify.MovieTimelineTracks.CountAsync(item => item.MovieTimelineRevisionId == fixture.RevisionId, ct));
        Assert.Equal(1, await verify.MovieTimelineItems.CountAsync(item => item.Track.MovieTimelineRevisionId == fixture.RevisionId, ct));
    }

    private async Task CompeteForCurrentRevisionAsync(bool editorWins)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        ApplyFixture fixture;
        Guid baseId;
        await using (var setup = CreateApplyDb(connection))
        {
            fixture = await SeedApplyFixtureAsync(setup);
            baseId = (await setup.MovieTimelines.SingleAsync(ct)).CurrentRevisionId!.Value;
        }

        // Pause the late writer before its SELECT ... FOR UPDATE executes. The test hook holds no
        // database lock while waiting; the winner commits, then the late writer resumes and must
        // observe the changed pointer. All coordination waits are bounded by the test token.
        var paused = new PauseBeforeTimelineLock();
        await using var editorDb = CreateApplyDb(connection, editorWins ? null : paused);
        await using var insertDb = CreateApplyDb(connection, editorWins ? paused : null);
        var editor = MovieController(editorDb, fixture);
        var insert = MovieController(insertDb, fixture);
        Task<IActionResult> Edit() => editor.CreateTimelineRevision(fixture.MovieId,
            new MovieTimelineRevisionRequest { BaseRevisionId = baseId, Label = "Ordinary editor cut" }, ct);
        Task<IActionResult> Apply() => insert.ApplyMissingInsertDecision(fixture.DecisionId, ct);
        var lateWriter = editorWins ? Apply() : Edit();
        try
        {
            // Propagate early validation failures without waiting for a gate they never reach.
            await Task.WhenAny(paused.Arrived.Task, lateWriter).WaitAsync(ct);
            Assert.False(lateWriter.IsCompleted, lateWriter.IsCompletedSuccessfully
                ? JsonSerializer.Serialize(lateWriter.Result, lateWriter.Result.GetType()) : lateWriter.Exception?.ToString());
            var winner = await (editorWins ? Edit() : Apply());
            Assert.IsType<OkObjectResult>(winner);
        }
        finally { paused.Release.TrySetResult(); }
        var loser = Assert.IsType<ObjectResult>(await lateWriter);
        Assert.Equal(StatusCodes.Status409Conflict, loser.StatusCode);
        Assert.Equal(MovieTimelineErrors.Stale, Assert.IsType<ErrorEnvelope>(loser.Value).Error.Code);

        await using var verify = CreateApplyDb(connection);
        var timeline = await verify.MovieTimelines.AsNoTracking().SingleAsync(ct);
        var revisions = await verify.MovieTimelineRevisions.AsNoTracking().OrderBy(item => item.RevisionNumber).ToArrayAsync(ct);
        Assert.Equal(new[] { 1, 2 }, revisions.Select(item => item.RevisionNumber));
        Assert.Equal(baseId, revisions[1].BaseRevisionId);
        Assert.Equal(revisions[1].Id, timeline.CurrentRevisionId);
        Assert.Equal(2, timeline.CurrentRevisionNumber);
        Assert.Equal(MovieTimelineRevisionStatuses.Superseded, revisions[0].Status);
        Assert.Equal(MovieTimelineRevisionStatuses.Draft, revisions[1].Status);
        Assert.Equal(editorWins ? "Ordinary editor cut" : "Missing insert apply", revisions[1].Label);
        var kind = await verify.MovieTimelineItems.Where(item => item.Track.MovieTimelineRevisionId == revisions[1].Id)
            .Select(item => item.Kind).SingleAsync(ct);
        Assert.Equal(editorWins ? MovieTimelineItemKinds.Gap : MovieTimelineItemKinds.VisualTake, kind);
        var decision = await verify.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(ct);
        Assert.Equal(editorWins ? MovieMissingInsertDecisionStatuses.Approved : MovieMissingInsertDecisionStatuses.Applied, decision.Status);
        Assert.Equal(editorWins ? (Guid?)null : revisions[1].Id, decision.AppliedTimelineRevisionId);

        var freshController = MovieController(verify, fixture);
        var refreshed = Assert.IsType<OkObjectResult>(await freshController.GetTimeline(fixture.MovieId, ct));
        Assert.Equal(revisions[1].Id, Assert.IsType<MovieTimelineDto>(refreshed.Value).CurrentRevisionId);
        var replay = await freshController.ApplyMissingInsertDecision(fixture.DecisionId, ct);
        if (editorWins)
        {
            var stale = Assert.IsType<ObjectResult>(replay);
            Assert.Equal(StatusCodes.Status409Conflict, stale.StatusCode);
            Assert.Equal("MOVIE_INSERT_TIMELINE_STALE", Assert.IsType<ErrorEnvelope>(stale.Value).Error.Code);
        }
        else
        {
            var success = Assert.IsType<OkObjectResult>(replay);
            Assert.Equal(revisions[1].Id, Assert.IsType<MovieMissingInsertDecisionDto>(success.Value).AppliedTimelineRevisionId);
        }
        Assert.Equal(2, await verify.MovieTimelineRevisions.CountAsync(ct));
        Assert.Equal(1, await verify.MovieMissingInsertDecisions.CountAsync(ct));
    }

    private sealed class PauseBeforeTimelineLock : DbCommandInterceptor
    {
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"MovieTimelines\"", StringComparison.Ordinal)
                && command.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                Arrived.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class ObserveSourceSelectLock : DbCommandInterceptor
    {
        public TaskCompletionSource SelectLockAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"MovieTakeSelects\"", StringComparison.Ordinal)
                && command.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase))
                SelectLockAttempted.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class HoldShotRowLockInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource ShotRowLocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseShotRow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (IsShotRowLock(command))
            {
                ShotRowLocked.TrySetResult();
                await ReleaseShotRow.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return result;
        }
    }

    private sealed class ObserveShotRowLockInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource ShotLockAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (IsShotRowLock(command)) ShotLockAttempted.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private static bool IsShotRowLock(DbCommand command) =>
        command.CommandText.Contains("FROM \"MovieShots\"", StringComparison.Ordinal)
        && command.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase);

    private static MovieStudioController MovieController(TaslimDbContext db, ApplyFixture fixture)
    {
        var access = new MovieCollaborationAccess(db, new WorkspaceAccessService(db));
        var timeline = new MovieTimelineService(db, access);
        var kit = new StaticReferencePackageService(fixture.MovieId, fixture.SceneId, fixture.ShotId, "kit-hash");
        var decisions = new MovieMissingInsertDecisionService(db, access, null!, kit, timeline);
        return new MovieStudioController(
            null!, null!, null!, null!, null!, null!, null!, null!, null!, kit, null!, timeline, null!,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, decisions,
            new UnavailableMovieVideoProvider())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, fixture.UserId.ToString())], "Test")) },
            },
        };
    }

    private static MovieStudioService ShotPlanningService(TaslimDbContext db)
    {
        var workspaceAccess = new WorkspaceAccessService(db);
        var collaboration = new MovieCollaborationAccess(db, workspaceAccess);
        return new MovieStudioService(db, workspaceAccess, collaboration, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
    }

    private static MovieStudioShotUpdateRequest ChangedAnchorRequest() => new()
    {
        Description = "Grounding shot with revised anchors",
        DurationSeconds = 1,
        ContinuityReferences = "Changed continuity reference",
        VisualContinuityNotes = "Changed visual continuity note",
        ScreenDirection = new MovieScreenDirectionPlan(Axis: "revised-axis", Orientation: MovieScreenDirectionValues.SideB, Notes: "Updated while apply is coordinated"),
    };

    private TaslimDbContext CreateApplyDb(string connectionString, DbCommandInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new TaslimDbContext(options.Options);
    }

    private async Task<Guid> AddApprovedSelectAsync(string connectionString, ApplyFixture fixture, int selectNumber, int endMilliseconds)
    {
        await using var db = CreateApplyDb(connectionString);
        var selectId = Guid.NewGuid();
        db.MovieTakeSelects.Add(new MovieTakeSelect
        {
            Id = selectId,
            MovieTakeId = fixture.TakeId,
            SelectNumber = selectNumber,
            Label = "Recovery source range",
            Status = MovieTakeSelectStatuses.Approved,
            StartMilliseconds = 0,
            EndMilliseconds = endMilliseconds,
            CreatedByUserId = fixture.UserId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return selectId;
    }

    private static async Task<ApplyFixture> SeedApplyFixtureAsync(
        TaslimDbContext db,
        bool withNeighbors = false,
        bool segmentedGap = false,
        bool withSelect = false,
        int gapDurationMilliseconds = 1_000,
        int proposalDurationMilliseconds = 1_000)
    {
        db.Database.EnsureCreated();
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var sceneId = Guid.NewGuid();
        var shotId = Guid.NewGuid();
        var takeId = Guid.NewGuid();
        var timelineId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var trackId = Guid.NewGuid();
        var decisionId = Guid.NewGuid();
        var gapItemId = Guid.NewGuid();
        var adjacentGapItemId = Guid.NewGuid();
        var sourceSelectId = withSelect ? Guid.NewGuid() : (Guid?)null;
        var beforeNeighborItemId = Guid.NewGuid();
        var afterNeighborItemId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = userId, UserName = "apply-owner", NormalizedUserName = "APPLY-OWNER", DisplayName = "Apply Owner", CreatedAt = now, UpdatedAt = now });
        db.Workspaces.Add(new Workspace { Id = workspaceId, Name = "Apply Workspace", Slug = $"apply-{Guid.NewGuid():N}", Type = WorkspaceType.Personal, CreatedAt = now });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Owner, JoinedAt = now });
        db.MovieProjects.Add(new MovieProject { Id = movieId, WorkspaceId = workspaceId, CreatedByUserId = userId, Title = "Apply Movie", Description = "Apply fixture", DurationSeconds = 30, CreatedAt = now, UpdatedAt = now, Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now } });
        db.MovieTeamMembers.Add(new MovieTeamMember { Id = Guid.NewGuid(), MovieProjectId = movieId, UserId = userId, Role = MovieTeamRoles.Producer, IsProjectOwner = true, CreatedAt = now });
        db.MovieScenes.Add(new MovieScene { Id = sceneId, MovieProjectId = movieId, Sequence = 1, Title = "Opening", Summary = "Apply opening", CreatedAt = now, UpdatedAt = now });
        db.MovieShots.Add(new MovieShot { Id = shotId, MovieSceneId = sceneId, Sequence = 1, Description = "Grounding shot", CreatedAt = now, UpdatedAt = now });
        var file = new StoredFile
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, OriginalFileName = "take.mp4", StoredFileName = "take.mp4",
            ContentType = "video/mp4", Extension = ".mp4", SizeBytes = 128, StorageKey = $"test/{takeId}",
            StorageProvider = FileStorageProviders.Local, Status = StoredFileStatus.Ready, CreatedAt = now, ProcessedAt = now,
        };
        var asset = new Asset
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, CreatedByUserId = userId, StoredFileId = file.Id, Name = "Selected synthetic take",
            AssetType = AssetTypes.Video, MimeType = "video/mp4", MetadataJson = JsonSerializer.Serialize(new { durationMilliseconds = proposalDurationMilliseconds, approved = true }),
            Status = AssetStatus.Active, CreatedAt = now, UpdatedAt = now,
        };
        db.StoredFiles.Add(file);
        db.Assets.Add(asset);
        db.MovieTakes.Add(new MovieTake { Id = takeId, MovieShotId = shotId, AssetId = asset.Id, VersionNumber = 1, Label = "Selected take", Status = MovieTakeStatuses.Selected, SelectedAt = now, CreatedAt = now, UpdatedAt = now });
        if (sourceSelectId is Guid approvedSelectId)
            db.MovieTakeSelects.Add(new MovieTakeSelect
            {
                Id = approvedSelectId, MovieTakeId = takeId, SelectNumber = 1, Label = "Approved source range",
                Status = MovieTakeSelectStatuses.Approved, StartMilliseconds = 0, EndMilliseconds = 1_000,
                CreatedByUserId = userId, CreatedAt = now, UpdatedAt = now,
            });
        db.MovieTimelines.Add(new MovieTimeline
        {
            Id = timelineId, MovieProjectId = movieId, CurrentRevisionNumber = 1, CreatedAt = now, UpdatedAt = now,
            Revisions =
            [
                new MovieTimelineRevision
                {
                    Id = revisionId, MovieTimelineId = timelineId, RevisionNumber = 1, Status = MovieTimelineRevisionStatuses.Draft,
                    CreatedByUserId = userId, CreatedAt = now, UpdatedAt = now,
                    Tracks =
                    [
                        new MovieTimelineTrack
                        {
                            Id = trackId, MovieTimelineRevisionId = revisionId, TrackNumber = 1, Kind = MovieTimelineTrackKinds.Video,
                            Items = withNeighbors
                                ? [
                                    new MovieTimelineItem { Id = beforeNeighborItemId, MovieTimelineTrackId = trackId, Sequence = 0, Kind = MovieTimelineItemKinds.VisualTake, SourceTakeId = takeId, TimelineInMilliseconds = 0, TimelineOutMilliseconds = 1_000, SourceInMilliseconds = 0, SourceOutMilliseconds = 1_000, DurationMilliseconds = 1_000, CreatedAt = now, UpdatedAt = now },
                                    new MovieTimelineItem { Id = afterNeighborItemId, MovieTimelineTrackId = trackId, Sequence = 1, Kind = MovieTimelineItemKinds.VisualTake, SourceTakeId = takeId, TimelineInMilliseconds = 2_000, TimelineOutMilliseconds = 3_000, SourceInMilliseconds = 0, SourceOutMilliseconds = 1_000, DurationMilliseconds = 1_000, CreatedAt = now, UpdatedAt = now },
                                ]
                                : segmentedGap
                                    ? [
                                        new MovieTimelineItem { Id = gapItemId, MovieTimelineTrackId = trackId, Sequence = 0, Kind = MovieTimelineItemKinds.Gap, TimelineInMilliseconds = 0, TimelineOutMilliseconds = 500, DurationMilliseconds = 500, CreatedAt = now, UpdatedAt = now },
                                        new MovieTimelineItem { Id = adjacentGapItemId, MovieTimelineTrackId = trackId, Sequence = 1, Kind = MovieTimelineItemKinds.Gap, TimelineInMilliseconds = 500, TimelineOutMilliseconds = 1_000, DurationMilliseconds = 500, CreatedAt = now, UpdatedAt = now },
                                    ]
                                    : [new MovieTimelineItem { Id = gapItemId, MovieTimelineTrackId = trackId, Sequence = 0, Kind = MovieTimelineItemKinds.Gap, TimelineInMilliseconds = 0, TimelineOutMilliseconds = gapDurationMilliseconds, DurationMilliseconds = gapDurationMilliseconds, CreatedAt = now, UpdatedAt = now }],
                        },
                    ],
                },
            ],
        });
        await db.SaveChangesAsync();
        var timelineEntity = await db.MovieTimelines.SingleAsync(item => item.Id == timelineId);
        timelineEntity.CurrentRevisionId = revisionId;
        var beforeShotId = withNeighbors ? (Guid?)shotId : null;
        var afterShotId = withNeighbors ? (Guid?)shotId : null;
        var continuityAnchor = JsonSerializer.Serialize(new { beforeShotId, afterShotId, anchorShotId = shotId, sceneId, locationSet = (string?)null, continuityReferences = (string?)null, visualContinuityNotes = (string?)null });
        var screenDirectionAnchor = JsonSerializer.Serialize(new { beforeShotId, afterShotId, anchorShotId = shotId, screenDirection = (string?)null });
        db.MovieShots.Single(item => item.Id == shotId).SelectedTakeId = takeId;
        db.MovieMissingInsertDecisions.Add(new MovieMissingInsertDecision
        {
            Id = decisionId, MovieProjectId = movieId, ProposalId = Guid.NewGuid(), GapId = Guid.NewGuid(), TimelineRevisionId = revisionId, TimelineRevisionNumber = 1,
            TrackId = trackId, BeforeTimelineItemId = withNeighbors ? beforeNeighborItemId : null,
            AfterTimelineItemId = withNeighbors ? afterNeighborItemId : segmentedGap ? adjacentGapItemId : gapItemId,
            TimelineInMilliseconds = withNeighbors ? 1_000 : 0, TimelineOutMilliseconds = withNeighbors ? 2_000 : gapDurationMilliseconds, BeforeShotId = beforeShotId, AfterShotId = afterShotId, SceneId = sceneId,
            AnchorShotId = shotId, AnchorTakeId = takeId, AnchorSelectId = sourceSelectId,
            SelectedTakeId = takeId, SelectedSelectId = sourceSelectId, ProductionKitHash = "kit-hash", ContractVersion = MovieMissingInsertPlanner.ContractVersion,
            InsertType = MovieMissingInsertProposalTypes.Detail, DurationMilliseconds = proposalDurationMilliseconds, Description = "Bounded", Purpose = "Bounded", ProposalGroundingJson = "{}",
            ContinuityAnchorJson = continuityAnchor, ScreenDirectionAnchorJson = screenDirectionAnchor, Status = MovieMissingInsertDecisionStatuses.Approved, CreatedByUserId = userId, CreatedAt = now,
        });
        await db.SaveChangesAsync();
        return new ApplyFixture(userId, movieId, sceneId, shotId, decisionId, revisionId, trackId, takeId, beforeNeighborItemId, afterNeighborItemId, sourceSelectId);
    }

    private static async Task<StoryFixture> SeedApprovedStoryAsync(TaslimDbContext db, ApplyFixture fixture)
    {
        var storyId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        db.MovieStories.Add(new MovieStory
        {
            Id = storyId, MovieProjectId = fixture.MovieId, WorkspaceId = await db.MovieProjects.Where(item => item.Id == fixture.MovieId)
                .Select(item => item.WorkspaceId).SingleAsync(), CreatedByUserId = fixture.UserId,
            ApprovalState = MovieStoryApprovalStates.Approved, CurrentRevisionId = revisionId, ApprovedRevisionId = revisionId,
            CreatedAt = now, UpdatedAt = now,
            Revisions =
            [
                new MovieStoryRevision
                {
                    Id = revisionId, CreatedByUserId = fixture.UserId, RevisionNumber = 1,
                    Premise = "A bounded premise.", Logline = "A bounded logline.", Synopsis = "A bounded synopsis.", Treatment = "A bounded treatment.",
                    Status = MovieStoryRevisionStatuses.Approved, Authorship = MovieStoryAuthorship.Human,
                    CreatedAt = now, UpdatedAt = now, SubmittedAt = now, ApprovedAt = now, ApprovedByUserId = fixture.UserId,
                },
            ],
        });
        var decision = await db.MovieMissingInsertDecisions.SingleAsync(item => item.Id == fixture.DecisionId);
        decision.ApprovedStoryRevisionId = revisionId;
        await db.SaveChangesAsync();
        return new StoryFixture(storyId, revisionId);
    }

    private static void AddEditor(TaslimDbContext db, Guid workspaceId, Guid movieProjectId, Guid userId, string username)
    {
        var now = DateTime.UtcNow;
        var userName = $"{username}-{userId:N}";
        db.Users.Add(new ApplicationUser
        {
            Id = userId, UserName = userName, NormalizedUserName = userName.ToUpperInvariant(),
            DisplayName = username, CreatedAt = now, UpdatedAt = now,
        });
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Member, JoinedAt = now,
        });
        db.MovieTeamMembers.Add(new MovieTeamMember
        {
            Id = Guid.NewGuid(), MovieProjectId = movieProjectId, UserId = userId,
            Role = MovieTeamRoles.Editor, IsProjectOwner = false, CreatedAt = now, UpdatedAt = now,
        });
    }

    private static async Task<Guid> AdvanceApprovedStoryAsync(TaslimDbContext db, StoryFixture fixture, Guid userId)
    {
        var story = await db.MovieStories.SingleAsync(item => item.Id == fixture.StoryId);
        var previous = await db.MovieStoryRevisions.SingleAsync(item => item.Id == fixture.ApprovedRevisionId);
        var revisionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        previous.Status = MovieStoryRevisionStatuses.Superseded;
        story.CurrentRevisionId = revisionId;
        story.ApprovedRevisionId = revisionId;
        story.UpdatedAt = now;
        db.MovieStoryRevisions.Add(new MovieStoryRevision
        {
            Id = revisionId, MovieStoryId = story.Id, ParentRevisionId = previous.Id, CreatedByUserId = userId, RevisionNumber = 2,
            Premise = "An advanced premise.", Logline = "An advanced logline.", Synopsis = "An advanced synopsis.", Treatment = "An advanced treatment.",
            Status = MovieStoryRevisionStatuses.Approved, Authorship = MovieStoryAuthorship.Human,
            CreatedAt = now, UpdatedAt = now, SubmittedAt = now, ApprovedAt = now, ApprovedByUserId = userId,
        });
        await db.SaveChangesAsync();
        return revisionId;
    }

    private sealed record ApplyFixture(Guid UserId, Guid MovieId, Guid SceneId, Guid ShotId, Guid DecisionId, Guid RevisionId, Guid TrackId, Guid TakeId, Guid BeforeNeighborItemId, Guid AfterNeighborItemId, Guid? SelectId);
    private sealed record StoryFixture(Guid StoryId, Guid ApprovedRevisionId);

    private sealed class HoldStoryRowLockInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource StoryRowLocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStoryRow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (IsStoryRowLock(command))
            {
                StoryRowLocked.TrySetResult();
                await ReleaseStoryRow.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return result;
        }
    }

    private sealed class ObserveStoryRowLockInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource StoryLockAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StoryRowLocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (IsStoryRowLock(command)) StoryLockAttempted.TrySetResult();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (IsStoryRowLock(command)) StoryRowLocked.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private static bool IsStoryRowLock(DbCommand command) =>
        command.CommandText.Contains("FROM \"MovieStories\"", StringComparison.Ordinal)
        && command.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase);

    private sealed class StaticReferencePackageService(Guid movieProjectId, Guid sceneId, Guid shotId, string packageHash) : IMovieProductionReferencePackageService
    {
        public Task<MovieProductionReferencePackageDto?> GetForShotAsync(Guid userId, Guid requestedShotId, CancellationToken cancellationToken = default) =>
            Task.FromResult<MovieProductionReferencePackageDto?>(requestedShotId == shotId
                ? new MovieProductionReferencePackageDto(1, movieProjectId, sceneId, shotId, packageHash, DateTime.UtcNow, null!, null!, [], [], null!, [], [], null, [], [])
                : null);
    }

    private sealed class BlockingTimelineService : IMovieTimelineService
    {
        private int calls;
        public int CallCount => Volatile.Read(ref calls);
        public Guid AppliedRevisionId { get; } = Guid.NewGuid();
        public TaskCompletionSource<bool> FirstCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> SecondCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseFirstCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<MovieTimelineRevisionDto?> CreateRevisionAsync(Guid userId, Guid movieProjectId, MovieTimelineRevisionRequest request, CancellationToken cancellationToken, bool requireCurrentRevision = false)
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                FirstCallStarted.TrySetResult(true);
                await ReleaseFirstCall.Task.WaitAsync(cancellationToken);
            }
            else SecondCallStarted.TrySetResult(true);
            return new MovieTimelineRevisionDto(AppliedRevisionId, movieProjectId, 2, request.BaseRevisionId, MovieTimelineRevisionStatuses.Draft, request.Label, request.ChangeSummary, 1_000, DateTime.UtcNow, DateTime.UtcNow, null, null, []);
        }

        public Task<MovieTimelineDto?> GetAsync(Guid userId, Guid movieProjectId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MovieTimelineTrackDto?> AddTrackAsync(Guid userId, Guid revisionId, MovieTimelineTrackRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MovieTimelineItemDto?> AddItemAsync(Guid userId, Guid trackId, MovieTimelineItemRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MovieTimelineRevisionDto?> LockRevisionAsync(Guid userId, Guid revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MovieTimelineRevisionDto?> ApplyTransitionEditAsync(Guid userId, Guid movieProjectId, Taslim.Api.Contracts.MovieTimelineTransitionEditRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static async Task<Fixture> SeedProjectAsync(TaslimDbContext db)
    {
        db.Database.EnsureCreated();
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = userId, UserName = "decision-owner", NormalizedUserName = "DECISION-OWNER", DisplayName = "Decision Owner", CreatedAt = now, UpdatedAt = now });
        db.Workspaces.Add(new Workspace { Id = workspaceId, Name = "Decision Workspace", Slug = $"decision-{Guid.NewGuid():N}", Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Owner, JoinedAt = now });
        db.MovieProjects.Add(new MovieProject { Id = movieId, WorkspaceId = workspaceId, CreatedByUserId = userId, Title = "Decision Movie", Description = "Decision fixture", DurationSeconds = 30, CreatedAt = now, UpdatedAt = now, Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now } });
        db.MovieTeamMembers.Add(new MovieTeamMember { Id = Guid.NewGuid(), MovieProjectId = movieId, UserId = userId, Role = MovieTeamRoles.Producer, IsProjectOwner = true, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return new Fixture(userId, movieId);
    }

    private sealed record Fixture(Guid UserId, Guid MovieId);
}
