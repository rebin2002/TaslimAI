using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Music;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MusicOwnerAccountingAuditPostgresTests
{
    [DisposablePostgresFact]
    public async Task Postgres_audit_separates_recorded_costs_unresolved_estimates_and_internal_net_charges()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"music_owner_audit_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false };
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped.ConnectionString).Options;
            await using var db = new TaslimDbContext(options);
            await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());

            var user = new ApplicationUser { Id = Guid.NewGuid(), DisplayName = "Synthetic audit fixture" };
            var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic audit workspace", Slug = $"music-audit-{Guid.NewGuid():N}" };
            db.AddRange(user, workspace);
            var jobs = Enumerable.Range(0, 8).Select(_ => new GenerationJob
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                CreatedByUserId = user.Id,
                JobType = GenerationJobTypes.MusicGenerate,
                Status = GenerationJobStatus.Failed,
                Title = "Synthetic accounting fixture only",
                InputJson = "{}",
                ConcurrencyToken = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
            }).ToArray();
            db.GenerationJobs.AddRange(jobs);

            var now = DateTime.UtcNow;
            var attempts = new[]
            {
                Attempt(jobs[0], 1, GenerationProviderAttemptStatus.Failed, actual: 0.037m, actualKnown: true),
                Attempt(jobs[1], 1, GenerationProviderAttemptStatus.SpendPending, estimate: 0.012m, estimateKnown: true),
                Attempt(jobs[2], 1, GenerationProviderAttemptStatus.Cancelled),
                Attempt(jobs[3], 1, GenerationProviderAttemptStatus.Rejected, estimate: 0.500m, estimateKnown: true),
                Attempt(jobs[4], 1, GenerationProviderAttemptStatus.Succeeded, actual: 2.5m, actualKnown: true, currency: "EUR"),
                Attempt(jobs[5], 1, GenerationProviderAttemptStatus.NotDispatched, estimate: 0.777m, estimateKnown: true),
                Attempt(jobs[6], 1, GenerationProviderAttemptStatus.Failed, actual: 0m, actualKnown: true),
                Attempt(jobs[7], 1, GenerationProviderAttemptStatus.Failed, actual: 0.019m, actualKnown: true),
            };
            attempts[0].SafeMetadataJson = $"{{\"manualProviderCostSettlements\":{{\"{attempts[0].Id:D}\":{{\"evidenceReference\":\"synthetic-test-receipt:postgres-fixture\"}}}}}}";
            attempts[0].StartedAt = now.AddMinutes(-5);
            attempts[1].SafeMetadataJson = "{\"musicSubmissionSafety\":{\"state\":\"provider_declared_no_charge\"}}";
            SetVerifiedReceipt(attempts[6], ProviderSpendReceiptKind.ExplicitNoSpend, 0m, now, "synthetic-no-spend-receipt");
            SetVerifiedReceipt(attempts[7], ProviderSpendReceiptKind.FinalCost, 0.019m, now, "synthetic-final-cost-receipt");
            db.GenerationProviderAttempts.AddRange(attempts);

            db.UsageTransactions.AddRange(
                new UsageTransaction
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = workspace.Id,
                    UserId = user.Id,
                    GenerationJobId = jobs[0].Id,
                    RequestId = $"synthetic-test-usage:{Guid.NewGuid():N}",
                    Feature = UsageFeature.Music,
                    Provider = "synthetic-fixture",
                    Model = "synthetic-fixture",
                    Status = UsageTransactionStatus.Failed,
                    ChargedAmount = 10m,
                    ReversedAmount = 2m,
                    IsBillable = true,
                    Currency = UsageCurrencies.Usd,
                    CreatedAt = now,
                },
                new UsageTransaction
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = workspace.Id,
                    UserId = user.Id,
                    GenerationJobId = null,
                    RequestId = $"synthetic-test-orphan:{Guid.NewGuid():N}",
                    Feature = UsageFeature.Music,
                    Provider = "synthetic-fixture",
                    Model = "synthetic-fixture",
                    Status = UsageTransactionStatus.Failed,
                    Currency = UsageCurrencies.Usd,
                    CreatedAt = now,
                });
            await db.SaveChangesAsync();

            var unavailableEvidence = new UnavailableMusicOwnerMarginEvidenceSource();
            var marginService = new MusicOwnerMarginService(db, unavailableEvidence);
            var audit = new MusicOwnerAccountingAuditService(
                db,
                marginService,
                unavailableEvidence,
                Options.Create(new MusicGenerationOptions { Enabled = false, ProviderKey = "mubert" }),
                Options.Create(new BillingOptions { CustomerChargingEnabled = false }));

            var report = await audit.GetAsync(1, 100);
            var summary = report.Summary;
            Assert.Equal(8, summary.ProviderAttemptCount);
            Assert.Equal(2, summary.RecordedKnownProviderCostAttemptCount);
            Assert.Equal(0.019m, summary.RecordedKnownProviderCostUsd);
            Assert.Equal(5, summary.UnresolvedReservationCount);
            Assert.Equal(0.512m, summary.UnresolvedReservationEstimateUsd);
            Assert.Equal(3, summary.UnresolvedReservationWithoutUsdEstimateCount);
            Assert.Equal(1, summary.NonUsdProviderAttemptCount);
            Assert.Equal(0.531m, summary.RecordedAndEstimatedProviderExposureUsd);
            Assert.False(summary.CumulativeMaximumProviderCostProven);
            Assert.Null(summary.CumulativeMaximumProviderCostUsd);
            Assert.False(summary.VerifiedProviderInvoiceEvidenceAvailable);
            Assert.Null(summary.VerifiedProviderInvoiceCostUsd);
            Assert.Equal(1, summary.AttributableUsageTransactionCount);
            Assert.Equal(10m, summary.GrossAttributableCustomerChargesUsd);
            Assert.Equal(2m, summary.ReversedAttributableCustomerChargesUsd);
            Assert.Equal(8m, summary.NetAttributableCustomerChargesUsd);
            Assert.Equal(1, summary.UnattributedMusicLedgerTransactionCount);
            Assert.False(summary.MerchantNetRevenueAfterFeesProven);
            Assert.Null(summary.MerchantNetRevenueAfterFeesUsd);
            Assert.False(summary.MusicGenerationEnabled);
            Assert.False(summary.CustomerChargingEnabled);
            Assert.False(summary.ProviderCredentialsConfigured);
            Assert.False(summary.MarginEvidenceSourceConfigured);

            var manual = Assert.Single(report.Attempts.Items, item => item.CostEvidenceStatus == "manual_entry_unverified");
            Assert.Equal("synthetic-test-receipt:postgres-fixture", manual.EvidenceReference);
            Assert.False(manual.ProviderInvoiceEvidenceVerified);
            Assert.True(manual.IsUnresolvedReservation);
            Assert.True(manual.HasUnknownUsdExposure);
            var providerClaim = Assert.Single(report.UnresolvedReservations.Items, item => item.CostEvidenceStatus == "provider_declared_no_charge_unverified");
            Assert.Equal(0.012m, providerClaim.UnresolvedReservationEstimateUsd);
            Assert.True(providerClaim.IsUnresolvedReservation);
            Assert.False(providerClaim.HasUnknownUsdExposure);
            var rejected = Assert.Single(report.UnresolvedReservations.Items, item => item.Status == nameof(GenerationProviderAttemptStatus.Rejected));
            Assert.Equal("estimate_only", rejected.CostEvidenceStatus);
            Assert.Equal(0.500m, rejected.UnresolvedReservationEstimateUsd);
            Assert.True(rejected.IsUnresolvedReservation);
            var notDispatched = Assert.Single(report.Attempts.Items, item => item.Status == nameof(GenerationProviderAttemptStatus.NotDispatched));
            Assert.Equal("not_dispatched", notDispatched.CostEvidenceStatus);
            Assert.False(notDispatched.IsUnresolvedReservation);
            Assert.False(notDispatched.HasUnknownUsdExposure);
            var noSpend = Assert.Single(report.Attempts.Items, item => item.CostEvidenceStatus == "verified_no_spend");
            Assert.True(noSpend.RecordedActualProviderCostKnown);
            Assert.Equal(0m, noSpend.RecordedActualProviderCost);
            Assert.False(noSpend.IsUnresolvedReservation);
            var finalCost = Assert.Single(report.Attempts.Items, item => item.CostEvidenceStatus == "authenticated_final_cost");
            Assert.Equal(0.019m, finalCost.RecordedActualProviderCost);
            Assert.False(finalCost.IsUnresolvedReservation);
            Assert.Contains(report.UnresolvedReservations.Items, item => item.HasUnknownUsdExposure);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static void SetVerifiedReceipt(
        GenerationProviderAttempt attempt,
        ProviderSpendReceiptKind kind,
        decimal amountUsd,
        DateTime verifiedAt,
        string receiptId)
    {
        attempt.ProviderAccountKey = "synthetic-provider-account";
        attempt.ProviderSpendReceiptVerified = true;
        attempt.ProviderSpendReceiptId = receiptId;
        attempt.ProviderSpendReceiptDigest = new string('a', 64);
        attempt.ProviderSpendReceiptKind = kind.ToString();
        attempt.ProviderSpendReceiptCurrency = UsageCurrencies.Usd;
        attempt.ProviderSpendReceiptSource = ProviderSpendReceiptSource.AuthenticatedProviderResponse.ToString();
        attempt.ProviderSpendReceiptVerifiedAt = verifiedAt;
        attempt.ActualProviderCostUsd = amountUsd;
        attempt.ActualProviderCostKnown = true;
    }

    private static GenerationProviderAttempt Attempt(
        GenerationJob job,
        int attemptNumber,
        GenerationProviderAttemptStatus status,
        decimal? actual = null,
        bool actualKnown = false,
        decimal? estimate = null,
        bool estimateKnown = false,
        string currency = UsageCurrencies.Usd,
        string? safeMetadata = null) => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = job.Id,
        JobConcurrencyToken = job.ConcurrencyToken,
        IdempotencyKey = $"synthetic-test-attempt:{Guid.NewGuid():N}",
        Capability = GenerationJobTypes.MusicGenerate,
        AttemptNumber = attemptNumber,
        Provider = "synthetic-fixture",
        Model = "synthetic-fixture",
        Status = status,
        ResultClassification = status.ToString(),
        EstimatedProviderCostUsd = estimate,
        EstimatedProviderCostKnown = estimateKnown,
        ActualProviderCostUsd = actual,
        ActualProviderCostKnown = actualKnown,
        Currency = currency,
        SafeMetadataJson = safeMetadata,
        FinalizationKey = $"synthetic-test-finalization:{Guid.NewGuid():N}",
        StartedAt = DateTime.UtcNow,
        CompletedAt = status == GenerationProviderAttemptStatus.Started ? null : DateTime.UtcNow,
    };
}
