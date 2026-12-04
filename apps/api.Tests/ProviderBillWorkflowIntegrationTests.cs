using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderBillWorkflowIntegrationTests
{
    private const string Bills = "/api/admin/finance/provider-bills";

    [Fact]
    public async Task Owner_can_explain_invoice_difference_and_trace_its_open_balance_without_paying_it()
    {
        using var factory = new SupplierBooksFactory();
        using var ownerClient = factory.CreateClient();
        var owner = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(ownerClient, "provider-bill-owner@example.test");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = owner.User.Id.ToString("D");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, owner.User.Email);
        var invoiceDay = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2));
        var start = invoiceDay.AddDays(-7);
        string accountKey;
        using (var scope = factory.Services.CreateScope())
        {
            var resolver = scope.ServiceProvider.GetRequiredService<IProviderAccountScopeResolver>();
            accountKey = resolver.ResolveAccountScopeKey("openai", owner.PersonalWorkspace.Id)!;
            Assert.False(string.IsNullOrWhiteSpace(accountKey));
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            SeedReceipt(db, owner.User.Id, owner.PersonalWorkspace.Id, accountKey, start, 980);
            SeedReceipt(db, owner.User.Id, owner.PersonalWorkspace.Id, "openai:" + new string('B', 64), start, 700);
            await db.SaveChangesAsync();
        }

        using var other = factory.CreateClient();
        var admin = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(other, "provider-bill-other@example.test");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, admin.User.Email);
        using (var denied = await other.GetAsync(Bills))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var rights = new { canView = true, canReconcile = true, canCreateDrafts = false,
            expected = new { canView = false, canReconcile = false, canCreateDrafts = false } };
        using (var grant = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(ownerClient, HttpMethod.Put,
            $"/api/admin/finance/access/{admin.User.Id}", rights))
            Assert.Equal(HttpStatusCode.OK, grant.StatusCode);

        var entry = new { provider = "openai", accountKey, invoiceReference = "TEST-INV-001", invoiceDate = invoiceDay,
            periodStart = start, periodEnd = invoiceDay, evidenceReference = "Test statement 001", billedUsageUsd = 1020m,
            creditUsd = 5m, taxUsd = 20m, otherChargesUsd = 5m,
            invoiceLines = new[] { new { day = start, model = "fixture-model", amountUsd = 1010m } } };
        var initial = await PostAsync(ownerClient, Bills, entry);
        var bill = initial.GetProperty("bill");
        var id = bill.GetProperty("id").GetGuid();
        Assert.Equal(1040m, bill.GetProperty("invoiceTotalUsd").GetDecimal());
        Assert.Equal(980m, bill.GetProperty("confirmedUsd").GetDecimal());
        Assert.Equal(40m, bill.GetProperty("varianceUsd").GetDecimal());
        var invoiceLine = Assert.Single(initial.GetProperty("reviewedLineComparisons").EnumerateArray());
        Assert.Equal(30m, invoiceLine.GetProperty("varianceUsd").GetDecimal());
        Assert.Equal(10m, initial.GetProperty("unallocatedVarianceUsd").GetDecimal());
        var evidence = await ownerClient.GetFromJsonAsync<JsonElement>($"{Bills}/{id}/evidence");
        var source = Assert.Single(evidence.GetProperty("items").EnumerateArray());
        Assert.Equal(owner.User.Id, source.GetProperty("userId").GetGuid());
        Assert.Equal("fixture-model", source.GetProperty("model").GetString());
        Assert.Equal(980m, source.GetProperty("amountUsd").GetDecimal());
        var replay = await PostAsync(ownerClient, Bills, entry);
        Assert.Equal(id, replay.GetProperty("bill").GetProperty("id").GetGuid());

        var review = await PostAsync(ownerClient, $"{Bills}/{id}/resolve", new {
            revision = bill.GetProperty("revision").GetGuid(), note = "Supplier schedule explains the model price adjustment and monthly fee.",
            evidenceReference = "Supplier line schedule 001"
        });
        Assert.Equal("exceptionReviewed", review.GetProperty("bill").GetProperty("reviewStatus").GetString());

        factory.Books.InvoiceDate = invoiceDay;
        var erpPath = $"{Bills}/{id}/erpnext";
        var selection = new { documentName = "TEST-PINV-001" };
        using (var mismatch = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(other, HttpMethod.Post, erpPath, selection))
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        factory.Books.Supplier = "Example AI supplier";
        var partial = await PostAsync(other, erpPath, selection);
        Assert.Equal(250m, partial.GetProperty("erpOutstandingUsd").GetDecimal());
        Assert.Equal("partiallySettled", partial.GetProperty("erpPaymentStatus").GetString());
        factory.Books.Outstanding = 0;
        var settled = await PostAsync(other, erpPath, selection);
        Assert.Equal(0m, settled.GetProperty("erpOutstandingUsd").GetDecimal());
        Assert.Equal("settled", settled.GetProperty("erpPaymentStatus").GetString());
        using var correction = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(ownerClient, HttpMethod.Post,
            $"{Bills}/{id}/void", new { revision = review.GetProperty("bill").GetProperty("revision").GetGuid(),
                note = "Mistaken adjustment", evidenceReference = "Correction request" });
        Assert.Equal(HttpStatusCode.Conflict, correction.StatusCode);
        Assert.Equal(0, factory.Books.Writes);
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object payload)
    {
        using var result = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(client, HttpMethod.Post, path, payload);
        Assert.True(result.IsSuccessStatusCode, $"{path} returned {result.StatusCode}: {await result.Content.ReadAsStringAsync()}");
        return await result.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static void SeedReceipt(TaslimDbContext db, Guid user, Guid workspace, string account, DateOnly date, decimal cost)
    {
        var timestamp = date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc);
        var id = Guid.NewGuid();
        var job = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = workspace, CreatedByUserId = user,
            JobType = GenerationJobTypes.ResearchGenerate, Status = GenerationJobStatus.Succeeded, CreatedAt = timestamp };
        db.GenerationJobs.Add(job);
        db.GenerationProviderAttempts.Add(new GenerationProviderAttempt {
            Id = id, GenerationJobId = job.Id, JobConcurrencyToken = job.ConcurrencyToken,
            IdempotencyKey = $"attempt-{id:N}", FinalizationKey = $"final-{id:N}", AttemptNumber = 1,
            Provider = "openai", ProviderAccountKey = account, Model = "fixture-model", StartedAt = timestamp,
            CompletedAt = timestamp, Status = GenerationProviderAttemptStatus.Succeeded, ActualProviderCostKnown = true,
            ActualProviderCostUsd = cost, ProviderSpendReceiptVerified = true, ProviderSpendReceiptId = $"fixture-{id:N}",
            ProviderSpendReceiptCurrency = "USD", ProviderSpendReceiptKind = nameof(ProviderSpendReceiptKind.FinalCost),
            ProviderSpendReceiptSource = nameof(ProviderSpendReceiptSource.AuthenticatedProviderResponse),
            ProviderSpendReceiptVerifiedAt = timestamp, ProviderSpendReceiptDigest = new string('A', 64)
        });
    }

    private sealed class SupplierBooksFactory : GenerationJobsApiFactory
    {
        internal SupplierBooksHandler Books { get; } = new();
        protected override bool WorkerEnabled => false;
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("ProviderSpendReceipts:AccountScopes:openai", "test-account");
            builder.UseSetting("Finance:ErpNext:Enabled", "true");
            builder.UseSetting("Finance:ErpNext:Company", "TaslimAI test");
            builder.UseSetting("Finance:ErpNext:ProviderBillSuppliers:openai", "Example AI supplier");
            builder.UseSetting("Finance:ErpNext:ApiKey", "test-key");
            builder.UseSetting("Finance:ErpNext:ApiSecret", "test-secret");
            builder.ConfigureServices(services =>
                services.AddHttpClient<ErpNextDraftClient>().ConfigurePrimaryHttpMessageHandler(() => Books));
        }
    }

    private sealed class SupplierBooksHandler : HttpMessageHandler
    {
        internal string Supplier { get; set; } = "Unrelated supplier";
        internal decimal Outstanding { get; set; } = 250m;
        internal DateOnly InvoiceDate { get; set; }
        internal int Writes { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get) Writes++;
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            object data = path switch {
                "/api/v2/document/Company/TaslimAI test" => new { name = "TaslimAI test", default_currency = "USD" },
                "/api/v2/document/Purchase Invoice/TEST-PINV-001" => new {
                    name = "TEST-PINV-001", docstatus = 1, company = "TaslimAI test", supplier = Supplier,
                    bill_no = "TEST-INV-001", bill_date = InvoiceDate, currency = "USD", party_account_currency = "USD",
                    is_return = 0, grand_total = 1040m, base_grand_total = 1040m, disable_rounded_total = 1,
                    rounding_adjustment = 0m, outstanding_amount = Outstanding, status = Outstanding == 0 ? "Paid" : "Partly Paid"
                },
                _ => throw new InvalidOperationException($"Unexpected ERP request to {path}")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { data }) });
        }
    }
}
