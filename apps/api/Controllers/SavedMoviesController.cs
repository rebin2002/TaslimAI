using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/workspaces/{workspaceId:guid}/movies")]
public sealed class SavedMoviesController(TaslimDbContext db, WorkspaceAccessService access) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(Guid workspaceId, CancellationToken cancellationToken)
    {
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (!await access.IsMemberAsync(userId, workspaceId, cancellationToken)) return Forbid();

        var memberships = await db.MovieTeamMembers.AsNoTracking()
            .Include(member => member.PermissionOverrides)
            .Where(member => member.UserId == userId && member.MovieProject.WorkspaceId == workspaceId)
            .OrderByDescending(member => member.MovieProject.UpdatedAt)
            .ThenBy(member => member.MovieProjectId)
            .Select(member => new
            {
                Member = member,
                Movie = new
                {
                    Id = member.MovieProjectId,
                    member.MovieProject.Title,
                    member.MovieProject.Mode,
                    member.MovieProject.DurationSeconds,
                },
            })
            .ToListAsync(cancellationToken);

        return Ok(memberships
            .Where(row => row.Member.IsProjectOwner || MovieCollaborationAccess.HasPermission(row.Member, MoviePermissions.View))
            .Select(row => row.Movie));
    }
}
