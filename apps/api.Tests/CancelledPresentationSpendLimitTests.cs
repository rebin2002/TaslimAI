using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class CancelledPresentationSpendLimitTests
{
    [Fact]
    public async Task Daily_and_monthly_workspace_caps_count_verified_receipts_or_held_estimates_once_across_features()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await CheckWorkspaceWindowsAsync(db);
    }

    private static async Task CheckWorkspaceWindowsAsync(TaslimDbContext db)
    {
        var user = AddUser(db);
        var workspace = AddWorkspace(db);
        var otherWorkspace = AddWorkspace(db);
        var today = DateTime.UtcNow.Date;
        var previousDay = today.AddDays(-1);

        var job = AddJob(db, user, workspace, today, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled);
        // Even a second historical reservation that points at this job cannot multiply an attempt.
        db.UsageTransactions.Add(new UsageTransaction
        {
            Id = Guid.NewGuid(), WorkspaceId = workspace, UserId = user, GenerationJobId = job.Id, CreatedAt = today,
            RequestId = $"historical:{job.Id:N}", Status = UsageTransactionStatus.Cancelled,
        });
        AddAttempt(db, job, 1, 0.90m, 0.30000001m, verifiedReceipt: true);
        AddAttempt(db, job, 2, 0.90m, 0.02m);
        AddAttempt(db, job, 3, 0.90m, null);
        AddAttempt(db, job, 4, 0.90m, 9m, costKnown: false);
        AddAttempt(db, job, 5, 0.90m, 10m, currency: "EUR");
        AddAttempt(db, AddJob(db, user, workspace, previousDay, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled), 1, 0.1m, 0.1m);
        AddAttempt(db, AddJob(db, user, workspace, today.AddMonths(-2), GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled), 1, null, 5m);
        AddAttempt(db, AddJob(db, user, otherWorkspace, today, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled), 1, null, 25m);
        AddAttempt(db, AddJob(db, user, workspace, today, GenerationJobTypes.DocumentGenerate, UsageTransactionStatus.Cancelled), 1, 0.40m, 12m);
        AddAttempt(db, AddJob(db, user, workspace, today, GenerationJobTypes.SocialGenerate, UsageTransactionStatus.Cancelled), 1, 0.50m, 12m);
        // This completed job already has its cost on the normal ledger. A cancelled attempt from
        // the same job does not add that expense again.
        var completedJob = AddJob(db, user, workspace, today, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Completed, 0.04m);
        AddAttempt(db, completedJob, 1, null, 0.04m);
        // Two aliases land today although their jobs have a different canonical window/status.
        var oldJob = AddJob(db, user, workspace, today.AddMonths(-2), GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled);
        AddAttempt(db, oldJob, 1, null, 17m);
        // Feature participates in the unique ledger key, so this identical request ID is legal.
        db.UsageTransactions.Add(new UsageTransaction
        {
            Id = Guid.NewGuid(), WorkspaceId = workspace, UserId = user, GenerationJobId = oldJob.Id, CreatedAt = today,
            RequestId = $"generation:{oldJob.Id:N}", Feature = UsageFeature.Generation, Status = UsageTransactionStatus.Cancelled,
        });
        foreach (var source in new[] { oldJob, completedJob })
            db.UsageTransactions.Add(new UsageTransaction
            {
                Id = Guid.NewGuid(), WorkspaceId = workspace, UserId = user, GenerationJobId = source.Id, CreatedAt = today,
                RequestId = $"historical:{source.Id:N}", Status = UsageTransactionStatus.Cancelled,
            });
        await db.SaveChangesAsync();

        // One authenticated receipt replaces its estimate; all adapter-only actuals remain held
        // at their estimates, including Document and Social attempts.
        const decimal daily = 4.84000001m;
        var monthly = daily + (previousDay.Month == today.Month ? 0.1m : 0m);
        foreach (var (settings, rejection) in new[]
        {
            (new UsageControlOptions { GuardrailsEnabled = true, DailyWorkspaceProviderCostCeilingUsd = daily }, "DAILY_COST_CEILING_EXCEEDED"),
            (new UsageControlOptions { GuardrailsEnabled = true, MonthlyWorkspaceProviderCostCeilingUsd = monthly }, "MONTHLY_COST_CEILING_EXCEEDED"),
        })
        {
            var control = new UsageCostControl(db, Options.Create(settings), NullLogger<UsageCostControl>.Instance);
            var atLimit = await control.CheckPreflightAsync(workspace, UsageFeature.Presentation, 0m);
            Assert.True(atLimit.Allowed, $"{atLimit.RejectionCode}; estimate={atLimit.EstimatedProviderCostUsd}; message={atLimit.RejectionMessage}");
            Assert.Equal(rejection, (await control.CheckPreflightAsync(workspace, UsageFeature.Presentation, 0.00000001m)).RejectionCode);
        }
        var reservations = await db.UsageTransactions.Where(row => row.GenerationJobId == job.Id).ToListAsync();
        Assert.Equal(2, reservations.Count);
        Assert.All(reservations, reservation =>
        {
            Assert.False(reservation.IsBillable);
            Assert.Equal(0m, reservation.ChargedAmount);
            Assert.Equal(0m, reservation.ProviderCostUsd);
        });
    }

    [Fact]
    public async Task Daily_and_monthly_workspace_caps_keep_unverified_presentation_estimates_when_adapter_reports_different_costs()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await CheckUnverifiedPresentationWindowsAsync(db);
    }

    private static async Task CheckUnverifiedPresentationWindowsAsync(TaslimDbContext db)
    {
        var user = AddUser(db);
        var workspace = AddWorkspace(db);
        var otherWorkspace = AddWorkspace(db);
        var today = DateTime.UtcNow.Date;
        var previousDay = today.AddDays(-1);

        var job = AddJob(db, user, workspace, today, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled);
        // Even a second historical reservation that points at this job cannot multiply an attempt.
        db.UsageTransactions.Add(new UsageTransaction
        {
            Id = Guid.NewGuid(), WorkspaceId = workspace, UserId = user, GenerationJobId = job.Id, CreatedAt = today,
            RequestId = $"historical:{job.Id:N}", Status = UsageTransactionStatus.Cancelled,
        });
        AddAttempt(db, job, 1, 0.90m, 0.30000001m);
        AddAttempt(db, job, 2, 0.90m, 0.02m);
        AddAttempt(db, job, 3, 0.90m, null);
        AddAttempt(db, job, 4, 0.90m, 9m, costKnown: false);
        AddAttempt(db, job, 5, 0.90m, 10m, currency: "EUR");
        AddAttempt(db, AddJob(db, user, workspace, previousDay, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled), 1, 0.1m, 0.1m);
        AddAttempt(db, AddJob(db, user, workspace, today.AddMonths(-2), GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled), 1, null, 5m);
        AddAttempt(db, AddJob(db, user, otherWorkspace, today, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled), 1, null, 25m);
        AddAttempt(db, AddJob(db, user, otherWorkspace, today, GenerationJobTypes.DocumentGenerate, UsageTransactionStatus.Cancelled), 1, null, 12m);
        // This completed job already has its cost on the normal ledger. A cancelled attempt from
        // the same job does not add that expense again.
        var completedJob = AddJob(db, user, workspace, today, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Completed, 0.04m);
        AddAttempt(db, completedJob, 1, null, 0.04m);
        // Two aliases land today although their jobs have a different canonical window/status.
        var oldJob = AddJob(db, user, workspace, today.AddMonths(-2), GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled);
        AddAttempt(db, oldJob, 1, null, 17m);
        // Cancellation/reconciliation may update the canonical ledger timestamp; daily and
        // monthly spend must remain attributed to the original provider-attempt time.
        db.UsageTransactions.Local.Single(row => row.GenerationJobId == oldJob.Id && row.Feature == UsageFeature.Presentation).CreatedAt = today;
        // Feature participates in the unique ledger key, so this identical request ID is legal.
        db.UsageTransactions.Add(new UsageTransaction
        {
            Id = Guid.NewGuid(), WorkspaceId = workspace, UserId = user, GenerationJobId = oldJob.Id, CreatedAt = today,
            RequestId = $"generation:{oldJob.Id:N}", Feature = UsageFeature.Generation, Status = UsageTransactionStatus.Cancelled,
        });
        foreach (var source in new[] { oldJob, completedJob })
            db.UsageTransactions.Add(new UsageTransaction
            {
                Id = Guid.NewGuid(), WorkspaceId = workspace, UserId = user, GenerationJobId = source.Id, CreatedAt = today,
                RequestId = $"historical:{source.Id:N}", Status = UsageTransactionStatus.Cancelled,
            });
        await db.SaveChangesAsync();

        const decimal daily = 4.54m;
        var monthly = daily + (previousDay.Month == today.Month ? 0.1m : 0m);
        foreach (var (settings, rejection) in new[]
        {
            (new UsageControlOptions { GuardrailsEnabled = true, DailyWorkspaceProviderCostCeilingUsd = daily }, "DAILY_COST_CEILING_EXCEEDED"),
            (new UsageControlOptions { GuardrailsEnabled = true, MonthlyWorkspaceProviderCostCeilingUsd = monthly }, "MONTHLY_COST_CEILING_EXCEEDED"),
        })
        {
            var control = new UsageCostControl(db, Options.Create(settings), NullLogger<UsageCostControl>.Instance);
            Assert.True((await control.CheckPreflightAsync(workspace, UsageFeature.Presentation, 0m)).Allowed);
            Assert.Equal(rejection, (await control.CheckPreflightAsync(workspace, UsageFeature.Presentation, 0.00000001m)).RejectionCode);
        }
        var reservations = await db.UsageTransactions.Where(row => row.GenerationJobId == job.Id).ToListAsync();
        Assert.Equal(2, reservations.Count);
        Assert.All(reservations, reservation =>
        {
            Assert.False(reservation.IsBillable);
            Assert.Equal(0m, reservation.ChargedAmount);
            Assert.Equal(0m, reservation.ProviderCostUsd);
        });
    }

    [Fact]
    public async Task All_time_workspace_and_cross_workspace_user_caps_use_verified_receipts_or_held_estimates_once()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await CheckUserAndWorkspaceCapsAsync(db);
    }

    private static async Task CheckUserAndWorkspaceCapsAsync(TaslimDbContext db)
    {
        var user = AddUser(db);
        var otherUser = AddUser(db);
        var workspace = AddWorkspace(db);
        var otherWorkspace = AddWorkspace(db);
        var past = DateTime.UtcNow.AddMonths(-3);
        var source = AddJob(db, user, workspace, past, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled);
        AddAttempt(db, source, 1, 20m, 0.40m, verifiedReceipt: true);
        AddAttempt(db, source, 2, 0.03m, null);
        // A known-zero receipt is usable and must not be mistaken for a missing receipt.
        AddAttempt(db, source, 3, 20m, 0m, verifiedReceipt: true);
        AddAttempt(db, source, 4, 0.04m, 9m, costKnown: false);
        AddAttempt(db, source, 5, 0.05m, 10m, currency: "EUR");
        AddAttempt(db, source, 6, 0.06m, -1m);
        AddAttempt(db, AddJob(db, user, otherWorkspace, past, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled), 1, 20m, 0.20m);
        AddAttempt(db, AddJob(db, otherUser, workspace, past, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled), 1, 0.10m, 0.10m);
        var social = AddJob(db, user, workspace, past, GenerationJobTypes.SocialGenerate, UsageTransactionStatus.Cancelled);
        AddAttempt(db, social, 1, 20m, 0.05m);
        AddAttempt(db, social, 2, 0.07m, null);
        var document = AddJob(db, user, otherWorkspace, past, GenerationJobTypes.DocumentGenerate, UsageTransactionStatus.Cancelled);
        AddAttempt(db, document, 1, 0.05m, 0.05m);
        AddAttempt(db, document, 2, 0.08m, null);
        await db.SaveChangesAsync();

        // Deliberately large estimates on cross-workspace presentation and Social attempts remain
        // held because their smaller adapter-reported amounts have no authenticated receipt.
        var settings = new GenerationBudgetOptions { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 20.75m, UserEstimatedCostCeilingUsd = 40.78m };
        var preflight = new GenerationCostGuardrailService(db, Options.Create(settings));
        var estimate = new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, "test", past, "test", []);
        var atLimit = await preflight.EvaluateAsync(user, workspace, null, estimate, confirmationAccepted: true);
        Assert.True(atLimit.Allowed, $"{atLimit.RejectionCode}; workspace={atLimit.WorkspaceCap}; user={atLimit.UserCap}");
        Assert.Equal(20.75m, atLimit.WorkspaceCap!.UsedUsd);
        Assert.Equal(40.78m, atLimit.UserCap!.UsedUsd);
        var over = estimate with { AmountUsd = 0.01m };
        Assert.False((await preflight.EvaluateAsync(user, workspace, null, over, confirmationAccepted: true)).Allowed);

        var cancelledReservation = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == source.Id);
        Assert.Equal(UsageTransactionStatus.Cancelled, cancelledReservation.Status);
        Assert.False(cancelledReservation.IsBillable);
        Assert.Equal(0m, cancelledReservation.ChargedAmount);
        Assert.Equal(0m, cancelledReservation.ProviderCostUsd);

        foreach (var (options, rejection, workspaceScoped) in new[]
        {
            (new GenerationBudgetOptions { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 21.00m }, "WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", true),
            (new GenerationBudgetOptions { Enabled = true, UserEstimatedCostCeilingUsd = 41.03m }, "USER_COST_CAP_EXCEEDED", false),
        })
        {
            // Give each approved scope an independent historical exposure set. A refused
            // candidate intentionally keeps its durable reservation pending; it must not
            // leak into a second, otherwise unrelated cap-setting scenario.
            var admissionUser = AddUser(db);
            var admissionWorkspace = AddWorkspace(db);
            var admissionOtherWorkspace = AddWorkspace(db);
            var capWorkspace = workspaceScoped ? admissionWorkspace : admissionOtherWorkspace;
            var capBaseline = workspaceScoped ? 20.75m : 40.78m;
            var capSource = AddJob(db, admissionUser, capWorkspace, past, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Cancelled);
            AddAttempt(db, capSource, 1, capBaseline, 0.40m);
            var recovered = AddJob(db, admissionUser, admissionWorkspace, past, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Completed);
            // The recovered attempt's prior estimate is still held even though its
            // adapter-reported actual differs and no trusted receipt settled the attempt.
            AddAttempt(db, recovered, 1, 0.25m, 9m);
            await db.SaveChangesAsync();

            var budget = new GenerationBudgetService(db, Options.Create(options), NullLogger<GenerationBudgetService>.Instance);
            var acceptedCandidate = AddJob(db, admissionUser, admissionWorkspace, DateTime.UtcNow, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Pending, reservedProviderCostUsd: 0m);
            acceptedCandidate.Status = GenerationJobStatus.Running;
            acceptedCandidate.StartedAt = DateTime.UtcNow;
            acceptedCandidate.ClaimExpiresAt = DateTime.UtcNow.AddMinutes(2);
            await db.SaveChangesAsync();
            var accepted = await budget.BeginAttemptAsync(acceptedCandidate, "synthetic", "model", estimate);
            Assert.Equal(GenerationProviderAttemptStatus.Started, accepted.Status);

            var refusedCandidate = AddJob(db, admissionUser, admissionWorkspace, DateTime.UtcNow, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Pending, reservedProviderCostUsd: 0.01m);
            refusedCandidate.Status = GenerationJobStatus.Running;
            refusedCandidate.StartedAt = DateTime.UtcNow;
            refusedCandidate.ClaimExpiresAt = DateTime.UtcNow.AddMinutes(2);
            await db.SaveChangesAsync();
            var refused = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => budget.BeginAttemptAsync(refusedCandidate, "synthetic", "model", over));
            Assert.Equal(rejection, refused.Code);

            // BeginAttemptAsync is called directly here, unlike a worker that also
            // terminalizes the rejected job and releases its undispatched reservation.
            refusedCandidate.Status = GenerationJobStatus.Cancelled;
            var refusedReservation = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == refusedCandidate.Id);
            refusedReservation.Status = UsageTransactionStatus.Cancelled;
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Provider_attempt_start_refuses_a_missing_or_undersized_durable_reservation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var user = AddUser(db);
        var workspace = AddWorkspace(db);
        var now = DateTime.UtcNow;
        var missing = AddJob(db, user, workspace, now, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Pending);
        var undersized = AddJob(db, user, workspace, now, GenerationJobTypes.PresentationGenerate, UsageTransactionStatus.Pending, reservedProviderCostUsd: 0.05m);
        foreach (var job in new[] { missing, undersized })
        {
            job.Status = GenerationJobStatus.Running;
            job.EstimatedProviderCostUsd = 0.10m;
            job.EstimatedProviderCostKnown = true;
        }
        await db.SaveChangesAsync();

        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions { Enabled = true }),
            NullLogger<GenerationBudgetService>.Instance);
        var estimate = new GenerationCostEstimate(true, 0.10m, UsageCurrencies.Usd, "test", now, "synthetic", []);

        foreach (var job in new[] { missing, undersized })
        {
            var rejected = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
                budget.BeginAttemptAsync(job, "synthetic", "model", estimate));
            Assert.Equal("GENERATION_RESERVATION_REQUIRED", rejected.Code);
        }
        Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking().ToListAsync());
    }

    [DisposablePostgresFact]
    public async Task PostgreSql_admission_uses_verified_receipts_or_held_estimates_once_for_each_approved_scope()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"presentation_limits_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false }.ConnectionString;
            await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options);
            await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
            await CheckWorkspaceWindowsAsync(db);
            await CheckUnverifiedPresentationWindowsAsync(db);
            await CheckUserAndWorkspaceCapsAsync(db);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static Guid AddWorkspace(TaslimDbContext db)
    {
        var id = Guid.NewGuid();
        db.Workspaces.Add(new Workspace { Id = id, Name = "Synthetic", Slug = id.ToString("N"), Type = WorkspaceType.Personal });
        return id;
    }

    private static Guid AddUser(TaslimDbContext db)
    {
        var id = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = id, UserName = id.ToString("N"), DisplayName = "Synthetic owner" });
        return id;
    }

    private static GenerationJob AddJob(TaslimDbContext db, Guid user, Guid workspace, DateTime at, string type, UsageTransactionStatus status, decimal ledgerCost = 0m, decimal? reservedProviderCostUsd = null)
    {
        var id = Guid.NewGuid();
        var job = new GenerationJob
        {
            Id = id, WorkspaceId = workspace, CreatedByUserId = user, JobType = type, CreatedAt = at,
            ConcurrencyToken = Guid.NewGuid(),
            EstimatedProviderCostUsd = status == UsageTransactionStatus.Pending ? reservedProviderCostUsd : null,
            EstimatedProviderCostKnown = status == UsageTransactionStatus.Pending ? reservedProviderCostUsd.HasValue : null,
            Status = status == UsageTransactionStatus.Completed ? GenerationJobStatus.Succeeded
                : status == UsageTransactionStatus.Pending ? GenerationJobStatus.Queued : GenerationJobStatus.Cancelled,
        };
        db.GenerationJobs.Add(job);
        db.UsageTransactions.Add(new UsageTransaction
        {
            Id = Guid.NewGuid(), GenerationJobId = id, WorkspaceId = workspace, UserId = user, CreatedAt = at,
            RequestId = $"generation:{id:N}", Feature = type switch
            {
                GenerationJobTypes.PresentationGenerate => UsageFeature.Presentation,
                GenerationJobTypes.DocumentGenerate => UsageFeature.Document,
                GenerationJobTypes.SocialGenerate => UsageFeature.Social,
                _ => UsageFeature.Generation,
            },
            Provider = "synthetic", Model = "model",
            Status = status,
            EstimatedProviderCostUsd = status == UsageTransactionStatus.Pending ? reservedProviderCostUsd : null,
            ReservedAt = status == UsageTransactionStatus.Pending ? at : null,
            ProviderCostKnown = status == UsageTransactionStatus.Completed,
            ProviderCostUsd = ledgerCost,
        });
        return job;
    }

    private static void AddAttempt(TaslimDbContext db, GenerationJob job, int number, decimal? estimate, decimal? actual,
        bool costKnown = true, string currency = UsageCurrencies.Usd, bool verifiedReceipt = false)
    {
        var key = $"synthetic:{job.Id:N}:{number}";
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = job.Id, JobConcurrencyToken = job.ConcurrencyToken,
            AttemptNumber = number, IdempotencyKey = key, FinalizationKey = key, Status = GenerationProviderAttemptStatus.Cancelled,
            Provider = "synthetic", Model = "model",
            EstimatedProviderCostUsd = estimate, EstimatedProviderCostKnown = estimate.HasValue,
            ActualProviderCostUsd = actual, ActualProviderCostKnown = costKnown && actual.HasValue, Currency = currency,
            StartedAt = job.CreatedAt, CompletedAt = job.CreatedAt,
        };
        if (verifiedReceipt)
        {
            attempt.ProviderAccountKey = $"synthetic-account:{job.WorkspaceId:N}";
            attempt.ProviderSpendReceiptVerified = true;
            attempt.ProviderSpendReceiptId = $"cancelled-spend:{job.Id:N}:{number}";
            attempt.ProviderSpendReceiptDigest = new string('A', 64);
            attempt.ProviderSpendReceiptKind = actual == 0m
                ? ProviderSpendReceiptKind.ExplicitNoSpend.ToString()
                : ProviderSpendReceiptKind.FinalCost.ToString();
            attempt.ProviderSpendReceiptCurrency = UsageCurrencies.Usd;
            attempt.ProviderSpendReceiptSource = ProviderSpendReceiptSource.AuthenticatedProviderResponse.ToString();
            attempt.ProviderSpendReceiptVerifiedAt = job.CreatedAt;
        }
        db.GenerationProviderAttempts.Add(attempt);
    }
}
