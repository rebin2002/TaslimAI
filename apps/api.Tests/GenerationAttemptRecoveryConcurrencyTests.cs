using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Notifications;
using Taslim.Api.Operations;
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
            var scopedConnection = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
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
                var budget = CreateSyntheticBudget(db);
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
                    CreateSyntheticBudget(db),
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

            // Resolve only this synthetic provider-free attempt with explicit no-dispatch,
            // then prove recovery's opposite ordering rotates the claim before an old
            // worker can create another durable Started receipt.
            var staleClaim = await verification.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            var budget = CreateSyntheticBudget(verification);
            var syntheticAttempt = await verification.GenerationProviderAttempts
                .SingleAsync(item => item.GenerationJobId == jobId);
            await budget.CompleteAttemptAsync(
                syntheticAttempt,
                actualProviderCostUsd: null,
                actualCostKnown: false,
                GenerationProviderAttemptStatus.NotDispatched,
                failureCode: "SYNTHETIC_PROVIDER_NOT_DISPATCHED",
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
                budget,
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
            Assert.Equal(GenerationProviderAttemptStatus.NotDispatched, await verification.GenerationProviderAttempts.AsNoTracking()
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

    [DisposablePostgresFact]
    public async Task Admin_requeue_and_attempt_start_interleave_safely_in_both_orderings()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"admin_attempt_start_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = admin.CreateCommand())
        {
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            var scopedConnection = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var setupOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnection)
                .Options;
            var now = DateTime.UtcNow;
            var workspaceId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var startWinsJobId = Guid.NewGuid();
            var recoveryWinsJobId = Guid.NewGuid();
            var startWinsToken = Guid.NewGuid();
            var recoveryWinsToken = Guid.NewGuid();

            await using (var setup = new TaslimDbContext(setupOptions))
            {
                await setup.Database.EnsureCreatedAsync();
                setup.AddRange(
                    new Workspace
                    {
                        Id = workspaceId,
                        Name = "Synthetic admin attempt race",
                        Slug = $"admin-attempt-race-{workspaceId:N}",
                        Type = WorkspaceType.Personal,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                    new ApplicationUser
                    {
                        Id = userId,
                        UserName = $"admin-attempt-race-{userId:N}@example.test",
                        NormalizedUserName = $"ADMIN-ATTEMPT-RACE-{userId:N}@EXAMPLE.TEST",
                        Email = $"admin-attempt-race-{userId:N}@example.test",
                        NormalizedEmail = $"ADMIN-ATTEMPT-RACE-{userId:N}@EXAMPLE.TEST",
                        SecurityStamp = Guid.NewGuid().ToString("N"),
                        ConcurrencyStamp = Guid.NewGuid().ToString("N"),
                        DisplayName = "Synthetic race actor",
                    },
                    CreateExpiredMovieJob(startWinsJobId, workspaceId, userId, startWinsToken, now),
                    CreateExpiredMovieJob(recoveryWinsJobId, workspaceId, userId, recoveryWinsToken, now));
                setup.UsageTransactions.AddRange(
                    CreateReservation(setup.GenerationJobs.Local.Single(item => item.Id == startWinsJobId), now, 0m),
                    CreateReservation(setup.GenerationJobs.Local.Single(item => item.Id == recoveryWinsJobId), now, 0m));
                await setup.SaveChangesAsync();
            }

            async Task<GenerationJob> ReadClaimAsync(DbContextOptions<TaslimDbContext> options, Guid jobId)
            {
                await using var db = new TaslimDbContext(options);
                return await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            }

            async Task<GenerationProviderAttempt> BeginSyntheticAttemptAsync(DbContextOptions<TaslimDbContext> options, GenerationJob staleClaim)
            {
                await using var db = new TaslimDbContext(options);
                var budget = CreateSyntheticBudget(db);
                var estimate = new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, "synthetic-race", now, "synthetic", []);
                return await budget.BeginAttemptAsync(
                    staleClaim,
                    "synthetic-provider-no-dispatch",
                    "synthetic-model",
                    estimate,
                    CancellationToken.None);
            }

            async Task<AdminJobRecoveryResult?> RecoverAsync(DbContextOptions<TaslimDbContext> options, Guid jobId)
            {
                await using var db = new TaslimDbContext(options);
                var service = new AdminOperationsService(
                    db,
                    Options.Create(new BillingOptions()),
                    Options.Create(new Taslim.Api.Files.FileOptions()),
                    Options.Create(new GenerationJobOptions()),
                    providerHealth: null!);
                return await service.RecoverExpiredJobAsync(
                    userId,
                    jobId,
                    "Synthetic PostgreSQL admin/start interleaving regression.",
                    idempotencyKey: null,
                    cancellationToken: CancellationToken.None);
            }

            // Attempt-start owns the claim-row fence first. Admin recovery is started
            // while that transaction is held and must wait; after the Started receipt
            // commits, the admin decision must observe it and keep the job held.
            var startWinsProbe = new AdminAttemptStartInterleavingProbe(pauseAttemptStart: true);
            var startWinsOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnection)
                .AddInterceptors(startWinsProbe)
                .Options;
            var startWinsSnapshot = await ReadClaimAsync(startWinsOptions, startWinsJobId);
            Task<GenerationProviderAttempt>? startWinsBeginTask = null;
            Task<AdminJobRecoveryResult?>? startWinsRecoveryTask = null;
            try
            {
                startWinsBeginTask = Task.Run(() => BeginSyntheticAttemptAsync(startWinsOptions, startWinsSnapshot));
                await startWinsProbe.AttemptStartFenceHeld.WaitAsync(TimeSpan.FromSeconds(30));
                startWinsRecoveryTask = Task.Run(() => RecoverAsync(startWinsOptions, startWinsJobId));
                await startWinsProbe.AdminRecoveryFenceAttempted.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(startWinsRecoveryTask!.IsCompleted);

                startWinsProbe.ReleaseAttemptStartFence();
                var startedAttempt = await startWinsBeginTask!.WaitAsync(TimeSpan.FromSeconds(30));
                var startWinsConflict = await Assert.ThrowsAsync<AdminOperationConflictException>(
                    async () => await startWinsRecoveryTask!.WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.Equal("RECOVERY_PROVIDER_ATTEMPT_UNRESOLVED", startWinsConflict.Code);
                Assert.Equal(GenerationProviderAttemptStatus.Started, startedAttempt.Status);
                Assert.Equal(startWinsToken, startedAttempt.JobConcurrencyToken);
                Assert.False(startedAttempt.ActualProviderCostKnown);
                Assert.Null(startedAttempt.ActualProviderCostUsd);
            }
            finally
            {
                startWinsProbe.ReleaseAttemptStartFence();
                startWinsProbe.ReleaseAdminRecoveryFence();
                if (startWinsBeginTask is not null)
                {
                    try { await startWinsBeginTask.WaitAsync(TimeSpan.FromSeconds(30)); }
                    catch { /* Preserve the original assertion or database failure. */ }
                }
                if (startWinsRecoveryTask is not null)
                {
                    try { await startWinsRecoveryTask.WaitAsync(TimeSpan.FromSeconds(30)); }
                    catch { /* Preserve the original assertion or database failure. */ }
                }
            }

            await using (var verification = new TaslimDbContext(setupOptions))
            {
                var heldJob = await verification.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == startWinsJobId);
                Assert.Equal(GenerationJobStatus.Running, heldJob.Status);
                Assert.Equal(2, heldJob.RetryCount);
                Assert.Equal(startWinsToken, heldJob.ConcurrencyToken);
                Assert.NotNull(heldJob.ClaimExpiresAt);
                var heldAttempt = await verification.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == startWinsJobId);
                Assert.Equal(GenerationProviderAttemptStatus.Started, heldAttempt.Status);
                Assert.False(heldAttempt.ActualProviderCostKnown);
                Assert.Null(heldAttempt.ActualProviderCostUsd);
                Assert.Null(heldAttempt.ProviderExecutionId);
                Assert.Empty(await verification.AdminOperationAuditEvents.Where(item => item.TargetId == startWinsJobId).ToListAsync());
            }

            // Admin recovery owns the same row fence first. The stale worker's
            // attempt-start statement must wait until the admin commits its requeue
            // and token rotation, then fail before inserting any attempt receipt.
            var recoveryWinsProbe = new AdminAttemptStartInterleavingProbe(pauseAttemptStart: false);
            var recoveryWinsOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnection)
                .AddInterceptors(recoveryWinsProbe)
                .Options;
            var recoveryWinsSnapshot = await ReadClaimAsync(recoveryWinsOptions, recoveryWinsJobId);
            Task<AdminJobRecoveryResult?>? recoveryWinsTask = null;
            Task<GenerationProviderAttempt>? recoveryWinsBeginTask = null;
            try
            {
                recoveryWinsTask = Task.Run(() => RecoverAsync(recoveryWinsOptions, recoveryWinsJobId));
                await recoveryWinsProbe.AdminRecoveryFenceHeld.WaitAsync(TimeSpan.FromSeconds(30));
                recoveryWinsBeginTask = Task.Run(() => BeginSyntheticAttemptAsync(recoveryWinsOptions, recoveryWinsSnapshot));
                await recoveryWinsProbe.AttemptStartFenceAttempted.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(recoveryWinsBeginTask!.IsCompleted);

                recoveryWinsProbe.ReleaseAdminRecoveryFence();
                var requeued = await recoveryWinsTask!.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.NotNull(requeued);
                Assert.Equal(GenerationJobStatus.Queued, requeued!.Status);
                Assert.Equal(3, requeued.RetryCount);
                await Assert.ThrowsAsync<GenerationAttemptStartRejectedException>(
                    async () => await recoveryWinsBeginTask!.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            finally
            {
                recoveryWinsProbe.ReleaseAttemptStartFence();
                recoveryWinsProbe.ReleaseAdminRecoveryFence();
                if (recoveryWinsTask is not null)
                {
                    try { await recoveryWinsTask.WaitAsync(TimeSpan.FromSeconds(30)); }
                    catch { /* Preserve the original assertion or database failure. */ }
                }
                if (recoveryWinsBeginTask is not null)
                {
                    try { await recoveryWinsBeginTask.WaitAsync(TimeSpan.FromSeconds(30)); }
                    catch { /* Preserve the original assertion or database failure. */ }
                }
            }

            await using (var verification = new TaslimDbContext(setupOptions))
            {
                var requeuedJob = await verification.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == recoveryWinsJobId);
                Assert.Equal(GenerationJobStatus.Queued, requeuedJob.Status);
                Assert.Equal(3, requeuedJob.RetryCount);
                Assert.NotEqual(recoveryWinsToken, requeuedJob.ConcurrencyToken);
                Assert.Null(requeuedJob.ClaimExpiresAt);
                Assert.Empty(await verification.GenerationProviderAttempts.Where(item => item.GenerationJobId == recoveryWinsJobId).ToListAsync());
                var audit = await verification.AdminOperationAuditEvents.SingleAsync(item => item.TargetId == recoveryWinsJobId);
                Assert.Equal(AdminOperationOutcomes.Succeeded, audit.Outcome);
            }
        }
        finally
        {
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    [DisposablePostgresFact]
    public async Task Concurrent_pending_reservations_respect_a_shared_user_cap_across_workspaces()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"generation_user_cap_race_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = admin.CreateCommand())
        {
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            var scopedConnection = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scopedConnection).Options;
            var now = DateTime.UtcNow;
            var userId = Guid.NewGuid();
            var firstWorkspaceId = Guid.NewGuid();
            var secondWorkspaceId = Guid.NewGuid();
            var firstJob = CreateCapJob(Guid.NewGuid(), firstWorkspaceId, userId, now);
            var secondJob = CreateCapJob(Guid.NewGuid(), secondWorkspaceId, userId, now);
            await using (var setup = new TaslimDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                setup.AddRange(
                    new Workspace { Id = firstWorkspaceId, Name = "Cap workspace one", Slug = $"cap-one-{firstWorkspaceId:N}", Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now },
                    new Workspace { Id = secondWorkspaceId, Name = "Cap workspace two", Slug = $"cap-two-{secondWorkspaceId:N}", Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now },
                    new ApplicationUser
                    {
                        Id = userId,
                        UserName = $"generation-cap-{userId:N}@example.test",
                        NormalizedUserName = $"GENERATION-CAP-{userId:N}@EXAMPLE.TEST",
                        Email = $"generation-cap-{userId:N}@example.test",
                        NormalizedEmail = $"GENERATION-CAP-{userId:N}@EXAMPLE.TEST",
                        SecurityStamp = Guid.NewGuid().ToString("N"),
                        ConcurrencyStamp = Guid.NewGuid().ToString("N"),
                        DisplayName = "Concurrent cap actor",
                    },
                    firstJob,
                    secondJob);
                setup.UsageTransactions.AddRange(
                    CreateReservation(firstJob, now, 6m),
                    CreateReservation(secondJob, now, 6m));
                await setup.SaveChangesAsync();
            }

            async Task<(GenerationProviderAttempt? Attempt, GenerationBudgetRejectedException? Rejected)> BeginAsync(Guid jobId, decimal userCap = 10m)
            {
                await using var db = new TaslimDbContext(options);
                var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
                var budget = new GenerationBudgetService(
                    db,
                    Options.Create(new GenerationBudgetOptions { Enabled = true, UserEstimatedCostCeilingUsd = userCap }),
                    NullLogger<GenerationBudgetService>.Instance);
                try
                {
                    var estimate = new GenerationCostEstimate(true, 6m, UsageCurrencies.Usd, "test", now, "synthetic", []);
                    return (await budget.BeginAttemptAsync(job, "synthetic-unverified", "model", estimate), null);
                }
                catch (GenerationBudgetRejectedException exception)
                {
                    return (null, exception);
                }
            }

            var outcomes = await Task.WhenAll(BeginAsync(firstJob.Id), BeginAsync(secondJob.Id));
            Assert.All(outcomes, item => Assert.Null(item.Attempt));
            Assert.All(outcomes, item => Assert.Equal("USER_COST_CAP_EXCEEDED", item.Rejected?.Code));

            await using var verification = new TaslimDbContext(options);
            Assert.Empty(await verification.GenerationProviderAttempts.AsNoTracking().ToListAsync());
            var releasedReservation = await verification.UsageTransactions.SingleAsync(item => item.GenerationJobId == secondJob.Id);
            releasedReservation.Status = UsageTransactionStatus.Failed;
            var releasedJob = await verification.GenerationJobs.SingleAsync(item => item.Id == secondJob.Id);
            releasedJob.Status = GenerationJobStatus.Failed;
            await verification.SaveChangesAsync();

            var admitted = await BeginAsync(firstJob.Id);
            Assert.NotNull(admitted.Attempt);
            Assert.Null(admitted.Rejected);

            await using (var secondDb = new TaslimDbContext(options))
            {
                var queuedReservation = await secondDb.UsageTransactions.SingleAsync(item => item.GenerationJobId == secondJob.Id);
                queuedReservation.Status = UsageTransactionStatus.Pending;
                var queuedJob = await secondDb.GenerationJobs.SingleAsync(item => item.Id == secondJob.Id);
                queuedJob.Status = GenerationJobStatus.Running;
                await secondDb.SaveChangesAsync();
            }

            var atExactCap = await BeginAsync(secondJob.Id, userCap: 12m);
            Assert.NotNull(atExactCap.Attempt);
            Assert.Null(atExactCap.Rejected);

            await using var finalVerification = new TaslimDbContext(options);
            var attempts = await finalVerification.GenerationProviderAttempts.AsNoTracking().ToListAsync();
            Assert.Equal(2, attempts.Count);
            var held = Assert.Single(attempts, item => item.GenerationJobId == firstJob.Id);
            Assert.Equal(6m, held.EstimatedProviderCostUsd);
            Assert.True(held.EstimatedProviderCostKnown);
            Assert.False(held.ProviderSpendReceiptVerified);
            Assert.Null(held.ActualProviderCostUsd);
        }
        finally
        {
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    [DisposablePostgresFact]
    public Task Scope_cost_keeps_estimated_reservation_when_verified_receipt_timestamp_is_missing() =>
        AssertIncompleteReceiptKeepsReservation(
            GenerationProviderAttemptStatus.SpendPending, "SpendPending", providerExecutionId: null);

    [DisposablePostgresFact]
    public Task Scope_cost_keeps_estimated_reservation_for_dirty_not_dispatched_row_with_incomplete_receipt() =>
        AssertIncompleteReceiptKeepsReservation(
            GenerationProviderAttemptStatus.NotDispatched, "MovieNotSubmitted", "contradictory-provider-execution-id");

    private static async Task AssertIncompleteReceiptKeepsReservation(
        GenerationProviderAttemptStatus attemptStatus, string resultClassification, string? providerExecutionId)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"generation_scope_receipt_timestamp_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = admin.CreateCommand())
        {
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            var scopedConnection = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scopedConnection).Options;
            var now = DateTime.UtcNow;
            var userId = Guid.NewGuid();
            var workspaceId = Guid.NewGuid();
            var heldJob = CreateCapJob(Guid.NewGuid(), workspaceId, userId, now.AddMinutes(-2));
            heldJob.Status = GenerationJobStatus.Failed;
            var candidate = CreateCapJob(Guid.NewGuid(), workspaceId, userId, now);
            candidate.EstimatedProviderCostUsd = 0.1m;
            var heldAttempt = new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(),
                GenerationJobId = heldJob.Id,
                JobConcurrencyToken = heldJob.ConcurrencyToken,
                IdempotencyKey = $"generation:{heldJob.Id:N}:attempt:1",
                Capability = heldJob.JobType,
                AttemptNumber = 1,
                Provider = "synthetic",
                Model = "test-model",
                ProviderAccountKey = "synthetic-account",
                Status = attemptStatus,
                ResultClassification = resultClassification,
                EstimatedProviderCostUsd = 0.6m,
                EstimatedProviderCostKnown = true,
                ProviderExecutionId = providerExecutionId,
                ActualProviderCostUsd = 0.1m,
                ActualProviderCostKnown = true,
                ProviderSpendReceiptVerified = true,
                ProviderSpendReceiptId = "receipt-without-verified-at",
                ProviderSpendReceiptDigest = new string('A', 64),
                ProviderSpendReceiptKind = nameof(ProviderSpendReceiptKind.FinalCost),
                ProviderSpendReceiptCurrency = UsageCurrencies.Usd,
                ProviderSpendReceiptSource = nameof(ProviderSpendReceiptSource.AuthenticatedProviderResponse),
                Currency = UsageCurrencies.Usd,
                FinalizationKey = $"generation:{heldJob.Id:N}:attempt:1",
                StartedAt = now.AddMinutes(-1),
                CompletedAt = now,
                // ProviderSpendReceiptVerifiedAt intentionally remains absent. Every
                // other receipt field is populated, but this is not persisted proof.
            };

            await using (var setup = new TaslimDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                setup.AddRange(
                    new Workspace
                    {
                        Id = workspaceId,
                        Name = "Incomplete receipt scope",
                        Slug = $"incomplete-receipt-{workspaceId:N}",
                        Type = WorkspaceType.Personal,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                    new ApplicationUser
                    {
                        Id = userId,
                        UserName = $"incomplete-receipt-{userId:N}@example.test",
                        NormalizedUserName = $"INCOMPLETE-RECEIPT-{userId:N}@EXAMPLE.TEST",
                        Email = $"incomplete-receipt-{userId:N}@example.test",
                        NormalizedEmail = $"INCOMPLETE-RECEIPT-{userId:N}@EXAMPLE.TEST",
                        SecurityStamp = Guid.NewGuid().ToString("N"),
                        ConcurrencyStamp = Guid.NewGuid().ToString("N"),
                        DisplayName = "Incomplete receipt scope",
                    },
                    heldJob,
                    candidate,
                    heldAttempt);
                setup.UsageTransactions.Add(CreateReservation(candidate, now, 0.1m));
                await setup.SaveChangesAsync();
            }

            await using var db = new TaslimDbContext(options);
            var persistedIncompleteAttempt = await db.GenerationProviderAttempts.AsNoTracking()
                .SingleAsync(item => item.Id == heldAttempt.Id);
            Assert.Null(persistedIncompleteAttempt.ProviderSpendReceiptVerifiedAt);
            Assert.False(ProviderSpendReceiptValidation.IsPersistedAndValid(persistedIncompleteAttempt));

            var budget = new GenerationBudgetService(
                db,
                Options.Create(new GenerationBudgetOptions
                {
                    Enabled = true,
                    WorkspaceInternalSafetyCeilingUsd = 0.5m,
                }),
                NullLogger<GenerationBudgetService>.Instance);
            var candidateJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == candidate.Id);
            var estimate = new GenerationCostEstimate(true, 0.1m, UsageCurrencies.Usd, "test", now, "synthetic", []);
            var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(
                () => budget.BeginAttemptAsync(candidateJob, "synthetic", "test-model", estimate, CancellationToken.None));

            Assert.Equal("WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", rejection.Code);
            Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == candidate.Id)
                .ToListAsync());
            var pending = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == candidate.Id);
            Assert.Equal(UsageTransactionStatus.Pending, pending.Status);
            Assert.Equal(0.1m, pending.EstimatedProviderCostUsd);
        }
        finally
        {
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static GenerationBudgetService CreateSyntheticBudget(TaslimDbContext db) => new(
        db,
        Options.Create(new GenerationBudgetOptions()),
        NullLogger<GenerationBudgetService>.Instance,
        receiptVerifiers: [new NoSyntheticReceiptVerifier()],
        accountScopeResolver: new SyntheticRecoveryAccountScopeResolver());

    private sealed class SyntheticRecoveryAccountScopeResolver : IProviderAccountScopeResolver
    {
        public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) =>
            providerKey is "synthetic" or "synthetic-provider-no-dispatch"
                ? $"synthetic-recovery-account:{providerKey}:{workspaceId:N}"
                : null;
    }

    private sealed class NoSyntheticReceiptVerifier : IProviderSpendReceiptVerifier
    {
        public bool CanVerify(string providerKey) =>
            providerKey is "synthetic" or "synthetic-provider-no-dispatch";

        public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
            ProviderSpendReceiptVerificationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<VerifiedProviderSpendReceipt?>(null);
    }

    private static GenerationJob CreateExpiredMovieJob(Guid jobId, Guid workspaceId, Guid userId, Guid claimToken, DateTime now) => new()
    {
        Id = jobId,
        WorkspaceId = workspaceId,
        CreatedByUserId = userId,
        JobType = GenerationJobTypes.MovieClipGenerate,
        Status = GenerationJobStatus.Running,
        InputJson = "{}",
        CreatedAt = now.AddMinutes(-30),
        QueuedAt = now.AddMinutes(-25),
        StartedAt = now.AddMinutes(-20),
        ClaimExpiresAt = now.AddMinutes(-5),
        RetryCount = 2,
        ConcurrencyToken = claimToken,
    };

    private static GenerationJob CreateCapJob(Guid id, Guid workspaceId, Guid userId, DateTime now) => new()
    {
        Id = id,
        WorkspaceId = workspaceId,
        CreatedByUserId = userId,
        JobType = GenerationJobTypes.PresentationGenerate,
        Status = GenerationJobStatus.Running,
        InputJson = "{}",
        EstimatedProviderCostUsd = 6m,
        EstimatedProviderCostKnown = true,
        ConcurrencyToken = Guid.NewGuid(),
        CreatedAt = now,
        QueuedAt = now,
        StartedAt = now,
    };

    private static UsageTransaction CreateReservation(GenerationJob job, DateTime now, decimal amountUsd) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = job.WorkspaceId,
        UserId = job.CreatedByUserId,
        ProjectId = job.ProjectId,
        GenerationJobId = job.Id,
        RequestId = $"generation:{job.Id:N}",
        Feature = GenerationJobTypes.MovieTypes.Contains(job.JobType) ? UsageFeature.Movie : UsageFeature.Presentation,
        Provider = "pending",
        Model = "pending",
        Status = UsageTransactionStatus.Pending,
        EstimatedProviderCostUsd = amountUsd,
        Currency = UsageCurrencies.Usd,
        ChargedUnit = UsageChargeUnit.Usd,
        CreatedAt = now,
        ReservedAt = now,
    };

    private sealed class AdminAttemptStartInterleavingProbe(bool pauseAttemptStart) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource attemptStartFenceAttempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource attemptStartFenceHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseAttemptStartFence = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource adminRecoveryFenceAttempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource adminRecoveryFenceHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseAdminRecoveryFence = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int attemptStartFenceClaimed;
        private int adminRecoveryFenceClaimed;

        public Task AttemptStartFenceAttempted => attemptStartFenceAttempted.Task;
        public Task AttemptStartFenceHeld => attemptStartFenceHeld.Task;
        public Task AdminRecoveryFenceAttempted => adminRecoveryFenceAttempted.Task;
        public Task AdminRecoveryFenceHeld => adminRecoveryFenceHeld.Task;
        public void ReleaseAttemptStartFence() => releaseAttemptStartFence.TrySetResult();
        public void ReleaseAdminRecoveryFence() => releaseAdminRecoveryFence.TrySetResult();

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (IsAttemptStartFence(command)) attemptStartFenceAttempted.TrySetResult();
            if (IsAdminRecoveryFence(command)) adminRecoveryFenceAttempted.TrySetResult();
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            var completed = await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
            if (IsAttemptStartFence(command) && pauseAttemptStart
                && Interlocked.CompareExchange(ref attemptStartFenceClaimed, 1, 0) == 0)
            {
                attemptStartFenceHeld.TrySetResult();
                await releaseAttemptStartFence.Task.WaitAsync(cancellationToken);
            }
            if (IsAdminRecoveryFence(command) && !pauseAttemptStart
                && Interlocked.CompareExchange(ref adminRecoveryFenceClaimed, 1, 0) == 0)
            {
                adminRecoveryFenceHeld.TrySetResult();
                await releaseAdminRecoveryFence.Task.WaitAsync(cancellationToken);
            }
            return completed;
        }

        private static bool IsAttemptStartFence(DbCommand command) =>
            command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && command.CommandText.Contains("GenerationJobs", StringComparison.OrdinalIgnoreCase)
            && command.CommandText.Contains("ConcurrencyToken", StringComparison.OrdinalIgnoreCase)
            && !command.CommandText.Contains("ClaimExpiresAt", StringComparison.OrdinalIgnoreCase);

        private static bool IsAdminRecoveryFence(DbCommand command) =>
            command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && command.CommandText.Contains("GenerationJobs", StringComparison.OrdinalIgnoreCase)
            && command.CommandText.Contains("ClaimExpiresAt", StringComparison.OrdinalIgnoreCase);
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
