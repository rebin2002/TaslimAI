using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Persistence;

namespace Taslim.Api.Payments;

public sealed class WaylPlanPrices
{
    public Dictionary<string, WaylPlanPrice> Plans { get; set; } = new(StringComparer.Ordinal);
}

public sealed class WaylPlanPrice
{
    public decimal CatalogUsd { get; set; }
    public long IncludedCredits { get; set; }
    public int AmountIqd { get; set; }
    public DateTimeOffset ValidFrom { get; set; }
    public DateTimeOffset ValidUntil { get; set; }
}

// No implicit FX conversion. Reject a stale approval after a catalog change.
public sealed class WaylPlanPricing(TaslimDbContext db, IOptions<WaylPlanPrices> options, TimeProvider clock)
    : IWaylIqdPriceCalculator
{
    public async ValueTask<int> CalculateTotalIqdAsync(string planCode, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        if (planCode is not ("pro" or "ultra" or "mega" or "business") ||
            !options.Value.Plans.TryGetValue(planCode, out var quote) || quote is null ||
            quote.AmountIqd <= 0 || quote.CatalogUsd <= 0 || quote.IncludedCredits <= 0 ||
            quote.ValidFrom == default || now < quote.ValidFrom || now >= quote.ValidUntil)
            throw new InvalidOperationException("No current approved IQD price for this plan.");
        var matches = await db.Plans.AsNoTracking().AnyAsync(p => p.Code == planCode && p.IsActive &&
            p.Currency == "USD" && p.MonthlyPriceUsd == quote.CatalogUsd &&
            p.MonthlyCreditAllowance == quote.IncludedCredits, cancellationToken);
        if (!matches) throw new InvalidOperationException("The plan has changed since IQD price approval.");
        return quote.AmountIqd;
    }
}
