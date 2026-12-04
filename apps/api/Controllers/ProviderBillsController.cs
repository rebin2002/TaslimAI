using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.Authorization;
using Taslim.Api.Finance;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize(Policy = FinancePolicies.View)]
[Route("api/admin/finance/provider-bills")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ProviderBillsController(ProviderBillService bills, ProviderBillUsageService usage, FinanceAccessService access) : ControllerBase
{
    private Guid Actor => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet]
    public async Task<IActionResult> List(int page = 1, int pageSize = 25, CancellationToken ct = default)
    {
        var capabilities = await access.GetCapabilitiesAsync(Actor, ct);
        if (!capabilities.CanView) return Forbid();
        return await ResultAsync(async () =>
        {
            var (rows, total) = await bills.ListAsync(page, pageSize, ct);
            return new { capabilities, bills = rows, totalCount = total };
        });
    }

    [HttpGet("scopes")]
    public Task<IActionResult> Scopes(CancellationToken ct) => ResultAsync(() => usage.ListScopesAsync(ct));

    [HttpGet("{id:guid}")]
    public Task<IActionResult> Get(Guid id, CancellationToken ct) => ResultAsync(() => bills.GetAsync(id, ct));

    [HttpGet("{id:guid}/evidence")]
    public Task<IActionResult> Evidence(Guid id, int page = 1, int pageSize = 25, CancellationToken ct = default) =>
        ResultAsync(() => bills.EvidenceAsync(id, page, pageSize, ct));

    [HttpGet("{id:guid}/breakdown")]
    public Task<IActionResult> Breakdown(Guid id, int page = 1, int pageSize = 25, CancellationToken ct = default) =>
        ResultAsync(() => bills.BreakdownAsync(id, page, pageSize, ct));

    [HttpPost]
    [Authorize(Policy = FinancePolicies.Reconcile), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Create(ProviderBillRequest request, CancellationToken ct) =>
        ResultAsync(() => bills.CreateAsync(request, Actor, ct));

    [HttpPost("{id:guid}/refresh")]
    [Authorize(Policy = FinancePolicies.Reconcile), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Refresh(Guid id, ProviderBillRevision request, CancellationToken ct) =>
        ResultAsync(() => bills.RefreshAsync(id, request.Revision, ct));

    [HttpPost("{id:guid}/resolve")]
    [Authorize(Policy = FinancePolicies.Reconcile), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Resolve(Guid id, ProviderBillReviewRequest request, CancellationToken ct) =>
        ResultAsync(() => bills.ResolveAsync(id, request, Actor, ct));

    [HttpPost("{id:guid}/void")]
    [Authorize(Policy = FinancePolicies.Reconcile), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Void(Guid id, ProviderBillReviewRequest request, CancellationToken ct) =>
        ResultAsync(() => bills.VoidAsync(id, request, Actor, ct));

    private async Task<IActionResult> ResultAsync<T>(Func<Task<T>> action)
    {
        try { return Ok(await action()); }
        catch (FinanceWorkflowException e)
        {
            return StatusCode(e.StatusCode, new { error = new { code = e.Code, message = e.Message } });
        }
    }
}
