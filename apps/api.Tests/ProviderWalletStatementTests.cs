using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderWalletStatementTests
{
    [Fact]
    public async Task Statement_preserves_reported_balance_and_compares_adjacent_periods_separately()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (db, wallet, input) = await OpenAsync(connection);
        await using var context = db;
        var actor = await db.Users.Select(u => u.Id).SingleAsync();
        var first = await wallet.SaveAsync(null, input, actor, default);
        Assert.Equal(73m, first.ExpectedClosingUsd);
        Assert.Equal(-3m, first.VarianceUsd);
        Assert.Null(first.PriorClosingUsd);
        var next = input with { StatementReference = "February statement", PeriodStart = new(2025, 2, 1), PeriodEnd = new(2025, 2, 28),
            OpeningUsd = 73, CashTopUpsUsd = 0, CreditsUsd = 0, UsageUsd = 9, OtherDebitsUsd = 0, ClosingUsd = 64, TopUpEvidenceReference = null };
        await wallet.SaveAsync(null, next, actor, default);
        var listed = await wallet.ListAsync(input.Provider, input.AccountKey, 1, default);
        Assert.Collection(listed.Statements, feb =>
        {
            Assert.Equal(3m, feb.OpeningDifferenceUsd);
            Assert.Equal(0m, feb.VarianceUsd);
        }, jan => Assert.Equal(-3m, jan.VarianceUsd));
        var updated = await wallet.SaveAsync(first.Statement.Id, input with { ExpectedRevision = 1,
            ClosingUsd = 73, CorrectionReason = "Issuer supplied the corrected statement", EvidenceReference = "JAN-revised" }, actor, default);
        Assert.Equal(0m, updated.VarianceUsd);
        Assert.Equal(2, updated.Statement.Revision);
        Assert.Equal(0m, (await wallet.ListAsync(input.Provider, input.AccountKey, 1, default)).Statements[0].OpeningDifferenceUsd);
        Assert.True(await db.AdminOperationAuditEvents.AnyAsync(a => a.TargetId == first.Statement.Id && a.Action == "wallet_statement_evidence"
            && a.ActorUserId == actor && a.BeforeState == "Statement-archive-01" && a.AfterState == "JAN-revised"));
        Assert.Equal("wallet_revision_conflict", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            wallet.SaveAsync(first.Statement.Id, input with { ExpectedRevision = 1, CorrectionReason = "late edit" }, actor, default))).Code);
    }

    [Fact]
    public async Task Statements_require_payment_evidence_block_duplicates_and_do_not_enter_provider_bills()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (db, wallet, input) = await OpenAsync(connection);
        await using var context = db;
        var actor = await db.Users.Select(u => u.Id).SingleAsync();
        await Assert.ThrowsAsync<FinanceWorkflowException>(() => wallet.SaveAsync(null, input with { TopUpEvidenceReference = null }, actor, default));
        await Assert.ThrowsAsync<FinanceWorkflowException>(() => wallet.SaveAsync(null, input with { UsageUsd = -3 }, actor, default));
        await Assert.ThrowsAsync<FinanceWorkflowException>(() => wallet.SaveAsync(null, input with { CashTopUpsUsd = 1.0000001m }, actor, default));
        var accepted = await wallet.SaveAsync(null, input, actor, default);
        Assert.Equal("wallet_duplicate", (await Assert.ThrowsAsync<FinanceWorkflowException>(() => wallet.SaveAsync(null, input, actor, default))).Code);
        Assert.Equal("wallet_duplicate", (await Assert.ThrowsAsync<FinanceWorkflowException>(() => wallet.SaveAsync(null,
            input with { StatementReference = "jan-2025", PeriodStart = new(2025, 2, 1), PeriodEnd = new(2025, 2, 28) }, actor, default))).Code);
        Assert.Equal("wallet_overlap", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            wallet.SaveAsync(null, input with { StatementReference = "Another source", PeriodStart = new(2025, 1, 30) }, actor, default))).Code);
        Assert.Equal(1, await db.ProviderWalletStatements.CountAsync());
        Assert.Equal(0, await db.ProviderBills.CountAsync());
        Assert.Equal(actor, accepted.Statement.UpdatedBy);
    }

    private static async Task<(TaslimDbContext, ProviderWalletService, ProviderWalletStatementInput)> OpenAsync(SqliteConnection connection)
    {
        await connection.OpenAsync();
        var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new ApplicationUser { Id = Guid.NewGuid(), UserName = "wallet-reader", DisplayName = "Finance staff" });
        await db.SaveChangesAsync();
        var scopes = Options.Create(new ProviderAccountScopeOptions { AccountScopes = new() { ["openai"] = "local-fixture" } });
        var resolver = new ConfiguredProviderAccountScopeResolver(scopes);
        var key = resolver.ResolveAccountScopeKey("openai", Guid.Empty)!;
        return (db, new ProviderWalletService(db, new(db, scopes, resolver)), new ProviderWalletStatementInput(
            "openai", key, "JAN-2025", "Statement-archive-01", "Deposit receipt 59", new(2025, 1, 1), new(2025, 1, 31),
            100, 50, 5, 80, 2, 70));
    }
}
