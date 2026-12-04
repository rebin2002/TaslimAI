using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Domain;
using Taslim.Api.Payments;
using Xunit;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class WaylSettlementWorkflowIntegrationTests
{
    private const string Settlements = "/api/admin/finance/settlements";
    private sealed record Rights(bool CanView = false, bool CanReconcile = false, bool CanCreateDrafts = false);

    [Theory]
    [InlineData("22600", "0", "reconciled")]
    [InlineData("22550", "-50", "difference")]
    public async Task Staff_match_verified_receipts_and_refund_to_a_statement_and_a_bank_entry(
        string bankNet, string bankDifference, string expectedStatus)
    {
        using var factory = new GatewayFactory();
        using var owner = factory.CreateClient();
        using var staff = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        var ownerAccount = await RegisterAsync(owner, "payout-owner@example.test");
        var staffAccount = await RegisterAsync(staff, "payout-staff@example.test");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = ownerAccount.User.Id.ToString("D");
        using (var scope = factory.Services.CreateScope())
        {
            await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, ownerAccount.User.Email);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await AdminTestUsers.ConfirmEmailAsync(users, (await users.FindByIdAsync(staffAccount.User.Id.ToString()))!);
        }

        var first = await factory.CollectAsync(ownerAccount.PersonalWorkspace.Id, GatewayFactory.FirstReference, 15_000);
        var second = await factory.CollectAsync(ownerAccount.PersonalWorkspace.Id, GatewayFactory.SecondReference, 10_000);
        var refund = first with {
            ProviderEventReference = "evt-bank-refund", Type = PaymentEventType.RefundIssued,
            Amount = null, ProviderRefundReference = "refund-bank-001", ProviderOrderReference = "order-bank-001",
            RefundAmount = 2_000m, RefundStatus = "Refunded"
        };
        await factory.DeliverAsync(refund);
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        var collectionPath = $"{Settlements}/candidates?kind=collection&payoutDate={day:yyyy-MM-dd}";
        var refundPath = $"{Settlements}/candidates?kind=refund&payoutDate={day:yyyy-MM-dd}";
        Assert.Empty(await ItemsAsync(owner, collectionPath));
        await MatchLineAsync(owner, first, day, "settlement-line-001", 250);
        await MatchLineAsync(owner, second, day, "settlement-line-002", 150);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Settlements)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(Settlements)).StatusCode);
        var grantPath = $"/api/admin/finance/access/{staffAccount.User.Id}";
        var reader = new Rights(CanView: true);
        var reconciler = new Rights(CanView: true, CanReconcile: true);
        await GrantAsync(owner, grantPath, reader, new());

        var collections = await ItemsAsync(staff, collectionPath);
        Assert.Equal(2, collections.Length);
        var refundSource = Assert.Single(await ItemsAsync(staff, refundPath));
        Assert.Equal("refund-bank-001", refundSource.GetProperty("sourceReference").GetString());
        Assert.Equal(first.PaymentAttemptId!.Value, refundSource.GetProperty("paymentId").GetGuid());
        var request = new {
            requestId = Guid.NewGuid(), statementReference = "WAYL-STM-1", payoutDate = day, statementNetIqd = "22600",
            collectionIds = collections.Select(row => row.GetProperty("sourceId").GetGuid()).ToArray(),
            refundIds = new[] { refundSource.GetProperty("sourceId").GetGuid() },
        };

        using (var denied = await SendWithCsrfAsync(staff, HttpMethod.Post, Settlements, request))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await GrantAsync(owner, grantPath, reconciler, reader);
        using (var missingToken = await staff.PostAsJsonAsync(Settlements, request))
            Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);

        var detail = await PostAsync(staff, Settlements, request);
        var batch = detail.GetProperty("batch");
        var id = batch.GetProperty("id").GetGuid();
        Assert.Equal(3, detail.GetProperty("lines").GetArrayLength());
        Assert.Equal("25000", batch.GetProperty("grossIqd").GetString());
        Assert.Equal("400", batch.GetProperty("feeIqd").GetString());
        Assert.Equal("2000", batch.GetProperty("refundIqd").GetString());
        Assert.Equal("22600", batch.GetProperty("expectedNetIqd").GetString());
        Assert.Equal("0", batch.GetProperty("statementDifferenceIqd").GetString());
        Assert.Equal("awaitingBank", batch.GetProperty("status").GetString());
        Assert.Equal(staffAccount.User.Id, batch.GetProperty("createdBy").GetGuid());
        var replay = await PostAsync(staff, Settlements, request);
        Assert.Equal(id, replay.GetProperty("batch").GetProperty("id").GetGuid());
        Assert.Single(await ItemsAsync(staff, Settlements));
        Assert.Empty(await ItemsAsync(staff, collectionPath));
        Assert.Empty(await ItemsAsync(staff, refundPath));

        var matched = await PostAsync(staff, $"{Settlements}/{id}/bank", new {
            revision = batch.GetProperty("revision").GetGuid(), bankReference = "BANK-DEPOSIT-1", bankDate = day, bankNetIqd = bankNet
        });
        var result = matched.GetProperty("batch");
        Assert.Equal(expectedStatus, result.GetProperty("status").GetString());
        Assert.Equal(bankDifference, result.GetProperty("bankDifferenceIqd").GetString());
        Assert.Equal(staffAccount.User.Id, result.GetProperty("bankMatchedBy").GetGuid());

        await GrantAsync(owner, grantPath, new(), reconciler);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync($"{Settlements}/{id}")).StatusCode);
        var saved = await owner.GetFromJsonAsync<JsonElement>($"{Settlements}/{id}");
        Assert.Equal(expectedStatus, saved.GetProperty("batch").GetProperty("status").GetString());
    }

    private static async Task GrantAsync(HttpClient owner, string path, Rights desired, Rights expected)
    {
        using var response = await SendWithCsrfAsync(owner, HttpMethod.Put, path, new {
            desired.CanView, desired.CanReconcile, desired.CanCreateDrafts, expected
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<JsonElement[]> ItemsAsync(HttpClient client, string url)
    {
        var page = await client.GetFromJsonAsync<JsonElement>(url);
        return page.GetProperty("items").EnumerateArray().ToArray();
    }

    private static async Task MatchLineAsync(HttpClient owner, ProviderPaymentEvent payment, DateOnly day, string reference, int fee) =>
        await PostAsync(owner, $"/api/admin/finance/payments/{payment.PaymentAttemptId}/reconcile", new {
            payoutReference = reference, payoutDate = day, netIqd = payment.Amount!.Value - fee, feeIqd = fee
        });

    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object input)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, path, input);
        Assert.True(response.IsSuccessStatusCode, $"{path} returned {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed class GatewayFactory : GenerationJobsApiFactory, IPaymentProvider, IWebhookSignatureVerifier,
        IPaymentSettlementVerifier, IPaymentRefundVerifier
    {
        internal const string FirstReference = "wayl-capture-bank-001";
        internal const string SecondReference = "wayl-capture-bank-002";
        private readonly DateTime completedAt = DateTime.UtcNow.AddMinutes(-1);
        protected override bool WorkerEnabled => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Billing:CustomerChargingEnabled", "true");
            builder.UseSetting("Billing:Provider", "wayl");
            builder.ConfigureServices(services => {
                services.AddSingleton<IPaymentProvider>(this);
                services.AddSingleton<IPaymentSettlementVerifier>(this);
                services.AddSingleton<IPaymentRefundVerifier>(this);
            });
        }

        internal async Task<ProviderPaymentEvent> CollectAsync(Guid workspaceId, string reference, int gross)
        {
            using var scope = Services.CreateScope();
            var attempt = await scope.ServiceProvider.GetRequiredService<IPaymentLifecycleService>().RecordPaymentAttemptAsync(
                workspaceId, Key, "checkout-" + reference, gross, "IQD", providerPaymentReference: reference);
            var receipt = new ProviderPaymentEvent("evt-" + reference, PaymentEventType.PaymentSucceeded, workspaceId,
                null, null, attempt.Id, reference, gross, "IQD", completedAt, null, null, null, null, false);
            await DeliverAsync(receipt);
            return receipt;
        }

        internal async Task DeliverAsync(ProviderPaymentEvent receipt)
        {
            using var scope = Services.CreateScope();
            var payload = JsonSerializer.Serialize(receipt);
            var result = await scope.ServiceProvider.GetRequiredService<IPaymentWebhookService>()
                .ProcessAsync(Key, payload, FinancePaymentWorkflowFactory.Sign(payload));
            Assert.True(result.Accepted, $"{result.Code}: {result.Reason}");
        }

        public string Key => "wayl";
        public string ProviderKey => Key;
        public IWebhookSignatureVerifier WebhookSignatureVerifier => this;
        public bool Verify(string rawPayload, string signature) => FinancePaymentWorkflowFactory.Sign(rawPayload) == signature;
        public ProviderPaymentEvent ParseWebhook(string rawPayload) => JsonSerializer.Deserialize<ProviderPaymentEvent>(rawPayload)!;

        public Task<ProviderCheckoutSessionResult> CreateCheckoutSessionAsync(ProviderCheckoutRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("A settlement comparison cannot initiate checkout.");

        Task<PaymentSettlementVerification> IPaymentSettlementVerifier.VerifyAsync(PaymentAttempt attempt, CheckoutSession? checkout,
            ProviderPaymentEvent receipt, CancellationToken ct) => Task.FromResult(new PaymentSettlementVerification(
                true, attempt.ProviderPaymentReference, attempt.ProviderPaymentReference switch {
                    FirstReference => 15_000m, SecondReference => 10_000m, _ => throw new InvalidOperationException("Unknown capture")
                }, "IQD", completedAt, ProviderConfirmsFundsSettledOrAvailable: true));

        Task<PaymentRefundVerification> IPaymentRefundVerifier.VerifyAsync(PaymentAttempt attempt, CheckoutSession? checkout,
            ProviderPaymentEvent receipt, CancellationToken ct) => Task.FromResult(new PaymentRefundVerification(
                PaymentRefundVerificationOutcome.ProviderRefunded, "refund-bank-001", FirstReference, "order-bank-001",
                2_000m, "IQD", "Refunded", null));
    }
}
