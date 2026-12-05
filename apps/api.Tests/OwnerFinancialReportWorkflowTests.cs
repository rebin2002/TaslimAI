using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Authorization;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Xunit;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class OwnerFinancialReportWorkflowTests
{
    private const string Path = "/api/admin/finance/reports/profit-and-loss";
    private const string Period = "?from=2025-03-01&to=2025-03-31";

    [Fact]
    public async Task Only_the_active_confirmed_owner_can_read_a_report_and_revocation_applies_immediately()
    {
        using var factory = new ReportFactory();
        using var owner = factory.CreateClient();
        using var staff = factory.CreateClient();
        using var guest = factory.CreateClient();
        using var anonymous = await guest.GetAsync(Path + Period);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var ownerAccount = await RegisterAsync(owner, "pnl-owner@example.test");
        var staffAccount = await RegisterAsync(staff, "pnl-staff@example.test");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = ownerAccount.User.Id.ToString("D");
        using (var scope = factory.Services.CreateScope())
        {
            await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, staffAccount.User.Email);
            var permissions = scope.ServiceProvider.GetRequiredService<FinanceAccessService>();
            await permissions.SetGrantAsync(staffAccount.User.Id, ownerAccount.User.Id, new(true, true, true, false),
                FinanceCapabilities.None, CancellationToken.None);
        }
        using var beforeConfirmation = await owner.GetAsync(Path + Period);
        Assert.Equal(HttpStatusCode.Forbidden, beforeConfirmation.StatusCode);
        using var delegated = await staff.GetAsync(Path + Period);
        Assert.Equal(HttpStatusCode.Forbidden, delegated.StatusCode);
        Assert.Equal(0, factory.Frappe.Requests);

        using (var scope = factory.Services.CreateScope())
            await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, ownerAccount.User.Email);
        using var result = await owner.GetAsync(Path + Period + "&company=Unrelated&currency=IQD");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.True(result.Headers.CacheControl?.NoStore);
        var report = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("TaslimAI", report.GetProperty("company").GetString());
        Assert.Equal("USD", report.GetProperty("currency").GetString());
        Assert.Equal("2025-03-01", report.GetProperty("from").GetString());
        Assert.Equal("2025-03-31", report.GetProperty("to").GetString());
        Assert.True(report.GetProperty("hasActivity").GetBoolean());
        Assert.Equal("125.00", report.GetProperty("incomeUsd").GetString());
        Assert.Equal("150.00", report.GetProperty("expenseUsd").GetString());
        Assert.Equal("-25.00", report.GetProperty("netProfitUsd").GetString());
        var month = Assert.Single(report.GetProperty("months").EnumerateArray());
        Assert.Equal("2025-03", month.GetProperty("month").GetString());
        Assert.Equal("-25.00", month.GetProperty("netProfitUsd").GetString());
        var beforeRevoke = factory.Frappe.Requests;
        Assert.Equal(2, beforeRevoke);

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByIdAsync(ownerAccount.User.Id.ToString()))!;
            Assert.True((await users.RemoveFromRoleAsync(user, AdminPolicies.Role)).Succeeded);
        }
        using var revoked = await owner.GetAsync(Path + Period);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        Assert.Equal(beforeRevoke, factory.Frappe.Requests);

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByIdAsync(ownerAccount.User.Id.ToString()))!;
            Assert.True((await users.AddToRoleAsync(user, AdminPolicies.Role)).Succeeded);
            user.IsActive = false;
            Assert.True((await users.UpdateAsync(user)).Succeeded);
        }
        using var suspended = await owner.GetAsync(Path + Period);
        Assert.Contains(suspended.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.Equal(beforeRevoke, factory.Frappe.Requests);
    }

    [Fact]
    public async Task Empty_ERP_period_and_ERP_failure_are_distinct_and_omit_upstream_details()
    {
        using var factory = new ReportFactory();
        using var owner = factory.CreateClient();
        await ConfigureOwnerAsync(factory, owner);
        factory.Frappe.Empty = true;

        using var empty = await owner.GetAsync(Path + Period);
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.True(empty.Headers.CacheControl?.NoStore);
        var body = await empty.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("hasActivity").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("incomeUsd").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("expenseUsd").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("netProfitUsd").ValueKind);
        Assert.Empty(body.GetProperty("months").EnumerateArray());

        factory.Frappe.Fail = true;
        using var failed = await owner.GetAsync(Path + Period);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.True(failed.Headers.CacheControl?.NoStore);
        var text = await failed.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ReportFrappe.UpstreamOnly, text, StringComparison.Ordinal);
        using var error = JsonDocument.Parse(text);
        Assert.Equal("erpnext_unavailable", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.False(error.RootElement.TryGetProperty("incomeUsd", out _));
    }

    [Fact]
    public async Task Invalid_periods_are_rejected_before_contacting_ERP()
    {
        using var factory = new ReportFactory();
        using var owner = factory.CreateClient();
        await ConfigureOwnerAsync(factory, owner);
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        foreach (var query in new[]
        {
            "", "?from=2025-03-01", "?to=2025-03-31", "?from=invalid&to=2025-03-31",
            "?from=2025-04-01&to=2025-03-31", "?from=2024-01-01&to=2025-01-01",
            FormattableString.Invariant($"?from={tomorrow:yyyy-MM-dd}&to={tomorrow:yyyy-MM-dd}")
        })
        {
            using var rejected = await owner.GetAsync(Path + query);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        Assert.Equal(0, factory.Frappe.Requests);
    }

    private static async Task ConfigureOwnerAsync(ReportFactory factory, HttpClient owner)
    {
        var account = await RegisterAsync(owner, "pnl-fixture-owner@example.test");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = account.User.Id.ToString("D");
        using var scope = factory.Services.CreateScope();
        await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, account.User.Email);
    }

    private sealed class ReportFactory : GenerationJobsApiFactory
    {
        protected override bool WorkerEnabled => false;
        internal ReportFrappe Frappe { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Finance:ErpNext:Enabled", "true");
            builder.UseSetting("Finance:ErpNext:Company", "TaslimAI");
            builder.UseSetting("Finance:ErpNext:ApiKey", "report-fixture-key");
            builder.UseSetting("Finance:ErpNext:ApiSecret", "report-fixture-secret");
            builder.ConfigureServices(services => services.AddHttpClient<ErpNextDraftClient>()
                .ConfigurePrimaryHttpMessageHandler(() => Frappe));
        }
    }

    private sealed class ReportFrappe : HttpMessageHandler
    {
        internal const string UpstreamOnly = "sensitive-upstream-error-fixture";
        internal bool Empty { get; set; }
        internal bool Fail { get; set; }
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("taslimai.frappe.cloud", request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath == "/api/v2/document/Company/TaslimAI")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { data = new { name = "TaslimAI", default_currency = "USD" } })
                });
            Assert.Equal("/api/method/frappe.desk.query_report.run", request.RequestUri.AbsolutePath);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
            using var filters = JsonDocument.Parse(query["filters"].ToString());
            Assert.Equal("TaslimAI", filters.RootElement.GetProperty("company").GetString());
            if (Fail)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    { Content = new StringContent(UpstreamOnly) });
            var native = ProfitAndLossErpFixture.Report(new(2025, 3, 1), new(2025, 3, 31),
                Empty ? null : [125m], Empty ? null : [150m]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(native) });
        }
    }
}
