using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Music;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderSpendReceiptConcurrencyTests
{
    [DisposablePostgresFact]
    public Task Concurrent_finalization_with_reused_receipt_id_settles_at_most_one_attempt_and_blocks_the_other_retry() =>
        VerifyConcurrentFinalizationAsync(inWorkerTransaction: false);

    [DisposablePostgresFact]
    public Task Receipt_collision_keeps_the_worker_transaction_usable_and_the_losing_reservation_held() =>
        VerifyConcurrentFinalizationAsync(inWorkerTransaction: true);

    private static async Task VerifyConcurrentFinalizationAsync(bool inWorkerTransaction)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"receipt_race_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var plainOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            Guid firstAttemptId;
            Guid secondAttemptId;
            VerifiedProviderSpendReceipt firstReceipt;
            VerifiedProviderSpendReceipt secondReceipt;
            await using (var setup = new TaslimDbContext(plainOptions))
            {
                await setup.Database.ExecuteSqlRawAsync(setup.Database.GenerateCreateScript());
                var now = DateTime.UtcNow;
                var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"receipt-race-{Guid.NewGuid():N}", DisplayName = "Synthetic test owner" };
                var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic receipt race", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal };
                var firstJob = NewJob(user.Id, workspace.Id, now);
                var secondJob = NewJob(user.Id, workspace.Id, now);
                var firstAttempt = NewAttempt(firstJob, now, 1);
                var secondAttempt = NewAttempt(secondJob, now, 1);
                setup.AddRange(user, workspace, firstJob, secondJob, firstAttempt, secondAttempt,
                    NewReservation(user.Id, workspace.Id, firstJob.Id, now),
                    NewReservation(user.Id, workspace.Id, secondJob.Id, now));
                await setup.SaveChangesAsync();

                firstAttemptId = firstAttempt.Id;
                secondAttemptId = secondAttempt.Id;
                firstReceipt = NewReceipt(firstJob, firstAttempt);
                secondReceipt = NewReceipt(secondJob, secondAttempt);
            }

            var barrier = new ConcurrentReceiptUpdateBarrier();
            var concurrentOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scoped)
                .AddInterceptors(barrier)
                .Options;
            var outcomes = await Task.WhenAll(
                FinalizeAsync(concurrentOptions, firstAttemptId, firstReceipt, inWorkerTransaction),
                FinalizeAsync(concurrentOptions, secondAttemptId, secondReceipt, inWorkerTransaction));

            Assert.Equal(2, barrier.Arrived);
            Assert.Equal(1, outcomes.Count(item => item.Result == true));
            Assert.All(outcomes, item => Assert.Null(item.Error));

            await using var verification = new TaslimDbContext(plainOptions);
            var attempts = await verification.GenerationProviderAttempts.AsNoTracking().ToListAsync();
            var settled = Assert.Single(attempts, ProviderSpendReceiptValidation.IsPersistedAndValid);
            Assert.Equal("shared-synthetic-receipt-id", settled.ProviderSpendReceiptId);
            var held = Assert.Single(attempts, item => !item.ProviderSpendReceiptVerified);
            Assert.Equal(GenerationProviderAttemptStatus.Started, held.Status);

            var heldJob = await verification.GenerationJobs.SingleAsync(item => item.Id == held.GenerationJobId);
            var budget = new GenerationBudgetService(
                verification,
                Options.Create(new GenerationBudgetOptions { Enabled = true }),
                NullLogger<GenerationBudgetService>.Instance,
                new SyntheticTestMusicOwnerMarginService());
            var rejected = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => budget.BeginAttemptAsync(
                heldJob,
                "synthetic-receipt-race-provider",
                "synthetic-model",
                new GenerationCostEstimate(true, 0.10m, UsageCurrencies.Usd, "synthetic-test-v1", DateTime.UtcNow, "synthetic-test-only", [])));
            Assert.Equal(GenerationJobErrorCodes.ProviderSpendReceiptRequired, rejected.Code);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static GenerationJob NewJob(Guid userId, Guid workspaceId, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        CreatedByUserId = userId,
        JobType = GenerationJobTypes.MusicGenerate,
        Status = GenerationJobStatus.Running,
        EstimatedProviderCostUsd = 0.10m,
        EstimatedProviderCostKnown = true,
        InputJson = "{}",
        ConcurrencyToken = Guid.NewGuid(),
        CreatedAt = now,
        StartedAt = now,
        ClaimExpiresAt = now.AddMinutes(2),
    };

    private static UsageTransaction NewReservation(Guid userId, Guid workspaceId, Guid jobId, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        UserId = userId,
        GenerationJobId = jobId,
        RequestId = $"generation:{jobId:N}",
        Feature = UsageFeature.Music,
        Provider = "synthetic",
        Model = "synthetic-model",
        Status = UsageTransactionStatus.Pending,
        EstimatedProviderCostUsd = 0.10m,
        ReservedAt = now,
        Currency = UsageCurrencies.Usd,
        ChargedUnit = UsageChargeUnit.Usd,
        ProviderCostUsd = 0m,
        ProviderCostKnown = false,
        ChargedAmount = 0m,
        IsBillable = false,
        CreatedAt = now,
    };

    private static GenerationProviderAttempt NewAttempt(GenerationJob job, DateTime now, int number) => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = job.Id,
        JobConcurrencyToken = job.ConcurrencyToken,
        IdempotencyKey = $"generation:{job.Id:N}:attempt:{number}",
        FinalizationKey = $"generation:{job.Id:N}:attempt:{number}",
        Capability = job.JobType,
        AttemptNumber = number,
        Provider = "synthetic-receipt-race-provider",
        ProviderAccountKey = "synthetic-test-account",
        Status = GenerationProviderAttemptStatus.Started,
        ResultClassification = "Started",
        EstimatedProviderCostUsd = 0.10m,
        EstimatedProviderCostKnown = true,
        Currency = UsageCurrencies.Usd,
        StartedAt = now,
    };

    private static VerifiedProviderSpendReceipt NewReceipt(GenerationJob job, GenerationProviderAttempt attempt) => new(
        job.Id,
        attempt.Id,
        job.ConcurrencyToken,
        attempt.Provider,
        attempt.ProviderAccountKey!,
        null,
        "shared-synthetic-receipt-id",
        UsageCurrencies.Usd,
        ProviderSpendReceiptKind.FinalCost,
        0.08m,
        new string('A', 64),
        ProviderSpendReceiptSource.AuthenticatedProviderResponse);

    private static async Task<(bool? Result, Exception? Error)> FinalizeAsync(
        DbContextOptions<TaslimDbContext> options,
        Guid attemptId,
        VerifiedProviderSpendReceipt receipt,
        bool inWorkerTransaction)
    {
        await using var db = new TaslimDbContext(options);
        var attempt = await db.GenerationProviderAttempts.SingleAsync(item => item.Id == attemptId);
        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions()),
            NullLogger<GenerationBudgetService>.Instance);
        try
        {
            await using var transaction = inWorkerTransaction ? await db.Database.BeginTransactionAsync() : null;
            var settled = await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                attempt, receipt, GenerationProviderAttemptStatus.Succeeded);
            if (transaction is not null)
            {
                Assert.True(await db.GenerationProviderAttempts.AnyAsync(item => item.Id == attemptId));
                await transaction.CommitAsync();
            }
            return (settled, null);
        }
        catch (Exception exception)
        {
            return (null, exception);
        }
    }

    private sealed class ConcurrentReceiptUpdateBarrier : DbCommandInterceptor
    {
        private readonly TaskCompletionSource bothUpdatesReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;
        public int Arrived => Volatile.Read(ref arrived);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("GenerationProviderAttempts", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("ProviderSpendReceiptId", StringComparison.OrdinalIgnoreCase))
            {
                if (Interlocked.Increment(ref arrived) >= 2)
                    bothUpdatesReady.TrySetResult();
                await bothUpdatesReady.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }

            return result;
        }
    }
}
