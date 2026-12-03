using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Controllers;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class AdminUsageExactAmountResponseTests
{
    [Fact]
    public async Task Admin_report_and_transaction_response_preserve_eight_decimal_amounts_as_strings()
    {
        const decimal highMagnitude = 1_000_000_000.00000001m;
        var workspaceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var transactionId = Guid.NewGuid();
        var transaction = new AdminUsageTransactionDto(
            transactionId,
            new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc),
            null,
            workspaceId,
            "Exactness workspace",
            userId,
            "user@example.test",
            "Exactness user",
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
            highMagnitude,
            2_000_000_000.00000002m,
            true,
            -highMagnitude,
            2_000_000_000.00000002m,
            3_000_000_000.00000003m,
            true,
            highMagnitude,
            "USD",
            "Actual",
            "pricing-v1",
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
                2_000_000_000.00000002m,
                -highMagnitude,
                highMagnitude,
                0,
                1,
                highMagnitude,
                "USD"),
            new AdminUsageBreakdownsDto(
                new[] { new AdminUsageFeatureBreakdownDto("Image", 1, 0, 0, 0, highMagnitude, -highMagnitude) },
                new[] { new AdminUsageDailyBreakdownDto(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), 1, 2_000_000_000.00000002m, -highMagnitude) },
                new[] { new AdminUsageWorkspaceBreakdownDto(workspaceId, "Exactness workspace", 1, 3_000_000_000.00000003m, -highMagnitude) },
                new[] { new AdminUsageUserBreakdownDto(userId, "user@example.test", "Exactness user", 1, highMagnitude, -highMagnitude) },
                new[] { new AdminUsageStatusBreakdownDto("Refunded", 1, 0, 0, 0, 2_000_000_000.00000002m, -highMagnitude) }),
            new AdminUsageTransactionListDto(new[] { transaction }, 1, 20, 1, 1));
        var service = new StubAdminUsageService(report, transaction);
        var controller = new AdminUsageController(service);

        var reportResult = await controller.Report(new AdminUsageQuery { WorkspaceId = workspaceId, UserId = userId, Page = 1, PageSize = 20 }, CancellationToken.None);
        var reportJson = Assert.IsType<JsonObject>(Assert.IsType<OkObjectResult>(reportResult.Result).Value);
        var summaryJson = reportJson["summary"]!.AsObject();
        Assert.Equal("2000000000.00000002", summaryJson["totalProviderCostUsdExact"]!.GetValue<string>());
        Assert.Equal("-1000000000.00000001", summaryJson["totalCustomerChargesUsdExact"]!.GetValue<string>());
        Assert.Equal("1000000000.00000001", summaryJson["pendingEstimatedProviderCostUsdExact"]!.GetValue<string>());
        Assert.Equal("1000000000.00000001", summaryJson["excessReversedAmountUsdExact"]!.GetValue<string>());
        Assert.Equal(-highMagnitude, summaryJson["totalCustomerChargesUsd"]!.GetValue<decimal>());
        Assert.Equal(1, summaryJson["transactionCount"]!.GetValue<int>());
        Assert.Equal(1, summaryJson["overReversedTransactionCount"]!.GetValue<int>());
        Assert.Equal(workspaceId, service.LastFilter!.WorkspaceId);
        Assert.Equal(userId, service.LastFilter.UserId);

        var featureJson = reportJson["breakdowns"]!["byFeature"]!.AsArray()[0]!.AsObject();
        Assert.Equal("1000000000.00000001", featureJson["providerCostUsdExact"]!.GetValue<string>());
        Assert.Equal("-1000000000.00000001", featureJson["customerChargesUsdExact"]!.GetValue<string>());
        Assert.Equal("2000000000.00000002", reportJson["breakdowns"]!["byDay"]![0]!["providerCostUsdExact"]!.GetValue<string>());
        Assert.Equal("3000000000.00000003", reportJson["breakdowns"]!["byWorkspace"]![0]!["providerCostUsdExact"]!.GetValue<string>());
        Assert.Equal("1000000000.00000001", reportJson["breakdowns"]!["byUser"]![0]!["providerCostUsdExact"]!.GetValue<string>());
        Assert.Equal("2000000000.00000002", reportJson["breakdowns"]!["byStatus"]![0]!["providerCostUsdExact"]!.GetValue<string>());
        var transactionJson = reportJson["transactions"]!["items"]!.AsArray()[0]!.AsObject();
        Assert.Equal("1000000000.00000001", transactionJson["estimatedProviderCostUsdExact"]!.GetValue<string>());
        Assert.Equal("2000000000.00000002", transactionJson["providerCostUsdExact"]!.GetValue<string>());
        Assert.Equal("-1000000000.00000001", transactionJson["chargedAmountExact"]!.GetValue<string>());
        Assert.Equal("2000000000.00000002", transactionJson["grossChargedAmountExact"]!.GetValue<string>());
        Assert.Equal("3000000000.00000003", transactionJson["reversedAmountExact"]!.GetValue<string>());
        Assert.Equal("1000000000.00000001", transactionJson["excessReversedAmountExact"]!.GetValue<string>());
        Assert.Equal(125, transactionJson["inputTokens"]!.GetValue<int>());
        Assert.Equal(250, transactionJson["outputTokens"]!.GetValue<int>());
        Assert.Equal(1, reportJson["transactions"]!["totalCount"]!.GetValue<int>());

        var detailResult = await controller.Transaction(transactionId, CancellationToken.None);
        var detailJson = Assert.IsType<JsonObject>(Assert.IsType<OkObjectResult>(detailResult.Result).Value);
        Assert.Equal("-1000000000.00000001", detailJson["chargedAmountExact"]!.GetValue<string>());
        Assert.Equal("1000000000.00000001", detailJson["excessReversedAmountExact"]!.GetValue<string>());

        var authorization = typeof(AdminUsageController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorization);
        Assert.Equal(AdminPolicies.Usage, authorization!.Policy);
    }

    private sealed class StubAdminUsageService(AdminUsageReportDto report, AdminUsageTransactionDto transaction) : IAdminUsageService
    {
        public AdminUsageFilter? LastFilter { get; private set; }

        public Task<AdminUsageReportDto> GetReportAsync(AdminUsageFilter filter, CancellationToken cancellationToken = default)
        {
            LastFilter = filter;
            return Task.FromResult(report);
        }

        public Task<AdminUsageTransactionDto?> GetTransactionAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(id == transaction.Id ? transaction : null);

        public Task<AdminCreditLedgerAttributionReviewReportDto> GetCreditLedgerAttributionReviewAsync(
            AdminCreditLedgerAttributionReviewFilter filter, CancellationToken cancellationToken = default)
            => Task.FromResult(new AdminCreditLedgerAttributionReviewReportDto(
                Array.Empty<AdminCreditLedgerAttributionReviewItemDto>(), filter.Page, filter.PageSize, 0, 0));
    }
}
