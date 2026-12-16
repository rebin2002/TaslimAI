using System.Text;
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
/// UTF-8 bytes (at most one ordinary byte-level token per input byte), plus explicit Responses
/// message framing overhead. Image-bearing requests reserve the model's entire remaining input
/// context because image-tokenization costs cannot be inferred from the base64 payload length.
/// The exact output cap is the same value placed in the provider request.
/// </summary>
public sealed class AiChatCostEstimator(
    IAiModelRouter router,
    AiModelCatalog catalog,
    IAiCostCalculator calculator)
{
    private const decimal MaximumLedgerAmount = 9_999_999_999.99999999m;

    public AiChatCostQuote Estimate(AiChatRequest request)
    {
        return ForSelection(request, router.Select(request));
    }

    internal AiChatCostQuote ForSelection(AiChatRequest request, AiProviderSelection selection)
    {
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
                if (request.StructuredOutput is { } spec)
                    bytes = checked(bytes + 512 + Encoding.UTF8.GetByteCount(spec.Schema.GetRawText()) +
                        Encoding.UTF8.GetByteCount(spec.Name) + Encoding.UTF8.GetByteCount(spec.Description ?? ""));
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

        var usage = new AiUsageMetadata(selection.ProviderKey, selection.ModelKey, inputUpperBound, 0, outputCap,
            null, null, 0, "preflight", false);
        var snapshot = calculator.GetPricingSnapshot(usage);
        if (snapshot is null)
            return Unknown(selection, "chat_model_pricing_unrepresentable", outputCap);

        var inputRate = Math.Max(model.InputPricePerMillion.Value, model.CachedInputPricePerMillion.Value);
        decimal inputMaximum, outputMaximum, maximum;
        try
        {
            inputMaximum = MaximumTokenCost(inputUpperBound, inputRate);
            outputMaximum = MaximumTokenCost(outputCap, model.OutputPricePerMillion.Value);
            maximum = inputMaximum + outputMaximum;
        }
        catch (OverflowException)
        {
            return Unknown(selection, "chat_model_pricing_unrepresentable", outputCap);
        }
        if (maximum > MaximumLedgerAmount)
            return Unknown(selection, "chat_model_pricing_unrepresentable", outputCap);

        var estimate = new GenerationCostEstimate(
            true,
            maximum,
            UsageCurrencies.Usd,
            snapshot.Version,
            snapshot.EffectiveAtUtc,
            snapshot.Source,
            [
                new GenerationCostComponent(GenerationCostDimension.TextInputTokens, inputUpperBound, "token", inputRate,
                    inputMaximum, "chat-input-maximum"),
                new GenerationCostComponent(GenerationCostDimension.TextOutputTokens, outputCap, "token", model.OutputPricePerMillion.Value,
                    outputMaximum, "chat-output-cap"),
            ]);
        return new AiChatCostQuote(selection, estimate, inputUpperBound, outputCap, snapshot.ToJson());
    }

    private static decimal MaximumTokenCost(int tokens, decimal ratePerMillion)
    {
        // Rates with exceptional precision are rounded upward before multiplication so all
        // representable numeric(18,8) results fit decimal's precision without rounding down.
        var rate = decimal.Round(ratePerMillion, 12, MidpointRounding.ToPositiveInfinity);
        var ledgerUnits = decimal.Ceiling(rate * 100m * tokens);
        return ledgerUnits / 100_000_000m;
    }

    private static AiChatCostQuote Unknown(AiProviderSelection selection, string reason, int? outputCap) =>
        new(selection, GenerationCostEstimate.Unknown(reason), null, outputCap, null);
}
