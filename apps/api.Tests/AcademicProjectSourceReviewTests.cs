using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public partial class AcademicProjectsApiTests
{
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
        var citation = state.Sources[0] with { SourceId = "S000000000001", AccessLevel = AcademicAccessLevel.Abstract };
        state.Sources = [citation, AcademicWorkflowFixtures.Sources()[1] with
        {
            ReviewedPdf = new(Guid.NewGuid(), "private-paper.pdf", 2, "A private passage."),
            AccessLevel = AcademicAccessLevel.FullText,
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
