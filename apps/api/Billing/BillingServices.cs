using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Billing;

public sealed record CreditMovementResult(CreditLedgerEntry Entry, bool Created);

public interface IBillingProvisioningService
{
    Task<Subscription> EnsureProvisionedAsync(Guid workspaceId, CancellationToken cancellationToken = default);
}

public interface ICreditLedgerService
{
    Task<CreditMovementResult> GrantAsync(
        Guid workspaceId,
        CreditEntitlementType entitlementType,
        long credits,
        string idempotencyKey,
        string reason,
        DateTime? expiresAt = null,
        Guid? billingPeriodId = null,
        Guid? actorUserId = null,
        string? sourceReference = null,
        CancellationToken cancellationToken = default);

    Task<CreditMovementResult?> RecordUsageDebitAsync(
        Guid workspaceId,
        Guid usageTransactionId,
        long credits,
        string idempotencyKey,
        string reason,
        Guid? actorUserId = null,
        CancellationToken cancellationToken = default);

    Task<CreditMovementResult> ReverseAsync(
        Guid workspaceId,
        Guid originalEntryId,
        string idempotencyKey,
        string reason,
        Guid? actorUserId = null,
        CancellationToken cancellationToken = default);

    Task<CreditMovementResult> RefundAsync(
        Guid workspaceId,
        Guid originalEntryId,
        string idempotencyKey,
        string reason,
        Guid? actorUserId = null,
        CancellationToken cancellationToken = default);

    Task<CreditMovementResult> RefundUndeliveredUsageAsync(
        Guid workspaceId,
        Guid originalDebitEntryId,
        string idempotencyKey,
        string reason,
        Guid? actorUserId = null,
        CancellationToken cancellationToken = default);
}

public sealed class BillingProvisioningService(TaslimDbContext db, ILogger<BillingProvisioningService> logger) : IBillingProvisioningService
{
    public async Task<Subscription> EnsureProvisionedAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var existing = await db.Subscriptions
            .Include(subscription => subscription.Plan)
            .Where(subscription => subscription.WorkspaceId == workspaceId && subscription.Status != SubscriptionStatus.Cancelled)
            .OrderByDescending(subscription => subscription.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null) return existing;

        var plan = await db.Plans.SingleOrDefaultAsync(item => item.Code == "free" && item.IsActive, cancellationToken)
            ?? throw new InvalidOperationException("The default free plan is not available.");
        var now = DateTime.UtcNow;
        var periodStart = now.Date;
        var periodEnd = periodStart.AddMonths(1);
        var subscription = new Subscription
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, PlanId = plan.Id,
            Status = SubscriptionStatus.Active, CurrentPeriodStart = periodStart,
            CurrentPeriodEnd = periodEnd, NextRenewalAt = periodEnd,
            CreatedAt = now, UpdatedAt = now,
        };
        var period = new BillingPeriod
        {
            Id = Guid.NewGuid(), SubscriptionId = subscription.Id, Status = BillingPeriodStatus.Open,
            StartsAt = periodStart, EndsAt = periodEnd, IncludedCredits = plan.MonthlyCreditAllowance, CreatedAt = now,
        };
        var entitlement = new CreditEntitlement
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, BillingPeriodId = period.Id,
            Type = CreditEntitlementType.IncludedMonthly, GrantedCredits = plan.MonthlyCreditAllowance,
            GrantedAt = now, ExpiresAt = periodEnd, IdempotencyKey = $"included:{subscription.Id}:{period.Id}", CreatedAt = now,
        };
        var grant = new CreditLedgerEntry
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, CreditEntitlementId = entitlement.Id,
            Type = CreditLedgerEntryType.Grant, Amount = plan.MonthlyCreditAllowance,
            IdempotencyKey = entitlement.IdempotencyKey, Reason = "Monthly included allowance", CreatedAt = now,
        };
        db.Subscriptions.Add(subscription);
        db.BillingPeriods.Add(period);
        db.CreditEntitlements.Add(entitlement);
        db.CreditLedgerEntries.Add(grant);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
            logger.LogInformation("Free billing foundation provisioned. WorkspaceId={WorkspaceId}; SubscriptionId={SubscriptionId}", workspaceId, subscription.Id);
            subscription.Plan = plan;
            return subscription;
        }
        catch (DbUpdateException) when (ownsTransaction)
        {
            await transaction!.RollbackAsync(CancellationToken.None);
            db.Entry(grant).State = EntityState.Detached;
            db.Entry(entitlement).State = EntityState.Detached;
            db.Entry(period).State = EntityState.Detached;
            db.Entry(subscription).State = EntityState.Detached;

            // A concurrent request may have won the workspace-scoped active
            // subscription constraint. Replay that durable foundation instead
            // of surfacing a transient uniqueness failure or granting twice.
            var concurrent = await db.Subscriptions
                .Include(item => item.Plan)
                .Where(item => item.WorkspaceId == workspaceId && item.Status != SubscriptionStatus.Cancelled)
                .OrderByDescending(item => item.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (concurrent is not null) return concurrent;
            throw;
        }
    }
}

public sealed class CreditLedgerService(TaslimDbContext db, IOptions<BillingOptions> options) : ICreditLedgerService
{
    private readonly BillingOptions settings = options.Value;

    public async Task<CreditMovementResult> GrantAsync(
        Guid workspaceId, CreditEntitlementType entitlementType, long credits, string idempotencyKey,
        string reason, DateTime? expiresAt = null, Guid? billingPeriodId = null, Guid? actorUserId = null,
        string? sourceReference = null, CancellationToken cancellationToken = default)
    {
        ValidatePositiveCredits(credits);
        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        var normalizedReason = NormalizeReason(reason);
        var normalizedSourceReference = NormalizeOptionalReference(sourceReference, nameof(sourceReference), 200);
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var existing = await FindEntryAsync(workspaceId, normalizedKey, cancellationToken);
        if (existing is not null)
        {
            EnsureGrantReplayMatches(existing, entitlementType, credits, normalizedReason, expiresAt, billingPeriodId, actorUserId, normalizedSourceReference);
            return new(existing, false);
        }
        if (billingPeriodId.HasValue)
        {
            var period = await db.BillingPeriods
                .Include(item => item.Subscription)
                .SingleOrDefaultAsync(item => item.Id == billingPeriodId.Value, cancellationToken)
                ?? throw new InvalidOperationException("The billing period was not found.");
            if (period.Subscription.WorkspaceId != workspaceId)
                throw new InvalidOperationException("The billing period belongs to a different workspace.");
        }
        var now = DateTime.UtcNow;
        var entitlement = new CreditEntitlement
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, BillingPeriodId = billingPeriodId,
            Type = entitlementType, GrantedCredits = credits, GrantedAt = now, ExpiresAt = expiresAt,
            IdempotencyKey = normalizedKey, SourceReference = normalizedSourceReference, CreatedAt = now,
        };
        var entry = NewEntry(workspaceId, entitlement.Id, CreditLedgerEntryTypeFor(entitlementType), credits, normalizedKey, normalizedReason, actorUserId, now);
        db.CreditEntitlements.Add(entitlement);
        db.CreditLedgerEntries.Add(entry);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
            return new(entry, true);
        }
        catch (DbUpdateException)
        {
            if (ownsTransaction) await transaction!.RollbackAsync(CancellationToken.None);
            db.Entry(entry).State = EntityState.Detached;
            db.Entry(entitlement).State = EntityState.Detached;
            var concurrent = await FindEntryAsync(workspaceId, normalizedKey, cancellationToken);
            if (concurrent is null) throw;
            EnsureGrantReplayMatches(concurrent, entitlementType, credits, normalizedReason, expiresAt, billingPeriodId, actorUserId, normalizedSourceReference);
            return new(concurrent, false);
        }
    }

    public Task<CreditMovementResult?> RecordUsageDebitAsync(
        Guid workspaceId, Guid usageTransactionId, long credits, string idempotencyKey, string reason,
        Guid? actorUserId = null, CancellationToken cancellationToken = default) =>
        ExecuteWithSerializationRetryAsync(
            () => RecordUsageDebitAttemptAsync(workspaceId, usageTransactionId, credits, idempotencyKey, reason,
                actorUserId, cancellationToken), cancellationToken);

    private async Task<CreditMovementResult?> RecordUsageDebitAttemptAsync(
        Guid workspaceId, Guid usageTransactionId, long credits, string idempotencyKey, string reason,
        Guid? actorUserId = null, CancellationToken cancellationToken = default)
    {
        ValidatePositiveCredits(credits);
        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        var normalizedReason = NormalizeReason(reason);
        if (!settings.CustomerChargingEnabled) return null;
        RequireSerializableCallerTransaction("Credit debit admission");
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var existing = await FindEntryAsync(workspaceId, normalizedKey, cancellationToken);
        if (existing is not null)
        {
            EnsureDebitReplayMatches(existing, usageTransactionId, credits, normalizedReason, actorUserId);
            return new(existing, false);
        }
        var usage = await db.UsageTransactions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == usageTransactionId && item.WorkspaceId == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException("The usage transaction was not found in the requested workspace.");
        if (usage.Status != UsageTransactionStatus.Completed || !usage.IsBillable)
            throw new InvalidOperationException("Only a completed, billable usage transaction can create a credit debit.");

        var priorDebit = await db.CreditLedgerEntries.AsNoTracking()
            .SingleOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.UsageTransactionId == usageTransactionId && item.Type == CreditLedgerEntryType.Debit, cancellationToken);
        if (priorDebit is not null)
            throw new InvalidOperationException("The usage transaction already has a credit debit.");

        var now = DateTime.UtcNow;
        var lots = await GetActiveLotBalancesAsync(workspaceId, now, cancellationToken);
        var unallocatedCredits = await GetUnallocatedMovementsAsync(workspaceId, cancellationToken);
        var identifiableCredits = lots.Sum(item => item.Balance);
        // Unknown positive history is not an eligible source for a new debit.
        // Unknown negative history can reduce the pooled net, but does not gain
        // an entitlement attribution of its own.
        var availableCredits = Math.Min(identifiableCredits, checked(identifiableCredits + unallocatedCredits));
        if (availableCredits < credits)
            throw new InvalidOperationException("The workspace does not have enough credits for this usage debit.");

        // Owner decisions 5, 6, and 10 set the prospective spend order: included,
        // separate administrative-courtesy grants, then purchased; FEFO within
        // each category, perpetual grants last, and issue-time/ID as stable ties.
        // Older unallocated movements remain untouched. They can remain part of
        // the pooled signed total, but cannot be used as a source for a new debit.
        var spend = AllocateByPolicy(lots, credits);
        var split = spend.Count > 1;
        var entry = NewEntry(workspaceId, split ? null : spend[0].EntitlementId,
            CreditLedgerEntryType.Debit, -credits, normalizedKey, normalizedReason, actorUserId, now);
        entry.UsageTransactionId = usageTransactionId;
        var ledgerAllocations = split
            ? spend.Select(item => new CreditLedgerAllocation
            {
                Id = Guid.NewGuid(),
                CreditLedgerEntryId = entry.Id,
                CreditEntitlementId = item.EntitlementId,
                Amount = -item.Credits,
            }).ToList()
            : [];
        db.CreditLedgerEntries.Add(entry);
        db.CreditLedgerAllocations.AddRange(ledgerAllocations);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
            return new(entry, true);
        }
        catch (Exception exception) when (IsSerializationFailure(exception))
        {
            // PostgreSQL can report a serialization failure after it has already
            // completed the transaction. Let the owned transaction dispose and
            // roll back if needed; an explicit rollback here can mask SQLSTATE 40001.
            foreach (var allocation in ledgerAllocations)
                db.Entry(allocation).State = EntityState.Detached;
            db.Entry(entry).State = EntityState.Detached;
            throw;
        }
        catch (Exception exception) when ((exception is DbUpdateException or DbException) && !IsSerializationFailure(exception))
        {
            if (ownsTransaction) await transaction!.RollbackAsync(CancellationToken.None);
            db.Entry(entry).State = EntityState.Detached;
            foreach (var allocation in ledgerAllocations)
                db.Entry(allocation).State = EntityState.Detached;
            var concurrent = await FindEntryAsync(workspaceId, normalizedKey, cancellationToken);
            if (concurrent is not null)
            {
                EnsureDebitReplayMatches(concurrent, usageTransactionId, credits, normalizedReason, actorUserId);
                return new(concurrent, false);
            }

            var concurrentUsageDebit = await db.CreditLedgerEntries.AsNoTracking().SingleOrDefaultAsync(item =>
                item.WorkspaceId == workspaceId && item.UsageTransactionId == usageTransactionId && item.Type == CreditLedgerEntryType.Debit,
                cancellationToken);
            if (concurrentUsageDebit is not null)
                throw new InvalidOperationException("The usage transaction already has a credit debit.");
            throw;
        }
    }

    public async Task<CreditMovementResult> ReverseAsync(
        Guid workspaceId, Guid originalEntryId, string idempotencyKey, string reason,
        Guid? actorUserId = null, CancellationToken cancellationToken = default)
        => await ReverseInternalAsync(workspaceId, originalEntryId, idempotencyKey, reason, CreditLedgerEntryType.Reversal, actorUserId, cancellationToken);

    public async Task<CreditMovementResult> RefundAsync(
        Guid workspaceId, Guid originalEntryId, string idempotencyKey, string reason,
        Guid? actorUserId = null, CancellationToken cancellationToken = default)
        => await ReverseInternalAsync(workspaceId, originalEntryId, idempotencyKey, reason, CreditLedgerEntryType.Refund, actorUserId, cancellationToken);

    public async Task<CreditMovementResult> RefundUndeliveredUsageAsync(
        Guid workspaceId, Guid originalDebitEntryId, string idempotencyKey, string reason,
        Guid? actorUserId = null, CancellationToken cancellationToken = default)
        => await RefundUndeliveredUsageInternalAsync(workspaceId, originalDebitEntryId, idempotencyKey, reason, actorUserId, cancellationToken);

    private Task<CreditMovementResult> RefundUndeliveredUsageInternalAsync(
        Guid workspaceId, Guid originalDebitEntryId, string idempotencyKey, string reason,
        Guid? actorUserId, CancellationToken cancellationToken) =>
        ExecuteWithSerializationRetryAsync(
            () => RefundUndeliveredUsageAttemptAsync(workspaceId, originalDebitEntryId, idempotencyKey, reason,
                actorUserId, cancellationToken), cancellationToken);

    private async Task<CreditMovementResult> RefundUndeliveredUsageAttemptAsync(
        Guid workspaceId, Guid originalDebitEntryId, string idempotencyKey, string reason,
        Guid? actorUserId, CancellationToken cancellationToken)
    {
        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        var normalizedReason = NormalizeReason(reason);
        RequireSerializableCallerTransaction("Undelivered usage refund");
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var original = await db.CreditLedgerEntries.AsNoTracking()
            .SingleOrDefaultAsync(entry => entry.Id == originalDebitEntryId && entry.WorkspaceId == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException("The usage debit to refund was not found in the requested workspace.");
        if (original.Type != CreditLedgerEntryType.Debit || original.Amount >= 0 || original.Amount == long.MinValue || !original.UsageTransactionId.HasValue)
            throw new InvalidOperationException("An undelivered-job refund requires an attributable usage debit.");
        var usage = await db.UsageTransactions.AsNoTracking()
            .Include(item => item.GenerationJob)
            .SingleOrDefaultAsync(item => item.Id == original.UsageTransactionId.Value && item.WorkspaceId == workspaceId, cancellationToken);
        if (usage?.GenerationJob is null || usage.GenerationJob.Status != GenerationJobStatus.Failed)
            throw new InvalidOperationException("An undelivered-job refund requires a linked generation job in the failed state.");

        var existing = await FindEntryAsync(workspaceId, normalizedKey, cancellationToken);
        if (existing is not null)
        {
            EnsureReversalReplayMatches(existing, CreditLedgerEntryType.Refund, originalDebitEntryId,
                -original.Amount, normalizedReason, actorUserId);
            return new(existing, false);
        }
        var priorReversal = await db.CreditLedgerEntries.AsNoTracking()
            .SingleOrDefaultAsync(entry => entry.ReversesEntryId == original.Id, cancellationToken);
        if (priorReversal is not null)
            throw new InvalidOperationException("The credit ledger entry has already been reversed.");

        var sourceAllocations = await db.CreditLedgerAllocations.AsNoTracking()
            .Where(allocation => allocation.CreditLedgerEntryId == original.Id)
            .OrderBy(allocation => allocation.CreditEntitlementId)
            .ToListAsync(cancellationToken);
        if (sourceAllocations.Count > 0 && original.CreditEntitlementId.HasValue)
            throw new InvalidOperationException("The usage debit has conflicting direct and split lot ownership.");
        var sourceParts = sourceAllocations.Count > 0
            ? sourceAllocations.Select(allocation => (allocation.CreditEntitlementId, allocation.Amount)).ToList()
            : original.CreditEntitlementId.HasValue
                ? [(original.CreditEntitlementId.Value, original.Amount)]
                : [];
        if (sourceParts.Count == 0 || sourceParts.Any(part => part.Amount >= 0) || sourceParts.Sum(part => part.Amount) != original.Amount)
            throw new InvalidOperationException("The usage debit has unknown or inconsistent historical lot ownership; no replacement balance was inferred.");

        var sourceIds = sourceParts.Select(part => part.CreditEntitlementId).Distinct().ToArray();
        var sourceEntitlements = await db.CreditEntitlements.AsNoTracking()
            .Where(entitlement => entitlement.WorkspaceId == workspaceId && sourceIds.Contains(entitlement.Id))
            .ToDictionaryAsync(entitlement => entitlement.Id, cancellationToken);
        if (sourceEntitlements.Count != sourceIds.Length)
            throw new InvalidOperationException("A source entitlement for the usage debit was not found in the requested workspace.");

        var now = DateTime.UtcNow;
        var refundEntry = NewEntry(workspaceId, null, CreditLedgerEntryType.Refund, -original.Amount,
            normalizedKey, normalizedReason, actorUserId, now);
        refundEntry.ReversesEntryId = original.Id;
        refundEntry.UsageTransactionId = original.UsageTransactionId;
        var replacementEntitlements = new List<CreditEntitlement>();
        var refundAllocations = new List<CreditLedgerAllocation>();
        foreach (var part in sourceParts)
        {
            var source = sourceEntitlements[part.CreditEntitlementId];
            var amount = -part.Amount;
            var destination = source;
            if (source.ExpiresAt.HasValue && source.ExpiresAt.Value <= now)
            {
                destination = new CreditEntitlement
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = workspaceId,
                    BillingPeriodId = source.BillingPeriodId,
                    Type = source.Type,
                    GrantedCredits = amount,
                    GrantedAt = now,
                    ExpiresAt = null,
                    IdempotencyKey = ReplacementEntitlementKey(normalizedKey, source.Id),
                    SourceReference = $"undelivered-refund:{refundEntry.Id}:{original.Id}",
                    CreatedAt = now,
                };
                replacementEntitlements.Add(destination);
            }
            refundAllocations.Add(new CreditLedgerAllocation
            {
                Id = Guid.NewGuid(),
                CreditLedgerEntryId = refundEntry.Id,
                CreditEntitlementId = destination.Id,
                Amount = amount,
            });
        }
        if (refundAllocations.Sum(allocation => allocation.Amount) != refundEntry.Amount)
            throw new InvalidOperationException("The refund allocation does not reconcile to the original debit.");

        db.CreditEntitlements.AddRange(replacementEntitlements);
        db.CreditLedgerEntries.Add(refundEntry);
        db.CreditLedgerAllocations.AddRange(refundAllocations);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
            return new(refundEntry, true);
        }
        catch (Exception exception) when (IsSerializationFailure(exception))
        {
            if (ownsTransaction) await transaction!.RollbackAsync(CancellationToken.None);
            foreach (var allocation in refundAllocations)
                db.Entry(allocation).State = EntityState.Detached;
            db.Entry(refundEntry).State = EntityState.Detached;
            foreach (var entitlement in replacementEntitlements)
                db.Entry(entitlement).State = EntityState.Detached;
            throw;
        }
        catch (Exception exception) when ((exception is DbUpdateException or DbException) && !IsSerializationFailure(exception))
        {
            if (ownsTransaction) await transaction!.RollbackAsync(CancellationToken.None);
            db.Entry(refundEntry).State = EntityState.Detached;
            foreach (var entitlement in replacementEntitlements)
                db.Entry(entitlement).State = EntityState.Detached;
            foreach (var allocation in refundAllocations)
                db.Entry(allocation).State = EntityState.Detached;
            var concurrent = await FindEntryAsync(workspaceId, normalizedKey, cancellationToken);
            if (concurrent is not null)
            {
                EnsureReversalReplayMatches(concurrent, CreditLedgerEntryType.Refund, originalDebitEntryId,
                    -original.Amount, normalizedReason, actorUserId);
                return new(concurrent, false);
            }
            var concurrentRefund = await db.CreditLedgerEntries.AsNoTracking()
                .SingleOrDefaultAsync(item => item.ReversesEntryId == originalDebitEntryId, cancellationToken);
            if (concurrentRefund is not null)
                throw new InvalidOperationException("The credit ledger entry has already been reversed.");
            throw;
        }
    }

    private Task<CreditMovementResult> ReverseInternalAsync(
        Guid workspaceId, Guid originalEntryId, string idempotencyKey, string reason,
        CreditLedgerEntryType entryType, Guid? actorUserId, CancellationToken cancellationToken) =>
        ExecuteWithSerializationRetryAsync(
            () => ReverseInternalAttemptAsync(workspaceId, originalEntryId, idempotencyKey, reason, entryType,
                actorUserId, cancellationToken), cancellationToken);

    private async Task<CreditMovementResult> ReverseInternalAttemptAsync(
        Guid workspaceId, Guid originalEntryId, string idempotencyKey, string reason,
        CreditLedgerEntryType entryType, Guid? actorUserId, CancellationToken cancellationToken)
    {
        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        var normalizedReason = NormalizeReason(reason);
        RequireSerializableCallerTransaction("Credit compensation");
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        var original = await db.CreditLedgerEntries.AsNoTracking()
            .SingleOrDefaultAsync(entry => entry.Id == originalEntryId && entry.WorkspaceId == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException("The credit ledger entry to reverse was not found.");
        if (original.Amount == 0) throw new InvalidOperationException("A zero-value credit entry cannot be reversed.");
        if (original.Amount == long.MinValue) throw new InvalidOperationException("The credit ledger entry amount cannot be safely reversed.");
        var existing = await FindEntryAsync(workspaceId, normalizedKey, cancellationToken);
        if (existing is not null)
        {
            EnsureReversalReplayMatches(existing, entryType, originalEntryId, -original.Amount, normalizedReason, actorUserId);
            return new(existing, false);
        }
        if (original.Type is CreditLedgerEntryType.Refund or CreditLedgerEntryType.Reversal)
            throw new InvalidOperationException("A compensating credit ledger entry cannot be adjusted again.");
        var priorReversal = await db.CreditLedgerEntries.AsNoTracking()
            .SingleOrDefaultAsync(entry => entry.ReversesEntryId == original.Id, cancellationToken);
        if (priorReversal is not null)
            throw new InvalidOperationException("The credit ledger entry has already been reversed.");
        var sourceAllocations = await db.CreditLedgerAllocations.AsNoTracking()
            .Where(allocation => allocation.CreditLedgerEntryId == original.Id)
            .OrderBy(allocation => allocation.CreditEntitlementId)
            .ToListAsync(cancellationToken);
        if (sourceAllocations.Count > 0 && (original.CreditEntitlementId.HasValue ||
            sourceAllocations.Sum(allocation => allocation.Amount) != original.Amount ||
            sourceAllocations.Any(allocation => Math.Sign(allocation.Amount) != Math.Sign(original.Amount))))
            throw new InvalidOperationException("The source credit movement has incomplete lot-allocation records.");

        var entry = NewEntry(workspaceId, sourceAllocations.Count > 0 ? null : original.CreditEntitlementId,
            entryType, -original.Amount, normalizedKey, normalizedReason, actorUserId, DateTime.UtcNow);
        entry.ReversesEntryId = original.Id;
        entry.UsageTransactionId = original.UsageTransactionId;
        var compensationAllocations = sourceAllocations.Select(allocation => new CreditLedgerAllocation
        {
            Id = Guid.NewGuid(),
            CreditLedgerEntryId = entry.Id,
            CreditEntitlementId = allocation.CreditEntitlementId,
            Amount = -allocation.Amount,
        }).ToList();
        db.CreditLedgerEntries.Add(entry);
        db.CreditLedgerAllocations.AddRange(compensationAllocations);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
            return new(entry, true);
        }
        catch (Exception exception) when (IsSerializationFailure(exception))
        {
            if (ownsTransaction) await transaction!.RollbackAsync(CancellationToken.None);
            foreach (var allocation in compensationAllocations)
                db.Entry(allocation).State = EntityState.Detached;
            db.Entry(entry).State = EntityState.Detached;
            throw;
        }
        catch (Exception exception) when ((exception is DbUpdateException or DbException) && !IsSerializationFailure(exception))
        {
            if (ownsTransaction) await transaction!.RollbackAsync(CancellationToken.None);
            db.Entry(entry).State = EntityState.Detached;
            foreach (var allocation in compensationAllocations)
                db.Entry(allocation).State = EntityState.Detached;
            var concurrent = await FindEntryAsync(workspaceId, normalizedKey, cancellationToken);
            if (concurrent is not null)
            {
                EnsureReversalReplayMatches(concurrent, entryType, originalEntryId, -original.Amount, normalizedReason, actorUserId);
                return new(concurrent, false);
            }

            var concurrentReversal = await db.CreditLedgerEntries.AsNoTracking().SingleOrDefaultAsync(item => item.ReversesEntryId == originalEntryId, cancellationToken);
            if (concurrentReversal is not null)
                throw new InvalidOperationException("The credit ledger entry has already been reversed.");
            throw;
        }
    }

    private void RequireSerializableCallerTransaction(string operation)
    {
        var current = db.Database.CurrentTransaction;
        if (current is not null && current.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException($"{operation} requires a Serializable transaction.");
    }

    private async Task<T> ExecuteWithSerializationRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        const int maximumRetries = 3;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (Exception exception) when (attempt < maximumRetries
                && db.Database.CurrentTransaction is null
                && IsSerializationFailure(exception))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken);
            }
        }
    }

    private static bool IsSerializationFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: "40001" }) return true;
        }

        return false;
    }

    private async Task<List<CreditLotBalance>> GetActiveLotBalancesAsync(Guid workspaceId, DateTime now, CancellationToken cancellationToken)
    {
        var entitlements = await db.CreditEntitlements.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && (!item.ExpiresAt.HasValue || item.ExpiresAt > now))
            .ToListAsync(cancellationToken);
        if (entitlements.Count == 0) return [];

        var activeIds = entitlements.Select(item => item.Id).ToArray();
        var directBalances = await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.CreditEntitlementId.HasValue && activeIds.Contains(item.CreditEntitlementId.Value))
            .GroupBy(item => item.CreditEntitlementId!.Value)
            .Select(group => new { EntitlementId = group.Key, Balance = group.Sum(item => item.Amount) })
            .ToListAsync(cancellationToken);
        var allocatedBalances = await db.CreditLedgerAllocations.AsNoTracking()
            .Where(item => activeIds.Contains(item.CreditEntitlementId) &&
                item.CreditLedgerEntry.WorkspaceId == workspaceId && item.CreditEntitlement.WorkspaceId == workspaceId)
            .GroupBy(item => item.CreditEntitlementId)
            .Select(group => new { EntitlementId = group.Key, Balance = group.Sum(item => item.Amount) })
            .ToListAsync(cancellationToken);

        var balances = new Dictionary<Guid, long>();
        foreach (var item in directBalances) balances[item.EntitlementId] = item.Balance;
        foreach (var item in allocatedBalances)
            balances[item.EntitlementId] = checked(balances.GetValueOrDefault(item.EntitlementId) + item.Balance);

        return entitlements.Select(item => new CreditLotBalance(
            item.Id, item.Type, item.ExpiresAt, item.GrantedAt, balances.GetValueOrDefault(item.Id))).ToList();
    }

    private async Task<long> GetUnallocatedMovementsAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        return await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && !item.CreditEntitlementId.HasValue &&
                !db.CreditLedgerAllocations.Any(allocation => allocation.CreditLedgerEntryId == item.Id))
            .Select(item => (long?)item.Amount)
            .SumAsync(cancellationToken) ?? 0L;
    }

    private static List<CreditLotSpend> AllocateByPolicy(IReadOnlyCollection<CreditLotBalance> lots, long credits)
    {
        var remaining = credits;
        var allocations = new List<CreditLotSpend>();
        foreach (var lot in lots
            .Where(item => item.Balance > 0 && item.Type is CreditEntitlementType.IncludedMonthly or CreditEntitlementType.AdministrativeCorrection or CreditEntitlementType.Purchased)
            .OrderBy(item => EntitlementPriority(item.Type))
            .ThenBy(item => item.ExpiresAt ?? DateTime.MaxValue)
            .ThenBy(item => item.GrantedAt)
            .ThenBy(item => item.EntitlementId))
        {
            if (remaining == 0) break;
            var used = Math.Min(remaining, lot.Balance);
            allocations.Add(new(lot.EntitlementId, used));
            remaining -= used;
        }

        if (remaining > 0)
            throw new InvalidOperationException("The workspace does not have enough credits with unambiguous active-lot attribution for this usage debit.");
        return allocations;
    }

    private static int EntitlementPriority(CreditEntitlementType type) => type switch
    {
        CreditEntitlementType.IncludedMonthly => 0,
        CreditEntitlementType.AdministrativeCorrection => 1,
        CreditEntitlementType.Purchased => 2,
        _ => int.MaxValue,
    };

    private static string ReplacementEntitlementKey(string refundKey, Guid sourceEntitlementId)
    {
        var input = Encoding.UTF8.GetBytes($"{refundKey}|{sourceEntitlementId:N}");
        var hash = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        return $"undelivered-replacement:{hash}";
    }

    private sealed record CreditLotBalance(Guid EntitlementId, CreditEntitlementType Type, DateTime? ExpiresAt, DateTime GrantedAt, long Balance);
    private sealed record CreditLotSpend(Guid EntitlementId, long Credits);

    private Task<CreditLedgerEntry?> FindEntryAsync(Guid workspaceId, string idempotencyKey, CancellationToken cancellationToken) =>
        db.CreditLedgerEntries
            .Include(entry => entry.CreditEntitlement)
            .Include(entry => entry.Allocations)
            .SingleOrDefaultAsync(entry => entry.WorkspaceId == workspaceId && entry.IdempotencyKey == idempotencyKey, cancellationToken);

    private void EnsureGrantReplayMatches(
        CreditLedgerEntry existing,
        CreditEntitlementType entitlementType,
        long credits,
        string reason,
        DateTime? expiresAt,
        Guid? billingPeriodId,
        Guid? actorUserId,
        string? sourceReference)
    {
        var entitlement = existing.CreditEntitlement;
        if (existing.Amount != credits ||
            existing.Type != CreditLedgerEntryTypeFor(entitlementType) ||
            entitlement is null ||
            entitlement.Type != entitlementType ||
            entitlement.GrantedCredits != credits ||
            entitlement.BillingPeriodId != billingPeriodId ||
            !GrantExpiryMatches(entitlement.ExpiresAt, expiresAt) ||
            !string.Equals(entitlement.SourceReference, sourceReference, StringComparison.Ordinal) ||
            existing.ActorUserId != actorUserId ||
            existing.Reason != reason)
            throw new InvalidOperationException("The credit grant idempotency key belongs to a different movement.");
    }

    private bool GrantExpiryMatches(DateTime? persisted, DateTime? requested)
    {
        if (persisted == requested) return true;
        if (!persisted.HasValue || !requested.HasValue ||
            !string.Equals(db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
            return false;

        // PostgreSQL stores timestamps to microsecond precision. Treat values
        // that persist identically as the same replay request without changing
        // the stored expiry or broadening precision for other providers.
        const long ticksPerMicrosecond = 10;
        return persisted.Value.Ticks / ticksPerMicrosecond == requested.Value.Ticks / ticksPerMicrosecond;
    }

    private static void EnsureDebitReplayMatches(CreditLedgerEntry existing, Guid usageTransactionId, long credits, string reason, Guid? actorUserId)
    {
        if (existing.Type != CreditLedgerEntryType.Debit || existing.Amount != -credits || existing.UsageTransactionId != usageTransactionId || existing.Reason != reason || existing.ActorUserId != actorUserId)
            throw new InvalidOperationException("The credit debit idempotency key belongs to a different movement.");
    }

    private static void EnsureReversalReplayMatches(CreditLedgerEntry existing, CreditLedgerEntryType entryType, Guid originalEntryId, long amount, string reason, Guid? actorUserId)
    {
        if (existing.Type != entryType || existing.ReversesEntryId != originalEntryId || existing.Amount != amount || existing.Reason != reason || existing.ActorUserId != actorUserId)
            throw new InvalidOperationException("The credit reversal idempotency key belongs to a different movement.");
    }

    private static CreditLedgerEntry NewEntry(Guid workspaceId, Guid? entitlementId, CreditLedgerEntryType type, long amount, string idempotencyKey, string reason, Guid? actorUserId, DateTime now) => new()
    {
        Id = Guid.NewGuid(), WorkspaceId = workspaceId, CreditEntitlementId = entitlementId, Type = type,
        Amount = amount, IdempotencyKey = idempotencyKey, Reason = reason.Trim(), ActorUserId = actorUserId, CreatedAt = now,
    };

    private static CreditLedgerEntryType CreditLedgerEntryTypeFor(CreditEntitlementType type) => type switch
    {
        CreditEntitlementType.AdministrativeCorrection => CreditLedgerEntryType.AdministrativeCorrection,
        _ => CreditLedgerEntryType.Grant,
    };

    private static void ValidatePositiveCredits(long credits)
    {
        if (credits <= 0) throw new ArgumentOutOfRangeException(nameof(credits), "Credit movements must be greater than zero.");
    }

    private static string NormalizeIdempotencyKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("A credit movement idempotency key is required.", nameof(value));
        var normalized = value.Trim();
        if (normalized.Length > 180) throw new ArgumentException("The credit movement idempotency key is too long.", nameof(value));
        return normalized;
    }

    private static string NormalizeReason(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("An auditable credit movement reason is required.", nameof(value));
        var normalized = value.Trim();
        if (normalized.Length > 500) throw new ArgumentException("The credit movement reason is too long.", nameof(value));
        return normalized;
    }

    private static string? NormalizeOptionalReference(string? value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim();
        if (normalized.Length > maxLength) throw new ArgumentException($"The {name} is too long.", name);
        return normalized;
    }
}
