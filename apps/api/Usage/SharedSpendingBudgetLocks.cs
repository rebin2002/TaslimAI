using Microsoft.EntityFrameworkCore;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

/// <summary>
/// Takes the durable scope-row locks used while admitting a Chat reservation. Keep this sequence
/// aligned with the generation admission path: user, workspace, then project. The transaction must
/// remain open through exposure reads and the pending usage insert.
/// </summary>
public static class SharedSpendingBudgetLocks
{
    public static async Task AcquireChatAdmissionAsync(
        TaslimDbContext db,
        Guid userId,
        Guid workspaceId,
        Guid? projectId,
        GenerationBudgetOptions generationBudget,
        IUsageCostControl usageCostControl,
        CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Chat spending admission locks require an active database transaction.");

        var hasUserCeiling = generationBudget.Enabled
            && (generationBudget.UserEstimatedCostCeilingUsd.HasValue || generationBudget.UserInternalSafetyCeilingUsd.HasValue);
        if (hasUserCeiling)
        {
            var locked = await db.Users
                .Where(user => user.Id == userId)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.UpdatedAt, user => user.UpdatedAt), cancellationToken);
            if (locked != 1) throw new InvalidOperationException("The Chat spending user could not be locked for admission.");
        }

        var hasGenerationWorkspaceCeiling = generationBudget.Enabled && generationBudget.WorkspaceInternalSafetyCeilingUsd.HasValue;
        if (hasGenerationWorkspaceCeiling || usageCostControl.HasWorkspaceSpendCeilings)
        {
            var locked = await db.Workspaces
                .Where(workspace => workspace.Id == workspaceId)
                .ExecuteUpdateAsync(update => update.SetProperty(workspace => workspace.UpdatedAt, workspace => workspace.UpdatedAt), cancellationToken);
            if (locked != 1) throw new InvalidOperationException("The Chat spending workspace could not be locked for admission.");
        }

        if (generationBudget.Enabled && generationBudget.ProjectEstimatedCostCeilingUsd.HasValue && projectId.HasValue)
        {
            var locked = await db.Projects
                .Where(project => project.Id == projectId.Value && project.WorkspaceId == workspaceId)
                .ExecuteUpdateAsync(update => update.SetProperty(project => project.UpdatedAt, project => project.UpdatedAt), cancellationToken);
            if (locked != 1) throw new InvalidOperationException("The Chat spending project could not be locked for admission.");
        }
    }
}
