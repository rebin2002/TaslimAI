using Taslim.Api.AcademicWorkflow;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public sealed class AcademicReviewedReportStagesTests
{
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
        Assert.Contains(snapshot.Themes, t => t.ResearchGaps.Any(g => g.Contains("safety")));
        snapshot.Chapters = (await Run(new AcademicDraftChapterStageHandler(), snapshot)).Output!.Chapters!.ToList();
        var restored = AcademicWorkflowSerialization.Deserialize(AcademicWorkflowSerialization.Serialize(snapshot));
        Assert.Equal(snapshot.Plan!.ChapterOutline, restored.Chapters.Select(c => c.Heading).ToArray());
        var blocks = restored.Chapters.SelectMany(c => c.Blocks).ToArray();
        Assert.Contains(blocks, b => b.Text.Contains("Some requested pages"));
        Assert.Contains(blocks, b => b.Text.Contains("metadata only"));
        var evidenceBlock = Assert.Single(blocks.Where(b => b.Quotes.Count > 0));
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
        Assert.Equal("ACADEMIC_NO_REVIEWED_EVIDENCE", outcome.ErrorCode);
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

    private static async Task<AcademicStageOutcome> Run(IAcademicStageHandler handler, AcademicWorkflowSnapshot snapshot)
    {
        var context = new AcademicStageContext { Snapshot = snapshot, Stage = handler.Stage, Attempt = 1, IdempotencyKey = "review-test" };
        Assert.Equal(AcademicStageEstimate.None, handler.Estimate(context));
        var outcome = await handler.ExecuteAsync(context, CancellationToken.None);
        Assert.Equal(AcademicUsageRecord.None, outcome.Usage);
        if (outcome.Succeeded) Assert.Null(AcademicWorkflowOrchestrator.ValidateOutputContract(handler.Stage, outcome.Output));
        return outcome;
    }

    private static AcademicWorkflowSnapshot ReviewedSnapshot()
    {
        var request = AcademicWorkflowFixtures.Request("reviewed-extract");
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
        return new AcademicWorkflowSnapshot
        {
            ProjectId = Guid.NewGuid(), WorkspaceId = request.WorkspaceId, Request = request,
            RequestKey = request.RequestKey, CreatedAtUtc = DateTime.UtcNow, Plan = plan, Sources = sources,
            Screening = sources.Select(s => new AcademicScreeningDecisionRecord
            {
                SourceId = s.SourceId, Decision = s.SourceId == "S1" ? AcademicScreeningDecision.Included : AcademicScreeningDecision.Excluded,
                Reason = "Student screening decision.",
            }).ToList(),
        };
    }
}
