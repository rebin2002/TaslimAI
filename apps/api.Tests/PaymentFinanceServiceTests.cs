using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class PaymentFinanceServiceTests
{
    [Fact]
    public async Task Disabled_connector_does_not_freeze_rate_and_uncertain_delivery_preserves_valuation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = await CreateDbAsync(connection);
        var id = await AddPaymentAsync(db, 15_000);
        var user = Guid.NewGuid();
        var request = new FinanceDraftRequest(1_500, "Settlement-day quote");
        var disabled = Service(db, false);
        var unavailable = await Assert.ThrowsAsync<ErpNextDraftException>(() => disabled.CreateDraftAsync(id, request, user, default));
        Assert.Equal("erpnext_disabled", unavailable.Code);
        Assert.Null((await db.FinancePayments.AsNoTracking().SingleAsync()).IqdPerUsd);

        var service = Service(db, true);
        await Assert.ThrowsAsync<ErpNextDraftException>(() => service.CreateDraftAsync(id, request, user, default));
        var record = await db.FinancePayments.AsNoTracking().SingleAsync();
        Assert.Equal(10m, record.GrossUsd);
        Assert.Equal(request.RateSource, record.RateSource);
        Assert.Equal(user, record.DraftRequestedBy);
        Assert.Null(record.DraftName);
        var conflict = await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.CreateDraftAsync(id, new FinanceDraftRequest(1_501, "Later quote"), Guid.NewGuid(), default));
        Assert.Equal("draft_terms_conflict", conflict.Code);
    }

    [Fact]
    public async Task Payout_line_can_only_clear_one_payment_and_cannot_be_rewritten()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = await CreateDbAsync(connection);
        var first = await AddPaymentAsync(db, 15_000);
        var second = await AddPaymentAsync(db, 15_000);
        var service = Service(db, false);
        var actor = Guid.NewGuid();
        var date = DateOnly.FromDateTime(DateTime.UtcNow);
        var line = new FinancePayoutRequest("Payout 47/line 002", date, 14_850, 150);
        var mismatch = await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.MatchPayoutAsync(first, line with { NetIqd = 14_851 }, actor, default));
        Assert.Equal("payout_amount_mismatch", mismatch.Code);
        var dates = await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.MatchPayoutAsync(first, line with { PayoutDate = date.AddDays(1) }, actor, default));
        Assert.Equal("invalid_payout_date", dates.Code);
        var matched = await service.MatchPayoutAsync(first, line, actor, default);
        Assert.Equal(matched, await service.MatchPayoutAsync(first, line, Guid.NewGuid(), default));
        Assert.Equal(actor, (await db.FinancePayments.AsNoTracking().SingleAsync(r => r.PaymentId == first)).PayoutMatchedBy);
        Assert.Equal("payout_match_conflict", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.MatchPayoutAsync(first, line with { PayoutReference = "Other statement" }, actor, default))).Code);
        Assert.Equal("payout_reference_used", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.MatchPayoutAsync(second, line, actor, default))).Code);
        Assert.Null((await db.FinancePayments.AsNoTracking().SingleAsync(r => r.PaymentId == second)).PayoutReference);
    }

    private static async Task<TaslimDbContext> CreateDbAsync(SqliteConnection connection)
    {
        var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private static async Task<Guid> AddPaymentAsync(TaslimDbContext db, decimal amount)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow.AddDays(-1);
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Finance", Slug = $"finance-{id:N}", CreatedAt = now, UpdatedAt = now };
        var attempt = new PaymentAttempt { Id = id, WorkspaceId = workspace.Id, Provider = "wayl", ProviderPaymentReference = $"reference-{id:N}",
            Currency = "IQD", Amount = amount, IdempotencyKey = id.ToString("N"), Status = PaymentAttemptStatus.Succeeded, CreatedAt = now, UpdatedAt = now };
        var receipt = new PaymentEvent { Id = Guid.NewGuid(), Provider = "wayl", ProviderEventReference = $"evt-{id:N}", SignatureVerified = true,
            Status = PaymentEventStatus.Processed, Type = PaymentEventType.PaymentSucceeded, WorkspaceId = workspace.Id, PaymentAttemptId = id,
            OccurredAt = now, ReceivedAt = now, ProcessedAt = now };
        db.AddRange(workspace, attempt, receipt, new FinancePayment { PaymentId = id, PaymentEventId = receipt.Id, VerifiedAt = now,
            PaymentReference = attempt.ProviderPaymentReference, GrossIqd = amount });
        await db.SaveChangesAsync();
        return id;
    }

    private static PaymentFinanceService Service(TaslimDbContext db, bool enabled) => new(db,
        new ErpNextDraftClient(new HttpClient(new FailingErp()), Options.Create(new ErpNextFinanceOptions
        {
            Enabled = enabled, Company = "Taslim", ClearingAccount = "Clearing - T", CustomerCreditsAccount = "Advances - T",
            ApiKey = "testkey", ApiSecret = "testsecret",
        })));

    private sealed class FailingErp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
