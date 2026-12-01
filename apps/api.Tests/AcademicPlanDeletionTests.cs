using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.AcademicIntegration.Persistence;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public partial class AcademicProjectsApiTests
{
    private const string DeletionQuestion = "How do students select source material?";

    private async Task<Guid> CreateDeletionFixture(HttpClient client, Guid workspaceId, string key)
    {
        using var response = await PostCreateAsync(client, workspaceId,
            new { researchQuestion = DeletionQuestion, discipline = "Education", requestKey = key });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("project").GetProperty("projectId").GetGuid();
    }

    private async Task<HttpResponseMessage> DeletePlan(HttpClient client, Guid id, long revision)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/academic-projects/{id}?expectedRevision={revision}");
        return await SendWithCsrfAsync(client, request);
    }

    [Fact]
    public async Task Delete_plan_removes_only_selected_copy_and_fences_retries_and_late_writers()
    {
        var (owner, workspaceId) = await RegisterAsync();
        var key = Guid.NewGuid().ToString("N");
        var id = await CreateDeletionFixture(owner, workspaceId, key);
        var sibling = await CreateDeletionFixture(owner, workspaceId, Guid.NewGuid().ToString("N"));
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        var staleWriter = (await store.LoadAsync(id, default))!;
        var path = $"/api/academic-projects/{id}";
        var listPath = $"/api/workspaces/{workspaceId}/academic-projects";

        using var missingCsrf = await owner.DeleteAsync(path + "?expectedRevision=0");
        Assert.Equal(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
        using var missingRevision = await SendWithCsrfAsync(owner, new HttpRequestMessage(HttpMethod.Delete, path));
        Assert.Equal(HttpStatusCode.BadRequest, missingRevision.StatusCode);
        using var stale = await DeletePlan(owner, id, 1);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("ACADEMIC_DELETE_CONFLICT", await stale.Content.ReadAsStringAsync());
        var original = await owner.GetFromJsonAsync<JsonElement[]>(listPath);
        Assert.Equal(2, original!.Length);
        Assert.All(original, plan =>
        {
            Assert.True(plan.GetProperty("canDelete").GetBoolean());
            Assert.Equal(DeletionQuestion, plan.GetProperty("researchQuestion").GetString());
        });

        using var deleted = await DeletePlan(owner, id, staleWriter.Revision);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var retried = await DeletePlan(owner, id, staleWriter.Revision);
        Assert.Equal(HttpStatusCode.NotFound, retried.StatusCode);
        foreach (var route in new[] { "", "/checkpoints", "/evidence-matrix", "/manuscript" })
        {
            using var reopen = await owner.GetAsync(path + route);
            Assert.Equal(HttpStatusCode.NotFound, reopen.StatusCode);
        }
        using var run = await PostJsonAsync(owner, path + "/run", new { });
        Assert.Equal(HttpStatusCode.NotFound, run.StatusCode);

        staleWriter.Revision++;
        var commit = await store.TryCommitAsync(staleWriter, staleWriter.Revision - 1, $"late-{id:N}", default);
        Assert.Equal(AcademicCommitStatus.RevisionConflict, commit.Status);
        using var replay = await PostCreateAsync(owner, workspaceId,
            new { researchQuestion = DeletionQuestion, discipline = "Education", requestKey = key });
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Contains("STATE_STORE_CONFLICT", await replay.Content.ReadAsStringAsync());
        using var list = await owner.GetAsync(listPath + "?pageSize=1");
        Assert.Equal("1", Assert.Single(list.Headers.GetValues("X-Total-Count")));
        var only = Assert.Single((await list.Content.ReadFromJsonAsync<JsonElement[]>())!);
        Assert.Equal(sibling, only.GetProperty("projectId").GetGuid());
        Assert.Equal(DeletionQuestion, only.GetProperty("researchQuestion").GetString());
    }

    [Fact]
    public async Task Delete_plan_requires_current_membership_and_project_authorship()
    {
        var (owner, workspaceId) = await RegisterAsync();
        var (peer, peerWorkspace) = await RegisterAsync();
        var id = await CreateDeletionFixture(owner, workspaceId, Guid.NewGuid().ToString("N"));
        using var foreignPlan = await DeletePlan(peer, id, 0);
        using var unknownPlan = await DeletePlan(peer, Guid.NewGuid(), 0);
        Assert.Equal(HttpStatusCode.NotFound, foreignPlan.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownPlan.StatusCode);
        var missingError = (await unknownPlan.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal(missingError.GetRawText(), (await foreignPlan.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetRawText());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var peerId = await db.WorkspaceMembers.Where(m => m.WorkspaceId == peerWorkspace).Select(m => m.UserId).SingleAsync();
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = peerId, Role = WorkspaceRole.Admin, JoinedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var listPath = $"/api/workspaces/{workspaceId}/academic-projects";
        var peerList = await peer.GetFromJsonAsync<JsonElement[]>(listPath);
        Assert.False(Assert.Single(peerList!).GetProperty("canDelete").GetBoolean());
        var detail = await peer.GetFromJsonAsync<JsonElement>($"/api/academic-projects/{id}");
        Assert.False(detail.GetProperty("project").GetProperty("canDelete").GetBoolean());
        using var peerDelete = await DeletePlan(peer, id, 0);
        Assert.Equal(HttpStatusCode.NotFound, peerDelete.StatusCode);

        await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId && m.UserId != peerId).ExecuteDeleteAsync();
        using var revoked = await DeletePlan(owner, id, 0);
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        Assert.NotNull(await db.Set<AcademicWorkflowProjectEntity>().AsNoTracking().SingleOrDefaultAsync(p => p.ProjectId == id));
    }

    [Fact]
    public async Task Delete_plan_does_not_offer_a_malformed_legacy_row_or_hide_its_healthy_sibling()
    {
        var (owner, workspaceId) = await RegisterAsync();
        var malformed = await CreateDeletionFixture(owner, workspaceId, Guid.NewGuid().ToString("N"));
        var healthy = await CreateDeletionFixture(owner, workspaceId, Guid.NewGuid().ToString("N"));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var row = await db.Set<AcademicWorkflowProjectEntity>().SingleAsync(item => item.ProjectId == malformed);
        var stored = JsonNode.Parse(row.SnapshotJson)!.AsObject();
        stored["approvals"] = null;
        row.SnapshotJson = stored.ToJsonString();
        await db.SaveChangesAsync();

        var list = await owner.GetFromJsonAsync<JsonElement[]>($"/api/workspaces/{workspaceId}/academic-projects");
        Assert.NotNull(list);
        Assert.True(list.Single(entry => entry.GetProperty("projectId").GetGuid() == healthy).GetProperty("canDelete").GetBoolean());
        Assert.False(list.Single(entry => entry.GetProperty("projectId").GetGuid() == malformed).GetProperty("canDelete").GetBoolean());
        using var refused = await DeletePlan(owner, malformed, 0);
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
    }

    [Theory]
    [InlineData(WorkspaceType.Personal, false, true)]
    [InlineData(WorkspaceType.Business, false, false)]
    [InlineData(WorkspaceType.Business, true, true)]
    public async Task Delete_plan_recognizes_legacy_approval_and_uses_personal_owner_only_without_provenance(
        WorkspaceType type, bool hasApproval, bool canDelete)
    {
        var (owner, workspaceId) = await RegisterAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(u => u.SetProperty(w => w.Type, type));
        var user = await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId).Select(m => m.UserId).SingleAsync();
        var brief = AcademicWorkflowFixtures.Request(Guid.NewGuid().ToString("N")) with { WorkspaceId = workspaceId };
        var plan = new AcademicWorkflowSnapshot
        {
            WorkspaceId = workspaceId, ProjectId = Guid.NewGuid(), CreatedAtUtc = DateTime.UtcNow, Request = brief, RequestKey = brief.RequestKey,
        };
        if (hasApproval) plan.Approvals.Add(new AcademicApprovalRecord
        {
            Kind = AcademicApprovalKind.Plan, CheckpointRevision = 0, ApprovalKey = "legacy-approval",
            Decision = AcademicApprovalDecision.Approved, DecidedByUserId = user, DecidedAtUtc = plan.CreatedAtUtc,
        });
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        Assert.True(await store.TryCreateAsync(plan, default));
        var list = await owner.GetFromJsonAsync<JsonElement[]>($"/api/workspaces/{workspaceId}/academic-projects");
        Assert.Equal(canDelete, Assert.Single(list!).GetProperty("canDelete").GetBoolean());
        using var result = await DeletePlan(owner, plan.ProjectId, 0);
        Assert.Equal(canDelete ? HttpStatusCode.NoContent : HttpStatusCode.NotFound, result.StatusCode);
    }

    [Theory]
    [InlineData(UsageTransactionStatus.Completed)]
    [InlineData(UsageTransactionStatus.Pending)]
    public async Task Delete_plan_preserves_usage_after_the_call_settles_or_the_worker_times_out(UsageTransactionStatus outcome)
    {
        var (owner, workspaceId) = await RegisterAsync();
        var id = await CreateDeletionFixture(owner, workspaceId, Guid.NewGuid().ToString("N"));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var user = await db.WorkspaceMembers.Where(member => member.WorkspaceId == workspaceId)
            .Select(member => member.UserId).SingleAsync();
        var receipt = new UsageTransaction
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = user, Feature = UsageFeature.Research,
            RequestId = $"acdraft:{id:N}:{Guid.NewGuid():N}", Status = UsageTransactionStatus.Pending, CreatedAt = DateTime.UtcNow,
        };
        db.UsageTransactions.Add(receipt);
        await db.SaveChangesAsync();
        using var pending = await DeletePlan(owner, id, 0);
        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        Assert.Contains("ACADEMIC_DELETE_BUSY", await pending.Content.ReadAsStringAsync());

        receipt.Status = outcome;
        if (outcome == UsageTransactionStatus.Pending) receipt.CreatedAt = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();
        using var settled = await DeletePlan(owner, id, 0);
        Assert.Equal(HttpStatusCode.NoContent, settled.StatusCode);
        Assert.Equal(outcome, await db.UsageTransactions.AsNoTracking()
            .Where(row => row.Id == receipt.Id).Select(row => row.Status).SingleAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_plan_rejects_a_live_stage_attempt_until_it_finishes(bool hasAttemptToken)
    {
        var (owner, workspaceId) = await RegisterAsync();
        var id = await CreateDeletionFixture(owner, workspaceId, Guid.NewGuid().ToString("N"));
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        var state = (await store.LoadAsync(id, default))!;
        var stage = state.Stages.Single(entry => entry.Stage == AcademicStage.Plan);
        stage.State = AcademicStageState.Running;
        var token = Guid.NewGuid();
        if (hasAttemptToken)
        {
            state.ActiveAttempt = new AcademicLiveAttempt
            {
                AttemptId = token, OwnerId = Guid.NewGuid(), Stage = AcademicStage.Plan, Attempt = 1, StartedAtUtc = DateTime.UtcNow,
            };
        }
        state.Revision = 1;
        Assert.Equal(AcademicCommitStatus.Committed, (await store.TryCommitAsync(state, 0, $"started-{id:N}", default)).Status);
        using var busy = await DeletePlan(owner, id, 1);
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Contains("ACADEMIC_DELETE_BUSY", await busy.Content.ReadAsStringAsync());

        state.ActiveAttempt = null;
        stage.State = AcademicStageState.Completed;
        state.Revision = 2;
        var committed = await store.TryRecoverAttemptAsync(state, 1, $"finished-{id:N}", hasAttemptToken ? token : null, default);
        Assert.Equal(AcademicCommitStatus.Committed, committed.Status);
        using var done = await DeletePlan(owner, id, 2);
        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
    }
}
