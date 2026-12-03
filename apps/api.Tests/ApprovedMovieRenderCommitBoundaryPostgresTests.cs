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
/// PostgreSQL transaction-boundary qualification for explicitly confirmed production renders.
/// Tests use a per-test schema in the CI-only taslim_tests database, fake providers, and a disabled worker.
/// </summary>
public sealed class ApprovedMovieRenderCommitBoundaryPostgresTests
{
    [DisposablePostgresFact]
    public async Task Concurrent_equal_same_key_requests_keep_one_exact_fingerprint_clip_and_snapshot()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        probe.ArmSameKeyJobInsertGate();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var quoteFingerprint = priceIntent.QuoteFingerprint;
        var idempotencyKey = $"approved-render-race-{Guid.NewGuid():N}";
        var path = RenderPath(fixture);
        var payload = ConfirmedPayload(fixture, priceIntent, "Concurrent equivalent render");

        var firstTask = MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, payload, idempotencyKey: idempotencyKey);
        var secondTask = MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, payload, idempotencyKey: idempotencyKey);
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
        var queueObservation = Assert.Single(probe.QueueObservations);
        Assert.Equal(GenerationJobStatus.Pending, queueObservation.StatusAtQueueCall);
        Assert.True(queueObservation.HasCompleteDurableLinks);

        var persisted = await AssertPersistedGraphAsync(
            factory, fixture, idempotencyKey, quoteFingerprint, snapshotsBefore, GenerationJobStatus.Queued);
        Assert.Equal(first.Job.Id, persisted.Id);
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Lost_pending_commit_ack_is_resolved_by_exact_durable_readback_before_publication()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        probe.ArmLostPendingCommitAcknowledgement();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var quoteFingerprint = priceIntent.QuoteFingerprint;
        var key = $"approved-render-pending-ack-{Guid.NewGuid():N}";

        var response = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, RenderPath(fixture), ConfirmedPayload(fixture, priceIntent, "Pending commit acknowledgement"),
            idempotencyKey: key);

        Assert.True(probe.PendingCommitAcknowledgementLost.Task.IsCompletedSuccessfully);
        Assert.Equal(GenerationJobStatus.Queued.ToString(), response.Job.Status);
        var queueObservation = Assert.Single(probe.QueueObservations);
        Assert.Equal(response.Job.Id, queueObservation.JobId);
        Assert.Equal(GenerationJobStatus.Pending, queueObservation.StatusAtQueueCall);
        Assert.True(queueObservation.HasCompleteDurableLinks);
        var persisted = await AssertPersistedGraphAsync(
            factory, fixture, key, quoteFingerprint, snapshotsBefore, GenerationJobStatus.Queued);
        Assert.Equal(response.Job.Id, persisted.Id);
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Lost_publication_commit_ack_is_read_back_without_abort_or_second_dispatch()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        probe.ArmLostPublicationCommitAcknowledgement();
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var quoteFingerprint = priceIntent.QuoteFingerprint;
        var key = $"approved-render-publish-ack-{Guid.NewGuid():N}";
        var payload = ConfirmedPayload(fixture, priceIntent, "Publication commit acknowledgement");

        var response = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, RenderPath(fixture), payload, idempotencyKey: key);

        Assert.True(probe.PublicationCommitAcknowledgementLost.Task.IsCompletedSuccessfully);
        Assert.Equal(GenerationJobStatus.Queued.ToString(), response.Job.Status);
        Assert.Single(probe.QueueObservations);
        var persisted = await AssertPersistedGraphAsync(
            factory, fixture, key, quoteFingerprint, snapshotsBefore, GenerationJobStatus.Queued);
        Assert.Equal(response.Job.Id, persisted.Id);

        var replay = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, RenderPath(fixture), payload, idempotencyKey: key);
        Assert.Equal(response.Job.Id, replay.Job.Id);
        Assert.Single(probe.QueueObservations);
        Assert.Equal(snapshotsBefore + 1, await SnapshotCountAsync(factory, fixture.Shot.Id));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Unknown_pending_commit_readback_retains_graph_then_same_key_replay_publishes_once()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        probe.ArmLostPendingCommitAcknowledgement(failNextJobReadback: true);
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var quoteFingerprint = priceIntent.QuoteFingerprint;
        var key = $"approved-render-pending-unknown-{Guid.NewGuid():N}";
        var payload = ConfirmedPayload(fixture, priceIntent, "Unknown pending commit outcome");

        using var uncertain = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, RenderPath(fixture), payload, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.InternalServerError, uncertain.StatusCode);
        Assert.True(probe.PendingCommitAcknowledgementLost.Task.IsCompletedSuccessfully);
        Assert.Empty(probe.QueueObservations);

        var pending = await AssertPersistedGraphAsync(
            factory, fixture, key, quoteFingerprint, snapshotsBefore, GenerationJobStatus.Pending);
        Assert.Equal(0m, (await UsageForJobAsync(factory, pending.Id)).ChargedAmount);
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));

        var replay = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, RenderPath(fixture), payload, idempotencyKey: key);
        Assert.Equal(pending.Id, replay.Job.Id);
        Assert.Equal(GenerationJobStatus.Queued.ToString(), replay.Job.Status);
        Assert.Single(probe.QueueObservations);
        Assert.True(Assert.Single(probe.QueueObservations).HasCompleteDurableLinks);
        Assert.Equal(snapshotsBefore + 1, await SnapshotCountAsync(factory, fixture.Shot.Id));
        Assert.Equal(1, await UsageCountAsync(factory, pending.Id));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [DisposablePostgresFact]
    public async Task Unknown_publication_readback_never_aborts_or_requeues_the_committed_job()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ApprovedRenderProbe();
        probe.ArmLostPublicationCommitAcknowledgement(failNextJobReadback: true);
        using var factory = new ApprovedRenderPostgresApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedMotionSourceAsync(client, factory);
        var snapshotsBefore = await SnapshotCountAsync(factory, fixture.Shot.Id);
        var priceIntent = await GetPriceIntentAsync(client, fixture);
        var quoteFingerprint = priceIntent.QuoteFingerprint;
        var key = $"approved-render-publish-unknown-{Guid.NewGuid():N}";
        var payload = ConfirmedPayload(fixture, priceIntent, "Unknown publication outcome");

        using var uncertain = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, RenderPath(fixture), payload, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.InternalServerError, uncertain.StatusCode);
        Assert.True(probe.PublicationCommitAcknowledgementLost.Task.IsCompletedSuccessfully);
        Assert.Single(probe.QueueObservations);

        var queued = await AssertPersistedGraphAsync(
            factory, fixture, key, quoteFingerprint, snapshotsBefore, GenerationJobStatus.Queued);
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
        var replay = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, RenderPath(fixture), payload, idempotencyKey: key);
        Assert.Equal(queued.Id, replay.Job.Id);
        Assert.Single(probe.QueueObservations);
        Assert.Equal(snapshotsBefore + 1, await SnapshotCountAsync(factory, fixture.Shot.Id));
        Assert.Equal(1, await UsageCountAsync(factory, queued.Id));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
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

    private static string RenderPath(ApprovedRenderFixture fixture) =>
        $"/api/movie-studio/shots/{fixture.Shot.Id}/production/render";

    private static async Task<MovieProductionPriceIntentDto> GetPriceIntentAsync(HttpClient client, ApprovedRenderFixture fixture)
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

    private static async Task<GenerationJob> AssertPersistedGraphAsync(
        ApprovedRenderPostgresApiFactory factory,
        ApprovedRenderFixture fixture,
        string idempotencyKey,
        string expectedQuoteFingerprint,
        int snapshotsBefore,
        GenerationJobStatus expectedStatus)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.IdempotencyKey == idempotencyKey);
        Assert.Equal(expectedStatus, job.Status);
        Assert.Equal(1, await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == idempotencyKey));

        var input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson)!;
        Assert.Equal(expectedQuoteFingerprint, input.QuoteFingerprint);
        Assert.Equal("fake-movie", input.SelectedProviderKey);
        Assert.Equal("fake-model", input.SelectedProviderModelKey);
        Assert.Equal(64, expectedQuoteFingerprint.Length);
        Assert.Matches("^[0-9a-fA-F]{64}$", expectedQuoteFingerprint);
        Assert.Equal(ComputeExpectedPendingFingerprint(job), job.RequestFingerprint);

        var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.MovieProjectId == fixture.MovieProjectId);
        Assert.Equal(job.Id, clip.GenerationJobId);
        Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.AsNoTracking()
            .CountAsync(item => item.MovieShotId == fixture.Shot.Id));
        var snapshot = await db.MovieCharacterContinuitySnapshots.AsNoTracking()
            .SingleAsync(item => item.Id == clip.ContinuitySnapshotId);
        Assert.Equal(clip.ContinuitySnapshotVersion, snapshot.Version);
        Assert.Equal(clip.ContinuitySnapshotHash, snapshot.SnapshotHash);
        Assert.Equal(clip.ContinuitySnapshotJson, snapshot.SnapshotJson);

        var version = await db.MovieProductionVersions.AsNoTracking().SingleAsync(item =>
            item.GenerationJobId == job.Id && item.Stage == MovieProductionStages.ProductionRender);
        Assert.Equal(snapshot.Id, version.ContinuitySnapshotId);
        Assert.Equal(snapshot.Version, version.ContinuitySnapshotVersion);
        Assert.Equal(snapshot.SnapshotHash, version.ContinuitySnapshotHash);
        Assert.Equal(1, await db.MovieProductionStageTransitions.CountAsync(item => item.GenerationJobId == job.Id));
        Assert.True(await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(
            db, job, CancellationToken.None));

        var usage = await db.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == job.Id);
        Assert.Equal($"generation:{job.Id:N}", usage.RequestId);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);
        Assert.Equal(1, await UsageCountAsync(db, job.Id));
        return job;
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
            ConfirmationAccepted = true,
            InternalRetryOfJobId = job.RetryOfJobId,
        };
        var normalizedInput = GenerationJobPublicationContract.AddApprovedMovieProductionMarker(
            job.InputJson, normalizeMovieClipId: true);
        return GenerationJobService.ComputePendingMovieProductionFingerprint(
            request, job.JobType, job.Title, normalizedInput);
    }

    private static async Task<UsageTransaction> UsageForJobAsync(ApprovedRenderPostgresApiFactory factory, Guid jobId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TaslimDbContext>().UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == jobId);
    }

    private static async Task<int> UsageCountAsync(ApprovedRenderPostgresApiFactory factory, Guid jobId)
    {
        using var scope = factory.Services.CreateScope();
        return await UsageCountAsync(scope.ServiceProvider.GetRequiredService<TaslimDbContext>(), jobId);
    }

    private static Task<int> UsageCountAsync(TaslimDbContext db, Guid jobId) => db.UsageTransactions.AsNoTracking()
        .Where(item => item.GenerationJobId == jobId && item.RequestId == $"generation:{jobId:N}")
        .Take(2)
        .CountAsync();

    private static async Task<int> SnapshotCountAsync(ApprovedRenderPostgresApiFactory factory, Guid shotId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TaslimDbContext>()
            .MovieCharacterContinuitySnapshots.AsNoTracking().CountAsync(item => item.MovieShotId == shotId);
    }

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
            $"/api/movie-studio/production/versions/{storyboard.Id}/review",
            new { approve = true, reason = "Synthetic storyboard approval." });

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
            $"/api/movie-studio/production/versions/{keyframe.Id}/review",
            new { approve = true, reason = "Synthetic keyframe approval." });
        var motion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/motion-preview", new { sourceVersionId = keyframe.Id });
        var approvedMotion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{motion.Id}/review",
            new { approve = true, reason = "Synthetic motion approval." });
        return new(owner, project.Project.Id, shot, approvedMotion);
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
            var complete = await GenerationJobPublicationContract.HasDurableApprovedMovieLinksAsync(
                db, job, cancellationToken);
            probe.RecordQueueObservation(new QueueObservation(jobId, job.Status, complete));
            await inner.EnqueueAsync(jobId, cancellationToken);
        }
    }

    private sealed class ApprovedRenderProbe
    {
        private readonly ConcurrentQueue<QueueObservation> queueObservations = new();
        private readonly ConcurrentDictionary<DbTransaction, (Guid JobId, bool IsPublication)> transactions =
            new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<Guid, byte> committedApprovedJobs = new();
        private readonly TaskCompletionSource<bool> allowSecondJobInsert = NewSignal<bool>();
        private readonly TaskCompletionSource<bool> bothJobInsertContendersArrived = NewSignal<bool>();
        private readonly TaskCompletionSource<Guid> pendingCommitAcknowledgementLost = NewSignal<Guid>();
        private readonly TaskCompletionSource<Guid> publicationCommitAcknowledgementLost = NewSignal<Guid>();
        private int raceGateArmed;
        private int raceGateArrivals;
        private int lostPendingCommitAckArmed;
        private int lostPublicationCommitAckArmed;
        private int failNextJobReadbackAfterPendingCommit;
        private int failNextJobReadbackAfterPublicationCommit;
        private int failNextJobReadbackArmed;

        public IReadOnlyList<QueueObservation> QueueObservations => queueObservations.ToArray();
        public TaskCompletionSource<bool> BothJobInsertContendersArrived => bothJobInsertContendersArrived;
        public TaskCompletionSource<Guid> PendingCommitAcknowledgementLost => pendingCommitAcknowledgementLost;
        public TaskCompletionSource<Guid> PublicationCommitAcknowledgementLost => publicationCommitAcknowledgementLost;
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

        public void ArmLostPendingCommitAcknowledgement(bool failNextJobReadback = false)
        {
            Volatile.Write(ref lostPendingCommitAckArmed, 1);
            if (failNextJobReadback) Volatile.Write(ref failNextJobReadbackAfterPendingCommit, 1);
        }

        public void ArmLostPublicationCommitAcknowledgement(bool failNextJobReadback = false)
        {
            Volatile.Write(ref lostPublicationCommitAckArmed, 1);
            if (failNextJobReadback) Volatile.Write(ref failNextJobReadbackAfterPublicationCommit, 1);
        }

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
            if (command.Transaction is null) return;
            if (command.CommandText.Contains("INSERT INTO \"GenerationJobs\"", StringComparison.Ordinal)
                && HasAddedApprovedRenderJob(context))
            {
                var job = context!.ChangeTracker.Entries<GenerationJob>()
                    .First(entry => entry.State == EntityState.Added && IsApprovedRenderJob(entry.Entity)).Entity;
                transactions[command.Transaction] = (job.Id, false);
                return;
            }

            var sql = command.CommandText.TrimStart();
            if (!sql.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || !command.CommandText.Contains("\"GenerationJobs\"", StringComparison.Ordinal)
                || !command.CommandText.Contains("\"Status\"", StringComparison.Ordinal)) return;
            var jobId = command.Parameters.Cast<DbParameter>()
                .Select(parameter => parameter.Value)
                .Select(value => value is Guid id ? id : value is string text && Guid.TryParse(text, out var parsed) ? parsed : Guid.Empty)
                .FirstOrDefault(id => id != Guid.Empty && committedApprovedJobs.ContainsKey(id));
            if (jobId != Guid.Empty) transactions[command.Transaction] = (jobId, true);
        }

        private void MaybeFailNextJobReadback(DbCommand command)
        {
            if (Volatile.Read(ref failNextJobReadbackArmed) == 0
                || !command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                || !command.CommandText.Contains("\"GenerationJobs\"", StringComparison.Ordinal)) return;
            Interlocked.Exchange(ref failNextJobReadbackArmed, 0);
            throw new IOException("Synthetic approved-render durable read-back failure.");
        }

        private Task OnTransactionCommittedAsync(DbTransaction transaction)
        {
            if (!transactions.TryRemove(transaction, out var boundary)) return Task.CompletedTask;
            committedApprovedJobs.TryAdd(boundary.JobId, 0);
            if (!boundary.IsPublication && Interlocked.Exchange(ref lostPendingCommitAckArmed, 0) == 1)
            {
                if (Interlocked.Exchange(ref failNextJobReadbackAfterPendingCommit, 0) == 1)
                    Volatile.Write(ref failNextJobReadbackArmed, 1);
                pendingCommitAcknowledgementLost.TrySetResult(boundary.JobId);
                throw new IOException("Synthetic approved-render pending-job commit acknowledgement loss.");
            }
            if (boundary.IsPublication && Interlocked.Exchange(ref lostPublicationCommitAckArmed, 0) == 1)
            {
                if (Interlocked.Exchange(ref failNextJobReadbackAfterPublicationCommit, 0) == 1)
                    Volatile.Write(ref failNextJobReadbackArmed, 1);
                publicationCommitAcknowledgementLost.TrySetResult(boundary.JobId);
                throw new IOException("Synthetic approved-render publication commit acknowledgement loss.");
            }
            return Task.CompletedTask;
        }

        private static bool HasAddedApprovedRenderJob(DbContext? context) =>
            context?.ChangeTracker.Entries<GenerationJob>()
                .Any(entry => entry.State == EntityState.Added && IsApprovedRenderJob(entry.Entity)) == true;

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
                owner.MaybeFailNextJobReadback(command);
                owner.ObserveCommand(command, eventData.Context);
                return result;
            }

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                owner.MaybeFailNextJobReadback(command);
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
                CancellationToken cancellationToken = default) => owner.OnTransactionCommittedAsync(transaction);
        }
    }

    private sealed class DisposableSchema(string adminConnectionString, string schemaName, string scopedConnectionString)
        : IAsyncDisposable
    {
        public string ScopedConnectionString { get; } = scopedConnectionString;

        public static async Task<DisposableSchema> CreateAsync()
        {
            var configured = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
            var schema = $"approved_render_commit_{Guid.NewGuid():N}";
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
