using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Research;
using Taslim.Api.Usage;

namespace Taslim.Api.Contracts;

public sealed class ResearchGenerationRequest
{
    [Required]
    public Guid WorkspaceId { get; set; }
    public Guid? ProjectId { get; set; }
    [StringLength(8_000, MinimumLength = 3)]
    public string? Question { get; set; }
    [StringLength(160)]
    public string? Title { get; set; }
    [StringLength(20)]
    public string? Depth { get; set; }
    [StringLength(40)]
    public string? ReportType { get; set; }
    [StringLength(20)]
    public string? Language { get; set; }
    [StringLength(400)]
    public string? Audience { get; set; }
    [StringLength(240)]
    public string? GeographicFocus { get; set; }
    [StringLength(120)]
    public string? TimePeriod { get; set; }
    [StringLength(3_000)]
    public string? AdditionalInstructions { get; set; }
    [StringLength(2_000)]
    public string? PreferredDomains { get; set; }
    [StringLength(2_000)]
    public string? ExcludedDomains { get; set; }
    public bool UseWebSources { get; set; } = true;
    [MaxLength(8)]
    public IReadOnlyList<Guid> AttachmentIds { get; set; } = [];
}

public sealed record ResearchGenerationInput(
    Guid WorkspaceId,
    Guid? ProjectId,
    string Question,
    string Title,
    string Depth,
    string ReportType,
    string Language,
    string? Audience,
    string? GeographicFocus,
    string? TimePeriod,
    string? AdditionalInstructions,
    IReadOnlyList<string> PreferredDomains,
    IReadOnlyList<string> ExcludedDomains,
    bool UseWebSources,
    IReadOnlyList<Guid> AttachmentIds);

public sealed record ResearchSourcePreference(
    bool UseWebSources,
    IReadOnlyList<string> PreferredDomains,
    IReadOnlyList<string> ExcludedDomains);

public sealed record ResearchProjectContext(string Name, string? Instructions, string? ContextNotes);

public sealed record ResearchPlan(
    string ResearchQuestion,
    string Objective,
    IReadOnlyList<string> SearchQueries,
    IReadOnlyList<string> KeyTopics,
    string? GeographicFocus,
    string? TimePeriod,
    IReadOnlyList<string> DesiredSourceTypes);

public sealed record ResearchSourceCandidate(
    string CitationId,
    string? Url,
    string? CanonicalUrl,
    string Title,
    string Domain,
    string? Publisher,
    DateTime? PublishedAt,
    DateTime RetrievedAt,
    string SourceType,
    string? Snippet,
    string? ExtractedText,
    string? SearchQuery,
    int Rank,
    bool IsSelected,
    string? MetadataJson,
    Guid? StoredFileId = null);

public sealed record ResearchEvidenceCandidate(
    string CitationId,
    string Topic,
    string Excerpt,
    string? Context,
    DateTime? PublishedAt);

public sealed class ResearchDraft
{
    public string Title { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public string Language { get; set; } = LanguageCodes.English;
    public string ExecutiveSummary { get; set; } = string.Empty;
    public List<ResearchReportBlock> KeyFindings { get; set; } = [];
    public List<ResearchSection> Sections { get; set; } = [];
    public string Conclusion { get; set; } = string.Empty;
    public List<string> Sources { get; set; } = [];
}

public sealed class ResearchSection
{
    public string Heading { get; set; } = string.Empty;
    public List<ResearchReportBlock> Blocks { get; set; } = [];
}

public sealed class ResearchReportBlock
{
    public string Type { get; set; } = ResearchBlockTypes.Paragraph;
    public string? Text { get; set; }
    public List<string>? Items { get; set; }
    public List<ResearchTableRow>? Rows { get; set; }
    public List<string> CitationIds { get; set; } = [];
}

public sealed class ResearchTableRow
{
    public List<string> Cells { get; set; } = [];
}

public sealed record ResearchReportResult(
    Guid AssetId,
    IReadOnlyList<ResearchRepresentationResult> Representations,
    string Title,
    string Language,
    string ExecutiveSummary,
    IReadOnlyList<ResearchReportBlock> KeyFindings,
    int SourceCount,
    IReadOnlyList<ResearchSourceDto> Sources);

public sealed record ResearchRepresentationResult(Guid Id, string Type, string FileName, string ContentType);

public sealed record ResearchSourceDto(
    string CitationId,
    string? Url,
    string Title,
    string Domain,
    string? Publisher,
    DateTime? PublishedAt,
    DateTime RetrievedAt,
    string SourceType,
    string? Snippet,
    string? SearchQuery,
    int Rank,
    bool IsSelected);

public static class ResearchGenerationContractMapper
{
    public static ResearchGenerationInput ToInput(ResearchGenerationRequest request)
    {
        return new ResearchGenerationInput(
            request.WorkspaceId,
            request.ProjectId,
            request.Question?.Trim() ?? string.Empty,
            string.IsNullOrWhiteSpace(request.Title) ? "Taslim research report" : request.Title.Trim(),
            Normalize(request.Depth, ResearchGenerationDefaults.DefaultDepth),
            Normalize(request.ReportType, ResearchGenerationDefaults.DefaultReportType),
            Normalize(request.Language, ResearchGenerationDefaults.DefaultLanguage),
            NormalizeOptional(request.Audience),
            NormalizeOptional(request.GeographicFocus),
            NormalizeOptional(request.TimePeriod),
            NormalizeOptional(request.AdditionalInstructions),
            ParseDomains(request.PreferredDomains),
            ParseDomains(request.ExcludedDomains),
            request.UseWebSources,
            request.AttachmentIds.Distinct().ToArray());
    }

    public static string Normalize(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim().ToLowerInvariant();

    public static string? NormalizeOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static IReadOnlyList<string> ParseDomains(string? value) =>
        (value ?? string.Empty).Split(new[] { ',', '\n', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.Trim().ToLowerInvariant())
            .Where(item => item.Length is >= 3 and <= 120)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToArray();

    public static string SerializeInput(ResearchGenerationInput input) => JsonSerializer.Serialize(input);

    public static bool TryDeserializeInput(string json, out ResearchGenerationInput? input)
    {
        try
        {
            input = JsonSerializer.Deserialize<ResearchGenerationInput>(json);
            return input is not null;
        }
        catch (JsonException)
        {
            input = null;
            return false;
        }
    }
}

public static class ResearchGenerationDefaults
{
    public const string DefaultDepth = "standard";
    public const string DefaultReportType = "research_report";
    public const string DefaultLanguage = "auto";
    public static readonly IReadOnlySet<string> Depths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "quick", "standard", "deep" };
    public static readonly IReadOnlySet<string> ReportTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "research_report", "market_research", "competitor_research", "company_research", "product_research", "industry_research", "general_research" };
    public static readonly IReadOnlySet<string> Languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto", "en", "ar", "ku" };
    public static readonly IReadOnlySet<string> AttachmentExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".pdf", ".docx", ".txt", ".md", ".csv", ".xlsx" };

    public static int MaxQueries(string depth) => depth.ToLowerInvariant() switch { "quick" => 3, "deep" => 10, _ => 6 };
    public static int MaxSources(string depth) => depth.ToLowerInvariant() switch { "quick" => 8, "deep" => 24, _ => 16 };
}

public static class ResearchGenerationRequestValidator
{
    public static void Validate(ResearchGenerationInput input, ResearchGenerationOptions options)
    {
        if (input.WorkspaceId == Guid.Empty) Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "A workspace is required.");
        if (input.Question.Length < 3 || input.Question.Length > options.MaxQuestionCharacters) Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "The research question is too short or too long.");
        if (input.Title.Length is < 1 or > 160) Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "The report title is invalid.");
        if (!ResearchGenerationDefaults.Depths.Contains(input.Depth)) Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "The selected research depth is not supported.");
        if (!ResearchGenerationDefaults.ReportTypes.Contains(input.ReportType)) Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "The selected report type is not supported.");
        if (!ResearchGenerationDefaults.Languages.Contains(input.Language)) Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "The selected research language is not supported.");
        if (input.AttachmentIds.Count > options.MaxAttachments) Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "Choose no more than the allowed number of source files.");
        if (input.PreferredDomains.Count > 100 || input.ExcludedDomains.Count > 100) Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "Too many domain preferences were supplied.");
        if (input.Audience?.Length > 400 || input.GeographicFocus?.Length > 240 || input.TimePeriod?.Length > 120 || input.AdditionalInstructions?.Length > 3_000)
            Invalid(GenerationJobErrorCodes.ResearchRequestInvalid, "Optional research guidance is too long.");
        if (input.UseWebSources && !options.WebSourcesEnabled)
            Invalid(GenerationJobErrorCodes.ResearchWebSourcesUnavailable, "Web research is not available right now.");
        if (input.AttachmentIds.Count > 0 && !options.UserProvidedSourcesEnabled)
            Invalid(GenerationJobErrorCodes.ResearchUserSourcesUnavailable, "Uploaded research sources are not available right now.");
        if (!input.UseWebSources && input.AttachmentIds.Count == 0) Invalid(GenerationJobErrorCodes.ResearchSourceUnavailable, "Choose a source file or enable web sources.");

        static void Invalid(string code, string message) => throw new ResearchRequestValidationException(code, message);
    }
}

public sealed class ResearchRequestValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class ResearchGenerationErrorCodes
{
    public const string PricingUnavailable = "RESEARCH_PRICING_UNAVAILABLE";
}

public sealed class ResearchOutputValidationException : Exception
{
    internal AiUsageMetadata? ReportUsage { get; init; }
}
public sealed class ResearchCitationValidationException : Exception;
public sealed class ResearchContextLimitException : Exception;

public static class ResearchGenerationCostEstimator
{
    public static decimal? Estimate(ResearchGenerationOptions options)
    {
        if (!options.EstimatedOutputUsdPer1KTokens.HasValue) return null;
        try
        {
            return decimal.Round(Math.Max(0m, options.MaxOutputTokens / 1_000m * options.EstimatedOutputUsdPer1KTokens.Value), 8, MidpointRounding.AwayFromZero);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    public static GenerationCostEstimate Quote(ResearchGenerationOptions options, bool includeWebSearch)
    {
        var components = new List<GenerationCostComponent>();
        var unknownReasons = new List<string>();
        decimal total = 0m;
        var arithmeticFailed = options.MaxContextCharacters < 0 || options.MaxOutputTokens < 0;

        void Add(GenerationCostDimension dimension, decimal quantity, string unit, decimal? unitPrice, string rateKey)
        {
            decimal? amount = null;
            if (unitPrice.HasValue && !arithmeticFailed)
            {
                try
                {
                    amount = decimal.Round(checked(quantity * unitPrice.Value), 8, MidpointRounding.AwayFromZero);
                    total = checked(total + amount.Value);
                }
                catch (OverflowException)
                {
                    arithmeticFailed = true;
                    amount = null;
                }
            }
            components.Add(new GenerationCostComponent(dimension, quantity, unit, unitPrice, amount, rateKey));
            if (!unitPrice.HasValue) unknownReasons.Add(rateKey);
        }

        if (includeWebSearch)
            Add(GenerationCostDimension.ProviderFixed, 1m, "search stage", options.EstimatedSearchStageUsd, "ResearchGeneration:EstimatedSearchStageUsd");

        var inputTokensInThousands = decimal.Ceiling(Math.Max(0, options.MaxContextCharacters) / 4m) / 1_000m;
        Add(GenerationCostDimension.TextInputTokens, inputTokensInThousands, "1,000 tokens", options.EstimatedInputUsdPer1KTokens, "ResearchGeneration:EstimatedInputUsdPer1KTokens");
        var outputTokensInThousands = Math.Max(0, options.MaxOutputTokens) / 1_000m;
        Add(GenerationCostDimension.TextOutputTokens, outputTokensInThousands, "1,000 tokens", options.EstimatedOutputUsdPer1KTokens, "ResearchGeneration:EstimatedOutputUsdPer1KTokens");

        if (arithmeticFailed) unknownReasons.Add("research_quote_out_of_range");
        var isKnown = unknownReasons.Count == 0;
        return new GenerationCostEstimate(
            isKnown,
            isKnown ? total : null,
            UsageCurrencies.Usd,
            options.PricingVersion,
            null,
            options.PricingSource,
            components,
            isKnown ? null : string.Join(";", unknownReasons.Distinct(StringComparer.Ordinal)));
    }

    /// <summary>
    /// Quotes the exact server-selected report model plus the direct Research web-search route.
    /// Search is reserved at the hosted Responses web-search context ceiling, one built-in
    /// web-search call, and the configured output-token ceiling. Report input is reserved at the selected model's
    /// context-window ceiling. The adapters enforce the same output/tool caps before dispatch.
    /// </summary>
    public static GenerationCostEstimate Quote(
        ResearchGenerationOptions options,
        bool includeWebSearch,
        IAiModelRouter modelRouter,
        AiModelCatalog modelCatalog,
        string? openAiBaseUrl)
    {
        const int gpt55ContextWindow = 1_050_000;
        const int hostedWebSearchContextWindow = 128_000;
        const int gpt55LongContextThreshold = 272_000;
        const decimal webSearchUsdPerThousandCalls = 10m;
        const decimal maximumStoredUsd = 9_999_999_999.99999999m;
        const string webSearchPriceSource = "https://developers.openai.com/api/docs/pricing";
        const string gpt55PriceSource = "https://developers.openai.com/api/docs/models/gpt-5.5";

        if (options.MaxOutputTokens < 16)
            return GenerationCostEstimate.Unknown("research_output_cap_invalid");

        var regionalMarkup = OpenAiRegionalMarkup(openAiBaseUrl);
        if (regionalMarkup is null)
            return GenerationCostEstimate.Unknown("research_provider_route_unpriced");

        var components = new List<GenerationCostComponent>();
        var pricingVersions = new List<string>();
        var pricingSources = new List<string>();
        decimal total = 0m;
        var arithmeticFailed = false;

        if (includeWebSearch)
        {
            if (options.MaxSearchToolCalls is < 1 or > 10)
                return GenerationCostEstimate.Unknown("research_search_tool_call_cap_invalid");
            var maxSearchToolCalls = options.MaxSearchToolCalls;
            var configuredSearchModelName = string.IsNullOrWhiteSpace(options.SearchModel) ? "gpt-5.5" : options.SearchModel.Trim();
            var configuredSearchModel = modelCatalog.Find(configuredSearchModelName);
            var isPublishedGpt55 = configuredSearchModelName.Equals("gpt-5.5", StringComparison.OrdinalIgnoreCase)
                || configuredSearchModelName.Equals("gpt-5.5-2026-04-23", StringComparison.OrdinalIgnoreCase);
            if (!isPublishedGpt55 && configuredSearchModel is null)
                return GenerationCostEstimate.Unknown("research_search_model_pricing_missing");
            if (configuredSearchModel is not null
                && (!configuredSearchModel.Enabled || !string.Equals(configuredSearchModel.ProviderKey, "openai", StringComparison.OrdinalIgnoreCase)))
                return GenerationCostEstimate.Unknown("research_search_model_route_unpriced");

            var searchContextWindow = Math.Min(
                isPublishedGpt55 ? gpt55ContextWindow : configuredSearchModel!.ContextWindow,
                hostedWebSearchContextWindow);
            if (searchContextWindow <= options.MaxOutputTokens)
                return GenerationCostEstimate.Unknown("research_search_context_cap_invalid");

            var searchInputCap = searchContextWindow - options.MaxOutputTokens;
            var searchIsLongContext = isPublishedGpt55 && searchInputCap > gpt55LongContextThreshold;
            decimal searchInputRate;
            decimal searchCachedInputRate;
            decimal searchOutputRate;
            if (isPublishedGpt55)
            {
                // GPT-5.5 published standard rates, using the published long-context schedule
                // whenever the reserved ceiling can cross 272K input tokens.
                searchInputRate = searchIsLongContext ? 10m : 5m;
                searchCachedInputRate = searchIsLongContext ? 1m : 0.5m;
                searchOutputRate = searchIsLongContext ? 45m : 30m;
                if (configuredSearchModel is not null)
                {
                    if (configuredSearchModel.InputPricePerMillion is < 0m
                        || configuredSearchModel.CachedInputPricePerMillion is < 0m
                        || configuredSearchModel.OutputPricePerMillion is < 0m)
                        return GenerationCostEstimate.Unknown("research_search_model_pricing_invalid");
                    searchInputRate = Math.Max(searchInputRate, configuredSearchModel.InputPricePerMillion.GetValueOrDefault());
                    searchCachedInputRate = Math.Max(searchCachedInputRate, configuredSearchModel.CachedInputPricePerMillion.GetValueOrDefault());
                    searchOutputRate = Math.Max(searchOutputRate, configuredSearchModel.OutputPricePerMillion.GetValueOrDefault());
                }
                pricingVersions.Add("openai-gpt-5.5-standard-2026-12-03");
                pricingSources.Add(gpt55PriceSource);
                pricingSources.Add(webSearchPriceSource);
            }
            else
            {
                if (searchIsLongContext
                    || configuredSearchModel!.InputPricePerMillion is null
                    || configuredSearchModel.CachedInputPricePerMillion is null
                    || configuredSearchModel.OutputPricePerMillion is null)
                    return GenerationCostEstimate.Unknown("research_search_model_pricing_missing");
                searchInputRate = configuredSearchModel.InputPricePerMillion.Value;
                searchCachedInputRate = configuredSearchModel.CachedInputPricePerMillion.Value;
                searchOutputRate = configuredSearchModel.OutputPricePerMillion.Value;
                if (string.IsNullOrWhiteSpace(configuredSearchModel.PricingVersion)
                    || string.IsNullOrWhiteSpace(configuredSearchModel.PricingSource))
                    return GenerationCostEstimate.Unknown("research_search_model_pricing_unversioned");
                pricingVersions.Add(configuredSearchModel.PricingVersion);
                pricingSources.Add(configuredSearchModel.PricingSource);
                pricingSources.Add(webSearchPriceSource);
            }

            if (options.EstimatedSearchStageUsd is < 0m
                || options.EstimatedInputUsdPer1KTokens is < 0m
                || options.EstimatedOutputUsdPer1KTokens is < 0m)
                return GenerationCostEstimate.Unknown("research_pricing_invalid");
            var configuredSearchFixedUsd = options.EstimatedSearchStageUsd ?? 0m;
            var searchFixedUsd = Math.Max(webSearchUsdPerThousandCalls * maxSearchToolCalls / 1_000m, configuredSearchFixedUsd);
            if (!TryResearchRatePerMillion(options.EstimatedInputUsdPer1KTokens, out var specificInputRate)
                || !TryResearchRatePerMillion(options.EstimatedOutputUsdPer1KTokens, out var specificOutputRate))
                return GenerationCostEstimate.Unknown("research_pricing_invalid");
            searchInputRate = Math.Max(searchInputRate, Math.Max(searchCachedInputRate, specificInputRate));
            searchOutputRate = Math.Max(searchOutputRate, specificOutputRate);

            AddBounded(GenerationCostDimension.ProviderFixed, maxSearchToolCalls, "web_search call",
                searchFixedUsd / maxSearchToolCalls, "openai:web_search:$10-per-1000-calls");
            // Each additional hosted search can return a new context window of billable input.
            // The output cap applies to the entire response.
            var totalSearchInputCap = searchInputCap + (maxSearchToolCalls - 1) * searchContextWindow;
            AddBounded(GenerationCostDimension.TextInputTokens, totalSearchInputCap, "tokens", searchInputRate,
                "openai:" + configuredSearchModelName + ":input-context-maximum",
                regionalMarkup.Value);
            AddBounded(GenerationCostDimension.TextOutputTokens, options.MaxOutputTokens, "tokens", searchOutputRate,
                "openai:" + configuredSearchModelName + ":output-cap",
                regionalMarkup.Value);
            if (configuredSearchModel?.PricingVersion is { Length: > 0 } searchVersion)
                pricingVersions.Add(searchVersion);
            if (configuredSearchModel?.PricingSource is { Length: > 0 } searchSource)
                pricingSources.Add(searchSource);
        }

        AiProviderSelection reportSelection;
        try
        {
            reportSelection = modelRouter.Select(new AiChatRequest(
                [new AiChatMessage("user", string.Empty)],
                "You are Taslim Research Studio. Return only the required JSON research draft.",
                options.ReportTier,
                MaxOutputTokens: options.MaxOutputTokens,
                StructuredOutput: ResearchStructuredOutput.Spec) { Department = "research" });
        }
        catch (AiProviderUnavailableException)
        {
            return GenerationCostEstimate.Unknown("research_report_route_unavailable");
        }

        var reportModel = modelCatalog.Find(reportSelection.ModelKey);
        if (reportModel is null || !reportModel.Enabled
            || !string.Equals(reportModel.ProviderKey, reportSelection.ProviderKey, StringComparison.OrdinalIgnoreCase)
            || reportModel.ContextWindow <= options.MaxOutputTokens)
            return GenerationCostEstimate.Unknown("research_report_model_pricing_missing");
        if (reportModel.InputPricePerMillion is null
            || reportModel.CachedInputPricePerMillion is null
            || reportModel.OutputPricePerMillion is null
            || reportModel.InputPricePerMillion < 0m
            || reportModel.CachedInputPricePerMillion < 0m
            || reportModel.OutputPricePerMillion < 0m)
            return GenerationCostEstimate.Unknown("research_report_model_pricing_missing");
        if (string.IsNullOrWhiteSpace(reportModel.PricingVersion) || string.IsNullOrWhiteSpace(reportModel.PricingSource))
            return GenerationCostEstimate.Unknown("research_report_model_pricing_unversioned");
        if (options.EstimatedInputUsdPer1KTokens is < 0m || options.EstimatedOutputUsdPer1KTokens is < 0m)
            return GenerationCostEstimate.Unknown("research_pricing_invalid");

        if (!TryResearchRatePerMillion(options.EstimatedInputUsdPer1KTokens, out var researchInputRate)
            || !TryResearchRatePerMillion(options.EstimatedOutputUsdPer1KTokens, out var researchOutputRate))
            return GenerationCostEstimate.Unknown("research_pricing_invalid");
        var reportInputRate = Math.Max(reportModel.InputPricePerMillion.Value, reportModel.CachedInputPricePerMillion.Value);
        reportInputRate = Math.Max(reportInputRate, researchInputRate);
        var reportOutputRate = Math.Max(reportModel.OutputPricePerMillion.Value, researchOutputRate);
        var reportInputCap = reportModel.ContextWindow - options.MaxOutputTokens;
        AddBounded(GenerationCostDimension.TextInputTokens, reportInputCap, "tokens", reportInputRate,
            "report:" + reportModel.ModelKey + ":input-context-maximum", regionalMarkup.Value);
        AddBounded(GenerationCostDimension.TextOutputTokens, options.MaxOutputTokens, "tokens", reportOutputRate,
            "report:" + reportModel.ModelKey + ":output-cap", regionalMarkup.Value);
        if (reportModel.PricingVersion is { Length: > 0 } reportVersion)
            pricingVersions.Add(reportVersion);
        if (reportModel.PricingSource is { Length: > 0 } reportSource)
            pricingSources.Add(reportSource);
        if (options.PricingVersion is { Length: > 0 } researchVersion)
            pricingVersions.Add(researchVersion);
        if (options.PricingSource is { Length: > 0 } researchSource)
            pricingSources.Add(researchSource);

        if (arithmeticFailed || total > maximumStoredUsd)
            return GenerationCostEstimate.Unknown("research_quote_out_of_range");
        return new GenerationCostEstimate(
            true,
            total,
            UsageCurrencies.Usd,
            string.Join(";", pricingVersions.Distinct(StringComparer.Ordinal)),
            reportModel.PricingEffectiveDateUtc,
            string.Join(";", pricingSources.Distinct(StringComparer.Ordinal)),
            components);

        void AddBounded(GenerationCostDimension dimension, int quantity, string unit, decimal unitRate, string rateKey, decimal markup = 1m)
        {
            if (arithmeticFailed)
            {
                components.Add(new GenerationCostComponent(dimension, quantity, unit, unitRate, null, rateKey));
                return;
            }
            try
            {
                var amount = dimension == GenerationCostDimension.ProviderFixed
                    ? decimal.Ceiling(checked(quantity * unitRate * markup * 100_000_000m)) / 100_000_000m
                    : decimal.Ceiling(checked(quantity * unitRate * markup * 100m)) / 100_000_000m;
                total = checked(total + amount);
                components.Add(new GenerationCostComponent(dimension, quantity, unit, unitRate, amount, rateKey));
            }
            catch (OverflowException)
            {
                arithmeticFailed = true;
                components.Add(new GenerationCostComponent(dimension, quantity, unit, unitRate, null, rateKey));
            }
        }
    }

    private static decimal? OpenAiRegionalMarkup(string? baseUrl)
    {
        var value = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com/v1" : baseUrl;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        if (string.Equals(uri.Host, "api.openai.com", StringComparison.OrdinalIgnoreCase)) return 1m;
        if (uri.Host.EndsWith(".api.openai.com", StringComparison.OrdinalIgnoreCase)) return 1.1m;
        return null;
    }

    private static bool TryResearchRatePerMillion(decimal? perThousand, out decimal perMillion)
    {
        try
        {
            perMillion = checked(perThousand.GetValueOrDefault() * 1_000m);
            return perMillion >= 0m;
        }
        catch (OverflowException)
        {
            perMillion = 0m;
            return false;
        }
    }
}

public static class ResearchBlockTypes
{
    public const string Paragraph = "paragraph";
    public const string Bullets = "bullets";
    public const string NumberedList = "numbered_list";
    public const string Table = "table";
    public const string KeyFinding = "key_finding";
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Paragraph, Bullets, NumberedList, Table, KeyFinding };
}

public static class ResearchDraftValidator
{
    public static void Validate(ResearchDraft draft, IReadOnlySet<string> sourceCitationIds, ResearchGenerationOptions options)
    {
        if (string.IsNullOrWhiteSpace(draft.Title) || draft.Title.Length > 255 || string.IsNullOrWhiteSpace(draft.ExecutiveSummary) || draft.ExecutiveSummary.Length > options.MaxReportBlockCharacters)
            throw new ResearchOutputValidationException();
        if (!ResearchGenerationDefaults.Languages.Contains(draft.Language) || draft.Sections.Count < 1 || draft.Sections.Count > options.MaxSections || draft.KeyFindings.Count > options.MaxKeyFindings)
            throw new ResearchOutputValidationException();
        if (draft.Conclusion.Length > options.MaxReportBlockCharacters || draft.Sources.Count > options.MaxSourceCount)
            throw new ResearchOutputValidationException();
        var blocks = draft.Sections.Sum(section => section.Blocks.Count) + draft.KeyFindings.Count;
        if (blocks < 1 || blocks > options.MaxBlocks) throw new ResearchOutputValidationException();
        foreach (var citation in draft.Sources.Concat(draft.KeyFindings.SelectMany(item => item.CitationIds)).Concat(draft.Sections.SelectMany(section => section.Blocks.SelectMany(item => item.CitationIds))))
            if (!sourceCitationIds.Contains(citation)) throw new ResearchCitationValidationException();
        foreach (var section in draft.Sections)
        {
            if (string.IsNullOrWhiteSpace(section.Heading) || section.Heading.Length > options.MaxHeadingCharacters) throw new ResearchOutputValidationException();
            foreach (var block in section.Blocks)
            {
                ValidateBlock(block, options);
                ValidateFactualBlockCitations(block);
            }
        }
        foreach (var block in draft.KeyFindings)
        {
            ValidateBlock(block, options);
            ValidateFactualBlockCitations(block);
        }
    }

    private static void ValidateFactualBlockCitations(ResearchReportBlock block)
    {
        if (block.CitationIds.Count == 0) throw new ResearchCitationValidationException();
    }

    private static void ValidateBlock(ResearchReportBlock block, ResearchGenerationOptions options)
    {
        if (!ResearchBlockTypes.Supported.Contains(block.Type)) throw new ResearchOutputValidationException();
        if ((block.Text?.Length ?? 0) > options.MaxReportBlockCharacters) throw new ResearchOutputValidationException();
        if (block.Items is { Count: > 40 } || block.Rows is { Count: > 100 } || block.CitationIds.Count > options.MaxCitationsPerBlock) throw new ResearchOutputValidationException();
        if (block.Items?.Any(item => item.Length > options.MaxReportBlockCharacters) == true) throw new ResearchOutputValidationException();
        if (block.Rows?.Any(row => row.Cells.Count > 12 || row.Cells.Any(cell => cell.Length > options.MaxReportBlockCharacters)) == true) throw new ResearchOutputValidationException();
        if (ContainsMarkup(block.Text) || block.Items?.Any(ContainsMarkup) == true || block.Rows?.SelectMany(row => row.Cells).Any(ContainsMarkup) == true) throw new ResearchOutputValidationException();
    }

    private static bool ContainsMarkup(string? value) => value?.Contains('<') == true || value?.Contains('>') == true;
}
