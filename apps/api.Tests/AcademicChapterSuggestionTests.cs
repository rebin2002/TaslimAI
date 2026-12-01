using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public partial class AcademicProjectsApiTests
{
    private const string RoutingPassage = "The reviewed study describes joint assessment of submissions before pricing decisions.";
    private const string DiscussionPassage = "The abstract describes joint assessment as one input to pricing decisions.";

    [Fact]
    public async Task Chapter_suggestion_reserves_and_settles_once_and_leaves_the_chapter_unchanged()
    {
        var provider = new PassageCompletion();
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<ResearchGenerationOptions>(options => options.Enabled = true);
            services.PostConfigure<AiOptions>(options => { options.OpenAI.Enabled = true; options.OpenAI.ApiKey = "unit-test-only"; });
            services.AddSingleton<IChatCompletionService>(provider);
        }));
        using var client = factory.CreateClient();
        var (_, workspace) = await RegisterAsync(client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var owner = await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspace).Select(m => m.UserId).SingleAsync();
        var state = SourceReviewFixture(workspace, owner);
        state.Sources[0] = state.Sources[0] with { AccessLevel = AcademicAccessLevel.Abstract, AbstractText = RoutingPassage };
        state.Evidence[0] = state.Evidence[0] with { Content = RoutingPassage, Verbatim = true, Locator = null };
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        Assert.True(await store.TryCreateAsync(state, default));
        var path = $"/api/academic-projects/{state.ProjectId}/manuscript";
        var before = (await client.GetFromJsonAsync<AcademicManuscriptDto>(path))!;
        var chapter = before.Chapters[0];
        var body = new AcademicChapterSuggestionRequest(Guid.NewGuid(), before.Revision, "Joint assessment and pricing", chapter.Text, null);
        using var response = await PostJsonAsync(client, $"{path}/chapters/{chapter.Id}/suggest", body);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var preview = (await response.Content.ReadFromJsonAsync<AcademicChapterSuggestion>())!;
        Assert.Equal($"{DiscussionPassage} [[cite:{state.Sources[0].SourceId}]]", preview.Text);
        Assert.Equal(before.Revision + 2, preview.Revision);
        Assert.Equal("joint assessment", Assert.Single(Assert.Single(preview.Paragraphs).Support).Excerpt);
        var after = (await client.GetFromJsonAsync<AcademicManuscriptDto>(path))!;
        Assert.Equal(before.Chapters, after.Chapters);
        var paid = await db.UsageTransactions.AsNoTracking().SingleAsync(t => t.WorkspaceId == workspace && t.Feature == UsageFeature.Research);
        Assert.Equal(UsageTransactionStatus.Completed, paid.Status);
        var saved = (await store.LoadAsync(state.ProjectId, default))!;
        Assert.Equal(1, AcademicBudgetLedger.ChargedProviderCalls(saved));
        Assert.Equal(paid.ProviderCostUsd, AcademicBudgetLedger.ChargedUsd(saved));
        using var duplicate = await PostJsonAsync(client, $"{path}/chapters/{chapter.Id}/suggest", body with { ExpectedRevision = after.Revision });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(1, provider.Calls);

        var exhausted = SourceReviewFixture(workspace, owner);
        AcademicBudgetLedger.Reserve(exhausted, "previous-draft-work", AcademicStage.DraftChapter, 1,
            new() { EstimatedCostUsd = 0.01m, EstimatedProviderCalls = exhausted.Request.Budget.MaxStageProviderCalls });
        Assert.True(await store.TryCreateAsync(exhausted, default));
        using var capped = await PostJsonAsync(client, $"/api/academic-projects/{exhausted.ProjectId}/manuscript/chapters/chapter-1/suggest",
            body with { RequestId = Guid.NewGuid(), ExpectedRevision = exhausted.Revision });
        Assert.Equal(HttpStatusCode.TooManyRequests, capped.StatusCode);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(1, await db.UsageTransactions.CountAsync(t => t.WorkspaceId == workspace && t.Feature == UsageFeature.Research));
    }

    [Fact]
    public void Drafts_require_real_anchors_and_guard_empirical_findings_before_generation()
    {
        var old = SourceReviewFixture(Guid.NewGuid(), Guid.NewGuid());
        var state = new AcademicWorkflowSnapshot
        {
            ProjectId = old.ProjectId, WorkspaceId = old.WorkspaceId, CreatedByUserId = old.CreatedByUserId,
            Request = old.Request with { Deliverable = AcademicDeliverable.Dissertation, Method = AcademicMethod.Qualitative, TargetChapterHeadings = [] },
            RequestKey = old.RequestKey, CreatedAtUtc = old.CreatedAtUtc,
        };
        var manuscript = AcademicManuscripts.Read(state);
        var findings = new AcademicManuscriptChapterDto("chapter-4", "Findings / Results", 4000, "", 0);
        var input = new AcademicChapterSuggestionRequest(Guid.NewGuid(), 0, null, "", null);
        Assert.Equal("ACADEMIC_DRAFT_NEEDS_FIELDWORK", Assert.Throws<AcademicDraftProblem>(() =>
            new AcademicChapterDrafting(state, manuscript, findings, input, "Smart")).Code);
        var drafting = new AcademicChapterDrafting(state, manuscript, findings,
            input with { FieldworkNotes = "Interview note: the participant described translating the submission." }, "Smart");
        Assert.Throws<AcademicDraftProblem>(() => drafting.Validate(DraftResponse("p9", "unknown source", "Unsupported finding."), 0));
        Assert.Throws<AcademicDraftProblem>(() => drafting.Validate(DraftResponse("fieldwork", "invented excerpt", "Unsupported finding."), 0));
        Assert.Throws<AcademicDraftProblem>(() => drafting.Validate(DraftResponse("brief", "market access", "Unsupported finding."), 0));
        Assert.Throws<AcademicDraftProblem>(() => drafting.Validate(DraftResponse("fieldwork", "translating the submission", "[[cite:EXTERNAL]]"), 0));
        Assert.Throws<AcademicDraftProblem>(() => drafting.Validate(DraftResponse("fieldwork", "translating the submission", "We interviewed 40 participants."), 0));
        Assert.Equal("The participant described translation as part of submission preparation.",
            drafting.Validate(DraftResponse("fieldwork", "translating the submission", "The participant described translation as part of submission preparation."), 0).Text);
        Assert.Throws<AcademicDraftProblem>(() => new AcademicChapterDrafting(state, manuscript, findings with { Heading = "Literature Review" }, input, "Smart"));
    }

    [Theory]
    [InlineData(AcademicDeliverable.EvidenceReview)]
    [InlineData(AcademicDeliverable.ResearchProposal)]
    public void Legacy_interview_projects_need_fieldwork_while_qualitative_literature_syntheses_use_reviewed_passages(AcademicDeliverable original)
    {
        var fixture = SourceReviewFixture(Guid.NewGuid(), Guid.NewGuid());
        var settings = fixture.Request with { Deliverable = original, Method = AcademicMethod.Qualitative,
            PopulationOrContext = "Regulatory affairs staff and KMCA officials. Planned methods include purposive sampling, semi-structured interviews and thematic analysis." };
        AcademicWorkflowSnapshot Study(AcademicWorkflowRequest brief) => new()
        {
            ProjectId = fixture.ProjectId, WorkspaceId = fixture.WorkspaceId, RequestKey = fixture.RequestKey,
            CreatedAtUtc = fixture.CreatedAtUtc, Request = brief, Sources = fixture.Sources,
            Screening = fixture.Screening, Evidence = fixture.Evidence,
        };
        var primary = Study(settings);
        var findings = new AcademicManuscriptChapterDto("chapter-4", "Findings / Results", 4000, "", 0);
        var input = new AcademicChapterSuggestionRequest(Guid.NewGuid(), 0, null, null, null);
        Assert.Equal("ACADEMIC_DRAFT_NEEDS_FIELDWORK", Assert.Throws<AcademicDraftProblem>(() =>
            new AcademicChapterDrafting(primary, AcademicManuscripts.Read(primary), findings, input, "Smart")).Code);
        var review = Study(settings with { PlannedMethods = "Qualitative evidence synthesis of published interview studies.",
            PopulationOrContext = null, SelectedMethods = [AcademicMethod.Qualitative, AcademicMethod.SystematicReview] });
        review.Sources[0] = review.Sources[0] with { AccessLevel = AcademicAccessLevel.Abstract, AbstractText = RoutingPassage };
        review.Evidence[0] = review.Evidence[0] with { Content = RoutingPassage, Verbatim = true, Locator = null };
        var drafting = new AcademicChapterDrafting(review, AcademicManuscripts.Read(review), findings, input, "Smart");
        var payload = JsonDocument.Parse(drafting.Prompt.Messages.Single().Content).RootElement;
        Assert.True(payload.GetProperty("requireLiterature").GetBoolean());
        Assert.False(payload.GetProperty("requireFieldwork").GetBoolean());
        var key = payload.GetProperty("material").EnumerateArray().Single(a => a.GetProperty("text").GetString() == RoutingPassage).GetProperty("key").GetString()!;
        var preview = drafting.Validate(DraftResponse(key, "joint assessment", DiscussionPassage), 0);
        Assert.Equal(review.Sources[0].SourceId, Assert.Single(Assert.Single(preview.Paragraphs).CitationSourceIds));
    }

    private static string DraftResponse(string key, string quote, string text) =>
        JsonSerializer.Serialize(new { status = "draft", paragraphs = new[] { new { text, anchors = new[] { new { key, quote } } } } });

    private sealed class PassageCompletion : IChatCompletionService
    {
        public int Calls { get; private set; }
        public IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            var material = JsonDocument.Parse(request.Messages.Single().Content).RootElement.GetProperty("material");
            var anchor = material.EnumerateArray().Single(e => e.GetProperty("text").GetString() == RoutingPassage);
            return Task.FromResult(new AiGenerationResult(DraftResponse(anchor.GetProperty("key").GetString()!, "joint assessment", DiscussionPassage),
                new AiUsageMetadata("openai", "gpt-5.6-terra", 200, 0, 40, null, 0.001m, 1, "stop", false, Currency: "USD")));
        }
    }
}
