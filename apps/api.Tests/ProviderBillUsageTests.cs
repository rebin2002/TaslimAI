using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderBillUsageTests
{
    [Fact]
    public async Task Invoice_comparison_uses_final_receipts_in_one_account_and_keeps_estimates_and_unscoped_cost_separate()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var config = Options.Create(new ProviderAccountScopeOptions
        {
            AccountScopes = new() { ["OpenAI"] = "private-dispatch-account" },
        });
        var resolver = new ConfiguredProviderAccountScopeResolver(config);
        var source = new ProviderBillUsageService(db, config, resolver);
        var scope = resolver.ResolveAccountScopeKey("openai", Guid.Empty)!;
        var otherScope = "openai:" + new string('9', 64);
        var from = new DateOnly(2025, 1, 1);
        var to = new DateOnly(2025, 1, 31);
        var first = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "bill-usage", DisplayName = "Narin" };
        var ws = new Workspace { Id = Guid.NewGuid(), Name = "Example", Slug = "bill-usage" };
        var job = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = ws.Id, CreatedByUserId = user.Id,
            JobType = GenerationJobTypes.ResearchGenerate, CreatedAt = first };
        db.AddRange(user, ws, job);
        var sequence = 0;
        GenerationProviderAttempt Attempt(string? account)
        {
            var id = Guid.NewGuid();
            var a = new GenerationProviderAttempt
            {
                Id = id, GenerationJobId = job.Id, JobConcurrencyToken = job.ConcurrencyToken,
                Provider = "OpenAI", ProviderAccountKey = account, Model = "model-a",
                IdempotencyKey = id.ToString(), FinalizationKey = id.ToString(), AttemptNumber = ++sequence, StartedAt = first,
            };
            db.Add(a);
            return a;
        }
        void Verified(GenerationProviderAttempt a, decimal amount)
        {
            a.ActualProviderCostKnown = true;
            a.ActualProviderCostUsd = amount;
            a.ProviderSpendReceiptVerified = true;
            a.ProviderSpendReceiptId = a.Id.ToString();
            a.ProviderSpendReceiptKind = ProviderSpendReceiptKind.FinalCost.ToString();
            a.ProviderSpendReceiptSource = ProviderSpendReceiptSource.AuthenticatedProviderResponse.ToString();
            a.ProviderSpendReceiptCurrency = "USD";
            a.ProviderSpendReceiptVerifiedAt = first.AddMinutes(2);
            a.ProviderSpendReceiptDigest = new string('1', 64);
        }
        void Ledger(Guid? jobId, decimal amount)
        {
            var id = Guid.NewGuid();
            db.Add(new UsageTransaction { Id = id, RequestId = id.ToString(), CreatedAt = first, Provider = "openai", Model = "model-a",
                GenerationJobId = jobId, WorkspaceId = ws.Id, UserId = user.Id, Currency = "USD",
                ProviderCostKnown = true, ProviderCostUsd = amount, CostBasis = UsageCostBasis.Actual });
        }

        var settled = Attempt(scope);
        Verified(settled, 979.12345678m);
        settled.Status = GenerationProviderAttemptStatus.Failed; // A billed failure still counts.
        settled.EstimatedProviderCostKnown = true;
        settled.EstimatedProviderCostUsd = 1200m;
        var noSpend = Attempt(scope);
        Verified(noSpend, 0);
        noSpend.ProviderSpendReceiptKind = ProviderSpendReceiptKind.ExplicitNoSpend.ToString();
        var estimate = Attempt(scope);
        estimate.EstimatedProviderCostKnown = true;
        estimate.EstimatedProviderCostUsd = 20m;
        var malformedReceipt = Attempt(scope);
        Verified(malformedReceipt, 5);
        malformedReceipt.ProviderSpendReceiptDigest = "invalid";
        var unknown = Attempt(scope);
        var unused = Attempt(scope);
        unused.Status = GenerationProviderAttemptStatus.NotDispatched;
        var otherCurrency = Attempt(scope);
        Verified(otherCurrency, 4);
        otherCurrency.Currency = "EUR";
        var missingAccount = Attempt(null);
        missingAccount.ActualProviderCostKnown = true;
        missingAccount.ActualProviderCostUsd = 3m;
        Verified(Attempt(otherScope), 1200m);
        var later = Attempt(scope);
        Verified(later, 980m);
        later.StartedAt = first.AddMonths(1);
        Ledger(job.Id, 979.12345678m);
        Ledger(null, 8m);
        await db.SaveChangesAsync();

        var summary = await source.GetAsync("openai", scope, from, to, default);
        Assert.Equal(979.12345678m, summary.ConfirmedUsd);
        Assert.Equal(2, summary.ConfirmedCount);
        Assert.Equal(20m, summary.EstimatedUsd);
        Assert.Equal(5m, summary.ReportedUsd);
        Assert.Equal(4, summary.UnresolvedCount);
        Assert.Equal(1, summary.UnscopedAttemptCount);
        Assert.Equal(1, summary.UnscopedLedgerCount);
        Assert.Equal(11m, summary.UnallocatedRecordedUsd);
        Assert.Equal(summary, await source.GetAsync("openai", scope, from, to, default));
        var page = await source.ListEvidenceAsync("openai", scope, from, to, 1, 100, default);
        Assert.Equal(7, page.TotalCount);
        Assert.All(page.Items, row => { Assert.Equal(job.Id, row.JobId); Assert.Equal(user.Id, row.UserId);
            Assert.Equal(ws.Id, row.WorkspaceId); Assert.Equal("Research", row.Feature); Assert.Equal("Narin", row.UserDisplayName);
            Assert.Equal("Example", row.WorkspaceName); });
        Assert.Contains(page.Items, row => row.AttemptId == unknown.Id && row.EvidenceKind == "Unknown" && row.AmountUsd == null);
        Assert.Contains(page.Items, row => row.AttemptId == unused.Id && row.EvidenceKind == "NotDispatched");
        Assert.Contains(page.Items, row => row.AttemptId == otherCurrency.Id && row.EvidenceKind == "NonUsd" && row.AmountUsd == null);
        var firstPage = await source.ListEvidenceAsync("openai", scope, from, to, 1, 2, default);
        var secondPage = await source.ListEvidenceAsync("openai", scope, from, to, 2, 2, default);
        Assert.Equal(page.Items.Take(4), firstPage.Items.Concat(secondPage.Items));
        var scopes = await source.ListScopesAsync(default);
        Assert.Equal(2, scopes.Count);
        Assert.All(scopes, item => Assert.DoesNotContain("private-dispatch-account", item.AccountKey));
        user.DisplayName = "New name";
        ws.Name = "New workspace name";
        await db.SaveChangesAsync();
        Assert.Equal(summary.EvidenceVersion, (await source.GetAsync("openai", scope, from, to, default)).EvidenceVersion);

        var otherCase = Attempt(scope);
        Verified(otherCase, 979.12345678m);
        otherCase.Provider = "openai";
        otherCase.ProviderSpendReceiptId = settled.ProviderSpendReceiptId;
        await db.SaveChangesAsync();
        var ambiguous = await source.GetAsync("openai", scope, from, to, default);
        Assert.Equal(0m, ambiguous.ConfirmedUsd);
        Assert.Equal(1, ambiguous.ConfirmedCount); // only the explicit zero-spend receipt remains unambiguous
        Assert.NotEqual(summary.EvidenceVersion, ambiguous.EvidenceVersion);

        var feb = from.AddMonths(1);
        var detailed = await new ProviderBillService(db, source).CreateAsync(new ProviderBillRequest(
            "openai", scope, "INV-FEB", feb.AddDays(27), feb, feb.AddDays(27), "Vendor statement FEB", 1040, 0,
            [new(feb, "model-a", 1020m), new(feb.AddDays(1), "model-x", 2m)]), user.Id, default);
        var matched = Assert.Single(detailed.ReviewedLineComparisons, x => x.Model == "model-a");
        Assert.Equal(980m, matched.ConfirmedUsd);
        Assert.Equal(40m, matched.VarianceUsd);
        Assert.Null(Assert.Single(detailed.ReviewedLineComparisons, x => x.Model == "model-x").VarianceUsd);
        Assert.Equal(18m, detailed.UnitemizedBilledUsd);
        Assert.Equal(20m, detailed.UnallocatedVarianceUsd);
        var febBreakdown = await source.ListBreakdownAsync("openai", scope, feb, feb.AddDays(27), 1, 25, default);
        var febUsage = Assert.Single(febBreakdown.Items);
        Assert.Equal(feb, febUsage.Day);
        Assert.Equal(980m, febUsage.ConfirmedUsd);
        Assert.Equal(1, febUsage.ConfirmedCount);
        var incomplete = Assert.Single(await source.GetInvoiceLineComparisonsAsync("openai", scope, from, to,
            [new(from, "model-a", 1020)], default));
        Assert.True(incomplete.UnresolvedCount > 0);
        Assert.Equal(0m, incomplete.ConfirmedUsd); // known zero receipt exists, but other attempts lack final evidence
        Assert.Null(incomplete.VarianceUsd);
    }

    [Fact]
    public async Task Retired_account_scopes_survive_in_bills_and_prepaid_statements_without_any_attempts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var oldBill = "openai:" + new string('5', 64);
        var oldWallet = "openai:" + new string('6', 64);
        db.ProviderBills.Add(new ProviderBill { Id = Guid.NewGuid(), Provider = "openai", AccountKey = oldBill });
        db.ProviderWalletStatements.Add(new ProviderWalletStatement { Id = Guid.NewGuid(), Provider = "openai", AccountKey = oldWallet });
        await db.SaveChangesAsync();
        var options = Options.Create(new ProviderAccountScopeOptions());
        var choices = await new ProviderBillUsageService(db, options, new ConfiguredProviderAccountScopeResolver(options)).ListScopesAsync(default);
        Assert.Equal(new[] { new ProviderBillScope("openai", oldBill), new ProviderBillScope("openai", oldWallet) }, choices);
    }
}
