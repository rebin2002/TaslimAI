using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Authorization;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Xunit;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class OwnerCapitalReportWorkflowTests
{
    private const string Route = "/api/admin/finance/reports/owner-capital";
    private const string Period = "?from=2025-03-01&to=2025-03-31";
    private const string Capital = "3100 - Owner Capital - TAI";
    private const string Draws = "3110 - Owner Drawings - TAI";

    [Fact]
    public async Task The_owner_can_reconcile_two_mapped_accounts_and_finance_staff_cannot_read_them()
    {
        using var factory = new CapitalFactory();
        using var owner = factory.CreateClient();
        using var staff = factory.CreateClient();
        using var guest = await staff.GetAsync(Route + Period);
        Assert.Equal(HttpStatusCode.Unauthorized, guest.StatusCode);
        var ownerId = await SignInOwnerAsync(factory, owner);
        var staffAccount = await RegisterAsync(staff, "capital-delegate@example.test");
        using (var scope = factory.Services.CreateScope())
        {
            await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, staffAccount.User.Email);
            var grants = scope.ServiceProvider.GetRequiredService<FinanceAccessService>();
            await grants.SetGrantAsync(staffAccount.User.Id, ownerId, new(true, true, true, false),
                FinanceCapabilities.None, CancellationToken.None);
        }
        using var forbidden = await staff.GetAsync(Route + Period);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(0, factory.Erp.RequestCount);

        using var permitted = await owner.GetAsync(Route + Period + "&company=Other&account=Unrelated&currency=IQD");
        Assert.Equal(HttpStatusCode.OK, permitted.StatusCode);
        Assert.True(permitted.Headers.CacheControl?.NoStore);
        var result = await permitted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("TaslimAI", result.GetProperty("company").GetString());
        Assert.Equal("USD", result.GetProperty("currency").GetString());
        Assert.Equal("2025-03-01", result.GetProperty("from").GetString());
        Assert.Equal("2025-03-31", result.GetProperty("to").GetString());
        Assert.True(result.GetProperty("hasEntries").GetBoolean());
        Assert.Equal(1, result.GetProperty("excludedFutureOpeningEntries").GetInt32());
        AssertTotals(result, "16000.00", "1500.00", "250.00", "40.00", "1290.00", "17290.00");
        var accounts = result.GetProperty("accounts").EnumerateArray().ToDictionary(x => x.GetProperty("account").GetString()!);
        Assert.Equal(2, accounts.Count);
        AssertTotals(accounts[Capital], "16000.00", "1500.00", "0.00", "40.00", "1540.00", "17540.00");
        AssertTotals(accounts[Draws], "0.00", "0.00", "250.00", "0.00", "-250.00", "-250.00");
        Assert.Equal("taslimai.frappe.cloud", new Uri(result.GetProperty("reportUrl").GetString()!).Host);
        Assert.DoesNotContain("synthetic-voucher-detail", result.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, factory.Erp.LedgerReads);
        var readsBeforeRevocation = factory.Erp.RequestCount;

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var account = (await users.FindByIdAsync(ownerId.ToString()))!;
            Assert.True((await users.RemoveFromRoleAsync(account, AdminPolicies.Role)).Succeeded);
        }
        using var revoked = await owner.GetAsync(Route + Period);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        Assert.Equal(readsBeforeRevocation, factory.Erp.RequestCount);
    }

    [Theory]
    [InlineData(false, false, "erpnext_disabled")]
    [InlineData(true, false, "erpnext_capital_accounts")]
    public async Task Missing_configuration_cannot_appear_as_zero_capital(bool connected, bool mapped, string code)
    {
        using var factory = new CapitalFactory(connected, mapped);
        using var owner = factory.CreateClient();
        await SignInOwnerAsync(factory, owner);
        using var response = await owner.GetAsync(Route + Period);
        await AssertUnavailableAsync(response, code);
        Assert.Equal(0, factory.Erp.LedgerReads);
    }

    [Fact]
    public async Task Empty_scoped_books_are_distinct_from_an_ERP_permission_failure()
    {
        using var factory = new CapitalFactory();
        using var owner = factory.CreateClient();
        await SignInOwnerAsync(factory, owner);
        factory.Erp.Empty = true;
        using var empty = await owner.GetAsync(Route + Period);
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        var report = await empty.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(report.GetProperty("hasEntries").GetBoolean());
        AssertTotals(report, "0.00", "0.00", "0.00", "0.00", "0.00", "0.00");
        var accounts = report.GetProperty("accounts").EnumerateArray().ToList();
        Assert.Equal(2, accounts.Count);
        Assert.All(accounts, x => Assert.False(x.GetProperty("hasEntries").GetBoolean()));

        factory.Erp.DenyLedger = true;
        using var denied = await owner.GetAsync(Route + Period);
        await AssertUnavailableAsync(denied, "erpnext_report_permission");
        Assert.Equal(2, factory.Erp.LedgerReads);
    }

    [Fact]
    public async Task Invalid_or_future_periods_are_rejected_before_ERP_is_called()
    {
        using var factory = new CapitalFactory();
        using var owner = factory.CreateClient();
        await SignInOwnerAsync(factory, owner);
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        foreach (var query in new[] { "", "?from=2025-03-01", "?from=invalid&to=2025-03-31",
            "?from=2025-04-01&to=2025-03-31", "?from=2024-01-01&to=2025-01-01",
            FormattableString.Invariant($"?from={tomorrow:yyyy-MM-dd}&to={tomorrow:yyyy-MM-dd}") })
        {
            using var rejected = await owner.GetAsync(Route + query);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        Assert.Equal(0, factory.Erp.RequestCount);
    }

    private static async Task<Guid> SignInOwnerAsync(CapitalFactory factory, HttpClient owner)
    {
        var auth = await RegisterAsync(owner, "capital-owner@example.test");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = auth.User.Id.ToString("D");
        using var scope = factory.Services.CreateScope();
        await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, auth.User.Email);
        return auth.User.Id;
    }

    private static void AssertTotals(JsonElement row, string opening, string credits, string debits,
        string adjustments, string movement, string closing)
    {
        Assert.Equal(opening, row.GetProperty("openingUsd").GetString());
        Assert.Equal(credits, row.GetProperty("creditsUsd").GetString());
        Assert.Equal(debits, row.GetProperty("debitsUsd").GetString());
        Assert.Equal(adjustments, row.GetProperty("adjustmentsUsd").GetString());
        Assert.Equal(movement, row.GetProperty("netMovementUsd").GetString());
        Assert.Equal(closing, row.GetProperty("closingUsd").GetString());
    }

    private static async Task AssertUnavailableAsync(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, error.GetProperty("error").GetProperty("code").GetString());
        Assert.False(error.TryGetProperty("closingUsd", out _));
        Assert.DoesNotContain(CapitalErp.PrivateError, error.GetRawText(), StringComparison.Ordinal);
    }

    private sealed class CapitalFactory(bool connected = true, bool mapped = true) : GenerationJobsApiFactory
    {
        protected override bool WorkerEnabled => false;
        internal CapitalErp Erp { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Finance:ErpNext:Enabled", connected ? "true" : "false");
            builder.UseSetting("Finance:ErpNext:Company", "TaslimAI");
            builder.UseSetting("Finance:ErpNext:ApiKey", "synthetic-capital-key");
            builder.UseSetting("Finance:ErpNext:ApiSecret", "synthetic-capital-secret");
            if (mapped)
            {
                builder.UseSetting("Finance:ErpNext:OwnerCapitalAccounts:0", Capital);
                builder.UseSetting("Finance:ErpNext:OwnerCapitalAccounts:1", Draws);
            }
            builder.ConfigureServices(services => services.AddHttpClient<ErpNextDraftClient>()
                .ConfigurePrimaryHttpMessageHandler(() => Erp));
        }
    }

    private sealed class CapitalErp : HttpMessageHandler
    {
        internal const string PrivateError = "sensitive-upstream-access-details";
        internal bool Empty { get; set; }
        internal bool DenyLedger { get; set; }
        internal int RequestCount { get; private set; }
        internal int LedgerReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("taslimai.frappe.cloud", request.RequestUri!.Host);
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            if (path == "/api/v2/document/Company/TaslimAI")
                return Reply(new { data = new { name = "TaslimAI", default_currency = "USD" } });
            const string accountPath = "/api/v2/document/Account/";
            if (path.StartsWith(accountPath, StringComparison.Ordinal))
            {
                var name = path[accountPath.Length..];
                Assert.Contains(name, new[] { Capital, Draws });
                return Reply(new { data = new { name, company = "TaslimAI", account_currency = "USD",
                    root_type = "Equity", report_type = "Balance Sheet", is_group = 0, disabled = 0 } });
            }
            Assert.Equal("/api/method/frappe.desk.query_report.run", path);
            LedgerReads++;
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            Assert.Equal("General Ledger", query["report_name"].ToString());
            using var parsed = JsonDocument.Parse(query["filters"].ToString());
            var filters = parsed.RootElement;
            Assert.Equal("TaslimAI", filters.GetProperty("company").GetString());
            Assert.Equal("2025-03-31", filters.GetProperty("to_date").GetString());
            Assert.Equal(new[] { Capital, Draws }, filters.GetProperty("account").EnumerateArray().Select(a => a.GetString()).Order());
            if (DenyLedger)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(PrivateError) });
            if (Empty) return Reply(CapitalLedgerFixture.Report());
            return Reply(CapitalLedgerFixture.Report(
                CapitalLedgerFixture.Entry("synthetic-voucher-detail-1", Capital, "2025-02-28", 0, 16000),
                CapitalLedgerFixture.Entry("synthetic-voucher-detail-2", Capital, "2025-03-01", 0, 40, opening: true),
                CapitalLedgerFixture.Entry("synthetic-voucher-detail-3", Capital, "2025-03-30", 0, 1500),
                CapitalLedgerFixture.Entry("synthetic-voucher-detail-4", Draws, "2025-03-31", 250, 0),
                CapitalLedgerFixture.Entry("synthetic-voucher-detail-5", Capital, "2025-04-01", 0, 5000, opening: true)));
        }

        private static Task<HttpResponseMessage> Reply(object body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
    }
}
