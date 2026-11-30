using Taslim.Api.AcademicWorkflow;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public sealed class AcademicProposalDesignTests
{
    [Fact]
    public void Interview_design_links_three_distinct_probes_to_the_approved_questions_without_inventing_results()
    {
        const string methods = "Purposive sampling, semi-structured interviews, a review of policy documents, and thematic analysis.";
        const string population = "Regulatory affairs staff, market-access managers and regulatory officials";
        var plan = AcademicWorkflowFixtures.Plan() with
        {
            Method = AcademicMethod.Qualitative, PlannedMethods = methods, PopulationOrContext = population,
            SubQuestions = ["What role do staff play in a decision?", "How do interactions inform decisions?",
                "Which challenges and opportunities arise?", "How are other barriers experienced?"],
        };
        var sections = AcademicProposalDesign.Sections(Snapshot("en", plan));
        var design = string.Join(" ", sections[0].Paragraphs);
        Assert.Contains(population, design);
        Assert.Single(sections.SelectMany(s => s.Paragraphs), text => text.Contains(methods));
        var collection = sections[1].Paragraphs;
        Assert.DoesNotContain(collection, text => text.Contains("documentary or observational"));
        Assert.Contains(collection, text => text.Contains("sub-question 1") && text.Contains("Who offered advice"));
        Assert.Contains(collection, text => text.Contains("sub-question 2") && text.Contains("each side of a contact, separately"));
        Assert.Contains(collection, text => text.Contains("sub-question 3") && text.Contains("where progress stalled"));
        Assert.DoesNotContain(collection, text => text.Contains("sub-question 4"));
        Assert.DoesNotContain(sections[2].Paragraphs, text => text.Contains(plan.SubQuestions[0]));
        Assert.Contains(sections[2].Paragraphs, text => text.Contains("case that does not fit"));
        Assert.Contains(sections[3].Paragraphs, text => text.Contains("could identify a speaker"));
        Assert.DoesNotContain(sections.SelectMany(s => s.Paragraphs), text =>
            text.Contains("participants reported", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("approval was obtained", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void An_explicit_documentary_qualitative_design_does_not_replace_the_student_sampling_or_add_interview_procedures()
    {
        var plan = AcademicWorkflowFixtures.Plan() with
        {
            Method = AcademicMethod.Qualitative, PlannedMethods = "Read every eligible archival record by date.",
            SubQuestions = ["How is responsibility assigned?"],
        };
        var sections = AcademicProposalDesign.Sections(Snapshot("en", plan));
        Assert.Contains(plan.PlannedMethods, string.Join(" ", sections[0].Paragraphs));
        Assert.DoesNotContain(sections.SelectMany(s => s.Paragraphs), text => text.Contains("purposive", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(sections[1].Paragraphs, text => text.Contains("interview", StringComparison.OrdinalIgnoreCase));
        var ethics = Assert.Single(sections[3].Paragraphs);
        Assert.Contains("reuse permissions", ethics);
        Assert.DoesNotContain("recruitment", ethics);
        Assert.DoesNotContain("speaker", ethics);
    }

    [Theory]
    [InlineData("Document participant experiences in new diary entries.", true)]
    [InlineData("Analyse published interviews and existing policy documents.", false)]
    public void The_verb_document_and_preexisting_interview_records_have_distinct_ethics(string planned, bool participantEthics)
    {
        var plan = AcademicWorkflowFixtures.Plan() with { Method = AcademicMethod.Qualitative, PlannedMethods = planned };
        var sections = AcademicProposalDesign.Sections(Snapshot("en", plan));
        var ethics = Assert.Single(sections[3].Paragraphs);
        Assert.Equal(participantEthics, ethics.Contains("take part"));
        Assert.Equal(!participantEthics, ethics.Contains("reuse permissions"));
    }

    [Theory]
    [InlineData("ar", "تحليل الوثائق الرسمية والمحفوظات", "إعادة استخدامها")]
    [InlineData("ckb", "پشکنینی بەڵگەنامە و ئەرشیف", "بەکارهێنانەوەی")]
    [InlineData("zh", "分析公开文件与档案", "再利用许可")]
    public void Documentary_ethics_respects_the_approved_procedures_in_each_supported_translation(string language, string planned, string expected)
    {
        var plan = AcademicWorkflowFixtures.Plan() with { Method = AcademicMethod.Qualitative, PlannedMethods = planned };
        Assert.Contains(expected, Assert.Single(AcademicProposalDesign.Sections(Snapshot(language, plan))[3].Paragraphs));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ar-IQ")]
    [InlineData("ku")]
    [InlineData("ckb-IQ")]
    [InlineData("zh-CN")]
    public void Every_method_produces_distinct_analysis_and_localised_sections(string language)
    {
        var analyses = new HashSet<string>();
        var englishHeadings = AcademicProposalDesign.Headings("en");
        foreach (var method in Enum.GetValues<AcademicMethod>())
        {
            var plan = AcademicWorkflowFixtures.Plan() with { Method = method, SubQuestions = [] };
            var sections = AcademicProposalDesign.Sections(Snapshot(language, plan));
            Assert.Equal(AcademicProposalDesign.Headings(language), sections.Select(s => s.Heading));
            Assert.Equal(6, sections.Count);
            Assert.All(sections, section => Assert.All(section.Paragraphs, p => Assert.False(string.IsNullOrWhiteSpace(p))));
            var analysis = Assert.Single(sections[2].Paragraphs);
            Assert.True(analyses.Add(analysis), $"Repeated analysis for {method} in {language}");
            if (language != "en")
            {
                Assert.DoesNotContain(sections[2].Heading, englishHeadings);
                Assert.DoesNotContain("The researcher", analysis);
            }
        }
    }

    [Fact]
    public void Explicit_mixed_design_integrates_strands_once_and_document_studies_retain_document_ethics()
    {
        var mixedPlan = AcademicWorkflowFixtures.Plan() with
        {
            Method = AcademicMethod.MixedMethods,
            Methodologies = [AcademicMethod.Qualitative, AcademicMethod.Quantitative, AcademicMethod.MixedMethods],
            SubQuestions = [],
        };
        var mixed = AcademicProposalDesign.Sections(Snapshot("en", mixedPlan));
        Assert.Contains("joint display", Assert.Single(mixed[2].Paragraphs));
        var desk = AcademicProposalDesign.Sections(Snapshot("en", mixedPlan with
        {
            Method = AcademicMethod.DoctrinalLegal, Methodologies = [], PlannedMethods = "Document analysis without interviews",
            SubQuestions = ["What role is assigned to each body?"],
        }));
        Assert.Contains("official source", Assert.Single(desk[1].Paragraphs));
        Assert.Contains("reuse permissions", Assert.Single(desk[3].Paragraphs));
        Assert.DoesNotContain(desk.SelectMany(s => s.Paragraphs), p => p.Contains("Who offered advice"));
    }

    private static AcademicWorkflowSnapshot Snapshot(string language, AcademicResearchPlan plan)
    {
        var request = AcademicWorkflowFixtures.Request("proposal-design") with { Language = language, Method = plan.Method };
        return new()
        {
            ProjectId = Guid.NewGuid(), WorkspaceId = request.WorkspaceId, Request = request,
            RequestKey = request.RequestKey, CreatedAtUtc = DateTime.UtcNow, Plan = plan,
        };
    }
}
