using System.Text;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Usage;

namespace Taslim.Api.Ai;

public sealed record AiChatCostQuote(
    AiProviderSelection Selection,
    GenerationCostEstimate Estimate,
    int? MaximumInputTokens,
    int? MaximumOutputTokens,
    string? PricingSnapshotJson)
{
    public bool IsKnown => Estimate.IsKnown && Estimate.AmountUsd.HasValue;
}

/// <summary>
/// Produces a pre-dispatch maximum for the exact server-built Chat request. Text is bounded by
/// UTF-8 bytes (at least one ordinary tokenizer token per input byte), plus explicit Responses
/// message framing overhead. Image-bearing requests reserve the model's entire remaining input
/// context because image-tokenization costs cannot be inferred from the base64 payload length.
/// The exact output cap is the same value placed in the provider request.
/// </summary>
public sealed class AiChatCostEstimator(
    IAiModelRouter router,
    AiModelCatalog catalog,
    IAiCostCalculator calculator,
    IOptions<AiOptions> options)
{
    private readonly AiOptions settings = options.Value;

    public AiChatCostQuote Estimate(AiChatRequest request)
    {
        var selection = router.Select(request);
        if (selection.IsTestProvider)
            return new AiChatCostQuote(selection, new GenerationCostEstimate(
                true, 0m, UsageCurrencies.Usd, "chat-mock-2026-09-22", new DateTime(2026, 9, 22, 0, 0, 0, DateTimeKind.Utc),
                "internal-test-provider", []), 0, request.MaxOutputTokens ?? 0, null);

        var model = catalog.Find(selection.ModelKey);
        if (model is null || !string.Equals(model.ProviderKey, selection.ProviderKey, StringComparison.OrdinalIgnoreCase))
            return Unknown(selection, "chat_model_pricing_missing", request.MaxOutputTokens);
        if (model.ContextWindow <= 0)
            return Unknown(selection, "chat_provider_context_cap_missing", request.MaxOutputTokens);
        if (request.MaxOutputTokens is not > 0)
            return Unknown(selection, "chat_provider_output_cap_missing", request.MaxOutputTokens);

        var outputCap = request.MaxOutputTokens.Value;
        var inputCap = model.ContextWindow - outputCap;
        if (inputCap <= 0)
            return Unknown(selection, "chat_provider_context_cap_exceeded", outputCap);

        int inputUpperBound;
        if (request.Attachments?.Any(attachment => !string.IsNullOrWhiteSpace(attachment.DataUrl)) == true)
        {
            // Vision input tokenization is provider/model-specific. Reserve all remaining model
            // context rather than trusting image dimensions or base64 byte length as a price.
            inputUpperBound = inputCap;
        }
        else
        {
            try
            {
                long bytes = Encoding.UTF8.GetByteCount(request.SystemInstruction);
                foreach (var message in request.Messages)
                {
                    bytes = checked(bytes + Encoding.UTF8.GetByteCount(message.Content));
                }
                // Responses instructions and each role/content item carry framing tokens beyond
                // the user-visible text. This fixed upper-bound allowance is included before the
                // local model-context cap is enforced.
                var framing = checked(64L + 16L * Math.Max(1, request.Messages.Count));
                var bounded = checked(bytes + framing);
                if (bounded > inputCap || bounded > int.MaxValue)
                    return Unknown(selection, "chat_provider_context_cap_exceeded", outputCap);
                inputUpperBound = (int)bounded;
            }
            catch (OverflowException)
            {
                return Unknown(selection, "chat_context_size_unrepresentable", outputCap);
            }
        }

        if (inputUpperBound <= 0 || inputUpperBound + (long)outputCap > model.ContextWindow)
            return Unknown(selection, "chat_provider_context_cap_exceeded", outputCap);
        if (model.InputPricePerMillion is null || model.CachedInputPricePerMillion is null || model.OutputPricePerMillion is null
            || model.InputPricePerMillion < 0m || model.CachedInputPricePerMillion < 0m || model.OutputPricePerMillion < 0m)
            return Unknown(selection, "chat_model_pricing_missing", outputCap);

        // Cached input is not known before dispatch. Price both the fully uncached and fully
        // cached extremes with the same production calculator and reserve the larger amount.
        var uncachedUsage = new AiUsageMetadata(selection.ProviderKey, selection.ModelKey, inputUpperBound, 0, outputCap,
            null, null, 0, "preflight", false);
        var cachedUsage = uncachedUsage with { CachedInputTokens = inputUpperBound };
        var uncached = calculator.Calculate(uncachedUsage);
        var cached = calculator.Calculate(cachedUsage);
        var snapshot = calculator.GetPricingSnapshot(uncachedUsage);
        if (!uncached.HasValue || !cached.HasValue || snapshot is null)
            return Unknown(selection, "chat_model_pricing_unrepresentable", outputCap);

        var maximum = Math.Max(uncached.Value, cached.Value);
        var inputRate = Math.Max(model.InputPricePerMillion.Value, model.CachedInputPricePerMillion.Value);
        var estimate = new GenerationCostEstimate(
            true,
            maximum,
            UsageCurrencies.Usd,
            snapshot.Version,
            snapshot.EffectiveAtUtc,
            snapshot.Source,
            [
                new GenerationCostComponent(GenerationCostDimension.TextInputTokens, inputUpperBound, "token", inputRate,
                    decimal.Round(inputUpperBound * inputRate / 1_000_000m, 8, MidpointRounding.AwayFromZero), "chat-input-maximum"),
                new GenerationCostComponent(GenerationCostDimension.TextOutputTokens, outputCap, "token", model.OutputPricePerMillion.Value,
                    decimal.Round(outputCap * model.OutputPricePerMillion.Value / 1_000_000m, 8, MidpointRounding.AwayFromZero), "chat-output-cap"),
            ]);
        return new AiChatCostQuote(selection, estimate, inputUpperBound, outputCap, snapshot.ToJson());
    }

    private static AiChatCostQuote Unknown(AiProviderSelection selection, string reason, int? outputCap) =>
        new(selection, GenerationCostEstimate.Unknown(reason), null, outputCap, null);
}
