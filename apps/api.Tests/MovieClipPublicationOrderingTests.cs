using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

public sealed record MovieClipPublicationQueueObservation(
    Guid JobId,
    string JobStatusBeforeQueue,
    Guid ClipId,
    Guid? ClipGenerationJobIdBeforeQueue,
    int TakeCountBeforeQueue,
    Guid? TakeJobIdBeforeQueue,
    Guid? TakeClipIdBeforeQueue,
    Guid? TakeShotIdBeforeQueue,
    string? TakeStatusBeforeQueue,
    Guid? TakeRetryOfTakeIdBeforeQueue,
    int ReservationCountBeforeQueue);

public sealed class MovieClipPublicationQueueProbe
{
    private readonly ConcurrentQueue<MovieClipPublicationQueueObservation> observations = new();

    public IReadOnlyList<MovieClipPublicationQueueObservation> Observations => observations.ToArray();

    public void Reset()
    {
        while (observations.TryDequeue(out _)) { }
    }

    public void Record(MovieClipPublicationQueueObservation observation) => observations.Enqueue(observation);
}

public sealed class MovieClipPublicationObservedQueue(
    TaslimDbContext db,
    MovieClipPublicationQueueProbe probe) : IGenerationJobQueue
{
    public async Task EnqueueAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId, cancellationToken);
        MovieGenerationInput? input;
        try { input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
        catch (JsonException) { input = null; }
        if (input is null) throw new InvalidOperationException("The observed Movie queue job did not contain a valid clip input.");

        var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == input.MovieClipId, cancellationToken);
        var takes = await db.MovieTakes.AsNoTracking().Where(item => item.GenerationJobId == jobId).ToListAsync(cancellationToken);
        var reservations = await db.UsageTransactions.AsNoTracking().CountAsync(item => item.GenerationJobId == jobId, cancellationToken);
        var take = takes.SingleOrDefault();
        probe.Record(new MovieClipPublicationQueueObservation(
            job.Id,
            job.Status.ToString(),
            clip.Id,
            clip.GenerationJobId,
            takes.Count,
            take?.GenerationJobId,
            take?.MovieClipId,
            take?.MovieShotId,
            take?.Status,
            take?.RetryOfTakeId,
            reservations));

        // The production queue makes the row worker-claimable here. Recording the exact
        // state above proves ownership was durable in this transaction before that point.
        await new DatabaseGenerationJobQueue(db).EnqueueAsync(jobId, cancellationToken);
    }
}

public sealed class MovieClipPublicationApiFactory : MovieClipIdempotencyNoWorkerApiFactory
{
    public MovieClipPublicationQueueProbe Probe { get; } = new();
    public TakeVersionCancellation VersionCancellation { get; } = new();

    public sealed class TakeVersionCancellation : DbCommandInterceptor
    {
        private CancellationTokenSource? source;

        public void Arm(CancellationTokenSource cancellation) => Interlocked.Exchange(ref source, cancellation);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("MAX(", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("MovieTakes", StringComparison.Ordinal)
                && Interlocked.Exchange(ref source, null) is { } cancellation)
            {
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return ValueTask.FromResult(result);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddDbContext<TaslimDbContext>(options => options
                .UseSqlite($"Data Source={databasePath};Cache=Shared;Default Timeout=30")
                .AddInterceptors(VersionCancellation));
            services.RemoveAll<IGenerationJobQueue>();
            services.AddSingleton(Probe);
            services.AddScoped<IGenerationJobQueue, MovieClipPublicationObservedQueue>();
        });
    }
}

/// <summary>
/// Pins the normal Movie queue's publication boundary without provider work or a timer:
/// the real job service and database queue are used, but a recording observer samples the
/// clip and take rows immediately before the job transitions from Pending to Queued.
/// </summary>
public sealed class MovieClipPublicationOrderingTests : IClassFixture<MovieClipPublicationApiFactory>
{
    private readonly MovieClipPublicationApiFactory factory;

    public MovieClipPublicationOrderingTests(MovieClipPublicationApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public void Public_generation_json_cannot_supply_the_internal_clip_publication_marker()
    {
        var request = JsonSerializer.Deserialize<CreateGenerationJobRequest>(
            "{\"workspaceId\":\"00000000-0000-0000-0000-000000000001\",\"jobType\":\"movie.clip.generate\",\"inputJson\":\"{}\",\"internalMovieClipPublicationTarget\":{\"movieClipId\":\"00000000-0000-0000-0000-000000000002\"}}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(request);
        var marker = typeof(CreateGenerationJobRequest)
            .GetProperty("InternalMovieClipPublicationTarget", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(marker);
        Assert.Null(marker!.GetValue(request));
    }

    [Fact]
    public async Task Standard_clip_is_linked_before_the_queue_makes_its_job_claimable()
    {
        factory.Probe.Reset();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "Synthetic standard publication");

        using var response = await MovieOperationalFixtures.SendWithConfirmedMovieQuoteAsync(
            factory, client,
            HttpMethod.Post,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/generate",
            new { title = "Synthetic ordinary clip" },
            idempotencyKey: $"ordinary-clip-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<MovieStudioGenerationResponse>())!;

        var observed = Assert.Single(factory.Probe.Observations);
        Assert.Equal(GenerationJobStatus.Pending.ToString(), observed.JobStatusBeforeQueue);
        Assert.Equal(created.ClipId, observed.ClipId);
        Assert.Equal(created.Job.Id, observed.ClipGenerationJobIdBeforeQueue);
        Assert.Equal(0, observed.TakeCountBeforeQueue);
        Assert.Equal(1, observed.ReservationCountBeforeQueue);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var persistedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id);
        var persistedClip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == created.ClipId);
        Assert.Equal(GenerationJobStatus.Queued, persistedJob.Status);
        Assert.Equal(persistedJob.Id, persistedClip.GenerationJobId);
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Shot_take_and_clip_are_linked_before_the_queue_makes_the_job_claimable()
    {
        factory.Probe.Reset();
        using var client = factory.CreateClient();
        var (owner, shot, approvedKeyframe) = await CreateApprovedShotAsync(client);

        var execution = await MovieOperationalFixtures.PostAsync<MovieShotExecutionResponse>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/execute", new
            {
                keyframeVersionId = approvedKeyframe.Id,
                sourceResolution = "1080p",
                masterResolution = "1080p",
                processingPath = "native",
                takeCount = 1,
                qualityLevel = MovieQualityLevels.Standard,
            }, idempotencyKey: $"shot-publication-{Guid.NewGuid():N}");

        var candidate = Assert.Single(execution.Candidates);
        var observed = Assert.Single(factory.Probe.Observations);
        Assert.Equal(GenerationJobStatus.Pending.ToString(), observed.JobStatusBeforeQueue);
        Assert.Equal(1, observed.TakeCountBeforeQueue);
        Assert.Equal(candidate.GenerationJobId, observed.ClipGenerationJobIdBeforeQueue);
        Assert.Equal(candidate.GenerationJobId, observed.TakeJobIdBeforeQueue);
        Assert.Equal(observed.ClipId, observed.TakeClipIdBeforeQueue);
        Assert.Equal(shot.Id, observed.TakeShotIdBeforeQueue);
        Assert.Equal(MovieTakeStatuses.Queued, observed.TakeStatusBeforeQueue);
        Assert.Equal(1, observed.ReservationCountBeforeQueue);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var persistedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == candidate.GenerationJobId);
        var persistedClip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == candidate.ClipId);
        var persistedTake = await db.MovieTakes.AsNoTracking().SingleAsync(item => item.Id == candidate.TakeId);
        Assert.Equal(GenerationJobStatus.Queued, persistedJob.Status);
        Assert.Equal(persistedJob.Id, persistedClip.GenerationJobId);
        Assert.Equal(persistedJob.Id, persistedTake.GenerationJobId);
        Assert.Equal(persistedClip.Id, persistedTake.MovieClipId);
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));

        await using (var failedScope = factory.Services.CreateAsyncScope())
        {
            var failedDb = failedScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await failedDb.GenerationJobs.Where(item => item.Id == candidate.GenerationJobId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, GenerationJobStatus.Failed));
            await failedDb.MovieClips.Where(item => item.Id == candidate.ClipId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieClipStatuses.Failed));
        }

        factory.Probe.Reset();
        Guid retryJobId;
        using (var retryScope = factory.Services.CreateScope())
        {
            var jobs = retryScope.ServiceProvider.GetRequiredService<IGenerationJobService>();
            var retry = await jobs.RetryAsync(owner.User.Id, candidate.GenerationJobId, idempotencyKey: $"shot-retry-{Guid.NewGuid():N}");
            Assert.NotNull(retry);
            retryJobId = retry!.Id;
        }

        var retryObserved = Assert.Single(factory.Probe.Observations);
        Assert.Equal(GenerationJobStatus.Pending.ToString(), retryObserved.JobStatusBeforeQueue);
        Assert.Equal(candidate.ClipId, retryObserved.ClipId);
        Assert.Equal(retryJobId, retryObserved.ClipGenerationJobIdBeforeQueue);
        Assert.Equal(1, retryObserved.TakeCountBeforeQueue);
        Assert.Equal(retryJobId, retryObserved.TakeJobIdBeforeQueue);
        Assert.Equal(candidate.ClipId, retryObserved.TakeClipIdBeforeQueue);
        Assert.Equal(shot.Id, retryObserved.TakeShotIdBeforeQueue);
        Assert.Equal(candidate.TakeId, retryObserved.TakeRetryOfTakeIdBeforeQueue);
        Assert.Equal(MovieTakeStatuses.Queued, retryObserved.TakeStatusBeforeQueue);
        Assert.Equal(1, retryObserved.ReservationCountBeforeQueue);

        using (var retryScope = factory.Services.CreateScope())
        {
            var retryDb = retryScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var retryJob = await retryDb.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == retryJobId);
            var retriedClip = await retryDb.MovieClips.AsNoTracking().SingleAsync(item => item.Id == candidate.ClipId);
            var retryTake = await retryDb.MovieTakes.AsNoTracking().SingleAsync(item => item.GenerationJobId == retryJobId);
            Assert.Equal(GenerationJobStatus.Queued, retryJob.Status);
            Assert.Equal(retryJobId, retriedClip.GenerationJobId);
            Assert.Equal(retryJobId, retryTake.GenerationJobId);
            Assert.Equal(candidate.TakeId, retryTake.RetryOfTakeId);
        }
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Invalid_scope_and_conflicting_clip_ownership_fail_before_job_or_reservation_creation()
    {
        factory.Probe.Reset();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "Synthetic invalid publication target");
        var created = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(factory, client,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/generate", new { title = "Synthetic validated clip" },
            idempotencyKey: $"invalid-publication-{Guid.NewGuid():N}");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var sourceJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id);
        var input = JsonSerializer.Deserialize<MovieGenerationInput>(sourceJob.InputJson)!;
        var beforeJobs = await db.GenerationJobs.CountAsync();
        var beforeReservations = await db.UsageTransactions.CountAsync();

        var speculativeClip = new MovieClip
        {
            Id = Guid.NewGuid(),
            MovieProjectId = input.MovieProjectId,
            MovieSceneId = input.MovieSceneId,
            MovieShotId = input.MovieShotId,
            Status = MovieClipStatuses.Queued,
            DurationSeconds = input.DurationSeconds,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.MovieClips.Add(speculativeClip);
        await db.SaveChangesAsync();

        var jobs = scope.ServiceProvider.GetRequiredService<IGenerationJobService>();
        var mismatchedScope = new CreateGenerationJobRequest
        {
            WorkspaceId = sourceJob.WorkspaceId,
            ProjectId = sourceJob.ProjectId,
            JobType = sourceJob.JobType,
            Title = sourceJob.Title,
            InputJson = JsonSerializer.Serialize(input with { MovieClipId = speculativeClip.Id }),
        };
        SetInternalPublicationTarget(mismatchedScope, Guid.NewGuid());
        var invalid = await Assert.ThrowsAsync<GenerationJobValidationException>(() => jobs.CreateAsync(fixture.Owner.User.Id, mismatchedScope));
        Assert.Equal("MOVIE_CLIP_TARGET_INVALID", invalid.Code);

        var mismatchedTake = new CreateGenerationJobRequest
        {
            WorkspaceId = sourceJob.WorkspaceId,
            ProjectId = sourceJob.ProjectId,
            JobType = sourceJob.JobType,
            Title = sourceJob.Title,
            InputJson = JsonSerializer.Serialize(input with { MovieClipId = speculativeClip.Id }),
        };
        SetInternalPublicationTarget(mismatchedTake, speculativeClip.Id, new MovieTake
        {
            Id = Guid.NewGuid(),
            MovieShotId = Guid.NewGuid(),
            VersionNumber = 999,
            Status = MovieTakeStatuses.Queued,
            MovieClipId = speculativeClip.Id,
        });
        var invalidTake = await Assert.ThrowsAsync<GenerationJobValidationException>(() => jobs.CreateAsync(fixture.Owner.User.Id, mismatchedTake));
        Assert.Equal("MOVIE_TAKE_TARGET_INVALID", invalidTake.Code);

        var preOwnedTake = new CreateGenerationJobRequest
        {
            WorkspaceId = sourceJob.WorkspaceId,
            ProjectId = sourceJob.ProjectId,
            JobType = sourceJob.JobType,
            Title = sourceJob.Title,
            InputJson = JsonSerializer.Serialize(input with { MovieClipId = speculativeClip.Id }),
        };
        SetInternalPublicationTarget(preOwnedTake, speculativeClip.Id, new MovieTake
        {
            Id = Guid.NewGuid(),
            MovieShotId = input.MovieShotId!.Value,
            VersionNumber = 1000,
            Status = MovieTakeStatuses.Queued,
            MovieClipId = speculativeClip.Id,
            GenerationJobId = Guid.NewGuid(),
        });
        var ownedTake = await Assert.ThrowsAsync<GenerationJobValidationException>(() => jobs.CreateAsync(fixture.Owner.User.Id, preOwnedTake));
        Assert.Equal("MOVIE_TAKE_TARGET_INVALID", ownedTake.Code);

        var alreadyOwned = new CreateGenerationJobRequest
        {
            WorkspaceId = sourceJob.WorkspaceId,
            ProjectId = sourceJob.ProjectId,
            JobType = sourceJob.JobType,
            Title = sourceJob.Title,
            InputJson = sourceJob.InputJson,
        };
        SetInternalPublicationTarget(alreadyOwned, created.ClipId);
        var conflict = await Assert.ThrowsAsync<GenerationJobValidationException>(() => jobs.CreateAsync(fixture.Owner.User.Id, alreadyOwned));
        Assert.Equal("MOVIE_JOB_TARGET_INVALID", conflict.Code);

        Assert.Equal(beforeJobs, await db.GenerationJobs.CountAsync());
        Assert.Equal(beforeReservations, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Cancelling_take_version_lookup_leaves_no_speculative_clip_or_reserved_job()
    {
        using var client = factory.CreateClient();
        var (owner, shot, keyframe) = await CreateApprovedShotAsync(client);
        using var scope = factory.Services.CreateScope();
        var execution = scope.ServiceProvider.GetRequiredService<IMovieShotExecutionService>();
        using var cancellation = new CancellationTokenSource();
        factory.VersionCancellation.Arm(cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.QueueAsync(owner.User.Id, shot.Id,
            new MovieShotExecutionRequest { KeyframeVersionId = keyframe.Id, SourceResolution = "1080p" },
            cancellation.Token, $"version-cancel-{Guid.NewGuid():N}"));
        Assert.True(cancellation.IsCancellationRequested);

        using var inspection = factory.Services.CreateScope();
        var db = inspection.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.MovieClips.AnyAsync(item => item.MovieShotId == shot.Id));
        Assert.False(await db.MovieTakes.AnyAsync(item => item.MovieShotId == shot.Id));
        Assert.False(await db.GenerationJobs.AnyAsync(item => item.WorkspaceId == owner.PersonalWorkspace.Id));
        Assert.False(await db.UsageTransactions.AnyAsync(item => item.WorkspaceId == owner.PersonalWorkspace.Id));
    }

    private static async Task<(AuthResponse Owner, MovieShotDto Shot, MovieProductionVersionDto Keyframe)> CreateApprovedShotAsync(HttpClient client)
    {
        var owner = await MovieOperationalFixtures.RegisterAsync(client, "Synthetic shot owner");
        var project = await MovieOperationalFixtures.PostAsync<MovieStudioProjectResponse>(client, "/api/movie-studio/projects", new
        {
            workspaceId = owner.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "Synthetic shot publication",
            description = "Provider-free queue-boundary fixture.",
            durationSeconds = 20,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await MovieOperationalFixtures.PostAsync<MovieSceneDto>(client,
            $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Scene", summary = "A synthetic test scene." });
        var shot = await MovieOperationalFixtures.PostAsync<MovieShotDto>(client,
            $"/api/movie-studio/scenes/{scene.Id}/shots", new
            {
                description = "A synthetic ordinary shot.",
                durationSeconds = 7,
                screenDirection = new { axis = "hallway-a", orientation = "side_a", entranceDirection = "screen_left", exitDirection = "screen_right" },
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

        return (owner, shot, approvedKeyframe);
    }

    private static void SetInternalPublicationTarget(CreateGenerationJobRequest request, Guid clipId, MovieTake? take = null)
    {
        var targetType = typeof(CreateGenerationJobRequest).Assembly.GetType("Taslim.Api.Contracts.MovieClipPublicationTarget")!;
        var target = Activator.CreateInstance(targetType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [clipId, take],
            culture: null)!;
        typeof(CreateGenerationJobRequest)
            .GetProperty("InternalMovieClipPublicationTarget", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(request, target);
    }
}
