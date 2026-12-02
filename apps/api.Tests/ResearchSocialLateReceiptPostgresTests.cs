using System.Data.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Notifications;
using Taslim.Api.Persistence;
using Taslim.Api.Social;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchSocialLateReceiptPostgresTests
{
    [DisposablePostgresFact]
    public Task Late_social_failure_stays_held_until_original_worker_reconciles_receipt_and_project_cap() =>
        RunLateSocialReceiptAsync(cancellationRequested: false);

    [DisposablePostgresFact]
    public Task Late_social_cancellation_stays_held_until_original_worker_reconciles_receipt_and_project_cap() =>
        RunLateSocialReceiptAsync(cancellationRequested: true);

    private static async Task RunLateSocialReceiptAsync(bool cancellationRequested)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!)
        {
            Pooling = false,
            Multiplexing = false,
        };
        var schema = $"social_receipt_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin))
            await create.ExecuteNonQueryAsync();

        var scopedConnection = new NpgsqlConnectionStringBuilder(connectionString.ConnectionString)
        {
            SearchPath = schema,
            Pooling = false,
            Multiplexing = false,
        }.ConnectionString;
        var handler = new HeldSocialProviderHandler(failLate: !cancellationRequested);
        var leaseRenewal = new LeaseRenewalCommandInterceptor();
        var factory = new PostgresLateReceiptFactory(handler, scopedConnection, leaseRenewal);
        GenerationJobWorker? original = null;
        GenerationJobWorker? recovery = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                await db.Database.EnsureCreatedAsync(timeout.Token);
            }

            var jobId = await QueueReservedSocialJobAsync(factory, timeout.Token);
            original = CreateWorker(factory, cancellationPollMilliseconds: 60_000);
            recovery = CreateWorker(factory, cancellationPollMilliseconds: 20);
            await original.StartAsync(timeout.Token);
            var originalClaim = await handler.Started.Task.WaitAsync(timeout.Token);
            // Wait for the monitor's lease-only UPDATE to complete, then verify its committed value in PostgreSQL.
            await leaseRenewal.InitialRenewalCompleted.Task.WaitAsync(timeout.Token);
            Guid attemptId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var renewedLease = await db.GenerationJobs.AsNoTracking().Where(row => row.Id == jobId)
                    .Select(row => row.ClaimExpiresAt).SingleAsync(timeout.Token);
                Assert.True(renewedLease.HasValue && renewedLease.Value > DateTime.UtcNow);
                var attempt = await db.GenerationProviderAttempts.AsNoTracking()
                    .SingleAsync(row => row.GenerationJobId == jobId, timeout.Token);
                Assert.Equal(originalClaim, attempt.JobConcurrencyToken);
                Assert.Equal(0.10m, attempt.EstimatedProviderCostUsd);
                Assert.False(attempt.ActualProviderCostKnown);
                attemptId = attempt.Id;

                var expired = DateTime.UtcNow.AddMinutes(-1);
                var affected = await db.GenerationJobs.Where(row => row.Id == jobId && row.ConcurrencyToken == originalClaim)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(row => row.ClaimExpiresAt, expired)
                        .SetProperty(row => row.CancellationRequested, cancellationRequested), timeout.Token);
                Assert.Equal(1, affected);
            }

            var expectedStatus = cancellationRequested ? GenerationJobStatus.Cancelled : GenerationJobStatus.Failed;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                await recovery!.RecoverExpiredClaimsAsync(db,
                    scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>(),
                    scope.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>(),
                    scope.ServiceProvider.GetRequiredService<INotificationEventWriter>(),
                    scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>(), timeout.Token, jobId);
                var held = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == jobId, timeout.Token);
                Assert.Equal(GenerationJobStatus.Running, held.Status);
                Assert.Equal(originalClaim, held.ConcurrencyToken);
                Assert.True(held.ClaimExpiresAt.HasValue && held.ClaimExpiresAt.Value < DateTime.UtcNow);
                Assert.Equal(cancellationRequested, held.CancellationRequested);
                var heldAttempt = await db.GenerationProviderAttempts.AsNoTracking()
                    .SingleAsync(row => row.GenerationJobId == jobId, timeout.Token);
                Assert.Equal(attemptId, heldAttempt.Id);
                Assert.Equal(originalClaim, heldAttempt.JobConcurrencyToken);
                Assert.Equal(GenerationProviderAttemptStatus.Started, heldAttempt.Status);
                Assert.False(heldAttempt.ActualProviderCostKnown);
                var ledger = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId, timeout.Token);
                Assert.Equal(UsageTransactionStatus.Pending, ledger.Status);
                Assert.False(ledger.ProviderCostKnown);
                Assert.Equal(0m, ledger.ChargedAmount);
                Assert.Equal(1, handler.Dispatches);
                // Complete the hold assertion before the same worker renews its still-current claim.
                Assert.Equal(1, await db.GenerationJobs.Where(row => row.Id == jobId && row.ConcurrencyToken == originalClaim)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimExpiresAt, DateTime.UtcNow.AddMinutes(2)), timeout.Token));
            }

            handler.Release();
            await WaitAsync(factory, db => db.UsageTransactions.AnyAsync(row => row.GenerationJobId == jobId
                && row.ProviderCostKnown && row.ProviderCostUsd == HeldSocialProviderHandler.ReceiptUsd
                && row.Currency == UsageCurrencies.Usd && row.CostBasis == UsageCostBasis.Actual, timeout.Token), timeout.Token);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var job = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == jobId, timeout.Token);
                Assert.Equal(expectedStatus, job.Status);
                Assert.Equal(originalClaim, job.ConcurrencyToken);
                var attempts = await db.GenerationProviderAttempts.AsNoTracking()
                    .Where(row => row.GenerationJobId == jobId).ToListAsync(timeout.Token);
                var stored = Assert.Single(attempts);
                Assert.Equal(attemptId, stored.Id);
                Assert.Equal(originalClaim, stored.JobConcurrencyToken);
                Assert.Equal(cancellationRequested ? GenerationProviderAttemptStatus.Cancelled : GenerationProviderAttemptStatus.Failed, stored.Status);
                Assert.Equal(0.10m, stored.EstimatedProviderCostUsd);
                Assert.True(stored.ActualProviderCostKnown);
                Assert.Equal(HeldSocialProviderHandler.ReceiptUsd, stored.ActualProviderCostUsd);
                Assert.Equal(UsageCurrencies.Usd, stored.Currency);
                Assert.False(await db.GenerationJobOutputs.AnyAsync(row => row.GenerationJobId == jobId, timeout.Token));
                var usage = await db.UsageTransactions.AsNoTracking().Where(row => row.GenerationJobId == jobId).ToListAsync(timeout.Token);
                var ledger = Assert.Single(usage);
                Assert.Equal(cancellationRequested ? UsageTransactionStatus.Cancelled : UsageTransactionStatus.Failed, ledger.Status);
                Assert.True(ledger.ProviderCostKnown);
                Assert.Equal(HeldSocialProviderHandler.ReceiptUsd, ledger.ProviderCostUsd);
                Assert.Equal(UsageCurrencies.Usd, ledger.Currency);
                Assert.Equal(UsageCostBasis.Actual, ledger.CostBasis);
                Assert.False(ledger.IsBillable);
                Assert.Equal(0m, ledger.ChargedAmount);
                Assert.Equal(0m, ledger.ReversedAmount);
                Assert.Equal(1, handler.Dispatches);

                // A second admission must see the recovered receipt, not just its lower reservation.
                var projectId = job.ProjectId!.Value;
                var probe = new GenerationJob
                {
                    Id = Guid.NewGuid(), WorkspaceId = job.WorkspaceId, ProjectId = projectId,
                    CreatedByUserId = job.CreatedByUserId, JobType = GenerationJobTypes.SocialGenerate,
                    InputJson = job.InputJson, Status = GenerationJobStatus.Running, CreatedAt = DateTime.UtcNow,
                    QueuedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow, ConcurrencyToken = Guid.NewGuid(),
                    ClaimExpiresAt = DateTime.UtcNow.AddMinutes(2), EstimatedProviderCostKnown = true, EstimatedProviderCostUsd = 0.02m,
                };
                db.GenerationJobs.Add(probe);
                await db.SaveChangesAsync(timeout.Token);
                var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
                Assert.True(budget.TracksProviderReceipts(job));
                var rejected = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => budget.BeginAttemptAsync(
                    probe, "synthetic", "model", new GenerationCostEstimate(true, 0.02m, UsageCurrencies.Usd,
                        "synthetic-test", DateTime.UtcNow, "synthetic", []), timeout.Token));
                Assert.Equal("PROJECT_COST_CAP_EXCEEDED", rejected.Code);
                Assert.False(await db.GenerationProviderAttempts.AnyAsync(row => row.GenerationJobId == probe.Id, timeout.Token));
            }
        }
        finally
        {
            handler.Release();
            if (original is not null) await original.StopAsync(CancellationToken.None);
            if (recovery is not null) await recovery.StopAsync(CancellationToken.None);
            factory.Dispose();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static GenerationJobWorker CreateWorker(PostgresLateReceiptFactory factory, int cancellationPollMilliseconds) => new(
        factory.Services.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new GenerationJobOptions
        {
            WorkerEnabled = true,
            WorkerConcurrency = 1,
            PollIntervalMilliseconds = 60_000,
            ClaimRecoveryIntervalMilliseconds = 60_000,
            CancellationPollMilliseconds = cancellationPollMilliseconds,
            ClaimLeaseMinutes = 2,
            MaxAutomaticRetries = 3,
        }),
        NullLogger<GenerationJobWorker>.Instance);

    private static async Task WaitAsync(PostgresLateReceiptFactory factory,
        Func<TaslimDbContext, Task<bool>> observed, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            using var scope = factory.Services.CreateScope();
            if (await observed(scope.ServiceProvider.GetRequiredService<TaslimDbContext>())) return;
            await Task.Delay(40, cancellation);
        }
    }

    private static async Task<Guid> QueueReservedSocialJobAsync(PostgresLateReceiptFactory factory, CancellationToken cancellationToken)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser
        {
            Id = userId,
            UserName = userId.ToString("N"),
            DisplayName = "Synthetic Social worker",
        });
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId,
            Name = "Synthetic Social workspace",
            Slug = workspaceId.ToString("N"),
            Type = WorkspaceType.Personal,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.Projects.Add(new Project
        {
            Id = projectId,
            WorkspaceId = workspaceId,
            Name = "Synthetic Social cap project",
            CreatedAt = now,
            UpdatedAt = now,
        });
        var input = SocialGenerationContractMapper.SerializeInput(SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
        {
            WorkspaceId = workspaceId,
            ProjectId = projectId,
            Prompt = "Synthetic prompt",
        }));
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            ProjectId = projectId,
            CreatedByUserId = userId,
            JobType = GenerationJobTypes.SocialGenerate,
            InputJson = input,
            Provider = "synthetic",
            ProviderModel = "model",
            Status = GenerationJobStatus.Queued,
            CreatedAt = now,
            QueuedAt = now,
            EstimatedProviderCostKnown = true,
            EstimatedProviderCostUsd = 0.10m,
        };
        db.GenerationJobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        await scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>().BeginAsync(job, cancellationToken: cancellationToken);
        return job.Id;
    }

    private sealed class PostgresLateReceiptFactory(HeldSocialProviderHandler handler, string connectionString,
        LeaseRenewalCommandInterceptor leaseRenewal) : GenerationJobsApiFactory
    {
        protected override bool WorkerEnabled => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Database:ApplyMigrations", "false");
            builder.UseSetting("GenerationBudget:Enabled", "true");
            builder.UseSetting("GenerationBudget:ProjectEstimatedCostCeilingUsd", "0.25");
            builder.UseSetting("ResearchGeneration:Enabled", "true");
            builder.UseSetting("SocialGeneration:Enabled", "true");
            builder.UseSetting("GenerationJobs:WorkerEnabled", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options.UseNpgsql(connectionString).AddInterceptors(leaseRenewal));
                services.RemoveAll<IGenerationJobHandler>();
                services.AddSingleton<IGenerationJobHandler>(handler);
            });
        }
    }

    private sealed class LeaseRenewalCommandInterceptor : DbCommandInterceptor
    {
        internal TaskCompletionSource InitialRenewalCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            var completed = await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
            if (IsLeaseOnlyUpdate(command.CommandText)) InitialRenewalCompleted.TrySetResult();
            return completed;
        }

        private static bool IsLeaseOnlyUpdate(string commandText)
        {
            if (!commandText.Contains("UPDATE \"GenerationJobs\"", StringComparison.OrdinalIgnoreCase)) return false;
            var set = commandText.IndexOf("SET", StringComparison.OrdinalIgnoreCase);
            var where = set < 0 ? -1 : commandText.IndexOf("WHERE", set + 3, StringComparison.OrdinalIgnoreCase);
            if (set < 0 || where < 0) return false;
            var assignments = commandText[(set + 3)..where].Trim();
            return assignments.StartsWith("\"ClaimExpiresAt\"", StringComparison.OrdinalIgnoreCase)
                && !assignments.Contains("\"Status\"", StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class HeldSocialProviderHandler(bool failLate) : IGenerationJobHandler
    {
        internal const decimal ReceiptUsd = 0.23845678m;
        private readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        internal TaskCompletionSource<Guid> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Dispatches => Volatile.Read(ref calls);
        internal void Release() => finish.TrySetResult();
        public bool CanHandle(string jobType) => jobType == GenerationJobTypes.SocialGenerate;

        public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            Started.TrySetResult(job.ConcurrencyToken);
            await finish.Task.WaitAsync(TimeSpan.FromSeconds(55));
            var usage = new AiUsageMetadata("synthetic", "model", null, null, null, null, ReceiptUsd, 55,
                "provider_accepted", false, Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual)
            {
                ProviderReport = (ReceiptUsd, UsageCurrencies.Usd),
            };
            if (failLate)
                throw new SocialGenerationStageException(SocialGenerationStages.Storage,
                    GenerationJobErrorCodes.SocialStorageFailed, "Synthetic late Social failure", usage);
            return new GenerationHandlerResult("{}", [], usage);
        }
    }
}
