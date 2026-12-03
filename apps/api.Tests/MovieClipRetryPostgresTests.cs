using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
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
    private readonly MovieClipCommitAcknowledgementLossState commitAcknowledgementLoss = new();
    private readonly MovieClipCommitAcknowledgementCommandObserver commitCommandObserver;
    private readonly MovieClipCommitAcknowledgementTransactionObserver commitTransactionObserver;

    public MovieClipCreationCollisionGate CollisionGate { get; } = new();
    public MovieSnapshotVersionReadBarrier SnapshotVersionBarrier { get; } = new();

    public MovieClipRetryPostgresApiFactory()
    {
        commitCommandObserver = new MovieClipCommitAcknowledgementCommandObserver(commitAcknowledgementLoss);
        commitTransactionObserver = new MovieClipCommitAcknowledgementTransactionObserver(commitAcknowledgementLoss);
    }

    public void ArmLostClipLinkCommitAcknowledgement() => commitAcknowledgementLoss.Arm();
    public void ArmLostClipSnapshotCommitAcknowledgement() => commitAcknowledgementLoss.ArmForClipSnapshot();
    public bool LostClipLinkCommitAcknowledgement => commitAcknowledgementLoss.AcknowledgementLost;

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
                    .AddInterceptors(
                        serviceProvider.GetRequiredService<MovieSnapshotVersionReadBarrier>(),
                        commitCommandObserver,
                        commitTransactionObserver));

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

// CreateAsync commits the job, reservation, and clip link atomically, so a deferred
// constraint failure rolls back the whole graph. Model the uncertain outcome by
// throwing only after the matching PostgreSQL transaction has actually committed.
public sealed class MovieClipCommitAcknowledgementLossState
{
    [Flags]
    private enum ObservedWrites { None = 0, Job = 1, Reservation = 2, ClipLink = 4, MovieClip = 8, Snapshot = 16 }

    private const ObservedWrites RequiredJobWrites = ObservedWrites.Job | ObservedWrites.Reservation | ObservedWrites.ClipLink;
    private const ObservedWrites RequiredClipSnapshotWrites = ObservedWrites.MovieClip | ObservedWrites.Snapshot;
    private readonly ConcurrentDictionary<DbTransaction, ObservedWrites> writes = new(ReferenceEqualityComparer.Instance);
    private int armed;
    private int acknowledgementLost;

    public bool AcknowledgementLost => Volatile.Read(ref acknowledgementLost) == 1;

    public void Arm()
    {
        writes.Clear();
        Volatile.Write(ref acknowledgementLost, 0);
        Volatile.Write(ref armed, 1);
    }

    public void ArmForClipSnapshot()
    {
        writes.Clear();
        Volatile.Write(ref acknowledgementLost, 0);
        Volatile.Write(ref armed, 2);
    }

    public void Observe(DbCommand command)
    {
        var mode = Volatile.Read(ref armed);
        if (mode == 0 || command.Transaction is not { } transaction) return;
        var observed = ObservedWrites.None;
        if (mode == 1)
        {
            if (command.CommandText.Contains("INSERT INTO \"GenerationJobs\"", StringComparison.Ordinal))
                observed |= ObservedWrites.Job;
            if (command.CommandText.Contains("INSERT INTO \"UsageTransactions\"", StringComparison.Ordinal))
                observed |= ObservedWrites.Reservation;
            if (command.CommandText.Contains("UPDATE \"MovieClips\"", StringComparison.Ordinal))
                observed |= ObservedWrites.ClipLink;
        }
        else if (mode == 2)
        {
            if (command.CommandText.Contains("INSERT INTO \"MovieClips\"", StringComparison.Ordinal))
                observed |= ObservedWrites.MovieClip;
            if (command.CommandText.Contains("INSERT INTO \"MovieCharacterContinuitySnapshots\"", StringComparison.Ordinal))
                observed |= ObservedWrites.Snapshot;
        }
        if (observed != ObservedWrites.None)
            writes.AddOrUpdate(transaction, observed, (_, previous) => previous | observed);
    }

    public bool TryLoseAcknowledgement(DbTransaction transaction)
    {
        var mode = Volatile.Read(ref armed);
        var requiredWrites = mode switch
        {
            1 => RequiredJobWrites,
            2 => RequiredClipSnapshotWrites,
            _ => ObservedWrites.None,
        };
        if (mode == 0 || !writes.TryRemove(transaction, out var observed)
            || (observed & requiredWrites) != requiredWrites)
            return false;
        if (Interlocked.CompareExchange(ref armed, 0, mode) != mode) return false;
        Volatile.Write(ref acknowledgementLost, 1);
        return true;
    }
}

public sealed class MovieClipCommitAcknowledgementCommandObserver(MovieClipCommitAcknowledgementLossState state)
    : DbCommandInterceptor
{
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        state.Observe(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        state.Observe(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        state.Observe(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        state.Observe(command);
        return ValueTask.FromResult(result);
    }
}

public sealed class MovieClipCommitAcknowledgementTransactionObserver(MovieClipCommitAcknowledgementLossState state)
    : DbTransactionInterceptor
{
    public override Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (state.TryLoseAcknowledgement(transaction))
            throw new IOException("Synthetic Movie clip-link transaction commit acknowledgement loss.");
        return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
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
    public async Task Lost_clip_snapshot_commit_ack_is_resolved_by_same_key_replay_without_extra_job_or_charge()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Synthetic PostgreSQL clip/snapshot commit acknowledgement loss");
        var key = $"pg-movie-claim-commit-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var request = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "PostgreSQL clip/snapshot commit acknowledgement loss" });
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
        factory.ArmLostClipSnapshotCommitAcknowledgement();
        using (var failed = await MovieOperationalFixtures.SendWithCsrfAsync(
                   client, HttpMethod.Post, path, request, idempotencyKey: key))
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.True(factory.LostClipLinkCommitAcknowledgement);

        Guid committedClipId;
        using (var afterCommitFailureScope = factory.Services.CreateScope())
        {
            var db = afterCommitFailureScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var pendingClip = Assert.Single(await db.MovieClips.AsNoTracking()
                .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
            committedClipId = pendingClip.Id;
            Assert.Equal(key, pendingClip.IdempotencyKey);
            Assert.NotNull(pendingClip.IdempotencyUserId);
            Assert.Null(pendingClip.GenerationJobId);
            Assert.NotNull(pendingClip.PendingGenerationJobJson);
            Assert.Single(await db.MovieCharacterContinuitySnapshots.AsNoTracking()
                .Where(item => item.MovieProjectId == fixture.Project.Project.Id
                    && item.MovieShotId == fixture.Shot.Id).ToListAsync());
            Assert.Empty(await db.GenerationJobs.AsNoTracking()
                .Where(item => item.IdempotencyKey == key).ToListAsync());
            Assert.Equal(clipsBefore + 1, await db.MovieClips.CountAsync(
                item => item.MovieProjectId == fixture.Project.Project.Id));
            Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(
                item => item.MovieProjectId == fixture.Project.Project.Id));
            Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
            Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        }

        using var replay = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, request, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        var response = JsonSerializer.Deserialize<MovieStudioGenerationResponse>(
            await replay.Content.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(committedClipId, response.ClipId);

        using (var finalScope = factory.Services.CreateScope())
        {
            var db = finalScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = Assert.Single(await db.GenerationJobs.AsNoTracking()
                .Where(item => item.IdempotencyKey == key).ToListAsync());
            Assert.Equal(response.Job.Id, job.Id);
            var clip = Assert.Single(await db.MovieClips.AsNoTracking()
                .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
            Assert.Equal(committedClipId, clip.Id);
            Assert.Equal(job.Id, clip.GenerationJobId);
            Assert.Null(clip.PendingGenerationJobJson);
            var reservation = Assert.Single(await db.UsageTransactions.AsNoTracking()
                .Where(item => item.RequestId == $"generation:{job.Id:N}").ToListAsync());
            Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
            Assert.Equal(0m, reservation.ChargedAmount);
            Assert.Equal(0m, reservation.ProviderCostUsd);
            Assert.Null(reservation.CompletedAt);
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
    public async Task Concurrent_identical_same_key_requests_reuse_one_clip_snapshot_job_and_reservation()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Synthetic PostgreSQL identical same-key requests");
        var key = $"pg-movie-identical-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var request = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "PostgreSQL identical same-key request" });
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
            client, HttpMethod.Post, path, request, idempotencyKey: key);
        await factory.SnapshotVersionBarrier.WaitForFirstReadAsync().WaitAsync(TimeSpan.FromSeconds(40));
        var replayTask = MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, request, idempotencyKey: key);
        await factory.SnapshotVersionBarrier.WaitForTwoReadsAsync().WaitAsync(TimeSpan.FromSeconds(40));
        await Task.WhenAll(firstTask, replayTask).WaitAsync(TimeSpan.FromSeconds(90));

        using var first = await firstTask;
        using var replay = await replayTask;
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var firstResponse = JsonSerializer.Deserialize<MovieStudioGenerationResponse>(
            await first.Content.ReadAsStringAsync(), options)!;
        var replayResponse = JsonSerializer.Deserialize<MovieStudioGenerationResponse>(
            await replay.Content.ReadAsStringAsync(), options)!;
        Assert.Equal(firstResponse.Job.Id, replayResponse.Job.Id);
        Assert.Equal(firstResponse.ClipId, replayResponse.ClipId);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = Assert.Single(await db.GenerationJobs.AsNoTracking()
                .Where(item => item.IdempotencyKey == key).ToListAsync());
            var clip = Assert.Single(await db.MovieClips.AsNoTracking()
                .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
            Assert.Equal(firstResponse.ClipId, clip.Id);
            Assert.Equal(job.Id, clip.GenerationJobId);
            Assert.Null(clip.PendingGenerationJobJson);
            var reservation = Assert.Single(await db.UsageTransactions.AsNoTracking()
                .Where(item => item.RequestId == $"generation:{job.Id:N}").ToListAsync());
            Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
            Assert.Equal(0m, reservation.ChargedAmount);
            Assert.Equal(0m, reservation.ProviderCostUsd);
            Assert.Null(reservation.CompletedAt);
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
    public async Task Lost_clip_link_commit_ack_is_resolved_by_same_key_replay_without_duplicate_reservation()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Synthetic PostgreSQL clip-link commit acknowledgement loss");
        var key = $"pg-movie-link-commit-{Guid.NewGuid():N}";
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var request = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "PostgreSQL clip-link commit acknowledgement loss" });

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
        factory.ArmLostClipLinkCommitAcknowledgement();
        using (var failed = await MovieOperationalFixtures.SendWithCsrfAsync(
                   client, HttpMethod.Post, path, request, idempotencyKey: key))
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.True(factory.LostClipLinkCommitAcknowledgement);

        Guid committedJobId;
        Guid committedClipId;
        using (var afterCommitFailureScope = factory.Services.CreateScope())
        {
            var db = afterCommitFailureScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var committedJob = Assert.Single(await db.GenerationJobs.AsNoTracking()
                .Where(item => item.IdempotencyKey == key).ToListAsync());
            committedJobId = committedJob.Id;
            Assert.Equal("PostgreSQL clip-link commit acknowledgement loss", committedJob.Title);
            var persistedClip = Assert.Single(await db.MovieClips.AsNoTracking()
                .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
            committedClipId = persistedClip.Id;
            Assert.Equal(committedJob.Id, persistedClip.GenerationJobId);
            Assert.Single(await db.UsageTransactions.AsNoTracking()
                .Where(item => item.RequestId == $"generation:{committedJob.Id:N}").ToListAsync());
            Assert.Equal(clipsBefore + 1, await db.MovieClips.CountAsync(
                item => item.MovieProjectId == fixture.Project.Project.Id));
            Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(
                item => item.MovieProjectId == fixture.Project.Project.Id));
            Assert.Equal(jobsBefore + 1, await db.GenerationJobs.CountAsync());
            Assert.Equal(usageBefore + 1, await db.UsageTransactions.CountAsync());
        }

        using var replay = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, request, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        var replayed = JsonSerializer.Deserialize<MovieStudioGenerationResponse>(
            await replay.Content.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(committedJobId, replayed.Job.Id);
        Assert.Equal(committedClipId, replayed.ClipId);

        using (var finalScope = factory.Services.CreateScope())
        {
            var db = finalScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = Assert.Single(await db.GenerationJobs.AsNoTracking()
                .Where(item => item.IdempotencyKey == key).ToListAsync());
            Assert.Equal(committedJobId, job.Id);
            var clip = Assert.Single(await db.MovieClips.AsNoTracking()
                .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
            Assert.Equal(committedClipId, clip.Id);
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
                var pendingClip = Assert.Single(await db.MovieClips.AsNoTracking()
                    .Where(item => item.MovieProjectId == fixture.Project.Project.Id).ToListAsync());
                Assert.Equal(key, pendingClip.IdempotencyKey);
                Assert.Null(pendingClip.GenerationJobId);
                Assert.NotNull(pendingClip.PendingGenerationJobJson);
                Assert.Equal(clipsBefore + 1, await db.MovieClips.CountAsync(
                    item => item.MovieProjectId == fixture.Project.Project.Id));
                Assert.Equal(snapshotsBefore + 1, await db.MovieCharacterContinuitySnapshots.CountAsync(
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

    private async Task DropGenerationJobCommitFaultAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS \"synthetic_fail_movie_job_commit\" ON \"GenerationJobs\";");
        await db.Database.ExecuteSqlRawAsync("DROP FUNCTION IF EXISTS \"synthetic_fail_movie_job_commit_fn\"();");
    }
}

public sealed class MovieClipRetryPostgresCommitIsolationTests
{
    private const string InjectedCommitFailure = "Synthetic Movie generation-job commit failure.";

    [DisposablePostgresFact]
    public async Task Postgres_overlapping_conflicting_key_requests_isolate_a_failed_commit()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!);
        var schema = $"movie_clip_retry_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        await using (var createSchema = admin.CreateCommand())
        {
            createSchema.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await createSchema.ExecuteNonQueryAsync();
        }

        connection.SearchPath = schema;
        connection.Pooling = false;
        try
        {
            await using (var bootstrap = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(connection.ConnectionString)
                .Options))
            {
                // EnsureCreated may see tables in public and leave this per-test schema empty.
                await bootstrap.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            }

            using var factory = new MovieClipCommitIsolationApiFactory(connection.ConnectionString);
            using var client = factory.CreateClient();

            var movie = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "PostgreSQL idempotency commit isolation");
            var path = $"/api/movie-studio/shots/{movie.Shot.Id}/generate";
            var key = $"movie-pg-conflict-{Guid.NewGuid():N}";
            var requestA = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
                factory, path, new { title = "PostgreSQL candidate A" });
            var requestB = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
                factory, path, new { title = "PostgreSQL candidate B" });
            var clipsBefore = await ClipCountAsync(factory, movie.Project.Project.Id);
            var snapshotsBefore = await SnapshotCountAsync(factory, movie.Project.Project.Id);
            var usagesBefore = await UsageCountAsync(factory);

            factory.Gate.Register(key);
            factory.CommitFailure.ArmForGenerationJobTransaction(key);
            var canonicalTask = CaptureAsync(client, path, requestA, key);
            await factory.Gate.WaitForFirstArrivalAsync(key).WaitAsync(TimeSpan.FromSeconds(30));

            // The durable owner/key claim now rejects a different payload before it
            // reaches job creation. Keep the canonical request parked at that seam,
            // prove the conflicting replay is rejected, then release it so the
            // generation-job transaction commit is the boundary faulted below.
            try
            {
                var conflictingAttempt = await CaptureAsync(client, path, requestB, key)
                    .WaitAsync(TimeSpan.FromSeconds(30));
                var conflictingSummary = conflictingAttempt.Response is { } conflictingResponse
                    ? $"HTTP {(int)conflictingResponse.StatusCode} {await conflictingResponse.Content.ReadAsStringAsync()}"
                    : conflictingAttempt.Exception?.ToString() ?? "no response";
                Assert.True(conflictingAttempt.Response?.StatusCode == HttpStatusCode.BadRequest,
                    $"A conflicting payload must be rejected at the durable claim boundary. {conflictingSummary}");
                using (var rejection = JsonDocument.Parse(await conflictingAttempt.Response!.Content.ReadAsStringAsync()))
                    Assert.Equal("IDEMPOTENCY_KEY_REUSED", rejection.RootElement.GetProperty("error").GetProperty("code").GetString());
            }
            finally
            {
                factory.Gate.ReleaseFirstArrival(key);
            }

            var failedAttempt = await canonicalTask.WaitAsync(TimeSpan.FromSeconds(60));
            await AssertInjectedFailureAsync(failedAttempt);
            Assert.True(factory.CommitFailure.Failed is not null,
                "The canonical generation-job commit should have been faulted after claim arbitration.");
            var failedJob = factory.CommitFailure.Failed!;
            Assert.Equal(requestA["title"].GetString(), failedJob.Title);

            var pendingClaim = await SingleClipAsync(factory, movie.Project.Project.Id);
            Assert.Equal(clipsBefore + 1, await ClipCountAsync(factory, movie.Project.Project.Id));
            Assert.Equal(snapshotsBefore + 1, await SnapshotCountAsync(factory, movie.Project.Project.Id));
            Assert.Equal(key, pendingClaim.IdempotencyKey);
            Assert.Null(pendingClaim.GenerationJobId);
            Assert.NotNull(pendingClaim.PendingGenerationJobJson);
            Assert.Equal(0, await JobCountAsync(factory, key));
            Assert.Equal(0, await ReservationCountAsync(factory, failedJob.Id));
            Assert.Equal(usagesBefore, await UsageCountAsync(factory));
            Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));

            // The durable claim survives the failed job commit. Its identical replay
            // resumes that claim and creates exactly one job/reservation without a
            // second clip or snapshot.
            using var canonicalRetry = await MovieOperationalFixtures.SendWithCsrfAsync(
                client, HttpMethod.Post, path, requestA, null, key);
            Assert.Equal(HttpStatusCode.Accepted, canonicalRetry.StatusCode);
            var accepted = await ReadGenerationAsync(canonicalRetry);
            Assert.NotEqual(accepted.Job.Id, failedJob.Id);
            var afterRetry = await SingleClipAsync(factory, movie.Project.Project.Id);
            Assert.Equal(accepted.ClipId, afterRetry.Id);
            Assert.Equal(accepted.Job.Id, afterRetry.GenerationJobId);
            Assert.Equal(clipsBefore + 1, await ClipCountAsync(factory, movie.Project.Project.Id));
            Assert.Equal(snapshotsBefore + 1, await SnapshotCountAsync(factory, movie.Project.Project.Id));
            Assert.Equal(1, await JobCountAsync(factory, key));
            Assert.Equal(1, await ReservationCountAsync(factory, accepted.Job.Id));
            Assert.Equal(usagesBefore + 1, await UsageCountAsync(factory));
            Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));

            // A different payload remains rejected after the canonical job commits.
            using var replay = await MovieOperationalFixtures.SendWithCsrfAsync(
                client, HttpMethod.Post, path, requestB, null, key);
            var replayBody = await replay.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            using (var rejection = JsonDocument.Parse(replayBody))
                Assert.Equal("IDEMPOTENCY_KEY_REUSED", rejection.RootElement.GetProperty("error").GetProperty("code").GetString());

            var canonicalAfterReplay = await SingleClipAsync(factory, movie.Project.Project.Id);
            Assert.Equal(accepted.ClipId, canonicalAfterReplay.Id);
            Assert.Equal(accepted.Job.Id, canonicalAfterReplay.GenerationJobId);
            Assert.Equal(clipsBefore + 1, await ClipCountAsync(factory, movie.Project.Project.Id));
            Assert.Equal(snapshotsBefore + 1, await SnapshotCountAsync(factory, movie.Project.Project.Id));
            Assert.Equal(1, await JobCountAsync(factory, key));
            Assert.Equal(1, await ReservationCountAsync(factory, accepted.Job.Id));
            Assert.Equal(usagesBefore + 1, await UsageCountAsync(factory));
            Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
        }
        finally
        {
            await using var dropSchema = admin.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA \"{schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private static async Task<CapturedRequest> CaptureAsync(HttpClient client, string path, object payload, string key)
    {
        try
        {
            var response = await MovieOperationalFixtures.SendWithCsrfAsync(
                client, HttpMethod.Post, path, payload, null, key);
            return new CapturedRequest(response, null);
        }
        catch (Exception exception)
        {
            // TestServer may either serialize an unhandled test fault as HTTP 500 or
            // propagate the original exception through its in-process client handler.
            return new CapturedRequest(null, exception);
        }
    }

    private static Task AssertInjectedFailureAsync(CapturedRequest failed)
    {
        if (failed.Response is not null)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.Response.StatusCode);
            return Task.CompletedTask;
        }

        Assert.NotNull(failed.Exception);
        Assert.Contains(InjectedCommitFailure, failed.Exception!.ToString());
        return Task.CompletedTask;
    }

    private static async Task<MovieStudioGenerationResponse> ReadGenerationAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<MovieStudioGenerationResponse>(
            body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static async Task<int> ClipCountAsync(MovieClipCommitIsolationApiFactory factory, Guid movieProjectId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.MovieClips.AsNoTracking().CountAsync(item => item.MovieProjectId == movieProjectId);
    }

    private static async Task<int> SnapshotCountAsync(MovieClipCommitIsolationApiFactory factory, Guid movieProjectId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.MovieCharacterContinuitySnapshots.AsNoTracking()
            .CountAsync(item => item.MovieProjectId == movieProjectId);
    }

    private static async Task<MovieClip> SingleClipAsync(MovieClipCommitIsolationApiFactory factory, Guid movieProjectId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var clips = await db.MovieClips.AsNoTracking()
            .Where(item => item.MovieProjectId == movieProjectId)
            .ToListAsync();
        return Assert.Single(clips);
    }

    private static async Task<int> JobCountAsync(MovieClipCommitIsolationApiFactory factory, string idempotencyKey)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.GenerationJobs.AsNoTracking().CountAsync(item => item.IdempotencyKey == idempotencyKey);
    }

    private static async Task<int> ReservationCountAsync(MovieClipCommitIsolationApiFactory factory, Guid jobId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.UsageTransactions.AsNoTracking().CountAsync(item => item.RequestId == $"generation:{jobId:N}");
    }

    private static async Task<int> UsageCountAsync(MovieClipCommitIsolationApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.UsageTransactions.AsNoTracking().CountAsync();
    }

    private sealed record CapturedRequest(HttpResponseMessage? Response, Exception? Exception);

    private sealed class MovieClipCommitIsolationApiFactory : MovieClipIdempotencyNoWorkerApiFactory
    {
        private readonly string connectionString;
        private readonly GenerationJobCommitFailureState commitState = new();
        private readonly GenerationJobTransactionObserver transactionObserver;
        private readonly FailGenerationJobCommitOnceInterceptor commitFailure;

        public MovieClipCommitIsolationApiFactory(string connectionString)
        {
            this.connectionString = connectionString;
            transactionObserver = new GenerationJobTransactionObserver(commitState);
            commitFailure = new FailGenerationJobCommitOnceInterceptor(commitState);
        }

        public MovieClipIdempotencyCollisionGate Gate { get; } = new();
        public GenerationJobCommitFailureState CommitFailure => commitState;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options
                    .UseNpgsql(connectionString)
                    .AddInterceptors(transactionObserver, commitFailure));
                services.RemoveAll<IGenerationJobService>();
                services.AddSingleton(Gate);
                services.AddScoped<IGenerationJobService>(sp => new MovieClipIdempotencyCollisionJobService(
                    ActivatorUtilities.CreateInstance<GenerationJobService>(sp),
                    sp.GetRequiredService<MovieClipIdempotencyCollisionGate>()));
            });
        }
    }

    private sealed class GenerationJobTransactionObserver(GenerationJobCommitFailureState state) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            state.Observe(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            state.Observe(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            state.Observe(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            state.Observe(command);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailGenerationJobCommitOnceInterceptor(GenerationJobCommitFailureState state) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (state.TryFail(transaction, eventData.Context))
                throw new IOException(InjectedCommitFailure);
            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }
    }

    private sealed record FailedJob(Guid Id, string? Title);

    [Flags]
    private enum ObservedWrites { None = 0, Job = 1, Reservation = 2 }

    private sealed class GenerationJobCommitFailureState
    {
        private readonly ConcurrentDictionary<DbTransaction, ObservedWrites> writes = new(ReferenceEqualityComparer.Instance);
        private string? armedKey;
        private FailedJob? failed;

        public FailedJob? Failed => Volatile.Read(ref failed);

        public void ArmForGenerationJobTransaction(string key) => Volatile.Write(ref armedKey, key);

        public void Observe(DbCommand command)
        {
            if (Volatile.Read(ref armedKey) is null || command.Transaction is not { } transaction) return;
            var observed = ObservedWrites.None;
            if (command.CommandText.Contains("INSERT INTO \"GenerationJobs\" (", StringComparison.Ordinal))
                observed |= ObservedWrites.Job;
            if (command.CommandText.Contains("INSERT INTO \"UsageTransactions\" (", StringComparison.Ordinal))
                observed |= ObservedWrites.Reservation;
            if (observed != ObservedWrites.None)
                writes.AddOrUpdate(transaction, observed, (_, previous) => previous | observed);
        }

        public bool TryFail(DbTransaction transaction, DbContext? db)
        {
            var key = Volatile.Read(ref armedKey);
            if (key is null || db is null || !writes.TryRemove(transaction, out var observed)
                || observed != (ObservedWrites.Job | ObservedWrites.Reservation)) return false;

            // SaveChanges has returned before this commit callback. Match the saved job
            // and its own reservation, so another operation or a read cannot consume the fault.
            var job = db.ChangeTracker.Entries<GenerationJob>()
                .SingleOrDefault(entry => entry.State == EntityState.Unchanged && entry.Entity.IdempotencyKey == key)?.Entity;
            if (job is null || !db.ChangeTracker.Entries<UsageTransaction>().Any(entry => entry.State == EntityState.Unchanged
                && entry.Entity.GenerationJobId == job.Id && entry.Entity.RequestId == $"generation:{job.Id:N}")) return false;
            if (Interlocked.CompareExchange(ref failed, new FailedJob(job.Id, job.Title), null) is not null) return false;
            Volatile.Write(ref armedKey, null);
            return true;
        }
    }

}
