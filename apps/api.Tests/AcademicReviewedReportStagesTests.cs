using Taslim.Api.AcademicWorkflow;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public sealed partial class AcademicReviewedReportStagesTests
{
    [Fact]
    public async Task Selected_private_pdf_page_is_verified_in_the_report_without_a_public_identifier()
    {
        const string passage = "Industry interviewees described the effect of regulation on product launch decisions.";
        var snapshot = ReviewedSnapshot();
        var pdf = new AcademicReviewedPdf(Guid.NewGuid(), "interview-study.pdf", 2, passage);
        snapshot.Sources[0] = snapshot.Sources[0] with
        {
            ReviewedPdf = pdf, AbstractText = null, AccessLevel = AcademicAccessLevel.FullText,
            IdentifierKind = null, IdentifierValue = null, Url = null,
        };
        snapshot.Plan = snapshot.Plan! with { RequireFullText = true };
        var extracted = await Run(new AcademicExtractStageHandler(), snapshot);
        Assert.True(extracted.Succeeded);
        snapshot.Evidence = extracted.Output!.Evidence!.ToList();
        Assert.Equal("PDF p. 2", Assert.Single(snapshot.Evidence).Locator);
        snapshot.Themes = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!.ToList();
        snapshot.Chapters = (await Run(new AcademicDraftChapterStageHandler(), snapshot)).Output!.Chapters!.ToList();
        var block = Assert.Single(snapshot.Chapters.SelectMany(s => s.Blocks), b => b.Quotes.Count > 0);
        Assert.Contains("PDF p. 2", block.Text);
        Assert.Equal(passage, Assert.Single(block.Quotes).QuotedText);
        Assert.True((await Run(new AcademicVerifyStageHandler(), snapshot)).Output!.Verification!.Passed);

        snapshot.Evidence[0] = snapshot.Evidence[0] with { Locator = "PDF p. 3" };
        Assert.False((await Run(new AcademicVerifyStageHandler(), snapshot)).Output!.Verification!.Passed);
    }

    [Fact]
    public async Task Reopened_checkpoint_keeps_supported_passages_and_citations_in_the_approved_outline()
    {
        var snapshot = ReviewedSnapshot();
        snapshot.DiscoveryPartial = true;
        snapshot.Request.Validate();
        var extract = await Run(new AcademicExtractStageHandler(), snapshot);
        Assert.True(extract.Succeeded);
        snapshot.Evidence = extract.Output!.Evidence!.ToList();
        var passage = Assert.Single(snapshot.Evidence);
        Assert.Equal("S1", passage.SourceId);
        Assert.Equal("The authors observed improved access after regulation.", passage.Content);
        Assert.Null(passage.Locator);

        snapshot.Themes = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!.ToList();
        Assert.Contains(snapshot.Themes, t => t.SupportingEvidenceIds.Contains(passage.EvidenceId));
        Assert.DoesNotContain(snapshot.Themes, theme => theme.Statement.Contains("exact", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snapshot.Themes, theme => theme.ThemeId.StartsWith("evidence-scope-", StringComparison.Ordinal));
        snapshot.Chapters = (await Run(new AcademicDraftChapterStageHandler(), snapshot)).Output!.Chapters!.ToList();
        var restored = AcademicWorkflowSerialization.Deserialize(AcademicWorkflowSerialization.Serialize(snapshot));
        Assert.All(restored.Chapters, chapter => Assert.Contains(chapter.Heading, snapshot.Plan!.ChapterOutline));
        Assert.DoesNotContain(restored.Chapters, chapter => chapter.Heading == "Findings");
        var blocks = restored.Chapters.SelectMany(c => c.Blocks).ToArray();
        Assert.Contains(blocks, b => b.Text.Contains("Some requested pages"));
        Assert.Contains(blocks, b => b.Text.Contains("one abstract"));
        var evidenceBlock = Assert.Single(blocks, b => b.Quotes.Count > 0);
        Assert.Equal("S1", Assert.Single(evidenceBlock.CitationSourceIds));
        Assert.Contains(passage.Content, evidenceBlock.Text);
        Assert.DoesNotContain(blocks, b => b.CitationSourceIds.Any(id => id != "S1"));
        Assert.DoesNotContain(blocks, b => b.Text.Contains("Excluded passage") || b.Text.Contains("Retracted passage"));

        var verification = (await Run(new AcademicVerifyStageHandler(), restored)).Output!.Verification!;
        Assert.True(verification.Passed);
        Assert.All(AcademicIntegrityGuard.RequiredVerificationChecks, check => Assert.Contains(check, verification.ChecksRun));
        // A real identifier must never lend credibility to a fabricated quotation.
        restored.Sources[0] = restored.Sources[0] with { AbstractText = "The abstract was revised and no longer includes the quoted passage." };
        verification = (await Run(new AcademicVerifyStageHandler(), restored)).Output!.Verification!;
        Assert.False(verification.Passed);
        Assert.Contains(verification.Issues, issue => issue.Code == "ACADEMIC_EVIDENCE_UNANCHORED");
    }

    [Fact]
    public async Task Catalogue_hits_and_full_text_indications_cannot_satisfy_a_full_text_only_plan()
    {
        var snapshot = ReviewedSnapshot();
        snapshot.Plan = snapshot.Plan! with { RequireFullText = true };
        var outcome = await Run(new AcademicExtractStageHandler(), snapshot);
        Assert.False(outcome.Succeeded);
        Assert.Equal("ACADEMIC_FULL_TEXT_REQUIRED", outcome.ErrorCode);
        snapshot.Plan = snapshot.Plan with { RequireFullText = false };
        snapshot.Screening.RemoveAll(x => x.SourceId == "S1");
        outcome = await Run(new AcademicExtractStageHandler(), snapshot);
        Assert.Equal("ACADEMIC_SOURCE_REVIEW_REQUIRED", outcome.ErrorCode);
    }

    [Fact]
    public async Task Very_long_passage_is_a_bounded_literal_excerpt_without_an_invented_locator()
    {
        var snapshot = ReviewedSnapshot();
        snapshot.Sources[0] = snapshot.Sources[0] with { AbstractText = string.Join("  ", Enumerable.Repeat("observation", 120)) };
        var outcome = await Run(new AcademicExtractStageHandler(), snapshot);
        var item = Assert.Single(outcome.Output!.Evidence!);
        Assert.True(item.Verbatim);
        Assert.Equal(25, item.Content.Split(' ').Length);
        Assert.True(AcademicAccessRules.ContainsNormalized(snapshot.Sources[0].AbstractText, item.Content));
        Assert.Null(item.Locator);
    }

    [Fact]
    public async Task Structured_studies_preserve_distinct_author_claims_and_compare_only_compatible_result_statements()
    {
        var snapshot = ReviewedSnapshot();
        snapshot.Plan = snapshot.Plan! with { Keywords = ["medicine availability"] };
        snapshot.Sources[0] = snapshot.Sources[0] with
        {
            AbstractText = "Methods: Clinics were followed prospectively. Results: Medicine availability increased in rural clinics. Conclusions: Follow-up is warranted.",
        };
        snapshot.Sources[2] = snapshot.Sources[2] with
        {
            AbstractText = "Results: Medicine availability decreased in rural clinics. Limitations: Follow-up was short.",
        };
        snapshot.Screening[2] = snapshot.Screening[2] with { Decision = AcademicScreeningDecision.Included };
        snapshot.Approvals[0] = snapshot.Approvals[0] with { IncludedSourceIds = ["S1", "S3"] };
        snapshot.Evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!.ToList();
        Assert.Contains(snapshot.Evidence, e => e.AbstractSection == "Interpretation" && e.Content == "Follow-up is warranted.");
        Assert.Contains(snapshot.Evidence, e => e.AbstractSection == "Limitations" && e.Content == "Follow-up was short.");
        snapshot.Themes = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!.ToList();
        var comparison = Assert.Single(snapshot.Themes, t => t.ContradictingEvidenceIds.Any());
        Assert.Contains("Medicine availability", comparison.Statement);
        Assert.Contains(snapshot.Evidence, e => comparison.ContradictingEvidenceIds.Contains(e.EvidenceId) && e.SourceId == "S3");
        snapshot.Chapters = (await Run(new AcademicDraftChapterStageHandler(), snapshot)).Output!.Chapters!.ToList();
        var blocks = snapshot.Chapters.SelectMany(chapter => chapter.Blocks).ToArray();
        var comparisonBlock = Assert.Single(blocks, b => b.Text == comparison.Statement);
        Assert.Equal(new[] { "S1", "S3" }, comparisonBlock.CitationSourceIds);
        Assert.Equal(snapshot.Evidence.Count, blocks.SelectMany(b => b.Quotes).Distinct().Count());
        Assert.Equal(snapshot.Evidence.Count, blocks.Sum(b => b.Quotes.Count));
        Assert.True((await Run(new AcademicVerifyStageHandler(), snapshot)).Output!.Verification!.Passed);

        // Opposing verbs under different conditions are insufficient for a contradiction.
        snapshot.Sources[2] = snapshot.Sources[2] with { AbstractText = "Results: Medicine availability decreased in urban clinics." };
        snapshot.Evidence = (await Run(new AcademicExtractStageHandler(), snapshot)).Output!.Evidence!.ToList();
        var revised = (await Run(new AcademicSynthesizeStageHandler(), snapshot)).Output!.Themes!;
        Assert.DoesNotContain(revised, t => t.ContradictingEvidenceIds.Any());
    }

    [Theory]
    [InlineData("en", "same direction", "opposite directions", "neither pooled nor weighted")]
    [InlineData("ar", "الاتجاه نفسه", "اتجاهات متعاكسة", "لا يمثل تقديراً إحصائياً مجمّعاً")]
    [InlineData("ckb-IQ", "هەمان ئاراستە", "ئاراستەی پێچەوانە", "هەڵسەنگاندنێکی ئاماریی گشتی نین")]
    [InlineData("zh-CN", "相同的方向", "方向相反", "不能作为合并估计")]
    public void Revised_findings_keep_the_reviewed_direction_precision_and_evidence(string language,
        string sameDirection, string opposingDirection, string rangeCaveat)
    {
        AcademicEvidenceItem Result(string id, string text) => new()
        {
            EvidenceId = id, SourceId = id, Topic = "Access", AbstractSection = "Results", Content = text, Verbatim = true,
        };
        var evidence = new[] {
            Result("a", "Local medicine access increased in rural clinics."),
            Result("b", "Local medicine access rose in rural clinics."),
            Result("c", "Local medicine prices increased in rural clinics."),
            Result("d", "Local medicine prices decreased in rural clinics."),
            Result("e", "Coverage was 13.50% in rural clinics."),
            Result("f", "Coverage was 30.05% in rural clinics."),
            Result("g", "Coverage was 78% in urban clinics."),
        };
        var approved = AcademicOutcomeComparison.Compare(evidence, language);
        var edits = AcademicOutcomeComparison.WritingAlternatives(evidence, approved, language);
        Assert.Equal(3, edits.Count);
        Assert.Contains(edits.Values, s => s.Contains("Local medicine access") && s.Contains(sameDirection));
        Assert.Contains(edits.Values, s => s.Contains("Local medicine prices") && s.Contains(opposingDirection));
        var range = Assert.Single(edits.Values, s => s.Contains("Coverage"));
        Assert.Contains("13.50%", range);
        Assert.Contains("30.05%", range);
        Assert.DoesNotContain("78%", range);
        Assert.Contains(rangeCaveat, range);
        var modified = approved.Select(t => t with { Statement = t.Statement + " Additional interpretation." }).ToArray();
        Assert.Empty(AcademicOutcomeComparison.WritingAlternatives(evidence, modified, language));
        var differentSources = approved.Select(t => t with { SupportingEvidenceIds = ["different-evidence"] }).ToArray();
        Assert.Empty(AcademicOutcomeComparison.WritingAlternatives(evidence, differentSources, language));
    }

    [Fact]
    public void Percentages_compare_with_matching_denominators_and_never_pool_different_groups()
    {
        AcademicEvidenceItem Result(string id, string text) => new()
        {
            EvidenceId = id, SourceId = id, Topic = "Access", AbstractSection = "Results", Content = text, Verbatim = true,
        };
        var evidence = new[] {
            Result("a", "Medicine availability was 63.5% in rural clinics."),
            Result("b", "Medicine availability was 82% in rural clinics."),
            Result("c", "Medicine availability was 33% in urban clinics."),
        };
        var theme = Assert.Single(AcademicOutcomeComparison.Compare(evidence, "en"));
        Assert.Equal(new[] { "a", "b" }, theme.SupportingEvidenceIds);
        Assert.Contains("63.5% to 82%", theme.Statement);
        // Absence of a detected association is not a finding in the opposite direction.
        Assert.Empty(AcademicOutcomeComparison.Compare([
            Result("a", "Medicine access was associated with distance."),
            Result("b", "Medicine access was not associated with distance."),
        ], "en"));
    }

    [Fact]
    public async Task Stale_or_implicit_source_approval_never_releases_the_selected_abstracts()
    {
        var snapshot = ReviewedSnapshot();
        snapshot.Approvals[0] = snapshot.Approvals[0] with { CheckpointRevision = 1 };
        Assert.Equal("ACADEMIC_SOURCE_REVIEW_REQUIRED", (await Run(new AcademicExtractStageHandler(), snapshot)).ErrorCode);
        snapshot.Approvals[0] = snapshot.Approvals[0] with { CheckpointRevision = 2, IncludedSourceIds = null };
        Assert.Equal("ACADEMIC_SOURCE_REVIEW_REQUIRED", (await Run(new AcademicExtractStageHandler(), snapshot)).ErrorCode);
    }

    private static async Task<AcademicStageOutcome> Run(IAcademicStageHandler handler, AcademicWorkflowSnapshot snapshot)
    {
        var context = new AcademicStageContext { Snapshot = snapshot, Stage = handler.Stage, Attempt = 1, IdempotencyKey = "review-test" };
        Assert.Equal(AcademicStageEstimate.None, handler.Estimate(context));
        var outcome = await handler.ExecuteAsync(context, CancellationToken.None);
        Assert.Equal(AcademicUsageRecord.None, outcome.Usage);
        if (outcome.Succeeded) Assert.Null(AcademicWorkflowOrchestrator.ValidateOutputContract(handler.Stage, outcome.Output));
        return outcome;
    }

    private static AcademicWorkflowSnapshot ReviewedSnapshot(AcademicWorkflowRequest? input = null)
    {
        var request = input ?? AcademicWorkflowFixtures.Request("reviewed-extract");
        var plan = AcademicWorkflowFixtures.Plan() with { Keywords = ["regulation", "safety"], MinimumPeerReviewed = 2, MinimumSources = 3 };
        var source = new AcademicSourceRecord
        {
            SourceId = "S1", DedupKey = "doi:10.1001/study", Title = "Access study", SourceType = "journal_article",
            IdentifierKind = AcademicIdentifierKind.Doi, IdentifierValue = "10.1001/study",
            AccessLevel = AcademicAccessLevel.Abstract, Authors = ["Researcher A"], PublicationYear = 2020,
            AbstractText = "We collected data. The authors observed improved access after regulation.",
        };
        var sources = new List<AcademicSourceRecord>
        {
            source,
            source with { SourceId = "S2", Title = "Book edition", DedupKey = "isbn:9780198808732", SourceType = "book",
                IdentifierKind = AcademicIdentifierKind.Isbn, IdentifierValue = "9780198808732", AccessLevel = AcademicAccessLevel.MetadataOnly, AbstractText = null },
            source with { SourceId = "S3", DedupKey = "doi:10.1001/excluded", IdentifierValue = "10.1001/excluded", AbstractText = "Excluded passage." },
            source with { SourceId = "S4", DedupKey = "doi:10.1001/retracted", IdentifierValue = "10.1001/retracted", IsRetracted = true, AbstractText = "Retracted passage." },
        };
        var snapshot = new AcademicWorkflowSnapshot
        {
            ProjectId = Guid.NewGuid(), WorkspaceId = request.WorkspaceId, Request = request,
            RequestKey = request.RequestKey, CreatedAtUtc = DateTime.UtcNow, Plan = plan, Sources = sources,
            Screening = sources.Select(s => new AcademicScreeningDecisionRecord
            {
                SourceId = s.SourceId, Decision = s.SourceId == "S1" ? AcademicScreeningDecision.Included : AcademicScreeningDecision.Excluded,
                Reason = "Student screening decision.",
            }).ToList(),
        };
        snapshot.Stage(AcademicStage.Screen).OutputCheckpointRevision = 2;
        snapshot.Approvals.Add(new AcademicApprovalRecord
        {
            ApprovalKey = AcademicWorkflowSerialization.BuildApprovalKey(snapshot.ProjectId, AcademicApprovalKind.SourceLibrary, 2),
            Kind = AcademicApprovalKind.SourceLibrary, Decision = AcademicApprovalDecision.Approved, CheckpointRevision = 2,
            IncludedSourceIds = ["S1"], DecidedByUserId = Guid.NewGuid(), DecidedAtUtc = DateTime.UtcNow,
        });
        return snapshot;
    }
}
