using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Authorization;
using Taslim.Api.Billing;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Notifications;
using Taslim.Api.Persistence;

namespace Taslim.Api.Payments;

public sealed class CheckoutSessionService(
    TaslimDbContext db,
    WorkspaceAccessService access,
    IOptions<BillingOptions> options,
    IEnumerable<IPaymentProvider> providers,
    ILogger<CheckoutSessionService> logger) : ICheckoutSessionService
{
    private readonly BillingOptions settings = options.Value;

    public async Task<CheckoutSessionResult> CreateAsync(
        Guid userId,
        Guid workspaceId,
        string planCode,
        string idempotencyKey,
        string successUrl,
        string cancelUrl,
        CancellationToken cancellationToken = default)
    {
        var membership = await access.GetMembershipAsync(userId, workspaceId, cancellationToken);
        if (membership is null || membership.Role is not (WorkspaceRole.Owner or WorkspaceRole.Admin))
        {
            logger.LogWarning("Checkout request rejected because the caller is not authorized for workspace billing. WorkspaceId={WorkspaceId}; UserId={UserId}", workspaceId, userId);
            return new(false, null, null, "CHECKOUT_WORKSPACE_ACCESS_DENIED", "The caller is not authorized to manage billing for this workspace.");
        }

        if (!settings.CustomerChargingEnabled)
        {
            logger.LogInformation("Checkout request rejected because customer charging is disabled. WorkspaceId={WorkspaceId}; PlanCode={PlanCode}; ChargingEnabled={ChargingEnabled}", workspaceId, planCode, false);
            return new(false, null, null, "CHECKOUT_DISABLED", "Customer charging is intentionally disabled.");
        }

        // The session is persisted with a trimmed key, so the replay lookup must compare the
        // same normalized value. Comparing the raw request here let a replay that differed
        // only by surrounding whitespace miss the recorded session and collide with the unique
        // (WorkspaceId, IdempotencyKey) index, and it let a blank key be stored as an empty
        // value that no later request could ever match. Fail closed before any write or
        // provider call when no replay-safe key exists.
        var normalizedIdempotencyKey = (idempotencyKey ?? string.Empty).Trim();
        if (normalizedIdempotencyKey.Length == 0)
        {
            logger.LogWarning("Checkout request rejected because no replay-safe idempotency key was supplied. WorkspaceId={WorkspaceId}; PlanCode={PlanCode}", workspaceId, planCode);
            return new(false, null, null, "CHECKOUT_IDEMPOTENCY_KEY_REQUIRED", "An idempotency key is required to keep checkout requests replay-safe.");
        }

        var selectedProviderKey = settings.Provider?.Trim();
        var plan = await db.Plans.SingleOrDefaultAsync(item => item.Code == planCode && item.IsActive, cancellationToken)
            ?? throw new InvalidOperationException("The requested billing plan is not available.");
        var existing = await db.CheckoutSessions.SingleOrDefaultAsync(
            item => item.WorkspaceId == workspaceId && item.IdempotencyKey == normalizedIdempotencyKey,
            cancellationToken);
        if (existing is not null)
        {
            if (existing.PlanId != plan.Id
                || existing.Amount != plan.MonthlyPriceUsd
                || !string.Equals(existing.Currency, plan.Currency, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(existing.Provider, selectedProviderKey, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Checkout idempotency key conflicts with an existing request. WorkspaceId={WorkspaceId}; CheckoutSessionId={CheckoutSessionId}", workspaceId, existing.Id);
                return new(false, null, null, "CHECKOUT_IDEMPOTENCY_KEY_CONFLICT", "The idempotency key is already bound to a different checkout request.");
            }

            logger.LogInformation("Checkout replay rejected because the original destination is not persisted for safe replay. WorkspaceId={WorkspaceId}; CheckoutSessionId={CheckoutSessionId}", workspaceId, existing.Id);
            return new(false, existing.Id, null, "CHECKOUT_REPLAY_DESTINATION_UNAVAILABLE", "The original checkout destination is not available for safe replay.");
        }

        var provider = providers.SingleOrDefault(item => item.Key.Equals(selectedProviderKey, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            logger.LogWarning("Checkout request could not find a configured payment provider. WorkspaceId={WorkspaceId}; ProviderKey={ProviderKey}", workspaceId, settings.Provider);
            return new(false, null, null, "PAYMENT_PROVIDER_UNCONFIGURED", "A reviewed payment provider has not been configured.");
        }

        var workspace = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(item => item.Id == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException("The workspace was not found.");
        var now = DateTime.UtcNow;
        var session = new CheckoutSession
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, PlanId = plan.Id, Provider = provider.Key,
            Status = CheckoutSessionStatus.Created, IdempotencyKey = normalizedIdempotencyKey, Currency = plan.Currency,
            Amount = plan.MonthlyPriceUsd, CreatedAt = now, ExpiresAt = now.AddMinutes(30),
        };
        db.CheckoutSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            var customerReference = await db.ProviderCustomerReferences.AsNoTracking()
                .Where(item => item.WorkspaceId == workspaceId && item.Provider == provider.Key && item.IsDefault)
                .Select(item => item.ProviderCustomerReferenceValue)
                .FirstOrDefaultAsync(cancellationToken);
            var result = await provider.CreateCheckoutSessionAsync(
                new(BuildProviderIdempotencyKey(workspaceId, normalizedIdempotencyKey), plan.Code, plan.MonthlyPriceUsd, plan.Currency, customerReference, successUrl, cancelUrl),
                cancellationToken);
            session.ProviderSessionReference = result.ProviderSessionReference;
            session.Status = CheckoutSessionStatus.Open;
            session.ExpiresAt = result.ExpiresAt ?? session.ExpiresAt;
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Checkout session created. CheckoutSessionId={CheckoutSessionId}; WorkspaceId={WorkspaceId}; ProviderKey={ProviderKey}; Status={Status}", session.Id, workspaceId, provider.Key, session.Status);
            return new(true, session.Id, result.CheckoutUrl, "CHECKOUT_CREATED", null);
        }
        catch (Exception exception)
        {
            session.Status = CheckoutSessionStatus.Failed;
            session.FailureReason = "Checkout provider request failed; no customer charge was confirmed.";
            await db.SaveChangesAsync(cancellationToken);
            logger.LogError(exception, "Checkout provider request failed. CheckoutSessionId={CheckoutSessionId}; WorkspaceId={WorkspaceId}; ProviderKey={ProviderKey}; ChargingEnabled={ChargingEnabled}", session.Id, workspaceId, provider.Key, settings.CustomerChargingEnabled);
            throw new InvalidOperationException(session.FailureReason, exception);
        }
    }

    private static string BuildProviderIdempotencyKey(Guid workspaceId, string normalizedClientKey)
    {
        // Domain-separate and hash the outbound value to keep it stable across retries,
        // isolated across workspaces, and bounded independently of client key length.
        var material = Encoding.UTF8.GetBytes($"taslim.checkout.v1\0{workspaceId:N}\0{normalizedClientKey}");
        return Convert.ToHexString(SHA256.HashData(material)).ToLowerInvariant();
    }
}

public sealed class PaymentLifecycleService(TaslimDbContext db, ICreditLedgerService creditLedger, INotificationEventWriter notifications, ILogger<PaymentLifecycleService> logger) : IPaymentLifecycleService
{
    public async Task<PaymentAttempt> RecordPaymentAttemptAsync(
        Guid workspaceId, string provider, string idempotencyKey, decimal amount, string currency,
        PaymentAttemptStatus status = PaymentAttemptStatus.Created, Guid? subscriptionId = null,
        Guid? checkoutSessionId = null, string? providerPaymentReference = null, string? failureCode = null,
        string? failureReason = null, CancellationToken cancellationToken = default)
    {
        ValidateReason(provider, nameof(provider));
        ValidateReason(idempotencyKey, nameof(idempotencyKey));
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
        var normalizedProvider = provider.Trim();
        var normalizedKey = idempotencyKey.Trim();
        var normalizedCurrency = NormalizeCurrency(currency);
        var normalizedProviderReference = string.IsNullOrWhiteSpace(providerPaymentReference) ? null : providerPaymentReference.Trim();
        var existing = await db.PaymentAttempts.SingleOrDefaultAsync(
            item => item.WorkspaceId == workspaceId && item.IdempotencyKey == normalizedKey,
            cancellationToken);
        if (existing is not null)
        {
            EnsurePaymentAttemptReplayMatches(existing, normalizedProvider, amount, normalizedCurrency, subscriptionId, checkoutSessionId, normalizedProviderReference);
            return existing;
        }
        if (subscriptionId.HasValue && !await db.Subscriptions.AnyAsync(item => item.Id == subscriptionId.Value && item.WorkspaceId == workspaceId, cancellationToken))
            throw new InvalidOperationException("The subscription belongs to a different workspace or was not found.");
        if (checkoutSessionId.HasValue && !await db.CheckoutSessions.AnyAsync(item => item.Id == checkoutSessionId.Value && item.WorkspaceId == workspaceId, cancellationToken))
            throw new InvalidOperationException("The checkout session belongs to a different workspace or was not found.");
        if (!string.IsNullOrWhiteSpace(providerPaymentReference))
        {
            var byProviderReference = await db.PaymentAttempts.SingleOrDefaultAsync(
                item => item.Provider == normalizedProvider && item.ProviderPaymentReference == normalizedProviderReference,
                cancellationToken);
            if (byProviderReference is not null)
            {
                if (byProviderReference.WorkspaceId != workspaceId)
                    throw new InvalidOperationException("The provider payment reference is already associated with another workspace.");
                EnsurePaymentAttemptReplayMatches(byProviderReference, normalizedProvider, amount, normalizedCurrency, subscriptionId, checkoutSessionId, normalizedProviderReference);
                return byProviderReference;
            }
        }

        var now = DateTime.UtcNow;
        var attempt = new PaymentAttempt
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, SubscriptionId = subscriptionId,
            CheckoutSessionId = checkoutSessionId, Provider = normalizedProvider,
            ProviderPaymentReference = normalizedProviderReference, Status = status,
            Amount = amount, Currency = normalizedCurrency, IdempotencyKey = normalizedKey,
            FailureCode = failureCode?.Trim(), FailureReason = failureReason?.Trim(), CreatedAt = now, UpdatedAt = now,
            SucceededAt = status == PaymentAttemptStatus.Succeeded ? now : null,
        };
        db.PaymentAttempts.Add(attempt);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Payment attempt recorded. PaymentAttemptId={PaymentAttemptId}; WorkspaceId={WorkspaceId}; ProviderKey={Provider}; Status={Status}; Amount={Amount}; Currency={Currency}", attempt.Id, workspaceId, attempt.Provider, attempt.Status, attempt.Amount, attempt.Currency);
        return attempt;
    }

    public async Task<PaymentAttempt> MarkPaymentFailedAsync(Guid workspaceId, Guid paymentAttemptId, string failureCode, string reason, CancellationToken cancellationToken = default)
    {
        ValidateReason(failureCode, nameof(failureCode));
        ValidateReason(reason, nameof(reason));
        var attempt = await GetAttemptAsync(workspaceId, paymentAttemptId, cancellationToken);
        if (attempt.Status == PaymentAttemptStatus.Failed)
        {
            if (string.Equals(attempt.FailureCode, failureCode.Trim(), StringComparison.Ordinal) && string.Equals(attempt.FailureReason, reason.Trim(), StringComparison.Ordinal))
                return attempt;
            throw new InvalidOperationException("The payment attempt has already been recorded as failed with different details.");
        }
        if (attempt.Status is PaymentAttemptStatus.Refunded or PaymentAttemptStatus.PartiallyRefunded)
            throw new InvalidOperationException("A refunded payment attempt cannot be marked failed.");
        if (attempt.Status == PaymentAttemptStatus.Succeeded)
            throw new InvalidOperationException("A succeeded payment attempt cannot be marked failed.");
        attempt.Status = PaymentAttemptStatus.Failed;
        attempt.FailureCode = failureCode.Trim();
        attempt.FailureReason = reason.Trim();
        attempt.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogWarning("Payment attempt failed. PaymentAttemptId={PaymentAttemptId}; WorkspaceId={WorkspaceId}; FailureCode={FailureCode}", paymentAttemptId, workspaceId, failureCode);
        if (attempt.SubscriptionId.HasValue)
        {
            var subscription = await db.Subscriptions.SingleOrDefaultAsync(item => item.Id == attempt.SubscriptionId && item.WorkspaceId == workspaceId, cancellationToken);
            if (subscription is not null && subscription.Status == SubscriptionStatus.Active)
            {
                subscription.Status = SubscriptionStatus.PastDue;
                subscription.UpdatedAt = DateTime.UtcNow;
                AddLifecycleEvent(subscription, SubscriptionLifecycleEventType.PaymentFailed, "payment", reason);
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        try
        {
            await notifications.CreateBillingPaymentFailedAsync(workspaceId, paymentAttemptId, cancellationToken);
        }
        catch (Exception)
        {
            // Billing state remains authoritative even if an in-app attention record cannot be written.
        }
        return attempt;
    }

    public async Task<PaymentAttempt> MarkPaymentSucceededAsync(Guid workspaceId, Guid paymentAttemptId, string reason, CancellationToken cancellationToken = default)
    {
        ValidateReason(reason, nameof(reason));
        var attempt = await GetAttemptAsync(workspaceId, paymentAttemptId, cancellationToken);
        if (attempt.Status == PaymentAttemptStatus.Succeeded) return attempt;
        if (attempt.Status is PaymentAttemptStatus.Failed or PaymentAttemptStatus.Cancelled or PaymentAttemptStatus.Refunded or PaymentAttemptStatus.PartiallyRefunded)
            throw new InvalidOperationException("A terminal payment attempt cannot be marked succeeded again.");
        attempt.Status = PaymentAttemptStatus.Succeeded;
        attempt.FailureCode = null;
        attempt.FailureReason = null;
        attempt.SucceededAt = DateTime.UtcNow;
        attempt.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Payment attempt succeeded. PaymentAttemptId={PaymentAttemptId}; WorkspaceId={WorkspaceId}; Provider={Provider}", paymentAttemptId, workspaceId, attempt.Provider);
        return attempt;
    }

    public async Task<Subscription> ActivateSubscriptionAsync(Guid workspaceId, Guid subscriptionId, Guid planId, string provider, string providerSubscriptionReference, DateTime periodStart, DateTime periodEnd, string reason, CancellationToken cancellationToken = default)
    {
        // Both boundaries are normalised at the entry, before anything reads them, so the identity, the
        // ordering check, the persisted columns and the expiry all describe one instant. Existing UTC
        // whole-second input - every caller in the shipped code today - is unaffected.
        periodStart = ToStoreInstant(periodStart);
        periodEnd = ToStoreInstant(periodEnd);
        ValidatePeriod(periodStart, periodEnd);
        ValidateReason(reason, nameof(reason));
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var subscription = await GetSubscriptionAsync(workspaceId, subscriptionId, cancellationToken);
        var plan = await db.Plans.SingleOrDefaultAsync(item => item.Id == planId && item.IsActive, cancellationToken)
            ?? throw new InvalidOperationException("The subscription plan is not available.");
        subscription.PlanId = plan.Id;
        subscription.BillingProvider = provider.Trim();
        subscription.ProviderSubscriptionReference = providerSubscriptionReference.Trim();
        subscription.Status = SubscriptionStatus.Active;
        subscription.CancelAtPeriodEnd = false;
        subscription.CurrentPeriodStart = periodStart;
        subscription.CurrentPeriodEnd = periodEnd;
        subscription.NextRenewalAt = periodEnd;
        subscription.UpdatedAt = DateTime.UtcNow;
        AddLifecycleEvent(subscription, SubscriptionLifecycleEventType.Activated, provider, reason);
        await db.SaveChangesAsync(cancellationToken);
        await EnsurePeriodAndGrantAsync(subscription, plan, periodStart, periodEnd, $"subscription activation: {reason}", cancellationToken);
        if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
        return subscription;
    }

    public async Task<Subscription> RenewSubscriptionAsync(Guid workspaceId, Guid subscriptionId, DateTime periodStart, DateTime periodEnd, string idempotencyKey, string reason, CancellationToken cancellationToken = default)
    {
        // As in ActivateSubscriptionAsync: one instant, one representation, taken before the ordering
        // check and before the row is written.
        periodStart = ToStoreInstant(periodStart);
        periodEnd = ToStoreInstant(periodEnd);
        ValidatePeriod(periodStart, periodEnd);
        ValidateReason(idempotencyKey, nameof(idempotencyKey));
        ValidateReason(reason, nameof(reason));
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var subscription = await GetSubscriptionAsync(workspaceId, subscriptionId, cancellationToken);
        if (periodEnd < subscription.CurrentPeriodEnd)
        {
            // A late renewal remains a real historical payment: record its audit and provision
            // its period/credit lot, but do not let it reactivate, cancel, or otherwise rewrite
            // the subscription state that already describes a newer billing period.
            var historicalPlan = await db.Plans.SingleAsync(item => item.Id == subscription.PlanId, cancellationToken);
            AddLifecycleEvent(subscription, SubscriptionLifecycleEventType.Renewed, "payment", reason);
            await db.SaveChangesAsync(cancellationToken);
            await EnsurePeriodAndGrantAsync(subscription, historicalPlan, periodStart, periodEnd,
                $"subscription renewal: {reason}", cancellationToken);
            if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
            return subscription;
        }
        if (subscription.CancelAtPeriodEnd)
        {
            subscription.Status = SubscriptionStatus.Cancelled;
            subscription.UpdatedAt = DateTime.UtcNow;
            AddLifecycleEvent(subscription, SubscriptionLifecycleEventType.Cancelled, "payment", reason);
            await db.SaveChangesAsync(cancellationToken);
            if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
            return subscription;
        }
        var plan = await db.Plans.SingleAsync(item => item.Id == subscription.PlanId, cancellationToken);
        subscription.Status = SubscriptionStatus.Active;
        // Provider renewal events can arrive out of order. Always provision the delivered period
        // below (an older period may need to be recorded as expired), but only advance the
        // subscription summary when this period ends after the one already recorded. In
        // particular, a late P2 event must not replace P3 or move NextRenewalAt backwards.
        if (periodEnd > subscription.CurrentPeriodEnd)
        {
            subscription.CurrentPeriodStart = periodStart;
            subscription.CurrentPeriodEnd = periodEnd;
            subscription.NextRenewalAt = periodEnd;
        }
        subscription.UpdatedAt = DateTime.UtcNow;
        AddLifecycleEvent(subscription, SubscriptionLifecycleEventType.Renewed, "payment", reason);
        await db.SaveChangesAsync(cancellationToken);
        await EnsurePeriodAndGrantAsync(subscription, plan, periodStart, periodEnd, $"subscription renewal: {reason}", cancellationToken);
        if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
        return subscription;
    }

    public async Task<PaymentRefund> RecordRefundAsync(Guid workspaceId, Guid paymentAttemptId, string provider, decimal amount, string currency, string idempotencyKey, string reason, string? providerRefundReference = null, CancellationToken cancellationToken = default)
    {
        ValidateReason(provider, nameof(provider));
        ValidateReason(idempotencyKey, nameof(idempotencyKey));
        ValidateReason(reason, nameof(reason));
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
        var normalizedProvider = provider.Trim();
        var normalizedCurrency = NormalizeCurrency(currency);
        var normalizedKey = idempotencyKey.Trim();
        var normalizedReason = reason.Trim();
        var normalizedProviderReference = string.IsNullOrWhiteSpace(providerRefundReference) ? null : providerRefundReference.Trim();
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var existing = await db.PaymentRefunds.SingleOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.IdempotencyKey == normalizedKey, cancellationToken);
        if (existing is not null)
        {
            EnsureRefundReplayMatches(existing, paymentAttemptId, normalizedProvider, amount, normalizedCurrency, normalizedReason, normalizedProviderReference);
            if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
            return existing;
        }
        if (normalizedProviderReference is not null)
        {
            var duplicateReference = await db.PaymentRefunds.SingleOrDefaultAsync(item => item.Provider == normalizedProvider && item.ProviderRefundReference == normalizedProviderReference, cancellationToken);
            if (duplicateReference is not null)
            {
                if (duplicateReference.WorkspaceId != workspaceId)
                    throw new InvalidOperationException("The provider refund reference is already associated with another workspace.");
                EnsureRefundReplayMatches(duplicateReference, paymentAttemptId, normalizedProvider, amount, normalizedCurrency, normalizedReason, normalizedProviderReference);
                if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
                return duplicateReference;
            }
        }
        var attempt = await GetAttemptAsync(workspaceId, paymentAttemptId, cancellationToken);
        if (attempt.Status is not (PaymentAttemptStatus.Succeeded or PaymentAttemptStatus.PartiallyRefunded))
            throw new InvalidOperationException("Only a succeeded payment attempt can be refunded.");
        if (!string.Equals(attempt.Provider, normalizedProvider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The refund provider does not match the payment attempt.");
        if (!string.Equals(attempt.Currency, normalizedCurrency, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The refund currency does not match the payment attempt.");
        var refundedAmounts = await db.PaymentRefunds
            .Where(item => item.PaymentAttemptId == attempt.Id && item.Status == PaymentRefundStatus.Succeeded)
            .Select(item => item.Amount)
            .ToListAsync(cancellationToken);
        var refundedAmount = refundedAmounts.Sum();
        if (amount > attempt.Amount - refundedAmount)
            throw new InvalidOperationException("The refund exceeds the remaining refundable payment amount.");
        var totalRefundedAmount = refundedAmount + amount;
        var now = DateTime.UtcNow;
        var refund = new PaymentRefund
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, PaymentAttemptId = attempt.Id, Provider = normalizedProvider,
            ProviderRefundReference = normalizedProviderReference, Status = PaymentRefundStatus.Succeeded,
            Amount = amount, Currency = normalizedCurrency, IdempotencyKey = normalizedKey,
            Reason = normalizedReason, CreatedAt = now, UpdatedAt = now, CompletedAt = now,
        };
        db.PaymentRefunds.Add(refund);
        attempt.Status = totalRefundedAmount >= attempt.Amount ? PaymentAttemptStatus.Refunded : PaymentAttemptStatus.PartiallyRefunded;
        attempt.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        // A partial monetary refund has no reviewed credit-conversion policy. Do
        // not reverse the entire purchased grant until the payment is fully
        // refunded; otherwise a $1 refund could restore all $9-plan credits.
        if (attempt.CreditLedgerEntryId.HasValue && totalRefundedAmount >= attempt.Amount)
        {
            await creditLedger.RefundAsync(workspaceId, attempt.CreditLedgerEntryId.Value, $"refund:{refund.Id}", $"Payment refund {refund.Id}: {reason}", cancellationToken: cancellationToken);
        }
        if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
        logger.LogInformation("Payment refund recorded. PaymentRefundId={PaymentRefundId}; PaymentAttemptId={PaymentAttemptId}; WorkspaceId={WorkspaceId}; Status={Status}", refund.Id, paymentAttemptId, workspaceId, refund.Status);
        return refund;
    }

    public async Task SetCancelAtPeriodEndAsync(Guid workspaceId, Guid subscriptionId, bool cancelAtPeriodEnd, string reason, CancellationToken cancellationToken = default)
    {
        ValidateReason(reason, nameof(reason));
        var subscription = await GetSubscriptionAsync(workspaceId, subscriptionId, cancellationToken);
        subscription.CancelAtPeriodEnd = cancelAtPeriodEnd;
        subscription.UpdatedAt = DateTime.UtcNow;
        AddLifecycleEvent(subscription, SubscriptionLifecycleEventType.CancelRequested, "account", reason);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task CancelSubscriptionAsync(Guid workspaceId, Guid subscriptionId, string reason, CancellationToken cancellationToken = default)
    {
        ValidateReason(reason, nameof(reason));
        var subscription = await GetSubscriptionAsync(workspaceId, subscriptionId, cancellationToken);
        subscription.Status = SubscriptionStatus.Cancelled;
        subscription.CancelAtPeriodEnd = false;
        subscription.UpdatedAt = DateTime.UtcNow;
        AddLifecycleEvent(subscription, SubscriptionLifecycleEventType.Cancelled, "payment", reason);
        await db.SaveChangesAsync(cancellationToken);
    }

    private void AddLifecycleEvent(Subscription subscription, SubscriptionLifecycleEventType type, string source, string reason)
    {
        db.SubscriptionLifecycleEvents.Add(new SubscriptionLifecycleEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = subscription.WorkspaceId, SubscriptionId = subscription.Id,
            Type = type, Source = source, Reason = reason.Trim(), CreatedAt = DateTime.UtcNow,
        });
    }

    private async Task EnsurePeriodAndGrantAsync(Subscription subscription, Plan plan, DateTime periodStart, DateTime periodEnd, string reason, CancellationToken cancellationToken)
    {
        var period = await db.BillingPeriods.SingleOrDefaultAsync(item => item.SubscriptionId == subscription.Id && item.StartsAt == periodStart, cancellationToken);
        var successorExists = await db.BillingPeriods.AnyAsync(item =>
            item.SubscriptionId == subscription.Id && item.StartsAt >= periodEnd, cancellationToken);
        if (period is null)
        {
            // Provider events can arrive out of order. An older period first seen after
            // its successor already exists has passed its closure boundary.
            period = new BillingPeriod
            {
                // Identity, not entropy: the primary key is a function of the same natural key that
                // the durable unique index on BillingPeriod (SubscriptionId, StartsAt) already treats
                // as one period. See RenewalPeriodIdentity for why that is the concurrency guard.
                Id = RenewalPeriodIdentity(subscription.Id, periodStart), SubscriptionId = subscription.Id,
                Status = successorExists ? BillingPeriodStatus.Expired : BillingPeriodStatus.Open,
                ClosedAt = successorExists ? periodEnd : null,
                StartsAt = periodStart, EndsAt = periodEnd, IncludedCredits = plan.MonthlyCreditAllowance, CreatedAt = DateTime.UtcNow,
            };
            db.BillingPeriods.Add(period);
            await db.SaveChangesAsync(cancellationToken);
        }
        else if (successorExists && period.Status == BillingPeriodStatus.Open)
        {
            // A replay can encounter a legacy/open audit row that predates out-of-order
            // expiration. Once its successor is durable, close the historical row without
            // touching the subscription summary or changing the period's grant identity.
            period.Status = BillingPeriodStatus.Expired;
            period.ClosedAt = period.EndsAt;
            await db.SaveChangesAsync(cancellationToken);
        }
        await ExpireEndedPeriodsAsync(subscription.Id, period.Id, periodStart, cancellationToken);
        var idempotencyKey = $"included:{subscription.Id}:{period.Id}";
        await creditLedger.GrantAsync(subscription.WorkspaceId, CreditEntitlementType.IncludedMonthly, plan.MonthlyCreditAllowance,
            idempotencyKey, reason, periodEnd, period.Id, sourceReference: subscription.ProviderSubscriptionReference, cancellationToken: cancellationToken);
    }

    // Rollover boundary state. A billing period ends when the next one opens: the included
    // entitlement granted into it already stops being spendable at that boundary, so the
    // auditable period row has to record the same fact instead of staying Open forever.
    // Only boundaries that end at or before the period being provisioned expire, so a
    // redelivered event for an older period can never walk a later, still-open period back
    // in time, and an already-closed period is never reopened or re-closed by a replay.
    private async Task ExpireEndedPeriodsAsync(Guid subscriptionId, Guid currentPeriodId, DateTime periodStart, CancellationToken cancellationToken)
    {
        var ended = await db.BillingPeriods
            .Where(item => item.SubscriptionId == subscriptionId && item.Id != currentPeriodId && item.Status == BillingPeriodStatus.Open && item.EndsAt <= periodStart)
            .ToListAsync(cancellationToken);
        if (ended.Count == 0) return;
        foreach (var item in ended)
        {
            item.Status = BillingPeriodStatus.Expired;
            item.ClosedAt = item.EndsAt;
        }
        await db.SaveChangesAsync(cancellationToken);
    }
    private async Task<PaymentAttempt> GetAttemptAsync(Guid workspaceId, Guid id, CancellationToken cancellationToken) =>
        await db.PaymentAttempts.SingleOrDefaultAsync(item => item.Id == id && item.WorkspaceId == workspaceId, cancellationToken)
        ?? throw new InvalidOperationException("The payment attempt was not found.");

    private async Task<Subscription> GetSubscriptionAsync(Guid workspaceId, Guid id, CancellationToken cancellationToken) =>
        await db.Subscriptions.SingleOrDefaultAsync(item => item.Id == id && item.WorkspaceId == workspaceId, cancellationToken)
        ?? throw new InvalidOperationException("The subscription was not found.");

    private static void EnsurePaymentAttemptReplayMatches(
        PaymentAttempt existing, string provider, decimal amount, string currency,
        Guid? subscriptionId, Guid? checkoutSessionId, string? providerPaymentReference)
    {
        if (!string.Equals(existing.Provider, provider, StringComparison.OrdinalIgnoreCase) ||
            existing.Amount != amount ||
            !string.Equals(existing.Currency, currency, StringComparison.OrdinalIgnoreCase) ||
            existing.SubscriptionId != subscriptionId ||
            existing.CheckoutSessionId != checkoutSessionId ||
            !string.Equals(existing.ProviderPaymentReference, providerPaymentReference, StringComparison.Ordinal))
            throw new InvalidOperationException("The payment attempt idempotency key belongs to a different payment.");
    }

    private static void EnsureRefundReplayMatches(
        PaymentRefund existing, Guid paymentAttemptId, string provider, decimal amount, string currency, string reason, string? providerRefundReference)
    {
        if (existing.PaymentAttemptId != paymentAttemptId ||
            !string.Equals(existing.Provider, provider, StringComparison.OrdinalIgnoreCase) ||
            existing.Amount != amount ||
            !string.Equals(existing.Currency, currency, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(existing.Reason, reason, StringComparison.Ordinal) ||
            !string.Equals(existing.ProviderRefundReference, providerRefundReference, StringComparison.Ordinal))
            throw new InvalidOperationException("The refund idempotency key belongs to a different refund.");
    }

    private static string NormalizeCurrency(string value)
    {
        ValidateReason(value, nameof(value));
        var normalized = value.Trim().ToUpperInvariant();
        if (normalized.Length != 3) throw new ArgumentException("Currency must be a three-letter code.", nameof(value));
        return normalized;
    }

    private static void ValidateReason(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("An auditable value is required.", name);
    }

    // The renewal identity is a name-based (RFC 9562 version 5 style) UUID over the durable natural
    // key of a renewal - the subscription, and the period it renews - instead of per-delivery
    // entropy. It changes nothing about what a period *is*; it only makes the minting of its primary
    // key a function of that identity.
    //
    // Why that matters: `included:{subscriptionId}:{periodId}` is the key the credit ledger
    // deduplicates on, and with a `Guid.NewGuid()` period id two deliveries that each read "no such
    // period" computed two *different* grant keys. A unique index cannot refuse a collision that does
    // not exist, so across two independent transactions the ledger guard was inert and the invariant
    // rested entirely on the BillingPeriod index - proven by the mutation test in PR #1094, where
    // dropping that index pays the workspace the monthly allowance twice.
    //
    // Deriving the key from the identity makes the collision real, so a duplicate delivery is now
    // refused by durable constraints that already exist - the BillingPeriod primary key and the
    // unique indexes on CreditEntitlements and CreditLedgerEntries (WorkspaceId, IdempotencyKey) -
    // rather than by one index alone. No schema change, no migration, no new lock protocol, no
    // provider call and no monetary value changes: the granted amount is still
    // plan.MonthlyCreditAllowance and the audit reason is still the caller's string.
    //
    // Rows created before this derivation are unaffected: the lookup above still finds them first and
    // their stored id keeps producing the historical grant key. The name is over the instant at the
    // resolution the store keeps it at, because two representations of one instant denote one renewal
    // period - exactly what the unique index on (SubscriptionId, StartsAt) enforces. The quantising
    // that makes that true on both sides of the persistence boundary is StoreResolutionTicks.
    internal static Guid RenewalPeriodIdentity(Guid subscriptionId, DateTime periodStart)
    {
        var name = Encoding.UTF8.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"taslim:billing-period:v1:{subscriptionId:N}:{StoreResolutionTicks(periodStart)}"));
        var digest = SHA1.HashData(name);
        digest[6] = (byte)((digest[6] & 0x0F) | 0x50); // version 5 (name-based)
        digest[8] = (byte)((digest[8] & 0x3F) | 0x80); // RFC 4122 variant
        // Parsed from hex so the byte order is the RFC 4122 order that PostgreSQL also displays,
        // rather than whatever an overload or platform endianness convention happens to select. A
        // silently constant identity would be worse than the bug this replaces, so the derivation is
        // pinned by a golden value in BillingRenewalPeriodIdentityTests.
        return Guid.Parse(Convert.ToHexString(digest.AsSpan(0, 16)).ToLowerInvariant());
    }

    // The ticks a renewal period is named over, expressed at the resolution a BillingPeriod row can
    // actually hold.
    //
    // A .NET DateTime carries 100-nanosecond ticks; the timestamp column the period is stored in
    // carries microseconds, and the provider discards the finer digits on the way in - measured
    // against this exact stack rather than assumed: a start at base+7 ticks is stored as base, while
    // base+15 is stored as base+10. So a boundary that reaches this derivation still holding
    // sub-microsecond precision - one computed in memory by the renewal path instead of read back
    // from the row it describes - names a value no stored row can ever reproduce.
    //
    // That matters because the identity is the second line of defence, not the first. The durable
    // unique index on (SubscriptionId, StartsAt) is what actually refuses a duplicate allowance; the
    // identity exists so a duplicate delivery collides on the BillingPeriod primary key as well,
    // which is the defence PR #1094 proved was missing while the period id was per-delivery entropy.
    // A derivation the store cannot recompute quietly removes that second collision: the two
    // deliveries mint two keys, the primary key accepts both, and the invariant rests on one index
    // again. Quantising to the stored resolution makes the collision real for every representation
    // of the same persisted instant.
    //
    // Nothing that works today changes. Whole-second boundaries - what an activation or a renewal
    // computes, and what every existing row holds - are already multiples of ten ticks, so existing
    // ids, the grant keys derived from them and the golden value pinned by
    // BillingRenewalPeriodIdentityTests are byte-identical before and after this.
    private const long TicksPerMicrosecond = 10;
    internal static long StoreResolutionTicks(DateTime value)
    {
        return ToStoreInstant(value).Ticks;
    }

    // One instant, one representation of it, at the resolution the billing row can hold.
    //
    // A local value is converted to UTC and a value that names no offset is read as UTC. This is not
    // the provider doing the work for us - it does the opposite. Measured on this stack with the
    // shipped renewal path on a host at UTC-5: writing a boundary whose Kind is Local or Unspecified
    // is refused outright ("Cannot write DateTime with Kind=Local to PostgreSQL type 'timestamp with
    // time zone', only UTC is supported"), and an offset-bearing webhook timestamp parsed by
    // System.Text.Json arrives as Kind=Local. Normalising at the entry is therefore what lets such a
    // renewal persist on a non-UTC host at all, and what keeps the identity, the ordering check, the
    // stored row and the entitlement expiry on one instant instead of on two spellings of it.
    //
    // The ticks are then floored to whole microseconds, because that is what the column keeps:
    // measured through this same path, a start at base+7 ticks is stored as base and base+15 as
    // base+10. A boundary that reached the identity still holding those digits named a value no
    // stored row could reproduce, which is the half of the finding the quantising closes.
    //
    // Nothing that works today moves. Whole-second UTC boundaries - what an activation or a renewal
    // computes, and what every existing row holds - are already multiples of ten ticks, so existing
    // ids, the grant keys derived from them and the golden value pinned by
    // BillingRenewalPeriodIdentityTests are byte-identical before and after this.
    internal static DateTime ToStoreInstant(DateTime value)
    {
        var instant = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
        return new DateTime(instant.Ticks / TicksPerMicrosecond * TicksPerMicrosecond, DateTimeKind.Utc);
    }

    private static void ValidatePeriod(DateTime start, DateTime end)
    {
        // Compared on the normalised instants rather than on the raw DateTime values: the built-in
        // ordering ignores Kind, so a start arriving as the offset-bearing form a webhook payload
        // parses into and an end arriving in UTC can be ordered by their wall-clock digits instead of
        // by time whenever the host offset is not the one the payload carried. Both sides go through
        // the same normalising the identity uses, so the ordering decision and the identity decision
        // are taken on one representation of the period.
        if (StoreResolutionTicks(end) <= StoreResolutionTicks(start))
        {
            throw new ArgumentException("The billing period must end after it starts.");
        }
    }
}

/// <summary>
/// A provider's authenticated API lookup result. ProviderReportsCompleted and CompletedAt alone
/// are not proof of final funds. The final-funds flag must only be true when the provider API
/// affirmatively confirms its final captured/settled/available-to-merchant state; never infer it
/// from a completed checkout link or timestamp.
/// </summary>
public sealed record PaymentSettlementVerification(
    bool ProviderReportsCompleted,
    string? ProviderPaymentReference,
    decimal? Amount,
    string? Currency,
    DateTime? CompletedAt,
    string? Reason = null,
    bool ProviderConfirmsFundsSettledOrAvailable = false);

public interface IPaymentSettlementVerifier
{
    string ProviderKey { get; }

    Task<PaymentSettlementVerification> VerifyAsync(
        PaymentAttempt attempt,
        CheckoutSession? checkoutSession,
        ProviderPaymentEvent providerEvent,
        CancellationToken cancellationToken = default);
}

public enum PaymentRefundVerificationOutcome
{
    NotFound,
    Pending,
    NotRefunded,
    Mismatch,
    Unknown,
    ProviderRefunded,
}

public sealed record PaymentRefundVerification(
    PaymentRefundVerificationOutcome Outcome,
    string? ProviderRefundReference,
    string? ProviderPaymentReference,
    string? ProviderOrderReference,
    decimal? Amount,
    string? Currency,
    string? ProviderStatus,
    string? Reason);

public interface IPaymentRefundVerifier
{
    string ProviderKey { get; }

    Task<PaymentRefundVerification> VerifyAsync(
        PaymentAttempt attempt,
        CheckoutSession? checkoutSession,
        ProviderPaymentEvent providerEvent,
        CancellationToken cancellationToken = default);
}

public sealed class PaymentWebhookService(
    TaslimDbContext db,
    IEnumerable<IPaymentProvider> providers,
    IPaymentLifecycleService lifecycle,
    IOptions<BillingOptions> options,
    ILogger<PaymentWebhookService> logger,
    IEnumerable<IPaymentSettlementVerifier>? settlementVerifiers = null,
    IEnumerable<IPaymentRefundVerifier>? refundVerifiers = null) : IPaymentWebhookService
{
    private const string RetryableDatabaseRaceFailureReason = "Transient database race; authentic redelivery can retry this event.";

    private readonly BillingOptions settings = options.Value;
    private readonly IPaymentSettlementVerifier[] settlementVerifierList = settlementVerifiers?.ToArray() ?? [];
    private readonly IPaymentRefundVerifier[] refundVerifierList = refundVerifiers?.ToArray() ?? [];

    public async Task<WebhookProcessingResult> ProcessAsync(string providerKey, string rawPayload, string signature, CancellationToken cancellationToken = default)
    {
        var configuredProvider = settings.Provider?.Trim();
        if (!settings.CustomerChargingEnabled)
        {
            logger.LogInformation("Payment webhook rejected because customer charging is disabled. ProviderKey={ProviderKey}", providerKey);
            return new(false, false, "PAYMENT_WEBHOOK_DISABLED", null, "Customer charging is intentionally disabled.");
        }

        if (string.IsNullOrWhiteSpace(configuredProvider)
            || string.Equals(configuredProvider, "unconfigured", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(configuredProvider, providerKey.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Payment webhook rejected because the provider is not the selected launch provider. ProviderKey={ProviderKey}; ConfiguredProvider={ConfiguredProvider}", providerKey, configuredProvider ?? "none");
            return new(false, false, "PAYMENT_PROVIDER_UNCONFIGURED", null, "The payment provider is not configured.");
        }

        var provider = providers.SingleOrDefault(item => item.Key.Equals(configuredProvider, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            logger.LogWarning("Payment webhook rejected because provider is unconfigured. ProviderKey={ProviderKey}", providerKey);
            return new(false, false, "PAYMENT_PROVIDER_UNCONFIGURED", null, "The payment provider is not configured.");
        }
        if (string.IsNullOrWhiteSpace(rawPayload) || !provider.WebhookSignatureVerifier.Verify(rawPayload, signature))
        {
            logger.LogWarning("Payment webhook signature verification failed. ProviderKey={ProviderKey}; PayloadPresent={PayloadPresent}", provider.Key, !string.IsNullOrWhiteSpace(rawPayload));
            return new(false, false, "WEBHOOK_SIGNATURE_INVALID", null, "The webhook signature could not be verified.");
        }

        ProviderPaymentEvent parsed;
        try
        {
            parsed = provider.ParseWebhook(rawPayload);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Payment webhook payload could not be parsed. Provider={Provider}", provider.Key);
            return new(false, false, "WEBHOOK_PAYLOAD_INVALID", null, "The payment event payload is invalid.");
        }

        if (string.IsNullOrWhiteSpace(parsed.ProviderEventReference) || parsed.ProviderEventReference.Length > 240 || parsed.ProviderEventReference.Any(char.IsControl))
            return new(false, false, "WEBHOOK_EVENT_REFERENCE_INVALID", null, "The provider event reference is invalid.");

        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawPayload)));
        PaymentEvent paymentEvent;
        var existingEvent = await db.PaymentEvents.AsNoTracking().SingleOrDefaultAsync(item => item.Provider == provider.Key && item.ProviderEventReference == parsed.ProviderEventReference, cancellationToken);
        if (existingEvent is not null)
        {
            var existingDisposition = ResolveExistingEvent(existingEvent, payloadHash, provider.Key);
            if (existingDisposition is not null)
                return existingDisposition;
            paymentEvent = existingEvent;
        }
        else
        {
            paymentEvent = new PaymentEvent
            {
                Id = Guid.NewGuid(), Provider = provider.Key, ProviderEventReference = parsed.ProviderEventReference,
                Type = parsed.Type, Status = PaymentEventStatus.Received,
                // Do not attach untrusted provider-supplied IDs to local foreign keys before
                // verifying that they exist. The signed raw payload preserves the original IDs.
                WorkspaceId = null, SubscriptionId = null, CheckoutSessionId = null, PaymentAttemptId = null,
                PayloadHash = payloadHash,
                PayloadJson = rawPayload.Length > 100_000 ? rawPayload[..100_000] : rawPayload,
                SignatureVerified = true, Reason = parsed.Reason, OccurredAt = parsed.OccurredAt, ReceivedAt = DateTime.UtcNow,
            };
            db.PaymentEvents.Add(paymentEvent);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                var concurrentEvent = await db.PaymentEvents.AsNoTracking().SingleOrDefaultAsync(
                    item => item.Provider == provider.Key && item.ProviderEventReference == parsed.ProviderEventReference,
                    CancellationToken.None);
                if (concurrentEvent is null)
                    throw;
                var concurrentDisposition = ResolveExistingEvent(concurrentEvent, payloadHash, provider.Key);
                if (concurrentDisposition is not null)
                    return concurrentDisposition;
                paymentEvent = concurrentEvent;
            }
            logger.LogInformation("Signed payment webhook receipt persisted. ProviderKey={ProviderKey}; PaymentEventId={PaymentEventId}; EventType={EventType}", provider.Key, paymentEvent.Id, paymentEvent.Type);
        }

        // Keep an authenticated but locally unresolvable event in Received so a later provider
        // retry can succeed if the corresponding local object is created or restored.
        if (parsed.WorkspaceId.HasValue && !await db.Workspaces.AsNoTracking().AnyAsync(item => item.Id == parsed.WorkspaceId.Value, cancellationToken))
            return new(false, false, "PAYMENT_REFERENCE_PENDING", paymentEvent.Id, "The referenced workspace is not available yet.");
        if (parsed.PaymentAttemptId.HasValue && !await db.PaymentAttempts.AsNoTracking().AnyAsync(item =>
                item.Id == parsed.PaymentAttemptId.Value && (!parsed.WorkspaceId.HasValue || item.WorkspaceId == parsed.WorkspaceId.Value), cancellationToken))
            return new(false, false, "PAYMENT_REFERENCE_PENDING", paymentEvent.Id, "The referenced payment attempt is not available yet.");
        if (parsed.SubscriptionId.HasValue && !await db.Subscriptions.AsNoTracking().AnyAsync(item =>
                item.Id == parsed.SubscriptionId.Value && (!parsed.WorkspaceId.HasValue || item.WorkspaceId == parsed.WorkspaceId.Value), cancellationToken))
            return new(false, false, "PAYMENT_REFERENCE_PENDING", paymentEvent.Id, "The referenced subscription is not available yet.");
        if (parsed.CheckoutSessionId.HasValue && !await db.CheckoutSessions.AsNoTracking().AnyAsync(item =>
                item.Id == parsed.CheckoutSessionId.Value && (!parsed.WorkspaceId.HasValue || item.WorkspaceId == parsed.WorkspaceId.Value), cancellationToken))
            return new(false, false, "PAYMENT_REFERENCE_PENDING", paymentEvent.Id, "The referenced checkout session is not available yet.");

        PaymentAttempt? settlementAttempt = null;
        CheckoutSession? settlementCheckoutSession = null;
        IPaymentSettlementVerifier? settlementVerifier = null;
        var settlementVerified = false;
        DateTime? providerCompletedAt = null;
        PaymentAttempt? refundAttempt = null;
        CheckoutSession? refundCheckoutSession = null;
        IPaymentRefundVerifier? refundVerifier = null;
        if ((parsed.Type is PaymentEventType.PaymentSucceeded or PaymentEventType.RenewalSucceeded)
            && parsed.WorkspaceId.HasValue && parsed.PaymentAttemptId.HasValue)
        {
            var attempt = await db.PaymentAttempts.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == parsed.PaymentAttemptId.Value && item.WorkspaceId == parsed.WorkspaceId.Value, cancellationToken);
            if (attempt is not null
                && string.Equals(attempt.Provider, provider.Key, StringComparison.OrdinalIgnoreCase)
                && parsed.Amount == attempt.Amount
                && string.Equals(parsed.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase)
                && (attempt.ProviderPaymentReference is null || string.Equals(attempt.ProviderPaymentReference, parsed.ProviderPaymentReference, StringComparison.Ordinal)))
            {
                CheckoutSession? checkoutSession = null;
                if (attempt.CheckoutSessionId.HasValue)
                    checkoutSession = await db.CheckoutSessions.AsNoTracking().SingleOrDefaultAsync(item =>
                        item.Id == attempt.CheckoutSessionId.Value && item.WorkspaceId == attempt.WorkspaceId, cancellationToken);
                if (attempt.CheckoutSessionId.HasValue && checkoutSession is null)
                    return new(false, false, "PAYMENT_CHECKOUT_SESSION_UNAVAILABLE", paymentEvent.Id, "The payment attempt's checkout session could not be verified.");

                var verifier = settlementVerifierList.SingleOrDefault(item => item.ProviderKey.Equals(provider.Key, StringComparison.OrdinalIgnoreCase));
                if (verifier is null)
                    return new(false, false, "PAYMENT_SETTLEMENT_VERIFIER_UNCONFIGURED", paymentEvent.Id, "A provider API verifier is required before a payment can be marked successful.");
                settlementAttempt = attempt;
                settlementCheckoutSession = checkoutSession;
                settlementVerifier = verifier;
            }
        }
        if (parsed.Type == PaymentEventType.RefundIssued
            && parsed.WorkspaceId.HasValue && parsed.PaymentAttemptId.HasValue)
        {
            refundAttempt = await db.PaymentAttempts.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == parsed.PaymentAttemptId.Value && item.WorkspaceId == parsed.WorkspaceId.Value, cancellationToken);
            if (refundAttempt?.CheckoutSessionId is Guid checkoutSessionId)
            {
                refundCheckoutSession = await db.CheckoutSessions.AsNoTracking().SingleOrDefaultAsync(item =>
                    item.Id == checkoutSessionId && item.WorkspaceId == refundAttempt.WorkspaceId, cancellationToken);
                if (refundCheckoutSession is null)
                    return new(false, false, "PAYMENT_CHECKOUT_SESSION_UNAVAILABLE", paymentEvent.Id,
                        "The payment attempt's checkout session could not be verified for the refund.");
            }

            refundVerifier = refundVerifierList.SingleOrDefault(item =>
                item.ProviderKey.Equals(provider.Key, StringComparison.OrdinalIgnoreCase));
            if (refundVerifier is null)
                return new(false, false, "PAYMENT_REFUND_VERIFIER_UNCONFIGURED", paymentEvent.Id,
                    "An authenticated provider readback is required before a refund can be recorded.");
        }

        var ownsTransition = db.Database.CurrentTransaction is null;
        await using var transition = ownsTransition
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var claimSavepointName = $"payment_webhook_claim_{Guid.NewGuid():N}";
        if (!ownsTransition)
            await db.Database.CurrentTransaction!.CreateSavepointAsync(claimSavepointName, cancellationToken);

        var paymentEventId = paymentEvent.Id;
        try
        {
            // This conditional update holds the per-event claim inside the transaction. Keep
            // settlement verification below it so concurrent exact replays do not fan out lookups.
            // The temporary Processed value is uncommitted until the domain transition completes;
            // a crash rolls it back to Received, which a later provider retry can safely claim again.
            var claimed = await db.PaymentEvents
                .Where(item => item.Id == paymentEventId && item.Status == PaymentEventStatus.Received)
                .ExecuteUpdateAsync(updates => updates.SetProperty(item => item.Status, PaymentEventStatus.Processed), cancellationToken);
            if (claimed != 1)
            {
                if (ownsTransition)
                {
                    await transition!.RollbackAsync(CancellationToken.None);
                    await transition.DisposeAsync();
                }
                else
                    await db.Database.CurrentTransaction!.RollbackToSavepointAsync(claimSavepointName, CancellationToken.None);

                db.ChangeTracker.Clear();
                var currentEvent = await db.PaymentEvents.AsNoTracking().SingleOrDefaultAsync(item => item.Id == paymentEventId, CancellationToken.None);
                if (currentEvent is null)
                    return new(false, false, "WEBHOOK_EVENT_UNAVAILABLE", paymentEventId, "The durable payment event could not be reloaded.");
                return ResolveExistingEvent(currentEvent, payloadHash, provider.Key)
                    ?? new(false, false, "WEBHOOK_EVENT_RETRY_REQUIRED", currentEvent.Id, "The event remains pending and must be retried.");
            }

            db.ChangeTracker.Clear();
            paymentEvent = await db.PaymentEvents.SingleAsync(item => item.Id == paymentEventId, cancellationToken);
            var domainSavepointName = $"payment_webhook_domain_{Guid.NewGuid():N}";
            await db.Database.CurrentTransaction!.CreateSavepointAsync(domainSavepointName, cancellationToken);
            var retryableSettlementVerificationFailure = false;
            var retryableRenewalTransitionFailure = false;
            PaymentRefundVerification? refundVerification = null;

            try
            {
                if (settlementAttempt is not null && settlementVerifier is not null)
                {
                    retryableSettlementVerificationFailure = true;
                    var verification = await settlementVerifier.VerifyAsync(
                        settlementAttempt, settlementCheckoutSession, parsed, cancellationToken);
                    settlementVerified = IsMatchingProviderCompletion(
                        verification, settlementAttempt, settlementCheckoutSession, parsed);
                    if (!settlementVerified)
                    {
                        await db.Database.CurrentTransaction!.RollbackToSavepointAsync(domainSavepointName, CancellationToken.None);
                        db.ChangeTracker.Clear();
                        var pendingEvent = await db.PaymentEvents.SingleAsync(item => item.Id == paymentEventId, CancellationToken.None);
                        pendingEvent.Status = PaymentEventStatus.Received;
                        await db.SaveChangesAsync(CancellationToken.None);
                        if (ownsTransition) await transition!.CommitAsync(CancellationToken.None);
                        return new(false, false, "PAYMENT_SETTLEMENT_UNVERIFIED", pendingEvent.Id,
                            verification.Reason ?? "The authenticated provider lookup did not confirm a matching completed payment with final funds available.");
                    }
                    providerCompletedAt = verification.CompletedAt;
                    retryableSettlementVerificationFailure = false;
                }

                if (refundAttempt is not null && refundVerifier is not null)
                {
                    var verification = await refundVerifier.VerifyAsync(
                        refundAttempt, refundCheckoutSession, parsed, cancellationToken);
                    if (!IsMatchingProviderRefund(verification, refundAttempt, refundCheckoutSession, parsed))
                    {
                        await db.Database.CurrentTransaction!.RollbackToSavepointAsync(domainSavepointName, CancellationToken.None);
                        db.ChangeTracker.Clear();
                        var unverifiedEvent = await db.PaymentEvents.SingleAsync(item => item.Id == paymentEventId, CancellationToken.None);
                        var retryable = verification.Outcome is PaymentRefundVerificationOutcome.NotFound or PaymentRefundVerificationOutcome.Pending;
                        var terminallyNotRefunded = verification.Outcome == PaymentRefundVerificationOutcome.NotRefunded;
                        unverifiedEvent.Status = retryable
                            ? PaymentEventStatus.Received
                            : terminallyNotRefunded ? PaymentEventStatus.Ignored : PaymentEventStatus.Rejected;
                        unverifiedEvent.FailureReason = verification.Reason
                            ?? "The authenticated provider refund readback did not confirm a matching terminal Refunded record.";
                        unverifiedEvent.ProcessedAt = terminallyNotRefunded ? DateTime.UtcNow : null;
                        await db.SaveChangesAsync(CancellationToken.None);
                        if (ownsTransition) await transition!.CommitAsync(CancellationToken.None);
                        var code = verification.Outcome switch
                        {
                            PaymentRefundVerificationOutcome.NotFound => "PAYMENT_REFUND_READBACK_NOT_FOUND",
                            PaymentRefundVerificationOutcome.Pending => "PAYMENT_REFUND_PENDING",
                            PaymentRefundVerificationOutcome.NotRefunded => "PAYMENT_REFUND_NOT_COMPLETED",
                            PaymentRefundVerificationOutcome.Mismatch => "PAYMENT_REFUND_MISMATCH",
                            _ => "PAYMENT_REFUND_STATUS_UNRECOGNIZED",
                        };
                        return new(terminallyNotRefunded, false, code, unverifiedEvent.Id, unverifiedEvent.FailureReason);
                    }

                    refundVerification = verification;
                }

                ValidateProviderEventShape(parsed);
                if ((parsed.Type is PaymentEventType.PaymentSucceeded or PaymentEventType.RenewalSucceeded) && !settlementVerified)
                    throw new InvalidOperationException("The payment was not confirmed by an authenticated provider API lookup.");
                PaymentAttempt? linkedAttempt = null;
                if (parsed.PaymentAttemptId.HasValue)
                {
                    linkedAttempt = await db.PaymentAttempts.SingleOrDefaultAsync(item =>
                        item.Id == parsed.PaymentAttemptId.Value && item.WorkspaceId == parsed.WorkspaceId!.Value, cancellationToken)
                        ?? throw new InvalidOperationException("The payment attempt referenced by the event was not found.");
                    if (!string.Equals(linkedAttempt.Provider, provider.Key, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The payment attempt provider does not match the webhook provider.");
                    if (parsed.CheckoutSessionId.HasValue && parsed.CheckoutSessionId != linkedAttempt.CheckoutSessionId)
                        throw new InvalidOperationException("The checkout session does not match the recorded payment attempt.");
                    if (parsed.SubscriptionId.HasValue && parsed.SubscriptionId != linkedAttempt.SubscriptionId)
                        throw new InvalidOperationException("The subscription does not match the recorded payment attempt.");
                    if ((parsed.Type is PaymentEventType.PaymentFailed or PaymentEventType.RenewalFailed)
                        && linkedAttempt.SubscriptionId.HasValue
                        && parsed.SubscriptionId != linkedAttempt.SubscriptionId)
                        throw new InvalidOperationException("The failed payment event did not bind to the subscription recorded on the payment attempt.");
                    if ((parsed.Type is PaymentEventType.PaymentFailed or PaymentEventType.RenewalFailed)
                        && linkedAttempt.SubscriptionId.HasValue
                        && (string.IsNullOrWhiteSpace(linkedAttempt.ProviderPaymentReference)
                            || !string.Equals(linkedAttempt.ProviderPaymentReference, parsed.ProviderPaymentReference, StringComparison.Ordinal)))
                        throw new InvalidOperationException("The failed payment event did not match a previously recorded provider payment reference.");
                    if (!string.IsNullOrWhiteSpace(parsed.ProviderPaymentReference))
                    {
                        var normalizedProviderReference = parsed.ProviderPaymentReference.Trim();
                        var normalizedProviderKey = linkedAttempt.Provider.ToUpperInvariant();
                        var referenceAlreadyBound = await db.PaymentAttempts.AsNoTracking().AnyAsync(item =>
                            item.Id != linkedAttempt.Id
                            && item.Provider.ToUpper() == normalizedProviderKey
                            && item.ProviderPaymentReference == normalizedProviderReference, cancellationToken);
                        if (referenceAlreadyBound)
                            throw new InvalidOperationException("The provider payment reference is already attached to another payment attempt.");
                        if (linkedAttempt.ProviderPaymentReference is not null &&
                            !string.Equals(linkedAttempt.ProviderPaymentReference, normalizedProviderReference, StringComparison.Ordinal))
                            throw new InvalidOperationException("The provider payment reference does not match the recorded payment attempt.");
                        linkedAttempt.ProviderPaymentReference ??= normalizedProviderReference;
                    }
                }

                if (parsed.Type == PaymentEventType.RenewalSucceeded)
                {
                    var workspaceId = parsed.WorkspaceId!.Value;
                    var subscriptionId = parsed.SubscriptionId!.Value;
                    var subscription = await db.Subscriptions.SingleOrDefaultAsync(item => item.Id == subscriptionId && item.WorkspaceId == workspaceId, cancellationToken)
                        ?? throw new InvalidOperationException("The subscription referenced by the renewal event was not found in the workspace.");
                    if (!string.Equals(subscription.BillingProvider, provider.Key, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The subscription billing provider does not match the renewal event provider.");
                    if (string.IsNullOrWhiteSpace(subscription.ProviderSubscriptionReference)
                        || !string.Equals(subscription.ProviderSubscriptionReference, parsed.ProviderSubscriptionReference, StringComparison.Ordinal))
                        throw new InvalidOperationException("The provider subscription reference does not match the stored subscription.");
                    if (linkedAttempt is null || linkedAttempt.Status == PaymentAttemptStatus.Succeeded)
                        throw new InvalidOperationException("The renewal payment attempt has already been consumed.");
                    var periodStart = parsed.PeriodStart ?? throw new InvalidOperationException("The renewal event omitted its period start.");
                    var periodEnd = parsed.PeriodEnd ?? throw new InvalidOperationException("The renewal event omitted its period end.");
                    var isCurrentlyDuePeriod = periodStart == subscription.CurrentPeriodEnd;
                    var isCurrentPeriodReplay = periodStart == subscription.CurrentPeriodStart
                        && periodEnd == subscription.CurrentPeriodEnd;
                    var isNonOverlappingHistoricalPeriod = periodEnd <= subscription.CurrentPeriodStart;
                    if (periodEnd <= periodStart
                        || (!isCurrentlyDuePeriod && !isCurrentPeriodReplay && !isNonOverlappingHistoricalPeriod))
                        throw new InvalidOperationException("The renewal period is neither currently due, an identical current-period replay, nor a non-overlapping historical period.");
                }

                switch (parsed.Type)
                {
                    case PaymentEventType.PaymentSucceeded:
                    case PaymentEventType.RenewalSucceeded when parsed.PaymentAttemptId.HasValue:
                        if (linkedAttempt is not null)
                        {
                            var workspaceId = parsed.WorkspaceId ?? throw new InvalidOperationException("The payment event did not include a valid workspace reference.");
                            var paymentAttemptId = parsed.PaymentAttemptId ?? throw new InvalidOperationException("The payment event did not include a valid payment attempt reference.");
                            if (!parsed.Amount.HasValue || parsed.Amount.Value != linkedAttempt.Amount || !string.Equals(parsed.Currency, linkedAttempt.Currency, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("The provider payment amount or currency does not match the recorded payment attempt.");
                            var succeededAt = DateTime.UtcNow;
                            var attemptClaimed = await db.PaymentAttempts
                                .Where(item => item.Id == paymentAttemptId && item.WorkspaceId == workspaceId
                                    && item.Provider == linkedAttempt.Provider
                                    && item.Status != PaymentAttemptStatus.Succeeded
                                    && item.Status != PaymentAttemptStatus.Failed
                                    && item.Status != PaymentAttemptStatus.Cancelled
                                    && item.Status != PaymentAttemptStatus.PartiallyRefunded
                                    && item.Status != PaymentAttemptStatus.Refunded)
                                .ExecuteUpdateAsync(updates => updates
                                    .SetProperty(item => item.Status, PaymentAttemptStatus.Succeeded)
                                    .SetProperty(item => item.ProviderPaymentReference, parsed.ProviderPaymentReference!.Trim())
                                    .SetProperty(item => item.FailureCode, (string?)null)
                                    .SetProperty(item => item.FailureReason, (string?)null)
                                    .SetProperty(item => item.SucceededAt, succeededAt)
                                    .SetProperty(item => item.UpdatedAt, succeededAt), cancellationToken);
                            if (attemptClaimed != 1)
                                throw new InvalidOperationException("The payment attempt has already been consumed or is terminal.");
                            await lifecycle.MarkPaymentSucceededAsync(workspaceId, paymentAttemptId, parsed.Reason ?? "Provider payment succeeded.", cancellationToken);
                            if (parsed.Type == PaymentEventType.RenewalSucceeded && parsed.SubscriptionId is Guid subscriptionId && parsed.PeriodStart is DateTime periodStart && parsed.PeriodEnd is DateTime periodEnd)
                            {
                                try
                                {
                                    await lifecycle.RenewSubscriptionAsync(workspaceId, subscriptionId, periodStart, periodEnd,
                                        $"webhook:{paymentEvent.Id}", parsed.Reason ?? "Provider renewal succeeded.", cancellationToken);
                                }
                                catch (Exception renewalException) when (renewalException is InvalidOperationException or ArgumentException)
                                {
                                    // The event is verified and its correlation checks have passed. Keep it retryable
                                    // when the local renewal transition fails; never ack an unapplied grant as a duplicate.
                                    retryableRenewalTransitionFailure = true;
                                    throw;
                                }
                            }
                        }
                        break;
                    case PaymentEventType.PaymentFailed:
                    case PaymentEventType.RenewalFailed:
                        if (parsed.WorkspaceId.HasValue && parsed.PaymentAttemptId.HasValue && linkedAttempt is not null)
                        {
                            if (linkedAttempt.SubscriptionId.HasValue || parsed.Type == PaymentEventType.RenewalFailed)
                            {
                                var workspaceId = parsed.WorkspaceId.Value;
                                var subscriptionId = parsed.SubscriptionId
                                    ?? throw new InvalidOperationException("The subscription-linked failure event omitted its subscription reference.");
                                if (linkedAttempt.SubscriptionId != subscriptionId)
                                    throw new InvalidOperationException("The failed payment attempt does not belong to the referenced subscription.");

                                var subscription = await db.Subscriptions.SingleOrDefaultAsync(
                                    item => item.Id == subscriptionId && item.WorkspaceId == workspaceId, cancellationToken)
                                    ?? throw new InvalidOperationException("The failed payment subscription was not found in the workspace.");
                                if (!string.Equals(subscription.BillingProvider, provider.Key, StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidOperationException("The subscription billing provider does not match the failed payment event provider.");
                                if (string.IsNullOrWhiteSpace(subscription.ProviderSubscriptionReference)
                                    || !string.Equals(subscription.ProviderSubscriptionReference, parsed.ProviderSubscriptionReference, StringComparison.Ordinal))
                                    throw new InvalidOperationException("The provider subscription reference does not match the stored subscription.");
                                if (!parsed.Amount.HasValue || parsed.Amount.Value != linkedAttempt.Amount
                                    || !string.Equals(parsed.Currency, linkedAttempt.Currency, StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidOperationException("The failed payment amount or currency does not match the recorded attempt.");

                                var periodStart = parsed.PeriodStart
                                    ?? throw new InvalidOperationException("The subscription-linked failure event omitted its period start.");
                                var periodEnd = parsed.PeriodEnd
                                    ?? throw new InvalidOperationException("The subscription-linked failure event omitted its period end.");
                                if (periodStart != subscription.CurrentPeriodEnd || periodEnd <= periodStart)
                                    throw new InvalidOperationException("The failed payment does not correlate to the subscription's currently due renewal period.");
                            }

                            await lifecycle.MarkPaymentFailedAsync(parsed.WorkspaceId.Value, parsed.PaymentAttemptId.Value,
                                "PROVIDER_PAYMENT_FAILED", parsed.Reason ?? "Provider payment failed.", cancellationToken);
                        }
                        break;
                    case PaymentEventType.SubscriptionCancelled:
                        if (parsed.WorkspaceId.HasValue && parsed.SubscriptionId.HasValue)
                        {
                            var subscription = await db.Subscriptions.SingleOrDefaultAsync(
                                item => item.Id == parsed.SubscriptionId.Value && item.WorkspaceId == parsed.WorkspaceId.Value, cancellationToken)
                                ?? throw new InvalidOperationException("The cancelled subscription was not found in the workspace.");
                            if (!string.Equals(subscription.BillingProvider, provider.Key, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("The subscription billing provider does not match the cancellation event provider.");
                            if (string.IsNullOrWhiteSpace(subscription.ProviderSubscriptionReference)
                                || !string.Equals(subscription.ProviderSubscriptionReference, parsed.ProviderSubscriptionReference, StringComparison.Ordinal))
                                throw new InvalidOperationException("The provider subscription reference does not match the stored subscription.");
                            await lifecycle.CancelSubscriptionAsync(parsed.WorkspaceId.Value, parsed.SubscriptionId.Value, parsed.Reason ?? "Provider cancelled the subscription.", cancellationToken);
                        }
                        break;
                    case PaymentEventType.RefundIssued:
                        if (linkedAttempt is null || refundVerification is null)
                            throw new InvalidOperationException("The refund was not confirmed by an authenticated provider readback.");
                        var refundReference = refundVerification.ProviderRefundReference!;
                        var refundIdempotencyKey = BuildProviderRefundIdempotencyKey(provider.Key, refundReference);
                        var refund = await lifecycle.RecordRefundAsync(
                            linkedAttempt.WorkspaceId,
                            linkedAttempt.Id,
                            provider.Key,
                            refundVerification.Amount!.Value,
                            refundVerification.Currency!,
                            refundIdempotencyKey,
                            $"Provider refund {refundReference} confirmed as Refunded.",
                            refundReference,
                            cancellationToken);
                        if (string.Equals(provider.Key, "wayl", StringComparison.OrdinalIgnoreCase))
                            await CaptureWaylRefundAsync(refund, linkedAttempt, paymentEvent, refundVerification, cancellationToken);
                        break;
                }

                if (parsed.Type == PaymentEventType.PaymentSucceeded && linkedAttempt is not null && providerCompletedAt is DateTime completed
                    && string.Equals(provider.Key, "wayl", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(linkedAttempt.Currency, "IQD", StringComparison.OrdinalIgnoreCase)
                    && linkedAttempt.Amount is > 0 and <= int.MaxValue && decimal.Truncate(linkedAttempt.Amount) == linkedAttempt.Amount)
                {
                    db.FinancePayments.Add(new FinancePayment
                    {
                        PaymentId = linkedAttempt.Id,
                        PaymentEventId = paymentEvent.Id,
                        PaymentReference = parsed.ProviderPaymentReference!.Trim(),
                        VerifiedAt = completed.Kind == DateTimeKind.Local ? completed.ToUniversalTime() : DateTime.SpecifyKind(completed, DateTimeKind.Utc),
                        GrossIqd = linkedAttempt.Amount,
                    });
                }

                paymentEvent.WorkspaceId = parsed.WorkspaceId;
                paymentEvent.SubscriptionId = parsed.SubscriptionId;
                paymentEvent.CheckoutSessionId = parsed.CheckoutSessionId;
                paymentEvent.PaymentAttemptId = parsed.PaymentAttemptId;
                paymentEvent.FailureReason = null;
                paymentEvent.Status = PaymentEventStatus.Processed;
                paymentEvent.ProcessedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                if (ownsTransition) await transition!.CommitAsync(cancellationToken);
                logger.LogInformation("Payment webhook processed. ProviderKey={ProviderKey}; PaymentEventId={PaymentEventId}; EventType={EventType}; Status={Status}", provider.Key, paymentEvent.Id, paymentEvent.Type, paymentEvent.Status);
                return new(true, false, "WEBHOOK_PROCESSED", paymentEvent.Id, null);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                if (IsPostgresSerializationFailure(exception))
                    throw;

                await db.Database.CurrentTransaction!.RollbackToSavepointAsync(domainSavepointName, CancellationToken.None);
                db.ChangeTracker.Clear();
                var rejectedEvent = await db.PaymentEvents.SingleAsync(item => item.Id == paymentEventId, CancellationToken.None);
                rejectedEvent.Status = retryableSettlementVerificationFailure || retryableRenewalTransitionFailure
                    ? PaymentEventStatus.Received
                    : PaymentEventStatus.Rejected;
                rejectedEvent.FailureReason = retryableSettlementVerificationFailure
                    ? "Provider settlement verification could not be completed; the event remains retryable."
                    : "The verified event was recorded but its domain transition was not applied.";
                await db.SaveChangesAsync(CancellationToken.None);
                if (ownsTransition) await transition!.CommitAsync(CancellationToken.None);
                logger.LogError(exception, "Verified payment webhook could not be applied. EventId={EventId}", paymentEventId);
                return new(false, false, "WEBHOOK_PROCESSING_FAILED", rejectedEvent.Id, rejectedEvent.FailureReason);
            }
        }
        catch (Exception exception)
        {
            var retryableDatabaseRace = IsRetryableDatabaseRace(exception, parsed.Type);
            if (!ownsTransition && retryableDatabaseRace)
            {
                logger.LogWarning(exception,
                    "Payment webhook hit a transient database race in a caller-owned transaction; the outer transaction must be retried. EventId={EventId}",
                    paymentEventId);
                throw;
            }

            if (ownsTransition)
            {
                await transition!.RollbackAsync(CancellationToken.None);
                await transition.DisposeAsync();
            }
            else
                await db.Database.CurrentTransaction!.RollbackToSavepointAsync(claimSavepointName, CancellationToken.None);

            if (retryableDatabaseRace)
            {
                db.ChangeTracker.Clear();
                var currentEvent = await db.PaymentEvents.SingleOrDefaultAsync(
                    item => item.Id == paymentEventId, CancellationToken.None);
                if (currentEvent is null)
                    return new(false, false, "WEBHOOK_EVENT_UNAVAILABLE", paymentEventId,
                        "The durable payment event could not be reloaded after a concurrent claim.");

                var existingDisposition = ResolveExistingEvent(currentEvent, payloadHash, provider.Key);
                if (existingDisposition is not null)
                    return existingDisposition;

                // The transaction that contained the event claim and billing transition has rolled
                // back. Keep only this exact, same-payload event retryable; a provider redelivery
                // will re-run all current-main settlement/refund verification before accounting.
                currentEvent.Status = PaymentEventStatus.Received;
                currentEvent.FailureReason = RetryableDatabaseRaceFailureReason;
                await db.SaveChangesAsync(CancellationToken.None);
                logger.LogWarning(exception,
                    "Verified payment webhook hit a transient database race and can be retried by authentic redelivery. EventId={EventId}",
                    currentEvent.Id);
                return new(false, false, "WEBHOOK_PROCESSING_FAILED", currentEvent.Id, RetryableDatabaseRaceFailureReason);
            }

            throw;
        }
    }

    private WebhookProcessingResult? ResolveExistingEvent(PaymentEvent existing, string payloadHash, string providerKey)
    {
        if (!string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal))
        {
            logger.LogWarning("Provider event reference was reused with a different signed payload. ProviderKey={ProviderKey}; PaymentEventId={PaymentEventId}", providerKey, existing.Id);
            return new(false, false, "WEBHOOK_EVENT_REFERENCE_CONFLICT", existing.Id, "The provider event reference already exists with a different payload.");
        }

        if (existing.Status == PaymentEventStatus.Received)
            return null;

        logger.LogInformation("Duplicate payment webhook ignored. ProviderKey={ProviderKey}; PaymentEventId={PaymentEventId}; Status={Status}", providerKey, existing.Id, existing.Status);
        return new(true, true, "WEBHOOK_DUPLICATE", existing.Id, "The already-recorded payment event was not applied twice.");
    }

    private async Task CaptureWaylRefundAsync(PaymentRefund refund, PaymentAttempt payment, PaymentEvent paymentEvent,
        PaymentRefundVerification verified, CancellationToken ct)
    {
        if (!paymentEvent.SignatureVerified || paymentEvent.Type != PaymentEventType.RefundIssued
            || !string.Equals(refund.Provider, "wayl", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(refund.Currency, "IQD", StringComparison.OrdinalIgnoreCase)
            || refund.Status != PaymentRefundStatus.Succeeded || refund.PaymentAttemptId != payment.Id
            || refund.WorkspaceId != payment.WorkspaceId || refund.Amount != verified.Amount
            || refund.ProviderRefundReference != verified.ProviderRefundReference)
            throw new InvalidOperationException("The recorded refund does not match the verified provider refund.");

        var prior = await db.FinanceRefunds.AsNoTracking().SingleOrDefaultAsync(row => row.RefundId == refund.Id, ct);
        if (prior is not null)
        {
            if (prior.PaymentId != payment.Id || prior.RefundReference != verified.ProviderRefundReference
                || prior.PaymentReference != verified.ProviderPaymentReference || prior.AmountIqd != refund.Amount)
                throw new InvalidOperationException("The confirmed refund differs from its recorded Finance receipt.");
            return;
        }

        db.FinanceRefunds.Add(new FinanceRefund
        {
            RefundId = refund.Id,
            PaymentId = payment.Id,
            PaymentEventId = paymentEvent.Id,
            RefundReference = verified.ProviderRefundReference!,
            PaymentReference = verified.ProviderPaymentReference!,
            AmountIqd = refund.Amount,
            VerifiedAt = DateTime.UtcNow,
        });
    }

    private static bool IsRetryableDatabaseRace(Exception exception, PaymentEventType eventType)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres
                && (postgres.SqlState == PostgresErrorCodes.SerializationFailure
                    || postgres.SqlState == PostgresErrorCodes.DeadlockDetected))
                return true;

            if (eventType == PaymentEventType.RefundIssued && current is PostgresException refundConflict
                && refundConflict.SqlState == PostgresErrorCodes.UniqueViolation
                && refundConflict.ConstraintName is "IX_PaymentRefunds_Provider_ProviderRefundReference"
                    or "IX_PaymentRefunds_WorkspaceId_IdempotencyKey" or "PK_FinanceRefunds"
                    or "IX_FinanceRefunds_RefundReference")
                return true;

            if (eventType == PaymentEventType.RenewalSucceeded
                && current is PostgresException uniqueViolation
                && uniqueViolation.SqlState == "23505"
                && (uniqueViolation.ConstraintName is "PK_BillingPeriods"
                    or "IX_BillingPeriods_SubscriptionId_StartsAt"
                    or "IX_CreditEntitlements_WorkspaceId_IdempotencyKey"
                    or "IX_CreditLedgerEntries_WorkspaceId_IdempotencyKey"))
                return true;
        }
        return false;
    }

    private static bool IsPostgresSerializationFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException postgresException
                && string.Equals(postgresException.SqlState, "40001", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool IsMatchingProviderCompletion(
        PaymentSettlementVerification verification,
        PaymentAttempt attempt,
        CheckoutSession? checkoutSession,
        ProviderPaymentEvent providerEvent)
    {
        if (!verification.ProviderReportsCompleted
            || !verification.ProviderConfirmsFundsSettledOrAvailable
            || !verification.CompletedAt.HasValue
            || verification.CompletedAt.Value == default)
            return false;
        if (string.IsNullOrWhiteSpace(providerEvent.ProviderPaymentReference)
            || !string.Equals(verification.ProviderPaymentReference, providerEvent.ProviderPaymentReference, StringComparison.Ordinal)
            || attempt.ProviderPaymentReference is not null && !string.Equals(attempt.ProviderPaymentReference, verification.ProviderPaymentReference, StringComparison.Ordinal))
            return false;
        if (!providerEvent.Amount.HasValue || providerEvent.Amount.Value != attempt.Amount || verification.Amount != attempt.Amount)
            return false;
        if (!string.Equals(providerEvent.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(verification.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase))
            return false;
        if (checkoutSession is not null &&
            (checkoutSession.WorkspaceId != attempt.WorkspaceId ||
             !string.Equals(checkoutSession.Provider, attempt.Provider, StringComparison.OrdinalIgnoreCase) ||
             checkoutSession.Amount != attempt.Amount ||
             !string.Equals(checkoutSession.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    private static void ValidateProviderEventShape(ProviderPaymentEvent parsed)
    {
        switch (parsed.Type)
        {
            case PaymentEventType.PaymentSucceeded:
                RequireText(parsed.ProviderPaymentReference, "provider payment");
                Require(parsed.WorkspaceId, "workspace");
                Require(parsed.PaymentAttemptId, "payment attempt");
                break;
            case PaymentEventType.PaymentFailed:
                Require(parsed.WorkspaceId, "workspace");
                Require(parsed.PaymentAttemptId, "payment attempt");
                break;
            case PaymentEventType.RenewalFailed:
                Require(parsed.WorkspaceId, "workspace");
                Require(parsed.SubscriptionId, "subscription");
                Require(parsed.PaymentAttemptId, "payment attempt");
                RequireText(parsed.ProviderPaymentReference, "provider payment");
                RequireText(parsed.ProviderSubscriptionReference, "provider subscription");
                if (!parsed.PeriodStart.HasValue || !parsed.PeriodEnd.HasValue)
                    throw new InvalidOperationException("The renewal failure event did not include a complete billing period.");
                break;
            case PaymentEventType.RenewalSucceeded:
                Require(parsed.WorkspaceId, "workspace");
                Require(parsed.SubscriptionId, "subscription");
                Require(parsed.PaymentAttemptId, "payment attempt");
                if (!parsed.PeriodStart.HasValue || !parsed.PeriodEnd.HasValue)
                    throw new InvalidOperationException("The renewal event did not include a complete billing period.");
                RequireText(parsed.ProviderPaymentReference, "provider payment");
                RequireText(parsed.ProviderSubscriptionReference, "provider subscription");
                break;
            case PaymentEventType.SubscriptionCancelled:
                Require(parsed.WorkspaceId, "workspace");
                Require(parsed.SubscriptionId, "subscription");
                RequireText(parsed.ProviderSubscriptionReference, "provider subscription");
                break;
            case PaymentEventType.RefundIssued:
                Require(parsed.WorkspaceId, "workspace");
                Require(parsed.PaymentAttemptId, "payment attempt");
                RequireText(parsed.ProviderRefundReference, "provider refund");
                RequireText(parsed.ProviderPaymentReference, "provider order/link");
                RequireText(parsed.ProviderOrderReference, "provider order reference");
                RequireText(parsed.Currency, "refund currency");
                if (parsed.RefundAmount.HasValue && parsed.RefundAmount.Value <= 0)
                    throw new InvalidOperationException("The webhook refund amount must be positive when supplied.");
                break;
            default:
                throw new InvalidOperationException("The verified payment event type is not supported by the billing foundation.");
        }
    }

    private static void Require(Guid? value, string name)
    {
        if (!value.HasValue || value.Value == Guid.Empty)
            throw new InvalidOperationException($"The payment event did not include a valid {name} reference.");
    }

    private static void RequireText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"The payment event did not include a valid {name} reference.");
    }

    private static bool IsMatchingProviderRefund(
        PaymentRefundVerification verification,
        PaymentAttempt attempt,
        CheckoutSession? checkoutSession,
        ProviderPaymentEvent providerEvent)
    {
        if (verification.Outcome != PaymentRefundVerificationOutcome.ProviderRefunded
            || string.IsNullOrWhiteSpace(providerEvent.ProviderRefundReference)
            || !string.Equals(verification.ProviderRefundReference, providerEvent.ProviderRefundReference, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(attempt.ProviderPaymentReference)
            || !string.Equals(providerEvent.ProviderPaymentReference, attempt.ProviderPaymentReference, StringComparison.Ordinal)
            || !string.Equals(verification.ProviderPaymentReference, attempt.ProviderPaymentReference, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(providerEvent.ProviderOrderReference)
            || !string.Equals(verification.ProviderOrderReference, providerEvent.ProviderOrderReference, StringComparison.Ordinal)
            || !verification.Amount.HasValue
            || verification.Amount.Value <= 0
            || verification.Amount.Value > attempt.Amount
            || providerEvent.RefundAmount.HasValue && providerEvent.RefundAmount.Value != verification.Amount.Value
            || !string.Equals(verification.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(providerEvent.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(attempt.Provider, "wayl", StringComparison.OrdinalIgnoreCase)
            && (!string.Equals(verification.ProviderStatus, "Refunded", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(verification.Currency, "IQD", StringComparison.OrdinalIgnoreCase)
                || decimal.Truncate(verification.Amount.Value) != verification.Amount.Value))
            return false;

        if (checkoutSession is not null
            && (checkoutSession.WorkspaceId != attempt.WorkspaceId
                || !string.Equals(checkoutSession.Provider, attempt.Provider, StringComparison.OrdinalIgnoreCase)
                || checkoutSession.Amount != attempt.Amount
                || !string.Equals(checkoutSession.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase)))
            return false;

        return true;
    }

    private static string BuildProviderRefundIdempotencyKey(string provider, string refundReference)
    {
        var material = Encoding.UTF8.GetBytes($"payment-refund.v1\0{provider.Trim().ToUpperInvariant()}\0{refundReference}");
        return "provider-refund:" + Convert.ToHexString(SHA256.HashData(material)).ToLowerInvariant();
    }
}

public sealed class PaymentReconciliationService(TaslimDbContext db, ILogger<PaymentReconciliationService> logger) : IPaymentReconciliationService
{
    public async Task<PaymentReconciliationRecord> RecordAsync(
        string provider, string providerObjectType, string providerObjectReference, ReconciliationStatus status,
        string reason, Guid? workspaceId = null, string? localEntityType = null, Guid? localEntityId = null,
        CancellationToken cancellationToken = default)
    {
        Validate(provider, nameof(provider));
        Validate(providerObjectType, nameof(providerObjectType));
        Validate(providerObjectReference, nameof(providerObjectReference));
        Validate(reason, nameof(reason));
        var existing = await db.PaymentReconciliationRecords.SingleOrDefaultAsync(item =>
            item.Provider == provider && item.ProviderObjectType == providerObjectType && item.ProviderObjectReference == providerObjectReference,
            cancellationToken);
        if (existing is not null) return existing;
        var now = DateTime.UtcNow;
        var record = new PaymentReconciliationRecord
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, Provider = provider.Trim(),
            ProviderObjectType = providerObjectType.Trim(), ProviderObjectReference = providerObjectReference.Trim(),
            LocalEntityType = localEntityType?.Trim(), LocalEntityId = localEntityId, Status = status,
            Reason = reason.Trim(), CreatedAt = now, UpdatedAt = now,
        };
        db.PaymentReconciliationRecords.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Payment reconciliation record created. ReconciliationId={ReconciliationId}; Provider={Provider}; Status={Status}; WorkspaceId={WorkspaceId}", record.Id, record.Provider, record.Status, record.WorkspaceId);
        return record;
    }

    public async Task ResolveAsync(Guid reconciliationId, string reason, CancellationToken cancellationToken = default)
    {
        Validate(reason, nameof(reason));
        var record = await db.PaymentReconciliationRecords.SingleOrDefaultAsync(item => item.Id == reconciliationId, cancellationToken)
            ?? throw new InvalidOperationException("The reconciliation record was not found.");
        record.Status = ReconciliationStatus.Resolved;
        record.Reason = reason.Trim();
        record.ResolvedAt = DateTime.UtcNow;
        record.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Payment reconciliation record resolved. ReconciliationId={ReconciliationId}; Status={Status}", reconciliationId, record.Status);
    }

    private static void Validate(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("An auditable value is required.", name);
    }
}

public sealed class UnconfiguredPaymentProvider : IPaymentProvider
{
    public string Key => "unconfigured";
    public IWebhookSignatureVerifier WebhookSignatureVerifier { get; } = new RejectingWebhookSignatureVerifier();
    public Task<ProviderCheckoutSessionResult> CreateCheckoutSessionAsync(ProviderCheckoutRequest request, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("No payment provider is configured.");
    public ProviderPaymentEvent ParseWebhook(string rawPayload) => throw new InvalidOperationException("No payment provider is configured.");
}

public sealed class RejectingWebhookSignatureVerifier : IWebhookSignatureVerifier
{
    public bool Verify(string rawPayload, string signature) => false;
}
