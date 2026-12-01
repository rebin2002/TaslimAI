using System.Net;
using System.Net.Http.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.AcademicExport;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.AcademicTemplates;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Persistence;
using UglyToad.PdfPig;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public partial class AcademicProjectsApiTests
{
    [Fact]
    public async Task Manuscript_saves_exact_chapter_with_owner_and_revision_fences()
    {
        var (ownerClient, workspace) = await RegisterAsync();
        var (otherClient, _) = await RegisterAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var owner = await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspace).Select(m => m.UserId).SingleAsync();
        var initial = SourceReviewFixture(workspace, owner);
        Assert.True(await scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>().TryCreateAsync(initial, default));
        var path = $"/api/academic-projects/{initial.ProjectId}/manuscript";
        var started = await ownerClient.GetFromJsonAsync<AcademicManuscriptDto>(path);
        Assert.NotNull(started);
        Assert.Equal(20_000, started.TargetWords);
        Assert.Equal(20_000, started.Chapters.Sum(ch => ch.TargetWords));
        Assert.Equal(6, started.Chapters.Count);
        Assert.Equal(0, started.WordCount);

        async Task<HttpResponseMessage> Save(HttpClient client, long expected, string text) => await SendWithCsrfAsync(client,
            new HttpRequestMessage(HttpMethod.Put, path + "/chapters/chapter-1") { Content = JsonContent.Create(new { expectedRevision = expected, text }) });

        var text = string.Join(' ', Enumerable.Repeat("two-words", 19_997)) + "\n\n学術 𐐀𐐨";
        Assert.Equal(HttpStatusCode.NotFound, (await Save(otherClient, started.Revision, text)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherClient.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(ownerClient, started.Revision, "[[cite:wrong]]")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Save(ownerClient, started.Revision, text)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Save(ownerClient, started.Revision, "stale replacement")).StatusCode);
        var loaded = await ownerClient.GetFromJsonAsync<AcademicManuscriptDto>(path);
        Assert.Equal(text, loaded!.Chapters.First().Text);
        Assert.Equal(20_000, loaded.WordCount);
        Assert.Equal(started.Revision + 1, loaded.Revision);
        var adjusted = await PostJsonAsync(ownerClient, path + "/target", new { expectedRevision = loaded.Revision, targetWords = 21_000 });
        Assert.Equal(HttpStatusCode.OK, adjusted.StatusCode);
        var latest = await adjusted.Content.ReadFromJsonAsync<AcademicManuscriptDto>();
        Assert.Equal(text, latest!.Chapters.First().Text);
        Assert.Equal(21_000, latest.Chapters.Sum(ch => ch.TargetWords));
        var staleExport = await PostJsonAsync(ownerClient, path + "/export", new { expectedRevision = loaded.Revision, format = "pdf" });
        Assert.Equal(HttpStatusCode.Conflict, staleExport.StatusCode);
    }

    [Theory]
    [InlineData(AcademicDeliverable.EvidenceReview, 6)]
    [InlineData(AcademicDeliverable.ResearchProposal, 6)]
    [InlineData(AcademicDeliverable.Dissertation, 2)]
    public void Fresh_manuscript_uses_its_outline_and_excludes_source_workflow_diagnostics(AcademicDeliverable deliverable, int count)
    {
        var request = AcademicWorkflowFixtures.Request("outline") with { Deliverable = deliverable, UniversityWordLimit = 15_000 };
        var state = new AcademicWorkflowSnapshot
        {
            WorkspaceId = request.WorkspaceId, ProjectId = Guid.NewGuid(), RequestKey = request.RequestKey, Request = request,
            CreatedAtUtc = DateTime.UtcNow, Plan = AcademicWorkflowFixtures.Plan() with { ChapterOutline = ["Background", "Fieldwork"] },
            Chapters = [new() { ChapterId = "legacy", Heading = "Search results", Blocks = [new()
            {
                BlockId = "legacy-1", Kind = AcademicBlockKind.Paragraph, Text = "No exact keyword match.",
            }] }],
        };
        var manuscript = AcademicManuscripts.Read(state);
        Assert.Equal(count, manuscript.Chapters.Count);
        Assert.Equal(15_000, manuscript.TargetWords);
        Assert.All(manuscript.Chapters, ch => Assert.Empty(ch.Text));
        Assert.DoesNotContain(manuscript.Chapters, ch => ch.Heading == "Search results");
        if (deliverable == AcademicDeliverable.Dissertation) Assert.Equal("Fieldwork", manuscript.Chapters.Last().Heading);
        Assert.Throws<AcademicSavedReportException>(() => AcademicManuscripts.Export(state, manuscript));
    }

    [Fact]
    public void Manuscript_cites_one_work_across_reviewed_abstract_and_multiple_pdf_pages_without_an_invented_pinpoint()
    {
        var state = SourceReviewFixture(Guid.NewGuid(), Guid.NewGuid());
        var original = state.Sources[0];
        foreach (var number in new[] { 4, 9 })
        {
            var text = $"A passage verified on physical page {number}.";
            var record = original with { ReviewedPdf = new(Guid.NewGuid(), "text.pdf", number, text) };
            state.ManuscriptSources.Add(new(record, new()
            {
                EvidenceId = $"p{number}", SourceId = original.SourceId, Content = text, Topic = "Review", Verbatim = true,
                Locator = $"PDF p. {number}",
            }));
        }
        state.Manuscript = new(20_000, [new("chapter-1", "Overview", $"One work [[cite:{original.SourceId}]].")]);
        var report = AcademicManuscripts.Export(state, AcademicManuscripts.Read(state));
        var row = Assert.Single(report.Sources);
        Assert.Equal(new[] { 4, 9 }, row.ScholarlyCitation!.ReviewedPdfPages);
        Assert.True(row.ScholarlyCitation.AlsoReviewedAbstract);
        Assert.Null(row.ScholarlyCitation.ReviewedPdfPage);
        Assert.Contains("p. 4", row.AccessNote);
        Assert.Contains("p. 9", row.AccessNote);
        Assert.Contains("abstract", row.AccessNote);
        Assert.DoesNotContain("PDF p.", new AcademicReportCitations(report).Markers([original.SourceId]));
    }

    [Theory]
    [InlineData("ar", "منهجية البحث", "المقابلات النوعية", "arabic-dissertation-ar.naskh.band.indic.outside")]
    [InlineData("ku", "میتۆدی توێژینەوە", "توێژینەوەی زانستی", "kurdish-thesis-ckb.naskh.latin.150")]
    [InlineData("zh", "研究方法", "访谈数据", "classic-thesis.times.150.classic.center")]
    public void Manuscript_scripts_roundtrip_through_the_selected_writing_direction(string language, string heading, string passage, string template)
    {
        var request = AcademicWorkflowFixtures.Request("translated") with { Language = language, WorkingTitle = heading };
        var half = string.Join(' ', Enumerable.Repeat(passage, 240));
        var state = new AcademicWorkflowSnapshot
        {
            ProjectId = Guid.NewGuid(), WorkspaceId = request.WorkspaceId, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            RequestKey = request.RequestKey, Request = request,
            Sources = [AcademicWorkflowFixtures.Sources()[0] with { SourceId = "S1" }],
            Evidence = [AcademicWorkflowFixtures.Evidence()[0] with { SourceId = "S1" }],
            Screening = [AcademicWorkflowFixtures.Screening()[0] with { SourceId = "S1" }],
            Manuscript = new(20_000, [new("chapter-1", heading, half + " [[cite:S1]] " + half)]),
        };
        var manuscript = AcademicManuscripts.Read(state.Clone());
        Assert.Equal(480 * (language == "zh" ? 4 : 2), manuscript.WordCount);
        var model = AcademicManuscripts.Export(state, manuscript);
        var spec = AcademicTemplateRegistry.GetConfiguration(template)!.Spec;
        var word = AcademicReportDocxRenderer.Render(spec, model, null);
        var pdf = AcademicReportPdfRenderer.Render(spec, model, null);
        var checkedWord = AcademicExportFileValidator.ValidateDocx(word, model, spec);
        var checkedPdf = AcademicExportFileValidator.ValidatePdf(pdf, model);
        Assert.True(checkedWord.Passed, string.Join(", ", checkedWord.Violations));
        Assert.True(checkedPdf.Passed, string.Join(", ", checkedPdf.Violations));
        // Re-opened body text is checked for every manuscript paragraph by the artifact gate;
        // a model containing a different paragraph must therefore fail that same gate.
        var changed = state.Clone();
        changed.Manuscript = new(20_000, [new("chapter-1", heading, "Missing edited passage")]);
        var mismatch = AcademicManuscripts.Export(changed, AcademicManuscripts.Read(changed));
        Assert.False(AcademicExportFileValidator.ValidatePdf(pdf, mismatch).Passed);
        var wrongYear = state.Clone();
        wrongYear.Sources[0] = wrongYear.Sources[0] with { PublicationYear = 1991 };
        var altered = AcademicManuscripts.Export(wrongYear, AcademicManuscripts.Read(wrongYear));
        Assert.False(AcademicExportFileValidator.ValidatePdf(pdf, altered).Passed);
    }

    [Fact]
    public void Long_manuscript_roundtrips_both_formats_and_retains_citation_positions_and_last_chapter()
    {
        var state = SourceReviewFixture(Guid.NewGuid(), Guid.NewGuid());
        const string id = "S1";
        state.Sources[0] = state.Sources[0] with { SourceId = id };
        state.Screening[0] = state.Screening[0] with { SourceId = id };
        state.Evidence[0] = state.Evidence[0] with { SourceId = id };
        var beginning = "First clause [[cite:S1]] with the second clause after its citation.";
        var paragraph = string.Join(' ', Enumerable.Repeat("decision", 100));
        var longCited = string.Join(' ', Enumerable.Repeat("multi-page", 1200)) + " before [[cite:S1]] concluding this passage.";
        state.Manuscript = new(20_000, [
            new("chapter-1", "First chapter", beginning + "\n\n" + longCited + "\n\n" + string.Join("\n\n", Enumerable.Repeat(paragraph, 200))),
            new("chapter-2", "Last chapter", "The final independent observation appears here."),
        ]);
        var manuscript = AcademicManuscripts.Read(state.Clone());
        Assert.True(manuscript.WordCount > 20_000);
        var report = AcademicManuscripts.Export(state, manuscript);
        var layout = new AcademicReportCitations(report);
        var cited = layout.ParagraphText(report.Sections[0].Blocks[0]);
        Assert.Equal(beginning.Replace("[[cite:S1]]", layout.Markers([id])), cited);
        var spec = AcademicTemplateRegistry.GetConfiguration("classic-thesis.times.150.classic.center")!.Spec;
        var word = AcademicReportDocxRenderer.Render(spec, report, "Edited by the researcher.");
        var pdf = AcademicReportPdfRenderer.Render(spec, report, "Edited by the researcher.");
        var checkedWord = AcademicExportFileValidator.ValidateDocx(word, report, spec);
        var checkedPdf = AcademicExportFileValidator.ValidatePdf(pdf, report);
        Assert.True(checkedWord.Passed, string.Join(", ", checkedWord.Violations));
        Assert.True(checkedPdf.Passed, string.Join(", ", checkedPdf.Violations));
        using var document = WordprocessingDocument.Open(new MemoryStream(word), false);
        var paragraphs = document.MainDocumentPart!.Document!.Body!.Descendants<Paragraph>().Select(p => p.InnerText).ToArray();
        Assert.Equal(200, paragraphs.Count(p => p == paragraph));
        Assert.Contains(cited, paragraphs);
        Assert.Contains(state.Manuscript.Chapters.Last().Text, paragraphs);
        using var portable = PdfDocument.Open(pdf);
        var extracted = string.Join(' ', portable.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        Assert.Equal(20_000, System.Text.RegularExpressions.Regex.Matches(extracted, @"\bdecision\b").Count);
        Assert.Contains("final independent observation", extracted);
    }
}
