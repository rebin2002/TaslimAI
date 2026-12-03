using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
/// Real-PostgreSQL, disposable-schema concurrency regressions for shot-execution
/// idempotency. All requests use synthetic identities and the worker is disabled;
/// no provider call or production data is involved.
/// </summary>
public sealed class MovieShotExecutionConcurrencyPostgresTests
{
    [DisposablePostgresFact]
    public async Task Concurrent_same_key_requests_return_the_same_complete_one_take_batch()
    {
        await AssertConcurrentReplayAsync(takeCount: 1);
    }

    [DisposablePostgresFact]
    public async Task Concurrent_same_key_requests_return_the_same_complete_multiple_take_batch()
    {
        await AssertConcurrentReplayAsync(takeCount: 3);
    }

    [DisposablePostgresFact]
    public async Task Concurrent_same_key_requests_complete_with_a_single_connection_pool()
    {
        await AssertConcurrentReplayAsync(takeCount: 1, maxPoolSize: 1, waitForConnectionOpening: true);
    }

    [DisposablePostgresFact]
    public async Task Busy_batch_returns_retryable_status_then_replays_the_original_generation()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ShotExecutionRaceProbe();
        using var factory = new ConcurrentMovieOperationalApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedShotAsync(client);
        var key = $"shot-busy-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/production/execute";
        var csrf = await ReadCsrfAsync(client);
        Task<HttpResponseMessage> Execute() => SendExecutionAsync(client, path, csrf, fixture.Keyframe.Id, 1, "Busy case", key);

        var original = Execute();
        try
        {
            await probe.FirstJobSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var busy = await Execute().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), busy.Headers.RetryAfter?.Delta);
            using var body = JsonDocument.Parse(await busy.Content.ReadAsStringAsync());
            Assert.Equal("SHOT_EXECUTION_BUSY", body.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(1, probe.JobSaveArrivals);
        }
        finally
        {
            probe.ReleaseFirstJobSave();
        }

        using var accepted = await original;
        using var replay = await Execute();
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        var canonical = (await accepted.Content.ReadFromJsonAsync<MovieShotExecutionResponse>())!;
        var retried = (await replay.Content.ReadFromJsonAsync<MovieShotExecutionResponse>())!;
        var candidate = Assert.Single(canonical.Candidates);
        var retriedCandidate = Assert.Single(retried.Candidates);
        Assert.Equal((candidate.GenerationJobId, candidate.TakeId, candidate.ClipId),
            (retriedCandidate.GenerationJobId, retriedCandidate.TakeId, retriedCandidate.ClipId));
        await AssertNoDuplicatePublicationAsync(factory, fixture.Shot.Id, [candidate.GenerationJobId], expectedCount: 1);
    }

    [DisposablePostgresFact]
    public async Task Concurrent_label_reuse_conflicts_but_display_edits_and_legacy_rows_keep_replays_compatible()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ShotExecutionRaceProbe();
        using var factory = new ConcurrentMovieOperationalApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedShotAsync(client);
        var key = $"shot-label-race-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/production/execute";
        var csrf = await ReadCsrfAsync(client);

        var originalTask = SendExecutionAsync(client, path, csrf, fixture.Keyframe.Id, 1, "  Original  ", key);
        await probe.FirstJobSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var conflictingTask = SendExecutionAsync(client, path, csrf, fixture.Keyframe.Id, 1, "Different", key);
        try
        {
            await probe.SecondLockAttempted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(1, probe.JobSaveArrivals);
        }
        finally
        {
            probe.ReleaseFirstJobSave();
        }

        using var originalResponse = await originalTask.WaitAsync(TimeSpan.FromSeconds(30));
        using var conflictingResponse = await conflictingTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.Accepted, originalResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, conflictingResponse.StatusCode);
        using (var body = JsonDocument.Parse(await conflictingResponse.Content.ReadAsStringAsync()))
            Assert.Equal("SHOT_EXECUTION_IDEMPOTENCY_REUSED", body.RootElement.GetProperty("error").GetProperty("code").GetString());
        var canonical = (await originalResponse.Content.ReadFromJsonAsync<MovieShotExecutionResponse>())!;
        Assert.Single(canonical.Candidates);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var take = await db.MovieTakes.SingleAsync(item => item.Id == canonical.Candidates[0].TakeId);
            using var metadata = JsonDocument.Parse(take.MetadataJson!);
            Assert.Equal("Original", metadata.RootElement.GetProperty("idempotencyLabel").GetString());
            take.Label = "Edited display label";
            await db.SaveChangesAsync();
        }

        // The mutable display label is not the original request intent.
        using (var editedReplay = await SendExecutionAsync(client, path, csrf, fixture.Keyframe.Id, 1, "Original", key))
        {
            Assert.Equal(HttpStatusCode.Accepted, editedReplay.StatusCode);
            var replay = (await editedReplay.Content.ReadFromJsonAsync<MovieShotExecutionResponse>())!;
            Assert.Equal(canonical.Candidates[0].TakeId, Assert.Single(replay.Candidates).TakeId);
        }

        // A pre-field row retains the prior replay behavior: absence of immutable
        // creation metadata does not make an editable display label authoritative.
        using (var legacyScope = factory.Services.CreateScope())
        {
            var db = legacyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var take = await db.MovieTakes.SingleAsync(item => item.Id == canonical.Candidates[0].TakeId);
            var metadata = JsonNode.Parse(take.MetadataJson!)!.AsObject();
            metadata.Remove("idempotencyLabel");
            take.MetadataJson = metadata.ToJsonString();
            take.Label = "Legacy edited display label";
            await db.SaveChangesAsync();
        }
        using (var legacyReplay = await SendExecutionAsync(client, path, csrf, fixture.Keyframe.Id, 1, "Different", key))
        {
            Assert.Equal(HttpStatusCode.Accepted, legacyReplay.StatusCode);
            var replay = (await legacyReplay.Content.ReadFromJsonAsync<MovieShotExecutionResponse>())!;
            Assert.Equal(canonical.Candidates[0].TakeId, Assert.Single(replay.Candidates).TakeId);
        }

        await AssertNoDuplicatePublicationAsync(factory, fixture.Shot.Id, canonical.Candidates.Select(item => item.GenerationJobId).ToArray(), expectedCount: 1);
    }

    [DisposablePostgresFact]
    public async Task Idempotency_lookup_is_scoped_to_the_generation_job_creator()
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var probe = new ShotExecutionRaceProbe();
        probe.ReleaseFirstJobSave();
        using var factory = new ConcurrentMovieOperationalApiFactory(schema.ScopedConnectionString, probe);
        using var ownerClient = factory.CreateClient();
        var fixture = await CreateApprovedShotAsync(ownerClient);
        using var collaboratorClient = factory.CreateClient();
        var collaborator = await MovieOperationalFixtures.RegisterAsync(collaboratorClient, "Synthetic shot collaborator");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = fixture.Owner.PersonalWorkspace.Id,
                UserId = collaborator.User.Id,
                Role = WorkspaceRole.Member,
                JoinedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var member = await MovieOperationalFixtures.PostAsync<MovieTeamMemberDto>(ownerClient,
            $"/api/movie-studio/projects/{fixture.ProjectId}/collaboration/team",
            new { userId = collaborator.User.Id, role = MovieTeamRoles.Editor, permissions = Array.Empty<string>() });

        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/production/execute";
        var key = $"shared-caller-key-{Guid.NewGuid():N}";
        var payload = new
        {
            keyframeVersionId = fixture.Keyframe.Id,
            sourceResolution = "1080p",
            masterResolution = "1080p",
            processingPath = "native",
            takeCount = 1,
            qualityLevel = MovieQualityLevels.Standard,
            label = "Same request label",
        };
        var ownerBatch = await MovieOperationalFixtures.PostAsync<MovieShotExecutionResponse>(
            ownerClient, path, payload, idempotencyKey: key);
        var collaboratorBatch = await MovieOperationalFixtures.PostAsync<MovieShotExecutionResponse>(
            collaboratorClient, path, payload, idempotencyKey: key);

        var ownerCandidate = Assert.Single(ownerBatch.Candidates);
        var collaboratorCandidate = Assert.Single(collaboratorBatch.Candidates);
        Assert.NotEqual(ownerCandidate.TakeId, collaboratorCandidate.TakeId);
        Assert.NotEqual(ownerCandidate.GenerationJobId, collaboratorCandidate.GenerationJobId);
        await AssertNoDuplicatePublicationAsync(
            factory, fixture.Shot.Id,
            [ownerCandidate.GenerationJobId, collaboratorCandidate.GenerationJobId],
            expectedCount: 2);

        // The caller's idempotency namespace does not confer ongoing access to Movie jobs.
        var listPath = $"/api/generation/jobs?workspaceId={fixture.Owner.PersonalWorkspace.Id}&jobType={GenerationJobTypes.MovieClipGenerate}";
        var jobPath = $"/api/generation/jobs/{collaboratorCandidate.GenerationJobId}";
        var before = (await collaboratorClient.GetFromJsonAsync<GenerationJobListDto>(listPath))!;
        Assert.Equal(2, before.TotalCount);
        Assert.Contains(before.Items, job => job.Id == ownerCandidate.GenerationJobId);
        Assert.Contains(before.Items, job => job.Id == collaboratorCandidate.GenerationJobId);
        using var removed = await MovieOperationalFixtures.SendWithCsrfAsync(ownerClient, HttpMethod.Delete,
            $"/api/movie-studio/projects/{fixture.ProjectId}/collaboration/team/{member.Id}", null);
        removed.EnsureSuccessStatusCode();
        var after = (await collaboratorClient.GetFromJsonAsync<GenerationJobListDto>(listPath))!;
        Assert.Equal(0, after.TotalCount);
        Assert.Empty(after.Items);
        using var hidden = await collaboratorClient.GetAsync(jobPath);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var denied = await MovieOperationalFixtures.SendWithCsrfAsync(collaboratorClient, HttpMethod.Post, $"{jobPath}/cancel", null);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var cancelled = await MovieOperationalFixtures.SendWithCsrfAsync(ownerClient, HttpMethod.Post, $"{jobPath}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        using var verification = factory.Services.CreateScope();
        var persisted = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var cancelledTake = await persisted.MovieTakes.AsNoTracking().SingleAsync(take => take.Id == collaboratorCandidate.TakeId);
        Assert.Equal(MovieTakeStatuses.Cancelled, cancelledTake.Status);
        Assert.Equal(fixture.Owner.User.Id, cancelledTake.StatusChangedByUserId);
        Assert.NotNull(cancelledTake.StatusChangedAt);
        Assert.Equal(MovieClipStatuses.Cancelled,
            await persisted.MovieClips.Where(clip => clip.Id == collaboratorCandidate.ClipId).Select(clip => clip.Status).SingleAsync());
        Assert.Equal(MovieTakeStatuses.Queued,
            await persisted.MovieTakes.Where(take => take.Id == ownerCandidate.TakeId).Select(take => take.Status).SingleAsync());
    }

    private static async Task AssertConcurrentReplayAsync(
        int takeCount,
        int? maxPoolSize = null,
        bool waitForConnectionOpening = false)
    {
        await using var schema = await DisposableSchema.CreateAsync(maxPoolSize);
        var probe = new ShotExecutionRaceProbe();
        using var factory = new ConcurrentMovieOperationalApiFactory(schema.ScopedConnectionString, probe);
        using var client = factory.CreateClient();
        var fixture = await CreateApprovedShotAsync(client);
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/production/execute";
        var key = $"shot-batch-race-{takeCount}-{Guid.NewGuid():N}";
        var csrf = await ReadCsrfAsync(client);

        var firstTask = SendExecutionAsync(client, path, csrf, fixture.Keyframe.Id, takeCount, "Canonical", key);
        await probe.FirstJobSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        if (waitForConnectionOpening) probe.ObserveNextConnectionOpening();
        var secondTask = SendExecutionAsync(client, path, csrf, fixture.Keyframe.Id, takeCount, "Canonical", key);
        try
        {
            if (waitForConnectionOpening)
            {
                // With one pooled connection, the winner owns the session while
                // the second request attempts its preflight connection checkout.
                await probe.SecondConnectionOpenRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            else
            {
                // With pool capacity available, the second request reaches the
                // advisory-lock query while the first speculative clip is unlinked.
                await probe.SecondLockAttempted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            Assert.Equal(1, probe.JobSaveArrivals);
        }
        finally
        {
            probe.ReleaseFirstJobSave();
        }

        using var firstResponse = await firstTask.WaitAsync(TimeSpan.FromSeconds(30));
        using var secondResponse = await secondTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, secondResponse.StatusCode);
        var first = (await firstResponse.Content.ReadFromJsonAsync<MovieShotExecutionResponse>())!;
        var second = (await secondResponse.Content.ReadFromJsonAsync<MovieShotExecutionResponse>())!;
        Assert.Equal(takeCount, first.Candidates.Count);
        Assert.Equal(takeCount, second.Candidates.Count);
        Assert.Equal(Enumerable.Range(1, takeCount), first.Candidates.Select(item => item.TakeNumber));
        Assert.Equal(Enumerable.Range(1, takeCount), second.Candidates.Select(item => item.TakeNumber));
        Assert.All(first.Candidates, item => Assert.Equal(takeCount, item.TakeCount));
        Assert.All(second.Candidates, item => Assert.Equal(takeCount, item.TakeCount));
        Assert.Equal(first.Candidates.Select(item => item.TakeId), second.Candidates.Select(item => item.TakeId));
        Assert.Equal(first.Candidates.Select(item => item.ClipId), second.Candidates.Select(item => item.ClipId));
        Assert.Equal(first.Candidates.Select(item => item.GenerationJobId), second.Candidates.Select(item => item.GenerationJobId));
        Assert.Equal(first.Candidates.Select(item => item.Job.Id), second.Candidates.Select(item => item.Job.Id));

        await AssertNoDuplicatePublicationAsync(
            factory, fixture.Shot.Id, first.Candidates.Select(item => item.GenerationJobId).ToArray(), takeCount);
    }

    private static async Task AssertNoDuplicatePublicationAsync(
        MovieOperationalApiFactory factory,
        Guid shotId,
        IReadOnlyCollection<Guid> canonicalJobIds,
        int expectedCount)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var jobs = await db.GenerationJobs.AsNoTracking()
            .Where(item => item.JobType == GenerationJobTypes.MovieClipGenerate
                && item.InputJson.Contains(shotId.ToString()))
            .ToListAsync();
        var clips = await db.MovieClips.AsNoTracking().Where(item => item.MovieShotId == shotId).ToListAsync();
        var takes = await db.MovieTakes.AsNoTracking().Where(item => item.MovieShotId == shotId).ToListAsync();
        Assert.Equal(expectedCount, jobs.Count);
        Assert.Equal(expectedCount, clips.Count);
        Assert.Equal(expectedCount, takes.Count);
        Assert.Equal(expectedCount, await db.UsageTransactions.CountAsync(item =>
            item.GenerationJobId.HasValue && canonicalJobIds.Contains(item.GenerationJobId.Value)));
        Assert.Equal(0, await db.MovieVideoProviderExecutions.CountAsync(item => canonicalJobIds.Contains(item.GenerationJobId)));
        Assert.All(jobs, job => Assert.Equal(GenerationJobStatus.Queued, job.Status));
        Assert.All(clips, clip =>
        {
            Assert.NotNull(clip.GenerationJobId);
            Assert.Contains(takes, take => take.MovieClipId == clip.Id && take.GenerationJobId == clip.GenerationJobId);
        });
        Assert.All(takes, take =>
        {
            Assert.NotNull(take.MovieClipId);
            Assert.NotNull(take.GenerationJobId);
            Assert.Contains(clips, clip => clip.Id == take.MovieClipId && clip.GenerationJobId == take.GenerationJobId);
        });
        Assert.All(canonicalJobIds, jobId => Assert.Contains(jobs, job => job.Id == jobId));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    private static async Task<string> ReadCsrfAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        return csrf.GetProperty("token").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendExecutionAsync(
        HttpClient client,
        string path,
        string csrf,
        Guid keyframeVersionId,
        int takeCount,
        string label,
        string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = JsonContent.Create(new
        {
            keyframeVersionId,
            sourceResolution = "1080p",
            masterResolution = "1080p",
            processingPath = "native",
            takeCount,
            qualityLevel = MovieQualityLevels.Standard,
            label,
        });
        return await client.SendAsync(request);
    }

    private static async Task<ApprovedShotFixture> CreateApprovedShotAsync(HttpClient client)
    {
        var owner = await MovieOperationalFixtures.RegisterAsync(client, "Synthetic shot batch owner");
        var project = await MovieOperationalFixtures.PostAsync<MovieStudioProjectResponse>(client, "/api/movie-studio/projects", new
        {
            workspaceId = owner.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "Synthetic concurrent shot batch",
            description = "Provider-free PostgreSQL concurrency fixture.",
            durationSeconds = 20,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await MovieOperationalFixtures.PostAsync<MovieSceneDto>(client,
            $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Scene", summary = "Synthetic concurrency scene." });
        var shot = await MovieOperationalFixtures.PostAsync<MovieShotDto>(client,
            $"/api/movie-studio/scenes/{scene.Id}/shots", new
            {
                description = "A synthetic concurrency shot.",
                durationSeconds = 7,
                screenDirection = new { axis = "batch-axis", orientation = "side_a", entranceDirection = "screen_left", exitDirection = "screen_right" },
            });
        var storyboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/versions", new
            {
                stage = MovieProductionStages.StoryboardCandidate,
                compositionJson = "{\"frame\":\"synthetic-approved\"}",
            });
        _ = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true, reason = "Synthetic composition approval." });
        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/versions", new
            {
                stage = MovieProductionStages.ProductionKeyframe,
                sourceVersionId = storyboard.Id,
                compositionJson = "{\"frame\":\"synthetic-keyframe\"}",
            });
        var approvedKeyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true, reason = "Synthetic keyframe approval." });
        return new ApprovedShotFixture(owner, project.Project.Id, shot, approvedKeyframe);
    }

    private sealed record ApprovedShotFixture(
        AuthResponse Owner,
        Guid ProjectId,
        MovieShotDto Shot,
        MovieProductionVersionDto Keyframe);

    private sealed class ConcurrentMovieOperationalApiFactory(
        string connectionString,
        ShotExecutionRaceProbe probe) : MovieOperationalApiFactory
    {
        protected override bool WorkerEnabled => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options
                    .UseNpgsql(connectionString)
                    .AddInterceptors(probe.SaveChangesGate, probe.LockObserver, probe.ConnectionObserver));
            });
        }
    }

    private sealed class ShotExecutionRaceProbe
    {
        private readonly TaskCompletionSource<bool> firstJobSaveStarted = NewSignal();
        private readonly TaskCompletionSource<bool> releaseFirstJobSave = NewSignal();
        private readonly TaskCompletionSource<bool> secondLockAttempted = NewSignal();
        private readonly TaskCompletionSource<bool> secondConnectionOpenRequested = NewSignal();
        private int jobSaveArrivals;
        private int lockAttempts;
        private int observeNextConnectionOpening;

        public TaskCompletionSource<bool> FirstJobSaveStarted => firstJobSaveStarted;
        public TaskCompletionSource<bool> SecondLockAttempted => secondLockAttempted;
        public TaskCompletionSource<bool> SecondConnectionOpenRequested => secondConnectionOpenRequested;
        public int JobSaveArrivals => Volatile.Read(ref jobSaveArrivals);
        public GenerationJobSaveGate SaveChangesGate { get; }
        public BatchAdvisoryLockObserver LockObserver { get; }
        public ConnectionOpeningObserver ConnectionObserver { get; }

        public ShotExecutionRaceProbe()
        {
            SaveChangesGate = new GenerationJobSaveGate(this);
            LockObserver = new BatchAdvisoryLockObserver(this);
            ConnectionObserver = new ConnectionOpeningObserver(this);
        }

        public void ReleaseFirstJobSave() => releaseFirstJobSave.TrySetResult(true);
        public void ObserveNextConnectionOpening() => Interlocked.Exchange(ref observeNextConnectionOpening, 1);

        private async ValueTask<InterceptionResult<int>> OnSavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken)
        {
            if (eventData.Context?.ChangeTracker.Entries<GenerationJob>().Any(entry => entry.State == EntityState.Added) == true
                && Interlocked.Increment(ref jobSaveArrivals) == 1)
            {
                firstJobSaveStarted.TrySetResult(true);
                await releaseFirstJobSave.Task.WaitAsync(cancellationToken);
            }
            return result;
        }

        private void OnLockAttempt(DbCommand command)
        {
            if (command.CommandText.Contains("pg_try_advisory_lock", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref lockAttempts) == 2)
                secondLockAttempted.TrySetResult(true);
        }

        private void OnConnectionOpening()
        {
            if (Interlocked.Exchange(ref observeNextConnectionOpening, 0) == 1)
                secondConnectionOpenRequested.TrySetResult(true);
        }

        private static TaskCompletionSource<bool> NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public sealed class GenerationJobSaveGate(ShotExecutionRaceProbe owner) : SaveChangesInterceptor
        {
            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default) =>
                owner.OnSavingChangesAsync(eventData, result, cancellationToken);
        }

        public sealed class BatchAdvisoryLockObserver(ShotExecutionRaceProbe owner) : DbCommandInterceptor
        {
            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                owner.OnLockAttempt(command);
                return ValueTask.FromResult(result);
            }
        }

        public sealed class ConnectionOpeningObserver(ShotExecutionRaceProbe owner) : DbConnectionInterceptor
        {
            public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
                DbConnection connection,
                ConnectionEventData eventData,
                InterceptionResult result,
                CancellationToken cancellationToken = default)
            {
                owner.OnConnectionOpening();
                return ValueTask.FromResult(result);
            }
        }
    }

    private sealed class DisposableSchema(
        string adminConnectionString,
        string schemaName,
        string scopedConnectionString,
        bool usesPool) : IAsyncDisposable
    {
        public string ScopedConnectionString { get; } = scopedConnectionString;

        public static async Task<DisposableSchema> CreateAsync(int? maxPoolSize = null)
        {
            var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
            var schema = $"movie_shot_batch_race_{Guid.NewGuid():N}";
            await using (var admin = new NpgsqlConnection(connectionString))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE SCHEMA \"{schema}\"";
                await create.ExecuteNonQueryAsync();
            }

            var scoped = new NpgsqlConnectionStringBuilder(connectionString)
            {
                SearchPath = schema,
                Pooling = maxPoolSize.HasValue,
            };
            if (maxPoolSize.HasValue)
            {
                scoped.MinPoolSize = 0;
                scoped.MaxPoolSize = maxPoolSize.Value;
            }
            try
            {
                var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped.ConnectionString).Options;
                await using var db = new TaslimDbContext(options);
                // The schema is new even when other test schemas already have tables in this database.
                await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
                return new DisposableSchema(connectionString, schema, scoped.ConnectionString, maxPoolSize.HasValue);
            }
            catch
            {
                await using var cleanup = new NpgsqlConnection(connectionString);
                await cleanup.OpenAsync();
                await using var drop = cleanup.CreateCommand();
                drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
                await drop.ExecuteNonQueryAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (usesPool)
            {
                await using var pooled = new NpgsqlConnection(scopedConnectionString);
                NpgsqlConnection.ClearPool(pooled);
            }
            await using var admin = new NpgsqlConnection(adminConnectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }
}
