using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using DocumentFormat.OpenXml.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.AcademicExport;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.AcademicIntegration.Persistence;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.AcademicTemplates;
using Taslim.Api.Contracts;
using Taslim.Api.Controllers;
using Taslim.Api.Domain;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Issue #1267 integration slice: template library (#1260/#1265) wired to completed research reports
/// (#1259 Phase A persistence). The tests below pin exactly the guarantees that slice promises:
///
///   - tenant isolation: another student cannot see, summarise or render someone else's saved report,
///     and the refusal shape is identical to "missing" so job ids do not leak across tenants;
///   - re-export without any charge: the endpoints create no generation job, no usage transaction and
///     no provider attempt, before or after repeat exports, under any mode;
///   - citations and content preserved; metadata-only rows honestly labelled; the AI-use disclosure
///     never hidden; the produced file is re-opened and inspected, not trusted blindly;
///   - the merged bibliography integrity gate runs on every real export.
/// </summary>
public sealed partial class AcademicExportIntegrationTests : IClassFixture<TaslimApiFactory>
{
    private readonly TaslimApiFactory _factory;

    public AcademicExportIntegrationTests(TaslimApiFactory factory)
    {
        _factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    // ── fixtures ────────────────────────────────────────────────────────────────────────

    private sealed record Principal(string UserId, Guid WorkspaceId, HttpClient Client);

    private async Task<Principal> RegisterAsync(string label)
    {
        var client = _factory.CreateClient();
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    displayName = label,
                    email = $"academic-export-{Guid.NewGuid():N}@example.com",
                    password = "StrongPassword!123",
                    preferredLanguage = "en",
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new Principal(
            body.GetProperty("user").GetProperty("id").GetString()!,
            body.GetProperty("personalWorkspace").GetProperty("id").GetGuid(),
            client);
    }

    [Fact]
    public async Task Verified_checkpoint_saves_one_creator_private_report_and_exports_its_exact_reviewed_citation()
    {
        var owner = await RegisterAsync("Scholarly report owner");
        var other = await RegisterAsync("Other researcher");
        var projectId = Guid.NewGuid();
        var key = $"report-{projectId:N}";
        var snapshot = new AcademicWorkflowSnapshot
        {
            ProjectId = projectId, WorkspaceId = owner.WorkspaceId, CreatedByUserId = Guid.Parse(owner.UserId),
            RequestKey = key, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            Request = new AcademicWorkflowRequest
            {
                WorkspaceId = owner.WorkspaceId, RequestKey = key, ResearchQuestion = "Library access", Discipline = "Education",
            },
        };
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(), WorkspaceId = owner.WorkspaceId, UserId = Guid.Parse(other.UserId),
                Role = WorkspaceRole.Member, JoinedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            var store = new EfAcademicWorkflowStateStore(db, new AcademicWorkflowReport());
            Assert.True(await store.TryCreateAsync(snapshot, default));
            snapshot.State = AcademicProjectState.Completed;
            snapshot.Revision = 1;
            snapshot.Verification = new AcademicVerificationReport { Passed = true, ChecksRun = ["citations"] };
            snapshot.Sources.Add(new AcademicSourceRecord
            {
                SourceId = "S7", Title = "Access to libraries", Authors = ["A. Reader"], SourceType = "book",
                AccessLevel = AcademicAccessLevel.Abstract, DedupKey = "sample-edition",
                IdentifierKind = AcademicIdentifierKind.Isbn, IdentifierValue = "9780306406157",
                AbstractText = "The study compared evening library hours.",
                AccessNote = "Retraction status unverified. Full-work reuse permission has not been established.",
            });
            snapshot.Screening.Add(new AcademicScreeningDecisionRecord { SourceId = "S7", Decision = AcademicScreeningDecision.Included, Reason = "Reviewed" });
            snapshot.Evidence.Add(new AcademicEvidenceItem { EvidenceId = "E7", SourceId = "S7", Topic = "Opening hours", Content = "The study compared evening library hours." });
            snapshot.Chapters.Add(new AcademicChapterDraft
            {
                ChapterId = "c1", Heading = "Findings", Blocks = [new AcademicChapterBlock
                {
                    BlockId = "b1", Kind = AcademicBlockKind.Paragraph, Text = "The study compared evening library hours.", CitationSourceIds = ["S7"],
                }],
            });
            var checkpointKey = $"complete-{projectId:N}";
            Assert.Equal(AcademicCommitStatus.Committed, (await store.TryCommitAsync(snapshot, 0, checkpointKey, default)).Status);
            Assert.Equal(AcademicCommitStatus.DuplicateCheckpoint, (await store.TryCommitAsync(snapshot, 0, checkpointKey, default)).Status);
            Assert.Equal(projectId, (await store.LoadAsync(projectId, default))!.ReportJobId);
            Assert.Equal(1, db.ResearchSources.Count(row => row.GenerationJobId == projectId));
            Assert.Equal(0, db.UsageTransactions.Count(row => row.GenerationJobId == projectId));
        }

        var summary = await owner.Client.GetFromJsonAsync<JsonElement>($"/api/academic-export/jobs/{projectId}/report");
        Assert.Equal(projectId, summary.GetProperty("jobId").GetGuid());
        Assert.Equal(0, summary.GetProperty("fullTextSourceCount").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/academic-export/jobs/{projectId}/report")).StatusCode);

        foreach (var format in new[] { "docx", "pdf" })
        {
            using var download = await ExportFileAsync(owner, projectId, "classic-thesis.times.150.classic.center", format);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            var text = format == "pdf" ? PdfText(await download.Content.ReadAsByteArrayAsync()) : Collapse(await DocxBodyText(download));
            foreach (var expected in new[] { "The study compared evening library hours. (Reader, n.d.)", "Reader, A.", "ISBN 9780306406157", "Abstract reviewed.", "Retraction status unverified." })
                Assert.Contains(Collapse(expected), text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Preliminary_evidence_brief_prints_the_limitation_and_apa_reference_in_both_artifacts()
    {
        const string title = "A strategic management process: the role of decision-making style and organisational performance";
        const string finding = "Research limitations/implications This research results in a conceptual model only; it remains to be tested in actual practice.";
        const string doi = "10.1108/jwam-10-2022-0074";
        const string sourceId = "S5A404DD34111";
        var owner = await RegisterAsync("Evidence brief author");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var project = Guid.NewGuid();
        var job = new GenerationJob
        {
            Id = project, WorkspaceId = owner.WorkspaceId, CreatedByUserId = Guid.Parse(owner.UserId),
            JobType = GenerationJobTypes.ResearchGenerate, Status = GenerationJobStatus.Succeeded,
            RequestId = $"academic-project:{project:N}", Title = "Market access decisions",
            CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
            ResultJson = JsonSerializer.Serialize(new
            {
                title = "Market access decisions", language = "en", subtitle = "Preliminary evidence brief", deliverable = "EvidenceReview",
                assessment = new { kind = "PreliminaryEvidenceBrief", isPreliminary = true, reviewedSourceCount = 1,
                    reviewedPdfSourceCount = 0, hasCrossSourceComparison = false },
                sections = new[] { new { heading = "Limitations", blocks = new[] {
                    new { type = "paragraph", text = $"The authors report a limitation: “{finding}”", citationIds = new[] { sourceId } } } } },
            }),
        };
        var source = new AcademicSourceRecord
        {
            SourceId = sourceId, DedupKey = doi, Title = title, Authors = ["Tamilarasu Sinnaiah", "Sabrinah Adam", "Batiah Mahadi"],
            SourceType = "journal_article", AccessLevel = AcademicAccessLevel.Abstract, PublicationYear = 2023,
            ContainerTitle = "Journal of Work-Applied Management", Volume = "15", Issue = "1", PageRange = "37–50",
            IdentifierKind = AcademicIdentifierKind.Doi, IdentifierValue = doi,
        };
        job.ResearchSources.Add(new ResearchSource
        {
            Id = Guid.NewGuid(), WorkspaceId = owner.WorkspaceId, GenerationJobId = project, CitationId = sourceId,
            Title = title, SourceType = "journal_article", PublishedAt = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            IsSelected = true, Rank = 1, RetrievedAt = DateTime.UtcNow, ExtractedText = finding,
            MetadataJson = JsonSerializer.Serialize(AcademicScholarlyCitation.FromSource(source, AcademicCitationStyle.Apa7)),
        });
        db.GenerationJobs.Add(job);
        await db.SaveChangesAsync();
        var summary = await owner.Client.GetFromJsonAsync<JsonElement>($"/api/academic-export/jobs/{project}/report");
        Assert.Equal("PreliminaryEvidenceBrief", summary.GetProperty("assessment").GetProperty("kind").GetString());
        Assert.Equal("(Sinnaiah et al., 2023)", summary.GetProperty("sources")[0].GetProperty("inTextCitation").GetString());
        foreach (var format in new[] { "docx", "pdf" })
        {
            using var download = await ExportFileAsync(owner, project, "classic-thesis.times.150.classic.center", format);
            Assert.True(download.IsSuccessStatusCode, await download.Content.ReadAsStringAsync());
            var bytes = await download.Content.ReadAsByteArrayAsync();
            var text = format == "pdf" ? PdfText(bytes) : Collapse(await DocxBodyText(download));
            Assert.Contains(Collapse("Preliminary evidence brief"), text);
            Assert.Contains(Collapse($"“{finding}” (Sinnaiah et al., 2023)"), text);
            Assert.Contains(Collapse("Sinnaiah, T., Adam, S., & Mahadi, B. (2023)."), text);
            Assert.Contains(Collapse("https://doi.org/" + doi), text);
            Assert.DoesNotContain(sourceId, text);
            Assert.Contains(Collapse("Evidence cited in this document comes from 1 abstract."), text);
            Assert.DoesNotContain(Collapse("Academic policy normally requires"), text);
            if (format == "docx")
            {
                using var document = WordprocessingDocument.Open(new MemoryStream(bytes), false);
                Assert.Contains(document.MainDocumentPart!.HyperlinkRelationships, link => link.Uri.ToString() == "https://doi.org/" + doi);
                Assert.Contains(document.MainDocumentPart.Document!.Descendants<Run>(), run =>
                    run.RunProperties?.Italic is not null && run.InnerText == "Journal of Work-Applied Management, 15");
            }
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public void Proposal_title_pages_reflect_only_the_saved_evidence_assessment(bool? preliminary, bool coverless)
    {
        const string subtitle = "Research proposal";
        const string status = "The evidence is preliminary.";
        var id = Guid.NewGuid();
        var payload = new Dictionary<string, object>
        {
            ["title"] = "A local access study", ["language"] = "en", ["subtitle"] = subtitle,
            ["deliverable"] = "ResearchProposal", ["sections"] = Array.Empty<object>(),
        };
        if (preliminary.HasValue)
            payload["assessment"] = new { kind = "ResearchProposal", isPreliminary = preliminary.Value,
                reviewedSourceCount = 1, reviewedPdfSourceCount = 0, hasCrossSourceComparison = false };
        var job = new GenerationJob
        {
            Id = id, RequestId = $"academic-project:{id:N}", ResultJson = JsonSerializer.Serialize(payload), CreatedAt = DateTime.UtcNow,
        };
        var report = AcademicSavedReportReader.Read(job, []);
        var spec = AcademicTemplateRegistry.Configurations.First(c => c.ConfigurationId == "classic-thesis.times.150.classic.center").Spec;
        if (coverless) spec = spec with { CoverStyle = "none" };
        using var package = WordprocessingDocument.Open(new MemoryStream(AcademicReportDocxRenderer.Render(spec, report, null)), false);
        var titleParagraphs = package.MainDocumentPart!.Document!.Body!.Elements<Paragraph>().Take(2);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(AcademicReportPdfRenderer.Render(spec, report, null));
        var expected = preliminary == true ? subtitle + " · " + status : subtitle;
        foreach (var titleArea in new[] { string.Concat(titleParagraphs.Select(p => p.InnerText)), pdf.GetPage(1).Text })
        {
            Assert.Contains(Collapse(expected), Collapse(titleArea));
            Assert.Equal(preliminary == true, Collapse(titleArea).Contains(Collapse(status), StringComparison.Ordinal));
        }
        // Adding a note on re-export must never rewrite a student's saved report.
        Assert.Equal(subtitle, report.Subtitle);
        Assert.Equal(JsonSerializer.Serialize(payload), job.ResultJson);
    }

    [Fact]
    public void Apa_collisions_are_distinguished_in_the_actual_documents_and_map_to_the_references()
    {
        var cases = new (string Title, string[] Authors, string Marker, string Reference)[]
        {
            ("Eastern interviews", ["Alex Smith", "Jo Jones", "Bea Brown"], "(A. Smith, Jones, & Brown, 2024)", "Smith, A., Jones, J., & Brown, B. (2024)."),
            ("Western interviews", ["Alex Smith", "Lin Lee", "Geoff Green"], "(A. Smith, Lee, & Green, 2024)", "Smith, A., Lee, L., & Green, G. (2024)."),
            ("First solo study", ["Alex Smith"], "(A. Smith, 2024a)", "Smith, A. (2024a)."),
            ("Second solo study", ["Alex Smith"], "(A. Smith, 2024b)", "Smith, A. (2024b)."),
            ("Independent study", ["Nancy Smith"], "(N. Smith, 2024)", "Smith, N. (2024)."),
        };
        var rows = cases.Select((item, i) =>
        {
            var source = new AcademicSourceRecord
            {
                SourceId = $"S{i}", DedupKey = item.Title, Title = item.Title, Authors = item.Authors,
                PublicationYear = 2024, SourceType = "book", AccessLevel = AcademicAccessLevel.Abstract,
            };
            return new AcademicReportSourceRow(source.SourceId, item.Title, null, null, "2024", "book",
                true, "extracted_text", false, "Abstract reviewed.", AcademicScholarlyCitation.FromSource(source, AcademicCitationStyle.Apa7));
        }).ToArray();
        var blocks = rows.Select(row => new AcademicReportBlockModel("paragraph", row.Title + ".", null, null, [row.CitationId], true)).ToArray();
        var report = new AcademicSavedReport
        {
            JobId = Guid.NewGuid(), Title = "Study comparisons", Language = "en", ExecutiveSummary = "", Conclusion = "",
            GeneratedAtUtc = DateTime.UtcNow, SourceContentHash = "fixture", Sources = rows.Reverse().ToArray(),
            CitedCitationIds = rows.Select(row => row.CitationId).ToArray(), Sections = [new("Evidence", blocks)],
        };
        var spec = AcademicTemplateRegistry.Configurations.First(config => config.ConfigurationId == "classic-thesis.times.150.classic.center").Spec;
        var docx = AcademicReportDocxRenderer.Render(spec, report, null);
        var pdf = AcademicReportPdfRenderer.Render(spec, report, null);
        using var package = WordprocessingDocument.Open(new MemoryStream(docx), false);
        foreach (var text in new[] { Collapse(DocxText(package)), PdfText(pdf) })
            foreach (var item in cases)
            {
                Assert.Contains(Collapse(item.Title + " " + item.Marker + "."), text);
                Assert.Contains(Collapse(item.Reference + " " + item.Title), text);
            }
    }

    [Fact]
    public void Chinese_saved_report_keeps_its_language_and_prints_its_front_matter_in_Word()
    {
        var job = new GenerationJob
        {
            ResultJson = """{"title":"研究计划","language":"zh-CN","sections":[]}""", CreatedAt = DateTime.UtcNow,
        };
        var report = AcademicSavedReportReader.Read(job, []);
        Assert.Equal("zh", report.Language);
        var spec = AcademicTemplateRegistry.Configurations.First(config => config.ConfigurationId == "classic-thesis.times.150.classic.center").Spec;
        using var document = WordprocessingDocument.Open(new MemoryStream(AcademicReportDocxRenderer.Render(spec, report, null)), false);
        var text = DocxText(document);
        Assert.Contains("参考文献", text);
        Assert.Contains("生成式人工智能使用声明", text);
        Assert.Contains("保存日期", text);
        Assert.DoesNotContain("Statement of Generative-AI Use", text);
    }

    [Theory]
    [InlineData(AcademicCitationStyle.Apa7, "en", "(Fernández Montero, 2024, PDF p. 4)")]
    [InlineData(AcademicCitationStyle.Harvard, "en", "(Fernández Montero, 2024, PDF p. 4)")]
    [InlineData(AcademicCitationStyle.Chicago, "en", "(Fernández Montero 2024, PDF p. 4)")]
    [InlineData(AcademicCitationStyle.Mla9, "en", "(Fernández Montero, PDF p. 4)")]
    [InlineData(AcademicCitationStyle.Ieee, "en", "[1, PDF p. 4]")]
    [InlineData(AcademicCitationStyle.Vancouver, "en", "(1, PDF p. 4)")]
    [InlineData(AcademicCitationStyle.Apa7, "ar", "(Fernández Montero, 2024، صفحة 4 من ملف PDF)")]
    [InlineData(AcademicCitationStyle.Apa7, "ku", "(Fernández Montero, 2024، لاپەڕەی 4ی PDF)")]
    [InlineData(AcademicCitationStyle.Apa7, "zh", "(Fernández Montero, 2024，PDF 第 4 页)")]
    public void Locator_identifies_the_physical_pdf_page_independently_of_publication_pagination(AcademicCitationStyle style,
        string language, string expected)
    {
        const string title = "Test article with separate PDF and journal pagination";
        const string passage = "The report describes the review.";
        var source = new AcademicSourceRecord
        {
            SourceId = "S1", DedupKey = "pdf-pagination-fixture", Title = title, SourceType = "journal_article",
            Authors = ["Fernández Montero, A."], PublicationYear = 2024, ContainerTitle = "Test Journal", PageRange = "457–469",
            AccessLevel = AcademicAccessLevel.FullText, ReviewedPdf = new(Guid.NewGuid(), "paper.pdf", 4, passage),
        };
        var row = new AcademicReportSourceRow("S1", title, null, null, "2024", "journal_article", true, "full_text", true,
            AcademicScholarlyCitation.PdfNote(language, 4), AcademicScholarlyCitation.FromSource(source, style));
        var report = new AcademicSavedReport
        {
            JobId = Guid.NewGuid(), Title = "Pagination fixture", Language = language, ExecutiveSummary = "", Conclusion = "",
            GeneratedAtUtc = DateTime.UtcNow, SourceContentHash = "fixture", Sources = [row], CitedCitationIds = ["S1"],
            Sections = [new("Review", [new("paragraph", passage, null, null, ["S1"])])],
        };
        var layout = new AcademicReportCitations(report);
        Assert.Equal(expected, layout.Markers(["S1"]));
        Assert.Contains("457–469", layout.BibliographyLine(row));
        if (style != AcademicCitationStyle.Apa7 || language != "en") return;
        var spec = AcademicTemplateRegistry.Configurations.First(c => c.ConfigurationId == "classic-thesis.times.150.classic.center").Spec;
        using var docx = WordprocessingDocument.Open(new MemoryStream(AcademicReportDocxRenderer.Render(spec, report, null)), false);
        foreach (var artifact in new[] { Collapse(DocxText(docx)), PdfText(AcademicReportPdfRenderer.Render(spec, report, null)) })
        {
            Assert.Contains(Collapse(passage + " " + expected), artifact);
            Assert.Contains(Collapse("457–469"), artifact);
            Assert.DoesNotContain(Collapse("p. 460"), artifact);
        }
    }

    [Fact]
    public async Task Retained_private_pdf_passage_reopens_and_exports_after_original_file_cleanup()
    {
        var owner = await RegisterAsync("PDF report owner");
        var jobId = Guid.NewGuid();
        var fileId = Guid.NewGuid();
        var userId = Guid.Parse(owner.UserId);
        const string title = "Market access interviews";
        const string quote = "Teams discussed registration before launch.";
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.StoredFiles.Add(new StoredFile
        {
            Id = fileId, WorkspaceId = owner.WorkspaceId, UserId = userId, OriginalFileName = "interviews.pdf",
            StorageKey = fileId.ToString("N"), Status = StoredFileStatus.Ready, CreatedAt = DateTime.UtcNow,
        });
        db.GenerationJobs.Add(new GenerationJob
        {
            Id = jobId, WorkspaceId = owner.WorkspaceId, CreatedByUserId = userId, JobType = "research.generate",
            Status = GenerationJobStatus.Succeeded, RequestId = $"academic-project:{jobId:N}",
            Title = title, CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
            ResultJson = JsonSerializer.Serialize(new { title, language = "en", sections = new[] {
                new { heading = "Findings", blocks = new[] {
                    new { type = "paragraph", text = quote, citationIds = new[] { "S1" } } } } } }),
        });
        db.ResearchSources.Add(new ResearchSource
        {
            Id = Guid.NewGuid(), WorkspaceId = owner.WorkspaceId, GenerationJobId = jobId,
            StoredFileId = fileId, CitationId = "S1", SourceType = "report", Rank = 1, Title = title,
            IsSelected = true, RetrievedAt = DateTime.UtcNow, ExtractedText = quote,
            MetadataJson = JsonSerializer.Serialize(new AcademicScholarlyCitation(title, title, null, null, null) { ReviewedPdfPage = 2 }),
        });
        await db.SaveChangesAsync();
        var reportUrl = $"/api/academic-export/jobs/{jobId}/report";
        var original = await owner.Client.GetFromJsonAsync<JsonElement>(reportUrl);
        await db.StoredFiles.Where(f => f.Id == fileId).ExecuteDeleteAsync();
        Assert.Null(await db.ResearchSources.Where(s => s.GenerationJobId == jobId).Select(s => s.StoredFileId).SingleAsync());
        var reopened = await owner.Client.GetFromJsonAsync<JsonElement>(reportUrl);
        Assert.Equal(1, reopened.GetProperty("fullTextSourceCount").GetInt32());
        Assert.Equal(original.GetProperty("sourceContentHash").GetString(), reopened.GetProperty("sourceContentHash").GetString());
        foreach (var format in new[] { "docx", "pdf" })
        {
            using var download = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", format);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            var text = format == "pdf" ? PdfText(await download.Content.ReadAsByteArrayAsync()) : Collapse(await DocxBodyText(download));
            Assert.Contains(Collapse(quote + " [S1]"), text, StringComparison.Ordinal);
            Assert.Contains(Collapse("Selected passage verified in the uploaded PDF, p. 2."), text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Publisher_byline_preserves_compound_surnames_and_legacy_unstructured_names_stay_intact()
    {
        Taslim.Api.AcademicSources.AcademicByline[] deposited =
        [
            new("María Cristina Fernández Montero", "Fernández Montero", "María Cristina"),
            new("Hannie de Munnik", "de Munnik", "Hannie"),
            new("Agnieszka Sondej", "Sondej", "Agnieszka"),
            new("Ana Pérez Domínguez", "Pérez Domínguez", "Ana"),
        ];
        var work = new AcademicSourceRecord
        {
            SourceId = "S1", Title = "Pricing and reimbursement of orphan medicinal products", SourceType = "journal_article",
            DedupKey = "doi:10.1007/s40290-026-00632-y", PublicationYear = 2026, AccessLevel = AcademicAccessLevel.Abstract,
            Authors = deposited.Select(name => name.Display).ToArray(), AuthorByline = deposited,
        };
        var cited = AcademicScholarlyCitation.FromSource(work, AcademicCitationStyle.Apa7);
        Assert.Equal("Fernández Montero et al.", cited.InTextAuthor);
        Assert.Equal("M. C.", cited.LeadInitials);
        Assert.False(cited.NeedsAuthorReview);
        Assert.StartsWith("Fernández Montero, M. C., de Munnik, H., Sondej, A., & Pérez Domínguez, A. (2026).", cited.ReferenceText);
        var legacy = AcademicScholarlyCitation.FromSource(work with { AuthorByline = null }, AcademicCitationStyle.Apa7);
        Assert.Equal("María Cristina Fernández Montero et al.", legacy.InTextAuthor);
        Assert.True(legacy.NeedsAuthorReview);
        Assert.Contains("Ana Pérez Domínguez", legacy.ReferenceText);
        Assert.DoesNotContain("Domínguez, A. P.", legacy.ReferenceText);

        var other = work with { PageRange = "54-54", Authors = ["Talita da Silva Ferreira", "Giovanni M. Pauletti", "Luis Vázquez-Suárez"],
            AuthorByline = [new("Talita da Silva Ferreira", "Ferreira", "Talita da Silva"), new("Giovanni M. Pauletti", "Pauletti", "Giovanni M."),
                new("Luis Vázquez-Suárez", "Vázquez-Suárez", "Luis")] };
        var citation = AcademicScholarlyCitation.FromSource(other, AcademicCitationStyle.Apa7);
        Assert.StartsWith("Ferreira, T. d. S., Pauletti, G. M., & Vázquez-Suárez, L.", citation.ReferenceText);
        Assert.EndsWith("54.", citation.ReferenceText);
        Assert.DoesNotContain("54-54", citation.ReferenceText);
    }

    [Theory]
    [InlineData(AcademicCitationStyle.Apa7, "Reader, A. (2024).", "Library Research, 5(2), 20–31.")]
    [InlineData(AcademicCitationStyle.Harvard, "Reader, A. (2024)", "Library Research, 5(2), 20–31.")]
    [InlineData(AcademicCitationStyle.Chicago, "Amy Reader.", "Library Research, 5(2), 20–31, 2024.")]
    [InlineData(AcademicCitationStyle.Ieee, "A. Reader,", "Library Research, vol. 5, no. 2, pp. 20–31, 2024.")]
    [InlineData(AcademicCitationStyle.Mla9, "Amy Reader.", "Library Research, vol. 5, no. 2, 2024, pp. 20–31.")]
    [InlineData(AcademicCitationStyle.Vancouver, "Reader A.", "Library Research. 2024;5(2):20–31.")]
    public void Bibliography_uses_selected_style_and_only_catalogued_publication_details(
        AcademicCitationStyle style, string expectedAuthors, string expectedPublication)
    {
        var source = new AcademicSourceRecord
        {
            SourceId = "SB", DedupKey = "sample", Title = "Library hours", Authors = ["Amy Reader"], SourceType = "journal_article",
            ContainerTitle = "Library Research", Volume = "5", Issue = "2", PageRange = "20–31", PublicationYear = 2024,
            AccessLevel = AcademicAccessLevel.Abstract,
        };
        var citation = AcademicScholarlyCitation.FromSource(source, style);
        Assert.Contains(expectedAuthors, citation.ReferenceText);
        Assert.Contains(expectedPublication, citation.ReferenceText);
        Assert.Null(citation.Doi);
        Assert.Null(citation.Isbn);
    }

    [Fact]
    public async Task Missing_bibliography_row_for_one_of_multiple_body_citations_refuses_both_formats()
    {
        var owner = await RegisterAsync("Unresolved citation owner");
        var id = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId),
            overrideResultJson: ResultJson().Replace("\"S2\"", "\"S99\"", StringComparison.Ordinal));
        foreach (var format in new[] { "docx", "pdf" })
        {
            using var download = await ExportFileAsync(owner, id, "classic-thesis.times.150.classic.center", format);
            Assert.Equal(HttpStatusCode.Conflict, download.StatusCode);
            Assert.Contains("ACADEMIC_BIBLIOGRAPHY_INTEGRITY", await download.Content.ReadAsStringAsync());
        }
    }

    private static string ResultJson(string language = "en") => JsonSerializer.Serialize(new
    {
        researchType = "research",
        title = "Sleep Consolidation in Undergraduate Cohorts",
        subtitle = (string?)null,
        language,
        executiveSummary = "Across eleven cohorts, schedule variance tracked recall scores tightly [S1].",
        keyFindings = new object[]
        {
            new { type = "bullets", items = new[] { "Variance predicted recall (r = -0.42)." }, citationIds = new[] { "S1" } },
        },
        sections = new object[]
        {
            new
            {
                heading = "Method",
                blocks = new object[]
                {
                    new { type = "paragraph", text = "Participants were sampled from intact course rosters.", citationIds = new[] { "S2" } },
                    new { type = "paragraph", text = "Recall was scored blind to schedule type.", citationIds = new string[] { } },
                },
            },
            new
            {
                heading = "Results",
                blocks = new object[]
                {
                    new { type = "table", text = (string?)null, rows = new object[] { new { cells = new[] { "Cohort", "Recall" } }, new { cells = new[] { "A", "71%" } } }, citationIds = new[] { "S1", "S3" } },
                },
            },
        },
        conclusion = "Schedule design deserves the same scrutiny as content design.",
        sourceCount = 3,
        sources = Array.Empty<object>(),
    });

    private Guid SeedCompletedResearchJob(Guid workspaceId, Guid createdByUserId, string language = "en", string? overrideResultJson = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var jobId = Guid.NewGuid();
        var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        db.GenerationJobs.Add(new GenerationJob
        {
            Id = jobId,
            WorkspaceId = workspaceId,
            CreatedByUserId = createdByUserId,
            JobType = "research.generate",
            Status = GenerationJobStatus.Succeeded,
            Title = "Sleep Consolidation in Undergraduate Cohorts",
            InputJson = "{}",
            ResultJson = overrideResultJson ?? ResultJson(language),
            CreatedAt = now,
            CompletedAt = now,
        });
        db.ResearchSources.AddRange(
            // S1: a web row whose Snippet is the search surface's synthesized answer text, not a
            // fetched article — honest labelling (finding #3) treats it as summary-only.
            new ResearchSource
            {
                Id = Guid.NewGuid(), WorkspaceId = workspaceId, GenerationJobId = jobId,
                CitationId = "S1", SourceType = "web", Rank = 1, RetrievedAt = now, IsSelected = true,
                Title = "Schedule variance and recall", Domain = "journals.example", Publisher = "Example Press",
                Url = "https://journals.example/schedule-recall", CanonicalUrl = "https://journals.example/schedule-recall",
                PublishedAt = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                Snippet = "Cohort-level variance predicted nightly recall.",
            },
            // S2: catalogue book record — metadata only, never read here.
            new ResearchSource
            {
                Id = Guid.NewGuid(), WorkspaceId = workspaceId, GenerationJobId = jobId,
                CitationId = "S2", SourceType = "web", Rank = 2, RetrievedAt = now, IsSelected = true,
                Title = "Memory and the Academic Calendar", Domain = "catalog.example", Publisher = "University Catalogue",
                Url = "https://catalog.example/memory-calendar",
                PublishedAt = new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Snippet = null, ExtractedText = null,
            },
            // S3: an uploaded workspace file whose text was extracted.
            new ResearchSource
            {
                Id = Guid.NewGuid(), WorkspaceId = workspaceId, GenerationJobId = jobId,
                CitationId = "S3", SourceType = "uploaded", Rank = 3, RetrievedAt = now, IsSelected = true,
                Title = "Course roster notes", Domain = "uploaded file",
                Snippet = "Roster notes excerpt.",
            });
        db.SaveChanges();
        return jobId;
    }

    private static string FirstConfigurationWith(Func<AcademicDesignSpec, bool> predicate) =>
        AcademicTemplateRegistry.Configurations.First(configuration => predicate(configuration.Spec)).ConfigurationId;

    // ── authz / tenant isolation ────────────────────────────────────────────────────────

    [Fact]
    public async Task Anonymous_requests_are_rejected_on_both_routes()
    {
        using var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        var summary = await client.GetAsync($"/api/academic-export/jobs/{jobId}/report");
        Assert.Equal(HttpStatusCode.Unauthorized, summary.StatusCode);
        var export = await client.PostAsJsonAsync($"/api/academic-export/jobs/{jobId}/export",
            new { configurationId = "classic-thesis.times.150.classic.center", format = "docx" });
        Assert.False(export.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Cross_tenant_saved_report_is_indistinguishable_from_missing()
    {
        var owner = await RegisterAsync("Export Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        var intruder = await RegisterAsync("Export Intruder");

        var summary = await intruder.Client.GetAsync($"/api/academic-export/jobs/{jobId}/report");
        Assert.Equal(HttpStatusCode.NotFound, summary.StatusCode);
        var summaryBody = await summary.Content.ReadAsStringAsync();
        Assert.Contains("ACADEMIC_EXPORT_NOT_FOUND", summaryBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Sleep Consolidation", summaryBody, StringComparison.Ordinal);

        var csrf = await intruder.Client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/academic-export/jobs/{jobId}/export")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { configurationId = "classic-thesis.times.150.classic.center", format = "docx" }),
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        var export = await intruder.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, export.StatusCode);
        Assert.DoesNotContain("Sleep Consolidation", await export.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_and_non_research_jobs_are_not_exportable()
    {
        var owner = await RegisterAsync("Export Gate Owner");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = Guid.NewGuid(), WorkspaceId = owner.WorkspaceId, CreatedByUserId = Guid.Parse(owner.UserId),
                JobType = "research.generate", Status = GenerationJobStatus.Failed,
                InputJson = "{}", CreatedAt = DateTime.UtcNow,
            });
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = Guid.NewGuid(), WorkspaceId = owner.WorkspaceId, CreatedByUserId = Guid.Parse(owner.UserId),
                JobType = "document.generate", Status = GenerationJobStatus.Succeeded,
                InputJson = "{}", ResultJson = ResultJson(), CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }
        using var scope2 = _factory.Services.CreateScope();
        var reader = scope2.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var failedId = reader.GenerationJobs.First(job => job.WorkspaceId == owner.WorkspaceId && job.Status == GenerationJobStatus.Failed).Id;
        var documentId = reader.GenerationJobs.First(job => job.WorkspaceId == owner.WorkspaceId && job.JobType == "document.generate").Id;
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.GetAsync($"/api/academic-export/jobs/{failedId}/report")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.GetAsync($"/api/academic-export/jobs/{documentId}/report")).StatusCode);
    }

    // ── summary surface ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Summary_honestly_separates_accessed_and_metadata_only_sources_and_leaks_nothing()
    {
        var owner = await RegisterAsync("Export Summary Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));

        var response = await owner.Client.GetAsync($"/api/academic-export/jobs/{jobId}/report");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var summary = JsonDocument.Parse(raw).RootElement;
        Assert.Equal("Sleep Consolidation in Undergraduate Cohorts", summary.GetProperty("title").GetString());
        Assert.Equal(3, summary.GetProperty("sourceCount").GetInt32());
        // Honest access model (finding #3): the web row S1 only carries the search surface's own
        // synthesized snippet — persisted by ResearchProviders from the generated answer, never a
        // fetched article — so it must NOT count as accessed. Only the uploaded workspace file does.
        Assert.Equal(1, summary.GetProperty("accessedSourceCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("metadataOnlySourceCount").GetInt32());
        var notAccessed = summary.GetProperty("sources").EnumerateArray()
            .Where(source => !source.GetProperty("contentAccessed").GetBoolean()).ToList();
        var catalogue = notAccessed.Single(source => source.GetProperty("citationId").GetString() == "S2");
        Assert.Contains("Catalogue record only", catalogue.GetProperty("accessNote").GetString(), StringComparison.OrdinalIgnoreCase);
        var summaryOnly = notAccessed.Single(source => source.GetProperty("citationId").GetString() == "S1");
        Assert.Contains("Search-result summary only", summaryOnly.GetProperty("accessNote").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not accessed", summaryOnly.GetProperty("accessNote").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("S3", summary.GetProperty("sources").EnumerateArray()
            .Single(source => source.GetProperty("contentAccessed").GetBoolean()).GetProperty("citationId").GetString());

        // Privacy guard over the whole body: no backend identity tokens on the academic surface.
        Assert.Empty(AcademicCatalogPrivacyGuard.FindLeaks(raw));
    }

    // ── DOCX export: content, citations, integrity, geometry ────────────────────────────

    [Fact]
    public async Task Docx_export_preserves_content_citations_integrity_and_template_geometry()
    {
        var owner = await RegisterAsync("Export Docx Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        var configurationId = "classic-thesis.times.150.classic.center";
        var spec = AcademicTemplateRegistry.GetConfiguration(configurationId)!.Spec;

        var (response, jobsBefore, usageBefore) = await ExportAsync(owner, jobId, configurationId, "docx");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("application/vnd.openxmlformats", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("template-reformat", response.Headers.GetValues(AcademicExportController.ModeHeader).Single());
        Assert.Equal("FIRST_ACADEMIC_EXPORT", response.Headers.GetValues(AcademicExportController.ReasonHeader).Single());

        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var package = WordprocessingDocument.Open(new MemoryStream(bytes), false);
        var body = package.MainDocumentPart!.Document!.Body!;
        var bodyText = string.Join('\n', body.Descendants<Text>().Select(text => text.Text));

        // The saved payload survives the reformat verbatim.
        Assert.Contains("Sleep Consolidation in Undergraduate Cohorts", bodyText, StringComparison.Ordinal);
        Assert.Contains("Schedule design deserves the same scrutiny", bodyText, StringComparison.Ordinal);
        Assert.Contains("Participants were sampled from intact course rosters. [S2]", bodyText, StringComparison.Ordinal);
        Assert.Contains("Recall was scored blind to schedule type.", bodyText, StringComparison.Ordinal);
        Assert.Contains("71%", bodyText, StringComparison.Ordinal);

        // Bibliography: every persisted source, with the honest access status for S2.
        Assert.Contains("[S1] Schedule variance and recall", bodyText, StringComparison.Ordinal);
        Assert.Contains("[S3] Course roster notes", bodyText, StringComparison.Ordinal);
        Assert.Contains("Catalogue record only — the full text was not accessed in this workspace.", bodyText, StringComparison.Ordinal);
        Assert.Contains("[S2] Memory and the Academic Calendar", bodyText, StringComparison.Ordinal);
        // No synthetic gallery material may ever enter a real export.
        Assert.DoesNotContain("SYNTHETIC LAYOUT PREVIEW", bodyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("format sample", bodyText, StringComparison.OrdinalIgnoreCase);

        // Integrity disclosure is present whenever the design carries the slot, even unfilled.
        if (spec.IncludesAiUseDisclosureSlot)
            Assert.Contains("Statement of Generative-AI Use", bodyText, StringComparison.Ordinal);

        // Geometry matches the chosen design (real file validation, not a byte sniff).
        var sections = body.Descendants<SectionProperties>().ToList();
        Assert.True(sections.Count >= 2, "front-matter and body numbering sections must both exist");
        var margin = sections[0].Elements<PageMargin>().Single();
        Assert.Equal((uint)Math.Round(spec.MarginLeftPt * 20), margin.Left!.Value!);
        // An ltr design must not smuggle bidi geometry into the file.
        Assert.Empty(body.Descendants<BiDi>());
    }

    [Fact]
    public async Task Docx_export_with_student_disclosure_text_shows_the_students_own_statement()
    {
        var owner = await RegisterAsync("Export Disclosure Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        var configurationId = FirstConfigurationWith(spec => spec.IncludesAiUseDisclosureSlot && !spec.IsRtl);

        var response = await ExportFileAsync(owner, jobId, configurationId, "docx",
            aiDisclosure: "We used a research assistant for literature search only, per programme policy.");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var package = WordprocessingDocument.Open(new MemoryStream(bytes), false);
        var bodyText = string.Join('\n', package.MainDocumentPart!.Document!.Body!.Descendants<Text>().Select(text => text.Text));
        Assert.Contains("literature search only", bodyText, StringComparison.Ordinal);
    }

    // ── PDF export ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Pdf_export_opens_with_real_pages_and_title()
    {
        var owner = await RegisterAsync("Export Pdf Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        var response = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "pdf");
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal((byte)'%', bytes[0]);
        Assert.Equal((byte)'P', bytes[1]);
        using var document = UglyToad.PdfPig.PdfDocument.Open(bytes);
        Assert.True(document.NumberOfPages >= 3, "cover, front matter and body pages must all exist");
        var anyText = new string(string.Concat(Enumerable.Range(1, document.NumberOfPages)
            .Select(number => document.GetPage(number).Text)).Where(character => !char.IsWhiteSpace(character)).ToArray());
        Assert.Contains("SleepConsolidation", anyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Direction_mismatch_between_report_and_template_is_refused_honestly()
    {
        var owner = await RegisterAsync("Export Direction Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId)); // en report
        var rtlConfig = FirstConfigurationWith(spec => spec.IsRtl);
        var response = await ExportFileAsync(owner, jobId, rtlConfig, "docx");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("ACADEMIC_EXPORT_DIRECTION_MISMATCH", body, StringComparison.Ordinal);
        Assert.Contains("Pick a matching template", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Kurdish_report_renders_through_kurdish_template_with_localised_integrity_strings()
    {
        var owner = await RegisterAsync("Export Kurdish Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId), language: "ckb");
        var response = await ExportFileAsync(owner, jobId, "kurdish-thesis-ckb.naskh.latin.150", "docx");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var package = WordprocessingDocument.Open(new MemoryStream(bytes), false);
        var body = package.MainDocumentPart!.Document!.Body!;
        var bodyText = string.Join('\n', body.Descendants<Text>().Select(text => text.Text));
        Assert.Contains("سەرچاوەکان", bodyText, StringComparison.Ordinal); // localised references heading
        // RTL document geometry is real OOXML bidi, not CSS dressing.
        Assert.NotEmpty(body.Descendants<BiDi>());
    }

    // ── credit safety: the headline guarantee ───────────────────────────────────────────

    [Fact]
    public async Task Exports_never_create_jobs_never_bill_and_repeat_free_under_every_mode()
    {
        var owner = await RegisterAsync("Export Credit Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));

        int JobsBefore()
        {
            using var scope = _factory.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<TaslimDbContext>().GenerationJobs.Count(job => job.WorkspaceId == owner.WorkspaceId);
        }
        int UsageBefore()
        {
            using var scope = _factory.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<TaslimDbContext>().UsageTransactions.Count(transaction => transaction.GenerationJobId == jobId);
        }
        int AttemptsBefore()
        {
            using var scope = _factory.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<TaslimDbContext>().GenerationProviderAttempts.Count(attempt => attempt.GenerationJobId == jobId);
        }

        Assert.Equal(1, JobsBefore());
        Assert.Equal(0, UsageBefore());
        Assert.Equal(0, AttemptsBefore());

        // 1) first export under template A
        var first = await ExportAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx");
        Assert.True(first.Response.StatusCode == HttpStatusCode.OK, await first.Response.Content.ReadAsStringAsync());
        var snapshotA = Uri.UnescapeDataString(first.Response.Headers.GetValues(AcademicExportController.SnapshotHeader).Single());

        // 2) re-export with the SAME settings: policy says re-export-same-settings, still free.
        var repeat = await ExportAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx", previousSnapshot: snapshotA);
        Assert.Equal(HttpStatusCode.OK, repeat.Response.StatusCode);
        Assert.Equal("re-export-same-settings", repeat.Response.Headers.GetValues(AcademicExportController.ModeHeader).Single());

        // 3) different template: policy says template-reformat, still free.
        var other = FirstConfigurationWith(spec => !spec.IsRtl && spec.ConfigurationId != "classic-thesis.times.150.classic.center");
        var reformat = await ExportFileAsync(owner, jobId, other, "docx");
        Assert.Equal(HttpStatusCode.OK, reformat.StatusCode);

        // 4) PDF round too.
        var pdf = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "pdf");
        Assert.True(pdf.StatusCode == HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync());

        // Nothing above created work that could bill: same single saved job, zero usage rows,
        // zero provider attempts — after four successful exports.
        Assert.Equal(1, JobsBefore());
        Assert.Equal(0, UsageBefore());
        Assert.Equal(0, AttemptsBefore());
    }

    [Fact]
    public async Task Tampered_previous_snapshot_degrades_to_first_export_not_to_a_claimed_history()
    {
        var owner = await RegisterAsync("Export Tamper Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        var foreign = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId)); // other artifact id
        var real = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx");
        Assert.Equal(HttpStatusCode.OK, real.StatusCode);

        // A snapshot from the *other* job must not authenticate a "same settings" history here.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.NotEqual(jobId, foreign);

        var csrf = await owner.Client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/academic-export/jobs/{jobId}/export")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                configurationId = "classic-thesis.times.150.classic.center",
                format = "docx",
                previousSnapshotJson = JsonSerializer.Serialize(new
                {
                    snapshotSchemaVersion = 99, // wrong version: must be ignored, never trusted
                    templateId = "taslim.academic.classic-thesis.v1",
                    configurationId = "classic-thesis.times.150.classic.center",
                    researchArtifactId = AcademicExportAuthorizer.ArtifactId(foreign),
                    sourceContentHash = new string('0', 64),
                }),
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        var response = await owner.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("FIRST_ACADEMIC_EXPORT", response.Headers.GetValues(AcademicExportController.ReasonHeader).Single());
    }

    // ── input validation ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Unknown_template_bad_format_and_bad_override_are_cleanly_refused()
    {
        var owner = await RegisterAsync("Export Validation Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));

        var unknown = await ExportFileAsync(owner, jobId, "no-such-config", "docx");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("ACADEMIC_TEMPLATE_NOT_FOUND", await unknown.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var badFormat = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "exe");
        Assert.Equal(HttpStatusCode.BadRequest, badFormat.StatusCode);
        Assert.Contains("ACADEMIC_EXPORT_REQUEST_INVALID", await badFormat.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var badOverride = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx",
            overrides: new Dictionary<string, string> { ["notAnOverrideKey"] = "yes" });
        Assert.Equal(HttpStatusCode.BadRequest, badOverride.StatusCode);
        Assert.Contains("ACADEMIC_EXPORT_OVERRIDE_REJECTED", await badOverride.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bibliography_without_verifiable_identifier_is_refused_before_rendering()
    {
        var owner = await RegisterAsync("Export Integrity Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var source = db.ResearchSources.Single(item => item.GenerationJobId == jobId && item.CitationId == "S1");
            source.Url = null;
            source.CanonicalUrl = null;
            source.Snippet = null; // metadata-only *and* no verifiable identifier
            db.SaveChanges();
        }

        var response = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("ACADEMIC_BIBLIOGRAPHY_INTEGRITY", body, StringComparison.Ordinal);
        // Refusal wording must not leak the promise of paid work: no new job was created.
        using var scope2 = _factory.Services.CreateScope();
        Assert.Equal(1, scope2.ServiceProvider.GetRequiredService<TaslimDbContext>().GenerationJobs.Count(job => job.WorkspaceId == owner.WorkspaceId));
    }

    // ── bounded render concurrency (combined-tree gap) ──────────────────────────────────
    // The export POST is the only synchronous render route in the academic lane. With no endpoint
    // policy it fell through the global concurrency limiter's switch to "no limiter", so one student
    // could queue an unbounded number of full DOCX/PDF builds plus their re-open validation. The fix
    // binds the established expensive-render policy that already covers the other render and mutation
    // surfaces; these three tests pin the wiring, the bound itself, and that a capped burst is both
    // honest and still bill-free.

    [Fact]
    public void Export_post_action_carries_the_established_expensive_render_policy()
    {
        var action = typeof(AcademicExportController).GetMethod(
            nameof(AcademicExportController.Export),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);

        Assert.NotNull(action);
        Assert.NotEmpty(action!.GetCustomAttributes<HttpPostAttribute>(inherit: true));
        // The bound belongs on the mutating, CSRF-protected render route.
        Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(inherit: true));
        var policy = Assert.Single(action.GetCustomAttributes<EnableRateLimitingAttribute>(inherit: true));
        Assert.Equal(RateLimiting.ExpensiveAi, policy.PolicyName);
    }

    [Fact]
    public async Task Export_policy_bounds_simultaneous_renders_per_student()
    {
        // The controller's own attribute, replayed through the production limiter table: a policy
        // missing from that switch resolves to "no limiter", so this would never reject.
        var attribute = typeof(AcademicExportController)
            .GetMethod(nameof(AcademicExportController.Export),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)!
            .GetCustomAttribute<EnableRateLimitingAttribute>()!;

        var options = new RateLimiterOptions();
        RateLimiting.Configure(options);
        var student = Guid.NewGuid();
        var anotherStudent = Guid.NewGuid();

        using var first = await options.GlobalLimiter!.AcquireAsync(RenderContext(attribute, student));
        using var second = await options.GlobalLimiter!.AcquireAsync(RenderContext(attribute, student));
        using var third = await options.GlobalLimiter!.AcquireAsync(RenderContext(attribute, student));
        using var neighbour = await options.GlobalLimiter!.AcquireAsync(RenderContext(attribute, anotherStudent));

        Assert.True(first.IsAcquired);
        Assert.True(second.IsAcquired);
        Assert.False(third.IsAcquired, "a third simultaneous render from one student must be refused, not queued");
        Assert.True(neighbour.IsAcquired, "the render cap is per student, never a global stall");
    }

    [Fact]
    public async Task Export_route_is_governed_by_the_policy_and_refuses_without_rendering_or_billing()
    {
        var owner = await RegisterAsync("Export Window Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));

        // Twelve exports from one student in a row crosses the established window (10/minute),
        // which only happens if the route really is governed: an ungoverned route returns 200 twelve
        // times. Requests stay sequential because the shared in-memory SQLite connection of the test
        // harness is not safe under concurrent use; the in-flight half of the same policy is pinned by
        // Export_policy_bounds_simultaneous_renders_per_student.
        var outcomes = new List<(HttpStatusCode Status, string Body, string? RetryAfter, string? Mode)>();
        for (var index = 0; index < 12; index++)
        {
            var response = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx");
            outcomes.Add((
                response.StatusCode,
                await response.Content.ReadAsStringAsync(),
                response.Headers.TryGetValues("Retry-After", out var retry) ? string.Join(",", retry) : null,
                response.Headers.TryGetValues(AcademicExportController.ModeHeader, out var mode) ? string.Join(",", mode) : null));
        }

        Assert.All(outcomes, outcome => Assert.True(
            outcome.Status is HttpStatusCode.OK or HttpStatusCode.TooManyRequests,
            $"unexpected {(int)outcome.Status} {outcome.Status}: {outcome.Body[..Math.Min(outcome.Body.Length, 240)]}"));
        Assert.Equal(10, outcomes.Count(outcome => outcome.Status == HttpStatusCode.OK));
        Assert.Equal(2, outcomes.Count(outcome => outcome.Status == HttpStatusCode.TooManyRequests));

        foreach (var rejected in outcomes.Where(outcome => outcome.Status == HttpStatusCode.TooManyRequests))
        {
            // Refused before any rendering: the documented safe envelope, no export-mode header, and
            // no file bytes in the body.
            Assert.Contains("RATE_LIMITED", rejected.Body, StringComparison.Ordinal);
            Assert.Equal("60", rejected.RetryAfter);
            Assert.Null(rejected.Mode);
            Assert.StartsWith("{", rejected.Body, StringComparison.Ordinal);
        }

        // And the bounded surface still created nothing billable across the whole sweep.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, db.GenerationJobs.Count(job => job.WorkspaceId == owner.WorkspaceId));
        Assert.Equal(0, db.UsageTransactions.Count(transaction => transaction.GenerationJobId == jobId));
        Assert.Equal(0, db.GenerationProviderAttempts.Count(attempt => attempt.GenerationJobId == jobId));
    }

    private static string Collapse(string value) => new(value.Where(character => !char.IsWhiteSpace(character)).ToArray());

    private static string PdfText(byte[] bytes)
    {
        using var document = UglyToad.PdfPig.PdfDocument.Open(bytes);
        return Collapse(string.Concat(Enumerable.Range(1, document.NumberOfPages).Select(number => document.GetPage(number).Text)));
    }

    private static async Task<string> DocxBodyText(HttpResponseMessage response)
        => DocxText(WordprocessingDocument.Open(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), false));

    private static string DocxText(WordprocessingDocument package)
        => string.Join('\n', package.MainDocumentPart!.Document!.Body!.Descendants<Text>().Select(text => text.Text));

    private static string TableCitationJson() => JsonSerializer.Serialize(new
    {
        researchType = "research",
        title = "Table Citation Fidelity",
        language = "en",
        executiveSummary = "Tables must cite as honestly as paragraphs.",
        keyFindings = new object[] { },
        sections = new object[]
        {
            new
            {
                heading = "Evidence",
                blocks = new object[]
                {
                    new { type = "paragraph", text = "Interviews were transcribed verbatim.", citationIds = new[] { "S2" } },
                    new { type = "table", text = "Evidence table A.", rows = new object[] { new { cells = new[] { "Group", "Score" } }, new { cells = new[] { "B", "74%" } } }, citationIds = new[] { "S1" } },
                    new { type = "table", text = (string?)null, rows = new object[] { new { cells = new[] { "Cohort", "Recall" } }, new { cells = new[] { "C", "68%" } } }, citationIds = new[] { "S3" } },
                },
            },
        },
        conclusion = "Paragraph and table citations are one contract.",
        sourceCount = 3,
        sources = Array.Empty<object>(),
    });

    private static string TableOnlyJson() => JsonSerializer.Serialize(new
    {
        researchType = "research",
        title = "Table Only Fidelity",
        language = "en",
        executiveSummary = "",
        keyFindings = new object[] { },
        sections = new object[]
        {
            new
            {
                heading = "Only Table",
                blocks = new object[]
                {
                    new { type = "table", text = (string?)null, rows = new object[] { new { cells = new[] { "Cohort", "Recall" } }, new { cells = new[] { "D", "68%" } } }, citationIds = new[] { "S2", "S3" } },
                },
            },
        },
        conclusion = "",
        sourceCount = 3,
        sources = Array.Empty<object>(),
    });

    private static HttpContext RenderContext(EnableRateLimitingAttribute attribute, Guid userId)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId.ToString("N"))],
                "test")),
        };
        context.SetEndpoint(new Endpoint(
            requestDelegate: null,
            new EndpointMetadataCollection(attribute),
            displayName: "academic-export"));
        return context;
    }

    // ── review findings on a707938: citations, disclosure, provenance, shapes ───────────

    [Fact]
    public async Task Table_block_citations_survive_in_docx_and_pdf_in_table_context()
    {
        // Finding #1: at a707938 both renderers emitted table rows while dropping the table block's
        // own text and citation ids, and the validators' weak checks (any citation / title only)
        // let the loss pass. Mixed paragraph + captioned table + bare table, all with distinct ids.
        var owner = await RegisterAsync("Table Citation Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId), overrideResultJson: TableCitationJson());
        var configurationId = "classic-thesis.times.150.classic.center";

        var docx = await ExportFileAsync(owner, jobId, configurationId, "docx");
        Assert.True(docx.StatusCode == HttpStatusCode.OK, await docx.Content.ReadAsStringAsync());
        using (var package = WordprocessingDocument.Open(new MemoryStream(await docx.Content.ReadAsByteArrayAsync()), false))
        {
            var body = package.MainDocumentPart!.Document!.Body!;
            var tables = body.Elements<Table>().ToList();
            Assert.Equal(2, tables.Count);
            // Captioned table: the caption paragraph directly above carries the block text + ids.
            var captionAbove = string.Concat((tables[0].PreviousSibling() as Paragraph)?.Descendants<Text>().Select(t => t.Text) ?? Enumerable.Empty<string>());
            Assert.Contains("Evidence table A. [S1]", captionAbove, StringComparison.Ordinal);
            // Bare table: a citation line directly below carries the ids in table context.
            var trailingBelow = string.Concat((tables[1].NextSibling() as Paragraph)?.Descendants<Text>().Select(t => t.Text) ?? Enumerable.Empty<string>()).Trim();
            Assert.Equal("[S3]", trailingBelow);
            // Row content survives, and the paragraph citation from the same section is still there.
            var tableText = string.Concat(tables.SelectMany(t => t.Descendants<Text>().Select(x => x.Text)));
            Assert.Contains("74%", tableText, StringComparison.Ordinal);
            Assert.Contains("Interviews were transcribed verbatim. [S2]", DocxText(package), StringComparison.Ordinal);
        }

        var pdf = await ExportFileAsync(owner, jobId, configurationId, "pdf");
        Assert.True(pdf.StatusCode == HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync());
        var pdfText = PdfText(await pdf.Content.ReadAsByteArrayAsync());
        Assert.Contains(Collapse("Evidence table A. [S1]"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("[S3]"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("[S2]"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("74%"), pdfText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Table_only_report_still_ships_every_citation_in_both_formats()
    {
        // Same finding, extreme shape: the only cited block in the whole report is a bare table.
        var owner = await RegisterAsync("Bare Table Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId), overrideResultJson: TableOnlyJson());

        var docx = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx");
        Assert.True(docx.StatusCode == HttpStatusCode.OK, await docx.Content.ReadAsStringAsync());
        var docxBody = await DocxBodyText(docx);
        Assert.Contains("[S2] [S3]", docxBody, StringComparison.Ordinal);
        Assert.Contains("68%", docxBody, StringComparison.Ordinal);

        var pdf = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "pdf");
        Assert.True(pdf.StatusCode == HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync());
        var pdfText = PdfText(await pdf.Content.ReadAsByteArrayAsync());
        Assert.Contains(Collapse("[S2] [S3]"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("68%"), pdfText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disclosure_survives_the_real_slotless_literature_review_apa_template_in_both_formats()
    {
        // Finding #2: renderers and the DOCX validator gated the disclosure on
        // spec.IncludesAiUseDisclosureSlot; the shipped literature-review-apa design has slot=false,
        // so a supplied AiDisclosureText vanished silently — contradicting the controller's promise
        // that "this path can never hide the disclosure". Now it renders under EVERY design.
        var owner = await RegisterAsync("Slotless Disclosure Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        var configurationId = FirstConfigurationWith(spec =>
            !spec.IncludesAiUseDisclosureSlot
            && !spec.IsRtl
            && spec.ConfigurationId.StartsWith("literature-review-apa", StringComparison.Ordinal));
        Assert.False(AcademicTemplateRegistry.GetConfiguration(configurationId)!.Spec.IncludesAiUseDisclosureSlot);

        const string statement = "Disclosure sentence under a slot-less design.";
        var docx = await ExportFileAsync(owner, jobId, configurationId, "docx", aiDisclosure: statement);
        Assert.True(docx.StatusCode == HttpStatusCode.OK, await docx.Content.ReadAsStringAsync());
        var docxBody = await DocxBodyText(docx);
        Assert.Contains("Statement of Generative-AI Use", docxBody, StringComparison.Ordinal);
        Assert.Contains(statement, docxBody, StringComparison.Ordinal);

        var pdf = await ExportFileAsync(owner, jobId, configurationId, "pdf", aiDisclosure: statement);
        Assert.True(pdf.StatusCode == HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync());
        var pdfText = PdfText(await pdf.Content.ReadAsByteArrayAsync());
        Assert.Contains(Collapse("Statement of Generative-AI Use"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse(statement), pdfText, StringComparison.Ordinal);

        // Unfilled it fails CLOSED: the missing-statement wording stays visible rather than the
        // section disappearing.
        var blank = await ExportFileAsync(owner, jobId, configurationId, "docx");
        Assert.True(blank.StatusCode == HttpStatusCode.OK, await blank.Content.ReadAsStringAsync());
        var blankBody = await DocxBodyText(blank);
        Assert.Contains("Statement of Generative-AI Use", blankBody, StringComparison.Ordinal);
        Assert.Contains("has not completed this disclosure", blankBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Synthesized_search_summary_row_is_labelled_not_read_in_both_export_formats()
    {
        // Finding #3 export side: the persisted snippet on web source S1 is provider-answer text,
        // so both formats must carry the summary-only note beside its bibliography entry.
        var owner = await RegisterAsync("Provenance Export Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));

        var docx = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx");
        Assert.True(docx.StatusCode == HttpStatusCode.OK, await docx.Content.ReadAsStringAsync());
        var docxBody = await DocxBodyText(docx);
        Assert.Contains("Search-result summary only — the full text of the article itself was not accessed in this workspace.", docxBody, StringComparison.Ordinal);
        Assert.Contains("Catalogue record only — the full text was not accessed in this workspace.", docxBody, StringComparison.Ordinal);

        var pdf = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "pdf");
        Assert.True(pdf.StatusCode == HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync());
        var pdfText = PdfText(await pdf.Content.ReadAsByteArrayAsync());
        Assert.Contains(Collapse("Search-result summary only — the full text of the article itself was not accessed in this workspace."), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("Catalogue record only — the full text was not accessed in this workspace."), pdfText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Real_persisted_payload_shape_renders_every_section_and_list_item_in_both_formats()
    {
        // Findings #4–#6 combined, through the REAL persisted shape: the handler serializes an
        // anonymous camelCase wrapper whose nested values are ResearchSection/ResearchReportBlock/
        // ResearchTableRow objects, i.e. PascalCase property names inside. The old reader matched
        // camelCase only and silently lost the body; the PDF additionally dropped sections with a
        // blank heading and reused one container for multi-item lists.
        var payload = JsonSerializer.Serialize(new
        {
            researchType = "research",
            title = "Kurdish Language Policy Round",
            language = "en",
            executiveSummary = "Round two converged on bilingual staffing pressure.",
            keyFindings = new List<ResearchReportBlock>
            {
                new() { Type = "bullets", Items = new List<string> { "First ranked point.", "Second ranked point." }, CitationIds = new List<string> { "S1" } },
                new() { Type = "numbered_list", Items = new List<string> { "Numbered alpha.", "Numbered beta." }, CitationIds = new List<string> { "S3" } },
            },
            sections = new List<ResearchSection>
            {
                new() { Heading = "Framing", Blocks = new List<ResearchReportBlock> { new() { Type = "paragraph", Text = "Policy language tracked enrolment shares.", CitationIds = new List<string> { "S2" } } } },
                new() { Heading = "", Blocks = new List<ResearchReportBlock> { new() { Type = "paragraph", Text = "Heading-less section body.", CitationIds = new List<string> { "S1" } } } },
            },
            conclusion = "Staffing is the binding constraint.",
            sourceCount = 3,
            sources = Array.Empty<object>(),
        });
        var owner = await RegisterAsync("Real Shape Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId), overrideResultJson: payload);

        var docx = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx");
        Assert.True(docx.StatusCode == HttpStatusCode.OK, await docx.Content.ReadAsStringAsync());
        var docxBody = await DocxBodyText(docx);
        Assert.Contains("First ranked point. [S1]", docxBody, StringComparison.Ordinal);
        Assert.Contains("Second ranked point. [S1]", docxBody, StringComparison.Ordinal);
        Assert.Contains("Numbered alpha. [S3]", docxBody, StringComparison.Ordinal);
        Assert.Contains("Numbered beta. [S3]", docxBody, StringComparison.Ordinal);
        Assert.Contains("Policy language tracked enrolment shares. [S2]", docxBody, StringComparison.Ordinal);
        Assert.Contains("Heading-less section body. [S1]", docxBody, StringComparison.Ordinal);

        var pdf = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "pdf");
        Assert.True(pdf.StatusCode == HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync());
        var pdfText = PdfText(await pdf.Content.ReadAsByteArrayAsync());
        Assert.Contains(Collapse("First ranked point. [S1]"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("Second ranked point. [S1]"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("Numbered alpha. [S3]"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("Numbered beta. [S3]"), pdfText, StringComparison.Ordinal);
        // The heading-less section renders in the PDF too — its text and citation are not dropped.
        Assert.Contains(Collapse("Heading-less section body. [S1]"), pdfText, StringComparison.Ordinal);
        Assert.Contains(Collapse("Policy language tracked enrolment shares. [S2]"), pdfText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Docx_section_break_shape_is_schema_legal_under_the_real_openxml_validator()
    {
        // Finding #5: the old renderer appended a non-final SectionProperties directly to the body
        // — illegal WordprocessingML (non-final breaks belong inside a paragraph's properties, and
        // only the FINAL sectPr may be a direct body child) — and the validator even required that
        // wrong shape. Now: exactly one body-level sectPr as last child, one embedded pPr sectPr,
        // and DocumentFormat.OpenXml.Validation reports zero errors.
        var owner = await RegisterAsync("SectPr Shape Owner");
        var jobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        var docx = await ExportFileAsync(owner, jobId, "classic-thesis.times.150.classic.center", "docx");
        Assert.True(docx.StatusCode == HttpStatusCode.OK, await docx.Content.ReadAsStringAsync());
        using var package = WordprocessingDocument.Open(new MemoryStream(await docx.Content.ReadAsByteArrayAsync()), false);
        var body = package.MainDocumentPart!.Document!.Body!;
        var topLevel = body.Elements<SectionProperties>().ToList();
        Assert.Single(topLevel);
        Assert.Same(topLevel[0], body.LastChild);
        Assert.Contains(body.Elements<Paragraph>(), paragraph => paragraph.ChildElements
            .OfType<ParagraphProperties>().Any(properties => properties.ChildElements.OfType<SectionProperties>().Any()));
        Assert.Empty(new OpenXmlValidator().Validate(package));
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────

    private async Task<(HttpResponseMessage Response, int JobsBefore, int UsageBefore)> ExportAsync(
        Principal owner, Guid jobId, string configurationId, string format, string? previousSnapshot = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        int jobsBefore = db.GenerationJobs.Count(job => job.WorkspaceId == owner.WorkspaceId);
        int usageBefore = db.UsageTransactions.Count();

        var response = await ExportFileAsync(owner, jobId, configurationId, format, previousSnapshot: previousSnapshot);
        return (response, jobsBefore, usageBefore);
    }

    private async Task<HttpResponseMessage> ExportFileAsync(
        Principal owner,
        Guid jobId,
        string configurationId,
        string format,
        string? previousSnapshot = null,
        Dictionary<string, string>? overrides = null,
        string? aiDisclosure = null,
        string? expectedSourceContentHash = null)
    {
        var csrf = await owner.Client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/academic-export/jobs/{jobId}/export")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    configurationId,
                    format,
                    previousSnapshotJson = previousSnapshot,
                    studentOverrides = overrides,
                    aiDisclosureText = aiDisclosure,
                    expectedSourceContentHash,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return await owner.Client.SendAsync(request);
    }
}
