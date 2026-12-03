using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Provider-free qualification of UsageControls workspace holds on PostgreSQL. Each test owns a
/// disposable schema in the CI-designated taslim_tests database; it never calls a provider or changes
/// customer charges. GenerationBudgetOptions are deliberately not enabled here: their attempt-level
/// locks are a separate control from UsageControls daily/monthly admission.
/// </summary>
public sealed class UsageControlConcurrentHoldPostgresTests
{
    private const decimal WorkspaceCapUsd = 1m;
    private const decimal HoldUsd = 0.60m;

    [DisposablePostgresFact]
    public Task Two_concurrent_060_holds_cannot_both_cross_the_daily_workspace_cap() =>
        AssertConcurrentHoldsAsync(monthly: false);

    [DisposablePostgresFact]
    public Task Two_concurrent_060_holds_cannot_both_cross_the_monthly_workspace_cap() =>
        AssertConcurrentHoldsAsync(monthly: true);

    [DisposablePostgresFact]
    public async Task Single_holds_at_and_below_the_cap_are_allowed_and_the_next_cent_is_denied()
    {
        var (schema, options) = await CreateDisposableSchemaAsync();
        try
        {
            var (workspaceId, userId) = await SeedOwnerAsync(options);
            var underCapJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:under-cap");
            var atCapJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:at-cap");
            var overCapJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:over-cap");
            var settings = new UsageControlOptions
            {
                GuardrailsEnabled = true,
                DailyWorkspaceProviderCostCeilingUsd = WorkspaceCapUsd,
            };

            await using (var db = new TaslimDbContext(options))
            {
                var control = CreateControl(db, settings);
                var reservation = await CreateLedger(db, control).GetOrCreatePendingAsync(
                    workspaceId, userId, null, null, "hold:under-cap", UsageFeature.Image,
                    generationJobId: underCapJobId, estimatedProviderCostUsd: HoldUsd);
                Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
                Assert.Equal(0m, reservation.ChargedAmount);
                Assert.Equal(UsageCurrencies.Usd, reservation.Currency);
            }

            await using (var db = new TaslimDbContext(options))
            {
                var control = CreateControl(db, settings);
                var atCap = await CreateLedger(db, control).GetOrCreatePendingAsync(
                    workspaceId, userId, null, null, "hold:at-cap", UsageFeature.Image,
                    generationJobId: atCapJobId, estimatedProviderCostUsd: 0.40m);
                Assert.Equal(UsageTransactionStatus.Pending, atCap.Status);
            }

            await using (var db = new TaslimDbContext(options))
            {
                var rejected = await Assert.ThrowsAsync<UsageGuardrailRejectedException>(() =>
                    CreateLedger(db, CreateControl(db, settings)).GetOrCreatePendingAsync(
                        workspaceId, userId, null, null, "hold:over-cap", UsageFeature.Image,
                        generationJobId: overCapJobId, estimatedProviderCostUsd: 0.01m));
                Assert.Equal("DAILY_COST_CEILING_EXCEEDED", rejected.Code);
            }

            await using var verify = new TaslimDbContext(options);
            var rows = await verify.UsageTransactions.AsNoTracking().Where(row => row.WorkspaceId == workspaceId).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal(WorkspaceCapUsd, rows.Sum(row => row.EstimatedProviderCostUsd ?? 0m));
            Assert.All(rows, row => Assert.Equal(0m, row.ChargedAmount));
        }
        finally
        {
            await DropSchemaAsync(schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Existing_request_replay_returns_before_a_preflight_that_would_now_reject_it()
    {
        var (schema, options) = await CreateDisposableSchemaAsync();
        try
        {
            var (workspaceId, userId) = await SeedOwnerAsync(options);
            var jobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:stable-replay");
            Guid originalId;
            await using (var db = new TaslimDbContext(options))
            {
                var original = await CreateLedger(db, CreateControl(db, new UsageControlOptions()))
                    .GetOrCreatePendingAsync(
                        workspaceId, userId, null, null, "hold:stable-replay", UsageFeature.Image,
                        generationJobId: jobId, estimatedProviderCostUsd: HoldUsd);
                originalId = original.Id;
            }

            await using (var db = new TaslimDbContext(options))
            {
                var replay = await CreateLedger(db, CreateControl(db, new UsageControlOptions
                    {
                        GuardrailsEnabled = true,
                        DailyWorkspaceProviderCostCeilingUsd = 0.50m,
                    }))
                    .GetOrCreatePendingAsync(
                        workspaceId, userId, null, null, "hold:stable-replay", UsageFeature.Image,
                        generationJobId: jobId, estimatedProviderCostUsd: HoldUsd);
                Assert.Equal(originalId, replay.Id);
                Assert.Equal(UsageTransactionStatus.Pending, replay.Status);
                Assert.Equal(HoldUsd, replay.EstimatedProviderCostUsd);
            }

            await using var verify = new TaslimDbContext(options);
            Assert.Equal(1, await verify.UsageTransactions.CountAsync(row => row.WorkspaceId == workspaceId));
        }
        finally
        {
            await DropSchemaAsync(schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Known_refunded_provider_cost_counts_once_against_daily_and_monthly_caps()
    {
        var (schema, options) = await CreateDisposableSchemaAsync();
        try
        {
            var (workspaceId, userId) = await SeedOwnerAsync(options);
            var remainderJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:refund-remainder");
            await SeedKnownRefundedTransactionAsync(options, workspaceId, userId, 0.60m);
            var settings = new UsageControlOptions
            {
                GuardrailsEnabled = true,
                DailyWorkspaceProviderCostCeilingUsd = WorkspaceCapUsd,
                MonthlyWorkspaceProviderCostCeilingUsd = WorkspaceCapUsd,
            };

            await using (var db = new TaslimDbContext(options))
            {
                var control = CreateControl(db, settings);
                var exactRemainder = await control.CheckPreflightAsync(workspaceId, UsageFeature.Image, 0.40m);
                Assert.True(exactRemainder.Allowed, exactRemainder.RejectionCode);
                var reservation = await CreateLedger(db, control).GetOrCreatePendingAsync(
                    workspaceId, userId, null, null, "hold:refunded-cost-remainder", UsageFeature.Image,
                    generationJobId: remainderJobId, estimatedProviderCostUsd: 0.40m);
                Assert.Equal(0m, reservation.ChargedAmount);
            }

            await using (var db = new TaslimDbContext(options))
            {
                var control = CreateControl(db, settings);
                var beyondDaily = await control.CheckPreflightAsync(workspaceId, UsageFeature.Image, 0.01m);
                Assert.False(beyondDaily.Allowed);
                Assert.Equal("DAILY_COST_CEILING_EXCEEDED", beyondDaily.RejectionCode);
            }

            await using var verify = new TaslimDbContext(options);
            var refunded = await verify.UsageTransactions.AsNoTracking().SingleAsync(row => row.Status == UsageTransactionStatus.Refunded);
            var pending = await verify.UsageTransactions.AsNoTracking().SingleAsync(row => row.Status == UsageTransactionStatus.Pending);
            Assert.Equal(0.60m, refunded.ProviderCostUsd);
            Assert.True(refunded.ProviderCostKnown);
            Assert.Equal(0.40m, pending.EstimatedProviderCostUsd);
            Assert.Equal(0m, pending.ChargedAmount);
            Assert.Equal(UsageCurrencies.Usd, refunded.Currency);
            Assert.Equal(UsageCurrencies.Usd, pending.Currency);
            Assert.Equal(1, await verify.UsageTransactionAdjustments.CountAsync(row => row.UsageTransactionId == refunded.Id));
        }
        finally
        {
            await DropSchemaAsync(schema);
        }
    }

    [DisposablePostgresFact]
    public Task Actual_cost_settlement_serializes_with_daily_workspace_cap_admission() =>
        AssertSettlementAdmissionSerializationAsync(monthly: false);

    [DisposablePostgresFact]
    public Task Actual_cost_settlement_serializes_with_monthly_workspace_cap_admission() =>
        AssertSettlementAdmissionSerializationAsync(monthly: true);

    [DisposablePostgresFact]
    public async Task Explicitly_disabled_usage_controls_do_not_block_existing_reservations()
    {
        var (schema, options) = await CreateDisposableSchemaAsync();
        try
        {
            var (workspaceId, userId) = await SeedOwnerAsync(options);
            var firstJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:disabled-1");
            var secondJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:disabled-2");
            var disabled = new UsageControlOptions
            {
                GuardrailsEnabled = false,
                DailyWorkspaceProviderCostCeilingUsd = 0m,
                MonthlyWorkspaceProviderCostCeilingUsd = 0m,
            };

            await using (var firstDb = new TaslimDbContext(options))
            {
                var first = await CreateLedger(firstDb, CreateControl(firstDb, disabled)).GetOrCreatePendingAsync(
                    workspaceId, userId, null, null, "hold:disabled-1", UsageFeature.Image,
                    generationJobId: firstJobId, estimatedProviderCostUsd: HoldUsd);
                Assert.Equal(UsageTransactionStatus.Pending, first.Status);
            }
            await using (var secondDb = new TaslimDbContext(options))
            {
                var second = await CreateLedger(secondDb, CreateControl(secondDb, disabled)).GetOrCreatePendingAsync(
                    workspaceId, userId, null, null, "hold:disabled-2", UsageFeature.Image,
                    generationJobId: secondJobId, estimatedProviderCostUsd: HoldUsd);
                Assert.Equal(UsageTransactionStatus.Pending, second.Status);
            }

            await using var verify = new TaslimDbContext(options);
            var rows = await verify.UsageTransactions.AsNoTracking().Where(row => row.WorkspaceId == workspaceId).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal(1.20m, rows.Sum(row => row.EstimatedProviderCostUsd ?? 0m));
        }
        finally
        {
            await DropSchemaAsync(schema);
        }
    }

    private static async Task AssertConcurrentHoldsAsync(bool monthly)
    {
        var (schema, options) = await CreateDisposableSchemaAsync();
        try
        {
            var (workspaceId, userId) = await SeedOwnerAsync(options);
            var firstJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:race-1");
            var secondJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:race-2");
            var settings = monthly
                ? new UsageControlOptions { GuardrailsEnabled = true, MonthlyWorkspaceProviderCostCeilingUsd = WorkspaceCapUsd }
                : new UsageControlOptions { GuardrailsEnabled = true, DailyWorkspaceProviderCostCeilingUsd = WorkspaceCapUsd };
            var feature = UsageFeature.Image;

            // Reproduce the real split path: both request preflights finish before either request
            // creates its pending UsageTransaction. They therefore both observe the same $0 basis.
            async Task<UsagePreflightResult> ReadPreflightAsync()
            {
                await using var db = new TaslimDbContext(options);
                return await CreateControl(db, settings).CheckPreflightAsync(workspaceId, feature, HoldUsd);
            }

            var preflights = await Task.WhenAll(ReadPreflightAsync(), ReadPreflightAsync());
            Assert.All(preflights, result => Assert.True(result.Allowed, result.RejectionCode));

            var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyCount = 0;
            async Task<(bool Reserved, string? RejectionCode)> ReserveAsync(string requestId, Guid jobId)
            {
                await using var db = new TaslimDbContext(options);
                var control = CreateControl(db, settings);
                if (Interlocked.Increment(ref readyCount) == 2) bothReady.TrySetResult();
                await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
                try
                {
                    var reservation = await CreateLedger(db, control).GetOrCreatePendingAsync(
                        workspaceId, userId, null, null, requestId, feature,
                        generationJobId: jobId, estimatedProviderCostUsd: HoldUsd);
                    Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
                    return (true, null);
                }
                catch (UsageGuardrailRejectedException exception)
                {
                    return (false, exception.Code);
                }
            }

            var outcomes = await Task.WhenAll(
                ReserveAsync("hold:race-1", firstJobId),
                ReserveAsync("hold:race-2", secondJobId));
            Assert.Single(outcomes.Where(result => result.Reserved));
            var loser = Assert.Single(outcomes.Where(result => !result.Reserved));
            Assert.Equal(monthly ? "MONTHLY_COST_CEILING_EXCEEDED" : "DAILY_COST_CEILING_EXCEEDED", loser.RejectionCode);

            await using var verify = new TaslimDbContext(options);
            var rows = await verify.UsageTransactions.AsNoTracking().Where(row => row.WorkspaceId == workspaceId).ToListAsync();
            Assert.Single(rows);
            Assert.Equal(UsageTransactionStatus.Pending, rows[0].Status);
            Assert.Equal(HoldUsd, rows[0].EstimatedProviderCostUsd);
            Assert.Equal(0m, rows[0].ChargedAmount);
            Assert.False(rows[0].IsBillable);
            Assert.Equal(UsageCurrencies.Usd, rows[0].Currency);
        }
        finally
        {
            await DropSchemaAsync(schema);
        }
    }

    private static async Task AssertSettlementAdmissionSerializationAsync(bool monthly)
    {
        const decimal pendingEstimateUsd = 0.60m;
        const decimal settledActualUsd = 0.80m;
        const decimal competingHoldUsd = 0.30m;
        var (schema, options) = await CreateDisposableSchemaAsync();
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var settings = monthly
            ? new UsageControlOptions { GuardrailsEnabled = true, MonthlyWorkspaceProviderCostCeilingUsd = WorkspaceCapUsd }
            : new UsageControlOptions { GuardrailsEnabled = true, DailyWorkspaceProviderCostCeilingUsd = WorkspaceCapUsd };
        var settlementReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueSettlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admissionLockRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var (workspaceId, userId) = await SeedOwnerAsync(options);
            var settlingJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:settle-race");
            var competingJobId = await SeedGenerationJobAsync(options, workspaceId, userId, "job:admit-race");
            Guid reservationId;
            await using (var db = new TaslimDbContext(options))
            {
                var reservation = await CreateLedger(db, CreateControl(db, settings)).GetOrCreatePendingAsync(
                    workspaceId, userId, null, null, "hold:settle-race", UsageFeature.Image,
                    generationJobId: settlingJobId, estimatedProviderCostUsd: pendingEstimateUsd);
                reservationId = reservation.Id;
            }

            await using var settlementDb = new TaslimDbContext(options);
            var settlementControl = new SettlementPauseUsageCostControl(
                CreateControl(settlementDb, settings), settlementReached, continueSettlement);
            var transaction = await settlementDb.UsageTransactions.SingleAsync(row => row.Id == reservationId);
            var settlement = CreateLedger(settlementDb, settlementControl).CompleteAsync(transaction,
                new AiUsageMetadata("synthetic-provider", "synthetic-model", null, null, null, null,
                    settledActualUsd, 1, "completed", false));
            await settlementReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await using var admissionDb = new TaslimDbContext(options);
            await admissionDb.Database.OpenConnectionAsync();
            var connection = (NpgsqlConnection)admissionDb.Database.GetDbConnection();
            await using var pidCommand = connection.CreateCommand();
            pidCommand.CommandText = "SELECT pg_backend_pid()";
            var admissionPid = (int)(await pidCommand.ExecuteScalarAsync())!;
            var admissionControl = new AdmissionSignalUsageCostControl(
                CreateControl(admissionDb, settings), admissionLockRequested);
            var admission = CreateLedger(admissionDb, admissionControl).GetOrCreatePendingAsync(
                workspaceId, userId, null, null, "hold:admit-race", UsageFeature.Image,
                generationJobId: competingJobId, estimatedProviderCostUsd: competingHoldUsd);
            await admissionLockRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));

            try
            {
                await WaitForPostgresBlockerAsync(connectionString, admissionPid, admission);
            }
            finally
            {
                continueSettlement.TrySetResult();
            }

            await settlement.WaitAsync(TimeSpan.FromSeconds(10));
            var rejection = await Assert.ThrowsAsync<UsageGuardrailRejectedException>(() => admission);
            Assert.Equal(monthly ? "MONTHLY_COST_CEILING_EXCEEDED" : "DAILY_COST_CEILING_EXCEEDED", rejection.Code);

            await using var verify = new TaslimDbContext(options);
            var rows = await verify.UsageTransactions.AsNoTracking().Where(row => row.WorkspaceId == workspaceId).ToListAsync();
            var settled = Assert.Single(rows);
            Assert.Equal(UsageTransactionStatus.Completed, settled.Status);
            Assert.True(settled.ProviderCostKnown);
            Assert.Equal(settledActualUsd, settled.ProviderCostUsd);
            Assert.Equal(0m, settled.ChargedAmount);
        }
        finally
        {
            continueSettlement.TrySetResult();
            await DropSchemaAsync(schema);
        }
    }

    private static async Task WaitForPostgresBlockerAsync(string connectionString, int blockedPid, Task pendingOperation)
    {
        await using var observer = new NpgsqlConnection(connectionString);
        await observer.OpenAsync();
        await using var command = observer.CreateCommand();
        command.CommandText = "SELECT cardinality(pg_blocking_pids(@pid)) > 0";
        command.Parameters.AddWithValue("pid", blockedPid);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (pendingOperation.IsCompleted)
            {
                await pendingOperation;
                throw new InvalidOperationException("Workspace admission completed while actual-cost settlement still held its barrier.");
            }
            if ((bool)(await command.ExecuteScalarAsync())!) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("The competing workspace admission did not block behind actual-cost settlement.");
    }

    private static async Task<(Guid WorkspaceId, Guid UserId)> SeedOwnerAsync(DbContextOptions<TaslimDbContext> options)
    {
        await using var db = new TaslimDbContext(options);
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser
        {
            Id = userId,
            UserName = $"usage-control-{userId:N}@example.com",
            NormalizedUserName = $"USAGE-CONTROL-{userId:N}@EXAMPLE.COM",
            Email = $"usage-control-{userId:N}@example.com",
            NormalizedEmail = $"USAGE-CONTROL-{userId:N}@EXAMPLE.COM",
            DisplayName = "Usage Control Fixture",
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId,
            Name = "Usage Control Fixture",
            Slug = $"usage-control-{workspaceId:N}",
            Type = WorkspaceType.Personal,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return (workspaceId, userId);
    }

    private static async Task<Guid> SeedGenerationJobAsync(
        DbContextOptions<TaslimDbContext> options, Guid workspaceId, Guid userId, string requestId)
    {
        await using var db = new TaslimDbContext(options);
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            JobType = GenerationJobTypes.ImageGenerate,
            Status = GenerationJobStatus.Pending,
            InputJson = "{}",
            RequestId = requestId,
            CreatedAt = DateTime.UtcNow,
        };
        db.GenerationJobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    private static async Task SeedKnownRefundedTransactionAsync(
        DbContextOptions<TaslimDbContext> options, Guid workspaceId, Guid userId, decimal providerCostUsd)
    {
        await using var db = new TaslimDbContext(options);
        var now = DateTime.UtcNow;
        var transaction = new UsageTransaction
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UserId = userId,
            RequestId = "usage-control:known-refund",
            Feature = UsageFeature.Image,
            Provider = "synthetic-provider",
            Model = "synthetic-model",
            Status = UsageTransactionStatus.Refunded,
            ProviderCostUsd = providerCostUsd,
            ProviderCostKnown = true,
            ChargedAmount = 0.50m,
            ReversedAmount = 0.50m,
            IsBillable = false,
            ChargedUnit = UsageChargeUnit.Usd,
            Currency = UsageCurrencies.Usd,
            CreatedAt = now,
            ReservedAt = now,
            ActualRecordedAt = now,
            CompletedAt = now,
            RefundedAt = now,
            BillableAt = now,
        };
        db.UsageTransactions.Add(transaction);
        db.UsageTransactionAdjustments.Add(new UsageTransactionAdjustment
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UsageTransactionId = transaction.Id,
            Type = UsageTransactionAdjustmentType.Refund,
            AmountUsd = 0.50m,
            Currency = UsageCurrencies.Usd,
            IdempotencyKey = $"usage-control:{transaction.Id:N}:refund",
            Reason = "Synthetic adjustment for known refunded provider spend",
            CreatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    private static IUsageCostControl CreateControl(TaslimDbContext db, UsageControlOptions settings) =>
        new UsageCostControl(db, Options.Create(settings), NullLogger<UsageCostControl>.Instance);

    private sealed class SettlementPauseUsageCostControl(
        IUsageCostControl inner,
        TaskCompletionSource settlementReached,
        TaskCompletionSource continueSettlement) : IUsageCostControl
    {
        public bool GuardrailsEnabled => inner.GuardrailsEnabled;
        public bool HasWorkspaceSpendCeilings => inner.HasWorkspaceSpendCeilings;
        public Task LockWorkspaceForAdmissionAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            inner.LockWorkspaceForAdmissionAsync(workspaceId, cancellationToken);
        public Task<UsagePreflightResult> CheckPreflightAsync(Guid workspaceId, UsageFeature feature, decimal? estimatedProviderCostUsd,
            CancellationToken cancellationToken = default) =>
            inner.CheckPreflightAsync(workspaceId, feature, estimatedProviderCostUsd, cancellationToken);
        public async Task MarkAnomalyAsync(UsageTransaction transaction, CancellationToken cancellationToken = default)
        {
            settlementReached.TrySetResult();
            await continueSettlement.Task.WaitAsync(cancellationToken);
            await inner.MarkAnomalyAsync(transaction, cancellationToken);
        }
    }

    private sealed class AdmissionSignalUsageCostControl(
        IUsageCostControl inner,
        TaskCompletionSource lockRequested) : IUsageCostControl
    {
        public bool GuardrailsEnabled => inner.GuardrailsEnabled;
        public bool HasWorkspaceSpendCeilings => inner.HasWorkspaceSpendCeilings;
        public async Task LockWorkspaceForAdmissionAsync(Guid workspaceId, CancellationToken cancellationToken = default)
        {
            lockRequested.TrySetResult();
            await inner.LockWorkspaceForAdmissionAsync(workspaceId, cancellationToken);
        }
        public Task<UsagePreflightResult> CheckPreflightAsync(Guid workspaceId, UsageFeature feature, decimal? estimatedProviderCostUsd,
            CancellationToken cancellationToken = default) =>
            inner.CheckPreflightAsync(workspaceId, feature, estimatedProviderCostUsd, cancellationToken);
        public Task MarkAnomalyAsync(UsageTransaction transaction, CancellationToken cancellationToken = default) =>
            inner.MarkAnomalyAsync(transaction, cancellationToken);
    }

    private static UsageLedgerService CreateLedger(TaslimDbContext db, IUsageCostControl control) => new(
        db,
        new AiCostCalculator(new AiModelCatalog(new ConfigurationBuilder().Build())),
        new SafeUsageChargingService(),
        control,
        NullLogger<UsageLedgerService>.Instance);

    private static async Task<(string Schema, DbContextOptions<TaslimDbContext> Options)> CreateDisposableSchemaAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"usage_control_holds_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = admin.CreateCommand();
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false };
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(builder.ConnectionString).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return (schema, options);
    }

    private static async Task DropSchemaAsync(string schema)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var drop = admin.CreateCommand();
        drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
        await drop.ExecuteNonQueryAsync();
    }
}
