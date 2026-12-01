using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.AcademicEvidence.Persistence;
using Taslim.Api.AcademicIntegration.Persistence;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.AcademicIntegration;

public sealed partial class AcademicProjectsController
{
    [HttpDelete("api/academic-projects/{projectId:guid}")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DeletePlan(Guid projectId, [FromQuery] long? expectedRevision, CancellationToken cancellationToken)
    {
        var (snapshot, failure) = await FencedLoadAsync(projectId, cancellationToken);
        if (failure is not null) return failure;
        var state = snapshot!;
        var userId = GetUserId();
        if (!await CanDeletePlanAsync(state, userId, cancellationToken)) return PlanNotFound();
        if (expectedRevision is null or < 0) return ApiResults.Validation(this, "The saved plan revision is required.");
        if (state.Revision != expectedRevision) return PlanDeleteConflict();
        if (state.ActiveAttempt is not null || state.Stages.Any(s => s.State == AcademicStageState.Running)) return PlanDeleteBusy();

        var workspaceId = state.WorkspaceId;
        var hasRecordedOwner = AcademicWorkflowReport.OwnerUserId(state).HasValue;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Keep the workspace-scoped intake key and cost accounting. Remove the entire brief,
        // manuscript, review notes and private passages together, fenced against concurrent edits.
        var accounting = JsonSerializer.Serialize(new { budget = state.Budget });
        var removed = await db.Set<AcademicWorkflowProjectEntity>().Where(p => p.ProjectId == projectId &&
                p.WorkspaceId == workspaceId && p.Revision == expectedRevision &&
                db.Set<WorkspaceMember>().Any(m => m.UserId == userId && m.WorkspaceId == p.WorkspaceId &&
                    !m.Workspace.IsArchived && (hasRecordedOwner || (m.Workspace.Type == WorkspaceType.Personal && m.Role == WorkspaceRole.Owner))))
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.State, AcademicWorkflowProjectEntity.DeletedState)
                .SetProperty(p => p.StateCode, (string?)null)
                .SetProperty(p => p.StateDetail, (string?)null)
                .SetProperty(p => p.SnapshotJson, accounting)
                .SetProperty(p => p.Revision, p => p.Revision + 1)
                .SetProperty(p => p.UpdatedAtUtc, DateTime.UtcNow), cancellationToken);
        if (removed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            var (latest, denied) = await FencedLoadAsync(projectId, cancellationToken);
            if (denied is not null) return denied;
            return await CanDeletePlanAsync(latest!, userId, cancellationToken) ? PlanDeleteConflict() : PlanNotFound();
        }

        // Draft admission takes the same project row lock before creating its usage receipt.
        // The drafting provider caps calls at five minutes. Allow another minute for settlement
        // without letting a receipt orphaned by a stopped worker permanently lock the plan.
        var draftPrefix = $"acdraft:{projectId:N}:";
        var activeSince = DateTime.UtcNow.AddMinutes(-6);
        if (await db.Set<UsageTransaction>().AnyAsync(r => r.WorkspaceId == workspaceId && r.Feature == UsageFeature.Research &&
                r.Status == UsageTransactionStatus.Pending && r.CreatedAt >= activeSince && r.RequestId.StartsWith(draftPrefix), cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return PlanDeleteBusy();
        }

        await db.Set<AcademicMatrixCellEntity>().Where(x => x.ProjectId == projectId && x.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
        await db.Set<AcademicMatrixFindingEntity>().Where(x => x.ProjectId == projectId && x.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
        // Source foreign keys cascade to the projected provenance, screening and passage rows.
        await db.Set<AcademicSourceEntity>().Where(x => x.ProjectId == projectId && x.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
        await db.Set<AcademicWorkflowCheckpointEntity>().Where(x => x.ProjectId == projectId && x.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    // Null means the caller is outside the workspace. Ownerless legacy briefs can only
    // be claimed in their owner's personal workspace, never through a team membership.
    private Task<bool?> PersonalOwnerMembershipAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken) =>
        db.Set<WorkspaceMember>().Where(m => m.UserId == userId && m.WorkspaceId == workspaceId && !m.Workspace.IsArchived)
            .Select(m => (bool?)(m.Workspace.Type == WorkspaceType.Personal && m.Role == WorkspaceRole.Owner))
            .SingleOrDefaultAsync(cancellationToken);

    private static bool HasReadablePlanOwnership(AcademicWorkflowSnapshot state) =>
        state.Request is not null && state.Approvals?.All(a => a is not null) == true && state.Sources?.All(s => s is not null) == true;

    // Null requests the personal-workspace fallback. A corrupted legacy history does
    // not establish that the plan has no owner or that its evidence is public.
    private static bool? RecordedPlanDeletePermission(AcademicWorkflowSnapshot state, Guid userId)
    {
        if (!HasReadablePlanOwnership(state)) return false;
        if (AcademicWorkflowReport.OwnerUserId(state) is Guid owner) return owner == userId;
        return state.HasPrivateSourceHistory ? false : null;
    }

    private async Task<bool> CanDeletePlanAsync(AcademicWorkflowSnapshot state, Guid userId, CancellationToken cancellationToken) =>
        RecordedPlanDeletePermission(state, userId) ?? (await PersonalOwnerMembershipAsync(state.WorkspaceId, userId, cancellationToken) == true);

    private IActionResult PlanNotFound() => ApiResults.Error(this, 404, "PROJECT_NOT_FOUND", "Project not found.");
    private IActionResult PlanDeleteConflict() => ApiResults.Error(this, 409, "ACADEMIC_DELETE_CONFLICT", "This saved plan changed. Reload it before deleting.");
    private IActionResult PlanDeleteBusy() => ApiResults.Error(this, 409, "ACADEMIC_DELETE_BUSY", "Work is running on this plan. Try again when it finishes.");
}
