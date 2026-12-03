using System.Text.Json;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Usage;

namespace Taslim.Api.Research;

/// <summary>
/// Combines provider-reported Research stage costs for the root generation verifier to inspect.
/// This composite is not itself an authenticated provider spend receipt; root settlement still
/// requires IProviderSpendReceiptVerifier to validate an authoritative provider response/readback.
/// </summary>
internal static class ResearchUsageAccounting
{
    private const decimal MaximumStoredUsd = 9_999_999_999.99999999m;

    private sealed record StageCostProof(
        string Status,
        string? Issue,
        decimal? ReportedAmount,
        string? ReportedCurrency,
        decimal? EstimatedCost,
        string? CostBasis,
        string? Provider,
        string? Model)
    {
        public bool HasStageActual { get; init; }
        public decimal? ActualUsd { get; init; }
    }

    public static AiUsageMetadata Merge(
        AiUsageMetadata search,
        AiUsageMetadata? report,
        int sourceCount,
        bool webSearch,
        bool reportAttempted = true)
    {
        var searchProof = webSearch ? InspectStage(search, "search") : MissingStage("not_applicable_local_sources");
        var reportProof = report is null
            ? MissingStage(reportAttempted ? "report_cost_missing" : "report_not_attempted")
            : InspectStage(report, "report");
        var complete = webSearch
            ? report is null
                ? !reportAttempted && searchProof.HasStageActual
                : searchProof.HasStageActual && reportProof.HasStageActual
            : reportProof.HasStageActual;

        decimal? totalUsd = null;
        if (complete)
        {
            try
            {
                totalUsd = webSearch && report is not null
                    ? checked(searchProof.ActualUsd!.Value + reportProof.ActualUsd!.Value)
                    : webSearch ? searchProof.ActualUsd : reportProof.ActualUsd;
                if (!IsValidAmount(totalUsd))
                {
                    complete = false;
                    totalUsd = null;
                }
            }
            catch (OverflowException)
            {
                complete = false;
                totalUsd = null;
            }
        }

        var basis = report ?? search;
        var latency = (int)Math.Clamp((long)(webSearch ? search.LatencyMs : 0) + (report?.LatencyMs ?? 0), 0L, int.MaxValue);
        var gaps = complete ? Array.Empty<string>() : new[]
        {
            !webSearch || searchProof.HasStageActual ? null : $"search:{searchProof.Issue ?? searchProof.Status}",
            reportProof.HasStageActual || (report is null && !reportAttempted && searchProof.HasStageActual)
                ? null
                : $"report:{reportProof.Issue ?? reportProof.Status}",
            totalUsd is null && searchProof.HasStageActual && reportProof.HasStageActual ? "total:out_of_range" : null,
        }.Where(item => item is not null).ToArray();
        var metadata = JsonSerializer.Serialize(new
        {
            researchStages = webSearch ? new[] { "search", "report" } : new[] { "report" },
            searchProvider = webSearch ? search.ProviderKey : null,
            searchModel = webSearch ? search.ModelKey : null,
            reportProvider = report?.ProviderKey,
            reportModel = report?.ModelKey,
            sourceCount,
            searchStageMetadata = webSearch ? BoundedStageMetadata(search.SafeMetadataJson) : null,
            reportStageMetadata = BoundedStageMetadata(report?.SafeMetadataJson),
            searchCostReturned = webSearch && (search.ActualCost.HasValue || search.EstimatedCost.HasValue || search.ProviderReport?.Amount.HasValue == true),
            reportCostReturned = report is not null && (report.ActualCost.HasValue || report.EstimatedCost.HasValue || report.ProviderReport?.Amount.HasValue == true),
            stageCostEvidence = new
            {
                search = webSearch ? ToEvidence(searchProof) : null,
                report = ToEvidence(reportProof),
                total = new { status = complete ? "complete" : "incomplete", amountUsd = totalUsd, gaps },
            },
        });

        if (complete)
        {
            return basis with
            {
                InputTokens = webSearch && report is not null ? AddNullable(search.InputTokens, report.InputTokens) : report?.InputTokens ?? search.InputTokens,
                CachedInputTokens = webSearch && report is not null ? AddNullable(search.CachedInputTokens, report.CachedInputTokens) : report?.CachedInputTokens ?? search.CachedInputTokens,
                OutputTokens = webSearch && report is not null ? AddNullable(search.OutputTokens, report.OutputTokens) : report?.OutputTokens ?? search.OutputTokens,
                ImageInputTokens = webSearch && report is not null ? AddNullable(search.ImageInputTokens, report.ImageInputTokens) : report?.ImageInputTokens ?? search.ImageInputTokens,
                ImageOutputTokens = webSearch && report is not null ? AddNullable(search.ImageOutputTokens, report.ImageOutputTokens) : report?.ImageOutputTokens ?? search.ImageOutputTokens,
                ActualCost = totalUsd,
                EstimatedCost = null,
                Currency = UsageCurrencies.Usd,
                CostBasis = UsageCostBasis.Actual,
                ProviderReport = (totalUsd, UsageCurrencies.Usd),
                LatencyMs = latency,
                SafeMetadataJson = metadata,
            };
        }

        // A partial stage amount is not a job total. Preserve only the per-stage evidence in
        // safe metadata; never relabel a report subtotal or estimates as actual provider spend.
        return basis with
        {
            InputTokens = null,
            CachedInputTokens = null,
            OutputTokens = null,
            ImageInputTokens = null,
            ImageOutputTokens = null,
            ActualCost = null,
            EstimatedCost = null,
            Currency = null,
            CostBasis = UsageCostBasis.Unknown,
            ProviderReport = null,
            LatencyMs = latency,
            SafeMetadataJson = metadata,
        };
    }

    private static StageCostProof InspectStage(AiUsageMetadata usage, string expectedStage)
    {
        var issue = ReadStageIssue(usage.SafeMetadataJson, expectedStage);
        var providerReport = usage.ProviderReport;
        var amount = providerReport?.Amount ?? usage.ActualCost;
        var currency = providerReport?.Amount.HasValue == true ? providerReport.Value.Currency : usage.Currency;
        if (issue is null && usage.IsTestResponse) issue = "test_response";
        if (issue is null && providerReport?.Amount.HasValue == true && usage.ActualCost.HasValue && providerReport.Value.Amount != usage.ActualCost)
            issue = "conflicting_actual_amounts";
        if (issue is null && !string.Equals(usage.CostBasis, UsageCostBasis.Actual, StringComparison.OrdinalIgnoreCase))
            issue = usage.EstimatedCost.HasValue || string.Equals(usage.CostBasis, UsageCostBasis.Estimated, StringComparison.OrdinalIgnoreCase)
                ? "estimated_only"
                : "actual_not_reported";
        if (issue is null && !IsValidUsd(amount, currency))
            issue = !string.Equals(currency?.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase)
                ? "invalid_or_non_usd_currency"
                : "invalid_amount_or_precision";

        return new StageCostProof(
            issue is null ? "actual" : issue == "estimated_only" ? "estimated_only" : "unproven",
            issue,
            amount,
            currency,
            usage.EstimatedCost,
            usage.CostBasis,
            usage.ProviderKey,
            usage.ModelKey)
        {
            HasStageActual = issue is null,
            ActualUsd = issue is null ? amount : null,
        };
    }

    private static string? ReadStageIssue(string? metadataJson, string expectedStage)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return "stage_metadata_missing";
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("researchStage", out var stage)
                || stage.ValueKind != JsonValueKind.String
                || !string.Equals(stage.GetString(), expectedStage, StringComparison.Ordinal))
                return "stage_identity_unproven";
            if (!root.TryGetProperty("providerCostScope", out var scope)
                || scope.ValueKind != JsonValueKind.String
                || !string.Equals(scope.GetString(), "stage", StringComparison.Ordinal))
                return "stage_cost_scope_unproven";
            return null;
        }
        catch (JsonException)
        {
            return "stage_metadata_invalid";
        }
    }

    private static StageCostProof MissingStage(string issue) => new("missing", issue, null, null, null, null, null, null);

    private static JsonElement? BoundedStageMetadata(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson) || metadataJson.Length > 2_500) return null;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object ToEvidence(StageCostProof proof) => new
    {
        status = proof.Status,
        issue = proof.Issue,
        reportedAmount = proof.ReportedAmount,
        reportedCurrency = proof.ReportedCurrency,
        estimatedCost = proof.EstimatedCost,
        costBasis = proof.CostBasis,
        provider = proof.Provider,
        model = proof.Model,
    };

    private static bool IsValidUsd(decimal? amount, string? currency) =>
        IsValidAmount(amount)
        && !string.IsNullOrWhiteSpace(currency)
        && string.Equals(currency.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase);

    private static bool IsValidAmount(decimal? amount) =>
        amount is >= 0m and <= MaximumStoredUsd
        && decimal.Round(amount.Value, 8, MidpointRounding.AwayFromZero) == amount.Value;

    private static int? AddNullable(int? left, int? right) => left.HasValue || right.HasValue
        ? (int)Math.Clamp((long)(left ?? 0) + (right ?? 0), int.MinValue, int.MaxValue)
        : null;
}
