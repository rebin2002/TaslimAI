using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Authorization;

public sealed class WorkspaceAccessService(TaslimDbContext db)
{
    public Task<bool> IsMemberAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default) =>
        ActiveMemberships(userId, workspaceId).AnyAsync(cancellationToken);

    public Task<WorkspaceMember?> GetMembershipAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default) =>
        ActiveMemberships(userId, workspaceId).FirstOrDefaultAsync(cancellationToken);

    public async Task<bool> IsSessionMemberAsync(Guid userId, Guid workspaceId, string? sessionStamp, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionStamp)) return false;
        var currentStamp = await ActiveMemberships(userId, workspaceId)
            .Where(member => member.User.IsActive)
            .Select(member => member.User.SecurityStamp)
            .SingleOrDefaultAsync(cancellationToken);
        return string.Equals(currentStamp, sessionStamp, StringComparison.Ordinal);
    }

    private IQueryable<WorkspaceMember> ActiveMemberships(Guid userId, Guid workspaceId) =>
        db.WorkspaceMembers.AsNoTracking().Where(member =>
            member.UserId == userId && member.WorkspaceId == workspaceId && !member.Workspace.IsArchived);
}
