using Taslim.Api.AcademicWorkflow;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public sealed partial class AcademicReviewedReportStagesTests
{
    [Theory]
    [InlineData(AcademicDeliverable.EvidenceReview, AcademicReportKind.PreliminaryEvidenceBrief)]
    [InlineData(AcademicDeliverable.ResearchProposal, AcademicReportKind.ResearchProposal)]
    public async Task One_untested_conceptual_abstract_yields_a_brief_or_a_prospective_study(AcademicDeliverable deliverable, AcademicReportKind kind)
    {
        // The source and the distinction between company and regulator perspectives reproduce the reported export failure.
        const string passage = "This research results in a conceptual model only; it remains to be tested in actual practice.";
        const string rationale = "Compare how company staff and regulators explain the same market-entry decision.";
        const string methods = "Purposive sampling, semi-structured interviews centred on decision episodes, and thematic analysis.";
        const string population = "Company regulatory affairs staff and regional regulatory officials (KMCA).";
        var request = AcademicWorkflowFixtures.Request("report-quality") with
        {
            Deliverable = deliverable, Method = AcademicMethod.Qualitative, ResearchRationale = rationale,
            PlannedMethods = methods, ResearchQuestion = "How do regulatory affairs professionals inform pharmaceutical market access in the Kurdistan Region of Iraq?",
        };
        var snapshot = ReviewedSnapshot(request);
        snapshot.Sources[0] = snapshot.Sources[0] with
        {
            Title = "A strategic management process: the role of decision-making style and organisational performance",
            DedupKey = "doi:10.1108/jwam-10-2022-0074", IdentifierValue = "10.1108/jwam-10-2022-0074",
            AbstractText = "Research limitations/implications " + passage,
        };
        snapshot.Plan = snapshot.Plan! with
        {
            Deliverable = deliverable, Method = request.Method, ResearchQuestion = request.ResearchQuestion,
            ResearchRationale = rationale, PlannedMethods = methods, GeographicScope = "Kurdistan Region of Iraq",
            PopulationOrContext = population,
            SubQuestions = ["How do the two groups describe the same decision episode?", "Which challenges shape their work?"],
            Keywords = ["pharmaceutical market access", "regulatory affairs", "strategic decision-making", "stakeholder engagement",
                "pharmaceutical companies", "regulatory authorities", "regional medicine registration", "Kurdistan Region of Iraq"],
            MinimumSources = null, MinimumPeerReviewed = null,
            ChapterOutline = deliverable == AcademicDeliverable.ResearchProposal ? AcademicReportQuality.ProposalOutline("en") : AcademicReportQuality.ReviewOutline("en"),
        };
        snapshot.Evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!.ToList();
        snapshot.Themes = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!.ToList();
        var assessment = AcademicReportQuality.Assess(snapshot);
        Assert.Equal(kind, assessment.Kind);
        Assert.True(assessment.IsPreliminary);
        Assert.Equal(1, assessment.ReviewedSourceCount);
        Assert.Empty(snapshot.Themes.Where(theme => theme.ThemeId.StartsWith("topic-")));
        snapshot.Chapters = (await Run(new AcademicDraftChapterStageHandler(), snapshot)).Output!.Chapters!.ToList();
        Assert.True((await Run(new AcademicVerifyStageHandler(), snapshot)).Output!.Verification!.Passed);
        var blocks = snapshot.Chapters.SelectMany(chapter => chapter.Blocks).ToArray();
        Assert.Single(blocks, block => block.Text.Contains("one abstract"));
        var studentRationale = Assert.Single(blocks, block => block.Text == rationale && !block.GeneratedNarration);
        var rationaleIndex = Array.IndexOf(blocks, studentRationale);
        Assert.True(rationaleIndex > 0);
        Assert.Equal("Research rationale and expected contribution — from the student’s brief", blocks[rationaleIndex - 1].Text);
        Assert.Empty(studentRationale.CitationSourceIds);
        Assert.Single(blocks, block => block.Text == "Study population and context — " + population);
        Assert.DoesNotContain(AcademicWritingStyle.Rewrite(snapshot), change => change.OriginalText == rationale || change.OriginalText == methods);
        Assert.Contains(blocks, block => block.Text.Contains("model that still requires empirical testing") && block.CitationSourceIds.Contains("S1"));
        Assert.Contains(blocks, block => block.Quotes.Any(q => q.QuotedText.Contains(passage) && q.SourceId == "S1"));
        Assert.DoesNotContain(blocks, block => block.Text.Contains("exact phrase") || block.Text.Contains("records discovered"));
        Assert.DoesNotContain(snapshot.Chapters, chapter => chapter.Heading.Contains("Results") || chapter.Heading.Contains("Findings"));
        if (deliverable == AcademicDeliverable.ResearchProposal)
        {
            Assert.Equal(AcademicReportQuality.ProposalOutline("en"), snapshot.Chapters.Select(ch => ch.Heading));
            Assert.Single(blocks, block => block.Text == methods && !block.GeneratedNarration);
            Assert.Contains(blocks, block => block.Text.Contains("withdraw", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(blocks, block => block.Text.Contains("code", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(blocks, block => block.Text.Contains("interviews were conducted", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData(AcademicDeliverable.EvidenceReview)]
    [InlineData(AcademicDeliverable.ResearchProposal)]
    public async Task Independent_topical_comparison_and_verified_programme_requirements_determine_sufficiency(AcademicDeliverable deliverable)
    {
        var snapshot = ReviewedSnapshot(AcademicWorkflowFixtures.Request("assessment") with { Deliverable = deliverable });
        snapshot.Plan = snapshot.Plan! with { Keywords = ["medicine availability"], MinimumSources = null, MinimumPeerReviewed = null };
        for (var i = 0; i < 2; i++)
        {
            var row = snapshot.Sources[i];
            snapshot.Sources[i] = row with { AbstractText = i == 0 ? "Medicine availability increased in rural clinics." :
                "Medicine availability decreased in rural clinics.", AccessLevel = AcademicAccessLevel.Abstract };
            snapshot.Screening[i] = snapshot.Screening[i] with { Decision = AcademicScreeningDecision.Included };
        }
        snapshot.Approvals[0] = snapshot.Approvals[0] with { IncludedSourceIds = ["S1", "S2"] };
        snapshot.Evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!.ToList();
        snapshot.Themes = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!.ToList();
        Assert.False(AcademicReportQuality.Assess(snapshot).IsPreliminary);
        snapshot.Plan = snapshot.Plan with { MinimumPeerReviewed = 1 };
        var unverified = AcademicReportQuality.Assess(snapshot);
        Assert.True(unverified.IsPreliminary);
        Assert.True(unverified.HasCrossSourceComparison);
        Assert.Equal(deliverable == AcademicDeliverable.ResearchProposal ? AcademicReportKind.ResearchProposal :
            AcademicReportKind.PreliminaryEvidenceBrief, unverified.Kind);
        snapshot.Plan = snapshot.Plan with { MinimumPeerReviewed = null };
        snapshot.Plan = snapshot.Plan with { MinimumSources = 5 };
        Assert.True(AcademicReportQuality.Assess(snapshot).IsPreliminary);
        snapshot.Plan = snapshot.Plan with { MinimumSources = null, Keywords = ["corporate audit rotations"] };
        Assert.False(AcademicReportQuality.Assess(snapshot).HasCrossSourceComparison);
        var unrelated = (await Run(new AcademicDraftChapterStageHandler(), snapshot)).Output!.Chapters!;
        Assert.DoesNotContain(unrelated.SelectMany(ch => ch.Blocks), block => snapshot.Themes.Any(t => t.Statement == block.Text));
        snapshot.Plan = snapshot.Plan with { Keywords = ["medicine availability"] };
        snapshot.Themes.Clear();
        Assert.True(AcademicReportQuality.Assess(snapshot).IsPreliminary);
    }
}
