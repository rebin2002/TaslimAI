using System.Text.Json;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Usage;

namespace Taslim.Api.Voice;

/// <summary>
/// Quotes the existing configured Voice rate. Unknown, invalid, non-USD, or
/// overflowing configuration is never treated as a zero-cost provider call.
/// </summary>
public static class VoiceGenerationCostEstimator
{
    private const decimal CharactersPerMillion = 1_000_000m;
    private const decimal AmountScale = 100_000_000m;
    private const string PricingSource = "VoiceGeneration:PricingUsdPerMillionCharacters";

    public static GenerationCostEstimate Estimate(VoiceGenerationInput input, VoiceGenerationOptions options) =>
        Estimate(input?.Text?.Length ?? 0, options);

    public static GenerationCostEstimate Estimate(int inputCharacters, VoiceGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var currency = string.IsNullOrWhiteSpace(options.Currency)
            ? string.Empty
            : options.Currency.Trim().ToUpperInvariant();
        if (!string.Equals(currency, UsageCurrencies.Usd, StringComparison.Ordinal))
            return GenerationCostEstimate.Unknown("voice_currency_not_usd", currency);

        if (inputCharacters <= 0 || inputCharacters > Math.Max(1, options.MaxProviderTextCharacters))
            return GenerationCostEstimate.Unknown("voice_input_characters_invalid");

        if (options.PricingUsdPerMillionCharacters is not { } rate || rate <= 0m)
            return GenerationCostEstimate.Unknown("voice_pricing_unavailable");

        decimal amountUsd;
        try
        {
            var rawAmount = checked(inputCharacters * rate) / CharactersPerMillion;
            if (rawAmount <= 0m)
                return GenerationCostEstimate.Unknown("voice_cost_underflow");

            // Always reserve an upper bound at the persisted eight-decimal precision.
            amountUsd = decimal.Ceiling(checked(rawAmount * AmountScale)) / AmountScale;
        }
        catch (OverflowException)
        {
            return GenerationCostEstimate.Unknown("voice_cost_overflow");
        }

        if (amountUsd <= 0m)
            return GenerationCostEstimate.Unknown("voice_cost_underflow");

        var version = string.IsNullOrWhiteSpace(options.PricingVersion) ? null : options.PricingVersion.Trim();
        var millionCharacters = inputCharacters / CharactersPerMillion;
        return new GenerationCostEstimate(
            true,
            amountUsd,
            UsageCurrencies.Usd,
            version,
            null,
            PricingSource,
            [new GenerationCostComponent(
                GenerationCostDimension.VoiceCharacters,
                millionCharacters,
                "million_characters",
                rate,
                amountUsd,
                "voicePerMillionCharacters")]);
    }

    public static string? CreatePricingSnapshotJson(
        VoiceGenerationOptions options,
        int inputCharacters,
        GenerationCostEstimate estimate)
    {
        if (!estimate.IsKnown || estimate.AmountUsd is not { } amountUsd)
            return null;

        return JsonSerializer.Serialize(new
        {
            unit = "USD per 1M characters",
            price = options.PricingUsdPerMillionCharacters,
            currency = estimate.Currency,
            pricingVersion = estimate.PricingVersion,
            inputCharacters,
            estimatedCostUsd = amountUsd,
        });
    }
}
