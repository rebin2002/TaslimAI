using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.Authorization;
using Taslim.Api.Finance;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.Controllers;

[ApiController]
[Route("api/admin/finance/settlements")]
[Authorize(Policy = FinancePolicies.View)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WaylSettlementsController(WaylSettlementService settlements) : ControllerBase
{
    private Guid Actor => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet]
    public Task<IActionResult> List(int page = 1, int pageSize = 25, CancellationToken ct = default) =>
        Respond(() => settlements.ListAsync(page, pageSize, ct));

    [HttpGet("candidates")]
    public Task<IActionResult> Candidates([FromQuery] string kind, [FromQuery] DateOnly payoutDate,
        int page = 1, int pageSize = 25, CancellationToken ct = default) =>
        Respond(() => settlements.CandidatesAsync(kind, payoutDate, page, pageSize, ct));

    [HttpGet("{id:guid}")]
    public Task<IActionResult> Detail(Guid id, CancellationToken ct) =>
        Respond(() => settlements.GetAsync(id, ct));

    [HttpPost]
    [Authorize(Policy = FinancePolicies.Reconcile), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Create(WaylSettlementCreateRequest request, CancellationToken ct) =>
        Respond(() => settlements.CreateAsync(request, Actor, ct));

    [HttpPost("{id:guid}/bank")]
    [Authorize(Policy = FinancePolicies.Reconcile), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> MatchBank(Guid id, WaylSettlementBankRequest request, CancellationToken ct) =>
        Respond(() => settlements.BankAsync(id, request, Actor, ct));

    [HttpPost("{id:guid}/void")]
    [Authorize(Policy = FinancePolicies.Reconcile), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Void(Guid id, WaylSettlementVoidRequest request, CancellationToken ct) =>
        Respond(() => settlements.VoidAsync(id, request, Actor, ct));

    private async Task<IActionResult> Respond<T>(Func<Task<T>> action)
    {
        try { return Ok(await action()); }
        catch (FinanceWorkflowException ex)
        {
            return StatusCode(ex.StatusCode, new { error = new { code = ex.Code, message = ex.Message } });
        }
    }
}
