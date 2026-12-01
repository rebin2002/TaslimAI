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

        // P2 arrives after P3 and is redelivered under a second delivery identity.
        await RenewAsync(first, PeriodTwoStart, PeriodTwoEnd, "provider:p2:late");
        await RenewAsync(first, PeriodTwoStart, PeriodTwoEnd, "provider:p2:duplicate");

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

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref entered, 1) == 0)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class NullNotificationEventWriter : INotificationEventWriter
    {
        public Task CreateGenerationCompletedAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateGenerationFailedAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateGenerationAttentionAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateBillingPaymentFailedAsync(Guid workspaceId, Guid paymentAttemptId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
