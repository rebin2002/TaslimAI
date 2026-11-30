using Taslim.Api.AcademicWorkflow;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public sealed partial class AcademicReviewedReportStagesTests
{
    [Fact]
    public async Task A_method_word_within_prose_does_not_cut_off_the_reported_sample()
    {
        const string clause = "36 interviews have been conducted with 16 key informants from the pharmaceutical industry.";
        const string method = "A qualitative interpretivist approach is adopted, with interviews as the primary data collection method: " + clause;
        var snapshot = ReviewedSnapshot();
        snapshot.Sources[0] = snapshot.Sources[0] with
        {
            AbstractText = "Purpose This paper explores business networks. Design/methodology/approach " + method +
                " Findings The relationship warrants further investigation.",
        };
        var evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!;
        Assert.Contains(evidence, e => e.AbstractSection == "Methods" && e.Content == clause);
        Assert.DoesNotContain(evidence, e => e.Content.EndsWith("data collection", StringComparison.Ordinal));

        // A section heading on a new line can legitimately follow text without final
        // punctuation. An inline colon in a short complete sentence stays with that sentence.
        const string shortSentence = "We used one data collection method: interviews were conducted locally.";
        snapshot.Sources[0] = snapshot.Sources[0] with { AbstractText = "Purpose: Explore local policy\nMethods: " + shortSentence };
        evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!;
        Assert.Contains(evidence, e => e.AbstractSection == "Methods" && e.Content == shortSentence);
    }

    [Fact]
    public async Task A_hypothetical_suffix_is_not_promoted_to_a_completed_method()
    {
        var snapshot = ReviewedSnapshot();
        snapshot.Sources[0] = snapshot.Sources[0] with { AbstractText =
            "Methods: We asked participants to consider a hypothetical scenario describing the sort of interview recordings a research team might encounter at a site: 36 interviews were conducted locally." };
        var item = Assert.Single((await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!);
        Assert.Equal("Partial excerpt", item.AbstractSection);
        Assert.NotEqual("36 interviews were conducted locally.", item.Content);
    }

    [Theory]
    [InlineData("ar", "حدد المشاركون التأخير الإداري كعائق أمام دخول السوق.", "وصف المشاركون التواصل المبكر بوصفه عامل مساعد في دخول السوق.", "دخول السوق")]
    [InlineData("ckb", "بەشداربووان دواخستن وەک بەربەست بۆ چوونە بازاڕ ناساند.", "بەشداربووان ڕاوێژ وەک ئاسانکار بۆ چوونە بازاڕ ناساند.", "چوونە بازاڕ")]
    [InlineData("zh", "受访者将审批延误视为市场准入的障碍。", "受访者将早期沟通视为市场准入的促进因素。", "市场准入")]
    public void Localized_accounts_retain_reported_factor_and_comparable_outcome(string language, string first, string second, string sharedOutcome)
    {
        var state = ReviewedSnapshot();
        state = new AcademicWorkflowSnapshot { ProjectId = state.ProjectId, WorkspaceId = state.WorkspaceId, RequestKey = state.RequestKey,
            Request = state.Request with { Language = language }, CreatedAtUtc = state.CreatedAtUtc, Sources = state.Sources };
        var items = new[] {
            new AcademicEvidenceItem { EvidenceId = "e1", SourceId = "S1", Topic = "rq", Content = first, Verbatim = true },
            new AcademicEvidenceItem { EvidenceId = "e2", SourceId = "S3", Topic = "rq", Content = second, Verbatim = true },
        };
        var comparison = Assert.Single(AcademicQualitativeComparison.Compare(state, items));
        Assert.Contains(sharedOutcome, comparison.Statement);
        Assert.Equal(["e1", "e2"], comparison.SupportingEvidenceIds.ToArray());
    }

    [Fact]
    public void An_internally_mixed_work_does_not_establish_concordance_and_comparable_outcomes_keep_the_direction_and_conditions()
    {
        AcademicEvidenceItem Observation(string id, string work, string change) => new()
        {
            EvidenceId = id, SourceId = work, Topic = "rq", AbstractSection = "Results", Verbatim = true,
            Content = $"Availability {change} in rural clinics.",
        };
        var one = Observation("1", "a", "increased");
        var two = Observation("2", "b", "rose");
        var agreed = Assert.Single(AcademicOutcomeComparison.Compare([one, two], "en"));
        Assert.Contains("“increased”", agreed.Statement);
        Assert.Contains("in rural clinics", agreed.Statement);
        Assert.Empty(AcademicOutcomeComparison.Compare([one, two, Observation("3", "a", "decreased")], "en"));
    }

    [Fact]
    public async Task An_explicitly_untested_model_is_theoretical_support_even_when_its_abstract_says_results()
    {
        var snapshot = ReviewedSnapshot();
        snapshot.Sources[0] = snapshot.Sources[0] with
        {
            AbstractText = "Research limitations/implications This research results in a conceptual model only; it remains to be tested in actual practice.",
        };
        snapshot.Evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!.ToList();
        var passage = Assert.Single(snapshot.Evidence);
        Assert.Equal("Limitations", passage.AbstractSection);
        Assert.DoesNotContain("limitations/implications", passage.Content);
        var theme = Assert.Single((await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!);
        Assert.StartsWith("theoretical-scope-", theme.ThemeId);
        Assert.Contains("requires empirical testing", theme.Statement);
        Assert.Equal([passage.EvidenceId], theme.SupportingEvidenceIds.ToArray());
        Assert.DoesNotContain("keyword", theme.Statement);
    }

    [Fact]
    public async Task An_unvalidated_model_cannot_be_counted_as_independent_empirical_confirmation()
    {
        var snapshot = ReviewedSnapshot();
        snapshot.Sources[0] = snapshot.Sources[0] with { AbstractText =
            "Limitations: Our theoretical model remains to be tested. Findings: Medicine availability increased in clinics." };
        snapshot.Sources[2] = snapshot.Sources[2] with { AbstractText = "Results: Medicine availability increased in clinics." };
        snapshot.Screening[2] = snapshot.Screening[2] with { Decision = AcademicScreeningDecision.Included };
        snapshot.Approvals[0] = snapshot.Approvals[0] with { IncludedSourceIds = ["S1", "S3"] };
        snapshot.Evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!.ToList();
        var themes = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!;
        Assert.Contains(themes, theme => theme.ThemeId.StartsWith("theoretical-scope-"));
        Assert.DoesNotContain(themes, theme => theme.ThemeId.Contains("comparison"));
    }

    [Theory]
    [InlineData("Managers identified early consultation as a facilitator of market entry.", true)]
    [InlineData("Market entry was facilitated by early consultation.", true)]
    [InlineData("Managers identified early consultation as a facilitator of access to care.", false)]
    [InlineData("Managers did not identify early consultation as a facilitator of market entry.", false)]
    [InlineData("Early consultation might have facilitated market entry.", false)]
    [InlineData("Managers identified early consultation as a facilitator of market entry for hospitals.", false)]
    public async Task Independent_qualitative_accounts_compare_the_explicit_relationship_without_requiring_exact_keywords(string second, bool comparable)
    {
        var snapshot = ReviewedSnapshot();
        snapshot.Sources[0] = snapshot.Sources[0] with
            { AbstractText = "Findings: Interviewees identified registration delays as a barrier to market entry." };
        snapshot.Sources[2] = snapshot.Sources[2] with
            { Authors = ["Researcher B"], PublicationYear = 2023, AbstractText = "Findings: " + second };
        snapshot.Screening[2] = snapshot.Screening[2] with { Decision = AcademicScreeningDecision.Included };
        snapshot.Approvals[0] = snapshot.Approvals[0] with { IncludedSourceIds = ["S1", "S3"] };
        snapshot.Evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!.ToList();
        var themes = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!;
        var compared = themes.Where(t => t.ThemeId.StartsWith("qualitative-comparison-")).ToArray();
        if (!comparable)
        {
            Assert.Empty(compared);
            return;
        }
        var theme = Assert.Single(compared);
        Assert.Contains("registration delays", theme.Statement);
        Assert.Contains("early consultation", theme.Statement);
        Assert.Contains("Researcher B (2023)", theme.Statement);
        Assert.Contains("an enabling condition", theme.Statement);
        Assert.Equal(snapshot.Evidence.Select(e => e.EvidenceId), theme.SupportingEvidenceIds);
        Assert.Empty(theme.ContradictingEvidenceIds);

        snapshot.Evidence[0] = snapshot.Evidence[0] with { Content = "An unsupported finding." };
        Assert.Equal("ACADEMIC_EVIDENCE_UNANCHORED", (await Run(new AcademicSynthesizeStageHandler(), snapshot)).ErrorCode);
    }
}
