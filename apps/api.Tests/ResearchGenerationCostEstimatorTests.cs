using Taslim.Api.Contracts;
using Taslim.Api.Research;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchGenerationCostEstimatorTests
{
    [Fact]
    public void Negative_output_pricing_is_rejected_before_research_cost_estimation()
    {
        var options = new ResearchGenerationOptions { MaxOutputTokens = 6_000 };

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            options.EstimatedOutputUsdPer1KTokens = -0.01m);

        Assert.Equal(nameof(ResearchGenerationOptions.EstimatedOutputUsdPer1KTokens), exception.ParamName);
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.01, 0.06)]
    public void Nonnegative_output_pricing_remains_estimable(double rate, double expected)
    {
        var options = new ResearchGenerationOptions
        {
            MaxOutputTokens = 6_000,
            EstimatedOutputUsdPer1KTokens = (decimal)rate,
        };

        Assert.Equal((decimal)expected, ResearchGenerationCostEstimator.Estimate(options));
    }

    [Fact]
    public void Negative_search_or_input_pricing_is_rejected()
    {
        var options = new ResearchGenerationOptions();

        Assert.Equal(nameof(ResearchGenerationOptions.EstimatedSearchStageUsd), Assert.Throws<ArgumentOutOfRangeException>(
            () => options.EstimatedSearchStageUsd = -0.01m).ParamName);
        Assert.Equal(nameof(ResearchGenerationOptions.EstimatedInputUsdPer1KTokens), Assert.Throws<ArgumentOutOfRangeException>(
            () => options.EstimatedInputUsdPer1KTokens = -0.01m).ParamName);
    }

    [Fact]
    public void Complete_web_quote_includes_search_report_input_and_report_output_components()
    {
        var options = new ResearchGenerationOptions
        {
            MaxContextCharacters = 4_000,
            MaxOutputTokens = 2_000,
            EstimatedSearchStageUsd = 0.03m,
            EstimatedInputUsdPer1KTokens = 0.02m,
            EstimatedOutputUsdPer1KTokens = 0.04m,
            PricingVersion = "synthetic-test-v1",
            PricingSource = "provider-free-test",
        };

        var quote = ResearchGenerationCostEstimator.Quote(options, includeWebSearch: true);

        Assert.True(quote.IsKnown);
        Assert.Equal(0.13m, quote.AmountUsd);
        Assert.Equal("synthetic-test-v1", quote.PricingVersion);
        Assert.Equal("provider-free-test", quote.PricingSource);
        Assert.Collection(quote.Components,
            item =>
            {
                Assert.Equal(GenerationCostDimension.ProviderFixed, item.Dimension);
                Assert.Equal("search stage", item.Unit);
                Assert.Equal(0.03m, item.AmountUsd);
            },
            item =>
            {
                Assert.Equal(GenerationCostDimension.TextInputTokens, item.Dimension);
                Assert.Equal(1m, item.Quantity);
                Assert.Equal("1,000 tokens", item.Unit);
                Assert.Equal(0.02m, item.AmountUsd);
            },
            item =>
            {
                Assert.Equal(GenerationCostDimension.TextOutputTokens, item.Dimension);
                Assert.Equal(2m, item.Quantity);
                Assert.Equal(0.08m, item.AmountUsd);
            });
    }

    [Fact]
    public void Missing_search_stage_price_keeps_the_complete_web_quote_unknown()
    {
        var options = new ResearchGenerationOptions
        {
            MaxContextCharacters = 4_000,
            MaxOutputTokens = 2_000,
            EstimatedInputUsdPer1KTokens = 0.02m,
            EstimatedOutputUsdPer1KTokens = 0.04m,
        };

        var quote = ResearchGenerationCostEstimator.Quote(options, includeWebSearch: true);

        Assert.False(quote.IsKnown);
        Assert.Null(quote.AmountUsd);
        Assert.Contains("ResearchGeneration:EstimatedSearchStageUsd", quote.UnknownReason, StringComparison.Ordinal);
        Assert.Null(Assert.Single(quote.Components, item => item.Dimension == GenerationCostDimension.ProviderFixed).AmountUsd);
        Assert.DoesNotContain(quote.Components, item => item.AmountUsd is null && item.Dimension != GenerationCostDimension.ProviderFixed);
    }

    [Fact]
    public void Local_source_quote_does_not_require_a_web_search_stage_price()
    {
        var options = new ResearchGenerationOptions
        {
            MaxContextCharacters = 4_000,
            MaxOutputTokens = 2_000,
            EstimatedInputUsdPer1KTokens = 0.02m,
            EstimatedOutputUsdPer1KTokens = 0.04m,
        };

        var quote = ResearchGenerationCostEstimator.Quote(options, includeWebSearch: false);

        Assert.True(quote.IsKnown);
        Assert.Equal(0.10m, quote.AmountUsd);
        Assert.Equal(2, quote.Components.Count);
        Assert.DoesNotContain(quote.Components, item => item.Dimension == GenerationCostDimension.ProviderFixed);
    }
}
