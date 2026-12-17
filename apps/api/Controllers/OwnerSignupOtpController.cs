using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Infrastructure;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Taslim.Api.Registration;

namespace Taslim.Api.Controllers;

public sealed record UpdateSignupOtpLimit(Guid? Revision, int DailyLimit, int ExpectedLimit);

[ApiController]
[Authorize(Policy = AdminPolicies.OwnerRegistration)]
[Route("api/admin/owner/signup-otp")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[EnableRateLimiting(RateLimiting.OwnerRegistration)]
public sealed class OwnerSignupOtpController(TaslimDbContext db, TimeProvider clock,
    IOptions<PhoneRegistrationOptions> options) : ControllerBase
{
    private const string ChangeAction = "update_signup_otp_limit";

    [HttpGet]
    public async Task<IActionResult> Read(CancellationToken ct)
    {
        var row = await db.SignupOtpLimits.AsNoTracking().SingleOrDefaultAsync(ct);
        return await Overview(row, ct);
    }

    private async Task<IActionResult> Overview(SignupOtpLimit? row, CancellationToken ct)
    {
        var dailyLimit = row?.DailyLimit ?? options.Value.DailySendLimit;
        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-1);
        var used = await db.SignupChallenges.CountAsync(x => x.CreatedAt > cutoff, ct);
        var history = await db.AdminOperationAuditEvents.AsNoTracking()
            .Where(x => x.Action == ChangeAction && x.Outcome == AdminOperationOutcomes.Succeeded)
            .OrderByDescending(x => x.CreatedAt).Take(5)
            .Select(x => new { x.CreatedAt, x.BeforeState, x.AfterState }).ToListAsync(ct);
        return Ok(new
        {
            dailyLimit, used, remaining = options.Value.Ready ? Math.Max(0, dailyLimit - used) : 0,
            revision = row?.Revision ?? Guid.Empty, enabled = options.Value.Ready, history
        });
    }

    [HttpPut]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Update(UpdateSignupOtpLimit change, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Unauthorized();
        if (change.Revision is null || change.DailyLimit < 1 || change.ExpectedLimit < 1) return BadRequest();
        if (!options.Value.Ready) return Conflict();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await PhoneRegistration.LockAsync(db, ct);
        var row = await db.SignupOtpLimits.SingleOrDefaultAsync(ct);
        var before = row?.DailyLimit ?? options.Value.DailySendLimit;
        if ((row?.Revision ?? Guid.Empty) != change.Revision || before != change.ExpectedLimit) return Conflict();
        if (before != change.DailyLimit)
        {
            if (row is null)
            {
                row = new SignupOtpLimit();
                db.SignupOtpLimits.Add(row);
            }
            row.Revision = Guid.NewGuid();
            row.DailyLimit = change.DailyLimit;
            db.AdminOperationAuditEvents.Add(new()
            {
                Id = Guid.NewGuid(), ActorUserId = actor, TargetId = row.Revision, Action = ChangeAction,
                TargetType = "signup_otp", Outcome = AdminOperationOutcomes.Succeeded,
                BeforeState = before.ToString(CultureInfo.InvariantCulture),
                AfterState = change.DailyLimit.ToString(CultureInfo.InvariantCulture),
                CreatedAt = clock.GetUtcNow().UtcDateTime
            });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Conflict(); }
        }
        var result = await Overview(row, ct);
        await tx.CommitAsync(ct);
        return result;
    }
}
