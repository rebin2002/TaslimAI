using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Billing;

public interface IBillingAccountService
{
    Task<BillingAccountDto> GetAccountAsync(Guid workspaceId, CancellationToken cancellationToken = default);
}

public sealed class BillingAccountService(TaslimDbContext db, IBillingProvisioningService provisioning, IOptions<BillingOptions> options) : IBillingAccountService
{
    private readonly BillingOptions settings = options.Value;

    public async Task<BillingAccountDto> GetAccountAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        await provisioning.EnsureProvisionedAsync(workspaceId, cancellationToken);
        var subscription = await db.Subscriptions.AsNoTracking()
            .Include(item => item.Plan)
            .Include(item => item.BillingPeriods)
            .Where(item => item.WorkspaceId == workspaceId)
            .OrderByDescending(item => item.CreatedAt)
            .FirstAsync(cancellationToken);
        var period = subscription.BillingPeriods
            .OrderByDescending(item => item.StartsAt)
            .First(item => item.StartsAt == subscription.CurrentPeriodStart);
        var entitlements = await db.CreditEntitlements.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && (!item.ExpiresAt.HasValue || item.ExpiresAt > DateTime.UtcNow))
            .ToListAsync(cancellationToken);
        var entitlementIds = entitlements.Select(item => item.Id).ToArray();
        // Visible history is the workspace's own durable ledger, so it answers a
        // different question from the balance queries below: which movements
        // were recorded, not which credits are still spendable. Filtering it by
        // entitlement expiry reused the balance rule for a display query and
        // made an aged-out allowance look like an account with no activity at
        // all, so Account > Billing showed "0 credits remaining" beside
        // "No transactions yet" even though the grant row was never deleted.
        var entries = await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Take(100)
            .ToListAsync(cancellationToken);
        // The UI history is intentionally capped, but balances are not. Using
        // the capped history for accounting silently made an active entitlement
        // look empty after its ledger grew past 100 entries.
        // Balances do honour expiry: credits whose entitlement has aged out are
        // no longer spendable, whether or not they remain visible in history.
        var directBalances = await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.CreditEntitlementId.HasValue && entitlementIds.Contains(item.CreditEntitlementId.Value))
            .GroupBy(item => item.CreditEntitlementId!.Value)
            .Select(group => new { EntitlementId = group.Key, Amount = group.Sum(item => item.Amount) })
            .ToListAsync(cancellationToken);
        var allocatedBalances = await db.CreditLedgerAllocations.AsNoTracking()
            .Where(item => entitlementIds.Contains(item.CreditEntitlementId) &&
                item.CreditLedgerEntry.WorkspaceId == workspaceId && item.CreditEntitlement.WorkspaceId == workspaceId)
            .GroupBy(item => item.CreditEntitlementId)
            .Select(group => new { EntitlementId = group.Key, Amount = group.Sum(item => item.Amount) })
            .ToListAsync(cancellationToken);
        var amountByEntitlement = new Dictionary<Guid, long>();
        foreach (var item in directBalances) amountByEntitlement[item.EntitlementId] = item.Amount;
        foreach (var item in allocatedBalances)
            amountByEntitlement[item.EntitlementId] = amountByEntitlement.GetValueOrDefault(item.EntitlementId) + item.Amount;
        var balanceByEntitlement = entitlements
            .Select(item => new EntitlementBalance(item.Id, amountByEntitlement.GetValueOrDefault(item.Id)))
            .ToList();
        var unallocatedMovements = await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && !item.CreditEntitlementId.HasValue &&
                !db.CreditLedgerAllocations.Any(allocation => allocation.CreditLedgerEntryId == item.Id))
            .Select(item => (long?)item.Amount)
            .SumAsync(cancellationToken) ?? 0L;
        var includedIds = entitlements.Where(item => item.Type == CreditEntitlementType.IncludedMonthly).Select(item => item.Id).ToHashSet();
        var purchasedIds = entitlements.Where(item => item.Type == CreditEntitlementType.Purchased).Select(item => item.Id).ToHashSet();
        var adjustmentIds = entitlements.Where(item => item.Type == CreditEntitlementType.AdministrativeCorrection).Select(item => item.Id).ToHashSet();
        var includedRemaining = balanceByEntitlement.Where(item => item.EntitlementId.HasValue && includedIds.Contains(item.EntitlementId.Value)).Sum(item => item.Amount);
        var purchasedRemaining = balanceByEntitlement.Where(item => item.EntitlementId.HasValue && purchasedIds.Contains(item.EntitlementId.Value)).Sum(item => item.Amount);
        var adjustmentBalance = balanceByEntitlement.Where(item => item.EntitlementId.HasValue && adjustmentIds.Contains(item.EntitlementId.Value)).Sum(item => item.Amount);
        // Legacy unallocated movements are not written back or attributed to a
        // source grant. Keep the existing display-only reconciliation for a
        // negative aggregate (expiry then identifier), but do not let positive
        // unidentified history inflate the amount advertised as spendable.
        // The DTO has no explicit unallocated/review bucket, so residual display
        // interpretation remains a finance-review item; this is not historical
        // attribution evidence.
        var includedDisplay = includedRemaining;
        var purchasedDisplay = purchasedRemaining;
        var unallocatedDisplay = unallocatedMovements;
        if (unallocatedMovements < 0)
        {
            var lotExpiry = entitlements.ToDictionary(item => item.Id, item => item.ExpiresAt);
            var outstandingSpend = -unallocatedMovements;
            foreach (var lot in balanceByEntitlement
                .Where(item => item.EntitlementId.HasValue && item.Amount > 0 &&
                    (includedIds.Contains(item.EntitlementId.Value) || purchasedIds.Contains(item.EntitlementId.Value)))
                .Select(item => new { EntitlementId = item.EntitlementId!.Value, item.Amount })
                .OrderBy(item => lotExpiry[item.EntitlementId] ?? DateTime.MaxValue)
                .ThenBy(item => item.EntitlementId))
            {
                if (outstandingSpend == 0) break;
                var consumed = Math.Min(lot.Amount, outstandingSpend);
                if (includedIds.Contains(lot.EntitlementId)) includedDisplay -= consumed;
                else purchasedDisplay -= consumed;
                outstandingSpend -= consumed;
            }
            unallocatedDisplay = -outstandingSpend;
        }
        var identifiedDisplayTotal = checked(Math.Max(0, includedDisplay) + Math.Max(0, purchasedDisplay) + adjustmentBalance);
        var signedDisplayTotal = checked(identifiedDisplayTotal + Math.Min(0, unallocatedDisplay));
        var totalRemaining = Math.Max(0, Math.Min(identifiedDisplayTotal, signedDisplayTotal));
        var plans = await db.Plans.AsNoTracking()
            .Where(item => item.IsActive)
            .OrderBy(item => item.SortOrder)
            .Select(item => new BillingPlanOptionDto(item.Code, item.Name, item.MonthlyPriceUsd, item.MonthlyCreditAllowance, item.Currency, item.Id == subscription.PlanId))
            .ToArrayAsync(cancellationToken);
        var lastAttempt = await db.PaymentAttempts.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .OrderByDescending(item => item.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        var paymentStatus = GetPaymentStatus(subscription, lastAttempt, settings);
        var actions = new BillingActionsDto(
            settings.CustomerChargingEnabled && !string.Equals(settings.Provider, "unconfigured", StringComparison.OrdinalIgnoreCase),
            false,
            false,
            false,
            "Customer charging is intentionally disabled until a reviewed provider and launch decision are configured.");
        return new BillingAccountDto(
            new(subscription.Plan.Code, subscription.Plan.Name, subscription.Plan.MonthlyPriceUsd, subscription.Plan.MonthlyCreditAllowance, subscription.Plan.Currency),
            new(subscription.Status.ToString(), subscription.CurrentPeriodStart, subscription.CurrentPeriodEnd, subscription.NextRenewalAt, subscription.CancelAtPeriodEnd),
            new(period.Id, period.Status.ToString(), period.StartsAt, period.EndsAt, period.IncludedCredits),
            new(period.IncludedCredits, Math.Max(0, includedDisplay), Math.Max(0, purchasedDisplay), adjustmentBalance, totalRemaining),
            entries.Select(item => new CreditLedgerEntryDto(item.Id, item.Type.ToString(), item.Amount, item.Reason, item.CreatedAt)).ToArray(),
            plans,
            paymentStatus,
            actions);
    }

    private sealed record EntitlementBalance(Guid? EntitlementId, long Amount);

    private static BillingPaymentStatusDto GetPaymentStatus(Subscription subscription, PaymentAttempt? lastAttempt, BillingOptions settings)
    {
        if (!settings.CustomerChargingEnabled) return new("disabled", null, null, lastAttempt?.SucceededAt);
        if (subscription.Status == SubscriptionStatus.PastDue || lastAttempt?.Status == PaymentAttemptStatus.Failed)
            return new("failed", lastAttempt?.Provider, lastAttempt?.FailureReason, lastAttempt?.SucceededAt);
        if (lastAttempt?.Status == PaymentAttemptStatus.Succeeded)
            return new("paid", lastAttempt.Provider, null, lastAttempt.SucceededAt);
        return new("not_started", lastAttempt?.Provider, null, null);
    }
}
