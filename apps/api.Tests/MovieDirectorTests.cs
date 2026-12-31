using System.Runtime.CompilerServices;
using Taslim.Api.Ai;
using Taslim.Api.Movies;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieDirectorTests
{
    [Fact]
    public void Scene_room_exposes_scene_planning_and_ready_shot_planning_actions()
    {
        var sceneId = Guid.NewGuid();
        var shotId = Guid.NewGuid();
        var target = new DirectorContextTargetDto(DirectorContextTargetTypes.Scene, sceneId, null, sceneId, null, null, null);
        var scene = new DirectorSceneContext(sceneId, 1, "Harbor", "Mara enters.", 30, null,
        [new DirectorShotContext(shotId, 1, "Mara enters the harbor.", null, null, 5, null, null, null)]);

        var context = DirectorRoomAwareness.Build(DirectorRoomTypes.Scene, true, sceneId, shotId, target, [scene], null);

        Assert.Equal(DirectorRoomTypes.Scene, context.Room);
        Assert.Equal([DirectorActionTypes.ScenePlanning, DirectorActionTypes.ShotPlanning], context.ValidActions);
        Assert.True(context.AvailablePrerequisites.Single(item => item.Key == "guide_locked").Satisfied);
        Assert.Equal(sceneId, context.SelectedSceneId);
        Assert.Equal(shotId, context.SelectedShotId);
    }

    [Fact]
    public void Cast_room_remains_project_scoped_even_if_a_shot_is_selected()
    {
        var projectId = Guid.NewGuid();
        var sceneId = Guid.NewGuid();
        var shotId = Guid.NewGuid();
        var target = new DirectorContextTargetDto(DirectorContextTargetTypes.Project, projectId, null, null, null, null, null);
        var scene = new DirectorSceneContext(sceneId, 1, "Harbor", "Mara enters.", 30, null,
        [new DirectorShotContext(shotId, 1, "Mara enters the harbor.", null, null, 5, null, null, null)]);

        var context = DirectorRoomAwareness.Build(DirectorRoomTypes.Cast, true, sceneId, shotId, target, [scene], null);

        Assert.Equal([DirectorActionTypes.StoryAssistance], context.ValidActions);
        Assert.Equal(DirectorContextTargetTypes.Project, context.AppropriateTarget!.Type);
    }

    [Fact]
    public async Task Production_readiness_executor_never_calls_a_media_provider()
    {
        var action = new DirectorAction { Id = Guid.NewGuid(), ActionType = DirectorActionTypes.ProductionReadiness, PayloadJson = System.Text.Json.JsonSerializer.Serialize(new DirectorRoomActionPayload(DirectorRoomTypes.Production, DirectorActionTypes.ProductionReadiness, Guid.NewGuid(), Guid.NewGuid()), DirectorJson.Options) };
        var executor = new MovieDirectorPlanningActionExecutor(DirectorActionTypes.ProductionReadiness);

        var result = await executor.ExecuteAsync(action);

        Assert.True(result.Succeeded);
        Assert.Contains("no media provider was called", result.SafeMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("providerCalled", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Auto_director_selects_studio_for_important_complex_shot()
    {
        var planner = new DirectorQualityPlanner(new FixedCostEstimator(2m));

        var recommendation = planner.Recommend(new DirectorShotPlanningRequest(
            Guid.NewGuid(), Importance: 100, Complexity: 100, BudgetSensitivity: 0, DurationSeconds: 10,
            RequiresContinuity: true, RequestedQuality: DirectorQualityLevels.Auto));

        Assert.Equal(DirectorQualityLevels.Studio, recommendation.QualityLevel);
        Assert.Equal(DirectorQualityLevels.Auto, recommendation.SelectionMode);
        Assert.Contains("high_story_importance", recommendation.Reasons);
        Assert.Contains("high_shot_complexity", recommendation.Reasons);
    }

    [Fact]
    public void Auto_director_selects_fast_for_low_importance_budget_sensitive_shot()
    {
        var planner = new DirectorQualityPlanner(new FixedCostEstimator(1m));

        var recommendation = planner.Recommend(new DirectorShotPlanningRequest(
            Guid.NewGuid(), Importance: 0, Complexity: 0, BudgetSensitivity: 100, DurationSeconds: 10,
            RequiresContinuity: false, RequestedQuality: DirectorQualityLevels.Auto));

        Assert.Equal(DirectorQualityLevels.Fast, recommendation.QualityLevel);
        Assert.True(recommendation.BudgetSensitivityScore > 0.99m);
    }

    [Fact]
    public void Budget_limit_downgrades_auto_recommendation_without_spending()
    {
        var planner = new DirectorQualityPlanner(new FixedCostEstimator(12m));

        var recommendation = planner.Recommend(new DirectorShotPlanningRequest(
            Guid.NewGuid(), Importance: 100, Complexity: 100, BudgetSensitivity: 0, DurationSeconds: 10,
            RequiresContinuity: true, RequestedQuality: DirectorQualityLevels.Auto, BudgetLimitUsd: 5m));

        Assert.Equal(DirectorQualityLevels.Fast, recommendation.QualityLevel);
        Assert.True(recommendation.BudgetConstrained);
        Assert.Contains("budget_limit_selected_lower_quality", recommendation.Reasons);
    }

    [Fact]
    public void Explicit_quality_remains_a_user_choice()
    {
        var planner = new DirectorQualityPlanner(new FixedCostEstimator(4m));

        var recommendation = planner.Recommend(new DirectorShotPlanningRequest(
            Guid.NewGuid(), Importance: 0, Complexity: 0, BudgetSensitivity: 100, DurationSeconds: 10,
            RequiresContinuity: false, RequestedQuality: DirectorQualityLevels.Cinematic));

        Assert.Equal(DirectorQualityLevels.Cinematic, recommendation.QualityLevel);
        Assert.Equal(DirectorQualityLevels.Cinematic, recommendation.SelectionMode);
    }

    [Theory]
    [InlineData(DirectorQualityLevels.Fast, "Fast")]
    [InlineData(DirectorQualityLevels.Standard, "Smart")]
    [InlineData(DirectorQualityLevels.Cinematic, "Advanced")]
    [InlineData(DirectorQualityLevels.Studio, "Advanced")]
    public void Creative_quality_tiers_reuse_existing_ai_core_tiers(string quality, string aiCoreTier)
    {
        Assert.Contains(quality, DirectorQualityLevels.QualityTiers);
        Assert.Equal(aiCoreTier, DirectorQualityRouting.ToAiCoreTier(quality));
    }

    [Fact]
    public void Auto_story_routing_uses_fast_for_a_simple_budget_sensitive_operation()
    {
        var planner = new DirectorCreativeQualityPlanner(new TieredCreativeCostEstimator());

        var recommendation = planner.Recommend(new DirectorCreativeRoutingRequest(
            DirectorCreativeTaskTypes.ImproveLogline,
            Importance: 0,
            Complexity: 0,
            BudgetSensitivity: 100,
            RequestedQuality: DirectorQualityLevels.Auto,
            InputTokens: 300,
            OutputTokens: 500));

        Assert.Equal(DirectorQualityLevels.Fast, recommendation.QualityLevel);
        Assert.Equal(DirectorQualityLevels.Auto, recommendation.SelectionMode);
        Assert.Equal("Fast", recommendation.AiCoreTier);
    }

    [Fact]
    public void Auto_story_routing_can_select_studio_for_complex_important_treatment()
    {
        var planner = new DirectorCreativeQualityPlanner(new TieredCreativeCostEstimator());

        var recommendation = planner.Recommend(new DirectorCreativeRoutingRequest(
            DirectorCreativeTaskTypes.CreateOrRefineTreatment,
            Importance: 100,
            Complexity: 100,
            BudgetSensitivity: 0,
            RequestedQuality: DirectorQualityLevels.Auto,
            InputTokens: 8_000,
            OutputTokens: 3_200));

        Assert.Equal(DirectorQualityLevels.Studio, recommendation.QualityLevel);
        Assert.Equal("Advanced", recommendation.AiCoreTier);
        Assert.Contains("high_creative_complexity", recommendation.Reasons);
    }

    [Fact]
    public void Budget_limit_downgrades_creative_quality_without_adding_a_new_tier()
    {
        var planner = new DirectorCreativeQualityPlanner(new TieredCreativeCostEstimator());

        var recommendation = planner.Recommend(new DirectorCreativeRoutingRequest(
            DirectorCreativeTaskTypes.CreateOrRefineTreatment,
            Importance: 100,
            Complexity: 100,
            BudgetSensitivity: 0,
            RequestedQuality: DirectorQualityLevels.Auto,
            BudgetLimitUsd: 0.05m,
            InputTokens: 1_000,
            OutputTokens: 1_000));

        Assert.Equal(DirectorQualityLevels.Standard, recommendation.QualityLevel);
        Assert.True(recommendation.BudgetConstrained);
        Assert.DoesNotContain(DirectorQualityLevels.Auto, DirectorQualityLevels.QualityTiers);
        Assert.Contains("budget_limit_selected_lower_quality", recommendation.Reasons);
    }

    [Fact]
    public async Task Story_ai_service_routes_treatment_to_existing_ai_core_without_exposing_provider_metadata()
    {
        var completion = new RecordingDirectorCompletion();
        var service = new MovieDirectorStoryAiService(
            completion,
            new DirectorStoryProposalPlanner(),
            new DirectorCreativeQualityPlanner(new TieredCreativeCostEstimator()));
        var request = new DirectorProposalRequest
        {
            StoryAction = DirectorStoryActionTypes.CreateOrRefineTreatment,
            Goal = "Strengthen the treatment arc.",
            RequestedQuality = DirectorQualityLevels.Auto,
            Importance = 100,
            Complexity = 100,
            BudgetSensitivity = 0,
        };
        var projectId = Guid.NewGuid();
        var context = new DirectorStoryBoundedContextDto(
            projectId,
            Guid.NewGuid(),
            "A locked movie brief.",
            new DirectorGuideContext("visual", "camera", "color", "sound", "continuity"),
            null,
            null,
            null,
            [],
            [],
            [],
            DateTime.UtcNow);

        var result = await service.BuildAsync(request, context);

        Assert.Equal("Advanced", completion.LastRequest!.RequestedTier);
        Assert.NotNull(completion.LastRequest.StructuredOutput);
        Assert.Equal(DirectorQualityLevels.Studio, result.Plan.Payload.QualityLevel);
        Assert.DoesNotContain("ProviderKey", completion.LastRequest.SystemInstruction, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ModelKey", completion.LastRequest.SystemInstruction, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unavailable_story_ai_fails_without_a_deterministic_creative_plan()
    {
        var service = CreateStoryAiService(new UnavailableDirectorCompletion());

        var exception = await Assert.ThrowsAsync<DirectorStoryCreativeException>(() => service.BuildAsync(CreateTreatmentRequest(), CreateContext()));

        Assert.Equal(DirectorStoryCreativeFailureCodes.Unavailable, exception.Code);
        Assert.DoesNotContain("protagonist", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Malformed_story_ai_fails_without_a_deterministic_creative_plan()
    {
        var service = CreateStoryAiService(new MalformedDirectorCompletion());

        var exception = await Assert.ThrowsAsync<DirectorStoryCreativeException>(() => service.BuildAsync(CreateTreatmentRequest(), CreateContext()));

        Assert.Equal(DirectorStoryCreativeFailureCodes.Invalid, exception.Code);
        Assert.DoesNotContain("protagonist", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static MovieDirectorStoryAiService CreateStoryAiService(IChatCompletionService completion) => new(
        completion,
        new DirectorStoryProposalPlanner(),
        new DirectorCreativeQualityPlanner(new TieredCreativeCostEstimator()));

    private static DirectorProposalRequest CreateTreatmentRequest() => new()
    {
        StoryAction = DirectorStoryActionTypes.CreateOrRefineTreatment,
        RequestedQuality = DirectorQualityLevels.Auto,
        Importance = 100,
        Complexity = 100,
        BudgetSensitivity = 0,
    };

    private static DirectorStoryBoundedContextDto CreateContext() => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        "A locked movie brief.",
        new DirectorGuideContext("visual", "camera", "color", "sound", "continuity"),
        null,
        null,
        null,
        [],
        [],
        [],
        DateTime.UtcNow);

    private sealed class FixedCostEstimator(decimal amount) : IDirectorCostEstimator
    {
        public DirectorCostEstimate Estimate(DirectorCostRequest request) => new(true, amount, "USD", null);
    }

    private sealed class TieredCreativeCostEstimator : IDirectorCreativeCostEstimator
    {
        public DirectorCostEstimate Estimate(DirectorCreativeCostRequest request) => new(
            true,
            request.QualityLevel switch
            {
                DirectorQualityLevels.Fast => 0.01m,
                DirectorQualityLevels.Standard => 0.05m,
                DirectorQualityLevels.Cinematic => 0.10m,
                DirectorQualityLevels.Studio => 0.20m,
                _ => 1m,
            },
            "USD",
            null);
    }

    [Fact]
    public async Task Empty_story_retries_missing_logline_and_reviews_all_sections()
    {
        var completion = new RecordingDirectorCompletion { IncompleteCount = 1 };
        var result = await CreateStoryAiService(completion).BuildAsync(
            new DirectorProposalRequest { StoryAction = DirectorStoryActionTypes.DevelopPremise }, CreateContext());

        Assert.Equal(2, completion.Calls);
        Assert.Equal(40, result.Usage!.InputTokens);
        Assert.Equal(4, completion.LastRequest!.StructuredOutput!.Schema.GetProperty("required").GetArrayLength());
        Assert.Equal(new[] { "premise", "logline", "synopsis", "treatment" },
            result.Plan.Review.Changes.Select(change => change.Field).ToArray());
        Assert.Equal("AI logline", result.Plan.Payload.Logline);
    }

    [Fact]
    public async Task Incomplete_first_story_stops_after_one_retry_and_identifies_missing_field()
    {
        var completion = new RecordingDirectorCompletion { IncompleteCount = 3 };
        var error = await Assert.ThrowsAsync<DirectorStoryCreativeException>(() =>
            CreateStoryAiService(completion).BuildAsync(
                new DirectorProposalRequest { StoryAction = DirectorStoryActionTypes.DevelopPremise }, CreateContext()));

        Assert.Equal(2, completion.Calls);
        Assert.Contains("logline", error.Message);
        Assert.Contains("Create proposal", error.Message);
    }

    [Fact]
    public async Task Screenplay_request_uses_typed_elements_and_preserves_existing_story()
    {
        var source = new DirectorStoryRevisionContext(Guid.NewGuid(), 1, "Draft", "Human",
            "Mara protects the lighthouse.", "Mara protects a lighthouse in a storm.",
            "Mara keeps the lantern burning.", "Mara guards the lighthouse lantern through the storm.", []);
        var context = CreateContext() with { CurrentRevision = source, MovieBrief = source.Logline };
        var completion = new RecordingDirectorCompletion
        {
            Response = """
                {"proposedScene":{"sceneIdentifier":"2","slugline":"INT. LIGHTHOUSE - NIGHT",
                "synopsis":"Mara checks the lantern during the storm.",
                "elements":[{"elementType":"Action","content":"Mara shields the lighthouse lantern from the wind.","characterName":null,"parenthetical":null}]}}
                """
        };
        var result = await CreateStoryAiService(completion).BuildAsync(
            new DirectorProposalRequest { StoryAction = DirectorStoryActionTypes.ProposeScreenplayScene }, context);
        var spec = completion.LastRequest!.StructuredOutput!;
        Assert.True(spec.Strict);
        Assert.Equal("proposedScene", spec.Schema.GetProperty("required")[0].GetString());
        var item = spec.Schema.GetProperty("properties").GetProperty("proposedScene")
            .GetProperty("properties").GetProperty("elements").GetProperty("items");
        Assert.False(item.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(4, item.GetProperty("required").GetArrayLength());
        Assert.Equal(source.Treatment, result.Plan.Payload.Treatment);
        Assert.Equal("Action", Assert.Single(result.Plan.Payload.ProposedScene!.Elements).ElementType);
        Assert.Equal(1, completion.Calls);
    }

    [Theory]
    [InlineData(DirectorStoryActionTypes.DevelopPremise, "premise")]
    [InlineData(DirectorStoryActionTypes.CreateOrRefineTreatment, "treatment")]
    [InlineData(DirectorStoryActionTypes.ImproveLogline, "logline")]
    public void Revision_only_requests_the_changed_section(string action, string field)
    {
        var source = new DirectorStoryRevisionContext(Guid.NewGuid(), 1, "Draft", "Human", "P", "L", "S", "T", []);
        var spec = DirectorStoryAiSchema.ForRevision(action, source);
        Assert.True(spec.Strict);
        Assert.Equal(field, spec.Schema.GetProperty("required")[0].GetString());
        Assert.Equal(field, Assert.Single(spec.Schema.GetProperty("properties").EnumerateObject()).Name);
        Assert.Same(DirectorStoryAiSchema.Spec, DirectorStoryAiSchema.ForRevision(action, source with { Treatment = "" }));
    }

    private sealed class RecordingDirectorCompletion : IChatCompletionService
    {
        public string? Response { get; init; }
        public int IncompleteCount { get; init; }
        public int Calls { get; private set; }
        public AiChatRequest? LastRequest { get; private set; }

        public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            if (++Calls <= IncompleteCount)
                return Task.FromResult(new AiGenerationResult("{\"premise\":\"AI premise\"}", new AiUsageMetadata("internal-test", "internal-test", 20, null, 10, 0m, 0m, 1, "completed", true)));
            return Task.FromResult(new AiGenerationResult(Response ?? "{\"premise\":\"AI premise\",\"logline\":\"AI logline\",\"synopsis\":\"AI synopsis\",\"treatment\":\"AI treatment\",\"findings\":[]}", new AiUsageMetadata("internal-test", "internal-test", 20, null, 10, 0m, 0m, 1, "completed", true)));
        }
    }

    private sealed class UnavailableDirectorCompletion : IChatCompletionService
    {
        public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default) => throw new AiProviderUnavailableException();
    }

    private sealed class MalformedDirectorCompletion : IChatCompletionService
    {
        public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiGenerationResult("{}", new AiUsageMetadata("test", "test", 1, null, 1, 0m, 0m, 1, "completed", true)));
    }
}
