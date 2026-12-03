using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Music;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize(Policy = AdminPolicies.PlatformOwnerMusicMargin)]
[Route("api/admin/owner/music-margin/audit")]
public sealed class MusicOwnerAccountingAuditController(
    IMusicOwnerAccountingAuditService audit) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<MusicOwnerAccountingAuditResponse>> Get(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize is < 1 or > 100)
            return BadRequest(new { error = new { code = "MUSIC_ACCOUNTING_AUDIT_PAGINATION_INVALID", message = "Choose a page of at least one and a page size from 1 to 100." } });
        return Ok(await audit.GetAsync(page, pageSize, cancellationToken));
    }
}
