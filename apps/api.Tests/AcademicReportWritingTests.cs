using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.AcademicEvidence.Persistence;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.AcademicIntegration.Persistence;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed partial class AcademicExportIntegrationTests
{
    private const string ReviewedPassage = "Evening access rose by 17.5% (95% CI 12–23); the authors did not establish causality.";
    private const string StudentParagraph = "Student note: preserve my comparison of 2019 and 2024. DOI 10.1000/example.";

    private async Task<Guid> CreateCompletedWritingProject(Principal owner, bool legacy = false)
    {
        var id = Guid.NewGuid();
        var request = AcademicWorkflowFixtures.Request($"writing-{id:N}") with
        {
            WorkspaceId = owner.WorkspaceId, Language = "en", ResearchQuestion = "How did library access change?",
        };
        var snapshot = new AcademicWorkflowSnapshot
        {
            ProjectId = id, WorkspaceId = owner.WorkspaceId, CreatedByUserId = Guid.Parse(owner.UserId),
            RequestKey = request.RequestKey, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            Request = request, Plan = AcademicWorkflowFixtures.Plan() with
            {
                WorkingTitle = "Reported changes in library hours", ResearchQuestion = request.ResearchQuestion,
                ChapterOutline = ["Introduction", "Methods", "Findings", "Discussion"], Keywords = ["access"],
            },
        };
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var store = new EfAcademicWorkflowStateStore(db, new AcademicWorkflowReport());
        Assert.True(await store.TryCreateAsync(snapshot, default));
        snapshot.Sources.Add(new AcademicSourceRecord
        {
            SourceId = "S8", Title = "An evening access survey", Authors = ["A. Reader"], SourceType = "book",
            PublicationYear = 2024, AccessLevel = AcademicAccessLevel.Abstract, DedupKey = "exact-edition",
            IdentifierKind = AcademicIdentifierKind.Isbn, IdentifierValue = "9780306406157",
            AbstractText = ReviewedPassage, AccessNote = "Only the abstract was available.",
        });
        snapshot.Screening.Add(new AcademicScreeningDecisionRecord
        {
            SourceId = "S8", Decision = AcademicScreeningDecision.Included, Reason = "Reviewed abstract",
        });
        snapshot.Evidence.Add(new AcademicEvidenceItem
        {
            EvidenceId = "E8", SourceId = "S8", Topic = "access", Content = ReviewedPassage,
            Verbatim = true, AbstractSection = "Results",
        });
        snapshot.Themes.Add(new AcademicTheme
        {
            ThemeId = "T8", Statement = "One reviewed survey reported a change.", SupportingEvidenceIds = ["E8"],
        });
        var draft = new AcademicDraftChapterStageHandler();
        var outcome = await draft.ExecuteAsync(new AcademicStageContext
        {
            Snapshot = snapshot, Stage = draft.Stage, Attempt = 1, IdempotencyKey = "draft",
        }, default);
        Assert.True(outcome.Succeeded);
        snapshot.Chapters = outcome.Output!.Chapters!.ToList();
        var first = snapshot.Chapters[0];
        snapshot.Chapters[0] = first with
        {
            Blocks = [.. first.Blocks, new AcademicChapterBlock
            {
                BlockId = "student-note", Kind = AcademicBlockKind.Paragraph, Text = StudentParagraph, CitationSourceIds = ["S8"],
            }],
        };
        snapshot.State = AcademicProjectState.Completed;
        snapshot.Revision = 1;
        snapshot.Verification = new AcademicVerificationReport { Passed = true, ChecksRun = ["citations"] };
        Assert.Equal(AcademicCommitStatus.Committed, (await store.TryCommitAsync(snapshot, 0, $"complete-{id:N}", default)).Status);
        if (legacy)
        {
            // Persist the previously released payload and source metadata shapes. Reading a
            // freshly materialized job alone cannot prove an old writing preview still restores.
            var oldPayload = AcademicReportPayload.Serialize(snapshot, snapshot.Chapters, "{}");
            await db.GenerationJobs.Where(job => job.Id == id).ExecuteUpdateAsync(update => update.SetProperty(job => job.ResultJson, oldPayload));
            var row = await db.ResearchSources.AsNoTracking().SingleAsync(source => source.GenerationJobId == id);
            var citation = JsonSerializer.Deserialize<Taslim.Api.AcademicExport.AcademicScholarlyCitation>(row.MetadataJson!)!;
            var oldMetadata = JsonSerializer.Serialize(new { citation.Title, citation.ReferenceText, citation.Doi, citation.Isbn, citation.SourceAccessNote });
            await db.ResearchSources.Where(source => source.Id == row.Id).ExecuteUpdateAsync(update => update.SetProperty(source => source.MetadataJson, oldMetadata));
        }
        return id;
    }

    [Fact]
    public async Task Delete_plan_preserves_the_archived_asset_and_the_saved_report_with_citations_in_both_exports()
    {
        var owner = await RegisterAsync("Archive owner");
        var id = await CreateCompletedWritingProject(owner);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        var state = (await store.LoadAsync(id, default))!;
        var service = scope.ServiceProvider.GetRequiredService<AcademicProjectsService>();
        Assert.True(await service.ProjectEvidenceAsync(state, default));
        Assert.True(await db.Set<AcademicSourceEntity>().AnyAsync(row => row.ProjectId == id));
        var archive = new Asset
        {
            Id = Guid.NewGuid(), CreatedByUserId = Guid.Parse(owner.UserId), WorkspaceId = owner.WorkspaceId,
            SourceGenerationJobId = id, Name = "Reported changes in library hours", Status = AssetStatus.Archived,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, ArchivedAt = DateTime.UtcNow,
        };
        db.Assets.Add(archive);
        await db.SaveChangesAsync();
        var reportPath = $"/api/academic-export/jobs/{id}/report";
        var previous = await owner.Client.GetFromJsonAsync<JsonElement>(reportPath);
        var hash = previous.GetProperty("sourceContentHash").GetString();
        var detail = await owner.Client.GetFromJsonAsync<JsonElement>($"/api/academic-projects/{id}");
        var revision = detail.GetProperty("project").GetProperty("revision").GetInt64();
        var csrf = await owner.Client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/academic-projects/{id}?expectedRevision={revision}");
        delete.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        using var deleted = await owner.Client.SendAsync(delete);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        Assert.False(await service.ProjectEvidenceAsync(state, default));
        Assert.False(await db.Set<AcademicSourceEntity>().AnyAsync(row => row.ProjectId == id));
        Assert.False(await db.Set<AcademicWorkflowCheckpointEntity>().AnyAsync(row => row.ProjectId == id));
        var reopened = await owner.Client.GetFromJsonAsync<JsonElement>(reportPath);
        Assert.Equal(hash, reopened.GetProperty("sourceContentHash").GetString());
        Assert.Equal(previous.GetProperty("sources").GetRawText(), reopened.GetProperty("sources").GetRawText());
        var asset = await db.Assets.AsNoTracking().SingleAsync(item => item.Id == archive.Id);
        Assert.Equal(AssetStatus.Archived, asset.Status);
        Assert.Equal(id, asset.SourceGenerationJobId);
        foreach (var format in new[] { "docx", "pdf" })
        {
            using var export = await ExportFileAsync(owner, id, "classic-thesis.times.150.classic.center", format,
                expectedSourceContentHash: hash);
            Assert.Equal(HttpStatusCode.OK, export.StatusCode);
            var text = format == "pdf" ? PdfText(await export.Content.ReadAsByteArrayAsync()) : Collapse(await DocxBodyText(export));
            Assert.Contains(Collapse(StudentParagraph + " (Reader, 2024)"), text);
            Assert.Contains(Collapse("ISBN 9780306406157"), text);
        }
    }

    private static async Task<HttpResponseMessage> SetWriting(HttpClient client, Guid id, string mode, JsonElement preview)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/academic-projects/{id}/writing")
        {
            Content = JsonContent.Create(new
            {
                mode,
                expectedRevision = preview.GetProperty("revision").GetInt64(),
                previewToken = preview.GetProperty("previewToken").GetString(),
            }),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return await client.SendAsync(request);
    }

    private static Task<JsonElement> WritingPreview(HttpClient client, Guid id) =>
        client.GetFromJsonAsync<JsonElement>($"/api/academic-projects/{id}/writing");

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    [InlineData("ckb")]
    [InlineData("zh-CN")]
    public void Localized_rewrite_keeps_counts_citations_and_quote_boundaries_in_a_deterministic_preview(string language)
    {
        var request = AcademicWorkflowFixtures.Request("localized-writing") with { Language = language };
        var snapshot = new AcademicWorkflowSnapshot
        {
            ProjectId = Guid.NewGuid(), WorkspaceId = request.WorkspaceId, RequestKey = request.RequestKey, Request = request,
            Plan = AcademicWorkflowFixtures.Plan(), CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
        };
        snapshot.Sources.AddRange(AcademicWorkflowFixtures.Sources());
        snapshot.Screening.AddRange(AcademicWorkflowFixtures.Screening());
        snapshot.Evidence.AddRange(AcademicWorkflowFixtures.Evidence());
        var included = snapshot.IncludedSourceIds.Order(StringComparer.Ordinal).ToArray();
        var sourceCount = snapshot.Evidence.Select(e => e.SourceId).Distinct().Count();
        var metadataCount = snapshot.Sources.Count(source => source.AccessLevel == AcademicAccessLevel.MetadataOnly);
        var wording = string.Format(AcademicReportCopy.For(language).Selection, snapshot.Sources.Count, included.Length, sourceCount, metadataCount);
        var generated = new AcademicChapterBlock { BlockId = "framing", Kind = AcademicBlockKind.Paragraph, Text = wording, CitationSourceIds = included };
        snapshot.Chapters.Add(new AcademicChapterDraft
        {
            ChapterId = "c", Heading = "Methods", Blocks = [generated,
                generated with { BlockId = "quotation", Quotes = [new AcademicInlineQuote { SourceId = included[0], QuotedText = wording }] },
                generated with { BlockId = "student", Text = StudentParagraph }],
        });
        snapshot.DiscoveryPartial = true;
        var copy = AcademicReportCopy.For(language);
        var checks = new List<AcademicChapterBlock>
        {
            generated with { BlockId = "partial", Text = copy.Partial },
            generated with { BlockId = "retraction", Text = string.Format(copy.Retractions, 1) },
        };
        var suppliedMethods = AcademicReportLanguage.For(language).OneAbstract;
        snapshot.Plan = snapshot.Plan! with { MinimumSources = 7, MinimumPeerReviewed = 3, PlannedMethods = suppliedMethods };
        checks.Add(generated with { BlockId = "student-methods", Text = suppliedMethods });
        checks.Add(generated with { BlockId = "minimum", Text = string.Format(copy.SourceTarget, 7, sourceCount) });
        checks.Add(generated with { BlockId = "peer", Text = string.Format(copy.PeerTarget, 3) });
        snapshot.Chapters[0] = snapshot.Chapters[0] with { Blocks = [.. snapshot.Chapters[0].Blocks, .. checks] };
        var baseline = AcademicWorkflowSerialization.Serialize(snapshot);
        var changes = AcademicWritingStyle.Rewrite(snapshot).ToDictionary(change => change.BlockId);
        Assert.DoesNotContain("quotation", changes.Keys);
        Assert.DoesNotContain("student", changes.Keys);
        Assert.DoesNotContain("student-methods", changes.Keys);
        var change = changes["framing"];
        Assert.Equal(generated.Text, change.OriginalText);
        Assert.NotEqual(change.OriginalText, change.HumanizedText);
        Assert.Equal(included, change.CitationIds);
        static string[] Numbers(string text) => Regex.Matches(text, @"\d+").Select(match => match.Value).Order(StringComparer.Ordinal).ToArray();
        foreach (var candidate in changes.Values)
            Assert.Equal(Numbers(candidate.OriginalText), Numbers(candidate.HumanizedText));
        if (language == "en")
        {
            Assert.Contains("excluded 1 record ", changes["retraction"].HumanizedText);
            Assert.Contains("could not cover all", changes["partial"].HumanizedText);
        }
        if (language == "zh-CN")
        {
            Assert.Contains("至少", changes["minimum"].HumanizedText);
            Assert.Contains("至少", changes["peer"].HumanizedText);
        }
        Assert.Equal(change.HumanizedText, AcademicWritingStyle.Rewrite(snapshot).Single(c => c.BlockId == "framing").HumanizedText);
        Assert.Equal(baseline, AcademicWorkflowSerialization.Serialize(snapshot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Humanized_and_restored_exports_preserve_the_reviewed_evidence_citations_and_exact_original(bool legacy)
    {
        var owner = await RegisterAsync("Writing owner");
        var id = await CreateCompletedWritingProject(owner, legacy);
        var summaryPath = $"/api/academic-export/jobs/{id}/report";
        var initial = await owner.Client.GetFromJsonAsync<JsonElement>(summaryPath);
        Assert.Equal(id, initial.GetProperty("academicProjectId").GetGuid());
        Assert.Equal("original", initial.GetProperty("writingMode").GetString());

        var preview = await WritingPreview(owner.Client, id);
        var changes = preview.GetProperty("changes").EnumerateArray().ToList();
        Assert.NotEmpty(changes);
        Assert.All(changes, change =>
        {
            Assert.NotEqual(change.GetProperty("originalText").GetString(), change.GetProperty("humanizedText").GetString());
            Assert.DoesNotContain(StudentParagraph, change.GetProperty("originalText").GetString()!);
            Assert.DoesNotContain(ReviewedPassage, change.GetProperty("originalText").GetString()!);
        });
        Assert.Equal(initial.GetRawText(), (await owner.Client.GetFromJsonAsync<JsonElement>(summaryPath)).GetRawText());

        using var apply = await SetWriting(owner.Client, id, "humanized", preview);
        Assert.True(apply.IsSuccessStatusCode, await apply.Content.ReadAsStringAsync());
        var changed = await WritingPreview(owner.Client, id);
        Assert.Equal("humanized", changed.GetProperty("mode").GetString());
        Assert.Equal(preview.GetProperty("revision").GetInt64() + 1, changed.GetProperty("revision").GetInt64());
        using var replay = await SetWriting(owner.Client, id, "humanized", preview);
        Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
        Assert.Equal(changed.GetProperty("revision").GetInt64(), (await WritingPreview(owner.Client, id)).GetProperty("revision").GetInt64());
        using var stale = await SetWriting(owner.Client, id, "original", preview);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var revised = await owner.Client.GetFromJsonAsync<JsonElement>(summaryPath);
        Assert.Equal(id, revised.GetProperty("academicProjectId").GetGuid());
        Assert.Equal("humanized", revised.GetProperty("writingMode").GetString());
        Assert.NotEqual(initial.GetProperty("sourceContentHash").GetString(), revised.GetProperty("sourceContentHash").GetString());
        Assert.Equal(initial.GetProperty("sources").GetRawText(), revised.GetProperty("sources").GetRawText());
        using var staleExport = await ExportFileAsync(owner, id, "classic-thesis.times.150.classic.center", "docx",
            expectedSourceContentHash: initial.GetProperty("sourceContentHash").GetString());
        Assert.Equal(HttpStatusCode.Conflict, staleExport.StatusCode);
        Assert.Contains("ACADEMIC_EXPORT_CONTENT_CHANGED", await staleExport.Content.ReadAsStringAsync());
        foreach (var format in new[] { "docx", "pdf" })
        {
            using var response = await ExportFileAsync(owner, id, "classic-thesis.times.150.classic.center", format,
                aiDisclosure: "I used writing assistance on the report framing.",
                expectedSourceContentHash: revised.GetProperty("sourceContentHash").GetString());
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var bytes = await response.Content.ReadAsByteArrayAsync();
            string text;
            if (format == "pdf") text = PdfText(bytes);
            else
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(bytes), false);
                text = Collapse(DocxText(package));
            }
            foreach (var change in changes)
                Assert.Contains(Collapse(change.GetProperty("humanizedText").GetString()!), text, StringComparison.Ordinal);
            if (!legacy) Assert.DoesNotContain("[S8]", text, StringComparison.Ordinal);
            var marker = legacy ? "[S8]" : "(Reader, 2024)";
            foreach (var unchanged in new[] { ReviewedPassage, StudentParagraph + " " + marker, "ISBN 9780306406157",
                         "Only the abstract was available.", "I used writing assistance on the report framing." })
                Assert.Contains(Collapse(unchanged), text, StringComparison.Ordinal);
        }
        using var restore = await SetWriting(owner.Client, id, "original", changed);
        Assert.True(restore.IsSuccessStatusCode, await restore.Content.ReadAsStringAsync());
        Assert.Equal(initial.GetRawText(), (await owner.Client.GetFromJsonAsync<JsonElement>(summaryPath)).GetRawText());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await db.GenerationJobs.CountAsync(j => j.WorkspaceId == owner.WorkspaceId));
        Assert.False(await db.GenerationProviderAttempts.AnyAsync(a => a.GenerationJobId == id));
        Assert.False(await db.UsageTransactions.AnyAsync(t => t.GenerationJobId == id));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"legacyVersion\": 1}")]
    [InlineData("null-chapters")]
    public async Task Report_still_opens_and_exports_when_optional_writing_checkpoint_is_unreadable(string savedJson)
    {
        var owner = await RegisterAsync("Legacy report owner");
        var id = await CreateCompletedWritingProject(owner);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var row = await db.Set<AcademicWorkflowProjectEntity>().SingleAsync(project => project.ProjectId == id);
            if (savedJson == "null-chapters")
            {
                var snapshot = AcademicWorkflowSerialization.Deserialize(row.SnapshotJson);
                snapshot.Chapters = null!;
                savedJson = AcademicWorkflowSerialization.Serialize(snapshot);
            }
            row.SnapshotJson = savedJson;
            await db.SaveChangesAsync();
        }
        var summary = await owner.Client.GetFromJsonAsync<JsonElement>($"/api/academic-export/jobs/{id}/report");
        Assert.Equal(id, summary.GetProperty("jobId").GetGuid());
        Assert.False(summary.TryGetProperty("writingMode", out var mode) && mode.ValueKind != JsonValueKind.Null);
        using var response = await ExportFileAsync(owner, id, "classic-thesis.times.150.classic.center", "docx");
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Contains(ReviewedPassage, await DocxBodyText(response));
    }

    [Fact]
    public async Task Writing_requires_creator_current_membership_and_csrf_and_only_supports_completed_academy_reports()
    {
        var owner = await RegisterAsync("Writing access owner");
        var peer = await RegisterAsync("Writing access peer");
        var id = await CreateCompletedWritingProject(owner);
        var path = $"/api/academic-projects/{id}/writing";
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await peer.Client.GetAsync(path)).StatusCode);
        var preview = await WritingPreview(owner.Client, id);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = owner.WorkspaceId,
                UserId = Guid.Parse(peer.UserId), JoinedAt = DateTime.UtcNow, Role = WorkspaceRole.Member });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.NotFound, (await peer.Client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetWriting(peer.Client, id, "humanized", preview)).StatusCode);
        using var noCsrf = await owner.Client.PostAsJsonAsync(path, new { mode = "humanized",
            expectedRevision = preview.GetProperty("revision").GetInt64(), previewToken = preview.GetProperty("previewToken").GetString() });
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using var invalid = await SetWriting(owner.Client, id, "unexpected", preview);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("original", (await WritingPreview(owner.Client, id)).GetProperty("mode").GetString());

        var ordinaryJobId = SeedCompletedResearchJob(owner.WorkspaceId, Guid.Parse(owner.UserId));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.GetAsync($"/api/academic-projects/{ordinaryJobId}/writing")).StatusCode);
        var ordinary = await owner.Client.GetFromJsonAsync<JsonElement>($"/api/academic-export/jobs/{ordinaryJobId}/report");
        Assert.False(ordinary.TryGetProperty("academicProjectId", out var project) && project.ValueKind != JsonValueKind.Null);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.WorkspaceMembers.Where(member => member.UserId == Guid.Parse(owner.UserId)
                && member.WorkspaceId == owner.WorkspaceId).ExecuteDeleteAsync();
        }
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetWriting(owner.Client, id, "humanized", preview)).StatusCode);
    }
}
