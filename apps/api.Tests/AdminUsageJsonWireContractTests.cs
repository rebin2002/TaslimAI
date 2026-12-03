using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class AdminUsageJsonWireContractTests
{
    [Fact]
    public async Task Admin_usage_http_json_preserves_signed_charge_and_positive_credit_as_exact_strings()
    {
        const decimal magnitude = 1_000_000_000.00000001m;
        var workspaceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var transactionId = Guid.NewGuid();
        var transaction = new AdminUsageTransactionDto(
            transactionId,
            new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc),
            null,
            workspaceId,
            "Wire contract workspace",
            userId,
            "wire-user@example.test",
            "Wire Contract User",
            null,
            null,
            null,
            "Image",
            "Refunded",
            "mock",
            "test-image",
            125,
            2,
            250,
            null,
            null,
            321,
            null,
            0.01m,
            true,
            -magnitude,
            2_000_000_000.00000002m,
            3_000_000_000.00000003m,
            true,
            magnitude,
            "USD",
            "Actual",
            "wire-v1",
            null,
            null,
            null,
            null,
            false,
            null,
            null);
        var report = new AdminUsageReportDto(
            new AdminUsageSummaryDto(
                new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc),
                1,
                0,
                0,
                0,
                1,
                magnitude,
                -magnitude,
                0.00000001m,
                0,
                1,
                magnitude,
                "USD"),
            new AdminUsageBreakdownsDto(
                [new AdminUsageFeatureBreakdownDto("Image", 1, 1, 0, 0, magnitude, -magnitude)],
                [new AdminUsageDailyBreakdownDto(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), 1, magnitude, -magnitude)],
                [new AdminUsageWorkspaceBreakdownDto(workspaceId, "Wire contract workspace", 1, magnitude, -magnitude)],
                [new AdminUsageUserBreakdownDto(userId, "wire-user@example.test", "Wire Contract User", 1, magnitude, -magnitude)],
                [new AdminUsageStatusBreakdownDto("Refunded", 1, 0, 0, 0, magnitude, -magnitude)]),
            new AdminUsageTransactionListDto([transaction], 1, 20, 1, 1));

        using var factory = new AdminUsageWireApiFactory(report, transaction);
        using var client = factory.CreateClient();
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        var email = $"admin-usage-wire-{Guid.NewGuid():N}@example.test";
        await RegisterAdministratorAccount(client, email);
        await GrantAdminUsageRole(factory, email);

        using var response = await client.GetAsync("/api/admin/usage/report?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var summary = payload.RootElement.GetProperty("summary");
        Assert.Equal(JsonValueKind.String, summary.GetProperty("totalProviderCostUsdExact").ValueKind);
        Assert.Equal("1000000000.00000001", summary.GetProperty("totalProviderCostUsdExact").GetString());
        Assert.Equal("0.00000001", summary.GetProperty("pendingEstimatedProviderCostUsdExact").GetString());
        Assert.Equal(JsonValueKind.String, summary.GetProperty("totalCustomerChargesUsdExact").ValueKind);
        Assert.Equal("-1000000000.00000001", summary.GetProperty("totalCustomerChargesUsdExact").GetString());
        Assert.Equal(JsonValueKind.Number, summary.GetProperty("totalCustomerChargesUsd").ValueKind);
        Assert.Equal(-magnitude, summary.GetProperty("totalCustomerChargesUsd").GetDecimal());
        Assert.Equal(JsonValueKind.String, summary.GetProperty("excessReversedAmountUsdExact").ValueKind);
        Assert.Equal("1000000000.00000001", summary.GetProperty("excessReversedAmountUsdExact").GetString());
        Assert.Equal("1000000000.00000001", summary.GetProperty("excessReversedAmountUsd").GetDecimal().ToString("F8", System.Globalization.CultureInfo.InvariantCulture));

        var feature = payload.RootElement.GetProperty("breakdowns").GetProperty("byFeature")[0];
        Assert.Equal(JsonValueKind.String, feature.GetProperty("providerCostUsdExact").ValueKind);
        Assert.Equal("1000000000.00000001", feature.GetProperty("providerCostUsdExact").GetString());
        var item = payload.RootElement.GetProperty("transactions").GetProperty("items")[0];
        Assert.Equal(JsonValueKind.String, item.GetProperty("providerCostUsdExact").ValueKind);
        Assert.Equal("0.01000000", item.GetProperty("providerCostUsdExact").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("estimatedProviderCostUsdExact").ValueKind);
        Assert.Equal("-1000000000.00000001", item.GetProperty("chargedAmountExact").GetString());
        Assert.Equal("2000000000.00000002", item.GetProperty("grossChargedAmountExact").GetString());
        Assert.Equal("3000000000.00000003", item.GetProperty("reversedAmountExact").GetString());
        Assert.Equal("1000000000.00000001", item.GetProperty("excessReversedAmountExact").GetString());
        Assert.Equal(JsonValueKind.Number, item.GetProperty("chargedAmount").ValueKind);
        Assert.Equal(-magnitude, item.GetProperty("chargedAmount").GetDecimal());
    }

    private static async Task RegisterAdministratorAccount(HttpClient client, string email)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(new
        {
            displayName = "Wire Contract Administrator",
            email,
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task GrantAdminUsageRole(WebApplicationFactory<Program> factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        if (!await roles.RoleExistsAsync(AdminPolicies.Role))
            Assert.True((await roles.CreateAsync(new IdentityRole<Guid>(AdminPolicies.Role))).Succeeded);
        var user = await users.FindByEmailAsync(email);
        Assert.NotNull(user);
        Assert.True((await users.AddToRoleAsync(user!, AdminPolicies.Role)).Succeeded);
    }

    private sealed class AdminUsageWireApiFactory(AdminUsageReportDto report, AdminUsageTransactionDto transaction) : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection connection = new("DataSource=:memory:");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            connection.Open();
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddSingleton(connection);
                services.AddDbContext<TaslimDbContext>(options => options.UseSqlite(connection));
                services.RemoveAll<IAdminUsageService>();
                services.AddSingleton<IAdminUsageService>(new FixedAdminUsageService(report, transaction));
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) connection.Dispose();
        }
    }

    private sealed class FixedAdminUsageService(AdminUsageReportDto report, AdminUsageTransactionDto transaction) : IAdminUsageService
    {
        public Task<AdminUsageReportDto> GetReportAsync(AdminUsageFilter filter, CancellationToken cancellationToken = default)
            => Task.FromResult(report);

        public Task<AdminUsageTransactionDto?> GetTransactionAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(id == transaction.Id ? transaction : null);

        public Task<AdminCreditLedgerAttributionReviewReportDto> GetCreditLedgerAttributionReviewAsync(
            AdminCreditLedgerAttributionReviewFilter filter, CancellationToken cancellationToken = default)
            => Task.FromResult(new AdminCreditLedgerAttributionReviewReportDto(
                Array.Empty<AdminCreditLedgerAttributionReviewItemDto>(), filter.Page, filter.PageSize, 0, 0));
    }
}
