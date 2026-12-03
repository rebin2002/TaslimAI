using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class AdminUsageTests : IClassFixture<TaslimApiFactory>
{
    private readonly TaslimApiFactory factory;

    public AdminUsageTests(TaslimApiFactory factory)
    {
        this.factory = factory;
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Admin_report_is_available_to_role_members_and_contains_internal_cost_fields()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Accounting Administrator");
        await AddAdminRole(auth.User.Email!);
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var send = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new { content = "Accounting report", requestId = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.OK, send.StatusCode);

        var reportResponse = await client.GetAsync("/api/admin/usage/report?page=1&pageSize=20");
        Assert.True(reportResponse.IsSuccessStatusCode, await reportResponse.Content.ReadAsStringAsync());
        var report = await reportResponse.Content.ReadFromJsonAsync<AdminUsageReportDto>();
        Assert.NotNull(report);
        Assert.True(report.Summary.TransactionCount >= 1);
        Assert.Contains(report.Breakdowns.ByFeature, item => item.Feature == "Chat");
        Assert.NotEmpty(report.Transactions.Items);
        Assert.Equal("mock", report.Transactions.Items[0].Provider);
        Assert.Equal(UsageCostBasis.Estimated, report.Transactions.Items[0].CostBasis);
        Assert.NotNull(report.Transactions.Items[0].PricingVersion);
        Assert.NotNull(report.Transactions.Items[0].PricingSnapshotJson);
        Assert.Equal("USD", report.Summary.Currency);

        var inspected = await client.GetFromJsonAsync<AdminUsageTransactionDto>($"/api/admin/usage/transactions/{report.Transactions.Items[0].Id}");
        Assert.NotNull(inspected);
        Assert.Equal(report.Transactions.Items[0].PricingVersion, inspected!.PricingVersion);
        Assert.Equal(report.Transactions.Items[0].CostBasis, inspected.CostBasis);

        var boundedResponse = await client.GetAsync("/api/admin/usage/report?page=2147483647&pageSize=2147483647");
        Assert.True(boundedResponse.IsSuccessStatusCode, await boundedResponse.Content.ReadAsStringAsync());
        var boundedReport = await boundedResponse.Content.ReadFromJsonAsync<AdminUsageReportDto>();
        Assert.NotNull(boundedReport);
        Assert.Equal(Taslim.Api.Infrastructure.ApiPagination.MaxPage, boundedReport!.Transactions.Page);
        Assert.Equal(Taslim.Api.Infrastructure.ApiPagination.MaxPageSize, boundedReport.Transactions.PageSize);
        Assert.Empty(boundedReport.Transactions.Items);
    }

    [Fact]
    public async Task Over_reversed_usage_reconciles_customer_and_admin_net_while_preserving_audit_amounts()
    {
        using var customer = factory.CreateClient();
        var auth = await Register(customer, "Refunded Usage Customer");
        var workspaceId = auth.PersonalWorkspace.Id;
        var transactionId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.UsageTransactions.Add(new UsageTransaction
        {
            Id = transactionId,
            WorkspaceId = workspaceId,
            UserId = auth.User.Id,
            RequestId = $"audit-{transactionId:N}",
            Feature = UsageFeature.Image,
            Status = UsageTransactionStatus.Refunded,
            ChargedAmount = 1m,
            ReversedAmount = 2m,
            CreatedAt = DateTime.UtcNow,
        });
        db.CreditLedgerEntries.Add(new CreditLedgerEntry
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Type = CreditLedgerEntryType.Grant,
            Amount = 17,
            IdempotencyKey = $"test-grant-{transactionId:N}",
            Reason = "Synthetic test grant",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var credits = db.CreditLedgerEntries.AsNoTracking().Where(entry => entry.WorkspaceId == workspaceId)
            .OrderBy(entry => entry.Id).Select(entry => new { entry.Id, entry.Type, entry.Amount });
        var originalCredits = await credits.ToArrayAsync();

        var customerRoute = $"/api/workspaces/{workspaceId}/usage";
        var history = await customer.GetFromJsonAsync<JsonElement>(customerRoute);
        var row = Assert.Single(history.GetProperty("items").EnumerateArray());
        Assert.Equal("Refunded", row.GetProperty("status").GetString());
        Assert.Equal(-1m, row.GetProperty("chargedAmount").GetDecimal());
        Assert.Equal(1m, row.GetProperty("reversalCreditAmount").GetDecimal());
        Assert.False(row.TryGetProperty("grossChargedAmount", out _));
        Assert.False(row.TryGetProperty("reversedAmount", out _));
        var customerSummary = await customer.GetFromJsonAsync<UsageSummaryDto>($"{customerRoute}/summary");
        Assert.Equal(-1m, customerSummary!.CustomerChargedAmount);
        Assert.Equal(1m, customerSummary.ReversalCreditAmount);

        var detailRoute = $"/api/admin/usage/transactions/{transactionId}";
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.GetAsync(detailRoute)).StatusCode);
        using var admin = factory.CreateClient();
        var adminAuth = await Register(admin, "Refund Audit Admin");
        await AddAdminRole(adminAuth.User.Email!);
        var detail = await admin.GetFromJsonAsync<AdminUsageTransactionDto>(detailRoute);
        Assert.NotNull(detail);
        Assert.Equal(-1m, detail.ChargedAmount);
        Assert.Equal(1m, detail.GrossChargedAmount);
        Assert.Equal(2m, detail.ReversedAmount);
        Assert.True(detail.IsOverReversed);
        Assert.Equal(1m, detail.ExcessReversedAmount);
        Assert.False(detail.IsAnomalous);
        Assert.Null(detail.AnomalyCode);
        var report = await admin.GetFromJsonAsync<AdminUsageReportDto>($"/api/admin/usage/report?workspaceId={workspaceId}");
        Assert.NotNull(report);
        Assert.Equal(-1m, report.Summary.TotalCustomerChargesUsd);
        Assert.Equal(1, report.Summary.OverReversedTransactionCount);
        Assert.Equal(1m, report.Summary.ExcessReversedAmountUsd);
        Assert.Equal(-1m, Assert.Single(report.Breakdowns.ByFeature).CustomerChargesUsd);
        Assert.Equal(-1m, Assert.Single(report.Breakdowns.ByDay).CustomerChargesUsd);
        Assert.Equal(-1m, Assert.Single(report.Breakdowns.ByWorkspace).CustomerChargesUsd);
        Assert.Equal(-1m, Assert.Single(report.Breakdowns.ByUser).CustomerChargesUsd);
        Assert.Equal(-1m, Assert.Single(report.Breakdowns.ByStatus).CustomerChargesUsd);
        Assert.Equal(detail, Assert.Single(report.Transactions.Items));

        Assert.Equal(originalCredits, await credits.ToArrayAsync());
        var stored = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == transactionId);
        Assert.Equal(1m, stored.ChargedAmount);
        Assert.Equal(2m, stored.ReversedAmount);
    }

    [Fact]
    public async Task Normal_usage_response_does_not_expose_provider_cost()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Accounting Customer");
        var summaryResponse = await client.GetAsync($"/api/workspaces/{auth.PersonalWorkspace.Id}/usage/summary");
        var summaryJson = JsonDocument.Parse(await summaryResponse.Content.ReadAsStringAsync());
        Assert.DoesNotContain(summaryJson.RootElement.EnumerateObject(), property => property.NameEquals("providerCostUsd"));
        Assert.DoesNotContain(summaryJson.RootElement.EnumerateObject(), property => property.NameEquals("provider"));
        Assert.DoesNotContain(summaryJson.RootElement.EnumerateObject(), property => property.NameEquals("model"));
        Assert.DoesNotContain(summaryJson.RootElement.EnumerateObject(), property => property.NameEquals("pricingVersion"));

        var historyResponse = await client.GetAsync($"/api/workspaces/{auth.PersonalWorkspace.Id}/usage?page=1&pageSize=10");
        var historyJson = JsonDocument.Parse(await historyResponse.Content.ReadAsStringAsync());
        Assert.DoesNotContain(historyJson.RootElement.GetProperty("items").EnumerateArray(), item => item.TryGetProperty("providerCostUsd", out _));
        Assert.DoesNotContain(historyJson.RootElement.GetProperty("items").EnumerateArray(), item => item.TryGetProperty("provider", out _));
        Assert.DoesNotContain(historyJson.RootElement.GetProperty("items").EnumerateArray(), item => item.TryGetProperty("pricingSnapshotJson", out _));
    }

    [Fact]
    public async Task Non_admin_and_unauthenticated_users_cannot_read_admin_usage()
    {
        using var customer = factory.CreateClient();
        await Register(customer, "Accounting Customer Without Role");
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.GetAsync("/api/admin/usage/summary")).StatusCode);

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/usage/summary")).StatusCode);
    }

    [Fact]
    public async Task Unconfirmed_configured_bootstrap_email_does_not_grant_admin_access()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Unconfirmed Bootstrap Candidate");
        var email = auth.User.Email!;

        using var scope = factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByEmailAsync(email);
        Assert.NotNull(user);
        Assert.False(user!.EmailConfirmed);

        try
        {
            await BootstrapAsync(scope.ServiceProvider, email);
            using var response = await client.GetAsync("/api/admin/usage/summary");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.False(await userManager.IsInRoleAsync(user, AdminPolicies.Role));
        }
        finally
        {
            if (await userManager.IsInRoleAsync(user, AdminPolicies.Role))
                await userManager.RemoveFromRoleAsync(user, AdminPolicies.Role);
        }
    }

    [Fact]
    public async Task Existing_unconfirmed_role_member_keeps_ordinary_access_and_has_no_admin_capability()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Legacy Administrator");
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var user = await users.FindByIdAsync(auth.User.Id.ToString());
        Assert.NotNull(user);
        Assert.False(user.EmailConfirmed);
        if (!await roles.RoleExistsAsync(AdminPolicies.Role))
            Assert.True((await roles.CreateAsync(new IdentityRole<Guid>(AdminPolicies.Role))).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, AdminPolicies.Role)).Succeeded);

        await BootstrapAsync(scope.ServiceProvider, auth.User.Email!);

        Assert.True(await users.IsInRoleAsync(user, AdminPolicies.Role));
        var current = await client.GetFromJsonAsync<AuthResponse>("/api/auth/me");
        Assert.NotNull(current);
        Assert.False(current.User.IsAdmin);
        using var report = await client.GetAsync("/api/admin/usage/summary");
        Assert.Equal(HttpStatusCode.Forbidden, report.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmed_account_receives_admin_access_only_when_designated(bool designated)
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Verified Bootstrap Candidate");
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(auth.User.Id.ToString());
        Assert.NotNull(user);
        await AdminTestUsers.ConfirmEmailAsync(users, user);

        await BootstrapAsync(scope.ServiceProvider, designated ? auth.User.Email! : "other@example.invalid");

        Assert.Equal(designated, await users.IsInRoleAsync(user, AdminPolicies.Role));
        var current = await client.GetFromJsonAsync<AuthResponse>("/api/auth/me");
        Assert.NotNull(current);
        Assert.Equal(designated, current.User.IsAdmin);
        using var report = await client.GetAsync("/api/admin/usage/summary");
        Assert.Equal(designated ? HttpStatusCode.OK : HttpStatusCode.Forbidden, report.StatusCode);
    }

    [Fact]
    public async Task Existing_user_can_login_after_administrator_role_assignment()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Accounting Administrator Login");
        await AddAdminRole(auth.User.Email!);
        await Logout(client);

        var login = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/login", new
        {
            email = auth.User.Email,
            password = "StrongPassword!123",
        });

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Cancelled_usage_has_explicit_cancelled_state_and_zero_charge()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Accounting Cancellation");
        using var scope = factory.Services.CreateScope();
        var ledger = scope.ServiceProvider.GetRequiredService<IUsageLedgerService>();
        var transaction = await ledger.GetOrCreatePendingAsync(auth.PersonalWorkspace.Id, auth.User.Id, null, null, $"cancel-{Guid.NewGuid():N}", UsageFeature.Image);
        await ledger.CancelAsync(transaction, "IMAGE_CANCELLED");

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var saved = await db.UsageTransactions.SingleAsync(item => item.Id == transaction.Id);
        Assert.Equal(UsageTransactionStatus.Cancelled, saved.Status);
        Assert.Equal(0m, saved.ProviderCostUsd);
        Assert.Equal(0m, saved.ChargedAmount);
        Assert.Equal("IMAGE_CANCELLED", saved.FailureCode);
    }

    private async Task<AuthResponse> Register(HttpClient client, string displayName)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"admin-usage-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static Task BootstrapAsync(IServiceProvider services, string email)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Admin:BootstrapEmails:0"] = email })
            .Build();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(AdminRoleBootstrapper));
        return AdminRoleBootstrapper.EnsureConfiguredAdministratorsAsync(services, configuration, logger);
    }

    private async Task AddAdminRole(string email)
    {
        using var scope = factory.Services.CreateScope();
        await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, email);
    }

    private static async Task Logout(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
    }

    private static async Task<ConversationDto> CreateConversation(HttpClient client, Guid workspaceId)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, $"/api/workspaces/{workspaceId}/conversations", new { });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ConversationDto>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}
