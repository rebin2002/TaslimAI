using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Billing;
using Taslim.Api.Domain;
using Taslim.Api.Payments;
using Taslim.Api.Persistence;
using Taslim.Api.Registration;
using Xunit;

namespace Taslim.Api.Tests;

public class VerifiedLaunchTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Monthly_anniversary_recovers_after_a_short_month()
    {
        var anchor = new DateTime(2027, 1, 31, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal((anchor.AddMonths(1), anchor.AddMonths(2)),
            VerifiedFreeRenewal.Period(anchor, anchor.AddMonths(2).AddTicks(-1)));
        Assert.Equal((anchor.AddMonths(2), anchor.AddMonths(3)),
            VerifiedFreeRenewal.Period(anchor, anchor.AddMonths(2)));
    }

    [Fact]
    public async Task Only_verified_eligible_Free_owners_renew_once_for_the_current_month_after_a_gap()
    {
        using var factory = new TaslimApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.EnsureCreatedAsync();
        var created = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = user, DisplayName = "Example", UserName = "example",
            CreatedAt = created, UpdatedAt = created });
        db.Workspaces.Add(new Workspace { Id = workspace, Type = WorkspaceType.Personal, Name = "Example",
            Slug = "example", CreatedAt = created, UpdatedAt = created });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspace,
            UserId = user, Role = WorkspaceRole.Owner, JoinedAt = created });
        await db.SaveChangesAsync();
        var sub = await scope.ServiceProvider.GetRequiredService<IBillingProvisioningService>()
            .EnsureProvisionedAsync(workspace);
        var anchor = sub.CurrentPeriodStart;
        var clock = new Clock(anchor.AddMonths(3).AddHours(1));
        var renewal = new VerifiedFreeRenewal(db, scope.ServiceProvider.GetRequiredService<ICreditLedgerService>(), clock);
        Assert.Empty(await renewal.DueIdsAsync(default));
        Assert.False(await renewal.RenewAsync(sub.Id, default));

        db.SignupPhoneClaims.Add(new SignupPhoneClaim { UserId = user, PhoneHash = new string('a', 64),
            KeyId = new string('b', 64), VerifiedAt = created });
        sub.CancelAtPeriodEnd = true;
        await db.SaveChangesAsync();
        Assert.False(await renewal.RenewAsync(sub.Id, default));
        sub.CancelAtPeriodEnd = false;
        sub.BillingProvider = "external";
        await db.SaveChangesAsync();
        Assert.False(await renewal.RenewAsync(sub.Id, default));
        sub.BillingProvider = null;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(sub.Id, Assert.Single(await renewal.DueIdsAsync(default)));
        Assert.True(await renewal.RenewAsync(sub.Id, default));
        db.ChangeTracker.Clear();
        Assert.False(await renewal.RenewAsync(sub.Id, default));
        Assert.Empty(await renewal.DueIdsAsync(default));
        var periods = await db.BillingPeriods.OrderBy(p => p.StartsAt).ToListAsync();
        Assert.Equal(2, periods.Count);
        Assert.Equal(BillingPeriodStatus.Expired, periods[0].Status);
        Assert.Equal(periods[0].EndsAt, periods[0].ClosedAt);
        Assert.Equal(BillingPeriodStatus.Open, periods[1].Status);
        Assert.Equal(anchor.AddMonths(3), periods[1].StartsAt);
        Assert.Equal(anchor.AddMonths(4), periods[1].EndsAt);
        var grant = await db.CreditEntitlements.SingleAsync(e => e.BillingPeriodId == periods[1].Id);
        Assert.Equal(periods[1].IncludedCredits, grant.GrantedCredits);
        Assert.Equal(periods[1].EndsAt, grant.ExpiresAt);
        Assert.Equal(2, await db.CreditLedgerEntries.CountAsync());
        Assert.Single(await db.SubscriptionLifecycleEvents.ToListAsync());
        Assert.Empty(await db.PaymentAttempts.ToListAsync());
    }

    [Fact]
    public async Task Wayl_requires_an_explicit_current_IQD_approval_for_the_same_active_catalog_entry()
    {
        using var factory = new TaslimApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.EnsureCreatedAsync();
        var unconfigured = scope.ServiceProvider.GetRequiredService<IWaylIqdPriceCalculator>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => unconfigured.CalculateTotalIqdAsync("pro").AsTask());
        var now = DateTimeOffset.UtcNow;
        var quote = new WaylPlanPrice { CatalogUsd = 9m, IncludedCredits = 10_000, AmountIqd = 12345,
            ValidFrom = now, ValidUntil = now.AddDays(1) };
        var options = Options.Create(new WaylPlanPrices { Plans = { ["pro"] = quote, ["free"] = quote } });
        var pricing = new WaylPlanPricing(db, options, new Clock(now));
        Task Rejected(string code) => Assert.ThrowsAsync<InvalidOperationException>(
            () => pricing.CalculateTotalIqdAsync(code).AsTask());
        Assert.Equal(12345, await pricing.CalculateTotalIqdAsync("pro"));
        await Rejected("free");
        await Rejected("mega");
        await Rejected("PRO");
        quote.AmountIqd = 0;
        await Rejected("pro");
        quote.AmountIqd = 12345;
        quote.ValidFrom = now.AddMinutes(1);
        await Rejected("pro");
        quote.ValidFrom = now.AddDays(-1);
        quote.ValidUntil = now;
        await Rejected("pro");
        quote.ValidUntil = now.AddDays(1);
        quote.IncludedCredits++;
        await Rejected("pro");
        quote.IncludedCredits--;
        quote.CatalogUsd++;
        await Rejected("pro");
        quote.CatalogUsd--;
        var plan = await db.Plans.SingleAsync(p => p.Code == "pro");
        plan.IsActive = false;
        await db.SaveChangesAsync();
        await Rejected("pro");
        Assert.Empty(await db.PaymentAttempts.ToListAsync());
    }
}
