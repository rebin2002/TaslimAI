using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// A cancelled Document usage row has its customer charge cleared, while a verified provider
/// receipt remains on the generation-attempt row. Workspace daily/monthly spend must retain that
/// provider cost without rewriting the customer ledger or counting a receipt twice.
/// </summary>
public sealed class CancelledDocumentSpendLimitTests : IAsyncLifetime
{
    private const decimal OriginalEstimate = 0.12m;
    private const decimal RefundCharge = 0.42m;
    private readonly string schema = $"document_spend_{Guid.NewGuid():N}";
    private DbContextOptions<TaslimDbContext> options = null!;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        await using (var admin = new NpgsqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin);
            await create.ExecuteNonQueryAsync();
        }

        var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false };
        options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped.ConnectionString).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
    }

    public async Task DisposeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        if (string.IsNullOrWhiteSpace(connectionString)) return;
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
        await drop.ExecuteNonQueryAsync();
    }

    [DisposablePostgresFact]
    public async Task Cancelled_document_receipts_count_once_for_daily_and_monthly_limits_without_changing_quotes_or_refunds()
    {
        var now = new DateTime(DateTime.UtcNow.Ticks / 10 * 10, DateTimeKind.Utc);
        // Anchor the canonical reservation at this UTC day's inclusive start. Subtracting a short
        // offset from UtcNow can cross midnight and turn the intended daily-window row into yesterday's.
        var reservedAt = now.Date;
        await using (var seed = new TaslimDbContext(options))
        {
            var (user, workspace) = AddOwner(seed);
            var cancelled = AddDocumentReservation(seed, user, workspace, reservedAt,
                UsageTransactionStatus.Cancelled, OriginalEstimate, "{\"quote\":\"document-original\"}");
            // A historical alias for the same generation job must not multiply the provider attempts.
            seed.UsageTransactions.Add(new UsageTransaction
            {
                Id = Guid.NewGuid(), WorkspaceId = workspace, UserId = user,
                GenerationJobId = cancelled.Job.Id, RequestId = $"historical:{cancelled.Job.Id:N}",
                Feature = UsageFeature.Document, Provider = "synthetic", Model = "model",
                Status = UsageTransactionStatus.Cancelled, CreatedAt = reservedAt,
            });
            AddAttempt(seed, cancelled.Job, 1, 0.30m, true, UsageCurrencies.Usd, GenerationProviderAttemptStatus.Cancelled,
                startedAt: reservedAt, completedAt: now, verifiedReceipt: true);
            AddAttempt(seed, cancelled.Job, 2, 0.10m, true, UsageCurrencies.Usd, GenerationProviderAttemptStatus.Cancelled,
                startedAt: reservedAt, completedAt: now, verifiedReceipt: true);
            // Only a confirmed, nonnegative USD receipt can replace its estimate; malformed,
            // unknown, and non-USD adapter values leave the conservative estimate held.
            AddAttempt(seed, cancelled.Job, 3, 5m, false, UsageCurrencies.Usd, GenerationProviderAttemptStatus.Cancelled, reservedAt, now, estimatedUsd: 0.02m);
            AddAttempt(seed, cancelled.Job, 4, null, true, UsageCurrencies.Usd, GenerationProviderAttemptStatus.Cancelled, reservedAt, now, estimatedUsd: 0.02m);
            AddAttempt(seed, cancelled.Job, 5, 9m, true, "EUR", GenerationProviderAttemptStatus.Cancelled, reservedAt, now, estimatedUsd: 0.02m);
            AddAttempt(seed, cancelled.Job, 6, -3m, true, UsageCurrencies.Usd, GenerationProviderAttemptStatus.Cancelled, reservedAt, now, estimatedUsd: 0.02m);

            // A customer refund remains a separate ledger fact. The completed attempt is already
            // represented by the Refunded usage row and must not be counted again from its attempt.
            var refunded = AddDocumentReservation(seed, user, workspace, reservedAt,
                UsageTransactionStatus.Refunded, 0.22m, "{\"quote\":\"refunded-original\"}",
                providerCostUsd: 0.15m, providerCostKnown: true);
            refunded.Reservation.ChargedAmount = RefundCharge;
            refunded.Reservation.ReversedAmount = RefundCharge;
            refunded.Reservation.IsBillable = true;
            refunded.Reservation.BillableAt = reservedAt;
            refunded.Reservation.CompletedAt = reservedAt;
            refunded.Reservation.ActualRecordedAt = reservedAt;
            refunded.Reservation.RefundedAt = now;
            AddAttempt(seed, refunded.Job, 1, 0.15m, true, UsageCurrencies.Usd, GenerationProviderAttemptStatus.Succeeded,
                reservedAt, now);
            seed.UsageTransactionAdjustments.Add(new UsageTransactionAdjustment
            {
                Id = Guid.NewGuid(), WorkspaceId = workspace, UsageTransactionId = refunded.Reservation.Id,
                Type = UsageTransactionAdjustmentType.Refund, AmountUsd = RefundCharge, Currency = UsageCurrencies.Usd,
                IdempotencyKey = $"usage:{refunded.Reservation.Id:N}:refund", Reason = "Synthetic customer refund",
                CreatedAt = now,
            });
            await seed.SaveChangesAsync();

            // Valid cancelled receipts ($0.30 + $0.10), held estimates ($0.02 x 4), and an
            // already-refunded provider cost ($0.15) reach exactly $0.63. Equality is admitted.
            foreach (var (settings, rejection) in new[]
            {
                (new UsageControlOptions { GuardrailsEnabled = true, DailyWorkspaceProviderCostCeilingUsd = 0.63m }, "DAILY_COST_CEILING_EXCEEDED"),
                (new UsageControlOptions { GuardrailsEnabled = true, MonthlyWorkspaceProviderCostCeilingUsd = 0.63m }, "MONTHLY_COST_CEILING_EXCEEDED"),
            })
            {
                var control = Control(seed, settings);
                Assert.True((await control.CheckPreflightAsync(workspace, UsageFeature.Document, 0m)).Allowed);
                Assert.Equal(rejection, (await control.CheckPreflightAsync(workspace, UsageFeature.Document, 0.00000001m)).RejectionCode);
            }

            var cancelledRow = await seed.UsageTransactions.AsNoTracking().SingleAsync(row => row.Id == cancelled.Reservation.Id);
            Assert.Equal(UsageTransactionStatus.Cancelled, cancelledRow.Status);
            Assert.Equal(OriginalEstimate, cancelledRow.EstimatedProviderCostUsd);
            Assert.Equal("{\"quote\":\"document-original\"}", cancelledRow.CostEstimateJson);
            Assert.Equal(0m, cancelledRow.ProviderCostUsd);
            Assert.False(cancelledRow.ProviderCostKnown);
            Assert.Equal(0m, cancelledRow.ChargedAmount);
            Assert.Equal(0m, cancelledRow.ReversedAmount);

            var refundedRow = await seed.UsageTransactions.AsNoTracking().SingleAsync(row => row.Id == refunded.Reservation.Id);
            Assert.Equal(UsageTransactionStatus.Refunded, refundedRow.Status);
            Assert.Equal(0.22m, refundedRow.EstimatedProviderCostUsd);
            Assert.Equal("{\"quote\":\"refunded-original\"}", refundedRow.CostEstimateJson);
            Assert.Equal(0.15m, refundedRow.ProviderCostUsd);
            Assert.True(refundedRow.ProviderCostKnown);
            Assert.Equal(RefundCharge, refundedRow.ChargedAmount);
            Assert.Equal(RefundCharge, refundedRow.ReversedAmount);
            Assert.Equal(now, refundedRow.RefundedAt);
            var adjustment = await seed.UsageTransactionAdjustments.AsNoTracking().SingleAsync(row => row.UsageTransactionId == refunded.Reservation.Id);
            Assert.Equal(UsageTransactionAdjustmentType.Refund, adjustment.Type);
            Assert.Equal(RefundCharge, adjustment.AmountUsd);
        }
    }

    [DisposablePostgresFact]
    public async Task Cost_window_uses_the_original_reservation_timestamp_and_unknown_cancelled_cost_stays_non_billable()
    {
        await using var seed = new TaslimDbContext(options);
        var now = DateTime.UtcNow;
        var (user, workspace) = AddOwner(seed);

        var oldReservationAt = now.AddMonths(-2);
        var old = AddDocumentReservation(seed, user, workspace, oldReservationAt,
            UsageTransactionStatus.Cancelled, OriginalEstimate, "{\"quote\":\"old-document-quote\"}");
        // The receipt was delivered in the current date/month, but the spend remains attributed to
        // the original reservation period and must not slide into either current workspace window.
            AddAttempt(seed, old.Job, 1, 0.80m, true, UsageCurrencies.Usd,
                GenerationProviderAttemptStatus.Cancelled, oldReservationAt, now, verifiedReceipt: true);

        var currentUnknown = AddDocumentReservation(seed, user, workspace, now.AddMinutes(-1),
            UsageTransactionStatus.Cancelled, 0.05m, "{\"quote\":\"unknown-document\"}");
            AddAttempt(seed, currentUnknown.Job, 1, 0.95m, false, UsageCurrencies.Usd,
                GenerationProviderAttemptStatus.Cancelled, now.AddMinutes(-1), now, estimatedUsd: 0.05m);
        await seed.SaveChangesAsync();

        var daily = Control(seed, new UsageControlOptions
        {
            GuardrailsEnabled = true,
            DailyWorkspaceProviderCostCeilingUsd = 0.10m,
        });
        var monthly = Control(seed, new UsageControlOptions
        {
            GuardrailsEnabled = true,
            MonthlyWorkspaceProviderCostCeilingUsd = 0.10m,
        });
        Assert.True((await daily.CheckPreflightAsync(workspace, UsageFeature.Document, 0m)).Allowed);
        Assert.True((await monthly.CheckPreflightAsync(workspace, UsageFeature.Document, 0m)).Allowed);
        Assert.Equal(0.05m, (await seed.UsageTransactions.AsNoTracking().SingleAsync(row => row.Id == currentUnknown.Reservation.Id)).EstimatedProviderCostUsd);
    }

    private static (Guid User, Guid Workspace) AddOwner(TaslimDbContext db)
    {
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser
        {
            Id = userId, UserName = $"document-cost-{userId:N}@example.com",
            NormalizedUserName = $"DOCUMENT-COST-{userId:N}@EXAMPLE.COM",
            Email = $"document-cost-{userId:N}@example.com", NormalizedEmail = $"DOCUMENT-COST-{userId:N}@EXAMPLE.COM",
            DisplayName = "Synthetic document-cost owner", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId, Name = "Synthetic document-cost workspace", Slug = $"document-cost-{workspaceId:N}",
            Type = WorkspaceType.Personal, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        return (userId, workspaceId);
    }

    private static (GenerationJob Job, UsageTransaction Reservation) AddDocumentReservation(
        TaslimDbContext db, Guid user, Guid workspace, DateTime reservedAt, UsageTransactionStatus status,
        decimal? estimate, string? quote, decimal providerCostUsd = 0m, bool providerCostKnown = false)
    {
        var jobId = Guid.NewGuid();
        var token = Guid.NewGuid();
        var job = new GenerationJob
        {
            Id = jobId, WorkspaceId = workspace, CreatedByUserId = user,
            JobType = GenerationJobTypes.DocumentGenerate,
            Status = status == UsageTransactionStatus.Cancelled ? GenerationJobStatus.Cancelled : GenerationJobStatus.Succeeded,
            InputJson = "{}", ConcurrencyToken = token, CreatedAt = reservedAt,
        };
        var reservation = new UsageTransaction
        {
            Id = Guid.NewGuid(), WorkspaceId = workspace, UserId = user, GenerationJobId = jobId,
            RequestId = $"generation:{jobId:N}", Feature = UsageFeature.Document,
            Provider = "synthetic", Model = "synthetic-model", Status = status,
            EstimatedProviderCostUsd = estimate, CostEstimateJson = quote,
            ProviderCostUsd = providerCostUsd, ProviderCostKnown = providerCostKnown,
            ChargedAmount = 0m, ReversedAmount = 0m, IsBillable = false,
            Currency = UsageCurrencies.Usd, CreatedAt = reservedAt, ReservedAt = reservedAt,
        };
        db.GenerationJobs.Add(job);
        db.UsageTransactions.Add(reservation);
        return (job, reservation);
    }

    private static void AddAttempt(TaslimDbContext db, GenerationJob job, int number, decimal? actual,
        bool known, string currency, GenerationProviderAttemptStatus status, DateTime startedAt, DateTime completedAt,
        decimal? estimatedUsd = null, bool verifiedReceipt = false)
    {
        var key = $"synthetic-document:{job.Id:N}:{number}";
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = job.Id, JobConcurrencyToken = job.ConcurrencyToken,
            IdempotencyKey = key, FinalizationKey = key, Capability = GenerationJobTypes.DocumentGenerate,
            AttemptNumber = number, Provider = "synthetic", Model = "synthetic-model", Status = status,
            ResultClassification = status.ToString(), ActualProviderCostUsd = actual, ActualProviderCostKnown = known,
            EstimatedProviderCostUsd = estimatedUsd, EstimatedProviderCostKnown = estimatedUsd.HasValue,
            Currency = currency, StartedAt = startedAt, CompletedAt = completedAt,
        };
        if (verifiedReceipt)
        {
            attempt.ProviderAccountKey = $"synthetic-account:{job.WorkspaceId:N}";
            attempt.ProviderSpendReceiptVerified = true;
            attempt.ProviderSpendReceiptId = key;
            attempt.ProviderSpendReceiptDigest = new string('A', 64);
            attempt.ProviderSpendReceiptKind = actual == 0m
                ? ProviderSpendReceiptKind.ExplicitNoSpend.ToString()
                : ProviderSpendReceiptKind.FinalCost.ToString();
            attempt.ProviderSpendReceiptCurrency = currency;
            attempt.ProviderSpendReceiptSource = ProviderSpendReceiptSource.AuthenticatedProviderResponse.ToString();
            attempt.ProviderSpendReceiptVerifiedAt = completedAt;
        }
        db.GenerationProviderAttempts.Add(attempt);
    }

    private static UsageCostControl Control(TaslimDbContext db, UsageControlOptions settings) => new(
        db, Options.Create(settings), NullLogger<UsageCostControl>.Instance);
}
