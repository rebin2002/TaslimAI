using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Notifications;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class GenerationAttemptRecoveryConcurrencyTests
{
    [DisposablePostgresFact]
    public async Task Concurrent_attempt_start_and_expired_recovery_serialize_on_the_claim_row()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"generation_attempt_recovery_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = admin.CreateCommand())
        {
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        var probe = new AttemptRecoveryRaceProbe();
        Task<GenerationProviderAttempt>? beginAttemptTask = null;
        Task? recoveryTask = null;
        try
        {
            var scopedConnection = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnection)
                .AddInterceptors(probe)
                .Options;

            var now = DateTime.UtcNow;
            var workspaceId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            var claimToken = Guid.NewGuid();
            await using (var setup = new TaslimDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                setup.AddRange(
                    new Workspace
                    {
                        Id = workspaceId,
                        Name = "Attempt recovery race",
                        Slug = $"attempt-recovery-{workspaceId:N}",
                        Type = WorkspaceType.Personal,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                    new ApplicationUser
                    {
                        Id = userId,
                        UserName = $"attempt-recovery-{userId:N}@example.test",
                        NormalizedUserName = $"ATTEMPT-RECOVERY-{userId:N}@EXAMPLE.TEST",
                        Email = $"attempt-recovery-{userId:N}@example.test",
                        NormalizedEmail = $"ATTEMPT-RECOVERY-{userId:N}@EXAMPLE.TEST",
                        SecurityStamp = Guid.NewGuid().ToString("N"),
                        ConcurrencyStamp = Guid.NewGuid().ToString("N"),
                        DisplayName = "Attempt recovery race",
                    },
                    new GenerationJob
                    {
                        Id = jobId,
                        WorkspaceId = workspaceId,
                        CreatedByUserId = userId,
                        JobType = GenerationJobTypes.SystemTest,
                        Status = GenerationJobStatus.Running,
                        InputJson = "{}",
                        EstimatedProviderCostUsd = 0m,
                        EstimatedProviderCostKnown = true,
                        ConcurrencyToken = claimToken,
                        CreatedAt = now.AddMinutes(-5),
                        QueuedAt = now.AddMinutes(-4),
                        StartedAt = now.AddMinutes(-3),
                        ClaimExpiresAt = now.AddMinutes(-1),
                    });
                await setup.SaveChangesAsync();
            }

            async Task<GenerationProviderAttempt> BeginAttemptAsync()
            {
                await using var db = new TaslimDbContext(options);
                var claimedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
                var budget = new GenerationBudgetService(
                    db,
                    Options.Create(new GenerationBudgetOptions()),
                    NullLogger<GenerationBudgetService>.Instance);
                var estimate = new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, "test", now, "synthetic", []);
                return await budget.BeginAttemptAsync(claimedJob, "synthetic", "system.test", estimate, CancellationToken.None);
            }

            using var services = new ServiceCollection().BuildServiceProvider();
            async Task RecoverAsync()
            {
                await using var db = new TaslimDbContext(options);
                var worker = new GenerationJobWorker(
                    services.GetRequiredService<IServiceScopeFactory>(),
                    Options.Create(new GenerationJobOptions
                    {
                        WorkerEnabled = true,
                        WorkerConcurrency = 1,
                        PollIntervalMilliseconds = 60_000,
                        CancellationPollMilliseconds = 10,
                        ClaimRecoveryIntervalMilliseconds = 60_000,
                        ClaimLeaseMinutes = 2,
                        MaxAutomaticRetries = 3,
                    }),
                    NullLogger<GenerationJobWorker>.Instance);
                await worker.RecoverExpiredClaimsAsync(
                    db,
                    new UnusedGenerationJobUsageService(),
                    new MovieVideoExecutionStore(db, Options.Create(new MovieVideoOptions())),
                    new NoopNotificationEventWriter(),
                    CancellationToken.None);
            }

            // Stop the start path after it reaches its attempt snapshot read. On the
            // fixed path it already owns the claim-row lock; on the old path it has
            // only observed no attempts. Recovery then reaches the contested point:
            // the new claim-row UPDATE blocks behind start, while the old Started
            // query has already captured an empty result. Releasing start commits the
            // receipt before recovery can finish, making the unsafe ordering reproducible.
            beginAttemptTask = Task.Run(BeginAttemptAsync);
            await probe.BeginAttemptSnapshotReached.WaitAsync(TimeSpan.FromSeconds(30));
            recoveryTask = Task.Run(RecoverAsync);
            await probe.RecoveryRacePointReached.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(recoveryTask.IsCompleted);

            probe.ReleaseBeginAttemptSnapshot();
            var startedAttempt = await beginAttemptTask.WaitAsync(TimeSpan.FromSeconds(30));
            probe.ReleaseRecoveryAttemptRead();
            await recoveryTask.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(GenerationProviderAttemptStatus.Started, startedAttempt.Status);
            Assert.Equal(1, startedAttempt.AttemptNumber);
            Assert.Equal(claimToken, startedAttempt.JobConcurrencyToken);
            Assert.Equal($"generation:{jobId:N}:attempt:1", startedAttempt.IdempotencyKey);

            await using var verification = new TaslimDbContext(options);
            var recovered = await verification.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            Assert.Equal(GenerationJobStatus.Running, recovered.Status);
            Assert.Equal(0, recovered.RetryCount);
            Assert.Equal(claimToken, recovered.ConcurrencyToken);
            Assert.True(recovered.ClaimExpiresAt < DateTime.UtcNow);

            var durableAttempt = Assert.Single(await verification.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == jobId)
                .ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.Started, durableAttempt.Status);
            Assert.Equal(1, durableAttempt.AttemptNumber);
            Assert.Equal(claimToken, durableAttempt.JobConcurrencyToken);
            Assert.False(durableAttempt.ActualProviderCostKnown);
            Assert.Null(durableAttempt.ActualProviderCostUsd);

            // Resolve only this synthetic provider-free attempt with known zero cost,
            // then prove recovery's opposite ordering rotates the claim before an old
            // worker can create another durable Started receipt.
            var staleClaim = await verification.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            var budget = new GenerationBudgetService(
                verification,
                Options.Create(new GenerationBudgetOptions()),
                NullLogger<GenerationBudgetService>.Instance);
            var syntheticAttempt = await verification.GenerationProviderAttempts
                .SingleAsync(item => item.GenerationJobId == jobId);
            await budget.CompleteAttemptAsync(
                syntheticAttempt,
                actualProviderCostUsd: 0m,
                actualCostKnown: true,
                GenerationProviderAttemptStatus.Failed,
                failureCode: "SYNTHETIC_PROVIDER_FREE_ATTEMPT_RESOLVED",
                CancellationToken.None);

            var recoveryWorker = new GenerationJobWorker(
                services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new GenerationJobOptions { WorkerEnabled = true, MaxAutomaticRetries = 3 }),
                NullLogger<GenerationJobWorker>.Instance);
            await recoveryWorker.RecoverExpiredClaimsAsync(
                verification,
                new UnusedGenerationJobUsageService(),
                new MovieVideoExecutionStore(verification, Options.Create(new MovieVideoOptions())),
                new NoopNotificationEventWriter(),
                CancellationToken.None);

            var requeued = await verification.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            Assert.Equal(GenerationJobStatus.Queued, requeued.Status);
            Assert.Equal(1, requeued.RetryCount);
            Assert.NotEqual(claimToken, requeued.ConcurrencyToken);
            var estimate = new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, "test", now, "synthetic", []);
            await Assert.ThrowsAsync<GenerationAttemptStartRejectedException>(() =>
                budget.BeginAttemptAsync(staleClaim, "synthetic", "system.test", estimate, CancellationToken.None));
            Assert.Equal(1, await verification.GenerationProviderAttempts.AsNoTracking()
                .CountAsync(item => item.GenerationJobId == jobId));
            Assert.Equal(GenerationProviderAttemptStatus.Failed, await verification.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == jobId)
                .Select(item => item.Status)
                .SingleAsync());
        }
        finally
        {
            probe.ReleaseBeginAttemptSnapshot();
            probe.ReleaseRecoveryAttemptRead();
            if (beginAttemptTask is not null)
            {
                try { await beginAttemptTask.WaitAsync(TimeSpan.FromSeconds(30)); }
                catch { /* Preserve the original assertion or concurrency failure. */ }
            }
            if (recoveryTask is not null)
            {
                try { await recoveryTask.WaitAsync(TimeSpan.FromSeconds(30)); }
                catch { /* Preserve the original assertion or concurrency failure. */ }
            }

            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class AttemptRecoveryRaceProbe : DbCommandInterceptor
    {
        private readonly TaskCompletionSource beginAttemptSnapshotReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseBeginAttemptSnapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource recoveryRacePointReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseRecoveryAttemptRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int beginAttemptSnapshotClaimed;
        private int recoveryAttemptReadClaimed;

        public Task BeginAttemptSnapshotReached => beginAttemptSnapshotReached.Task;
        public Task RecoveryRacePointReached => recoveryRacePointReached.Task;
        public void ReleaseBeginAttemptSnapshot() => releaseBeginAttemptSnapshot.TrySetResult();
        public void ReleaseRecoveryAttemptRead() => releaseRecoveryAttemptRead.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (IsAttemptSnapshot(command) && Interlocked.CompareExchange(ref beginAttemptSnapshotClaimed, 1, 0) == 0)
            {
                beginAttemptSnapshotReached.TrySetResult();
                await releaseBeginAttemptSnapshot.Task.WaitAsync(cancellationToken);
            }

            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            await WaitAtRecoveryAttemptReadAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<object?> ScalarExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            object? result,
            CancellationToken cancellationToken = default)
        {
            await WaitAtRecoveryAttemptReadAsync(command, cancellationToken);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (IsRecoveryClaimFence(command))
                recoveryRacePointReached.TrySetResult();
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private static bool IsAttemptSnapshot(DbCommand command)
            => command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("GenerationProviderAttempts", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("GenerationJobId", StringComparison.OrdinalIgnoreCase)
                && !HasStatusPredicate(command);

        private static bool IsStartedAttemptCheck(DbCommand command)
            => command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("GenerationProviderAttempts", StringComparison.OrdinalIgnoreCase)
                && HasStatusPredicate(command)
                && (command.CommandText.Contains("'Started'", StringComparison.OrdinalIgnoreCase)
                    || command.Parameters.Cast<DbParameter>().Any(parameter =>
                        string.Equals(parameter.Value?.ToString(), "Started", StringComparison.OrdinalIgnoreCase)));

        private async Task WaitAtRecoveryAttemptReadAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!IsStartedAttemptCheck(command) || Interlocked.CompareExchange(ref recoveryAttemptReadClaimed, 1, 0) != 0)
                return;

            recoveryRacePointReached.TrySetResult();
            await releaseRecoveryAttemptRead.Task.WaitAsync(cancellationToken);
        }

        private static bool HasStatusPredicate(DbCommand command)
        {
            var whereIndex = command.CommandText.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
            return whereIndex >= 0
                && command.CommandText[whereIndex..].Contains("Status", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRecoveryClaimFence(DbCommand command)
            => command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("GenerationJobs", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("ClaimExpiresAt", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class UnusedGenerationJobUsageService : IGenerationJobUsageService
    {
        public Task<UsageTransaction> BeginAsync(GenerationJob job, decimal? estimatedProviderCostUsd = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The unresolved-attempt recovery path must not touch usage.");

        public Task CompleteAsync(UsageTransaction transaction, AiUsageMetadata usage, bool hasBillableAsset = true, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The unresolved-attempt recovery path must not touch usage.");

        public Task FailAsync(UsageTransaction transaction, string failureCode, AiUsageMetadata? usage = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The unresolved-attempt recovery path must not touch usage.");

        public Task CancelAsync(UsageTransaction transaction, string cancellationCode, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The unresolved-attempt recovery path must not touch usage.");
    }

    private sealed class NoopNotificationEventWriter : INotificationEventWriter
    {
        public Task CreateGenerationCompletedAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateGenerationFailedAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateGenerationAttentionAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateBillingPaymentFailedAsync(Guid workspaceId, Guid paymentAttemptId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
