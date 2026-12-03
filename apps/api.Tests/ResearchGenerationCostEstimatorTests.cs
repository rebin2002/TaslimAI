using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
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
    public void Missing_search_stage_price_keeps_legacy_complete_web_quote_unknown()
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

    [Fact]
    public void Production_like_quote_uses_selected_models_full_context_caps_and_one_search_call()
    {
        var (router, catalog) = BuildConfiguredRouter("https://api.openai.com/v1");
        var options = ProductionLikeResearchOptions();

        var quote = ResearchGenerationCostEstimator.Quote(options, true, router, catalog, "https://api.openai.com/v1");

        Assert.True(quote.IsKnown, quote.UnknownReason);
        Assert.Equal(1.116m, quote.AmountUsd);
        var searchCall = Assert.Single(quote.Components, item => item.Dimension == GenerationCostDimension.ProviderFixed);
        Assert.Equal(1m, searchCall.Quantity);
        Assert.Equal("web_search call", searchCall.Unit);
        var searchInput = Assert.Single(quote.Components, item => item.RateKey == "openai:gpt-5.5:input-context-maximum");
        Assert.Equal(122_000m, searchInput.Quantity);
        Assert.Equal(5m, searchInput.UnitPriceUsd);
        var searchOutput = Assert.Single(quote.Components, item => item.RateKey == "openai:gpt-5.5:output-cap");
        Assert.Equal(6_000m, searchOutput.Quantity);
        Assert.Equal(30m, searchOutput.UnitPriceUsd);
        var reportInput = Assert.Single(quote.Components, item => item.RateKey == "report:gpt-5.6-terra:input-context-maximum");
        Assert.Equal(122_000m, reportInput.Quantity);
        Assert.Equal(2m, reportInput.UnitPriceUsd);
        var reportOutput = Assert.Single(quote.Components, item => item.RateKey == "report:gpt-5.6-terra:output-cap");
        Assert.Equal(6_000m, reportOutput.Quantity);
        Assert.Equal(12m, reportOutput.UnitPriceUsd);
    }

    [Fact]
    public void Each_allowed_extra_search_reserves_its_retrieved_input_as_well_as_the_tool_fee()
    {
        var (router, catalog) = BuildConfiguredRouter("https://api.openai.com/v1");
        var options = ProductionLikeResearchOptions();
        options.MaxSearchToolCalls = 3;
        var quote = ResearchGenerationCostEstimator.Quote(options, true, router, catalog, "https://api.openai.com/v1");

        Assert.True(quote.IsKnown);
        var input = Assert.Single(quote.Components, item => item.RateKey == "openai:gpt-5.5:input-context-maximum");
        Assert.Equal(378_000m, input.Quantity);
        Assert.Equal(2.416m, quote.AmountUsd);
    }

    [Fact]
    public void Regional_route_applies_the_documented_ten_percent_model_price_uplift()
    {
        var (router, catalog) = BuildConfiguredRouter("https://eu.api.openai.com/v1");
        var options = ProductionLikeResearchOptions();

        var quote = ResearchGenerationCostEstimator.Quote(options, true, router, catalog, "https://eu.api.openai.com/v1");

        Assert.True(quote.IsKnown, quote.UnknownReason);
        Assert.Equal(1.2266m, quote.AmountUsd);
        var searchCall = Assert.Single(quote.Components, item => item.Dimension == GenerationCostDimension.ProviderFixed);
        Assert.Equal(0.01m, searchCall.AmountUsd);
        var searchInput = Assert.Single(quote.Components, item => item.RateKey == "openai:gpt-5.5:input-context-maximum");
        Assert.Equal(5m, searchInput.UnitPriceUsd);
        Assert.Equal(0.671m, searchInput.AmountUsd);
    }

    [Fact]
    public void Unknown_search_model_or_unpriced_custom_provider_route_fails_closed()
    {
        var (router, catalog) = BuildConfiguredRouter("https://api.openai.com/v1");
        var options = ProductionLikeResearchOptions();
        options.SearchModel = "unpriced-search-model";

        var unknownModel = ResearchGenerationCostEstimator.Quote(options, true, router, catalog, "https://api.openai.com/v1");
        var unknownRoute = ResearchGenerationCostEstimator.Quote(ProductionLikeResearchOptions(), true, router, catalog, "https://provider-proxy.invalid/v1");

        Assert.False(unknownModel.IsKnown);
        Assert.Equal("research_search_model_pricing_missing", unknownModel.UnknownReason);
        Assert.False(unknownRoute.IsKnown);
        Assert.Equal("research_provider_route_unpriced", unknownRoute.UnknownReason);
    }

    [Fact]
    public void Extreme_rate_snapshot_fails_closed_on_decimal_overflow()
    {
        var (router, catalog) = BuildConfiguredRouter("https://api.openai.com/v1");
        var options = ProductionLikeResearchOptions();
        options.EstimatedInputUsdPer1KTokens = decimal.MaxValue;
        var routeQuote = ResearchGenerationCostEstimator.Quote(options, true, router, catalog, "https://api.openai.com/v1");
        options.EstimatedInputUsdPer1KTokens = null;
        options.EstimatedOutputUsdPer1KTokens = decimal.MaxValue;

        Assert.False(routeQuote.IsKnown);
        Assert.Equal("research_pricing_invalid", routeQuote.UnknownReason);
        Assert.Null(ResearchGenerationCostEstimator.Estimate(options));
    }

    private static ResearchGenerationOptions ProductionLikeResearchOptions() => new()
    {
        SearchModel = "gpt-5.5",
        ReportTier = "Smart",
        MaxOutputTokens = 6_000,
        MaxSearchToolCalls = 1,
        MaxContextCharacters = 80_000,
        EstimatedOutputUsdPer1KTokens = 0.01m,
        PricingVersion = "research-openai-2026-09-23",
        PricingSource = "https://developers.openai.com/api/docs/guides/tools-web-search",
    };

    private static (IAiModelRouter Router, AiModelCatalog Catalog) BuildConfiguredRouter(string baseUrl)
    {
        var values = new Dictionary<string, string?>
        {
            ["Ai:DefaultChatTier"] = "Smart",
            ["Ai:AllowMockProvider"] = "false",
            ["Ai:OpenAI:Enabled"] = "true",
            ["Ai:OpenAI:ApiKey"] = "provider-free-test-key",
            ["Ai:OpenAI:BaseUrl"] = baseUrl,
            ["Ai:Models:gpt-5.6-terra:ProviderKey"] = "openai",
            ["Ai:Models:gpt-5.6-terra:DisplayName"] = "Taslim Smart",
            ["Ai:Models:gpt-5.6-terra:Enabled"] = "true",
            ["Ai:Models:gpt-5.6-terra:SupportsStructuredOutput"] = "true",
            ["Ai:Models:gpt-5.6-terra:ContextWindow"] = "128000",
            ["Ai:Models:gpt-5.6-terra:InputPricePerMillion"] = "2.0",
            ["Ai:Models:gpt-5.6-terra:CachedInputPricePerMillion"] = "0.2",
            ["Ai:Models:gpt-5.6-terra:OutputPricePerMillion"] = "12.0",
            ["Ai:Models:gpt-5.6-terra:PricingVersion"] = "chat-openai-2026-09-22",
            ["Ai:Models:gpt-5.6-terra:PricingSource"] = "https://openai.com/api/pricing/",
            ["Ai:Models:gpt-5.6-terra:CapabilityTier"] = "Smart",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var options = Options.Create(configuration.GetSection("Ai").Get<AiOptions>()!);
        var catalog = new AiModelCatalog(configuration);
        return (new AiModelRouter(options, catalog), catalog);
    }
}
