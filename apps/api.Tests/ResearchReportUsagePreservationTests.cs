using System.Text.Json;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Research;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchReportUsagePreservationTests
{
    [Fact]
    public async Task Invalid_report_json_retains_usage_and_marks_the_report_stage()
    {
        var providerUsage = new AiUsageMetadata(
            "openai",
            "synthetic-report-model",
            120,
            null,
            40,
            0.03m,
            null,
            17,
            "completed",
            false,
            Currency: UsageCurrencies.Usd,
            CostBasis: UsageCostBasis.Estimated,
            SafeMetadataJson: "{\"responseId\":\"synthetic-response-123\"}");
        var provider = new AiResearchReportProvider(
            new StaticChatCompletionService(new AiGenerationResult("not valid JSON", providerUsage)),
            new StaticResearchPromptBuilder());
        var input = new ResearchGenerationInput(
            Guid.NewGuid(), null, "Test question", "", "standard", "research_report", "en",
            null, null, null, null, [], [], true, []);
        var prompt = new ResearchReportPrompt(
            input,
            new ResearchPlan("Test question", "Synthetic objective", [], [], null, null, []),
            [], [], null);

        var exception = await Assert.ThrowsAsync<ResearchOutputInvalidException>(
            () => provider.GenerateAsync(prompt, new ResearchGenerationOptions(), CancellationToken.None));

        Assert.Equal(providerUsage.InputTokens, exception.ReportUsage.InputTokens);
        Assert.Equal(providerUsage.OutputTokens, exception.ReportUsage.OutputTokens);
        Assert.Equal(providerUsage.EstimatedCost, exception.ReportUsage.EstimatedCost);
        Assert.Null(exception.ReportUsage.ActualCost);
        Assert.Equal(UsageCostBasis.Estimated, exception.ReportUsage.CostBasis);
        using var metadata = JsonDocument.Parse(exception.ReportUsage.SafeMetadataJson!);
        Assert.Equal("report", metadata.RootElement.GetProperty("researchStage").GetString());
        Assert.Equal("stage", metadata.RootElement.GetProperty("providerCostScope").GetString());
        Assert.Equal("synthetic-response-123", metadata.RootElement.GetProperty("providerMetadata").GetProperty("responseId").GetString());
    }

    private sealed class StaticResearchPromptBuilder : IResearchPromptBuilder
    {
        public string Build(ResearchReportPrompt prompt, ResearchGenerationOptions options) => "provider-free test prompt";
    }

    private sealed class StaticChatCompletionService(AiGenerationResult result) : IChatCompletionService
    {
        public IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }
}
