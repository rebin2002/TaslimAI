using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Real PostgreSQL tests for the approved-render HTTP workflow. The API uses its normal
/// controllers/services and a fake provider, while the worker is disabled so no provider
/// work can run. Each test owns a temporary schema in the local/CI test database.
/// </summary>
public sealed class ApprovedMovieRenderPersistencePostgresTests
{
    [DisposablePostgresFact]
    public async Task Queue_observes_durable_approved_links_and_same_key_replay_reuses_the_render()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var key = $"approved-render-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/production/render";
        var payload = ConfirmedPayload(fixture, priceIntent, "Queue-observed render");

        var first = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, path, payload, idempotencyKey: key);
        var replay = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, path, payload, idempotencyKey: key);

        Assert.Equal(GenerationJobStatus.Queued.ToString(), first.Job.Status);
        Assert.Equal(first.Job.Id, replay.Job.Id);
        Assert.Equal(first.ClipId, replay.ClipId);
        Assert.Equal(first.Version.Id, replay.Version.Id);
        var queueObservation = Assert.Single(probe.QueueObservations);
        Assert.Equal(first.Job.Id, queueObservation.JobId);
        Assert.Equal(GenerationJobStatus.Pending, queueObservation.StatusAtQueueCall);
        Assert.True(queueObservation.HasCompleteDurableLinks);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == key));
        Assert.Equal(1, await db.MovieClips.CountAsync(item => item.MovieProjectId == fixture.MovieProjectId));
        Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieShotId == fixture.Shot.Id));
        Assert.Equal(1, await db.MovieProductionVersions.CountAsync(item => item.GenerationJobId == first.Job.Id
            && item.Stage == MovieProductionStages.ProductionRender));
        Assert.Equal(1, await db.MovieProductionStageTransitions.CountAsync(item => item.GenerationJobId == first.Job.Id));
        Assert.Equal(1, await db.UsageTransactions.CountAsync(item => item.RequestId == $"generation:{first.Job.Id:N}"));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Concurrent_same_key_requests_publish_one_render_and_delete_the_loser_clip_and_snapshot()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        probe.ArmSameKeyJobInsertGate();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var key = $"approved-render-race-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/production/render";
        var payload = ConfirmedPayload(fixture, priceIntent, "Concurrent equivalent render");

        var firstTask = MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, payload, idempotencyKey: key);
        var secondTask = MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, payload, idempotencyKey: key);
        await probe.BothJobInsertContendersArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using var firstResponse = await firstTask.WaitAsync(TimeSpan.FromSeconds(60));
        using var secondResponse = await secondTask.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, secondResponse.StatusCode);
        var first = (await firstResponse.Content.ReadFromJsonAsync<MovieProductionRenderResponse>())!;
        var second = (await secondResponse.Content.ReadFromJsonAsync<MovieProductionRenderResponse>())!;
        Assert.Equal(first.Job.Id, second.Job.Id);
        Assert.Equal(first.ClipId, second.ClipId);
        Assert.Equal(first.Version.Id, second.Version.Id);
        Assert.Equal(2, probe.JobInsertGateArrivals);
        Assert.Single(probe.QueueObservations);
        Assert.True(Assert.Single(probe.QueueObservations).HasCompleteDurableLinks);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == key));
        Assert.Equal(1, await db.MovieClips.CountAsync(item => item.MovieProjectId == fixture.MovieProjectId));
        Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieShotId == fixture.Shot.Id));
        Assert.Equal(1, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == fixture.Shot.Id
            && item.Stage == MovieProductionStages.ProductionRender));
        Assert.Equal(1, await db.MovieProductionStageTransitions.CountAsync(item => item.MovieShotId == fixture.Shot.Id
            && item.ToStage == MovieProductionStages.ProductionRender));
        Assert.Equal(1, await db.UsageTransactions.CountAsync(item => item.RequestId == $"generation:{first.Job.Id:N}"));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Cancellation_after_pending_commit_but_before_publication_preserves_atomic_links_without_queue_publication()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        probe.ArmPauseAfterPendingCommit();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var key = $"approved-render-cancel-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/production/render";
        var renderTask = MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, path, ConfirmedPayload(fixture, priceIntent, "Cancel before publish"), idempotencyKey: key);

        var pendingJobId = await probe.PendingCommitPaused.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using var cancellation = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/generation/jobs/{pendingJobId}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancellation.StatusCode);
        probe.ReleasePendingCommitPause();
        var render = await renderTask.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), render.Job.Status);
        Assert.Empty(probe.QueueObservations);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == pendingJobId);
        var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.GenerationJobId == pendingJobId);
        Assert.Equal(GenerationJobStatus.Cancelled, job.Status);
        Assert.Equal(MovieClipStatuses.Cancelled, clip.Status);
        Assert.Equal(1, await db.MovieProductionVersions.CountAsync(item => item.GenerationJobId == pendingJobId
            && item.Stage == MovieProductionStages.ProductionRender));
        Assert.Equal(1, await db.MovieProductionStageTransitions.CountAsync(item => item.GenerationJobId == pendingJobId));
        Assert.Equal(1, await db.UsageTransactions.CountAsync(item => item.RequestId == $"generation:{pendingJobId:N}"));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Unknown_movie_pricing_returns_validation_and_cleans_provisional_render_rows()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        using (var pricingScope = factory.Services.CreateScope())
        {
            var pricingDb = pricingScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await pricingDb.ProviderCapabilityPricings
                .Where(item => item.CapabilityKey == "movie.video" && item.ProviderKey == "fake-movie")
                .ExecuteDeleteAsync();
        }

        var unavailablePreflight = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{fixture.Shot.Id}/production/preflight?sourceVersionId={fixture.Source.Id}&targetResolution=1080p&qualityTier=Standard&confirmationAccepted=true");
        Assert.NotNull(unavailablePreflight);
        Assert.False(unavailablePreflight!.CanProceed);
        Assert.Equal("MOVIE_PRODUCTION_PRICE_UNAVAILABLE", unavailablePreflight.RejectionCode);
        Assert.Null(unavailablePreflight.PriceIntent);

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client,
            HttpMethod.Post,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/production/render",
            ConfirmedPayload(fixture, priceIntent, "Unknown-price render"),
            idempotencyKey: $"approved-render-unknown-price-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("MOVIE_PRODUCTION_QUOTE_STALE", body.RootElement.GetProperty("error").GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MovieClips.AsNoTracking().Where(item => item.MovieProjectId == fixture.MovieProjectId).ToListAsync());
        Assert.Equal(snapshotsBefore, await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieShotId == fixture.Shot.Id));
        Assert.Empty(await db.MovieProductionVersions.AsNoTracking().Where(item => item.MovieShotId == fixture.Shot.Id
            && item.Stage == MovieProductionStages.ProductionRender).ToListAsync());
        Assert.Empty(await db.MovieProductionStageTransitions.AsNoTracking().Where(item => item.MovieShotId == fixture.Shot.Id
            && item.ToStage == MovieProductionStages.ProductionRender).ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().ToListAsync());
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Approved_render_retry_route_creates_new_version_and_transition_with_retry_lineage()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var originalKey = $"approved-render-retry-source-{Guid.NewGuid():N}";
        var renderPath = $"/api/movie-studio/shots/{fixture.Shot.Id}/production/render";
        var original = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(client, renderPath,
            ConfirmedPayload(fixture, priceIntent, "Retryable render"), idempotencyKey: originalKey);
        using (var failScope = factory.Services.CreateScope())
        {
            var seedDb = failScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await seedDb.GenerationJobs.Where(item => item.Id == original.Job.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, GenerationJobStatus.Failed));
            await seedDb.MovieClips.Where(item => item.Id == original.ClipId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieClipStatuses.Failed));
        }

        var retryKey = $"approved-render-retry-{Guid.NewGuid():N}";
        using var retryResponse = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/generation/jobs/{original.Job.Id}/retry", null, idempotencyKey: retryKey);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);
        var retryDto = (await retryResponse.Content.ReadFromJsonAsync<GenerationJobDto>())!;
        using var retryReplayResponse = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/generation/jobs/{original.Job.Id}/retry", null, idempotencyKey: retryKey);
        Assert.Equal(HttpStatusCode.Accepted, retryReplayResponse.StatusCode);
        var retryReplayDto = (await retryReplayResponse.Content.ReadFromJsonAsync<GenerationJobDto>())!;
        Assert.Equal(retryDto.Id, retryReplayDto.Id);

        var otherOriginal = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(client, renderPath,
            ConfirmedPayload(fixture, priceIntent, "Different retry source"),
            idempotencyKey: $"approved-render-retry-other-source-{Guid.NewGuid():N}");
        using (var failOtherScope = factory.Services.CreateScope())
        {
            var seedDb = failOtherScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await seedDb.GenerationJobs.Where(item => item.Id == otherOriginal.Job.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, GenerationJobStatus.Failed));
            await seedDb.MovieClips.Where(item => item.Id == otherOriginal.ClipId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieClipStatuses.Failed));
        }
        using (var mismatchedRetry = await MovieOperationalFixtures.SendWithCsrfAsync(
                   client, HttpMethod.Post, $"/api/generation/jobs/{otherOriginal.Job.Id}/retry", null, idempotencyKey: retryKey))
        {
            Assert.Equal(HttpStatusCode.BadRequest, mismatchedRetry.StatusCode);
            using var body = JsonDocument.Parse(await mismatchedRetry.Content.ReadAsStringAsync());
            Assert.Equal("IDEMPOTENCY_KEY_REUSED", body.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var retry = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == retryDto.Id);
        var originalJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == original.Job.Id);
        var originalInput = JsonSerializer.Deserialize<MovieGenerationInput>(originalJob.InputJson)!;
        var retryInput = JsonSerializer.Deserialize<MovieGenerationInput>(retry.InputJson)!;
        Assert.Equal(original.Job.Id, retry.RetryOfJobId);
        Assert.Equal(1, retry.RetryCount);
        Assert.Equal(GenerationJobStatus.Queued, retry.Status);
        Assert.False(string.IsNullOrWhiteSpace(originalInput.QuoteFingerprint));
        Assert.Equal(originalInput.QuoteFingerprint, retryInput.QuoteFingerprint);
        Assert.NotEqual(originalInput.MovieClipId, retryInput.MovieClipId);
        Assert.Equal(ComputeExpectedPendingFingerprint(retry), retry.RequestFingerprint);
        Assert.Equal(1, await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == retryKey));
        Assert.Equal(3, await db.MovieClips.CountAsync(item => item.MovieProjectId == fixture.MovieProjectId));
        Assert.Equal(3, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == fixture.Shot.Id
            && item.Stage == MovieProductionStages.ProductionRender));
        Assert.Equal(1, await db.MovieProductionVersions.CountAsync(item => item.GenerationJobId == retry.Id
            && item.SourceVersionId == fixture.Source.Id && item.Status == MovieProductionVersionStatuses.PendingApproval));
        Assert.Equal(snapshotsBefore + 3, await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieShotId == fixture.Shot.Id));
        Assert.Equal(1, await db.MovieProductionStageTransitions.CountAsync(item => item.GenerationJobId == retry.Id
            && item.SourceVersionId == fixture.Source.Id && item.ToStage == MovieProductionStages.ProductionRender));
        Assert.Equal(1, await db.UsageTransactions.CountAsync(item => item.RequestId == $"generation:{retry.Id:N}"));
        Assert.True(probe.QueueObservations.All(item => item.HasCompleteDurableLinks));

        var genericRetry = await Assert.ThrowsAsync<GenerationJobValidationException>(() =>
            scope.ServiceProvider.GetRequiredService<IGenerationJobService>().RetryAsync(
                fixture.Owner.User.Id, original.Job.Id, idempotencyKey: $"generic-render-retry-{Guid.NewGuid():N}"));
        Assert.Equal("MOVIE_JOB_TARGET_INVALID", genericRetry.Code);
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Lost_pending_job_commit_ack_is_resolved_by_durable_readback_before_publication()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        probe.ArmLostPendingCommitAcknowledgement();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var key = $"approved-render-commit-ack-{Guid.NewGuid():N}";
        var response = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, $"/api/movie-studio/shots/{fixture.Shot.Id}/production/render",
            ConfirmedPayload(fixture, priceIntent, "Commit ack recovery"), idempotencyKey: key);

        Assert.True(probe.PendingCommitAcknowledgementLost.Task.IsCompletedSuccessfully);
        Assert.Equal(GenerationJobStatus.Queued.ToString(), response.Job.Status);
        var queueObservation = Assert.Single(probe.QueueObservations);
        Assert.True(queueObservation.HasCompleteDurableLinks);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == key));
        Assert.Equal(response.Job.Id, (await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == response.ClipId)).GenerationJobId);
        Assert.Equal(1, await db.MovieProductionVersions.CountAsync(item => item.GenerationJobId == response.Job.Id
            && item.Stage == MovieProductionStages.ProductionRender));
        Assert.Equal(1, await db.MovieProductionStageTransitions.CountAsync(item => item.GenerationJobId == response.Job.Id));
        Assert.Equal(1, await db.UsageTransactions.CountAsync(item => item.RequestId == $"generation:{response.Job.Id:N}"));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    private static async Task<MovieProductionPriceIntentDto> GetPriceIntentAsync(
        HttpClient client,
        ApprovedRenderFixture fixture)
    {
        var preflight = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{fixture.Shot.Id}/production/preflight?sourceVersionId={fixture.Source.Id}&targetResolution=1080p&qualityTier=Standard&confirmationAccepted=true");
        Assert.NotNull(preflight);
        Assert.True(preflight!.CanProceed, preflight.RejectionMessage);
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(preflight.PriceIntent);
        Assert.True(priceIntent.ExpectedMaximumAmountUsd > 0m);
        Assert.False(string.IsNullOrWhiteSpace(priceIntent.QuoteFingerprint));
        return priceIntent;
    }

    private static object ConfirmedPayload(
        ApprovedRenderFixture fixture,
        MovieProductionPriceIntentDto priceIntent,
        string label) => new
    {
        sourceVersionId = fixture.Source.Id,
        label,
        targetResolution = "1080p",
        qualityTier = "Standard",
        confirmationAccepted = true,
        expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
        expectedQuoteFingerprint = priceIntent.QuoteFingerprint,
    };

    private static async Task<ApprovedRenderFixture> CreateApprovedMotionSourceAsync(
        HttpClient client,
        ApprovedRenderPostgresApiFactory factory)
    {
        using (var pricingScope = factory.Services.CreateScope())
        {
            var db = pricingScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await MovieOperationalFixtures.AddMoviePricingRouteAsync(
                db, "fake-movie", "fake-model", 0.0001m, 0.0002m, 0.00001m, 0.00002m);
        }

        var owner = await MovieOperationalFixtures.RegisterAsync(client, $"Approved render owner {Guid.NewGuid():N}");
        var project = await MovieOperationalFixtures.PostAsync<MovieStudioProjectResponse>(client, "/api/movie-studio/projects", new
        {
            workspaceId = owner.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "PostgreSQL approved render",
            description = "Provider-free approved-render persistence test.",
            durationSeconds = 24,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await MovieOperationalFixtures.PostAsync<MovieSceneDto>(client,
            $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Opening", summary = "A synthetic opening." });
        var shot = await MovieOperationalFixtures.PostAsync<MovieShotDto>(client,
            $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A fixed synthetic test shot." });
        var storyboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/versions",
            new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        _ = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true, reason = "Synthetic storyboard approval." });

        var fileId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var now = DateTime.UtcNow;
            db.StoredFiles.Add(new StoredFile
            {
                Id = fileId,
                WorkspaceId = owner.PersonalWorkspace.Id,
                UserId = owner.User.Id,
                OriginalFileName = "synthetic-keyframe.png",
                StoredFileName = "synthetic-keyframe.png",
                ContentType = "image/png",
                Extension = ".png",
                SizeBytes = 128,
                StorageProvider = FileStorageProviders.Local,
                StorageKey = $"test/{fileId:N}",
                Status = StoredFileStatus.Ready,
                CreatedAt = now,
                ProcessedAt = now,
                TextExtractionStatus = FileExtractionStatus.NotApplicable,
            });
            db.Assets.Add(new Asset
            {
                Id = assetId,
                WorkspaceId = owner.PersonalWorkspace.Id,
                CreatedByUserId = owner.User.Id,
                StoredFileId = fileId,
                Name = "Synthetic keyframe asset",
                AssetType = AssetTypes.Image,
                MimeType = "image/png",
                Status = AssetStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = storyboard.Id, compositionJson = "{\"frame\":\"keyframe\"}", assetId });
        _ = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true, reason = "Synthetic keyframe approval." });
        var motion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/motion-preview", new { sourceVersionId = keyframe.Id });
        var approvedMotion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true, reason = "Synthetic motion approval." });
        return new(owner, project.Project.Id, shot, approvedMotion);
    }

    private static async Task<bool> HasCompleteDurableLinksAsync(TaslimDbContext db, GenerationJob job)
    {
        if (!job.InputJson.Contains("approved-movie-production/v1", StringComparison.Ordinal)) return false;
        MovieGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
        catch (JsonException) { return false; }
        if (input is null || !input.MovieSceneId.HasValue || !input.MovieShotId.HasValue
            || !input.SourceProductionVersionId.HasValue || input.MovieClipId == Guid.Empty) return false;
        var clip = await db.MovieClips.AsNoTracking().AnyAsync(item => item.Id == input.MovieClipId
            && item.GenerationJobId == job.Id && item.MovieProjectId == input.MovieProjectId
            && item.MovieSceneId == input.MovieSceneId && item.MovieShotId == input.MovieShotId
            && item.MovieProject.WorkspaceId == job.WorkspaceId && item.MovieProject.ProjectId == job.ProjectId);
        if (!clip) return false;
        var source = await db.MovieProductionVersions.AsNoTracking().AnyAsync(item => item.Id == input.SourceProductionVersionId
            && item.MovieShotId == input.MovieShotId && item.Status == MovieProductionVersionStatuses.Approved);
        if (!source) return false;
        var versions = await db.MovieProductionVersions.AsNoTracking().Where(item => item.GenerationJobId == job.Id
            && item.MovieShotId == input.MovieShotId && item.SourceVersionId == input.SourceProductionVersionId
            && item.Stage == MovieProductionStages.ProductionRender
            && item.Status == MovieProductionVersionStatuses.PendingApproval
            && item.CreatedByUserId == job.CreatedByUserId).Select(item => item.Id).Take(2).ToListAsync();
        if (versions.Count != 1) return false;
        var fromStage = await db.MovieShots.AsNoTracking().Where(item => item.Id == input.MovieShotId)
            .Select(item => item.ProductionStage).SingleOrDefaultAsync();
        return !string.IsNullOrWhiteSpace(fromStage) && await db.MovieProductionStageTransitions.AsNoTracking().AnyAsync(item =>
            item.GenerationJobId == job.Id && item.MovieShotId == input.MovieShotId
            && item.MovieProductionVersionId == versions[0] && item.SourceVersionId == input.SourceProductionVersionId
            && item.FromStage == fromStage && item.ToStage == MovieProductionStages.ProductionRender
            && item.EventType == "created" && item.ActorUserId == job.CreatedByUserId);
    }

    private static async Task<int> SnapshotCountAsync(ApprovedRenderPostgresApiFactory factory, Guid shotId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TaslimDbContext>()
            .MovieCharacterContinuitySnapshots.AsNoTracking().CountAsync(item => item.MovieShotId == shotId);
    }

    private static string ComputeExpectedPendingFingerprint(GenerationJob job)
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
            ConfirmationAccepted = false,
            InternalRetryOfJobId = job.RetryOfJobId,
        };
        var normalizedInput = GenerationJobPublicationContract.AddApprovedMovieProductionMarker(
            job.InputJson, normalizeMovieClipId: true);
        return GenerationJobService.ComputePendingMovieProductionFingerprint(
            request, job.JobType, job.Title, normalizedInput);
    }

    private sealed record ApprovedRenderFixture(
        AuthResponse Owner,
        Guid MovieProjectId,
        MovieShotDto Shot,
        MovieProductionVersionDto Source);

    private sealed record QueueObservation(Guid JobId, GenerationJobStatus StatusAtQueueCall, bool HasCompleteDurableLinks);

    private sealed class ApprovedRenderPostgresApiFactory(string connectionString, ApprovedRenderProbe probe)
        : MovieOperationalApiFactory
    {
        protected override bool WorkerEnabled => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddSingleton(probe);
                services.AddDbContext<TaslimDbContext>(options => options
                    .UseNpgsql(connectionString)
                    .AddInterceptors(probe.JobInsertGate, probe.CommandObserver, probe.TransactionObserver));
                services.RemoveAll<IGenerationJobQueue>();
                services.AddScoped<IGenerationJobQueue>(sp =>
                {
                    var db = sp.GetRequiredService<TaslimDbContext>();
                    return new ObservingGenerationJobQueue(db, new DatabaseGenerationJobQueue(db), probe);
                });
            });
        }
    }

    private sealed class ObservingGenerationJobQueue(
        TaslimDbContext db,
        IGenerationJobQueue inner,
        ApprovedRenderProbe probe) : IGenerationJobQueue
    {
        public async Task EnqueueAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId, cancellationToken);
            var complete = await HasCompleteDurableLinksAsync(db, job);
            probe.RecordQueueObservation(new QueueObservation(jobId, job.Status, complete));
            await inner.EnqueueAsync(jobId, cancellationToken);
        }
    }

    private sealed class ApprovedRenderProbe
    {
        private readonly ConcurrentQueue<QueueObservation> queueObservations = new();
        private readonly ConcurrentDictionary<DbTransaction, Guid> pendingJobInsertTransactions = new(ReferenceEqualityComparer.Instance);
        private readonly TaskCompletionSource<bool> allowSecondJobInsert = NewSignal<bool>();
        private readonly TaskCompletionSource<bool> bothJobInsertContendersArrived = NewSignal<bool>();
        private readonly TaskCompletionSource<Guid> pendingCommitPaused = NewSignal<Guid>();
        private readonly TaskCompletionSource<Guid> pendingCommitAcknowledgementLost = NewSignal<Guid>();
        private readonly TaskCompletionSource<bool> releasePendingCommitPause = NewSignal<bool>();
        private int raceGateArmed;
        private int raceGateArrivals;
        private int pauseAfterPendingCommitArmed;
        private int lostPendingCommitAckArmed;

        public IReadOnlyList<QueueObservation> QueueObservations => queueObservations.ToArray();
        public TaskCompletionSource<bool> BothJobInsertContendersArrived => bothJobInsertContendersArrived;
        public TaskCompletionSource<Guid> PendingCommitPaused => pendingCommitPaused;
        public TaskCompletionSource<Guid> PendingCommitAcknowledgementLost => pendingCommitAcknowledgementLost;
        public int JobInsertGateArrivals => Volatile.Read(ref raceGateArrivals);
        public ApprovedRenderJobInsertGate JobInsertGate { get; }
        public ApprovedRenderCommandObserver CommandObserver { get; }
        public ApprovedRenderTransactionObserver TransactionObserver { get; }

        public ApprovedRenderProbe()
        {
            JobInsertGate = new ApprovedRenderJobInsertGate(this);
            CommandObserver = new ApprovedRenderCommandObserver(this);
            TransactionObserver = new ApprovedRenderTransactionObserver(this);
        }

        public void ArmSameKeyJobInsertGate() => Volatile.Write(ref raceGateArmed, 1);
        public void ArmPauseAfterPendingCommit() => Volatile.Write(ref pauseAfterPendingCommitArmed, 1);
        public void ArmLostPendingCommitAcknowledgement() => Volatile.Write(ref lostPendingCommitAckArmed, 1);
        public void ReleasePendingCommitPause() => releasePendingCommitPause.TrySetResult(true);
        public void RecordQueueObservation(QueueObservation observation) => queueObservations.Enqueue(observation);

        private async ValueTask<InterceptionResult<int>> OnSavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref raceGateArmed) == 0 || !HasAddedApprovedRenderJob(eventData.Context)) return result;
            var arrival = Interlocked.Increment(ref raceGateArrivals);
            if (arrival == 1)
                await allowSecondJobInsert.Task.WaitAsync(cancellationToken);
            else if (arrival == 2)
            {
                bothJobInsertContendersArrived.TrySetResult(true);
                allowSecondJobInsert.TrySetResult(true);
            }
            return result;
        }

        private void ObserveCommand(DbCommand command, DbContext? context)
        {
            if (command.Transaction is null
                || !command.CommandText.Contains("INSERT INTO \"GenerationJobs\"", StringComparison.Ordinal)
                || !HasAddedApprovedRenderJob(context)) return;
            var job = context!.ChangeTracker.Entries<GenerationJob>()
                .First(entry => entry.State == EntityState.Added && IsApprovedRenderJob(entry.Entity)).Entity;
            pendingJobInsertTransactions[command.Transaction] = job.Id;
        }

        private async Task OnTransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData)
        {
            if (!pendingJobInsertTransactions.TryRemove(transaction, out var jobId)) return;
            if (Interlocked.Exchange(ref pauseAfterPendingCommitArmed, 0) == 1)
            {
                pendingCommitPaused.TrySetResult(jobId);
                await releasePendingCommitPause.Task;
            }
            if (Interlocked.Exchange(ref lostPendingCommitAckArmed, 0) == 1)
            {
                pendingCommitAcknowledgementLost.TrySetResult(jobId);
                throw new IOException("Synthetic approved-render pending-job commit acknowledgement loss.");
            }
        }

        private static bool HasAddedApprovedRenderJob(DbContext? context) =>
            context?.ChangeTracker.Entries<GenerationJob>().Any(entry => entry.State == EntityState.Added && IsApprovedRenderJob(entry.Entity)) == true;

        private static bool IsApprovedRenderJob(GenerationJob job) =>
            string.Equals(job.JobType, GenerationJobTypes.MovieClipGenerate, StringComparison.OrdinalIgnoreCase)
            && job.InputJson.Contains("approved-movie-production/v1", StringComparison.Ordinal);

        private static TaskCompletionSource<T> NewSignal<T>() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public sealed class ApprovedRenderJobInsertGate(ApprovedRenderProbe owner) : SaveChangesInterceptor
        {
            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default) =>
                owner.OnSavingChangesAsync(eventData, result, cancellationToken);
        }

        public sealed class ApprovedRenderCommandObserver(ApprovedRenderProbe owner) : DbCommandInterceptor
        {
            public override InterceptionResult<DbDataReader> ReaderExecuting(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
            {
                owner.ObserveCommand(command, eventData.Context);
                return result;
            }

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                owner.ObserveCommand(command, eventData.Context);
                return ValueTask.FromResult(result);
            }

            public override InterceptionResult<int> NonQueryExecuting(
                DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
            {
                owner.ObserveCommand(command, eventData.Context);
                return result;
            }

            public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                owner.ObserveCommand(command, eventData.Context);
                return ValueTask.FromResult(result);
            }
        }

        public sealed class ApprovedRenderTransactionObserver(ApprovedRenderProbe owner) : DbTransactionInterceptor
        {
            public override Task TransactionCommittedAsync(
                DbTransaction transaction,
                TransactionEndEventData eventData,
                CancellationToken cancellationToken = default) =>
                owner.OnTransactionCommittedAsync(transaction, eventData);
        }
    }

    private sealed class DisposableSchema(string adminConnectionString, string schemaName, string scopedConnectionString)
        : IAsyncDisposable
    {
        public string ScopedConnectionString { get; } = scopedConnectionString;

        public static async Task<DisposableSchema> CreateAsync()
        {
            var configured = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
            var schema = $"approved_render_{Guid.NewGuid():N}";
            await using (var admin = new NpgsqlConnection(configured))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE SCHEMA \"{schema}\"";
                await create.ExecuteNonQueryAsync();
            }

            var scoped = new NpgsqlConnectionStringBuilder(configured)
            {
                SearchPath = schema,
                Pooling = false,
            };
            try
            {
                await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>()
                    .UseNpgsql(scoped.ConnectionString)
                    .Options);
                // EnsureCreated is database-wide and may skip this schema when another test has tables in public.
                await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
                return new DisposableSchema(configured, schema, scoped.ConnectionString);
            }
            catch
            {
                await DropSchemaAsync(configured, schema);
                throw;
            }
        }

        public async ValueTask DisposeAsync() => await DropSchemaAsync(adminConnectionString, schemaName);

        private static async Task DropSchemaAsync(string connectionString, string schema)
        {
            await using var admin = new NpgsqlConnection(connectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }
}
