using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Generation;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class GenerationBudgetProjectCapTests
{
    [Fact]
    public async Task Completed_actual_cost_from_another_job_is_reconciled_before_project_admission()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);

        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(jobCount: 2, now);
        var earlierAttempt = CreateAttempt(fixture.Jobs[0], 1, 0.50m, GenerationProviderAttemptStatus.Started, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project);
        db.GenerationJobs.AddRange(fixture.Jobs);
        db.GenerationProviderAttempts.Add(earlierAttempt);
        await db.SaveChangesAsync();

        var service = CreateService(db, projectCap: 1m);
        await service.CompleteAttemptAsync(
            earlierAttempt,
            actualProviderCostUsd: 1.10m,
            actualCostKnown: true,
            GenerationProviderAttemptStatus.Succeeded);

        var exception = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => service.BeginAttemptAsync(
            fixture.Jobs[1],
            "synthetic",
            "provider-neutral",
            Estimate(0.20m, now)));

        Assert.Equal("PROJECT_COST_CAP_EXCEEDED", exception.Code);
        Assert.Equal(1.10m, earlierAttempt.ActualProviderCostUsd);
        Assert.True(earlierAttempt.ActualProviderCostKnown);
        Assert.Equal(1, await db.GenerationProviderAttempts.CountAsync());
    }

    [Theory]
    [InlineData("USD", 0.0, true)]
    [InlineData("usd", 0.43, true)]
    [InlineData("EUR", 0.43, false)]
    [InlineData(null, 0.43, false)]
    [InlineData("USD", -0.43, false)]
    public void Project_receipt_uses_original_provider_units_before_catalog_enrichment(string? currency, double amount, bool expectedKnown)
    {
        var originalAmount = (decimal)amount;
        var usage = new AiUsageMetadata("fixture", "model", null, null, null, 0.15m, originalAmount, 0, "completed", true,
            Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Estimated) { ProviderReport = (originalAmount, currency) };
        Assert.Equal(expectedKnown ? originalAmount : (decimal?)null, GenerationJobWorker.ReportedAttemptUsd(usage));
        Assert.Null(GenerationJobWorker.ReportedAttemptUsd(usage with { ProviderReport = null }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_workspace_ceiling_keeps_its_estimate_even_when_a_project_receipt_is_smaller(bool enableProjectCap)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(2, now);
        var prior = CreateAttempt(fixture.Jobs[0], 1, 0.80m, GenerationProviderAttemptStatus.Succeeded, now);
        prior.ActualProviderCostKnown = true;
        prior.ActualProviderCostUsd = 0.10m;
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, prior);
        db.GenerationJobs.AddRange(fixture.Jobs);
        await db.SaveChangesAsync();
        var settings = new GenerationBudgetOptions { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 1m, ProjectEstimatedCostCeilingUsd = enableProjectCap ? 1m : null };
        var service = new GenerationBudgetService(db, Options.Create(settings), NullLogger<GenerationBudgetService>.Instance);
        var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
            service.BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.21m, now)));
        Assert.Equal("WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", rejection.Code);
    }

    [Theory]
    [InlineData("EUR", 0.01)]
    [InlineData("USD", -0.01)]
    public async Task Unusable_historical_actuals_retain_the_project_reservation(string currency, double invalidActual)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(2, now);
        var prior = CreateAttempt(fixture.Jobs[0], 1, 0.80m, GenerationProviderAttemptStatus.Succeeded, now);
        prior.Currency = currency;
        prior.ActualProviderCostUsd = (decimal)invalidActual;
        prior.ActualProviderCostKnown = true;
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, prior);
        db.GenerationJobs.AddRange(fixture.Jobs);
        await db.SaveChangesAsync();
        var service = CreateService(db, 1m);
        var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
            service.BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.21m, now)));
        Assert.Equal("PROJECT_COST_CAP_EXCEEDED", rejection.Code);
        await service.BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.20m, now));
    }

    [Theory]
    [InlineData("EUR", 0.25, true)]
    [InlineData("USD", -0.25, true)]
    [InlineData("EUR", 0.25, false)]
    [InlineData("USD", -0.25, false)]
    public async Task A_failure_updates_an_invalid_stored_amount_only_with_a_valid_receipt(string currency, double invalidAmount, bool known)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var fixture = CreateProjectFixture(1, DateTime.UtcNow);
        var job = fixture.Jobs[0];
        var attempt = CreateAttempt(job, 1, 0.10m, GenerationProviderAttemptStatus.Started, DateTime.UtcNow);
        attempt.Currency = currency;
        attempt.ActualProviderCostKnown = true;
        attempt.ActualProviderCostUsd = (decimal)invalidAmount;
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, job, attempt);
        await db.SaveChangesAsync();
        await CreateService(db, 1m).CompleteAttemptAsync(attempt, known ? 0.67m : null, known, GenerationProviderAttemptStatus.Failed, "OUTPUT_INVALID");
        Assert.Equal(GenerationProviderAttemptStatus.Failed, attempt.Status);
        Assert.Equal(known ? 0.67m : (decimal)invalidAmount, attempt.ActualProviderCostUsd);
        Assert.True(attempt.ActualProviderCostKnown);
        Assert.Equal(known ? UsageCurrencies.Usd : currency, attempt.Currency);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_attempt_keeps_its_first_reported_cost_and_first_terminal_outcome(bool reportedAfterCancellation)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(1, now);
        var job = fixture.Jobs[0];
        var attempt = CreateAttempt(job, 1, 0.12m, GenerationProviderAttemptStatus.Started, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, job, attempt);
        await db.SaveChangesAsync();
        await using var otherDb = CreateDb(connection);
        var stale = await otherDb.GenerationProviderAttempts.SingleAsync();
        var budget = CreateService(db, 1m);
        if (!reportedAfterCancellation) await budget.RecordReportedCostAsync(job, attempt, 0.67m);
        await budget.CompleteAttemptAsync(attempt, null, false, GenerationProviderAttemptStatus.Cancelled, "JOB_CANCELLED");
        var completedAt = attempt.CompletedAt;
        if (reportedAfterCancellation) await budget.RecordReportedCostAsync(job, attempt, 0.67m);
        await budget.RecordReportedCostAsync(job, attempt, 0.98m);
        await CreateService(otherDb, 1m).CompleteAttemptAsync(stale, 0.89m, true, GenerationProviderAttemptStatus.Succeeded);
        Assert.Equal(GenerationProviderAttemptStatus.Cancelled, stale.Status);
        Assert.Equal("JOB_CANCELLED", stale.FailureCode);
        Assert.Equal(completedAt, stale.CompletedAt);
        Assert.True(stale.ActualProviderCostKnown);
        Assert.Equal(0.67m, stale.ActualProviderCostUsd);
        Assert.Equal(GenerationProviderAttemptStatus.Cancelled, (await db.GenerationProviderAttempts.AsNoTracking().SingleAsync()).Status);
        Assert.False(await db.UsageTransactions.AnyAsync());
    }

    [DisposablePostgresFact]
    public async Task Postgres_admission_waits_for_the_project_receipt_and_reads_its_committed_amount()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"project_budget_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            await using var receiptDb = new TaslimDbContext(options);
            await receiptDb.Database.ExecuteSqlRawAsync(receiptDb.Database.GenerateCreateScript());
            var now = DateTime.UtcNow;
            var fixture = CreateProjectFixture(3, now);
            receiptDb.AddRange(fixture.Workspace, fixture.User, fixture.Project);
            receiptDb.GenerationJobs.AddRange(fixture.Jobs);
            await receiptDb.SaveChangesAsync();
            var budget = CreateService(receiptDb, 1m);
            var attempt = await budget.BeginAttemptAsync(fixture.Jobs[0], "synthetic", null, Estimate(0.10m, now));
            await using var admissionDb = new TaslimDbContext(options);
            await admissionDb.Database.OpenConnectionAsync();
            var admission = CreateService(admissionDb, 1m);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var transaction = await receiptDb.Database.BeginTransactionAsync(timeout.Token);
            await budget.RecordReportedCostAsync(fixture.Jobs[0], attempt, 0.80m, timeout.Token);
            var pending = admission.BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.30m, now), timeout.Token);
            await using var waiting = new NpgsqlCommand("SELECT cardinality(pg_blocking_pids(@pid)) > 0", admin);
            waiting.Parameters.AddWithValue("pid", ((NpgsqlConnection)admissionDb.Database.GetDbConnection()).ProcessID);
            while (!Equals(await waiting.ExecuteScalarAsync(timeout.Token), true)) await Task.Delay(20, timeout.Token);
            await transaction.CommitAsync(timeout.Token);
            var rejected = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => pending);
            Assert.Equal("PROJECT_COST_CAP_EXCEEDED", rejected.Code);
            await admission.BeginAttemptAsync(fixture.Jobs[2], "synthetic", null, Estimate(0.20m, now), timeout.Token);
            Assert.Equal(2, await admissionDb.GenerationProviderAttempts.CountAsync(timeout.Token));
            Assert.False(await admissionDb.UsageTransactions.AnyAsync(timeout.Token));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Finalizing_an_unflushed_attempt_persists_its_terminal_outcome()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(1, now);
        var job = fixture.Jobs[0];
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, job);
        await db.SaveChangesAsync();
        var attempt = CreateAttempt(job, 1, 0.10m, GenerationProviderAttemptStatus.Started, now);
        db.Add(attempt);
        var service = new GenerationBudgetService(db, Options.Create(new GenerationBudgetOptions()), NullLogger<GenerationBudgetService>.Instance);
        await service.CompleteAttemptAsync(attempt, 0.07m, true, GenerationProviderAttemptStatus.Succeeded);
        var result = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        Assert.Equal(GenerationProviderAttemptStatus.Succeeded, result.Status);
        Assert.Equal(0.07m, result.ActualProviderCostUsd);
        Assert.True(result.ActualProviderCostKnown);
    }

    [Fact]
    public async Task An_existing_finalization_transaction_owns_the_project_lock_and_rollback()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(1, now);
        var job = fixture.Jobs[0];
        var attempt = CreateAttempt(job, 1, 0.10m, GenerationProviderAttemptStatus.Started, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, job, attempt);
        await db.SaveChangesAsync();
        var budget = CreateService(db, 1m);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await budget.RecordReportedCostAsync(job, attempt, 0.50m);
            await budget.CompleteAttemptAsync(attempt, null, false, GenerationProviderAttemptStatus.Cancelled);
            Assert.Equal(0.50m, attempt.ActualProviderCostUsd);
            await transaction.RollbackAsync();
        }
        var original = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        Assert.Equal(GenerationProviderAttemptStatus.Started, original.Status);
        Assert.False(original.ActualProviderCostKnown);
        Assert.Null(original.ActualProviderCostUsd);
    }

    [Fact]
    public async Task Project_cap_sum_uses_exact_decimal_values_at_and_just_above_the_boundary()
    {
        Assert.True(await CanStartAtProjectExposureAsync(0.87654322m)); // 0.12345678 + 0.87654322 == 1.00000000
        Assert.False(await CanStartAtProjectExposureAsync(0.87654323m)); // one 1e-8 USD unit above the cap
    }

    [Fact]
    public async Task Concurrent_jobs_cannot_both_reserve_cost_over_the_project_cap()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"generation-budget-{Guid.NewGuid():N}.sqlite");
        try
        {
            var now = DateTime.UtcNow;
            var fixture = CreateProjectFixture(jobCount: 2, now);
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseSqlite($"Data Source={databasePath};Default Timeout=30")
                .Options;
            await using (var seedDb = new TaslimDbContext(options))
            {
                seedDb.Database.EnsureCreated();
                seedDb.AddRange(fixture.Workspace, fixture.User, fixture.Project);
                seedDb.GenerationJobs.AddRange(fixture.Jobs);
                await seedDb.SaveChangesAsync();
            }

            var startGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = fixture.Jobs.Select(TryStartAsync).ToArray();
            startGate.SetResult(true);
            var admitted = await Task.WhenAll(starts);

            Assert.Equal(1, admitted.Count(result => result));
            await using var verifyDb = new TaslimDbContext(options);
            Assert.Equal(1, await verifyDb.GenerationProviderAttempts.CountAsync());

            async Task<bool> TryStartAsync(GenerationJob job)
            {
                await startGate.Task;
                await using var workerDb = new TaslimDbContext(options);
                var service = CreateService(workerDb, projectCap: 1m);
                try
                {
                    await service.BeginAttemptAsync(job, "synthetic", "provider-neutral", Estimate(0.60m, now));
                    return true;
                }
                catch (GenerationBudgetRejectedException exception) when (exception.Code == "PROJECT_COST_CAP_EXCEEDED")
                {
                    return false;
                }
            }
        }
        finally
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(databasePath)!, Path.GetFileName(databasePath) + "*"))
                File.Delete(file);
        }
    }

    [Fact]
    public async Task Project_cap_is_scoped_to_workspace_and_project_provider_exposure()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);

        var now = DateTime.UtcNow;
        var workspaceId = Guid.NewGuid();
        var otherWorkspaceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var targetProjectId = Guid.NewGuid();
        var sameWorkspaceOtherProjectId = Guid.NewGuid();
        var otherWorkspaceProjectId = Guid.NewGuid();
        var targetJobId = Guid.NewGuid();
        var sameWorkspaceJobId = Guid.NewGuid();
        var otherWorkspaceJobId = Guid.NewGuid();
        var targetJobToken = Guid.NewGuid();
        var sameWorkspaceJobToken = Guid.NewGuid();
        var otherWorkspaceJobToken = Guid.NewGuid();

        var workspace = new Workspace
        {
            Id = workspaceId, Name = "Target workspace", Slug = $"target-{workspaceId:N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var otherWorkspace = new Workspace
        {
            Id = otherWorkspaceId, Name = "Other workspace", Slug = $"other-{otherWorkspaceId:N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var user = new ApplicationUser
        {
            Id = userId, UserName = "isolation@example.test", NormalizedUserName = "ISOLATION@EXAMPLE.TEST",
            Email = "isolation@example.test", NormalizedEmail = "ISOLATION@EXAMPLE.TEST",
            DisplayName = "Isolation Test", CreatedAt = now, UpdatedAt = now,
        };
        var targetProject = new Project
        {
            Id = targetProjectId, WorkspaceId = workspaceId, Name = "Target project", CreatedAt = now, UpdatedAt = now,
        };
        var sameWorkspaceOtherProject = new Project
        {
            Id = sameWorkspaceOtherProjectId, WorkspaceId = workspaceId, Name = "Other project", CreatedAt = now, UpdatedAt = now,
        };
        var otherWorkspaceProject = new Project
        {
            Id = otherWorkspaceProjectId, WorkspaceId = otherWorkspaceId, Name = "Other workspace project", CreatedAt = now, UpdatedAt = now,
        };
        var targetJob = new GenerationJob
        {
            Id = targetJobId, WorkspaceId = workspaceId, ProjectId = targetProjectId, CreatedByUserId = userId,
            JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
            InputJson = "{}", ConcurrencyToken = targetJobToken, CreatedAt = now,
        };
        var sameWorkspaceJob = new GenerationJob
        {
            Id = sameWorkspaceJobId, WorkspaceId = workspaceId, ProjectId = sameWorkspaceOtherProjectId, CreatedByUserId = userId,
            JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
            InputJson = "{}", ConcurrencyToken = sameWorkspaceJobToken, CreatedAt = now,
        };
        var otherWorkspaceJob = new GenerationJob
        {
            Id = otherWorkspaceJobId, WorkspaceId = otherWorkspaceId, ProjectId = otherWorkspaceProjectId, CreatedByUserId = userId,
            JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
            InputJson = "{}", ConcurrencyToken = otherWorkspaceJobToken, CreatedAt = now,
        };
        var sameWorkspaceOtherProjectAttempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = sameWorkspaceJobId, JobConcurrencyToken = sameWorkspaceJobToken,
            IdempotencyKey = "generation:other-project:attempt:1", AttemptNumber = 1,
            Provider = "synthetic", Capability = sameWorkspaceJob.JobType, Status = GenerationProviderAttemptStatus.Succeeded,
            ResultClassification = "Succeeded", Currency = UsageCurrencies.Usd, StartedAt = now,
            FinalizationKey = "generation:other-project:finalization:1", EstimatedProviderCostUsd = 0.95m,
            EstimatedProviderCostKnown = true,
        };
        var otherWorkspaceAttempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = otherWorkspaceJobId, JobConcurrencyToken = otherWorkspaceJobToken,
            IdempotencyKey = "generation:other-workspace:attempt:1", AttemptNumber = 1,
            Provider = "synthetic", Capability = otherWorkspaceJob.JobType, Status = GenerationProviderAttemptStatus.Succeeded,
            ResultClassification = "Succeeded", Currency = UsageCurrencies.Usd, StartedAt = now,
            FinalizationKey = "generation:other-workspace:finalization:1", EstimatedProviderCostUsd = 0.95m,
            EstimatedProviderCostKnown = true,
        };
        db.AddRange(
            workspace, otherWorkspace, user,
            targetProject, sameWorkspaceOtherProject, otherWorkspaceProject,
            targetJob, sameWorkspaceJob, otherWorkspaceJob,
            sameWorkspaceOtherProjectAttempt, otherWorkspaceAttempt);
        await db.SaveChangesAsync();

        var service = CreateService(db, projectCap: 1m, workspaceCap: 1.5m);
        var attempt = await service.BeginAttemptAsync(
            targetJob,
            "synthetic",
            "provider-neutral",
            Estimate(0.30m, now));

        Assert.Equal(1, attempt.AttemptNumber);
        Assert.Equal(3, await db.GenerationProviderAttempts.CountAsync());
    }

    private static async Task<bool> CanStartAtProjectExposureAsync(decimal secondPriorEstimate)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);

        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(jobCount: 3, now);
        var firstAttempt = CreateAttempt(fixture.Jobs[0], 1, 0.12345678m, GenerationProviderAttemptStatus.Succeeded, now);
        var secondAttempt = CreateAttempt(fixture.Jobs[1], 1, secondPriorEstimate, GenerationProviderAttemptStatus.Succeeded, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project);
        db.GenerationJobs.AddRange(fixture.Jobs);
        db.GenerationProviderAttempts.AddRange(firstAttempt, secondAttempt);
        await db.SaveChangesAsync();

        var service = CreateService(db, projectCap: 1m);
        try
        {
            await service.BeginAttemptAsync(fixture.Jobs[2], "synthetic", "provider-neutral", Estimate(0m, now));
            return true;
        }
        catch (GenerationBudgetRejectedException exception) when (exception.Code == "PROJECT_COST_CAP_EXCEEDED")
        {
            return false;
        }
    }

    private static ProjectBudgetFixture CreateProjectFixture(int jobCount, DateTime now)
    {
        var workspaceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var workspace = new Workspace
        {
            Id = workspaceId, Name = "Budget workspace", Slug = $"budget-{workspaceId:N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var user = new ApplicationUser
        {
            Id = userId, UserName = $"budget-{userId:N}@example.test", NormalizedUserName = $"BUDGET-{userId:N}@EXAMPLE.TEST",
            Email = $"budget-{userId:N}@example.test", NormalizedEmail = $"BUDGET-{userId:N}@EXAMPLE.TEST",
            DisplayName = "Budget Test", CreatedAt = now, UpdatedAt = now,
        };
        var project = new Project
        {
            Id = projectId, WorkspaceId = workspaceId, Name = "Capped project", CreatedAt = now, UpdatedAt = now,
        };
        var jobs = Enumerable.Range(0, jobCount)
            .Select(_ => new GenerationJob
            {
                Id = Guid.NewGuid(), WorkspaceId = workspaceId, ProjectId = projectId, CreatedByUserId = userId,
                JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
                InputJson = "{}", ConcurrencyToken = Guid.NewGuid(), CreatedAt = now,
            })
            .ToArray();
        return new ProjectBudgetFixture(workspace, user, project, jobs);
    }

    private static GenerationProviderAttempt CreateAttempt(
        GenerationJob job,
        int attemptNumber,
        decimal estimatedCost,
        GenerationProviderAttemptStatus status,
        DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = job.Id,
        JobConcurrencyToken = job.ConcurrencyToken,
        IdempotencyKey = $"generation:{job.Id:N}:attempt:{attemptNumber}",
        AttemptNumber = attemptNumber,
        Provider = "synthetic",
        Capability = job.JobType,
        Status = status,
        ResultClassification = status.ToString(),
        Currency = UsageCurrencies.Usd,
        StartedAt = now,
        FinalizationKey = $"generation:{job.Id:N}:finalization:{attemptNumber}",
        EstimatedProviderCostUsd = estimatedCost,
        EstimatedProviderCostKnown = true,
    };

    private static GenerationCostEstimate Estimate(decimal amount, DateTime now) =>
        new(true, amount, UsageCurrencies.Usd, "test", now, "synthetic", []);

    private static GenerationBudgetService CreateService(
        TaslimDbContext db,
        decimal projectCap,
        decimal? workspaceCap = null) => new(
        db,
        Options.Create(new GenerationBudgetOptions
        {
            Enabled = true,
            ProjectEstimatedCostCeilingUsd = projectCap,
            WorkspaceInternalSafetyCeilingUsd = workspaceCap,
        }),
        NullLogger<GenerationBudgetService>.Instance);

    private static TaslimDbContext CreateDb(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        var db = new TaslimDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private sealed record ProjectBudgetFixture(
        Workspace Workspace,
        ApplicationUser User,
        Project Project,
        GenerationJob[] Jobs);
}
