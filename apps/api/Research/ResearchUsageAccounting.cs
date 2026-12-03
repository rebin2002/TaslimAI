using System.Text.Json;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Usage;

namespace Taslim.Api.Research;

/// <summary>
/// Combines independently scoped Research stage costs for the root generation worker.
/// A composite is not, by itself, a provider receipt: the worker still verifies and persists
/// the authoritative provider spend evidence before settling it.
/// </summary>
internal static class ResearchUsageAccounting
{
    private const int MaxProviderStageMetadataCharacters = 2_500;
    private const int MaxStageMetadataJsonCharacters = 4_000;
    private const int MaxCompositeMetadataCharacters = 8_000;
    private const decimal MaximumStoredUsd = 9_999_999_999.99999999m;

    private sealed record StageCostProof(
        string Status,
        string? Issue,
        decimal? ReportedAmount,
        string? ReportedCurrency,
        string? ReceiptSource,
        decimal? EstimatedCost,
        string? CostBasis,
        int? InputTokens,
        int? CachedInputTokens,
        int? OutputTokens,
        int? ImageInputTokens,
        int? ImageOutputTokens,
        string? Provider,
        string? Model)
    {
        public bool HasTrustedActual { get; init; }
        public decimal? ActualUsd { get; init; }
    }

    public static AiUsageMetadata Merge(
        AiUsageMetadata search,
        AiUsageMetadata? report,
        int sourceCount,
        bool webSearch,
        bool reportAttempted = true,
        GenerationJob? job = null)
    {
        var searchProof = webSearch ? InspectStage(search, "search") : MissingStage("not_applicable_local_sources");
        var reportProof = report is null
            ? MissingStage(reportAttempted ? "report_receipt_missing" : "report_not_attempted")
            : InspectStage(report, "report");
        var complete = webSearch
            ? report is null
                ? !reportAttempted && searchProof.HasTrustedActual
                : searchProof.HasTrustedActual && reportProof.HasTrustedActual
            : reportProof.HasTrustedActual;

        decimal? totalUsd = null;
        if (complete)
        {
            try
            {
                totalUsd = webSearch && report is not null
                    ? checked(searchProof.ActualUsd!.Value + reportProof.ActualUsd!.Value)
                    : webSearch ? searchProof.ActualUsd : reportProof.ActualUsd;
                if (!IsValidUsdReceipt(totalUsd))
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
        var totalLatency = SaturatingLatency(webSearch ? search.LatencyMs : 0, report?.LatencyMs ?? 0);
        var gaps = complete ? Array.Empty<string>() : new string?[]
        {
            !webSearch || searchProof.HasTrustedActual ? null : $"search:{searchProof.Issue ?? searchProof.Status}",
            reportProof.HasTrustedActual || (report is null && !reportAttempted && searchProof.HasTrustedActual)
                ? null
                : $"report:{reportProof.Issue ?? reportProof.Status}",
            totalUsd is null && searchProof.HasTrustedActual && reportProof.HasTrustedActual ? "total:out_of_range" : null,
        }.Where(item => item is not null).Select(item => item!).ToArray();

        var searchStageMetadata = webSearch ? BoundedStageMetadata(search.SafeMetadataJson) : null;
        var reportStageMetadata = BoundedStageMetadata(report?.SafeMetadataJson);
        var metadata = SerializeMetadata(search, report, searchProof, reportProof, sourceCount, webSearch, complete, totalUsd,
            gaps, searchStageMetadata, reportStageMetadata, stageMetadataOmitted: false);
        if (metadata.Length > MaxCompositeMetadataCharacters)
        {
            metadata = SerializeMetadata(search, report, searchProof, reportProof, sourceCount, webSearch, complete, totalUsd,
                gaps, null, null, stageMetadataOmitted: searchStageMetadata.HasValue || reportStageMetadata.HasValue);
        }

        if (complete)
        {
            var inputTokens = webSearch && report is not null ? AddNullable(search.InputTokens, report.InputTokens) : report?.InputTokens ?? search.InputTokens;
            var outputTokens = webSearch && report is not null ? AddNullable(search.OutputTokens, report.OutputTokens) : report?.OutputTokens ?? search.OutputTokens;
            var cachedInputTokens = webSearch && report is not null ? AddNullable(search.CachedInputTokens, report.CachedInputTokens) : report?.CachedInputTokens ?? search.CachedInputTokens;
            var imageInputTokens = webSearch && report is not null ? AddNullable(search.ImageInputTokens, report.ImageInputTokens) : report?.ImageInputTokens ?? search.ImageInputTokens;
            var imageOutputTokens = webSearch && report is not null ? AddNullable(search.ImageOutputTokens, report.ImageOutputTokens) : report?.ImageOutputTokens ?? search.ImageOutputTokens;
            return basis with
            {
                InputTokens = inputTokens,
                CachedInputTokens = cachedInputTokens,
                OutputTokens = outputTokens,
                ImageInputTokens = imageInputTokens,
                ImageOutputTokens = imageOutputTokens,
                ActualCost = totalUsd,
                EstimatedCost = webSearch ? null : report?.EstimatedCost,
                Currency = UsageCurrencies.Usd,
                CostBasis = UsageCostBasis.Actual,
                ProviderReport = (totalUsd, UsageCurrencies.Usd),
                VerifiedWebResearchCost = webSearch && report is not null && totalUsd is decimal amount && job is not null
                    ? new VerifiedWebResearchCost(job.Id, job.ConcurrencyToken, amount)
                    : null,
                LatencyMs = totalLatency,
                SafeMetadataJson = metadata,
            };
        }

        // A partial provider amount is not the job total. The admission reservation's durable
        // estimate is held separately by the worker and is intentionally not overwritten here.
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
            VerifiedWebResearchCost = null,
            LatencyMs = totalLatency,
            SafeMetadataJson = metadata,
        };
    }

    private static string SerializeMetadata(
        AiUsageMetadata search,
        AiUsageMetadata? report,
        StageCostProof searchProof,
        StageCostProof reportProof,
        int sourceCount,
        bool webSearch,
        bool complete,
        decimal? totalUsd,
        string[] gaps,
        JsonElement? searchStageMetadata,
        JsonElement? reportStageMetadata,
        bool stageMetadataOmitted) => JsonSerializer.Serialize(new
    {
        researchStages = webSearch ? new[] { "search", "report" } : new[] { "report" },
        searchProvider = webSearch ? Bound(search.ProviderKey, 120) : null,
        searchModel = webSearch ? Bound(search.ModelKey, 120) : null,
        reportProvider = Bound(report?.ProviderKey, 120),
        reportModel = Bound(report?.ModelKey, 120),
        sourceCount = Math.Max(0, sourceCount),
        searchStageMetadata,
        reportStageMetadata,
        stageMetadataOmitted,
        searchCostReturned = webSearch && (search.ActualCost.HasValue || search.EstimatedCost.HasValue || search.ProviderReport?.Amount.HasValue == true),
        reportCostReturned = report is not null && (report.ActualCost.HasValue || report.EstimatedCost.HasValue || report.ProviderReport?.Amount.HasValue == true),
        stageCostEvidence = new
        {
            search = webSearch ? ToStageCostEvidence(searchProof) : null,
            report = ToStageCostEvidence(reportProof),
            total = new { status = complete ? "complete" : "incomplete", amountUsd = totalUsd, gaps },
        },
    });

    private static StageCostProof InspectStage(AiUsageMetadata? usage, string expectedStage)
    {
        if (usage is null) return MissingStage("usage_missing");

        var providerReport = usage.ProviderReport;
        var reportedAmount = providerReport.HasValue ? providerReport.Value.Amount : usage.ActualCost;
        var reportedCurrency = providerReport.HasValue ? providerReport.Value.Currency : usage.Currency;
        var receiptSource = providerReport.HasValue ? "provider_report" : usage.ActualCost.HasValue ? "actual_cost" : null;
        var issue = ReadStageIssue(usage.SafeMetadataJson, expectedStage);
        if (issue is null && usage.IsTestResponse) issue = "test_response";
        if (issue is null && providerReport?.Amount.HasValue == true && usage.ActualCost.HasValue && providerReport.Value.Amount != usage.ActualCost)
            issue = "conflicting_actual_amounts";
        if (issue is null && !string.Equals(usage.CostBasis, UsageCostBasis.Actual, StringComparison.OrdinalIgnoreCase))
            issue = usage.EstimatedCost.HasValue || string.Equals(usage.CostBasis, UsageCostBasis.Estimated, StringComparison.OrdinalIgnoreCase)
                ? "estimated_only"
                : "actual_not_reported";
        if (issue is null && !IsValidUsdReceipt(reportedAmount, reportedCurrency))
            issue = !string.Equals(reportedCurrency?.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase)
                ? "invalid_or_non_usd_currency"
                : "invalid_amount_or_precision";

        return new StageCostProof(
            issue is null ? "actual" : issue == "estimated_only" ? "estimated_only" : "unproven",
            issue,
            reportedAmount,
            Bound(reportedCurrency, 16),
            receiptSource,
            usage.EstimatedCost,
            Bound(usage.CostBasis, 32),
            usage.InputTokens,
            usage.CachedInputTokens,
            usage.OutputTokens,
            usage.ImageInputTokens,
            usage.ImageOutputTokens,
            Bound(usage.ProviderKey, 120),
            Bound(usage.ModelKey, 120))
        {
            HasTrustedActual = issue is null,
            ActualUsd = issue is null ? reportedAmount : null,
        };
    }

    private static string? ReadStageIssue(string? metadataJson, string expectedStage)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return "stage_metadata_missing";
        if (metadataJson.Length > MaxStageMetadataJsonCharacters) return "stage_metadata_too_large";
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

    private static StageCostProof MissingStage(string issue) =>
        new("missing", issue, null, null, null, null, null, null, null, null, null, null, null, null);

    private static JsonElement? BoundedStageMetadata(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson) || metadataJson.Length > MaxProviderStageMetadataCharacters) return null;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object ToStageCostEvidence(StageCostProof proof) => new
    {
        status = proof.Status,
        issue = proof.Issue,
        reportedAmount = proof.ReportedAmount,
        reportedCurrency = proof.ReportedCurrency,
        receiptSource = proof.ReceiptSource,
        estimatedCost = proof.EstimatedCost,
        costBasis = proof.CostBasis,
        inputTokens = proof.InputTokens,
        cachedInputTokens = proof.CachedInputTokens,
        outputTokens = proof.OutputTokens,
        imageInputTokens = proof.ImageInputTokens,
        imageOutputTokens = proof.ImageOutputTokens,
        provider = proof.Provider,
        model = proof.Model,
    };

    private static bool IsValidUsdReceipt(decimal? amount, string? currency) =>
        IsValidUsdReceipt(amount)
        && !string.IsNullOrWhiteSpace(currency)
        && string.Equals(currency.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase);

    private static bool IsValidUsdReceipt(decimal? amount) =>
        amount is >= 0m and <= MaximumStoredUsd
        && decimal.Round(amount.Value, 8, MidpointRounding.AwayFromZero) == amount.Value;

    private static string? Bound(string? value, int maxCharacters) =>
        value is null || value.Length <= maxCharacters ? value : value[..maxCharacters];

    private static int? AddNullable(int? left, int? right)
    {
        if (!left.HasValue && !right.HasValue) return null;
        if (left < 0 || right < 0) return null;
        try { return checked((left ?? 0) + (right ?? 0)); }
        catch (OverflowException) { return null; }
    }

    private static int SaturatingLatency(int left, int right) =>
        (int)Math.Clamp((long)left + right, 0L, int.MaxValue);
}
