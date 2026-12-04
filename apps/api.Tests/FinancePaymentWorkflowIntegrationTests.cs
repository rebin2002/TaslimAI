using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Payments;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class FinancePaymentWorkflowIntegrationTests : IClassFixture<FinancePaymentWorkflowFactory>
{
    private readonly FinancePaymentWorkflowFactory factory;
    private const string PaymentsUrl = "/api/admin/finance/payments";

    public FinancePaymentWorkflowIntegrationTests(FinancePaymentWorkflowFactory factory) => this.factory = factory;

    [Fact]
    public async Task Settled_payment_appears_once_can_be_drafted_once_and_matches_net_payout_and_fee()
    {
        using var ownerClient = factory.CreateClient();
        var owner = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(ownerClient, $"finance-owner-{Guid.NewGuid():N}@example.test");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = owner.User.Id.ToString("D");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, owner.User.Email);

        using var adminClient = factory.CreateClient();
        var admin = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(adminClient, $"finance-admin-{Guid.NewGuid():N}@example.test");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, admin.User.Email);

        Guid paymentId;
        using (var scope = factory.Services.CreateScope())
        {
            var lifecycle = scope.ServiceProvider.GetRequiredService<IPaymentLifecycleService>();
            var attempt = await lifecycle.RecordPaymentAttemptAsync(owner.PersonalWorkspace.Id, "wayl",
                "finance-workflow-checkout", FinancePaymentWorkflowFactory.GrossIqd, "IQD");
            paymentId = attempt.Id;
        }

        var paymentEvent = new ProviderPaymentEvent(
            "finance-workflow-event", PaymentEventType.PaymentSucceeded, owner.PersonalWorkspace.Id, null, null,
            paymentId, FinancePaymentWorkflowFactory.PaymentReference, FinancePaymentWorkflowFactory.GrossIqd,
            "IQD", factory.SettledAt, "Finance workflow fixture", null, null, null, false);
        var payload = JsonSerializer.Serialize(paymentEvent);
        var signature = FinancePaymentWorkflowFactory.Sign(payload);
        var pending = await DeliverAsync(payload, signature);
        Assert.Equal("PAYMENT_SETTLEMENT_UNVERIFIED", pending.Code);
        Assert.Empty(await PaymentsAsync(ownerClient));

        factory.FundsAvailable = true;
        var settled = await DeliverAsync(payload, signature);
        Assert.True(settled.Accepted);
        Assert.False(settled.Duplicate);
        var replay = await DeliverAsync(payload, signature);
        Assert.True(replay.Duplicate);
        Assert.Equal(settled.PaymentEventId, replay.PaymentEventId);

        var secondPayload = JsonSerializer.Serialize(paymentEvent with { ProviderEventReference = "finance-workflow-second-event" });
        var consumedAttempt = await DeliverAsync(secondPayload, FinancePaymentWorkflowFactory.Sign(secondPayload));
        Assert.False(consumedAttempt.Accepted);
        Assert.False(consumedAttempt.Duplicate);
        Assert.NotNull(consumedAttempt.PaymentEventId);
        Assert.NotEqual(settled.PaymentEventId, consumedAttempt.PaymentEventId);

        var row = Assert.Single(await PaymentsAsync(ownerClient));
        Assert.Equal(paymentId, row.GetProperty("paymentId").GetGuid());
        Assert.Equal(FinancePaymentWorkflowFactory.PaymentReference, row.GetProperty("paymentReference").GetString());
        Assert.Equal(FinancePaymentWorkflowFactory.GrossIqd, row.GetProperty("grossIqd").GetDecimal());

        var draftUrl = $"{PaymentsUrl}/{paymentId}/draft";
        var rate = new { iqdPerUsd = 1500m, rateSource = "Fixture bank FX advice FX-001" };
        using var denied = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(adminClient, HttpMethod.Post, draftUrl, rate);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0, factory.Frappe.DraftCount);

        var draft = await PostAsync(ownerClient, draftUrl, rate);
        var draftName = draft.GetProperty("draftName").GetString();
        Assert.False(string.IsNullOrWhiteSpace(draftName));
        Assert.Equal(1500m, draft.GetProperty("iqdPerUsd").GetDecimal());
        Assert.Equal(10m, draft.GetProperty("grossUsd").GetDecimal());
        var repeated = await PostAsync(ownerClient, draftUrl, rate);
        Assert.Equal(draftName, repeated.GetProperty("draftName").GetString());
        Assert.Equal(1, factory.Frappe.DraftCount);
        Assert.Equal(1, factory.Frappe.PostCalls);
        var journal = Assert.IsType<System.Text.Json.Nodes.JsonObject>(factory.Frappe.Journal);
        Assert.Equal(0, journal["docstatus"]!.GetValue<int>());
        var accounts = journal["accounts"]!.AsArray();
        Assert.Equal(2, accounts.Count);
        var clearing = Assert.Single(accounts, account => account!["account"]!.GetValue<string>() == "Wayl Clearing - TAI");
        var customerCredits = Assert.Single(accounts, account => account!["account"]!.GetValue<string>() == "Customer Credits - TAI");
        Assert.Equal(10m, clearing!["debit_in_account_currency"]!.GetValue<decimal>());
        Assert.Equal(10m, customerCredits!["credit_in_account_currency"]!.GetValue<decimal>());

        var payout = new
        {
            payoutReference = "fixture-settlement-001",
            payoutDate = DateOnly.FromDateTime(DateTime.UtcNow),
            netIqd = 14750m,
            feeIqd = 250m
        };
        await PostAsync(ownerClient, $"{PaymentsUrl}/{paymentId}/reconcile", payout);
        var reconciled = Assert.Single(await PaymentsAsync(ownerClient));
        Assert.Equal(draftName, reconciled.GetProperty("draftName").GetString());
        Assert.Equal(payout.payoutReference, reconciled.GetProperty("payoutReference").GetString());
        Assert.Equal(payout.netIqd, reconciled.GetProperty("netIqd").GetDecimal());
        Assert.Equal(payout.feeIqd, reconciled.GetProperty("feeIqd").GetDecimal());
        Assert.Equal(1, factory.Frappe.DraftCount);
    }

    private async Task<WebhookProcessingResult> DeliverAsync(string payload, string signature)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IPaymentWebhookService>().ProcessAsync("wayl", payload, signature);
    }

    private static async Task<JsonElement[]> PaymentsAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(PaymentsUrl);
        return body.GetProperty("payments").GetProperty("payments").EnumerateArray().ToArray();
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string url, object data)
    {
        using var response = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(client, HttpMethod.Post, url, data);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}

public sealed class FinancePaymentWorkflowFactory : GenerationJobsApiFactory
{
    internal const int GrossIqd = 15000;
    internal const string PaymentReference = "fixture-wayl-capture-001";
    internal FakeErpNextSite Frappe { get; } = new() { LoseCreateResponse = true };
    internal DateTime SettledAt { get; } = DateTime.UtcNow.AddMinutes(-2);
    internal bool FundsAvailable { get; set; }
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Billing:CustomerChargingEnabled", "true");
        builder.UseSetting("Billing:Provider", "wayl");
        builder.UseSetting("Finance:ErpNext:Enabled", "true");
        builder.UseSetting("Finance:ErpNext:SiteUrl", "https://taslimai.frappe.cloud");
        builder.UseSetting("Finance:ErpNext:Company", "TaslimAI");
        builder.UseSetting("Finance:ErpNext:ClearingAccount", "Wayl Clearing - TAI");
        builder.UseSetting("Finance:ErpNext:CustomerCreditsAccount", "Customer Credits - TAI");
        builder.UseSetting("Finance:ErpNext:ApiKey", "local-fixture-key");
        builder.UseSetting("Finance:ErpNext:ApiSecret", "local-fixture-secret");
        builder.ConfigureServices(services =>
        {
            var gateway = new FixtureGateway(this);
            services.AddSingleton<IPaymentProvider>(gateway);
            services.AddSingleton<IPaymentSettlementVerifier>(gateway);
            services.AddHttpClient<ErpNextDraftClient>().ConfigurePrimaryHttpMessageHandler(() => Frappe);
        });
    }

    internal static string Sign(string payload) =>
        Convert.ToHexString(HMACSHA256.HashData("finance-fixture-only"u8, Encoding.UTF8.GetBytes(payload)));

    private sealed class FixtureGateway(FinancePaymentWorkflowFactory host)
        : IPaymentProvider, IWebhookSignatureVerifier, IPaymentSettlementVerifier
    {
        public string Key => "wayl";
        public string ProviderKey => Key;
        public IWebhookSignatureVerifier WebhookSignatureVerifier => this;
        public bool Verify(string rawPayload, string signature) => signature == Sign(rawPayload);
        public ProviderPaymentEvent ParseWebhook(string rawPayload) =>
            JsonSerializer.Deserialize<ProviderPaymentEvent>(rawPayload)!;

        public Task<ProviderCheckoutSessionResult> CreateCheckoutSessionAsync(ProviderCheckoutRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Checkout is outside this accounting fixture.");

        public Task<PaymentSettlementVerification> VerifyAsync(PaymentAttempt attempt, CheckoutSession? checkout,
            ProviderPaymentEvent providerEvent, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentSettlementVerification(true, PaymentReference, GrossIqd, "IQD",
                host.SettledAt, ProviderConfirmsFundsSettledOrAvailable: host.FundsAvailable));
    }
}
