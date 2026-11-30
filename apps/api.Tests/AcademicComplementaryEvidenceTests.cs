using Taslim.Api.AcademicWorkflow;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public sealed partial class AcademicReviewedReportStagesTests
{
    private const string InterviewApproach = "We conducted interviews to examine medicine availability.";
    private const string SurveyApproach = "We surveyed pharmacists about medicine availability.";

    [Fact]
    public async Task Draft_discusses_complementary_reviewed_approaches_with_both_citations_and_an_inference_boundary()
    {
        var snapshot = await ComplementarySnapshot(SurveyApproach);
        snapshot.Chapters = (await Run(new AcademicDraftChapterStageHandler(), snapshot)).Output!.Chapters!.ToList();
        Assert.Equal(AcademicReportKind.PreliminaryEvidenceBrief, AcademicReportQuality.Assess(snapshot).Kind);
        var blocks = snapshot.Chapters.SelectMany(chapter => chapter.Blocks).ToArray();
        var discussion = Assert.Single(blocks, b => b.CitationSourceIds.Contains("S1") && b.CitationSourceIds.Contains("S2") &&
            b.Text.Contains("same population or setting", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new[] { "S1", "S2" }, discussion.CitationSourceIds.Order(StringComparer.Ordinal));
        Assert.Contains("interviews", discussion.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("survey", discussion.Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(discussion.Text.Contains("Karim", StringComparison.Ordinal) ||
            discussion.Text.Contains(snapshot.Sources[0].Title, StringComparison.Ordinal));
        Assert.True(discussion.Text.Contains("Mora", StringComparison.Ordinal) ||
            discussion.Text.Contains(snapshot.Sources[1].Title, StringComparison.Ordinal));
        Assert.Empty(discussion.Quotes);
        foreach (var passage in new[] { InterviewApproach, SurveyApproach })
        {
            Assert.DoesNotContain(passage, discussion.Text);
            Assert.Single(blocks, b => b.Text.Contains(passage, StringComparison.Ordinal));
        }
        Assert.True((await Run(new AcademicVerifyStageHandler(), snapshot)).Output!.Verification!.Passed);
    }

    [Theory]
    [InlineData("We surveyed farmers about soil composition.", false)]
    [InlineData("We conducted interviews to examine medicine availability among pharmacists.", false)]
    [InlineData(SurveyApproach, true)]
    public async Task Complementary_discussion_requires_distinct_topical_methods_and_independent_works(string secondPassage, bool duplicateIdentity)
    {
        var snapshot = await ComplementarySnapshot(secondPassage);
        if (duplicateIdentity)
            snapshot.Sources[1] = snapshot.Sources[1] with { IdentifierValue = snapshot.Sources[0].IdentifierValue };
        Assert.Null(AcademicComplementaryEvidence.Discussion(snapshot));
    }

    [Theory]
    [InlineData("Service teams conduct monthly audits of library access.", true)]
    [InlineData("Service teams may conduct monthly audits of library access.", false)]
    public async Task Complementary_discussion_distinguishes_stakeholder_perspectives_from_observed_and_possible_practices(
        string secondPassage, bool practiceWasReported)
    {
        var snapshot = await ComplementarySnapshot(secondPassage, "library access",
            "According to the stakeholders, library access depends on opening hours.");
        snapshot.Plan = snapshot.Plan! with { GeographicScope = "the Pacific Northwest" };
        var discussion = AcademicComplementaryEvidence.Discussion(snapshot);
        if (!practiceWasReported)
        {
            Assert.Null(discussion);
            return;
        }
        Assert.True(discussion.HasValue);
        Assert.Equal(new[] { "S1", "S2" }, discussion.Value.SourceIds.Order(StringComparer.Ordinal));
        Assert.Contains("perspective", discussion.Value.Paragraph, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stakeholders on library access", discussion.Value.Paragraph);
        Assert.Contains("Service teams", discussion.Value.Paragraph);
        Assert.Contains("monthly audits of library access", discussion.Value.Paragraph);
        Assert.Contains("in the Pacific Northwest", discussion.Value.Paragraph);
        var chapters = (await Run(new AcademicDraftChapterStageHandler(), snapshot)).Output!.Chapters!;
        var blocks = chapters.SelectMany(chapter => chapter.Blocks).ToList();
        Assert.True(blocks.FindIndex(block => block.Text == discussion.Value.Paragraph) > blocks.FindLastIndex(block => block.Quotes.Count > 0));
    }

    private static async Task<AcademicWorkflowSnapshot> ComplementarySnapshot(string secondPassage,
        string topic = "medicine availability", string firstPassage = InterviewApproach)
    {
        var request = AcademicWorkflowFixtures.Request("complementary-approaches") with
        {
            ResearchQuestion = $"How is {topic} investigated?", Keywords = [topic],
        };
        var snapshot = ReviewedSnapshot(request);
        snapshot.Plan = snapshot.Plan! with
        {
            ResearchQuestion = request.ResearchQuestion, Keywords = request.Keywords, MinimumSources = null,
            MinimumPeerReviewed = null, ChapterOutline = AcademicReportQuality.ReviewOutline("en"),
        };
        snapshot.Sources[0] = snapshot.Sources[0] with
        {
            Title = "Local services and their users", Authors = ["H. Karim"], AbstractText = firstPassage,
        };
        snapshot.Sources[1] = snapshot.Sources[1] with
        {
            Title = "Professional accounts of local conditions", Authors = ["L. Mora"], AbstractText = secondPassage,
            SourceType = "journal_article", AccessLevel = AcademicAccessLevel.Abstract, IdentifierKind = AcademicIdentifierKind.Doi,
            IdentifierValue = "10.1001/another-survey", DedupKey = "doi:10.1001/another-survey",
        };
        snapshot.Screening[1] = snapshot.Screening[1] with { Decision = AcademicScreeningDecision.Included };
        snapshot.Approvals[0] = snapshot.Approvals[0] with { IncludedSourceIds = ["S1", "S2"] };
        snapshot.Evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!.ToList();
        snapshot.Themes = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!.ToList();
        return snapshot;
    }
}
