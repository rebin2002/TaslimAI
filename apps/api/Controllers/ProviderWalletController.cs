using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.Authorization;
using Taslim.Api.Finance;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.Controllers;

[ApiController]
[Route("api/admin/finance/provider-wallet-statements")]
[Authorize(Policy = FinancePolicies.View)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ProviderWalletController(ProviderWalletService statements) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> List([FromQuery] string provider, [FromQuery] string accountKey, [FromQuery] int page = 1, CancellationToken ct = default) =>
        Respond(() => statements.ListAsync(provider, accountKey, page, ct));

    [HttpPost]
    [Authorize(Policy = FinancePolicies.Reconcile)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Record(ProviderWalletStatementInput request, CancellationToken ct) =>
        Respond(() => statements.SaveAsync(null, request, Actor(), ct));

    [HttpPut("{id:guid}")]
    [Authorize(Policy = FinancePolicies.Reconcile)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<IActionResult> Correct(Guid id, ProviderWalletStatementInput request, CancellationToken ct) =>
        Respond(() => statements.SaveAsync(id, request, Actor(), ct));

    private Guid Actor() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private async Task<IActionResult> Respond<T>(Func<Task<T>> operation)
    {
        try { return Ok(await operation()); }
        catch (FinanceWorkflowException ex)
        {
            return StatusCode(ex.StatusCode, new { error = new { code = ex.Code, message = ex.Message } });
        }
    }
}
