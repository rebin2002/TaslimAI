using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.Authorization;
using Taslim.Api.Finance;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/admin/finance")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminFinanceController(FinanceAccessService access, PaymentFinanceService payments) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("capabilities")]
    public async Task<IActionResult> Capabilities(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return Forbid();
        return Ok(await access.GetCapabilitiesAsync(id, ct));
    }

    [HttpGet("payments")]
    [Authorize(Policy = FinancePolicies.View)]
    public async Task<IActionResult> Payments([FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery, Range(1, 100)] int pageSize = 25, CancellationToken ct = default)
    {
        if (((long)page - 1) * pageSize > int.MaxValue)
            return BadRequest(Error("FINANCE_PAGE_OUT_OF_RANGE", "Choose a smaller page number."));
        var capabilities = await access.GetCapabilitiesAsync(ActorId, ct);
        if (!capabilities.CanView) return Forbid();
        return Ok(new
        {
            capabilities,
            payments = await payments.ListAsync(page, pageSize, ct),
        });
    }

    [HttpPost("payments/{id:guid}/draft")]
    [Authorize(Policy = FinancePolicies.Draft)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> CreateDraft(Guid id, [FromBody] FinanceDraftRequest request, CancellationToken ct) =>
        ChangePaymentAsync(() => payments.CreateDraftAsync(id, request, ActorId, ct));

    [HttpPost("payments/{id:guid}/reconcile")]
    [Authorize(Policy = FinancePolicies.Reconcile)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Reconcile(Guid id, [FromBody] FinancePayoutRequest request, CancellationToken ct) =>
        ChangePaymentAsync(() => payments.MatchPayoutAsync(id, request, ActorId, ct));

    [HttpGet("access")]
    [Authorize(Policy = FinancePolicies.ManageAccess)]
    public async Task<IActionResult> GetAccess([FromQuery, Required, EmailAddress, StringLength(256)] string email, CancellationToken ct)
    {
        var grant = await access.FindGrantAsync(email.Trim(), ct);
        return grant is null ? MissingUser() : Ok(grant);
    }

    [HttpPut("access/{userId:guid}")]
    [Authorize(Policy = FinancePolicies.ManageAccess)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public async Task<IActionResult> SetAccess(Guid userId, [FromBody] UpdateFinanceGrantRequest request, CancellationToken ct)
    {
        if (!request.CanView && (request.CanReconcile || request.CanCreateDrafts))
            return BadRequest(Error("FINANCE_VIEW_REQUIRED", "Grant view access before granting reconciliation or draft creation."));
        try
        {
            var grant = await access.SetGrantAsync(userId, ActorId, request.ToCapabilities(), request.Expected.ToCapabilities(), ct);
            return grant is null ? MissingUser() : Ok(grant);
        }
        catch (FinanceAccessConflictException ex)
        {
            return Conflict(Error(ex.Code, ex.Code switch
            {
                "FINANCE_OWNER_PROTECTED" => "The configured owner's access is managed separately.",
                "FINANCE_USER_INELIGIBLE" => "Only revocation is available for this account.",
                _ => "Access changed. Reload the user's permissions before saving.",
            }));
        }
    }

    private async Task<IActionResult> ChangePaymentAsync(Func<Task<FinancePaymentRow>> apply)
    {
        try
        {
            return Ok(await apply());
        }
        catch (FinanceWorkflowException ex)
        {
            return StatusCode(ex.StatusCode, Error(ex.Code, ex.Message));
        }
        catch (ErpNextDraftException ex)
        {
            var status = ex.Code switch
            {
                "erpnext_draft_conflict" => StatusCodes.Status409Conflict,
                "erpnext_invalid_payment" => StatusCodes.Status422UnprocessableEntity,
                _ => StatusCodes.Status503ServiceUnavailable,
            };
            return StatusCode(status, Error(ex.Code, ex.Message));
        }
    }

    private IActionResult MissingUser() =>
        NotFound(Error("FINANCE_USER_NOT_FOUND", "No eligible Taslim account was found."));

    private static object Error(string code, string message) => new { error = new { code, message } };
}

public class FinanceGrantPermissions
{
    [JsonRequired] public bool CanView { get; init; }
    [JsonRequired] public bool CanReconcile { get; init; }
    [JsonRequired] public bool CanCreateDrafts { get; init; }

    public FinanceCapabilities ToCapabilities() => new(CanView, CanReconcile, CanCreateDrafts, false);
}

public sealed class UpdateFinanceGrantRequest : FinanceGrantPermissions
{
    [Required, JsonRequired] public required FinanceGrantPermissions Expected { get; init; }
}
