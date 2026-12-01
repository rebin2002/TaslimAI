using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.AcademicSources;
using WorkflowAccessLevel = Taslim.Api.AcademicWorkflow.AcademicAccessLevel;
using CatalogRecord = Taslim.Api.AcademicSources.AcademicSourceRecord;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public partial class AcademicProjectsApiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirming_the_displayed_title_uses_the_lookup_record_and_upgrades_an_existing_doi(bool flagged)
    {
        const string title = "A strategic management process: the role of decision-making style and organisational performance";
        const string doi = "10.1108/jwam-10-2022-0074";
        var catalog = new SingleLookupCatalog(new CatalogRecord
        {
            ProviderKey = "works", ProviderWorkId = "test-2023", Title = title, Doi = doi, Authors = ["Tamilarasu Sinnaiah"],
            AuthorByline = [new("Tamilarasu Sinnaiah", "Sinnaiah", "Tamilarasu")],
            SourceType = AcademicSourceTypes.JournalArticle, AccessLevel = Taslim.Api.AcademicSources.AcademicAccessLevel.Abstract,
            PublicationYear = 2023, Abstract = "Synthetic abstract for this test.", LandingUrl = "https://doi.org/" + doi, FlaggedRetracted = flagged,
        });
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IAcademicStageHandler, AcademicScreenStageHandler>();
            services.AddSingleton<IAcademicSourceDiscoveryService>(catalog);
            services.PostConfigure<AcademicSourceDiscoveryOptions>(options => options.Enabled = true);
        }));
        using var client = factory.CreateClient();
        var (_, workspaceId) = await RegisterAsync(client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var member = await db.WorkspaceMembers.SingleAsync(m => m.WorkspaceId == workspaceId);
        var state = SourceReviewFixture(workspaceId, member.UserId);
        var original = state.Sources[0] with
        {
            Title = title, IdentifierValue = doi, AccessLevel = WorkflowAccessLevel.MetadataOnly,
            AccessNote = "Metadata only.", AbstractText = null, Url = null,
        };
        state.Sources = [original];
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        Assert.True(await store.TryCreateAsync(state, default));

        var path = $"/api/academic-projects/{state.ProjectId}/sources";
        var lookup = await PostJsonAsync(client, path + "/lookup", new { query = title, expectedRevision = state.Revision });
        Assert.True(lookup.IsSuccessStatusCode, await lookup.Content.ReadAsStringAsync());
        var candidate = (await lookup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("candidates")[0];
        Assert.Equal(flagged, candidate.GetProperty("isRetracted").GetBoolean());
        Assert.False(candidate.GetProperty("needsEditorialReview").GetBoolean());
        var id = candidate.GetProperty("sourceId").GetString();
        var token = candidate.GetProperty("confirmationToken").GetString();
        Assert.NotEqual(original.SourceId, id);
        var rejected = await PostJsonAsync(client, path + "/catalog", new { query = title, sourceId = id,
            expectedRevision = state.Revision, confirmationToken = "invalid" });
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(state.Revision, (await store.LoadAsync(state.ProjectId, default))!.Revision);

        var saved = await PostJsonAsync(client, path + "/catalog", new { query = title, sourceId = id,
            expectedRevision = state.Revision, confirmationToken = token });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var reopened = (await store.LoadAsync(state.ProjectId, default))!;
        var source = Assert.Single(reopened.Sources);
        Assert.Equal(original.SourceId, source.SourceId);
        Assert.Equal(doi, source.IdentifierValue);
        Assert.True(source.UserProvided);
        Assert.Equal(flagged, source.IsRetracted);
        Assert.Equal(flagged, reopened.Screening.Single().Decision == AcademicScreeningDecision.Excluded);
        Assert.Equal("Sinnaiah", Assert.Single(source.AuthorByline!).Family);
        Assert.Equal("Tamilarasu Sinnaiah", Assert.Single(source.Authors));
        Assert.Equal(WorkflowAccessLevel.Abstract, source.AccessLevel);
        Assert.Equal("Synthetic abstract for this test.", source.AbstractText);
        Assert.Equal("https://doi.org/" + doi, source.Url);
        Assert.Contains("catalog abstract found", source.AccessNote);
        Assert.DoesNotContain("Metadata only.", source.AccessNote);
        Assert.Equal(AcademicApprovalKind.SourceLibrary, reopened.PendingApproval!.Kind);
        Assert.Equal(1, catalog.Requests);
    }

    [Fact]
    public async Task Completed_project_adds_a_reviewed_catalog_passage_without_changing_the_report_or_manuscript()
    {
        const string title = "Regulatory team decisions in pharmaceutical companies";
        const string passage = "Teams reviewed the reimbursement evidence before launch.";
        var catalog = new SingleLookupCatalog(new CatalogRecord
        {
            ProviderKey = "works", ProviderWorkId = "extra-source", Title = title, Doi = "10.1000/manuscript-source",
            Authors = ["Alex Researcher"], SourceType = AcademicSourceTypes.JournalArticle, PublicationYear = 2024,
            AccessLevel = Taslim.Api.AcademicSources.AcademicAccessLevel.Abstract, Abstract = passage,
            LandingUrl = "https://doi.org/10.1000/manuscript-source",
        });
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IAcademicSourceDiscoveryService>(catalog);
            services.PostConfigure<AcademicSourceDiscoveryOptions>(options => options.Enabled = true);
        }));
        using var client = factory.CreateClient();
        var (_, workspaceId) = await RegisterAsync(client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var owner = await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId).Select(m => m.UserId).SingleAsync();
        var state = SourceReviewFixture(workspaceId, owner);
        var originalId = "S000000000001";
        state.Sources = [state.Sources[0] with { SourceId = originalId, AccessLevel = WorkflowAccessLevel.Abstract }];
        state.Screening = [state.Screening[0] with { SourceId = originalId }];
        state.Evidence = [state.Evidence[0] with { SourceId = originalId, Locator = null }];
        state.State = AcademicProjectState.Completed;
        state.PendingApproval = null;
        state.Verification = new() { Passed = true, ChecksRun = AcademicIntegrityGuard.RequiredVerificationChecks };
        state.Chapters = [new() { ChapterId = "review", Heading = "Literature", Blocks = [new() {
            BlockId = "review-1", Kind = AcademicBlockKind.Paragraph, Text = "Original report.", CitationSourceIds = [state.Sources[0].SourceId],
        }] }];
        state.Manuscript = new(20000, [new("chapter-1", "Introduction", "My saved text.")]);
        var report = new AcademicWorkflowReport().Materialize(state);
        db.GenerationJobs.Add(report);
        await db.SaveChangesAsync();
        state.ReportJobId = report.Id;
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        Assert.True(await store.TryCreateAsync(state, default));
        var path = $"/api/academic-projects/{state.ProjectId}/sources";
        var lookup = await PostJsonAsync(client, path + "/lookup", new { query = title, expectedRevision = state.Revision, forManuscript = true });
        Assert.True(lookup.IsSuccessStatusCode, await lookup.Content.ReadAsStringAsync());
        var candidate = (await lookup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("candidates")[0];
        Assert.Equal(passage, candidate.GetProperty("abstractText").GetString());
        var token = candidate.GetProperty("confirmationToken").GetString();
        var sourceId = candidate.GetProperty("sourceId").GetString();
        Task<HttpResponseMessage> Add(string excerpt) => PostJsonAsync(client, path + "/catalog", new
        { query = title, sourceId, expectedRevision = state.Revision, confirmationToken = token, forManuscript = true, passage = excerpt });
        Assert.Equal(HttpStatusCode.BadRequest, (await Add("Fabricated data")).StatusCode);
        var saved = await Add(passage);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await Add(passage)).StatusCode);
        var latest = (await store.LoadAsync(state.ProjectId, default))!;
        Assert.Single(latest.Sources);
        Assert.Equal(state.Evidence.Count, latest.Evidence.Count);
        Assert.Equal(state.ReportJobId, latest.ReportJobId);
        Assert.Equal(report.ResultJson, await db.GenerationJobs.AsNoTracking().Where(j => j.Id == report.Id).Select(j => j.ResultJson).SingleAsync());
        Assert.Equal("My saved text.", latest.Manuscript!.Chapters[0].Text);
        Assert.Equal(passage, Assert.Single(latest.ManuscriptSources).Evidence.Content);
        Assert.Contains(AcademicManuscripts.Read(latest).Sources, src => src.Id == sourceId);
        Assert.Contains(AcademicManuscripts.ReviewedPassages(latest), row => row.Evidence.Content == passage);

        // A PDF enriches the original abstract under its existing citation identity.
        var service = scope.ServiceProvider.GetRequiredService<AcademicProjectsService>();
        var original = latest.Sources.Single();
        var fileId = Guid.NewGuid();
        async Task<AcademicWorkflowSnapshot> AttachPage(int page, string quote)
        {
            var current = (await store.LoadAsync(state.ProjectId, default))!;
            var input = original with { AccessLevel = WorkflowAccessLevel.FullText, ReviewedPdf = new(fileId, "review.pdf", page, quote) };
            var outcome = await service.AddManuscriptSourceAsync(current, input, quote, owner, default);
            Assert.Equal(AcademicProjectServiceStatus.Ok, outcome.Status);
            return outcome.Snapshot!;
        }
        var withFirstPage = await AttachPage(1, "One excerpt from page one.");
        var withSecondPage = await AttachPage(2, "Another excerpt from page two.");
        var duplicate = await AttachPage(2, "Another excerpt from page two.");
        Assert.True(withFirstPage.Revision < withSecondPage.Revision);
        Assert.Equal(withSecondPage.Revision, duplicate.Revision);
        Assert.Single(AcademicManuscripts.Read(duplicate).Sources, work => work.Id == original.SourceId);
        var pages = duplicate.ManuscriptSources.Where(entry => entry.Source.SourceId == original.SourceId).ToArray();
        Assert.Equal(2, pages.Length);
        Assert.Equal(2, pages.Select(entry => entry.Evidence.EvidenceId).Distinct().Count());
        Assert.Equal(new[] { "PDF p. 1", "PDF p. 2" }, pages.Select(entry => entry.Evidence.Locator));
        Assert.Null(duplicate.Sources.Single().ReviewedPdf);
        Assert.Equal("My saved text.", duplicate.Manuscript!.Chapters[0].Text);
        Assert.Equal(report.ResultJson, await db.GenerationJobs.AsNoTracking().Where(j => j.Id == report.Id).Select(j => j.ResultJson).SingleAsync());
    }

    private sealed class SingleLookupCatalog(CatalogRecord source) : IAcademicSourceDiscoveryService
    {
        public int Requests { get; private set; }
        public Task<AcademicDiscoveryBatch> DiscoverAsync(AcademicDiscoveryQuery query, CancellationToken cancellationToken = default)
        {
            Requests++;
            return Task.FromResult(new AcademicDiscoveryBatch
            {
                Sources = Requests == 1 ? [source] : [],
                ProviderOutcomes = [new() { ProviderKey = source.ProviderKey, Status = Requests == 1
                    ? AcademicProviderOutcomeStatus.Ok : AcademicProviderOutcomeStatus.Failed }],
            });
        }
    }

    [Fact]
    public async Task Source_review_reopens_evidence_replaces_full_library_and_requires_a_new_selection()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(
            services => services.AddSingleton<IAcademicStageHandler, AcademicScreenStageHandler>()));
        using var client = factory.CreateClient();
        var (_, workspaceId) = await RegisterAsync(client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var owner = await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId).Select(m => m.UserId).SingleAsync();
        var state = SourceReviewFixture(workspaceId, owner);
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        var service = scope.ServiceProvider.GetRequiredService<AcademicProjectsService>();
        Assert.True(await store.TryCreateAsync(state, default));
        var path = $"/api/academic-projects/{state.ProjectId}/sources/review";
        var before = AcademicWorkflowSerialization.ComputeStageInputFingerprint(state, AcademicStage.Extract);

        var stale = await PostJsonAsync(client, path, new { expectedRevision = state.Revision - 1 });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var opened = await PostJsonAsync(client, path, new { expectedRevision = state.Revision });
        Assert.True(opened.IsSuccessStatusCode, await opened.Content.ReadAsStringAsync());
        var view = await opened.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(view.GetProperty("canEditSources").GetBoolean());
        Assert.Equal(1, view.GetProperty("maxDiscoverySources").GetInt32());
        var review = (await store.LoadAsync(state.ProjectId, default))!;
        Assert.Equal(AcademicApprovalKind.SourceLibrary, review.PendingApproval!.Kind);
        Assert.True(review.PendingApproval.RequiresSourceSelection);
        Assert.Empty(review.Evidence);
        Assert.Empty(review.Themes);
        Assert.Equal(state.Approvals.Count, review.Approvals.Count);
        Assert.NotEqual(before, AcademicWorkflowSerialization.ComputeStageInputFingerprint(review, AcademicStage.Extract));
        var chosen = AcademicWorkflowFixtures.Sources()[1];
        Assert.Equal("ACADEMIC_SOURCE_LIMIT", (await service.ReviewSourcesAsync(review, chosen, owner, default)).Code);
        var removed = await PostJsonAsync(client, path, new { expectedRevision = review.Revision, removeSourceId = review.Sources.Single().SourceId });
        Assert.True(removed.IsSuccessStatusCode, await removed.Content.ReadAsStringAsync());
        var empty = (await store.LoadAsync(state.ProjectId, default))!;
        Assert.Empty(empty.Sources);
        Assert.True(service.CanEditSources(empty, owner));
        var matrix = await client.GetFromJsonAsync<JsonElement>($"/api/academic-projects/{state.ProjectId}/evidence-matrix");
        Assert.Equal(0, matrix.GetProperty("cells").GetArrayLength());

        var added = await service.ReviewSourcesAsync(empty, chosen, owner, default);
        Assert.Equal(AcademicProjectServiceStatus.Ok, added.Status);
        var updated = added.Snapshot!;
        Assert.True(updated.Sources.Single().UserProvided);
        Assert.NotEqual(review.PendingApproval.ApprovalKey, updated.PendingApproval!.ApprovalKey);
        var duplicate = await service.ReviewSourcesAsync(updated, chosen, owner, default);
        Assert.Equal(updated.Revision, duplicate.Snapshot!.Revision);
        Assert.Equal("ACADEMIC_SOURCE_REVIEW_CONFLICT", (await service.ReviewSourcesAsync(empty, chosen, owner, default)).Code);
        var engine = scope.ServiceProvider.GetRequiredService<AcademicWorkflowOrchestrator>();
        Task<AcademicApprovalSubmissionResult> Approve(AcademicPendingApproval gate, string[]? selection) =>
            engine.SubmitApprovalDecisionAsync(state.ProjectId, gate.Kind, gate.ApprovalKey, gate.CheckpointRevision,
                AcademicApprovalDecision.Approved, null, owner, default, selection);
        Assert.Equal(AcademicApprovalSubmissionStatus.CheckpointMismatch, (await Approve(review.PendingApproval, [chosen.SourceId])).Status);
        Assert.Equal(AcademicApprovalSubmissionStatus.InvalidSelection, (await Approve(updated.PendingApproval, null)).Status);
        Assert.Equal(AcademicApprovalSubmissionStatus.Applied, (await Approve(updated.PendingApproval, [chosen.SourceId])).Status);
        var selected = (await store.LoadAsync(state.ProjectId, default))!;
        Assert.Equal([chosen.SourceId], selected.Approvals.Last().IncludedSourceIds);
        Assert.Empty(selected.Budget);
    }

    [Fact]
    public async Task Source_review_recovers_empty_discovery_but_preserves_finished_reports_and_checks_live_membership()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(
            services => services.AddSingleton<IAcademicStageHandler, AcademicScreenStageHandler>()));
        using var client = factory.CreateClient();
        var (_, workspaceId) = await RegisterAsync(client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var member = await db.WorkspaceMembers.SingleAsync(m => m.WorkspaceId == workspaceId);
        var state = SourceReviewFixture(workspaceId, member.UserId);
        state.State = AcademicProjectState.Failed;
        state.PendingApproval = null;
        state.Stage(AcademicStage.Discover).State = AcademicStageState.Failed;
        state.Sources.Clear();
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        var service = scope.ServiceProvider.GetRequiredService<AcademicProjectsService>();
        Assert.True(await store.TryCreateAsync(state, default));
        var chosen = AcademicWorkflowFixtures.Sources()[1];
        Assert.False(service.CanEditSources(state, Guid.NewGuid()));
        var repaired = await service.ReviewSourcesAsync(state, chosen, member.UserId, default);
        Assert.Equal(AcademicProjectServiceStatus.Ok, repaired.Status);
        var snapshot = repaired.Snapshot!;
        Assert.True(snapshot.DiscoveryPartial);
        Assert.Equal(AcademicStageState.Completed, snapshot.Stage(AcademicStage.Discover).State);
        Assert.Equal(AcademicApprovalKind.SourceLibrary, snapshot.PendingApproval!.Kind);

        var completed = snapshot.Clone();
        completed.ReportJobId = completed.ProjectId;
        completed.State = AcademicProjectState.Completed;
        Assert.False(service.CanEditSources(completed, member.UserId));
        db.WorkspaceMembers.Remove(member);
        await db.SaveChangesAsync();
        var denied = await service.ReviewSourcesAsync(snapshot, null, member.UserId, default, chosen.SourceId);
        Assert.Equal(AcademicProjectServiceStatus.Conflict, denied.Status);
        var unchanged = (await store.LoadAsync(state.ProjectId, default))!;
        Assert.Equal(snapshot.Revision, unchanged.Revision);
        Assert.Equal(chosen.SourceId, unchanged.Sources.Single().SourceId);
    }

    [Fact]
    public async Task Completed_report_revision_copies_only_the_brief_and_protects_both_private_projects()
    {
        var (client, workspaceId) = await RegisterAsync();
        var (peer, peerWorkspace) = await RegisterAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var owner = await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId).Select(m => m.UserId).SingleAsync();
        var peerId = await db.WorkspaceMembers.Where(m => m.WorkspaceId == peerWorkspace).Select(m => m.UserId).SingleAsync();
        db.WorkspaceMembers.Add(new Taslim.Api.Domain.WorkspaceMember
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = peerId, Role = Taslim.Api.Domain.WorkspaceRole.Member, JoinedAt = DateTime.UtcNow,
        });
        var state = SourceReviewFixture(workspaceId, owner, 2);
        var citation = state.Sources[0] with { SourceId = "S000000000001", AccessLevel = WorkflowAccessLevel.Abstract };
        state.Sources = [citation, AcademicWorkflowFixtures.Sources()[1] with
        {
            ReviewedPdf = new(Guid.NewGuid(), "private-paper.pdf", 2, "A private passage."),
            AccessLevel = WorkflowAccessLevel.FullText,
        }];
        state.Screening = [state.Screening[0] with { SourceId = citation.SourceId }];
        state.Evidence = [state.Evidence[0] with { SourceId = citation.SourceId, Locator = null }];
        state.Chapters = [new()
        {
            ChapterId = "discussion", Heading = "Discussion", Blocks = [new()
            {
                BlockId = "e1", Kind = AcademicBlockKind.Paragraph, Text = state.Evidence[0].Content,
                CitationSourceIds = [citation.SourceId],
            }],
        }];
        state.Budget.Add(new() { Attempt = 1, AttemptKey = "old-discovery", Stage = AcademicStage.Discover,
            ReservedUsd = 0.1m, ReservedProviderCalls = 3 });
        state.State = AcademicProjectState.Completed;
        state.PendingApproval = null;
        state.Verification = new() { Passed = true, ChecksRun = AcademicIntegrityGuard.RequiredVerificationChecks };
        var report = new AcademicWorkflowReport().Materialize(state);
        db.GenerationJobs.Add(report);
        await db.SaveChangesAsync();
        state.ReportJobId = report.Id;
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        Assert.True(await store.TryCreateAsync(state, default));
        var original = AcademicWorkflowSerialization.Serialize(state);
        var path = $"/api/academic-projects/{state.ProjectId}/revision";
        var request = new { requestKey = Guid.NewGuid(), expectedRevision = state.Revision };

        Assert.Equal(HttpStatusCode.NotFound, (await PostJsonAsync(peer, path, request)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostJsonAsync(client, path, new { request.requestKey, expectedRevision = state.Revision - 1 })).StatusCode);
        var created = await PostJsonAsync(client, path, request);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var dto = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = dto.GetProperty("project").GetProperty("projectId").GetGuid();
        Assert.NotEqual(report.Id, id);
        var copy = (await store.LoadAsync(id, default))!;
        Assert.Equal(JsonSerializer.Serialize(state.Request), JsonSerializer.Serialize(copy.Request with { RequestKey = state.RequestKey }));
        Assert.Equal(AcademicProjectState.Running, copy.State);
        Assert.Equal(0, copy.Revision);
        Assert.Null(copy.Plan);
        Assert.Null(copy.ReportJobId);
        Assert.Empty(copy.Sources);
        Assert.Empty(copy.Evidence);
        Assert.Empty(copy.Chapters);
        Assert.Empty(copy.Approvals);
        Assert.Empty(copy.Budget);
        Assert.Equal(HttpStatusCode.NotFound, (await peer.GetAsync($"/api/academic-projects/{id}")).StatusCode);
        var replay = await PostJsonAsync(client, path, request);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(id, (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("project").GetProperty("projectId").GetGuid());
        var proposalRequest = new { requestKey = Guid.NewGuid(), expectedRevision = state.Revision,
            deliverable = "ResearchProposal", plannedMethods = "Interview market access teams.", researchRationale = "Investigate a local evidence gap." };
        var proposalReply = await PostJsonAsync(client, path, proposalRequest);
        Assert.Equal(HttpStatusCode.Created, proposalReply.StatusCode);
        var proposalId = (await proposalReply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("project").GetProperty("projectId").GetGuid();
        var proposalPath = $"/api/academic-projects/{proposalId}";
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(client, proposalPath + "/run", new { })).StatusCode);
        var proposal = await client.GetFromJsonAsync<JsonElement>(proposalPath);
        Assert.Equal("ResearchProposal", proposal.GetProperty("plan").GetProperty("deliverable").GetString());
        Assert.Equal(proposalRequest.researchRationale, proposal.GetProperty("researchRationale").GetString());
        Assert.Equal(proposalRequest.plannedMethods, proposal.GetProperty("plannedMethods").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await PostJsonAsync(client, path, proposalRequest with { deliverable = "EvidenceReview" })).StatusCode);
        Assert.Equal(original, AcademicWorkflowSerialization.Serialize((await store.LoadAsync(state.ProjectId, default))!));
        Assert.Equal(report.ResultJson, await db.GenerationJobs.AsNoTracking().Where(j => j.Id == report.Id).Select(j => j.ResultJson).SingleAsync());
    }

    private static AcademicWorkflowSnapshot SourceReviewFixture(Guid workspaceId, Guid owner, int sourceLimit = 1)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var state = new AcademicWorkflowSnapshot
        {
            ProjectId = id, WorkspaceId = workspaceId, CreatedByUserId = owner, CreatedAtUtc = now,
            RequestKey = id.ToString(), Request = AcademicWorkflowFixtures.Request(id.ToString()) with
                { WorkspaceId = workspaceId, MaxDiscoverySources = sourceLimit },
            Plan = AcademicWorkflowFixtures.Plan(), Revision = 8, State = AcademicProjectState.AwaitingApproval,
            Sources = [AcademicWorkflowFixtures.Sources()[0]],
            Screening = [AcademicWorkflowFixtures.Screening()[0]], Evidence = [AcademicWorkflowFixtures.Evidence()[0]],
            Themes = AcademicWorkflowFixtures.Themes(),
            PendingApproval = new AcademicPendingApproval
            {
                Kind = AcademicApprovalKind.Synthesis, Stage = AcademicStage.Synthesize, CheckpointRevision = 8,
                ApprovalKey = "old-synthesis", RequestedAtUtc = now,
            },
            Approvals = [new AcademicApprovalRecord
            {
                ApprovalKey = "approved-plan", Kind = AcademicApprovalKind.Plan, CheckpointRevision = 2,
                Decision = AcademicApprovalDecision.Approved, DecidedByUserId = owner, DecidedAtUtc = now,
            }],
        };
        state.Stage(AcademicStage.Plan).OutputCheckpointRevision = 2;
        foreach (var record in state.Stages.Where(r => r.Stage <= AcademicStage.Synthesize))
            record.State = AcademicStageState.Completed;
        return state;
    }
}
