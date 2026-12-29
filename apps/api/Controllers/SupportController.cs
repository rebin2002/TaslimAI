using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Domain;
using Taslim.Api.Notifications;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/support")]
public sealed class SupportController(TaslimDbContext db, IOptions<ConfiguredPlatformOwnerOptions> owner) : ControllerBase
{
    public sealed record SupportRequest(string Topic);

    // Only the configured platform owner receives the request, in their personal inbox.
    // No sender-supplied destination, URL, email address, error log or project contents.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestHelp(SupportRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var sender)) return Unauthorized();
        if (request.Topic is not ("Movie Studio" or "Billing" or "Product Ad" or "Account" or "Other")) return BadRequest();
        if (!Guid.TryParse(owner.Value.SubjectId, out var recipient) || recipient == Guid.Empty) return StatusCode(503);
        var inbox = await db.Workspaces.AsNoTracking()
            .Where(w => !w.IsArchived && w.Type == WorkspaceType.Personal &&
                w.Members.Any(m => m.UserId == recipient && m.Role == WorkspaceRole.Owner))
            .OrderBy(w => w.CreatedAt).Select(w => (Guid?)w.Id).FirstOrDefaultAsync(cancellationToken);
        if (inbox is null) return StatusCode(503);
        var account = await db.Users.AsNoTracking().Where(u => u.Id == sender)
            .Select(u => new { u.Email, u.EmailConfirmed }).SingleOrDefaultAsync(cancellationToken);
        if (account is null) return Unauthorized();
        var contact = account.EmailConfirmed && account.Email is {Length: > 0 and <= 130} ? account.Email : sender.ToString("D");
        var now = DateTime.UtcNow;
        var key = $"support:{sender:N}:{request.Topic}:{now:yyyyMMdd}";
        Task<bool> AlreadyReceived() => db.Notifications.AsNoTracking()
            .AnyAsync(n => n.UserId == recipient && n.DeduplicationKey == key, cancellationToken);
        if (!await AlreadyReceived())
        {
            db.Notifications.Add(new Notification
            {
                Id = Guid.NewGuid(), WorkspaceId = inbox.Value, UserId = recipient, Type = "support.request",
                DeduplicationKey = key, ResourceTitle = $"{request.Topic} · {contact}", CreatedAt = now
            });
            try { await db.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateException)
            {
                if (!await AlreadyReceived()) throw;
            }
        }
        return Ok(new { received = true });
    }
}
