using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>Runs only when explicitly pointed at a local synthetic PostgreSQL database.</summary>
public sealed class SyntheticPostgresFactAttribute : FactAttribute
{
    public SyntheticPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASLIM_TEST_POSTGRES")))
            Skip = "Set TASLIM_TEST_POSTGRES to a local disposable synthetic PostgreSQL database.";
    }
}

/// <summary>
/// Holds both concurrent requests before the continuity-version MAX query and then
/// holds both query results until both reads have completed. This forces a real
/// same-version PostgreSQL race instead of relying on timing luck.
/// </summary>
public sealed class MovieSnapshotVersionReadBarrier : DbCommandInterceptor
{
    private int armed;
    private int readCount;
    private int completedCount;
    private TaskCompletionSource<bool> firstRead = NewSignal();
    private TaskCompletionSource<bool> bothReads = NewSignal();
    private TaskCompletionSource<bool> bothQueriesCompleted = NewSignal();

    public int ReadCount => Volatile.Read(ref readCount);
    public int CompletedCount => Volatile.Read(ref completedCount);

    public void Arm()
    {
        Volatile.Write(ref readCount, 0);
        Volatile.Write(ref completedCount, 0);
        firstRead = NewSignal();
        bothReads = NewSignal();
        bothQueriesCompleted = NewSignal();
        Volatile.Write(ref armed, 1);
    }

    public Task WaitForFirstReadAsync(CancellationToken cancellationToken = default) =>
        firstRead.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);

    public Task WaitForTwoReadsAsync(CancellationToken cancellationToken = default) =>
        bothReads.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (IsSnapshotVersionQuery(command.CommandText) && Volatile.Read(ref armed) == 1)
        {
            var arrival = Interlocked.Increment(ref readCount);
            if (arrival == 1) firstRead.TrySetResult(true);
            if (arrival == 2) bothReads.TrySetResult(true);
            await bothReads.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }

        return result;
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (IsSnapshotVersionQuery(command.CommandText) && Volatile.Read(ref armed) == 1)
        {
            if (Interlocked.Increment(ref completedCount) == 2)
                bothQueriesCompleted.TrySetResult(true);
            await bothQueriesCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }

        return result;
    }

    private static bool IsSnapshotVersionQuery(string sql) =>
        sql.Contains("MovieCharacterContinuitySnapshots", StringComparison.OrdinalIgnoreCase)
        && sql.Contains("MAX(", StringComparison.OrdinalIgnoreCase);

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class MovieClipRetryPostgresApiFactory : MovieOperationalApiFactory
{
    private readonly string connectionString = ReadSyntheticLocalConnectionString();

    public MovieClipCreationCollisionGate CollisionGate { get; } = new();
    public MovieSnapshotVersionReadBarrier SnapshotVersionBarrier { get; } = new();

    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddSingleton(SnapshotVersionBarrier);
            services.AddDbContext<TaslimDbContext>((serviceProvider, options) =>
                options.UseNpgsql(connectionString)
                    .AddInterceptors(serviceProvider.GetRequiredService<MovieSnapshotVersionReadBarrier>()));

            services.RemoveAll<IGenerationJobService>();
            services.AddSingleton(CollisionGate);
            services.AddScoped<IGenerationJobService>(serviceProvider =>
                new MovieClipCollisionGenerationJobService(
                    ActivatorUtilities.CreateInstance<GenerationJobService>(serviceProvider),
                    serviceProvider.GetRequiredService<MovieClipCreationCollisionGate>()));
        });
    }

    private static string ReadSyntheticLocalConnectionString()
    {
        var configured = Environment.GetEnvironmentVariable("TASLIM_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException("TASLIM_TEST_POSTGRES is required for synthetic PostgreSQL tests.");

        var builder = new NpgsqlConnectionStringBuilder(configured);
        var database = builder.Database ?? string.Empty;
        var host = builder.Host ?? string.Empty;
        var isSyntheticDatabase = database.Contains("synthetic", StringComparison.OrdinalIgnoreCase)
            || database.Contains("test", StringComparison.OrdinalIgnoreCase)
            || database.Contains("ci", StringComparison.OrdinalIgnoreCase);
        var isLocalHost = host.StartsWith("/", StringComparison.Ordinal)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
        if (!isSyntheticDatabase || !isLocalHost)
            throw new InvalidOperationException(
                "TASLIM_TEST_POSTGRES must name a local test/synthetic database; production endpoints are refused.");

        return builder.ConnectionString;
    }
}

public sealed class MovieClipRetryPostgresTests : IClassFixture<MovieClipRetryPostgresApiFactory>
{
    private readonly MovieClipRetryPostgresApiFactory factory;

    public MovieClipRetryPostgresTests(MovieClipRetryPostgresApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [SyntheticPostgresFact]
    public async Task Concurrent_different_request_collision_keeps_one_clip_job_reservation_and_no_provider_calls()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Synthetic PostgreSQL different-request collision");
        var key = $"pg-movie-collision-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        factory.CollisionGate.Register(key);
        var firstRequest = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "PostgreSQL request alpha" });
        var secondRequest = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "PostgreSQL request beta" });

        int clipsBefore;
        int snapshotsBefore;
        int jobsBefore;
        int usageBefore;
        using (var baselineScope = factory.Services.CreateScope())
        {
            var db = baselineScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            clipsBefore = await db.MovieClips.CountAsync(item => item.MovieProjectId == fixture.Project.Project.Id);
            snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == fixture.Project.Project.Id);
            jobsBefore = await db.GenerationJobs.CountAsync();
            usageBefore = await db.UsageTransactions.CountAsync();
        }

        var providerCallsBefore = factory.Calls.Calls(FakeProviderKind.Movie);
        factory.SnapshotVersionBarrier.Arm();
        var firstTask = MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, firstRequest, idempotencyKey: key);
        await factory.SnapshotVersionBarrier.WaitForFirstReadAsync().WaitAsync(TimeSpan.FromSeconds(40));
        var secondTask = MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, secondRequest, idempotencyKey: key);
        await factory.SnapshotVersionBarrier.WaitForTwoReadsAsync().WaitAsync(TimeSpan.FromSeconds(40));

        await Task.WhenAll(firstTask, secondTask).WaitAsync(TimeSpan.FromSeconds(90));
        using var first = await firstTask;
        using var second = await secondTask;
        var accepted = first.StatusCode == HttpStatusCode.Accepted ? first : second;
        var rejected = ReferenceEquals(accepted, first) ? second : first;
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True(factory.SnapshotVersionBarrier.ReadCount >= 3);
        Assert.True(factory.SnapshotVersionBarrier.CompletedCount >= 2);

        var acceptedResponse = JsonSerializer.Deserialize<MovieStudioGenerationResponse>(
            await accepted.Content.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = Assert.Single(await db.GenerationJobs.AsNoTracking()
                .Where(item => item.IdempotencyKey == key).ToListAsync());
            Assert.Equal(acceptedResponse.Job.Id, job.Id);
            Assert.Contains(job.Title, new[] { "PostgreSQL request alpha", "PostgreSQL request beta" });
            var clip = Assert.Single(await db.MovieClips.AsNoTracking()
                .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
            Assert.Equal(acceptedResponse.ClipId, clip.Id);
            Assert.Equal(job.Id, clip.GenerationJobId);
            Assert.Single(await db.UsageTransactions.AsNoTracking()
                .Where(item => item.RequestId == $"generation:{job.Id:N}").ToListAsync());
            Assert.Single(await db.MovieCharacterContinuitySnapshots.AsNoTracking()
                .Where(item => item.MovieProjectId == fixture.Project.Project.Id
                    && item.MovieShotId == fixture.Shot.Id).ToListAsync());
            Assert.Equal(clipsBefore + 1, await db.MovieClips.CountAsync(
                item => item.MovieProjectId == fixture.Project.Project.Id));
            Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(
                item => item.MovieProjectId == fixture.Project.Project.Id));
            Assert.Equal(jobsBefore + 1, await db.GenerationJobs.CountAsync());
            Assert.Equal(usageBefore + 1, await db.UsageTransactions.CountAsync());
        }

        Assert.Equal(providerCallsBefore, factory.Calls.Calls(FakeProviderKind.Movie));
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    [SyntheticPostgresFact]
    public async Task Deferred_clip_link_commit_failure_is_repaired_by_same_key_replay_without_duplicate_reservation()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Synthetic PostgreSQL clip-link commit failure");
        var key = $"pg-movie-link-commit-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var request = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "PostgreSQL deferred commit request" });

        int clipsBefore;
        int snapshotsBefore;
        int jobsBefore;
        int usageBefore;
        using (var baselineScope = factory.Services.CreateScope())
        {
            var db = baselineScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            clipsBefore = await db.MovieClips.CountAsync(item => item.MovieProjectId == fixture.Project.Project.Id);
            snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == fixture.Project.Project.Id);
            jobsBefore = await db.GenerationJobs.CountAsync();
            usageBefore = await db.UsageTransactions.CountAsync();
        }

        try
        {
            await DropClipLinkCommitFaultAsync();
            await ExecuteSqlAsync("""
                CREATE FUNCTION "synthetic_fail_movie_clip_link_commit_fn"() RETURNS trigger
                LANGUAGE plpgsql AS $function$
                BEGIN
                    IF OLD."GenerationJobId" IS NULL AND NEW."GenerationJobId" IS NOT NULL THEN
                        RAISE EXCEPTION 'synthetic deferred Movie clip-link commit failure';
                    END IF;
                    RETURN NEW;
                END;
                $function$;
                """);
            await ExecuteSqlAsync("""
                CREATE CONSTRAINT TRIGGER "synthetic_fail_movie_clip_link_commit"
                AFTER UPDATE ON "MovieClips"
                DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION "synthetic_fail_movie_clip_link_commit_fn"();
                """);

            var providerCallsBefore = factory.Calls.Calls(FakeProviderKind.Movie);
            using (var failed = await MovieOperationalFixtures.SendWithCsrfAsync(
                       client, HttpMethod.Post, path, request, idempotencyKey: key))
                Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);

            using (var afterCommitFailureScope = factory.Services.CreateScope())
            {
                var db = afterCommitFailureScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var committedJob = Assert.Single(await db.GenerationJobs.AsNoTracking()
                    .Where(item => item.IdempotencyKey == key).ToListAsync());
                Assert.Equal("PostgreSQL deferred commit request", committedJob.Title);
                var persistedClip = Assert.Single(await db.MovieClips.AsNoTracking()
                    .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
                Assert.Null(persistedClip.GenerationJobId);
                Assert.Single(await db.UsageTransactions.AsNoTracking()
                    .Where(item => item.RequestId == $"generation:{committedJob.Id:N}").ToListAsync());
                Assert.Equal(clipsBefore + 1, await db.MovieClips.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(jobsBefore + 1, await db.GenerationJobs.CountAsync());
                Assert.Equal(usageBefore + 1, await db.UsageTransactions.CountAsync());
            }

            await DropClipLinkCommitFaultAsync();
            using var replay = await MovieOperationalFixtures.SendWithCsrfAsync(
                client, HttpMethod.Post, path, request, idempotencyKey: key);
            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            var replayed = JsonSerializer.Deserialize<MovieStudioGenerationResponse>(
                await replay.Content.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            using (var finalScope = factory.Services.CreateScope())
            {
                var db = finalScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var job = Assert.Single(await db.GenerationJobs.AsNoTracking()
                    .Where(item => item.IdempotencyKey == key).ToListAsync());
                Assert.Equal(job.Id, replayed.Job.Id);
                var clip = Assert.Single(await db.MovieClips.AsNoTracking()
                    .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
                Assert.Equal(replayed.ClipId, clip.Id);
                Assert.Equal(job.Id, clip.GenerationJobId);
                Assert.Single(await db.UsageTransactions.AsNoTracking()
                    .Where(item => item.RequestId == $"generation:{job.Id:N}").ToListAsync());
                Assert.Equal(clipsBefore + 1, await db.MovieClips.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(jobsBefore + 1, await db.GenerationJobs.CountAsync());
                Assert.Equal(usageBefore + 1, await db.UsageTransactions.CountAsync());
            }

            Assert.Equal(providerCallsBefore, factory.Calls.Calls(FakeProviderKind.Movie));
            Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
        }
        finally
        {
            await DropClipLinkCommitFaultAsync();
        }
    }

    [SyntheticPostgresFact]
    public async Task Deferred_job_enqueue_commit_failure_rolls_back_job_reservation_and_clip_then_same_key_retry_succeeds()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Synthetic PostgreSQL job-commit failure");
        var key = $"pg-movie-job-commit-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var request = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "PostgreSQL deferred job commit request" });

        int clipsBefore;
        int snapshotsBefore;
        int jobsBefore;
        int usageBefore;
        using (var baselineScope = factory.Services.CreateScope())
        {
            var db = baselineScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            clipsBefore = await db.MovieClips.CountAsync(item => item.MovieProjectId == fixture.Project.Project.Id);
            snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == fixture.Project.Project.Id);
            jobsBefore = await db.GenerationJobs.CountAsync();
            usageBefore = await db.UsageTransactions.CountAsync();
        }

        var providerCallsBefore = factory.Calls.Calls(FakeProviderKind.Movie);
        try
        {
            await DropGenerationJobCommitFaultAsync();
            await ExecuteSqlAsync("""
                CREATE FUNCTION "synthetic_fail_movie_job_commit_fn"() RETURNS trigger
                LANGUAGE plpgsql AS $function$
                BEGIN
                    IF OLD."Status" = 'Pending' AND NEW."Status" = 'Queued' THEN
                        RAISE EXCEPTION 'synthetic deferred generation-job commit failure';
                    END IF;
                    RETURN NEW;
                END;
                $function$;
                """);
            await ExecuteSqlAsync("""
                CREATE CONSTRAINT TRIGGER "synthetic_fail_movie_job_commit"
                AFTER UPDATE ON "GenerationJobs"
                DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION "synthetic_fail_movie_job_commit_fn"();
                """);

            using (var failed = await MovieOperationalFixtures.SendWithCsrfAsync(
                       client, HttpMethod.Post, path, request, idempotencyKey: key))
                Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);

            using (var rollbackScope = factory.Services.CreateScope())
            {
                var db = rollbackScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                Assert.Empty(await db.GenerationJobs.AsNoTracking()
                    .Where(item => item.IdempotencyKey == key).ToListAsync());
                Assert.Equal(clipsBefore, await db.MovieClips.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(snapshotsBefore, await db.MovieCharacterContinuitySnapshots.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
                Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
            }

            await DropGenerationJobCommitFaultAsync();
            using var retry = await MovieOperationalFixtures.SendWithCsrfAsync(
                client, HttpMethod.Post, path, request, idempotencyKey: key);
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
            var response = JsonSerializer.Deserialize<MovieStudioGenerationResponse>(
                await retry.Content.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            using (var finalScope = factory.Services.CreateScope())
            {
                var db = finalScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var job = Assert.Single(await db.GenerationJobs.AsNoTracking()
                    .Where(item => item.IdempotencyKey == key).ToListAsync());
                Assert.Equal(response.Job.Id, job.Id);
                var clip = Assert.Single(await db.MovieClips.AsNoTracking()
                    .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
                Assert.Equal(response.ClipId, clip.Id);
                Assert.Equal(job.Id, clip.GenerationJobId);
                Assert.Single(await db.UsageTransactions.AsNoTracking()
                    .Where(item => item.RequestId == $"generation:{job.Id:N}").ToListAsync());
                Assert.Equal(clipsBefore + 1, await db.MovieClips.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(jobsBefore + 1, await db.GenerationJobs.CountAsync());
                Assert.Equal(usageBefore + 1, await db.UsageTransactions.CountAsync());
            }

            Assert.Equal(providerCallsBefore, factory.Calls.Calls(FakeProviderKind.Movie));
            Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
        }
        finally
        {
            await DropGenerationJobCommitFaultAsync();
        }
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<TaslimDbContext>()
            .Database.ExecuteSqlRawAsync(sql);
    }

    private async Task DropClipLinkCommitFaultAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS \"synthetic_fail_movie_clip_link_commit\" ON \"MovieClips\";");
        await db.Database.ExecuteSqlRawAsync("DROP FUNCTION IF EXISTS \"synthetic_fail_movie_clip_link_commit_fn\"();");
    }

    private async Task DropGenerationJobCommitFaultAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS \"synthetic_fail_movie_job_commit\" ON \"GenerationJobs\";");
        await db.Database.ExecuteSqlRawAsync("DROP FUNCTION IF EXISTS \"synthetic_fail_movie_job_commit_fn\"();");
    }
}
