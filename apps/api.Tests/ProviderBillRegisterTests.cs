using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderBillRegisterTests
{
    private static readonly DateOnly Start = new(2025, 3, 1);
    private static readonly Guid Reviewer = Guid.NewGuid();
    private static readonly IOptions<ProviderAccountScopeOptions> Settings = Options.Create(
        new ProviderAccountScopeOptions { AccountScopes = new() { ["openai"] = "test-provider-account" } });
    private static readonly ConfiguredProviderAccountScopeResolver Accounts = new(Settings);

    private static ProviderBillService Service(TaslimDbContext db) => new(db, new(db, Settings, Accounts));
    private static ProviderBillRequest Invoice(string reference) => new("openai",
        Accounts.ResolveAccountScopeKey("openai", Guid.Empty)!, reference, Start.AddDays(31), Start,
        Start.AddDays(30), "Vendor ledger / 4", 25m, 2m, [new(Start, "test-model", 20m)]);

    [Fact]
    public async Task Changed_evidence_requires_fresh_review_and_subsequent_receipts_preserve_the_reviewed_snapshot()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = Service(db);
        var invoice = Invoice("PM-01") with { TaxUsd = 1.25m, OtherChargesUsd = 0.55m };
        var initial = await service.CreateAsync(invoice, Reviewer, default);
        Assert.Null(initial.Bill.VarianceUsd);
        Assert.Null(initial.ReviewedLineComparisons.Single().ConfirmedUsd);
        Assert.Equal(24.80m, initial.Bill.InvoiceTotalUsd);
        Assert.Equal(5m, initial.UnitemizedBilledUsd);
        Assert.Equal(initial.Bill.Id, (await service.CreateAsync(invoice, Reviewer, default)).Bill.Id);
        var wrong = invoice with { InvoiceReference = "pm-01", InvoiceLines = [new(Start, "test-model", 19m)] };
        Assert.Equal("bill_reference_conflict", (await Assert.ThrowsAsync<FinanceWorkflowException>(
            () => service.CreateAsync(wrong, Reviewer, default))).Code);
        await AddReceiptAsync(db, invoice.AccountKey, 15m);
        var changed = await service.GetAsync(initial.Bill.Id, default);
        Assert.Equal(15m, changed.CurrentUsage!.ConfirmedUsd);
        Assert.Null(changed.Bill.VarianceUsd);
        var action = new ProviderBillReviewRequest(initial.Bill.Revision, "Reconciled against statement", "Finance / R9");
        Assert.Equal("bill_evidence_changed", (await Assert.ThrowsAsync<FinanceWorkflowException>(
            () => service.ResolveAsync(initial.Bill.Id, action, Reviewer, default))).Code);
        var updated = await service.RefreshAsync(initial.Bill.Id, initial.Bill.Revision, default);
        var closed = await service.ResolveAsync(initial.Bill.Id, action with { Revision = updated.Bill.Revision }, Reviewer, default);
        Assert.Equal("exceptionReviewed", closed.Bill.ReviewStatus);
        Assert.Equal(10m, closed.Bill.VarianceUsd);
        Assert.Equal(5m, closed.ReviewedLineComparisons.Single().VarianceUsd);
        Assert.Equal(5m, closed.UnallocatedVarianceUsd);
        await AddReceiptAsync(db, invoice.AccountKey, 2m);
        var late = await service.GetAsync(initial.Bill.Id, default);
        Assert.Equal(15m, late.Usage.ConfirmedUsd);
        Assert.Equal(17m, late.CurrentUsage!.ConfirmedUsd);
        Assert.Equal(3m, late.CurrentLineComparisons!.Single().VarianceUsd);
        Assert.Equal(Reviewer, late.Bill.ResolvedBy);
        Assert.Equal("bill_review_closed", (await Assert.ThrowsAsync<FinanceWorkflowException>(
            () => service.RefreshAsync(initial.Bill.Id, late.Bill.Revision, default))).Code);
    }

    [Fact]
    public async Task Voiding_preserves_history_and_allows_an_invoice_reference_and_period_to_be_corrected()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = Service(db);
        var original = Invoice("VOID-1");
        Assert.Equal("bill_unsupported_currency", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.CreateAsync(original with { Currency = "EUR" }, Reviewer, default))).Code);
        var created = await service.CreateAsync(original, Reviewer, default);
        var correction = original with { BilledUsageUsd = 28m };
        Assert.Equal("bill_reference_conflict", (await Assert.ThrowsAsync<FinanceWorkflowException>(
            () => service.CreateAsync(correction, Reviewer, default))).Code);
        var overlap = Invoice("OTHER-1") with { PeriodStart = original.PeriodEnd, InvoiceLines = null };
        Assert.Equal("bill_period_overlap", (await Assert.ThrowsAsync<FinanceWorkflowException>(
            () => service.CreateAsync(overlap, Reviewer, default))).Code);
        var reason = new ProviderBillReviewRequest(created.Bill.Revision, "Original amount mistyped", "Invoice correction 1");
        var voided = await service.VoidAsync(created.Bill.Id, reason, Reviewer, default);
        Assert.Equal("void", voided.Bill.ReviewStatus);
        Assert.Equal(Reviewer, voided.Bill.VoidedBy);
        var replaced = await service.CreateAsync(correction, Reviewer, default);
        Assert.NotEqual(created.Bill.Id, replaced.Bill.Id);
        Assert.Equal(2, (await service.ListAsync(1, 10, default)).Total);
        var invalid = original with { InvoiceLines = [new(Start, "model-1", 26m)] };
        Assert.Equal("bill_invalid_lines", (await Assert.ThrowsAsync<FinanceWorkflowException>(
            () => service.CreateAsync(invalid, Reviewer, default))).Code);
    }

    [DisposablePostgresFact]
    public async Task Concurrent_overlapping_invoices_only_assign_usage_to_one_bill()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"finance_bill_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped);
            await using (var init = new TaslimDbContext(options.Options))
                await init.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            options.AddInterceptors(new SimultaneousInserts());
            async Task<string> Insert(string reference)
            {
                await using var db = new TaslimDbContext(options.Options);
                try { await Service(db).CreateAsync(Invoice(reference), Reviewer, default); return "created"; }
                catch (FinanceWorkflowException ex) { return ex.Code; }
            }
            var results = await Task.WhenAll(Insert("INV-A"), Insert("INV-B"));
            Assert.Contains("created", results);
            Assert.Contains("bill_period_overlap", results);
            await using var check = new TaslimDbContext(options.Options);
            Assert.Equal(1, await check.ProviderBills.CountAsync());
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class SimultaneousInserts : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref arrivals) == 2) both.TrySetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    private static async Task AddReceiptAsync(TaslimDbContext db, string account, decimal dollars)
    {
        var key = Guid.NewGuid();
        var stamp = Start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = key.ToString("N") };
        var workspace = new Workspace { Id = Guid.NewGuid(), Slug = key.ToString("N"), Name = "Bill test" };
        var job = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = workspace.Id, CreatedByUserId = user.Id,
            JobType = GenerationJobTypes.ResearchGenerate, CreatedAt = stamp };
        db.AddRange(user, workspace, job);
        db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
        {
            Id = key, GenerationJobId = job.Id, JobConcurrencyToken = job.ConcurrencyToken,
            IdempotencyKey = key.ToString("N"), FinalizationKey = key.ToString("N"), AttemptNumber = 1,
            StartedAt = stamp, Provider = "openai", ProviderAccountKey = account, Model = "test-model",
            ActualProviderCostKnown = true, ActualProviderCostUsd = dollars, ProviderSpendReceiptVerified = true,
            ProviderSpendReceiptId = key.ToString("N"), ProviderSpendReceiptDigest = new string('2', 64),
            ProviderSpendReceiptCurrency = "USD", ProviderSpendReceiptKind = nameof(ProviderSpendReceiptKind.FinalCost),
            ProviderSpendReceiptSource = nameof(ProviderSpendReceiptSource.AuthenticatedProviderResponse),
            ProviderSpendReceiptVerifiedAt = stamp,
        });
        await db.SaveChangesAsync();
    }
}
