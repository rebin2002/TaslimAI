using System.Text.Json;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Research;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchUsageAccountingTests
{
    [Fact]
    public void Complete_web_usage_sums_stage_costs_once_and_combines_tokens()
    {
        var search = StageUsage("search", 0.04m, inputTokens: 10, outputTokens: 5);
        var report = StageUsage("report", 0.06m, inputTokens: 20, outputTokens: 30);

        var merged = ResearchUsageAccounting.Merge(search, report, sourceCount: 2, webSearch: true);

        Assert.Equal(0.10m, merged.ActualCost);
        Assert.Null(merged.EstimatedCost);
        Assert.Equal(UsageCurrencies.Usd, merged.Currency);
        Assert.Equal(UsageCostBasis.Actual, merged.CostBasis);
        Assert.Equal(30, merged.InputTokens);
        Assert.Equal(35, merged.OutputTokens);
        using var document = JsonDocument.Parse(merged.SafeMetadataJson!);
        var evidence = document.RootElement.GetProperty("stageCostEvidence");
        Assert.Equal("complete", evidence.GetProperty("total").GetProperty("status").GetString());
        Assert.Equal(0.10m, evidence.GetProperty("total").GetProperty("amountUsd").GetDecimal());
        Assert.Equal(0.04m, evidence.GetProperty("search").GetProperty("reportedAmount").GetDecimal());
        Assert.Equal(0.06m, evidence.GetProperty("report").GetProperty("reportedAmount").GetDecimal());
    }

    [Fact]
    public void Report_cost_is_not_promoted_when_search_stage_has_only_an_estimate()
    {
        var search = new AiUsageMetadata(
            "synthetic-search", "search-model", 10, null, 5, 0.04m, null, 2, "completed", false,
            Currency: UsageCurrencies.Usd,
            CostBasis: UsageCostBasis.Estimated,
            SafeMetadataJson: StageMetadata("search"));
        var report = StageUsage("report", 0.06m, inputTokens: 20, outputTokens: 30);

        var merged = ResearchUsageAccounting.Merge(search, report, sourceCount: 2, webSearch: true);

        Assert.Null(merged.ActualCost);
        Assert.Null(merged.EstimatedCost);
        Assert.Null(merged.Currency);
        Assert.Equal(UsageCostBasis.Unknown, merged.CostBasis);
        Assert.Null(merged.InputTokens);
        Assert.Null(merged.OutputTokens);
        using var document = JsonDocument.Parse(merged.SafeMetadataJson!);
        var evidence = document.RootElement.GetProperty("stageCostEvidence");
        Assert.Equal("incomplete", evidence.GetProperty("total").GetProperty("status").GetString());
        Assert.Contains(evidence.GetProperty("total").GetProperty("gaps").EnumerateArray(),
            item => item.GetString() == "search:estimated_only");
    }

    [Theory]
    [InlineData("other", "USD", "stage_identity_unproven")]
    [InlineData("search", "EUR", "invalid_or_non_usd_currency")]
    [InlineData("search", null, "invalid_or_non_usd_currency")]
    public void Wrong_stage_or_currency_cannot_enter_a_complete_composite(string stage, string? currency, string issue)
    {
        var search = StageUsage("search", 0.04m, inputTokens: 10, outputTokens: 5) with
        {
            SafeMetadataJson = StageMetadata(stage),
            Currency = currency,
            ProviderReport = (0.04m, currency),
        };
        var report = StageUsage("report", 0.06m, inputTokens: 20, outputTokens: 30);

        var merged = ResearchUsageAccounting.Merge(search, report, sourceCount: 2, webSearch: true);

        Assert.Null(merged.ActualCost);
        Assert.Equal(UsageCostBasis.Unknown, merged.CostBasis);
        using var document = JsonDocument.Parse(merged.SafeMetadataJson!);
        var evidence = document.RootElement.GetProperty("stageCostEvidence");
        Assert.Equal("incomplete", evidence.GetProperty("total").GetProperty("status").GetString());
        Assert.Equal(issue, evidence.GetProperty("search").GetProperty("issue").GetString());
    }

    [Fact]
    public void Report_only_cost_is_not_a_job_total_when_web_search_was_attempted()
    {
        var search = new AiUsageMetadata(
            "synthetic-search", "search-model", null, null, null, null, null, 0, "search_failed", false,
            CostBasis: UsageCostBasis.Unknown,
            SafeMetadataJson: StageMetadata("search"));
        var report = StageUsage("report", 0.06m, inputTokens: 20, outputTokens: 30);

        var merged = ResearchUsageAccounting.Merge(search, report, sourceCount: 0, webSearch: true);

        Assert.Null(merged.ActualCost);
        Assert.Null(merged.EstimatedCost);
        Assert.Equal(UsageCostBasis.Unknown, merged.CostBasis);
        using var document = JsonDocument.Parse(merged.SafeMetadataJson!);
        Assert.Equal("incomplete", document.RootElement.GetProperty("stageCostEvidence").GetProperty("total").GetProperty("status").GetString());
    }

    private static AiUsageMetadata StageUsage(string stage, decimal actualUsd, int inputTokens, int outputTokens) =>
        new(
            $"synthetic-{stage}",
            $"{stage}-model",
            inputTokens,
            null,
            outputTokens,
            null,
            actualUsd,
            5,
            "completed",
            false,
            Currency: UsageCurrencies.Usd,
            CostBasis: UsageCostBasis.Actual,
            SafeMetadataJson: StageMetadata(stage))
        {
            ProviderReport = (actualUsd, UsageCurrencies.Usd),
        };

    private static string StageMetadata(string stage) =>
        JsonSerializer.Serialize(new { researchStage = stage, providerCostScope = "stage" });
}
