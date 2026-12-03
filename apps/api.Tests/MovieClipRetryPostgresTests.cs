using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
/// PostgreSQL-only fault-injection coverage for the Movie clip idempotency boundary.
/// The existing #874 HTTP collision tests pin a conflicting-payload race on SQLite;
/// this test exercises the same API and deterministic rendezvous on a disposable
/// PostgreSQL schema while the first job/reservation transaction fails before commit.
/// </summary>
public sealed class MovieClipRetryPostgresTests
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
                await bootstrap.Database.EnsureCreatedAsync();
            }

            using var factory = new MovieClipRetryPostgresApiFactory(connection.ConnectionString);
            using var client = factory.CreateClient();

            var movie = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "PostgreSQL idempotency commit isolation");
            var path = $"/api/movie-studio/shots/{movie.Shot.Id}/generate";
            var key = $"movie-pg-conflict-{Guid.NewGuid():N}";
            var requestA = new { title = "PostgreSQL candidate A" };
            var requestB = new { title = "PostgreSQL candidate B" };
            var clipsBefore = await ClipCountAsync(factory, movie.Project.Project.Id);
            var usagesBefore = await UsageCountAsync(factory);

            factory.Gate.Register(key);
            factory.CommitFailure.ArmForGenerationJobTransaction(key);
            var attempts = await Task.WhenAll(
                CaptureAsync(client, path, requestA, key),
                CaptureAsync(client, path, requestB, key));

            var failedJob = Assert.IsType<FailedJob>(factory.CommitFailure.Failed);
            var acceptedPosition = Assert.Single(Enumerable.Range(0, attempts.Length),
                index => attempts[index].Response?.StatusCode == HttpStatusCode.Accepted);
            var failedPosition = Assert.Single(Enumerable.Range(0, attempts.Length), index => index != acceptedPosition);
            await AssertInjectedFailureAsync(attempts[failedPosition]);

            var accepted = await ReadGenerationAsync(attempts[acceptedPosition].Response!);
            var failedPayload = acceptedPosition == 0 ? requestB : requestA;
            Assert.Equal(failedPayload.title, failedJob.Title);
            Assert.NotEqual(accepted.Job.Id, failedJob.Id);
            var afterRace = await SingleClipAsync(factory, movie.Project.Project.Id);
            Assert.Equal(clipsBefore + 1, await ClipCountAsync(factory, movie.Project.Project.Id));
            Assert.Equal(accepted.ClipId, afterRace.Id);
            Assert.Equal(accepted.Job.Id, afterRace.GenerationJobId);
            Assert.Equal(1, await JobCountAsync(factory, key));
            Assert.Equal(1, await ReservationCountAsync(factory, accepted.Job.Id));
            Assert.Equal(usagesBefore + 1, await UsageCountAsync(factory));
            Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));

            // The request whose job transaction rolled back is now a genuine conflicting
            // replay. It must be rejected without adding another speculative clip or
            // changing the sole committed job/reservation.
            using var replay = await MovieOperationalFixtures.SendWithCsrfAsync(
                client, HttpMethod.Post, path, failedPayload, null, key);
            var replayBody = await replay.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            using (var rejection = JsonDocument.Parse(replayBody))
                Assert.Equal("IDEMPOTENCY_KEY_REUSED", rejection.RootElement.GetProperty("error").GetProperty("code").GetString());

            var canonicalAfterReplay = await SingleClipAsync(factory, movie.Project.Project.Id);
            Assert.Equal(accepted.ClipId, canonicalAfterReplay.Id);
            Assert.Equal(accepted.Job.Id, canonicalAfterReplay.GenerationJobId);
            Assert.Equal(clipsBefore + 1, await ClipCountAsync(factory, movie.Project.Project.Id));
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

    private static async Task<int> ClipCountAsync(MovieClipRetryPostgresApiFactory factory, Guid movieProjectId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.MovieClips.AsNoTracking().CountAsync(item => item.MovieProjectId == movieProjectId);
    }

    private static async Task<MovieClip> SingleClipAsync(MovieClipRetryPostgresApiFactory factory, Guid movieProjectId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var clips = await db.MovieClips.AsNoTracking()
            .Where(item => item.MovieProjectId == movieProjectId)
            .ToListAsync();
        return Assert.Single(clips);
    }

    private static async Task<int> JobCountAsync(MovieClipRetryPostgresApiFactory factory, string idempotencyKey)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.GenerationJobs.AsNoTracking().CountAsync(item => item.IdempotencyKey == idempotencyKey);
    }

    private static async Task<int> ReservationCountAsync(MovieClipRetryPostgresApiFactory factory, Guid jobId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.UsageTransactions.AsNoTracking().CountAsync(item => item.RequestId == $"generation:{jobId:N}");
    }

    private static async Task<int> UsageCountAsync(MovieClipRetryPostgresApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.UsageTransactions.AsNoTracking().CountAsync();
    }

    private sealed record CapturedRequest(HttpResponseMessage? Response, Exception? Exception);

    private sealed class MovieClipRetryPostgresApiFactory : MovieClipIdempotencyNoWorkerApiFactory
    {
        private readonly string connectionString;
        private readonly GenerationJobCommitFailureState commitState = new();
        private readonly GenerationJobTransactionObserver transactionObserver;
        private readonly FailGenerationJobCommitOnceInterceptor commitFailure;

        public MovieClipRetryPostgresApiFactory(string connectionString)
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
