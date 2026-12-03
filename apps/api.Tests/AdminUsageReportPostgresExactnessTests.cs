using Microsoft.EntityFrameworkCore;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Verifies the production provider executes currency totals as PostgreSQL numeric SUMs,
/// including a low-order ledger unit that binary floating point loses at a large magnitude.
/// The attribute confines execution to the disposable API CI database.
/// </summary>
public sealed class AdminUsageReportPostgresExactnessTests
{
    private static readonly DateTime WindowStart = new(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);

    [DisposablePostgresFact]
    public async Task Native_numeric_sums_preserve_low_order_units_in_summary_and_breakdowns()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"usage_report_exact_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await using var createSchema = admin.CreateCommand();
            createSchema.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await createSchema.ExecuteNonQueryAsync();
        }

        try
        {
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString)
                .Options;
            await using var db = new TaslimDbContext(options);
            Assert.Contains("Npgsql", db.Database.ProviderName, StringComparison.Ordinal);
            await db.Database.EnsureCreatedAsync();

            var workspace = new Workspace
            {
                Id = Guid.NewGuid(),
                Name = "Exactness Workspace",
                Slug = $"usage-report-exact-{Guid.NewGuid():N}",
                Type = WorkspaceType.Business,
                CreatedAt = WindowStart,
                UpdatedAt = WindowStart,
            };
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "exactness@example.com",
                NormalizedUserName = "EXACTNESS@EXAMPLE.COM",
                Email = "exactness@example.com",
                NormalizedEmail = "EXACTNESS@EXAMPLE.COM",
                DisplayName = "Exactness User",
                CreatedAt = WindowStart,
                UpdatedAt = WindowStart,
            };
            db.Workspaces.Add(workspace);
            db.Users.Add(user);
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UserId = user.Id,
                Role = WorkspaceRole.Owner,
                JoinedAt = WindowStart,
            });

            db.UsageTransactions.AddRange(
                CreateTransaction(workspace.Id, user.Id, 1_000_000_000.00000000m, 1_000_000_000.00000001m, 0.00000001m, 1_000_000_000.00000000m, 1),
                CreateTransaction(workspace.Id, user.Id, 0.00000001m, 0.00000002m, 0.00000001m, 0.00000001m, 2));
            await db.SaveChangesAsync();

            var filter = new AdminUsageFilter(WindowStart.AddDays(-1), WindowStart.AddDays(1), null, null, null, null, null, 1, 100);
            var report = await new AdminUsageService(db).GetReportAsync(filter);
            const decimal exactTotal = 1_000_000_000.00000001m;

            Assert.Equal(exactTotal, report.Summary.TotalProviderCostUsd);
            Assert.Equal(exactTotal, report.Summary.TotalCustomerChargesUsd);
            Assert.Equal(exactTotal, report.Summary.PendingEstimatedProviderCostUsd);
            Assert.Equal(exactTotal, Assert.Single(report.Breakdowns.ByFeature).ProviderCostUsd);
            Assert.Equal(exactTotal, Assert.Single(report.Breakdowns.ByFeature).CustomerChargesUsd);
            Assert.Equal(exactTotal, Assert.Single(report.Breakdowns.ByDay).ProviderCostUsd);
            Assert.Equal(exactTotal, Assert.Single(report.Breakdowns.ByDay).CustomerChargesUsd);
            Assert.Equal(exactTotal, Assert.Single(report.Breakdowns.ByWorkspace).ProviderCostUsd);
            Assert.Equal(exactTotal, Assert.Single(report.Breakdowns.ByWorkspace).CustomerChargesUsd);
            Assert.Equal(exactTotal, Assert.Single(report.Breakdowns.ByUser).ProviderCostUsd);
            Assert.Equal(exactTotal, Assert.Single(report.Breakdowns.ByUser).CustomerChargesUsd);
            var status = Assert.Single(report.Breakdowns.ByStatus);
            Assert.Equal("Pending", status.Status);
            Assert.Equal(exactTotal, status.ProviderCostUsd);
            Assert.Equal(exactTotal, status.CustomerChargesUsd);
        }
        finally
        {
            await using var admin = new NpgsqlConnection(connectionString);
            await admin.OpenAsync();
            await using var dropSchema = admin.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [DisposablePostgresFact]
    public async Task Native_numeric_over_reversal_keeps_signed_net_and_separate_credit_without_writes()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"usage_report_signed_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await using var createSchema = admin.CreateCommand();
            createSchema.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await createSchema.ExecuteNonQueryAsync();
        }

        try
        {
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString)
                .Options;
            await using var db = new TaslimDbContext(options);
            await db.Database.EnsureCreatedAsync();

            var now = DateTime.UtcNow;
            var workspace = new Workspace
            {
                Id = Guid.NewGuid(),
                Name = "Signed over-reversal workspace",
                Slug = $"usage-signed-{Guid.NewGuid():N}",
                Type = WorkspaceType.Business,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var userName = $"usage-signed-{Guid.NewGuid():N}@example.test";
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = userName,
                NormalizedUserName = userName.ToUpperInvariant(),
                Email = userName,
                NormalizedEmail = userName.ToUpperInvariant(),
                DisplayName = "Signed Over-Reversal User",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var usage = new UsageTransaction
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UserId = user.Id,
                RequestId = $"signed-over-reversal-{Guid.NewGuid():N}",
                Feature = UsageFeature.Image,
                Provider = "synthetic",
                Model = "synthetic-image",
                Status = UsageTransactionStatus.Refunded,
                ProviderCostUsd = 0.00000001m,
                ProviderCostKnown = true,
                ChargedAmount = 1.00000001m,
                ReversedAmount = 2.00000002m,
                IsBillable = true,
                Currency = UsageCurrencies.Usd,
                CostBasis = "Actual",
                PricingVersion = "synthetic-signed-v1",
                PricingSnapshotJson = "{\"unitAmount\":\"1.00000001\"}",
                CreatedAt = now,
                CompletedAt = now,
                RefundedAt = now,
            };
            var ledger = new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                Type = CreditLedgerEntryType.Grant,
                Amount = 17,
                IdempotencyKey = $"signed-report-grant-{Guid.NewGuid():N}",
                Reason = "Synthetic credit ledger control",
                CreatedAt = now,
            };
            db.Workspaces.Add(workspace);
            db.Users.Add(user);
            db.UsageTransactions.Add(usage);
            db.CreditLedgerEntries.Add(ledger);
            await db.SaveChangesAsync();

            var ledgerBefore = await db.CreditLedgerEntries.AsNoTracking()
                .Where(item => item.WorkspaceId == workspace.Id)
                .OrderBy(item => item.Id)
                .Select(item => new { item.Id, item.Type, item.Amount, item.CreditEntitlementId, item.ReversesEntryId })
                .ToArrayAsync();
            var adjustmentsBefore = await db.UsageTransactionAdjustments.CountAsync(item => item.WorkspaceId == workspace.Id);
            var filter = new AdminUsageFilter(now.AddDays(-1), now.AddDays(1), null, null, workspace.Id, null, null, 1, 20);

            var report = await new AdminUsageService(db).GetReportAsync(filter);
            var detail = Assert.Single(report.Transactions.Items);
            Assert.Equal(-1.00000001m, report.Summary.TotalCustomerChargesUsd);
            Assert.Equal(1, report.Summary.OverReversedTransactionCount);
            Assert.Equal(1.00000001m, report.Summary.ExcessReversedAmountUsd);
            Assert.Equal(-1.00000001m, Assert.Single(report.Breakdowns.ByFeature).CustomerChargesUsd);
            Assert.Equal(-1.00000001m, Assert.Single(report.Breakdowns.ByDay).CustomerChargesUsd);
            Assert.Equal(-1.00000001m, Assert.Single(report.Breakdowns.ByWorkspace).CustomerChargesUsd);
            Assert.Equal(-1.00000001m, Assert.Single(report.Breakdowns.ByUser).CustomerChargesUsd);
            Assert.Equal(-1.00000001m, Assert.Single(report.Breakdowns.ByStatus).CustomerChargesUsd);
            Assert.Equal(-1.00000001m, detail.ChargedAmount);
            Assert.Equal(1.00000001m, detail.GrossChargedAmount);
            Assert.Equal(2.00000002m, detail.ReversedAmount);
            Assert.True(detail.IsOverReversed);
            Assert.Equal(1.00000001m, detail.ExcessReversedAmount);

            var stored = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == usage.Id);
            Assert.Equal(1.00000001m, stored.ChargedAmount);
            Assert.Equal(2.00000002m, stored.ReversedAmount);
            Assert.Equal("synthetic-signed-v1", stored.PricingVersion);
            Assert.Equal("{\"unitAmount\":\"1.00000001\"}", stored.PricingSnapshotJson);
            Assert.Equal(ledgerBefore, await db.CreditLedgerEntries.AsNoTracking()
                .Where(item => item.WorkspaceId == workspace.Id)
                .OrderBy(item => item.Id)
                .Select(item => new { item.Id, item.Type, item.Amount, item.CreditEntitlementId, item.ReversesEntryId })
                .ToArrayAsync());
            Assert.Equal(adjustmentsBefore, await db.UsageTransactionAdjustments.CountAsync(item => item.WorkspaceId == workspace.Id));
        }
        finally
        {
            await using var admin = new NpgsqlConnection(connectionString);
            await admin.OpenAsync();
            await using var dropSchema = admin.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [DisposablePostgresFact]
    public async Task Unallocated_credit_debits_are_reported_for_review_without_postgres_writes()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"credit_review_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await using var createSchema = admin.CreateCommand();
            createSchema.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await createSchema.ExecuteNonQueryAsync();
        }

        try
        {
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString)
                .Options;
            await using var db = new TaslimDbContext(options);
            Assert.Contains("Npgsql", db.Database.ProviderName, StringComparison.Ordinal);
            await db.Database.EnsureCreatedAsync();

            var now = DateTime.UtcNow;
            var workspace = new Workspace
            {
                Id = Guid.NewGuid(),
                Name = "Synthetic historical review workspace",
                Slug = $"credit-review-{Guid.NewGuid():N}",
                Type = WorkspaceType.Personal,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var userName = $"credit-review-{Guid.NewGuid():N}@example.test";
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = userName,
                NormalizedUserName = userName.ToUpperInvariant(),
                Email = userName,
                NormalizedEmail = userName.ToUpperInvariant(),
                DisplayName = "Synthetic Review User",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var usage = new UsageTransaction
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UserId = user.Id,
                RequestId = "credit-review:historical-usage",
                Feature = UsageFeature.Chat,
                Provider = "synthetic",
                Model = "synthetic",
                Status = UsageTransactionStatus.Completed,
                IsBillable = true,
                CreatedAt = now.AddDays(-30),
                CompletedAt = now.AddDays(-30),
            };
            var allocatedUsage = new UsageTransaction
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UserId = user.Id,
                RequestId = "credit-review:allocated-usage",
                Feature = UsageFeature.Chat,
                Provider = "synthetic",
                Model = "synthetic",
                Status = UsageTransactionStatus.Completed,
                IsBillable = true,
                CreatedAt = now.AddDays(-29),
                CompletedAt = now.AddDays(-29),
            };
            var directUsage = new UsageTransaction
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UserId = user.Id,
                RequestId = "credit-review:direct-usage",
                Feature = UsageFeature.Chat,
                Provider = "synthetic",
                Model = "synthetic",
                Status = UsageTransactionStatus.Completed,
                IsBillable = true,
                CreatedAt = now.AddDays(-28),
                CompletedAt = now.AddDays(-28),
            };
            var entitlement = new CreditEntitlement
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                Type = CreditEntitlementType.IncludedMonthly,
                GrantedCredits = 100,
                GrantedAt = now.AddDays(-30),
                ExpiresAt = now.AddDays(30),
                IdempotencyKey = "credit-review:grant",
                CreatedAt = now.AddDays(-30),
            };
            var entry = new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UsageTransactionId = usage.Id,
                Type = CreditLedgerEntryType.Debit,
                Amount = -19,
                IdempotencyKey = "credit-review:historical-debit",
                Reason = "Synthetic unattributed historical usage",
                CreatedAt = now.AddDays(-30),
            };
            var allocatedEntry = new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UsageTransactionId = allocatedUsage.Id,
                Type = CreditLedgerEntryType.Debit,
                Amount = -5,
                IdempotencyKey = "credit-review:allocated-debit",
                Reason = "Synthetic debit with recorded allocation",
                CreatedAt = now.AddDays(-29),
            };
            var directlyAttributedEntry = new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                CreditEntitlementId = entitlement.Id,
                UsageTransactionId = directUsage.Id,
                Type = CreditLedgerEntryType.Debit,
                Amount = -4,
                IdempotencyKey = "credit-review:direct-debit",
                Reason = "Synthetic debit with recorded source grant",
                CreatedAt = now.AddDays(-28),
            };
            db.Workspaces.Add(workspace);
            db.Users.Add(user);
            db.UsageTransactions.AddRange(usage, allocatedUsage, directUsage);
            db.CreditEntitlements.Add(entitlement);
            db.CreditLedgerEntries.AddRange(entry, allocatedEntry, directlyAttributedEntry);
            db.CreditLedgerAllocations.Add(new CreditLedgerAllocation
            {
                Id = Guid.NewGuid(),
                CreditLedgerEntryId = allocatedEntry.Id,
                CreditEntitlementId = entitlement.Id,
                Amount = -5,
            });
            await db.SaveChangesAsync();

            var rowBefore = await db.CreditLedgerEntries.AsNoTracking().SingleAsync(item => item.Id == entry.Id);
            var report = await new AdminUsageService(db).GetCreditLedgerAttributionReviewAsync(
                new AdminCreditLedgerAttributionReviewFilter(workspace.Id, 1, 20));

            Assert.Equal(1, report.TotalCount);
            var item = Assert.Single(report.Items);
            Assert.Equal(entry.Id, item.LedgerEntryId);
            Assert.Equal(workspace.Id, item.WorkspaceId);
            Assert.Equal(usage.Id, item.UsageTransactionId);
            Assert.Equal(-19L, item.RecordedAmount);
            Assert.Equal(CreditLedgerAttributionReviewStatuses.Unallocated, item.AttributionStatus);
            Assert.Equal(CreditLedgerAttributionReviewStatuses.NeedsReview, item.ReviewStatus);

            var replay = await new AdminUsageService(db).GetCreditLedgerAttributionReviewAsync(
                new AdminCreditLedgerAttributionReviewFilter(workspace.Id, 1, 20));
            Assert.Equal(item, Assert.Single(replay.Items));
            var rowAfter = await db.CreditLedgerEntries.AsNoTracking().SingleAsync(saved => saved.Id == entry.Id);
            Assert.Equal(rowBefore.Amount, rowAfter.Amount);
            Assert.Null(rowAfter.CreditEntitlementId);
            Assert.Equal(1, await db.CreditLedgerAllocations.CountAsync());
            Assert.Equal(3, await db.CreditLedgerEntries.CountAsync());
        }
        finally
        {
            await using var admin = new NpgsqlConnection(connectionString);
            await admin.OpenAsync();
            await using var dropSchema = admin.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private static UsageTransaction CreateTransaction(
        Guid workspaceId,
        Guid userId,
        decimal providerCostUsd,
        decimal chargedAmount,
        decimal reversedAmount,
        decimal estimatedProviderCostUsd,
        int second) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        UserId = userId,
        RequestId = Guid.NewGuid().ToString("N"),
        Feature = UsageFeature.Chat,
        Provider = "mock",
        Model = "mock-model",
        Status = UsageTransactionStatus.Pending,
        InputTokens = 10,
        OutputTokens = 10,
        ProviderCostUsd = providerCostUsd,
        ChargedAmount = chargedAmount,
        ReversedAmount = reversedAmount,
        EstimatedProviderCostUsd = estimatedProviderCostUsd,
        ProviderCostKnown = true,
        CostBasis = "Actual",
        Currency = UsageCurrencies.Usd,
        CreatedAt = WindowStart.AddSeconds(second),
    };
}
