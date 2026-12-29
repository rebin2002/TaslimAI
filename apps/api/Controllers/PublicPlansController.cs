using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Contracts;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

[ApiController]
[Route("api/public/plans")]
public sealed class PublicPlansController(TaslimDbContext db) : ControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<BillingPlanDto[]> List(CancellationToken cancellationToken) =>
        db.Plans.AsNoTracking().Where(plan => plan.IsActive)
            .OrderBy(plan => plan.SortOrder).ThenBy(plan => plan.Code)
            .Select(plan => new BillingPlanDto(plan.Code, plan.Name, plan.MonthlyPriceUsd, plan.MonthlyCreditAllowance, plan.Currency))
            .ToArrayAsync(cancellationToken);
}
