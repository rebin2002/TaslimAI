using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Billing;
using Taslim.Api.Domain;
using Taslim.Api.Notifications;
using Taslim.Api.Payments;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// PostgreSQL regressions for late renewal delivery. A period delivered behind its successor
/// must still be provisioned and closed at its own boundary, without rewinding the subscription's
/// current-period fields. All rows and provider-event identities are synthetic.
/// </summary>
public sealed class LateSubscriptionRenewalCurrentStateTests : IAsyncLifetime
{
    private static readonly DateTime PeriodOneStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PeriodOneEnd = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PeriodTwoStart = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PeriodTwoEnd = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PeriodThreeStart = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PeriodThreeEnd = new(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PeriodFourStart = new(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PeriodFourEnd = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private const long Allowance = 500;

    private readonly string schema = $"late_renewal_{Guid.NewGuid():N}";
    private DbContextOptions<TaslimDbContext> options = null!;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        await using (var admin = new NpgsqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin);
            await create.ExecuteNonQueryAsync();
        }

        var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false };
        options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped.ConnectionString).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
    }

    public async Task DisposeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        if (string.IsNullOrWhiteSpace(connectionString)) return;
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
        await drop.ExecuteNonQueryAsync();
    }

    [DisposablePostgresFact]
    public async Task Late_duplicate_P2_provisions_once_and_preserves_P3_while_an_unrelated_subscription_stays_current()
    {
        var first = await SeedSubscriptionAsync("late-first");
        var unrelated = await SeedSubscriptionAsync("late-unrelated");

        await ActivateAsync(first);
        await ActivateAsync(unrelated);
        await RenewAsync(first, PeriodThreeStart, PeriodThreeEnd, "provider:p3:first");
        await RenewAsync(unrelated, PeriodTwoStart, PeriodTwoEnd, "provider:unrelated:p2");

        // P2 arrives after P3 through the real webhook dispatcher and is redelivered with the
        // same provider event identity. The event ledger, renewal audit and credit grant stay once.
        var lateDelivery = await DeliverRenewalWebhookAsync(first, PeriodTwoStart, PeriodTwoEnd, "evt-p2-late");
        var duplicate = await DeliverRenewalWebhookAsync(first, PeriodTwoStart, PeriodTwoEnd, "evt-p2-late", lateDelivery.PaymentAttemptId);
        Assert.True(lateDelivery.Result.Accepted, lateDelivery.Result.Code);
        Assert.True(duplicate.Result.Duplicate);
        Assert.Equal("WEBHOOK_DUPLICATE", duplicate.Result.Code);

        await using var verify = new TaslimDbContext(options);
        var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == first.Subscription.Id);
        Assert.Equal(PeriodThreeStart, current.CurrentPeriodStart);
        Assert.Equal(PeriodThreeEnd, current.CurrentPeriodEnd);
        Assert.Equal(PeriodThreeEnd, current.NextRenewalAt);

        var late = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
            row.SubscriptionId == first.Subscription.Id && row.StartsAt == PeriodTwoStart);
        Assert.Equal(BillingPeriodStatus.Expired, late.Status);
        Assert.Equal(PeriodTwoEnd, late.ClosedAt);
        var third = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
            row.SubscriptionId == first.Subscription.Id && row.StartsAt == PeriodThreeStart);
        Assert.Equal(BillingPeriodStatus.Open, third.Status);
        Assert.Null(third.ClosedAt);
        Assert.Equal(3, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == first.Subscription.Id));
        Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == first.Workspace.Id));
        Assert.Equal(Allowance * 3, await verify.CreditLedgerEntries.Where(row => row.WorkspaceId == first.Workspace.Id)
            .SumAsync(row => (long?)row.Amount) ?? 0);

        var unrelatedCurrent = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == unrelated.Subscription.Id);
        Assert.Equal(PeriodTwoStart, unrelatedCurrent.CurrentPeriodStart);
        Assert.Equal(PeriodTwoEnd, unrelatedCurrent.CurrentPeriodEnd);
        Assert.Equal(PeriodTwoEnd, unrelatedCurrent.NextRenewalAt);
        Assert.Equal(2, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == unrelated.Subscription.Id));
        Assert.Single(await verify.PaymentEvents.Where(row => row.SubscriptionId == first.Subscription.Id).ToListAsync());
        Assert.Equal(2, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
            row.SubscriptionId == first.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Renewed));
    }

    [DisposablePostgresFact]
    public async Task Older_P2_webhooks_do_not_reactivate_past_due_paused_or_cancelled_P3_subscriptions()
    {
        foreach (var status in new[] { SubscriptionStatus.PastDue, SubscriptionStatus.Paused, SubscriptionStatus.Cancelled })
        {
            var subscription = await SeedSubscriptionAsync($"late-state-{status}");
            await ActivateAsync(subscription);
            var p3 = await DeliverRenewalWebhookAsync(subscription, PeriodThreeStart, PeriodThreeEnd, $"evt-p3-state-{status}");
            Assert.True(p3.Result.Accepted, p3.Result.Code);

            var statusUpdatedAt = PeriodThreeEnd.AddDays(2);
            await SetSubscriptionStateAsync(subscription.Subscription.Id, status, cancelAtPeriodEnd: false, statusUpdatedAt);
            var late = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, $"evt-p2-state-{status}");
            Assert.True(late.Result.Accepted, late.Result.Code);
            var duplicate = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd,
                $"evt-p2-state-{status}", late.PaymentAttemptId);
            Assert.True(duplicate.Result.Duplicate);

            await using var verify = new TaslimDbContext(options);
            var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
            Assert.Equal(status, current.Status);
            Assert.False(current.CancelAtPeriodEnd);
            Assert.Equal(PeriodThreeStart, current.CurrentPeriodStart);
            Assert.Equal(PeriodThreeEnd, current.CurrentPeriodEnd);
            Assert.Equal(PeriodThreeEnd, current.NextRenewalAt);
            Assert.Equal(statusUpdatedAt, current.UpdatedAt);

            var p2 = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodTwoStart);
            Assert.Equal(BillingPeriodStatus.Expired, p2.Status);
            Assert.Equal(PeriodTwoEnd, p2.ClosedAt);
            var p3Period = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodThreeStart);
            Assert.Equal(BillingPeriodStatus.Open, p3Period.Status);
            Assert.Null(p3Period.ClosedAt);
            Assert.Equal(3, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
            Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
            Assert.Equal(Allowance * 3, await verify.CreditLedgerEntries.Where(row => row.WorkspaceId == subscription.Workspace.Id)
                .SumAsync(row => (long?)row.Amount) ?? 0);
            Assert.Equal(2, await verify.PaymentEvents.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
            Assert.Equal(2, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Renewed));
            Assert.Equal(PaymentAttemptStatus.Succeeded, (await verify.PaymentAttempts.AsNoTracking()
                .SingleAsync(row => row.Id == late.PaymentAttemptId)).Status);
        }
    }

    [DisposablePostgresFact]
    public async Task Older_P2_webhook_preserves_P3_scheduled_cancellation_but_timely_P4_still_cancels()
    {
        var subscription = await SeedSubscriptionAsync("late-scheduled-cancel");
        await ActivateAsync(subscription);
        var p3 = await DeliverRenewalWebhookAsync(subscription, PeriodThreeStart, PeriodThreeEnd, "evt-p3-scheduled-cancel");
        Assert.True(p3.Result.Accepted, p3.Result.Code);
        await using (var cancellationRequest = new TaslimDbContext(options))
        {
            await NewLifecycle(cancellationRequest).SetCancelAtPeriodEndAsync(
                subscription.Workspace.Id, subscription.Subscription.Id, true, "Synthetic user cancellation request.");
        }
        DateTime scheduledAt;
        await using (var snapshot = new TaslimDbContext(options))
            scheduledAt = await snapshot.Subscriptions.AsNoTracking().Where(row => row.Id == subscription.Subscription.Id)
                .Select(row => row.UpdatedAt).SingleAsync();

        var late = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, "evt-p2-scheduled-cancel");
        Assert.True(late.Result.Accepted, late.Result.Code);
        var duplicate = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd,
            "evt-p2-scheduled-cancel", late.PaymentAttemptId);
        Assert.True(duplicate.Result.Duplicate);

        await using (var verify = new TaslimDbContext(options))
        {
            var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
            Assert.Equal(SubscriptionStatus.Active, current.Status);
            Assert.True(current.CancelAtPeriodEnd);
            Assert.Equal(PeriodThreeStart, current.CurrentPeriodStart);
            Assert.Equal(PeriodThreeEnd, current.CurrentPeriodEnd);
            Assert.Equal(PeriodThreeEnd, current.NextRenewalAt);
            Assert.Equal(scheduledAt, current.UpdatedAt);
            var p2 = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodTwoStart);
            Assert.Equal(BillingPeriodStatus.Expired, p2.Status);
            Assert.Equal(PeriodTwoEnd, p2.ClosedAt);
            var p3Period = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodThreeStart);
            Assert.Equal(BillingPeriodStatus.Open, p3Period.Status);
            Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
            Assert.Equal(2, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Renewed));
            Assert.Empty(await verify.SubscriptionLifecycleEvents.Where(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Cancelled).ToListAsync());
            Assert.Equal(2, await verify.PaymentEvents.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        }

        // A real timely P4 renewal still executes the existing cancel-at-period-end transition.
        var p4 = await DeliverRenewalWebhookAsync(subscription, PeriodFourStart, PeriodFourEnd, "evt-p4-cancel");
        Assert.True(p4.Result.Accepted, p4.Result.Code);
        await using var final = new TaslimDbContext(options);
        var cancelled = await final.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
        Assert.Equal(SubscriptionStatus.Cancelled, cancelled.Status);
        Assert.True(cancelled.CancelAtPeriodEnd);
        Assert.False(await final.BillingPeriods.AnyAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodFourStart));
        Assert.Equal(3, await final.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
    }

    [DisposablePostgresFact]
    public async Task Equal_P3_webhook_retains_current_equal_period_recovery_and_does_not_double_grant()
    {
        var subscription = await SeedSubscriptionAsync("equal-p3-recovery");
        await ActivateAsync(subscription);
        var p3 = await DeliverRenewalWebhookAsync(subscription, PeriodThreeStart, PeriodThreeEnd, "evt-p3-equal-first");
        Assert.True(p3.Result.Accepted, p3.Result.Code);
        var statusUpdatedAt = DateTime.UtcNow.AddHours(-1);
        await SetSubscriptionStateAsync(subscription.Subscription.Id, SubscriptionStatus.PastDue, false, statusUpdatedAt);

        var equal = await DeliverRenewalWebhookAsync(subscription, PeriodThreeStart, PeriodThreeEnd, "evt-p3-equal-replay");
        Assert.True(equal.Result.Accepted, equal.Result.Code);

        await using var verify = new TaslimDbContext(options);
        var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
        Assert.Equal(SubscriptionStatus.Active, current.Status);
        Assert.Equal(PeriodThreeStart, current.CurrentPeriodStart);
        Assert.Equal(PeriodThreeEnd, current.CurrentPeriodEnd);
        Assert.Equal(PeriodThreeEnd, current.NextRenewalAt);
        Assert.True(current.UpdatedAt > statusUpdatedAt);
        Assert.Equal(2, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        Assert.Equal(2, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
        Assert.Equal(2, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Renewed));
    }

    [DisposablePostgresFact]
    public async Task Older_P2_writer_that_read_before_P3_cannot_rewind_subscription_after_serialization_retry()
    {
        var subscription = await SeedSubscriptionAsync("late-concurrent");
        await ActivateAsync(subscription);

        var gate = new FirstSaveChangesGate();
        var lateOptions = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!)
            {
                SearchPath = schema,
                Pooling = false,
            }.ConnectionString)
            .AddInterceptors(gate)
            .Options;

        var lateTask = Task.Run(async () => await CaptureFailureAsync(async () =>
        {
            await using var lateDb = new TaslimDbContext(lateOptions);
            await NewLifecycle(lateDb).RenewSubscriptionAsync(subscription.Workspace.Id, subscription.Subscription.Id,
                PeriodTwoStart, PeriodTwoEnd, "provider:p2:overlapped", "Late P2 delivery.");
        }));

        // Pause P2 after it has read and updated its tracked subscription copy, but before its
        // serializable transaction writes. P3 commits while P2 still holds the older snapshot.
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var p3Failure = await CaptureFailureAsync(() => RenewAsync(subscription, PeriodThreeStart, PeriodThreeEnd, "provider:p3:concurrent"));
        gate.Release.TrySetResult();
        var p2Failure = await lateTask;

        AssertSerializationFailureOrNone(p3Failure);
        AssertSerializationFailureOrNone(p2Failure);

        // Provider webhook redelivery is the recovery boundary for an ordinary serialization
        // failure. Whichever side committed first, repeat both events in chronological order.
        await RenewAsync(subscription, PeriodThreeStart, PeriodThreeEnd, "provider:p3:concurrent-replay");
        await RenewAsync(subscription, PeriodTwoStart, PeriodTwoEnd, "provider:p2:concurrent-replay");

        await using var verify = new TaslimDbContext(options);
        var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
        Assert.Equal(PeriodThreeStart, current.CurrentPeriodStart);
        Assert.Equal(PeriodThreeEnd, current.CurrentPeriodEnd);
        Assert.Equal(PeriodThreeEnd, current.NextRenewalAt);
        var p2 = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodTwoStart);
        Assert.Equal(BillingPeriodStatus.Expired, p2.Status);
        Assert.Equal(PeriodTwoEnd, p2.ClosedAt);
        var p3 = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodThreeStart);
        Assert.Equal(BillingPeriodStatus.Open, p3.Status);
        Assert.Null(p3.ClosedAt);
        Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
    }

    [DisposablePostgresFact]
    public async Task Authentic_same_event_redelivery_retries_a_serializable_renewal_race_and_applies_once()
    {
        var subscription = await SeedSubscriptionAsync("webhook-race-redelivery");
        await ActivateAsync(subscription);
        var p2AttemptId = await CreateRenewalAttemptAsync(subscription, "evt-p2-race-redelivery");
        var p3AttemptId = await CreateRenewalAttemptAsync(subscription, "evt-p3-race-redelivery");

        var gate = new FirstSaveChangesGate();
        var p3ConnectionProbe = new SubscriptionWriteProcessIdProbe();
        var p2Options = OptionsWithInterceptor(gate);
        var p3Options = OptionsWithInterceptor(p3ConnectionProbe);
        var losingP2Task = Task.Run(() => DeliverRenewalWebhookAsync(
            subscription, PeriodTwoStart, PeriodTwoEnd, "evt-p2-race-redelivery", p2AttemptId, p2Options));

        // P2 has persisted its authentic event receipt and read P1, then pauses just before saving
        // the subscription inside its serializable transaction.
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(gate.BackendProcessId);

        // An independent PostgreSQL connection commits P3 while P2 still holds its earlier snapshot.
        var p3 = await DeliverRenewalWebhookAsync(
            subscription, PeriodThreeStart, PeriodThreeEnd, "evt-p3-race-redelivery", p3AttemptId, p3Options);
        Assert.True(p3.Result.Accepted, p3.Result.Code);
        Assert.NotNull(p3ConnectionProbe.BackendProcessId);
        Assert.NotEqual(gate.BackendProcessId.Value, p3ConnectionProbe.BackendProcessId.Value);

        gate.Release.TrySetResult();
        var failedP2 = await losingP2Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(failedP2.Result.Accepted);
        Assert.Equal("WEBHOOK_PROCESSING_FAILED", failedP2.Result.Code);

        await using (var afterRace = new TaslimDbContext(options))
        {
            var receipt = await afterRace.PaymentEvents.AsNoTracking()
                .SingleAsync(row => row.ProviderEventReference == "evt-p2-race-redelivery");
            Assert.Equal(PaymentEventStatus.Received, receipt.Status);
            Assert.Contains("Transient database race", receipt.FailureReason);
            Assert.Equal(PaymentAttemptStatus.Created, (await afterRace.PaymentAttempts.AsNoTracking()
                .SingleAsync(row => row.Id == p2AttemptId)).Status);
        }

        // Redeliver the exact same signed payload/provider event. It reuses the durable event id,
        // retries the transition, and a subsequent copy is a normal processed duplicate.
        var retriedP2 = await DeliverRenewalWebhookAsync(
            subscription, PeriodTwoStart, PeriodTwoEnd, "evt-p2-race-redelivery", p2AttemptId);
        Assert.True(retriedP2.Result.Accepted, retriedP2.Result.Code);
        Assert.False(retriedP2.Result.Duplicate);
        Assert.Equal("WEBHOOK_PROCESSED", retriedP2.Result.Code);

        var duplicateP2 = await DeliverRenewalWebhookAsync(
            subscription, PeriodTwoStart, PeriodTwoEnd, "evt-p2-race-redelivery", p2AttemptId);
        Assert.True(duplicateP2.Result.Accepted);
        Assert.True(duplicateP2.Result.Duplicate);
        Assert.Equal("WEBHOOK_DUPLICATE", duplicateP2.Result.Code);

        await using var verify = new TaslimDbContext(options);
        var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
        Assert.Equal(PeriodThreeStart, current.CurrentPeriodStart);
        Assert.Equal(PeriodThreeEnd, current.CurrentPeriodEnd);
        Assert.Equal(PeriodThreeEnd, current.NextRenewalAt);

        var p2 = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodTwoStart);
        Assert.Equal(BillingPeriodStatus.Expired, p2.Status);
        Assert.Equal(PeriodTwoEnd, p2.ClosedAt);
        var p3Period = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodThreeStart);
        Assert.Equal(BillingPeriodStatus.Open, p3Period.Status);
        Assert.Null(p3Period.ClosedAt);

        Assert.Equal(2, await verify.PaymentEvents.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        Assert.All(await verify.PaymentEvents.AsNoTracking().Where(row => row.SubscriptionId == subscription.Subscription.Id).ToListAsync(),
            row => Assert.Equal(PaymentEventStatus.Processed, row.Status));
        Assert.Equal(1, await verify.PaymentEvents.CountAsync(row => row.ProviderEventReference == "evt-p2-race-redelivery"));
        Assert.Equal(PaymentAttemptStatus.Succeeded, (await verify.PaymentAttempts.AsNoTracking().SingleAsync(row => row.Id == p2AttemptId)).Status);
        Assert.Equal(2, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Renewed));
        Assert.Equal(3, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
        Assert.Equal(Allowance * 3, await verify.CreditLedgerEntries.Where(row => row.WorkspaceId == subscription.Workspace.Id)
            .SumAsync(row => (long?)row.Amount) ?? 0);
    }

    private async Task<(Workspace Workspace, Plan Plan, Subscription Subscription)> SeedSubscriptionAsync(string prefix)
    {
        await using var db = new TaslimDbContext(options);
        var workspace = new Workspace
        {
            Id = Guid.NewGuid(), Name = $"{prefix} workspace", Slug = $"{prefix}-{Guid.NewGuid():N}",
            Type = WorkspaceType.Personal, CreatedAt = PeriodOneStart, UpdatedAt = PeriodOneStart,
        };
        var plan = new Plan
        {
            Id = Guid.NewGuid(), Code = Guid.NewGuid().ToString("N"), Name = "Synthetic renewal plan",
            MonthlyPriceUsd = 9m, MonthlyCreditAllowance = Allowance, Currency = "USD",
            IsActive = true, SortOrder = 93, CreatedAt = PeriodOneStart, UpdatedAt = PeriodOneStart,
        };
        var subscription = new Subscription
        {
            Id = Guid.NewGuid(), WorkspaceId = workspace.Id, PlanId = plan.Id,
            Status = SubscriptionStatus.PastDue, CurrentPeriodStart = PeriodOneStart,
            CurrentPeriodEnd = PeriodOneEnd, NextRenewalAt = PeriodOneEnd,
            CreatedAt = PeriodOneStart, UpdatedAt = PeriodOneStart,
        };
        db.AddRange(workspace, plan, subscription);
        await db.SaveChangesAsync();
        return (workspace, plan, subscription);
    }

    private async Task ActivateAsync((Workspace Workspace, Plan Plan, Subscription Subscription) seeded)
    {
        await using var db = new TaslimDbContext(options);
        await NewLifecycle(db).ActivateSubscriptionAsync(seeded.Workspace.Id, seeded.Subscription.Id, seeded.Plan.Id,
            "test", $"subscription:{seeded.Subscription.Id:N}", PeriodOneStart, PeriodOneEnd, "Synthetic P1 activation.");
    }

    private async Task RenewAsync((Workspace Workspace, Plan Plan, Subscription Subscription) seeded,
        DateTime start, DateTime end, string deliveryKey)
    {
        await using var db = new TaslimDbContext(options);
        var reason = start == PeriodTwoStart ? "Synthetic P2 renewal." : "Synthetic P3 renewal.";
        await NewLifecycle(db).RenewSubscriptionAsync(seeded.Workspace.Id, seeded.Subscription.Id,
            start, end, deliveryKey, reason);
    }

    private async Task SetSubscriptionStateAsync(Guid subscriptionId, SubscriptionStatus status,
        bool cancelAtPeriodEnd, DateTime updatedAt)
    {
        await using var db = new TaslimDbContext(options);
        var subscription = await db.Subscriptions.SingleAsync(row => row.Id == subscriptionId);
        subscription.Status = status;
        subscription.CancelAtPeriodEnd = cancelAtPeriodEnd;
        subscription.UpdatedAt = updatedAt;
        await db.SaveChangesAsync();
    }

    private async Task<(WebhookProcessingResult Result, Guid PaymentAttemptId)> DeliverRenewalWebhookAsync(
        (Workspace Workspace, Plan Plan, Subscription Subscription) seeded,
        DateTime periodStart, DateTime periodEnd, string providerEventReference, Guid? existingPaymentAttemptId = null,
        DbContextOptions<TaslimDbContext>? contextOptions = null)
    {
        await using var db = new TaslimDbContext(contextOptions ?? options);
        var lifecycle = NewLifecycle(db);
        var paymentAttemptId = existingPaymentAttemptId ?? (await lifecycle.RecordPaymentAttemptAsync(
            seeded.Workspace.Id, "fake", $"attempt:{providerEventReference}", 9m, "USD",
            subscriptionId: seeded.Subscription.Id)).Id;
        var providerEvent = new ProviderPaymentEvent(
            providerEventReference, PaymentEventType.RenewalSucceeded, seeded.Workspace.Id, seeded.Subscription.Id,
            null, paymentAttemptId, $"payment:{providerEventReference}", 9m, "USD", DateTime.UtcNow,
            "Synthetic provider renewal delivery.", null, periodStart, periodEnd, false);
        var webhook = new PaymentWebhookService(db, [new SyntheticPaymentProvider(providerEvent)], lifecycle,
            NullLogger<PaymentWebhookService>.Instance);
        var result = await webhook.ProcessAsync("fake", $"synthetic-webhook-payload:{providerEventReference}", "valid");
        return (result, paymentAttemptId);
    }

    private async Task<Guid> CreateRenewalAttemptAsync(
        (Workspace Workspace, Plan Plan, Subscription Subscription) seeded, string eventReference)
    {
        await using var db = new TaslimDbContext(options);
        var attempt = await NewLifecycle(db).RecordPaymentAttemptAsync(
            seeded.Workspace.Id, "fake", $"attempt:{eventReference}", 9m, "USD",
            subscriptionId: seeded.Subscription.Id);
        return attempt.Id;
    }

    private DbContextOptions<TaslimDbContext> OptionsWithInterceptor(ISaveChangesInterceptor interceptor)
    {
        var scoped = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!)
        {
            SearchPath = schema,
            Pooling = false,
        };
        return new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(scoped.ConnectionString)
            .AddInterceptors(interceptor)
            .Options;
    }

    private static PaymentLifecycleService NewLifecycle(TaslimDbContext db) => new(
        db,
        new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = false })),
        new NullNotificationEventWriter(),
        NullLogger<PaymentLifecycleService>.Instance);

    private static async Task<Exception?> CaptureFailureAsync(Func<Task> operation)
    {
        try
        {
            await operation();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void AssertSerializationFailureOrNone(Exception? exception)
    {
        if (exception is null) return;
        PostgresException? postgres = null;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException found)
            {
                postgres = found;
                break;
            }
        }
        Assert.NotNull(postgres);
        Assert.Equal("40001", postgres!.SqlState);
    }

    private sealed class FirstSaveChangesGate : SaveChangesInterceptor
    {
        private int entered;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? BackendProcessId { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var context = eventData.Context;
            if (context is not null
                && context.ChangeTracker.Entries<Subscription>().Any(entry => entry.State == EntityState.Modified)
                && Interlocked.Exchange(ref entered, 1) == 0)
            {
                BackendProcessId = ((NpgsqlConnection)context.Database.GetDbConnection()).ProcessID;
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class SubscriptionWriteProcessIdProbe : SaveChangesInterceptor
    {
        public int? BackendProcessId { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var context = eventData.Context;
            if (BackendProcessId is null
                && context is not null
                && context.ChangeTracker.Entries<Subscription>().Any(entry => entry.State == EntityState.Modified))
                BackendProcessId = ((NpgsqlConnection)context.Database.GetDbConnection()).ProcessID;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class NullNotificationEventWriter : INotificationEventWriter
    {
        public Task CreateGenerationCompletedAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateGenerationFailedAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateGenerationAttentionAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateBillingPaymentFailedAsync(Guid workspaceId, Guid paymentAttemptId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class SyntheticPaymentProvider(ProviderPaymentEvent paymentEvent) : IPaymentProvider
    {
        public string Key => "fake";
        public IWebhookSignatureVerifier WebhookSignatureVerifier { get; } = new SyntheticSignatureVerifier();
        public Task<ProviderCheckoutSessionResult> CreateCheckoutSessionAsync(
            ProviderCheckoutRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderCheckoutSessionResult("synthetic-session", "https://example.test/checkout", DateTime.UtcNow.AddMinutes(10)));
        public ProviderPaymentEvent ParseWebhook(string rawPayload) => paymentEvent;
    }

    private sealed class SyntheticSignatureVerifier : IWebhookSignatureVerifier
    {
        public bool Verify(string rawPayload, string signature) => signature == "valid";
    }
}
