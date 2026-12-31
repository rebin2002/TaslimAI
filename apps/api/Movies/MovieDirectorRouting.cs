using System.Text.Json;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;

namespace Taslim.Api.Movies;

/// <summary>
/// Creative work types are internal routing inputs. They are deliberately not exposed as
/// provider or model identifiers in Movie Director contracts.
/// </summary>
public static class DirectorCreativeTaskTypes
{
    public const string PlanScenes = DirectorScenePlanActionTypes.PlanScenes;
    public const string DevelopPremise = DirectorStoryActionTypes.DevelopPremise;
    public const string ImproveLogline = DirectorStoryActionTypes.ImproveLogline;
    public const string ExpandSynopsis = DirectorStoryActionTypes.ExpandSynopsis;
    public const string CreateOrRefineTreatment = DirectorStoryActionTypes.CreateOrRefineTreatment;
    public const string ProposeScreenplayScene = DirectorStoryActionTypes.ProposeScreenplayScene;
    public const string RewriteSelectedPassage = DirectorStoryActionTypes.RewriteSelectedPassage;
    public const string ImproveDialogue = DirectorStoryActionTypes.ImproveDialogue;
    public const string TightenPacing = DirectorStoryActionTypes.TightenPacing;
    public const string IdentifyInconsistencies = DirectorStoryActionTypes.IdentifyInconsistencies;
    public const string PlanShots = "plan_shots";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        PlanScenes,
        DevelopPremise, ImproveLogline, ExpandSynopsis, CreateOrRefineTreatment,
        ProposeScreenplayScene, RewriteSelectedPassage, ImproveDialogue, TightenPacing,
        IdentifyInconsistencies, PlanShots,
    };
}

public sealed record DirectorCreativeRoutingRequest(
    string TaskType,
    int Importance,
    int Complexity,
    int BudgetSensitivity,
    string RequestedQuality = DirectorQualityLevels.Auto,
    decimal? BudgetLimitUsd = null,
    int InputTokens = 1_000,
    int OutputTokens = 0);

public sealed record DirectorCreativeCostRequest(
    string QualityLevel,
    int InputTokens,
    int OutputTokens);

public sealed record DirectorCreativeQualityRecommendation(
    string TaskType,
    string QualityLevel,
    string SelectionMode,
    string AiCoreTier,
    decimal ImportanceScore,
    decimal ComplexityScore,
    decimal BudgetSensitivityScore,
    decimal? EstimatedCostUsd,
    IReadOnlyList<string> Reasons,
    bool BudgetConstrained);

public interface IDirectorCreativeCostEstimator
{
    DirectorCostEstimate Estimate(DirectorCreativeCostRequest request);
}

/// <summary>
/// Uses the existing AI Core router and catalog-backed cost calculator. The selected
/// provider/model never leaves this internal boundary.
/// </summary>
public sealed class DirectorCreativeCostEstimator(
    IAiModelRouter router,
    IAiCostCalculator costCalculator) : IDirectorCreativeCostEstimator
{
    public DirectorCostEstimate Estimate(DirectorCreativeCostRequest request)
    {
        var aiTier = DirectorQualityRouting.ToAiCoreTier(request.QualityLevel);
        var aiRequest = new AiChatRequest(
            [],
            "Internal Movie Director creative cost estimate.",
            aiTier,
            MaxOutputTokens: Math.Clamp(request.OutputTokens, 1, 32_000),
            JsonMode: true,
            StructuredOutput: DirectorStoryAiSchema.Spec) { Department = "movie-writing" };

        AiProviderSelection selection;
        try
        {
            selection = router.Select(aiRequest);
        }
        catch (AiProviderUnavailableException)
        {
            return new(false, null, UsageCurrencies.Usd, "ai_provider_unavailable");
        }

        var usage = new AiUsageMetadata(
            selection.ProviderKey,
            selection.ModelKey,
            Math.Max(0, request.InputTokens),
            null,
            Math.Max(0, request.OutputTokens),
            null,
            null,
            0,
            "estimate",
            selection.IsTestProvider);
        var amount = costCalculator.Calculate(usage);
        return amount.HasValue
            ? new(true, amount, UsageCurrencies.Usd, null)
            : new(false, null, UsageCurrencies.Usd, "ai_pricing_unavailable");
    }
}

/// <summary>
/// Maps the four customer-facing Movie quality tiers to the existing three AI Core
/// capability tiers. Studio is a quality tier, not a new AI Core tier or provider.
/// </summary>
public static class DirectorQualityRouting
{
    public static string ToAiCoreTier(string qualityLevel) => NormalizeQuality(qualityLevel) switch
    {
        DirectorQualityLevels.Fast => "Fast",
        DirectorQualityLevels.Standard => "Smart",
        DirectorQualityLevels.Cinematic => "Advanced",
        DirectorQualityLevels.Studio => "Advanced",
        _ => "Fast",
    };

    public static string NormalizeQuality(string? qualityLevel) => DirectorQualityLevels.QualityTiers
        .FirstOrDefault(item => string.Equals(item, qualityLevel?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? DirectorQualityLevels.Fast;

    public static int QualityRank(string qualityLevel) => NormalizeQuality(qualityLevel) switch
    {
        DirectorQualityLevels.Fast => 0,
        DirectorQualityLevels.Standard => 1,
        DirectorQualityLevels.Cinematic => 2,
        DirectorQualityLevels.Studio => 3,
        _ => 0,
    };

    public static string QualityAtRank(int rank) => Math.Clamp(rank, 0, 3) switch
    {
        0 => DirectorQualityLevels.Fast,
        1 => DirectorQualityLevels.Standard,
        2 => DirectorQualityLevels.Cinematic,
        _ => DirectorQualityLevels.Studio,
    };
}

public static class DirectorCreativeRoutingProfiles
{
    public static (int ComplexityBias, int OutputTokens) For(string taskType) => taskType.Trim().ToLowerInvariant() switch
    {
        DirectorCreativeTaskTypes.PlanScenes => (20, 3_600),
        DirectorCreativeTaskTypes.DevelopPremise => (-20, 700),
        DirectorCreativeTaskTypes.ImproveLogline => (-20, 700),
        DirectorCreativeTaskTypes.TightenPacing => (-10, 900),
        DirectorCreativeTaskTypes.IdentifyInconsistencies => (-15, 900),
        DirectorCreativeTaskTypes.ExpandSynopsis => (0, 1_400),
        DirectorCreativeTaskTypes.ImproveDialogue => (0, 1_400),
        DirectorCreativeTaskTypes.RewriteSelectedPassage => (5, 1_800),
        DirectorCreativeTaskTypes.ProposeScreenplayScene => (15, 2_400),
        DirectorCreativeTaskTypes.CreateOrRefineTreatment => (25, 3_200),
        DirectorCreativeTaskTypes.PlanShots => (25, 4_200),
        _ => (0, 1_000),
    };
}

public sealed class DirectorCreativeQualityPlanner(IDirectorCreativeCostEstimator costEstimator)
{
    public DirectorCreativeQualityRecommendation Recommend(DirectorCreativeRoutingRequest request)
    {
        var taskType = DirectorCreativeTaskTypes.All.FirstOrDefault(item => string.Equals(item, request.TaskType?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (taskType is null) throw new DirectorValidationException("Choose a supported Director creative task.");
        if (request.BudgetLimitUsd is < 0) throw new DirectorValidationException("Budget limit cannot be negative.");

        var importance = Normalize(request.Importance);
        var complexity = Normalize(request.Complexity);
        var budgetSensitivity = Normalize(request.BudgetSensitivity);
        var profile = DirectorCreativeRoutingProfiles.For(taskType);
        var adjustedComplexity = Math.Clamp(request.Complexity + profile.ComplexityBias, 0, 100);
        complexity = Normalize(adjustedComplexity);
        var score = decimal.Round((importance * 0.45m) + (complexity * 0.35m) + ((1m - budgetSensitivity) * 0.20m), 2);
        var requested = request.RequestedQuality?.Trim() ?? DirectorQualityLevels.Auto;
        var selectionMode = DirectorQualityLevels.Selectable.FirstOrDefault(item => string.Equals(item, requested, StringComparison.OrdinalIgnoreCase)) ?? DirectorQualityLevels.Auto;
        var level = selectionMode == DirectorQualityLevels.Auto
            ? score >= 0.88m ? DirectorQualityLevels.Studio
            : score >= 0.68m ? DirectorQualityLevels.Cinematic
            : score >= 0.42m ? DirectorQualityLevels.Standard
            : DirectorQualityLevels.Fast
            : selectionMode;

        var reasons = new List<string>
        {
            importance >= 0.7m ? "high_story_importance" : "lower_story_importance",
            complexity >= 0.7m ? "high_creative_complexity" : "bounded_creative_complexity",
            budgetSensitivity >= 0.7m ? "budget_sensitive" : "budget_flexible",
            $"task_{taskType}",
        };
        var estimate = Estimate(level, request, profile.OutputTokens);
        var constrained = false;
        if (request.BudgetLimitUsd is decimal budgetLimit)
        {
            if (!estimate.IsKnown || !estimate.AmountUsd.HasValue)
                throw new DirectorValidationException("Budget-limited Director routing requires a known cost estimate.");
            if (estimate.AmountUsd > budgetLimit)
            {
                var selectedAffordableTier = false;
                for (var rank = DirectorQualityRouting.QualityRank(level) - 1; rank >= 0; rank--)
                {
                    var candidate = DirectorQualityRouting.QualityAtRank(rank);
                    var candidateEstimate = Estimate(candidate, request, profile.OutputTokens);
                    if (candidateEstimate.IsKnown && candidateEstimate.AmountUsd.HasValue && candidateEstimate.AmountUsd <= budgetLimit)
                    {
                        level = candidate;
                        estimate = candidateEstimate;
                        constrained = true;
                        selectedAffordableTier = true;
                        reasons.Add("budget_limit_selected_lower_quality");
                        break;
                    }
                }
                if (!selectedAffordableTier)
                    throw new DirectorValidationException("No Director quality tier has a verified cost within the requested budget.");
            }
        }

        return new DirectorCreativeQualityRecommendation(
            taskType,
            level,
            selectionMode,
            DirectorQualityRouting.ToAiCoreTier(level),
            importance,
            complexity,
            budgetSensitivity,
            estimate.AmountUsd,
            reasons,
            constrained);
    }

    private DirectorCostEstimate Estimate(string qualityLevel, DirectorCreativeRoutingRequest request, int profileOutputTokens) =>
        costEstimator.Estimate(new DirectorCreativeCostRequest(
            qualityLevel,
            Math.Clamp(request.InputTokens, 256, 64_000),
            Math.Clamp(request.OutputTokens > 0 ? request.OutputTokens : profileOutputTokens, 1, 32_000)));

    private static decimal Normalize(int value) => Math.Clamp(value, 0, 100) / 100m;
}

public sealed record DirectorStoryAiGeneration(DirectorStoryProposalPlan Plan, AiUsageMetadata? Usage);

/// <summary>
/// Story proposals use the existing AI Core structured-output path. A proposal is
/// created only after the response passes the bounded Story output validator; there
/// is no deterministic creative fallback.
/// </summary>
public sealed class MovieDirectorStoryAiService(
    IChatCompletionService completion,
    DirectorStoryProposalPlanner proposalPlanner,
    DirectorCreativeQualityPlanner qualityPlanner,
    IMovieSynopsisDevelopmentService? synopsisDevelopment = null)
{
    public async Task<DirectorStoryAiGeneration> BuildAsync(
        DirectorProposalRequest request,
        DirectorStoryBoundedContextDto context,
        CancellationToken cancellationToken = default)
    {
        var taskType = DirectorStoryActionTypes.Normalize(request.StoryAction);
        if (taskType is DirectorStoryActionTypes.ExpandSynopsis or DirectorStoryActionTypes.DevelopSynopsis && synopsisDevelopment is not null)
        {
            var synopsisPlan = await proposalPlanner.BuildAsync(request, context, cancellationToken);
            return new(synopsisPlan, null);
        }
        var profile = DirectorCreativeRoutingProfiles.For(taskType);
        var firstStory = taskType == DirectorStoryActionTypes.DevelopPremise && context.CurrentRevision is null && context.ApprovedRevision is null;
        var source = context.CurrentRevision ?? context.ApprovedRevision;
        var output = firstStory ? DirectorStoryAiSchema.FirstStory : DirectorStoryAiSchema.ForRevision(taskType, source);
        var outputTokens = firstStory ? 3_200 : profile.OutputTokens;
        var serializedContext = JsonSerializer.Serialize(context, DirectorJson.Options);
        var routing = qualityPlanner.Recommend(new DirectorCreativeRoutingRequest(
            taskType,
            request.Importance,
            request.Complexity,
            request.BudgetSensitivity,
            request.RequestedQuality,
            request.BudgetLimitUsd,
            Math.Clamp((serializedContext.Length + 3) / 4, 256, 64_000),
            outputTokens));
        var aiRequest = new AiChatRequest(
            [new AiChatMessage("user", JsonSerializer.Serialize(new
            {
                task = taskType,
                goal = request.Goal,
                context,
                targetSceneId = request.TargetSceneId,
                targetElementId = request.TargetElementId,
                selectedPassage = BoundInput(request.SelectedPassage, 20_000),
            }, DirectorJson.Options))],
            firstStory
                ? "You are Taslim Movie Director. Develop a complete first story from the supplied brief and locked guide. Return one JSON object with four distinct, nonempty strings: premise (goal, obstacle and stakes), logline (one sentence), synopsis (the complete arc including the ending), treatment (a concise, chronological visual narrative). Respect runtime, language, characters and continuity. No metadata or markdown."
                : output == DirectorStoryAiSchema.Scene
                    ? "You are Taslim Movie Director. Return JSON containing only proposedScene. Write one concise scene consistent with the locked guide and existing story. Use a unique sceneIdentifier, slugline, brief synopsis and at most 16 short elements. Use Action for visible action and Dialogue for spoken lines in the requested language with the exact characterName. Use null for unused characterName or parenthetical. Do not repeat the treatment or include other sections."
                : output != DirectorStoryAiSchema.Spec
                    ? "You are Taslim Movie Director. Respect the locked guide and requested language. Return only JSON with the requested field: " + output.Schema.GetProperty("required")[0].GetString() + ". Keep it concise. Do not repeat other sections."
                : "You are Taslim Movie Director. Return only the bounded JSON schema. Generate the requested Story work from the supplied context, preserve locked guide constraints, and do not invent provider or model metadata. A response is rejected unless it contains the complete required Story fields for the requested operation.",
            routing.AiCoreTier,
            MaxOutputTokens: outputTokens,
            JsonMode: true,
            StructuredOutput: output) { Department = "movie-writing" };

        AiUsageMetadata? previous = null;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var generation = await completion.CompleteAsync(aiRequest, cancellationToken);
                var usage = generation.Usage;
                if (previous is not null)
                    usage = usage with
                    {
                        InputTokens = previous.InputTokens + usage.InputTokens,
                        CachedInputTokens = (previous.CachedInputTokens ?? 0) + (usage.CachedInputTokens ?? 0),
                        OutputTokens = previous.OutputTokens + usage.OutputTokens,
                        EstimatedCost = previous.EstimatedCost + usage.EstimatedCost,
                        ActualCost = previous.ActualCost + usage.ActualCost,
                        LatencyMs = previous.LatencyMs + usage.LatencyMs,
                    };
                previous = usage;
                if (!DirectorStoryAiDraft.TryParse(generation.Content, out var draft) || draft is null)
                    throw new DirectorStoryCreativeException(DirectorStoryCreativeFailureCodes.Invalid, "The Director could not read the response. Select Create proposal to try again.");
                return new(proposalPlanner.BuildFromAiDraft(request, context, routing, draft), usage);
            }
            catch (Exception error) when (
                error is DirectorStoryCreativeException { Code: DirectorStoryCreativeFailureCodes.Invalid }
                || error is AiProviderException provider && provider.FailureCategory == AiProviderFailureCategories.MalformedResponse)
            {
                if (attempt > 0 || request.BudgetLimitUsd is decimal limit &&
                    (routing.EstimatedCostUsd is not decimal cost || (previous?.ActualCost ?? cost) + cost > limit))
                {
                    if (error is DirectorStoryCreativeException) throw;
                    throw new DirectorStoryCreativeException(DirectorStoryCreativeFailureCodes.Invalid, "The Director could not read the response. Select Create proposal to try again.");
                }
                aiRequest = aiRequest with
                {
                    SystemInstruction = aiRequest.SystemInstruction + " The last response was incomplete. Return a shorter complete JSON object. Follow the schema exactly and omit all commentary."
                };
            }
            catch (Exception exception) when (exception is AiProviderUnavailableException or AiProviderTimeoutException or AiGenerationException or MockAiProviderException)
            {
                throw new DirectorStoryCreativeException(DirectorStoryCreativeFailureCodes.Unavailable, "Story creative generation is currently unavailable. Please try again later.");
            }
        }
    }

    private static string? BoundInput(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null : value.Length <= max ? value.Trim() : value[..max].Trim();
}

public sealed class DirectorStoryAiDraft
{
    public string? Premise { get; set; }
    public string? Logline { get; set; }
    public string? Synopsis { get; set; }
    public string? Treatment { get; set; }
    public string? ReplacementContent { get; set; }
    public List<string>? Findings { get; set; }
    public DirectorStoryAiSceneDraft? ProposedScene { get; set; }

    public static bool TryParse(string? content, out DirectorStoryAiDraft? draft)
    {
        draft = null;
        if (string.IsNullOrWhiteSpace(content)) return false;
        var json = content.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = json.IndexOf('\n');
            var lastFence = json.LastIndexOf("```", StringComparison.Ordinal);
            if (firstLine >= 0 && lastFence > firstLine) json = json[(firstLine + 1)..lastFence].Trim();
        }
        try
        {
            draft = JsonSerializer.Deserialize<DirectorStoryAiDraft>(json, DirectorJson.Options);
            return draft is not null;
        }
        catch (JsonException) { return false; }
    }
}

public sealed class DirectorStoryAiSceneDraft
{
    public string? SceneIdentifier { get; set; }
    public int? ActNumber { get; set; }
    public int? SequenceNumber { get; set; }
    public Guid? MovieSceneId { get; set; }
    public string? Slugline { get; set; }
    public string? Synopsis { get; set; }
    public List<DirectorStoryAiElementDraft>? Elements { get; set; }
}

public sealed class DirectorStoryAiElementDraft
{
    public string? ElementType { get; set; }
    public string? Content { get; set; }
    public string? CharacterName { get; set; }
    public string? Parenthetical { get; set; }
}

public static class DirectorStoryAiSchema
{
    public static AiStructuredOutputSpec ForRevision(string action, DirectorStoryRevisionContext? source)
    {
        // The planner fills unchanged sections from the source. A partial source still
        // needs the general schema so the model can supply missing sections.
        if (source is null || string.IsNullOrWhiteSpace(source.Premise) || string.IsNullOrWhiteSpace(source.Logline)
            || string.IsNullOrWhiteSpace(source.Synopsis) || string.IsNullOrWhiteSpace(source.Treatment))
            return Spec;
        if (action == DirectorStoryActionTypes.ProposeScreenplayScene) return Scene;
        var field = action switch
        {
            DirectorStoryActionTypes.DevelopPremise => "premise",
            DirectorStoryActionTypes.ImproveLogline => "logline",
            DirectorStoryActionTypes.CreateOrRefineTreatment => "treatment",
            DirectorStoryActionTypes.TightenPacing => "synopsis",
            DirectorStoryActionTypes.RewriteSelectedPassage or DirectorStoryActionTypes.ImproveDialogue => "replacementContent",
            _ => null,
        };
        if (field is null) return Spec;
        return new("taslim_movie_director_story", JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { field },
            properties = new Dictionary<string, object> { [field] = new { type = "string" } },
        }));
    }

    public static readonly AiStructuredOutputSpec Scene = new(
        "taslim_movie_director_story",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "proposedScene" },
            properties = new
            {
                proposedScene = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "sceneIdentifier", "slugline", "synopsis", "elements" },
                    properties = new
                    {
                        sceneIdentifier = new { type = "string" },
                        slugline = new { type = "string" },
                        synopsis = new { type = "string" },
                        elements = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                additionalProperties = false,
                                required = new[] { "elementType", "content", "characterName", "parenthetical" },
                                properties = new
                                {
                                    elementType = new { type = "string", @enum = new[] { "Action", "Dialogue", "Parenthetical", "Transition", "Note" } },
                                    content = new { type = "string" },
                                    characterName = new { type = new[] { "string", "null" } },
                                    parenthetical = new { type = new[] { "string", "null" } },
                                },
                            },
                        },
                    },
                },
            },
        }));

    public static readonly AiStructuredOutputSpec FirstStory = new(
        "taslim_first_story",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "premise", "logline", "synopsis", "treatment" },
            properties = new
            {
                premise = new { type = "string" },
                logline = new { type = "string" },
                synopsis = new { type = "string" },
                treatment = new { type = "string" },
            },
        }));

    public static readonly AiStructuredOutputSpec Spec = new(
        "taslim_movie_director_story",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                premise = new { type = new[] { "string", "null" } },
                logline = new { type = new[] { "string", "null" } },
                synopsis = new { type = new[] { "string", "null" } },
                treatment = new { type = new[] { "string", "null" } },
                replacementContent = new { type = new[] { "string", "null" } },
                findings = new { type = "array", items = new { type = "string" } },
                proposedScene = new
                {
                    type = new[] { "object", "null" },
                    additionalProperties = false,
                    properties = new
                    {
                        sceneIdentifier = new { type = new[] { "string", "null" } },
                        actNumber = new { type = new[] { "integer", "null" } },
                        sequenceNumber = new { type = new[] { "integer", "null" } },
                        movieSceneId = new { type = new[] { "string", "null" } },
                        slugline = new { type = new[] { "string", "null" } },
                        synopsis = new { type = new[] { "string", "null" } },
                        elements = new { type = new[] { "array", "null" }, items = new { type = "object" } },
                    },
                },
            },
        }),
        Description: "Bounded Movie Story creative output.",
        Strict: false);
}
