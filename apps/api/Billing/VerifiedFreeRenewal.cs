using System.Data;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Billing;

// Each run has an isolated context, never a customer request's pending changes.
public sealed class VerifiedFreeRenewal(TaslimDbContext db, ICreditLedgerService ledger, TimeProvider clock)
{
    private IQueryable<Subscription> Due(DateTime now) => db.Subscriptions.Where(s =>
        s.Status == SubscriptionStatus.Active && s.PlanId == DefaultPlanCatalog.FreeId &&
        s.Plan.IsActive && s.Plan.Code == "free" && s.Plan.MonthlyPriceUsd == 0 && s.Plan.MonthlyCreditAllowance > 0 &&
        !s.CancelAtPeriodEnd && s.BillingProvider == null && s.ProviderSubscriptionReference == null &&
        s.CurrentPeriodEnd == s.NextRenewalAt && s.CurrentPeriodEnd <= now && s.CurrentPeriodStart < s.CurrentPeriodEnd &&
        s.Workspace.Type == WorkspaceType.Personal && !s.Workspace.IsArchived &&
        s.Workspace.Members.Count(m => m.Role == WorkspaceRole.Owner) == 1 &&
        s.Workspace.Members.Any(m => m.Role == WorkspaceRole.Owner && m.User.IsActive &&
            db.SignupPhoneClaims.Any(p => p.UserId == m.UserId) &&
            !db.WorkspaceMembers.Any(other => other.UserId == m.UserId && other.Role == WorkspaceRole.Owner &&
                other.WorkspaceId != s.WorkspaceId && other.Workspace.Type == WorkspaceType.Personal)) &&
        s.BillingPeriods.Any(p => p.Status == BillingPeriodStatus.Open && p.StartsAt == s.CurrentPeriodStart && p.EndsAt == s.CurrentPeriodEnd) &&
        !s.BillingPeriods.Any(p => p.StartsAt > s.CurrentPeriodStart));

    public Task<Guid[]> DueIdsAsync(CancellationToken ct) => Due(clock.GetUtcNow().UtcDateTime)
        .OrderBy(s => s.CurrentPeriodEnd).ThenBy(s => s.Id).Take(100).Select(s => s.Id).ToArrayAsync(ct);

    // Use the original monthly anniversary. A January 31 start can return to March 31.
    // A gap earns only the period containing today, never an accumulated grant.
    public static (DateTime Start, DateTime End) Period(DateTime anchor, DateTime now)
    {
        if (now < anchor) throw new ArgumentOutOfRangeException(nameof(now));
        int months = (now.Year - anchor.Year) * 12 + now.Month - anchor.Month;
        if (anchor.AddMonths(months) > now) months--;
        return (anchor.AddMonths(months), anchor.AddMonths(months + 1));
    }

    public async Task<bool> RenewAsync(Guid subscriptionId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var item = await Due(now).AsNoTracking().Where(s => s.Id == subscriptionId)
            .Select(s => new { s.WorkspaceId, s.CurrentPeriodEnd, s.Plan.MonthlyCreditAllowance,
                Anchor = s.BillingPeriods.Min(p => p.StartsAt) }).SingleOrDefaultAsync(ct);
        if (item is null) return false;
        var (start, end) = Period(item.Anchor, now);
        if (start < item.CurrentPeriodEnd) return false;

        var changed = await db.Subscriptions.Where(s => s.Id == subscriptionId &&
                s.CurrentPeriodEnd == item.CurrentPeriodEnd && s.PlanId == DefaultPlanCatalog.FreeId &&
                s.Status == SubscriptionStatus.Active && !s.CancelAtPeriodEnd)
            .ExecuteUpdateAsync(q => q.SetProperty(s => s.CurrentPeriodStart, start)
                .SetProperty(s => s.CurrentPeriodEnd, end).SetProperty(s => s.NextRenewalAt, end)
                .SetProperty(s => s.UpdatedAt, now), ct);
        if (changed != 1) return false;

        await db.BillingPeriods.Where(p => p.SubscriptionId == subscriptionId &&
            p.Status == BillingPeriodStatus.Open && p.EndsAt <= start)
            .ExecuteUpdateAsync(q => q.SetProperty(p => p.Status, BillingPeriodStatus.Expired)
                .SetProperty(p => p.ClosedAt, p => p.EndsAt), ct);
        var periodId = Guid.NewGuid();
        db.BillingPeriods.Add(new BillingPeriod
        {
            Id = periodId, SubscriptionId = subscriptionId, Status = BillingPeriodStatus.Open,
            StartsAt = start, EndsAt = end, IncludedCredits = item.MonthlyCreditAllowance, CreatedAt = now
        });
        db.SubscriptionLifecycleEvents.Add(new SubscriptionLifecycleEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = item.WorkspaceId, SubscriptionId = subscriptionId,
            Type = SubscriptionLifecycleEventType.Renewed, Source = "free-allowance",
            Reason = "Monthly verified Free allowance", CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        await ledger.GrantAsync(item.WorkspaceId, CreditEntitlementType.IncludedMonthly,
            item.MonthlyCreditAllowance, $"included:{subscriptionId}:{periodId}", "Monthly included allowance",
            end, periodId, cancellationToken: ct);
        await tx.CommitAsync(ct);
        return true;
    }
}

public sealed class VerifiedFreeRenewalWorker(IServiceScopeFactory scopes, ILogger<VerifiedFreeRenewalWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var ids = await scope.ServiceProvider.GetRequiredService<VerifiedFreeRenewal>().DueIdsAsync(stoppingToken);
                foreach (var id in ids)
                {
                    try
                    {
                        await using var run = scopes.CreateAsyncScope();
                        await run.ServiceProvider.GetRequiredService<VerifiedFreeRenewal>().RenewAsync(id, stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning("Free allowance renewal deferred. Failure type {Reason}", ex.GetType().Name);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Free allowance check deferred. Failure type {Reason}", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
