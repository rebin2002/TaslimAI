using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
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
    private Exception? lastWebhookException;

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
        await RenewAsync(first, PeriodTwoStart, PeriodTwoEnd, "provider:p2:first");
        await RenewAsync(first, PeriodThreeStart, PeriodThreeEnd, "provider:p3:first");
        await RenewAsync(unrelated, PeriodTwoStart, PeriodTwoEnd, "provider:unrelated:p2");

        // P2 arrives after P3 through the real webhook dispatcher and is redelivered with the
        // same provider event identity. The event ledger, renewal audit and credit grant stay once.
        var lateDelivery = await DeliverRenewalWebhookAsync(first, PeriodTwoStart, PeriodTwoEnd, "evt-p2-late");
        var duplicate = await DeliverRenewalWebhookAsync(first, PeriodTwoStart, PeriodTwoEnd, "evt-p2-late", lateDelivery.PaymentAttemptId);
        Assert.True(lateDelivery.Result.Accepted,
            $"{lateDelivery.Result.Code}: {lateDelivery.Result.Reason}; {lastWebhookException}");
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
        Assert.Equal(3, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
            row.SubscriptionId == first.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Renewed));
    }

    [DisposablePostgresFact]
    public async Task Late_replay_closes_an_existing_open_P2_after_P3_without_rewinding_or_regranting()
    {
        var subscription = await SeedSubscriptionAsync("late-open-row-replay");
        await ActivateAsync(subscription);
        await RenewAsync(subscription, PeriodTwoStart, PeriodTwoEnd, "provider:p2-open-row");
        await RenewAsync(subscription, PeriodThreeStart, PeriodThreeEnd, "provider:p3-open-row");

        DateTime currentUpdatedAt;
        await using (var prepare = new TaslimDbContext(options))
        {
            var p2 = await prepare.BillingPeriods.SingleAsync(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodTwoStart);
            p2.Status = BillingPeriodStatus.Open;
            p2.ClosedAt = null;
            await prepare.SaveChangesAsync();
            currentUpdatedAt = await prepare.Subscriptions.AsNoTracking()
                .Where(row => row.Id == subscription.Subscription.Id).Select(row => row.UpdatedAt).SingleAsync();
        }

        var replay = await DeliverRenewalWebhookAsync(
            subscription, PeriodTwoStart, PeriodTwoEnd, "evt-p2-open-row-replay");
        Assert.True(replay.Result.Accepted, $"{replay.Result.Code}: {replay.Result.Reason}; {lastWebhookException}");

        await using var verify = new TaslimDbContext(options);
        var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
        Assert.Equal(PeriodThreeStart, current.CurrentPeriodStart);
        Assert.Equal(PeriodThreeEnd, current.CurrentPeriodEnd);
        Assert.Equal(PeriodThreeEnd, current.NextRenewalAt);
        Assert.Equal(currentUpdatedAt, current.UpdatedAt);
        var p2AfterReplay = await verify.BillingPeriods.AsNoTracking().SingleAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodTwoStart);
        Assert.Equal(BillingPeriodStatus.Expired, p2AfterReplay.Status);
        Assert.Equal(PeriodTwoEnd, p2AfterReplay.ClosedAt);
        Assert.Equal(3, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
        Assert.Equal(Allowance * 3, await verify.CreditLedgerEntries.Where(row => row.WorkspaceId == subscription.Workspace.Id)
            .SumAsync(row => (long?)row.Amount) ?? 0);
    }

    [DisposablePostgresFact]
    public async Task Renewal_webhook_rejects_forward_gaps_and_overlapping_historical_periods_without_accounting()
    {
        var forwardGap = await SeedSubscriptionAsync("renewal-forward-gap");
        await ActivateAsync(forwardGap);
        var gap = await DeliverRenewalWebhookAsync(
            forwardGap, PeriodThreeStart, PeriodThreeEnd, "evt-p3-forward-gap");
        Assert.False(gap.Result.Accepted);
        Assert.Equal("WEBHOOK_PROCESSING_FAILED", gap.Result.Code);

        var overlap = await SeedSubscriptionAsync("renewal-overlap");
        await ActivateAsync(overlap);
        await RenewAsync(overlap, PeriodTwoStart, PeriodTwoEnd, "provider:p2-before-overlap");
        await RenewAsync(overlap, PeriodThreeStart, PeriodThreeEnd, "provider:p3-before-overlap");
        var overlapping = await DeliverRenewalWebhookAsync(
            overlap, PeriodTwoStart.AddDays(14), PeriodThreeStart.AddDays(14), "evt-p2-overlap");
        Assert.False(overlapping.Result.Accepted);
        Assert.Equal("WEBHOOK_PROCESSING_FAILED", overlapping.Result.Code);

        await using var verify = new TaslimDbContext(options);
        var gapCurrent = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == forwardGap.Subscription.Id);
        Assert.Equal(PeriodOneStart, gapCurrent.CurrentPeriodStart);
        Assert.Equal(PeriodOneEnd, gapCurrent.CurrentPeriodEnd);
        Assert.False(await verify.BillingPeriods.AnyAsync(row =>
            row.SubscriptionId == forwardGap.Subscription.Id && row.StartsAt == PeriodThreeStart));
        Assert.Equal(1, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == forwardGap.Workspace.Id));
        Assert.Equal(PaymentAttemptStatus.Created, (await verify.PaymentAttempts.AsNoTracking()
            .SingleAsync(row => row.Id == gap.PaymentAttemptId)).Status);

        var overlapCurrent = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == overlap.Subscription.Id);
        Assert.Equal(PeriodThreeStart, overlapCurrent.CurrentPeriodStart);
        Assert.Equal(PeriodThreeEnd, overlapCurrent.CurrentPeriodEnd);
        Assert.False(await verify.BillingPeriods.AnyAsync(row =>
            row.SubscriptionId == overlap.Subscription.Id && row.StartsAt == PeriodTwoStart.AddDays(14)));
        Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == overlap.Workspace.Id));
        Assert.Equal(PaymentAttemptStatus.Created, (await verify.PaymentAttempts.AsNoTracking()
            .SingleAsync(row => row.Id == overlapping.PaymentAttemptId)).Status);
    }

    [DisposablePostgresFact]
    public async Task Older_P2_webhooks_do_not_reactivate_past_due_paused_or_cancelled_P3_subscriptions()
    {
        foreach (var status in new[] { SubscriptionStatus.PastDue, SubscriptionStatus.Paused, SubscriptionStatus.Cancelled })
        {
            var subscription = await SeedSubscriptionAsync($"late-state-{status}");
            await ActivateAsync(subscription);
            await RenewAsync(subscription, PeriodTwoStart, PeriodTwoEnd, $"provider:p2-state-{status}");
            var p3 = await DeliverRenewalWebhookAsync(subscription, PeriodThreeStart, PeriodThreeEnd, $"evt-p3-state-{status}");
            Assert.True(p3.Result.Accepted, p3.Result.Code);

            var statusUpdatedAt = PeriodThreeEnd.AddDays(2);
            await SetSubscriptionStateAsync(subscription.Subscription.Id, status, cancelAtPeriodEnd: false, statusUpdatedAt);
            var late = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, $"evt-p2-state-{status}");
            Assert.True(late.Result.Accepted, $"{late.Result.Code}: {late.Result.Reason}; {lastWebhookException}");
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
            Assert.Equal(3, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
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
        await RenewAsync(subscription, PeriodTwoStart, PeriodTwoEnd, "provider:p2-scheduled-cancel");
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
        Assert.True(late.Result.Accepted, $"{late.Result.Code}: {late.Result.Reason}; {lastWebhookException}");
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
            Assert.Equal(3, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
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
        await RenewAsync(subscription, PeriodTwoStart, PeriodTwoEnd, "provider:p2-equal-recovery");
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
        Assert.Equal(3, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
        Assert.Equal(3, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Renewed));
    }

    [DisposablePostgresFact]
    public async Task Older_P2_writer_that_read_before_P3_cannot_rewind_subscription_after_serialization_retry()
    {
        var subscription = await SeedSubscriptionAsync("late-concurrent");
        await ActivateAsync(subscription);
        await RenewAsync(subscription, PeriodTwoStart, PeriodTwoEnd, "provider:p2:before-concurrent-race");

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
    public async Task Concurrent_duplicate_authenticated_renewal_webhook_deliveries_apply_once()
    {
        var subscription = await SeedSubscriptionAsync("concurrent-webhook-duplicate");
        await ActivateAsync(subscription);
        const string eventReference = "evt-p2-concurrent-duplicate";
        var attemptId = await CreateRenewalAttemptAsync(subscription, eventReference);
        var deliveries = await Task.WhenAll(
            Task.Run(() => DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, attemptId)),
            Task.Run(() => DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, attemptId)));

        Assert.Contains(deliveries, delivery => delivery.Result.Accepted && !delivery.Result.Duplicate);
        foreach (var delivery in deliveries.Where(item => !item.Result.Accepted))
        {
            Assert.Equal("WEBHOOK_PROCESSING_FAILED", delivery.Result.Code);
            Assert.Contains("Transient database race", delivery.Result.Reason);
        }

        // Any retryable loser uses the same durable event identity; after convergence, redelivery
        // is a processed duplicate and cannot create another period or grant.
        var retry = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, attemptId);
        Assert.True(retry.Result.Accepted, $"{retry.Result.Code}: {retry.Result.Reason}; {lastWebhookException}");
        var duplicate = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, attemptId);
        Assert.True(duplicate.Result.Accepted);
        Assert.True(duplicate.Result.Duplicate);

        await using var verify = new TaslimDbContext(options);
        var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
        Assert.Equal(PeriodTwoStart, current.CurrentPeriodStart);
        Assert.Equal(PeriodTwoEnd, current.CurrentPeriodEnd);
        Assert.Equal(PeriodTwoEnd, current.NextRenewalAt);
        Assert.Equal(PaymentEventStatus.Processed, (await verify.PaymentEvents.AsNoTracking()
            .SingleAsync(row => row.ProviderEventReference == eventReference)).Status);
        Assert.Equal(PaymentAttemptStatus.Succeeded, (await verify.PaymentAttempts.AsNoTracking()
            .SingleAsync(row => row.Id == attemptId)).Status);
        Assert.Equal(1, await verify.SubscriptionLifecycleEvents.CountAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.Type == SubscriptionLifecycleEventType.Renewed));
        Assert.Equal(2, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        Assert.Equal(2, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
        Assert.Equal(Allowance * 2, await verify.CreditLedgerEntries.Where(row => row.WorkspaceId == subscription.Workspace.Id)
            .SumAsync(row => (long?)row.Amount) ?? 0);
    }

    [InlineData("40001")]
    [InlineData("40P01")]
    [DisposablePostgresTheory]
    public async Task Authentic_same_event_redelivery_retries_a_transient_renewal_database_failure(string sqlState)
    {
        var subscription = await SeedSubscriptionAsync($"webhook-retry-{sqlState}");
        await ActivateAsync(subscription);
        var p2AttemptId = await CreateRenewalAttemptAsync(subscription, $"evt-p2-retry-{sqlState}");
        var eventReference = $"evt-p2-retry-{sqlState}";
        var failOnce = OptionsWithInterceptor(new PostgresFailureOnceInterceptor(sqlState));

        var failed = await DeliverRenewalWebhookAsync(
            subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, p2AttemptId, failOnce);
        Assert.False(failed.Result.Accepted);
        Assert.Equal("WEBHOOK_PROCESSING_FAILED", failed.Result.Code);

        await using (var afterFailure = new TaslimDbContext(options))
        {
            var receipt = await afterFailure.PaymentEvents.AsNoTracking()
                .SingleAsync(row => row.ProviderEventReference == eventReference);
            Assert.Equal(PaymentEventStatus.Received, receipt.Status);
            Assert.Contains("Transient database race", receipt.FailureReason);
            Assert.Equal(PaymentAttemptStatus.Created, (await afterFailure.PaymentAttempts.AsNoTracking()
                .SingleAsync(row => row.Id == p2AttemptId)).Status);
            Assert.False(await afterFailure.BillingPeriods.AnyAsync(row =>
                row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodTwoStart));
        }

        var retried = await DeliverRenewalWebhookAsync(
            subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, p2AttemptId);
        Assert.True(retried.Result.Accepted, retried.Result.Code);
        Assert.False(retried.Result.Duplicate);
        var duplicate = await DeliverRenewalWebhookAsync(
            subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, p2AttemptId);
        Assert.True(duplicate.Result.Accepted);
        Assert.True(duplicate.Result.Duplicate);

        await using var verify = new TaslimDbContext(options);
        var current = await verify.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscription.Subscription.Id);
        Assert.Equal(PeriodTwoStart, current.CurrentPeriodStart);
        Assert.Equal(PeriodTwoEnd, current.CurrentPeriodEnd);
        Assert.Single(await verify.PaymentEvents.AsNoTracking()
            .Where(row => row.ProviderEventReference == eventReference && row.Status == PaymentEventStatus.Processed).ToListAsync());
        Assert.Equal(PaymentAttemptStatus.Succeeded, (await verify.PaymentAttempts.AsNoTracking()
            .SingleAsync(row => row.Id == p2AttemptId)).Status);
        Assert.Equal(2, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        Assert.Equal(2, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
        Assert.Equal(Allowance * 2, await verify.CreditLedgerEntries.Where(row => row.WorkspaceId == subscription.Workspace.Id)
            .SumAsync(row => (long?)row.Amount) ?? 0);
    }

    [InlineData("PK_BillingPeriods")]
    [InlineData("IX_BillingPeriods_SubscriptionId_StartsAt")]
    [InlineData("IX_CreditEntitlements_WorkspaceId_IdempotencyKey")]
    [InlineData("IX_CreditLedgerEntries_WorkspaceId_IdempotencyKey")]
    [DisposablePostgresTheory]
    public async Task Recognized_renewal_idempotency_unique_violations_remain_retryable(string constraintName)
    {
        var subscription = await SeedSubscriptionAsync($"unique-retry-{constraintName}");
        await ActivateAsync(subscription);
        var eventReference = $"evt-unique-retry-{Guid.NewGuid():N}";
        var attemptId = await CreateRenewalAttemptAsync(subscription, eventReference);
        var faultedOptions = OptionsWithInterceptor(new PostgresFailureOnceInterceptor("23505", constraintName));

        var failed = await DeliverRenewalWebhookAsync(
            subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, attemptId, faultedOptions);
        Assert.False(failed.Result.Accepted);
        Assert.Equal("WEBHOOK_PROCESSING_FAILED", failed.Result.Code);
        Assert.Contains("Transient database race", failed.Result.Reason);

        var retried = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, attemptId);
        Assert.True(retried.Result.Accepted, retried.Result.Code);
        var duplicate = await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, attemptId);
        Assert.True(duplicate.Result.Duplicate);

        await using var verify = new TaslimDbContext(options);
        Assert.Equal(PaymentAttemptStatus.Succeeded, (await verify.PaymentAttempts.AsNoTracking()
            .SingleAsync(row => row.Id == attemptId)).Status);
        Assert.Equal(2, await verify.BillingPeriods.CountAsync(row => row.SubscriptionId == subscription.Subscription.Id));
        Assert.Equal(2, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
    }

    [DisposablePostgresFact]
    public async Task Unrelated_unique_violation_is_not_misclassified_as_a_retryable_renewal_race()
    {
        var subscription = await SeedSubscriptionAsync("unrelated-unique-violation");
        await ActivateAsync(subscription);
        var eventReference = $"evt-unrelated-unique-{Guid.NewGuid():N}";
        var attemptId = await CreateRenewalAttemptAsync(subscription, eventReference);
        var faultedOptions = OptionsWithInterceptor(new PostgresFailureOnceInterceptor("23505", "PK_Subscriptions"));

        var failure = await CaptureFailureAsync(async () =>
            await DeliverRenewalWebhookAsync(subscription, PeriodTwoStart, PeriodTwoEnd, eventReference, attemptId, faultedOptions));
        var updateFailure = Assert.IsType<DbUpdateException>(failure);
        var postgres = Assert.IsType<PostgresException>(updateFailure.InnerException);
        Assert.Equal("23505", postgres.SqlState);
        Assert.Equal("PK_Subscriptions", postgres.ConstraintName);

        await using var verify = new TaslimDbContext(options);
        var receipt = await verify.PaymentEvents.AsNoTracking().SingleAsync(row => row.ProviderEventReference == eventReference);
        Assert.Equal(PaymentEventStatus.Received, receipt.Status);
        Assert.Null(receipt.FailureReason);
        Assert.Equal(PaymentAttemptStatus.Created, (await verify.PaymentAttempts.AsNoTracking()
            .SingleAsync(row => row.Id == attemptId)).Status);
        Assert.False(await verify.BillingPeriods.AnyAsync(row =>
            row.SubscriptionId == subscription.Subscription.Id && row.StartsAt == PeriodTwoStart));
        Assert.Equal(1, await verify.CreditLedgerEntries.CountAsync(row => row.WorkspaceId == subscription.Workspace.Id));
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
            "fake", $"subscription:{seeded.Subscription.Id:N}", PeriodOneStart, PeriodOneEnd, "Synthetic P1 activation.");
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
        var renewalReason = periodStart == PeriodTwoStart ? "Synthetic P2 renewal."
            : periodStart == PeriodThreeStart ? "Synthetic P3 renewal."
            : "Synthetic provider renewal delivery.";
        var providerEvent = new ProviderPaymentEvent(
            providerEventReference, PaymentEventType.RenewalSucceeded, seeded.Workspace.Id, seeded.Subscription.Id,
            null, paymentAttemptId, $"payment:{providerEventReference}", 9m, "USD", periodStart.AddDays(1),
            renewalReason, $"subscription:{seeded.Subscription.Id:N}", periodStart, periodEnd, false);
        var logger = new CapturingLogger<PaymentWebhookService>();
        var webhook = new PaymentWebhookService(db, [new SyntheticPaymentProvider(providerEvent)], lifecycle,
            Options.Create(new BillingOptions { CustomerChargingEnabled = true, Provider = "fake" }),
            logger, [new SyntheticSettlementVerifier()]);
        var result = await webhook.ProcessAsync("fake", $"synthetic-webhook-payload:{providerEventReference}", "valid");
        lastWebhookException = logger.LastException;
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

    private sealed class PostgresFailureOnceInterceptor(string sqlState, string? constraintName = null) : SaveChangesInterceptor
    {
        private int armed = 1;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not null
                && eventData.Context.ChangeTracker.Entries<BillingPeriod>().Any(entry => entry.State == EntityState.Added)
                && Interlocked.Exchange(ref armed, 0) == 1)
            {
                throw new DbUpdateException(
                    "Synthetic PostgreSQL failure while persisting a renewal period.",
                    new PostgresException("Synthetic PostgreSQL failure.", "ERROR", "ERROR", sqlState,
                        constraintName: constraintName));
            }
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public Exception? LastException { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) LastException = exception;
        }

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();
            public void Dispose() { }
        }
    }

    private sealed class DisposablePostgresTheoryAttribute : TheoryAttribute
    {
        public DisposablePostgresTheoryAttribute()
        {
            var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
            if (!string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(connectionString))
            {
                Skip = "Requires the disposable PostgreSQL service configured by the API CI job.";
                return;
            }

            try
            {
                if (!string.Equals(new NpgsqlConnectionStringBuilder(connectionString).Database, "taslim_tests", StringComparison.Ordinal))
                    Skip = "Runs only against the disposable taslim_tests database configured by API CI.";
            }
            catch (ArgumentException)
            {
                Skip = "The API CI PostgreSQL test connection string is unavailable.";
            }
        }
    }

    private sealed class SyntheticSettlementVerifier : IPaymentSettlementVerifier
    {
        public string ProviderKey => "fake";

        public Task<PaymentSettlementVerification> VerifyAsync(
            PaymentAttempt attempt,
            CheckoutSession? checkoutSession,
            ProviderPaymentEvent providerEvent,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentSettlementVerification(
                ProviderReportsCompleted: true,
                ProviderPaymentReference: providerEvent.ProviderPaymentReference,
                Amount: attempt.Amount,
                Currency: attempt.Currency,
                CompletedAt: providerEvent.OccurredAt.AddHours(1),
                Reason: "Synthetic matched settlement readback.",
                ProviderConfirmsFundsSettledOrAvailable: true));
    }

    private sealed class SyntheticSignatureVerifier : IWebhookSignatureVerifier
    {
        public bool Verify(string rawPayload, string signature) => signature == "valid";
    }
}
