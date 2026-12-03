using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Authorization;
using Taslim.Api.Documents;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Images;
using Taslim.Api.Movies;
using Taslim.Api.Music;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Usage;
using Taslim.Api.Voice;
using Xunit;

namespace Taslim.Api.Tests;

public sealed partial class MovieFinalAssemblyQueueRedrive696Tests
{
    [Fact]
    public async Task Sqlite_assembly_job_link_and_usage_publish_once_across_faults_and_racing_retries()
    {
        var directory = Directory.CreateTempSubdirectory("assembly-publish-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "movie.db"), Pooling = false,
            };
            await VerifyAtomicPublication(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection.ToString()));
        }
        finally { directory.Delete(recursive: true); }
    }

    [DisposablePostgresFact]
    public async Task Postgres_assembly_job_link_and_usage_publish_once_across_faults_and_racing_retries()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Postgres"));
        var schema = $"movie_publish_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA \"{schema}\"";
        await command.ExecuteNonQueryAsync();
        try
        {
            connection.SearchPath = schema;
            connection.Pooling = false;
            await VerifyAtomicPublication(new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(connection.ConnectionString));
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA \"{schema}\" CASCADE";
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task VerifyAtomicPublication(DbContextOptionsBuilder<TaslimDbContext> builder)
    {
        // Each observer has its own connection. It sees only committed transactions.
        var options = builder.Options;
        await using var observer = new TaslimDbContext(options);
        await observer.Database.EnsureCreatedAsync();
        var world = await SeedAsync(observer);
        var commit = new PublicationCommit();
        var linkFault = new RejectAssemblyLinkOnce();
        await using var writer = new TaslimDbContext(builder.AddInterceptors(commit, linkFault).Options);
        var enqueue = new ObservedAssemblyQueue(writer, commit);
        var jobs = RealAssemblyJobs(writer, enqueue);
        var service = CreateService(writer, jobs);
        Task<MovieFinalAssemblyDto?> Submit() =>
            service.RequestAsync(world.UserId, world.MovieId, AssemblyRequest(), Key, CancellationToken.None);

        // A fault at the link write happens after inserting the pending job, before reservation
        // or publication. Nothing worker-visible may survive this failed transaction.
        await Assert.ThrowsAsync<IOException>(Submit);
        Assert.True(linkFault.Observed);
        Assert.Equal(0, enqueue.Calls);
        Assert.False(await observer.GenerationJobs.AnyAsync());
        Assert.False(await observer.UsageTransactions.AnyAsync());

        // Even after the real queue SQL runs, the worker cannot see any part of the transaction.
        // Losing the connection at this point must roll back both links and the usage reservation.
        async Task BeforeCommit(Guid jobId)
        {
            await using var workerBeforeCommit = new TaslimDbContext(options);
            Assert.Null(await RunClaimAsync(workerBeforeCommit));
            Assert.False(await observer.GenerationJobs.AsNoTracking().AnyAsync(job => job.Id == jobId));
            Assert.False(await observer.UsageTransactions.AsNoTracking().AnyAsync(row => row.GenerationJobId == jobId));
            Assert.Null(await observer.MovieAssemblies.AsNoTracking().Select(row => row.GenerationJobId).SingleAsync());
        }
        enqueue.AfterEnqueue = async jobId =>
        {
            await BeforeCommit(jobId);
            throw new IOException("Synthetic queue failure before commit");
        };
        Assert.Equal(MovieAssemblyStatuses.Failed, (await Submit())!.Status);
        var target = await observer.MovieAssemblies.AsNoTracking().SingleAsync();
        Assert.Null(target.GenerationJobId);
        Assert.Equal(GenerationJobErrorCodes.MovieAssemblyQueueFailed, target.LastErrorCode);
        Assert.False(await observer.GenerationJobs.AnyAsync());
        Assert.False(await observer.UsageTransactions.AnyAsync());

        // A process can also disappear after first persisting the plan without reaching job
        // creation. A fresh plan still belongs to its writer. Only an expired plan can re-drive.
        var plannedCheckpoint = "{\"phase\":\"planned\",\"progressPercent\":0}";
        await observer.MovieAssemblies.Where(row => row.Id == target.Id).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.Status, MovieAssemblyStatuses.Planned)
            .SetProperty(row => row.CheckpointJson, plannedCheckpoint)
            .SetProperty(row => row.LastErrorCode, (string?)null)
            .SetProperty(row => row.UpdatedAt, DateTime.UtcNow));
        writer.ChangeTracker.Clear();
        Assert.Equal(MovieAssemblyStatuses.Planned, (await Submit())!.Status);
        Assert.Equal(1, enqueue.Calls);
        await observer.MovieAssemblies.Where(row => row.Id == target.Id).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.UpdatedAt, DateTime.UtcNow.AddHours(-1)));
        writer.ChangeTracker.Clear();

        // Hold the first re-drive before commit while an independent requester retries the same key.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        enqueue.AfterEnqueue = async jobId =>
        {
            await BeforeCommit(jobId);
            entered.SetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(20));
        };
        var winner = Submit();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await using var contender = new TaslimDbContext(options);
            var competingQueue = new ObservedAssemblyQueue(contender, new PublicationCommit());
            var competing = await CreateService(contender, RealAssemblyJobs(contender, competingQueue))
                .RequestAsync(world.UserId, world.MovieId, AssemblyRequest(), Key, CancellationToken.None);
            Assert.Equal(target.Id, competing!.Id);
            Assert.Equal(0, competingQueue.Calls);
        }
        finally { resume.TrySetResult(); }

        var published = await winner;
        Assert.Equal(target.Id, published!.Id);
        var initialJob = await observer.GenerationJobs.AsNoTracking().SingleAsync();
        Assert.Equal(initialJob.Id, published.GenerationJobId);
        Assert.Equal(GenerationJobStatus.Queued, initialJob.Status);
        Assert.Equal(initialJob.Id, (await observer.UsageTransactions.AsNoTracking().SingleAsync()).GenerationJobId);
        Assert.Equal(initialJob.Id, (await Submit())!.GenerationJobId);
        Assert.Equal(2, enqueue.Calls);

        // An ordinary failed/cancelled execution can only transfer to an explicit retry.
        // Run a worker checkpoint after the database commits but before the retry returns.
        var originalWorkerClaim = await RaceClaimAsync(options, initialJob.Id);
        await observer.GenerationJobs.Where(job => job.Id == initialJob.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, GenerationJobStatus.Failed));
        await observer.MovieAssemblies.Where(row => row.Id == target.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, MovieAssemblyStatuses.Failed));
        Assert.Equal(initialJob.Id, (await Submit())!.GenerationJobId);
        enqueue.AfterEnqueue = _ => Task.CompletedTask;
        commit.AfterCommit = async jobId =>
        {
            var queued = await observer.MovieAssemblies.AsNoTracking().SingleAsync();
            Assert.Equal(jobId, queued.GenerationJobId);
            Assert.Contains("retry_resume", queued.CheckpointJson);
            Assert.Equal(MovieAssemblyStatuses.Queued, queued.Status);
            var claimed = await RaceClaimAsync(options, jobId);
            var token = claimed.ConcurrencyToken;
            var store = new MovieFinalAssemblyExecutionStore(observer);
            await store.MarkRunningAsync(jobId, token, CancellationToken.None);
            await store.TouchCheckpointAsync(target.Id, jobId, token, "rendering", 20, CancellationToken.None);
            throw new IOException("Synthetic lost acknowledgement after commit");
        };
        await Assert.ThrowsAsync<IOException>(() => jobs.RetryAsync(world.UserId, initialJob.Id, idempotencyKey: "explicit-retry"));
        commit.AfterCommit = null;
        await writer.SaveChangesAsync();
        var retry = await jobs.RetryAsync(world.UserId, initialJob.Id, idempotencyKey: "explicit-retry");
        var inFlight = await observer.MovieAssemblies.AsNoTracking().SingleAsync();
        Assert.Equal(initialJob.Id, retry!.RetryOfJobId);
        Assert.Equal(GenerationJobStatus.Running, retry.Status);
        Assert.Equal(retry.Id, inFlight.GenerationJobId);
        Assert.Equal(MovieAssemblyStatuses.Assembling, inFlight.Status);
        Assert.Equal(20, inFlight.ProgressPercent);
        Assert.Equal(1, inFlight.AttemptCount);
        Assert.Equal(3, enqueue.Calls);
        Assert.Equal(2, await observer.GenerationJobs.CountAsync());
        Assert.Equal(2, await observer.UsageTransactions.CountAsync());
        Assert.False(await observer.CreditLedgerEntries.AnyAsync());
        await Assert.ThrowsAsync<GenerationJobValidationException>(() => jobs.RetryAsync(world.UserId, initialJob.Id, idempotencyKey: "another-retry"));
        Assert.Equal(2, await observer.GenerationJobs.CountAsync());

        // The initial submitter can also lose its acknowledgement after the worker claims
        // the visible job. Its compensation and its replay must keep the worker checkpoint.
        var secondKey = Key + "-lost-ack";
        commit.AfterCommit = async jobId =>
        {
            var claimed = await RaceClaimAsync(options, jobId);
            var token = claimed.ConcurrencyToken;
            await new MovieFinalAssemblyExecutionStore(observer).MarkRunningAsync(jobId, token, CancellationToken.None);
            throw new IOException("Synthetic lost initial commit acknowledgement");
        };
        await Assert.ThrowsAsync<IOException>(() => service.RequestAsync(world.UserId, world.MovieId, AssemblyRequest(), secondKey, CancellationToken.None));
        commit.AfterCommit = null;
        await writer.SaveChangesAsync();
        var replay = await service.RequestAsync(world.UserId, world.MovieId, AssemblyRequest(), secondKey, CancellationToken.None);
        Assert.Equal(MovieAssemblyStatuses.Assembling, replay!.Status);
        Assert.Equal(GenerationJobStatus.Running, (await observer.GenerationJobs.AsNoTracking().SingleAsync(job => job.Id == replay.GenerationJobId)).Status);
        Assert.Equal(1, replay.AttemptCount);
        Assert.Equal(5, replay.ProgressPercent);
        Assert.Equal(4, enqueue.Calls);
        Assert.Equal(3, await observer.GenerationJobs.CountAsync());
        Assert.Equal(3, await observer.UsageTransactions.CountAsync());
        Assert.False(await observer.CreditLedgerEntries.AnyAsync());

        const string cancellationKey = "independent-cancel-then-retry";
        using var cancel = new CancellationTokenSource();
        enqueue.AfterEnqueue = _ => { cancel.Cancel(); cancel.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RequestAsync(world.UserId, world.MovieId, AssemblyRequest(), cancellationKey, cancel.Token));
        var cancelled = await observer.MovieAssemblies.AsNoTracking().SingleAsync(row => row.IdempotencyKey == cancellationKey);
        Assert.Null(cancelled.GenerationJobId);
        Assert.Equal(MovieAssemblyStatuses.Failed, cancelled.Status);
        Assert.Equal(3, await observer.GenerationJobs.CountAsync());
        Assert.Equal(3, await observer.UsageTransactions.CountAsync());
        enqueue.AfterEnqueue = null;
        commit.AfterCommit = async jobId =>
        {
            var active = await RaceClaimAsync(options, jobId);
            await new MovieFinalAssemblyExecutionStore(observer).MarkRunningAsync(jobId, active.ConcurrencyToken, CancellationToken.None);
        };
        var recovered = await service.RequestAsync(world.UserId, world.MovieId, AssemblyRequest(), cancellationKey, CancellationToken.None);
        commit.AfterCommit = null;
        Assert.NotNull(recovered!.GenerationJobId);
        Assert.Equal(MovieAssemblyStatuses.Assembling, recovered.Status);
        Assert.Equal(GenerationJobStatus.Running.ToString(), recovered.Job!.Status);
        Assert.Equal(4, await observer.GenerationJobs.CountAsync());
        Assert.Equal(4, await observer.UsageTransactions.CountAsync());

        // Legacy rows can have a missing link while their original job has already failed and
        // a replacement job exists. A delayed callback from the old worker must not reclaim it.
        await observer.MovieAssemblies.Where(row => row.Id == target.Id).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.GenerationJobId, (Guid?)null)
            .SetProperty(row => row.Status, MovieAssemblyStatuses.Planned));
        await using var delayedDb = new TaslimDbContext(options);
        var delayed = new MovieFinalAssemblyJobHandler(delayedDb, new UnavailableMovieFinalAssemblyExecutor(),
            new MovieFinalAssemblyExecutionStore(delayedDb), new MovieFinalAssemblyQualityControl(),
            new Taslim.Api.Files.UnconfiguredFileStorageService(Options.Create(new Taslim.Api.Files.FileOptions())));
        var rejected = await Assert.ThrowsAsync<MovieFinalAssemblyExecutionException>(() =>
            delayed.ExecuteAsync(originalWorkerClaim, new Progress<int>(), CancellationToken.None));
        Assert.Equal(GenerationJobErrorCodes.MovieAssemblyTargetInvalid, rejected.Code);
        Assert.Null((await observer.MovieAssemblies.AsNoTracking().SingleAsync(row => row.Id == target.Id)).GenerationJobId);

        // An active original claim can recover its own historical target before rendering.
        var active = await observer.GenerationJobs.AsNoTracking().SingleAsync(job => job.Id == recovered.GenerationJobId);
        await observer.MovieAssemblies.Where(row => row.Id == recovered.Id).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.GenerationJobId, (Guid?)null).SetProperty(row => row.Status, MovieAssemblyStatuses.Planned));
        await Assert.ThrowsAsync<MovieFinalAssemblyUnavailableException>(() => delayed.ExecuteAsync(active, new Progress<int>(), CancellationToken.None));
        Assert.Equal(active.Id, (await observer.MovieAssemblies.AsNoTracking().SingleAsync(row => row.Id == recovered.Id)).GenerationJobId);
    }

    private static async Task<GenerationJob> RaceClaimAsync(DbContextOptions<TaslimDbContext> options, Guid expectedJobId)
    {
        await using var first = new TaslimDbContext(options);
        await using var second = new TaslimDbContext(options);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<GenerationJob?> Contend(TaslimDbContext db) { await gate.Task; return await RunClaimAsync(db); }
        var tasks = new[] { Contend(first), Contend(second) };
        gate.SetResult();
        var claims = await Task.WhenAll(tasks);
        var winner = Assert.Single(claims.Where(claim => claim is not null))!;
        Assert.Equal(expectedJobId, winner.Id);
        return winner;
    }

    private static async Task<GenerationJob?> RunClaimAsync(TaslimDbContext db)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var worker = new GenerationJobWorker(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new GenerationJobOptions()), NullLogger<GenerationJobWorker>.Instance);
        return await worker.ClaimAsync(db, CancellationToken.None);
    }

    private sealed class RejectAssemblyLinkOnce : DbCommandInterceptor
    {
        public bool Observed { get; private set; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Observed && command.Transaction is not null
                && command.CommandText.StartsWith("UPDATE \"MovieAssemblies\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"GenerationJobId\" =", StringComparison.Ordinal))
            {
                Observed = true;
                throw new IOException("Synthetic target link failure inside publication transaction");
            }
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static GenerationJobService RealAssemblyJobs(TaslimDbContext db, IGenerationJobQueue queue)
    {
        var ledger = new UsageLedgerService(db, new AiCostCalculator(new AiModelCatalog(new ConfigurationBuilder().Build())),
            new SafeUsageChargingService(), new UsageCostControl(db, Options.Create(new UsageControlOptions()),
                NullLogger<UsageCostControl>.Instance), NullLogger<UsageLedgerService>.Instance);
        var access = new WorkspaceAccessService(db);
        return new GenerationJobService(db, access, queue, new GenerationJobUsageService(ledger),
            new GenerationCostGuardrailService(db, Options.Create(new GenerationBudgetOptions())), new HttpContextAccessor(),
            Options.Create(new ImageGenerationOptions()), Options.Create(new DocumentGenerationOptions()),
            Options.Create(new ResearchGenerationOptions()), Options.Create(new SocialGenerationOptions()),
            Options.Create(new VoiceGenerationOptions()), Options.Create(new MusicGenerationOptions()),
            Options.Create(new GenerationBudgetOptions()),
            new GenerationBudgetService(db, Options.Create(new GenerationBudgetOptions()), NullLogger<GenerationBudgetService>.Instance),
            movieCollaboration: new MovieCollaborationAccess(db, access));
    }

    private sealed class ObservedAssemblyQueue(TaslimDbContext db, PublicationCommit commit) : IGenerationJobQueue
    {
        public int Calls { get; private set; }
        public Func<Guid, Task>? AfterEnqueue { get; set; }

        public async Task EnqueueAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            Calls++;
            Assert.Equal(1, await db.MovieAssemblies.AsNoTracking().CountAsync(row => row.GenerationJobId == jobId, cancellationToken));
            Assert.True(await db.UsageTransactions.AsNoTracking().AnyAsync(row => row.GenerationJobId == jobId, cancellationToken));
            await new DatabaseGenerationJobQueue(db).EnqueueAsync(jobId, cancellationToken);
            commit.JobId = jobId;
            commit.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            if (AfterEnqueue is not null) await AfterEnqueue(jobId);
        }
    }

    private sealed class PublicationCommit : DbTransactionInterceptor
    {
        public DbTransaction? Transaction { get; set; }
        public Guid JobId { get; set; }
        public Func<Guid, Task>? AfterCommit { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) =>
            ReferenceEquals(transaction, Transaction) && AfterCommit is not null ? AfterCommit(JobId) : Task.CompletedTask;
    }
}
