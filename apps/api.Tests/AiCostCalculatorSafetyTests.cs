using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class AiCostCalculatorSafetyTests
{
    [Theory]
    [InlineData("0", "0", "0.000000001", "0.00000001")]
    [InlineData("0", "0.000001", "0.0001", "0.00000002")]
    [InlineData("1", "2", "3", "0.000163")]
    [InlineData("0", "0", "0", "0")]
    public void Chat_maximum_rounds_each_component_up_to_ledger_precision(
        string inputRate, string cachedRate, string outputRate, string expected)
    {
        var quote = ChatQuote(inputRate, cachedRate, outputRate);

        Assert.True(quote.IsKnown);
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), quote.Estimate.AmountUsd);
        Assert.Equal(quote.Estimate.AmountUsd, quote.Estimate.Components.Sum(component => component.AmountUsd));
    }

    [Theory]
    [InlineData("10000000000000000")]
    [InlineData("79228162514264337593543950335")]
    public void Chat_maximum_outside_the_ledger_range_is_unavailable(string rate)
    {
        var quote = ChatQuote("0", "0", rate);

        Assert.False(quote.IsKnown);
    }

    private static AiChatCostQuote ChatQuote(string inputRate, string cachedRate, string outputRate)
    {
        const string model = "Ai:Models:gpt-5.6-terra:";
        var catalog = new AiModelCatalog(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                [model + "InputPricePerMillion"] = inputRate,
                [model + "CachedInputPricePerMillion"] = cachedRate,
                [model + "OutputPricePerMillion"] = outputRate,
            }).Build());
        var options = Options.Create(new AiOptions { OpenAI = new() { Enabled = true, ApiKey = "test-only" } });
        var estimator = new AiChatCostEstimator(new AiModelRouter(options, catalog), catalog, new AiCostCalculator(catalog));
        return estimator.Estimate(new AiChatRequest([], string.Empty, "Smart", MaxOutputTokens: 1));
    }

    [Fact]
    public void Extreme_catalog_pricing_fails_closed_as_unknown_cost()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:Models:extreme:ProviderKey"] = "synthetic",
            ["Ai:Models:extreme:InputPricePerMillion"] = decimal.MaxValue.ToString(CultureInfo.InvariantCulture),
        }).Build();
        var calculator = new AiCostCalculator(new AiModelCatalog(configuration));
        var usage = new AiUsageMetadata("synthetic", "extreme", int.MaxValue, null, null, null, null, 0, "completed", false);

        var cost = calculator.Calculate(usage);

        Assert.Null(cost);
    }

    [Theory]
    [InlineData("InputPricePerMillion")]
    [InlineData("CachedInputPricePerMillion")]
    [InlineData("OutputPricePerMillion")]
    public void Negative_catalog_rates_fail_closed_for_cost_and_pricing_snapshot(string rateKey)
    {
        var rates = new Dictionary<string, string?>
        {
            ["Ai:Models:invalid:ProviderKey"] = "synthetic",
            ["Ai:Models:invalid:InputPricePerMillion"] = "2",
            ["Ai:Models:invalid:CachedInputPricePerMillion"] = "1",
            ["Ai:Models:invalid:OutputPricePerMillion"] = "3",
        };
        rates[$"Ai:Models:invalid:{rateKey}"] = "-1";
        var calculator = new AiCostCalculator(new AiModelCatalog(
            new ConfigurationBuilder().AddInMemoryCollection(rates).Build()));
        var usage = new AiUsageMetadata("synthetic", "invalid", 1_000, 100, 100, null, null, 0, "completed", false);

        Assert.Null(calculator.Calculate(usage));
        Assert.Null(calculator.GetPricingSnapshot(usage));
    }

    [Fact]
    public void Normal_catalog_pricing_still_returns_a_rounded_cost()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:Models:normal:ProviderKey"] = "synthetic",
            ["Ai:Models:normal:InputPricePerMillion"] = "2",
        }).Build();
        var calculator = new AiCostCalculator(new AiModelCatalog(configuration));
        var usage = new AiUsageMetadata("synthetic", "normal", 1_000, null, null, null, null, 0, "completed", false);

        var cost = calculator.Calculate(usage);

        Assert.Equal(0.002m, cost);
    }
}
