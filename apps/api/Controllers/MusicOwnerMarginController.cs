using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.Authorization;
using Taslim.Api.Infrastructure;
using Taslim.Api.Music;
namespace Taslim.Api.Controllers;

[ApiController]
[Authorize(Policy = AdminPolicies.PlatformOwnerMusicMargin)]
[Route("api/admin/owner/music-margin")]
public sealed class MusicOwnerMarginController(IMusicOwnerMarginService margins) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<MusicOwnerMarginResponse>> Get(CancellationToken cancellationToken)
    {
        var minimumMarginPercent = await margins.GetMinimumMarginPercentAsync(cancellationToken);
        return Ok(new MusicOwnerMarginResponse(minimumMarginPercent));
    }

    [HttpPut]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public async Task<ActionResult<MusicOwnerMarginResponse>> Put(
        [FromBody] UpdateMusicOwnerMarginRequest request,
        CancellationToken cancellationToken)
    {
        var actorText = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(actorText, out var actorUserId)) return Unauthorized();

        var result = await margins.UpdateMinimumMarginPercentAsync(
            actorUserId,
            request.MinimumMarginPercent!.Value,
            request.ExpectedMarginPercent!.Value,
            HttpContext.TraceIdentifier,
            cancellationToken);
        var response = new MusicOwnerMarginResponse(result.MinimumMarginPercent);
        return result.Updated ? Ok(response) : Conflict(response);
    }
}

public sealed record MusicOwnerMarginResponse(decimal MinimumMarginPercent);

public sealed class UpdateMusicOwnerMarginRequest
{
    [Required]
    [Range(typeof(decimal), "0", "100")]
    public decimal? MinimumMarginPercent { get; init; }

    [Required]
    [Range(typeof(decimal), "0", "100")]
    public decimal? ExpectedMarginPercent { get; init; }
}
