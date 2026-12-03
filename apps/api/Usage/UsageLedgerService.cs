using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

public interface IUsageChargingService
{
    decimal CalculateCustomerCharge(UsageTransaction transaction);
}

public sealed class SafeUsageChargingService : IUsageChargingService
{
    public decimal CalculateCustomerCharge(UsageTransaction transaction) => 0m;
}

public interface IUsageCostControl
{
    bool HasWorkspaceSpendCeilings => false;
    Task LockWorkspaceForAdmissionAsync(Guid workspaceId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task<UsagePreflightResult> CheckPreflightAsync(
        Guid workspaceId,
        UsageFeature feature,
        decimal? estimatedProviderCostUsd,
        CancellationToken cancellationToken = default);

    Task MarkAnomalyAsync(UsageTransaction transaction, CancellationToken cancellationToken = default);
}

public sealed class UsageCostControl(
    TaslimDbContext db,
    Microsoft.Extensions.Options.IOptions<UsageControlOptions> options,
    ILogger<UsageCostControl> logger) : IUsageCostControl
{
    private readonly UsageControlOptions settings = options.Value;
    public bool HasWorkspaceSpendCeilings => settings.GuardrailsEnabled
        && (settings.DailyWorkspaceProviderCostCeilingUsd.HasValue || settings.MonthlyWorkspaceProviderCostCeilingUsd.HasValue);

    public async Task LockWorkspaceForAdmissionAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        if (!HasWorkspaceSpendCeilings) return;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Workspace usage admission locking requires an active database transaction.");

        var locked = await db.Workspaces
            .Where(workspace => workspace.Id == workspaceId)
            .ExecuteUpdateAsync(update => update.SetProperty(workspace => workspace.UpdatedAt, workspace => workspace.UpdatedAt), cancellationToken);
        if (locked != 1) throw new InvalidOperationException("The usage-control workspace could not be locked.");
    }

    public async Task<UsagePreflightResult> CheckPreflightAsync(
        Guid workspaceId,
        UsageFeature feature,
        decimal? estimatedProviderCostUsd,
        CancellationToken cancellationToken = default)
    {
        var estimate = estimatedProviderCostUsd.HasValue
            ? decimal.Round(Math.Max(0m, estimatedProviderCostUsd.Value), 8, MidpointRounding.AwayFromZero)
            : (decimal?)null;
        if (!settings.GuardrailsEnabled) return new UsagePreflightResult(true, estimate);
        if (!estimate.HasValue && settings.RejectUnknownEstimates)
            return new UsagePreflightResult(false, null, "COST_ESTIMATE_UNKNOWN", "The provider cost could not be estimated safely.");

        if (settings.MaxEstimatedProviderCostPerGenerationUsd is { } single && estimate > single)
            return new UsagePreflightResult(false, estimate, "COST_ESTIMATE_EXCEEDS_LIMIT", "This operation exceeds the configured safety limit.");

        var now = DateTime.UtcNow;
        if (settings.DailyWorkspaceProviderCostCeilingUsd is { } daily)
        {
            var start = now.Date;
            var (spent, hasUnknown) = await ProviderCostForWindowAsync(workspaceId, start, now, cancellationToken);
            if (hasUnknown)
                return new UsagePreflightResult(false, estimate, "WORKSPACE_COST_UNKNOWN", "This workspace has provider exposure that cannot be estimated safely.");
            if (spent + estimate.GetValueOrDefault() > daily)
                return new UsagePreflightResult(false, estimate, "DAILY_COST_CEILING_EXCEEDED", "This workspace has reached its configured daily safety limit.");
        }

        if (settings.MonthlyWorkspaceProviderCostCeilingUsd is { } monthly)
        {
            var start = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var (spent, hasUnknown) = await ProviderCostForWindowAsync(workspaceId, start, now, cancellationToken);
            if (hasUnknown)
                return new UsagePreflightResult(false, estimate, "WORKSPACE_COST_UNKNOWN", "This workspace has provider exposure that cannot be estimated safely.");
            if (spent + estimate.GetValueOrDefault() > monthly)
                return new UsagePreflightResult(false, estimate, "MONTHLY_COST_CEILING_EXCEEDED", "This workspace has reached its configured monthly safety limit.");
        }

        return new UsagePreflightResult(true, estimate);
    }

    public async Task MarkAnomalyAsync(UsageTransaction transaction, CancellationToken cancellationToken = default)
    {
        var code = await FindAnomalyCodeAsync(transaction, cancellationToken);
        if (code is null) return;
        transaction.IsAnomalous = true;
        transaction.AnomalyCode = code;
        transaction.AnomalyDetectedAt ??= DateTime.UtcNow;
        logger.LogWarning(
            "Usage anomaly flagged. TransactionId={TransactionId}; WorkspaceId={WorkspaceId}; Feature={Feature}; AnomalyCode={AnomalyCode}; ProviderCostUsd={ProviderCostUsd}",
            transaction.Id, transaction.WorkspaceId, transaction.Feature, code, transaction.ProviderCostUsd);
    }

    private async Task<(decimal Cost, bool HasUnknown)> ProviderCostForWindowAsync(Guid workspaceId, DateTime start, DateTime end, CancellationToken cancellationToken)
    {
        var reservations = db.UsageTransactions.AsNoTracking()
            .Where(row => row.WorkspaceId == workspaceId);
        var window = reservations.Where(row => row.CreatedAt >= start && row.CreatedAt < end);
        var amounts = window.Select(row => new
        {
            Cost = row.Status == UsageTransactionStatus.Completed || row.Status == UsageTransactionStatus.Failed
                ? row.ProviderCostKnown ? row.ProviderCostUsd : 0m
                : row.Status == UsageTransactionStatus.Pending ? row.EstimatedProviderCostUsd ?? 0m : 0m,
            Unknown = row.Status != UsageTransactionStatus.Cancelled
                && (row.Status == UsageTransactionStatus.Pending ? !row.EstimatedProviderCostUsd.HasValue : !row.ProviderCostKnown),
        });
        var rows = await amounts.ToListAsync(cancellationToken);
        var cancelled = await CancelledGenerationSpend.ForCancelledReservationsAsync(
            db, reservations, start, end, cancellationToken);
        return (rows.Sum(row => row.Cost) + cancelled.Sum(row => row.KnownCostUsd),
            rows.Any(row => row.Unknown) || cancelled.Any(row => row.Unknown));
    }

    private async Task<string?> FindAnomalyCodeAsync(UsageTransaction transaction, CancellationToken cancellationToken)
    {
        if (settings.SingleTransactionAnomalyThresholdUsd is { } single && transaction.ProviderCostUsd > single)
            return "SINGLE_TRANSACTION_COST_THRESHOLD";

        if (settings.DailyWorkspaceAnomalyThresholdUsd is { } daily)
        {
            var start = transaction.CreatedAt.Date;
            var (spent, hasUnknown) = await ProviderCostForWindowAsync(transaction.WorkspaceId, start, DateTime.UtcNow, cancellationToken);
            if (hasUnknown) return "PROVIDER_COST_UNKNOWN";
            if (spent > daily) return "DAILY_WORKSPACE_COST_THRESHOLD";
        }

        if (settings.RepeatedFailedOperationsThreshold is { } failures && failures > 0)
        {
            var start = DateTime.UtcNow.AddMinutes(-Math.Abs(settings.RepeatedFailedOperationsWindowMinutes));
            var count = await db.UsageTransactions.CountAsync(item =>
                item.WorkspaceId == transaction.WorkspaceId &&
                item.Status == UsageTransactionStatus.Failed &&
                item.CreatedAt >= start, cancellationToken);
            if (count >= failures) return "REPEATED_FAILED_OPERATIONS";
        }

        return null;
    }
}

public sealed record UsageAdjustmentResult(UsageTransactionAdjustment Adjustment, bool Created);

public interface IUsageLedgerService
{
    Task<UsageTransaction> GetOrCreatePendingAsync(
        Guid workspaceId,
        Guid userId,
        Guid? projectId,
        Guid? conversationId,
        string requestId,
        UsageFeature feature,
        CancellationToken cancellationToken = default,
        Guid? generationJobId = null,
        decimal? estimatedProviderCostUsd = null,
        string? costEstimateJson = null);

    Task CompleteAsync(UsageTransaction transaction, AiUsageMetadata usage, CancellationToken cancellationToken = default);
    Task ReconcileVerifiedTerminalSpendAsync(
        UsageTransaction transaction,
        GenerationJobStatus terminalJobStatus,
        string failureCode,
        AiUsageMetadata verifiedUsage,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Verified terminal provider-spend reconciliation is not supported by this ledger.");
    Task FailAsync(UsageTransaction transaction, string failureCode, AiUsageMetadata? usage = null, CancellationToken cancellationToken = default);
    Task CancelAsync(UsageTransaction transaction, string cancellationCode, CancellationToken cancellationToken = default);
    Task CancelAsync(UsageTransaction transaction, string cancellationCode, AiUsageMetadata? usage, CancellationToken cancellationToken = default) =>
        CancelAsync(transaction, cancellationCode, cancellationToken);
    Task<UsageAdjustmentResult?> RefundAsync(UsageTransaction transaction, CancellationToken cancellationToken = default);
    Task<UsageAdjustmentResult?> ReverseAsync(UsageTransaction transaction, string idempotencyKey, string reason, CancellationToken cancellationToken = default);
}

/// <summary>
/// Raised when a request id resolves to a usage transaction owned by a different accounting scope.
/// Derives from <see cref="InvalidOperationException"/> so every existing handler keeps its current
/// fail-closed behaviour, while callers gain a stable type and code to map a scoped conflict to a
/// 409 response instead of presenting it as a provider outage.
/// </summary>
public sealed class UsageRequestScopeConflictException : InvalidOperationException
{
    public const string ErrorCode = "USAGE_REQUEST_SCOPE_CONFLICT";

    public UsageRequestScopeConflictException()
        : base("The usage request id belongs to a different accounting scope.")
    {
    }

    public string Code { get; } = ErrorCode;
}

public sealed class UsageLedgerService(
    TaslimDbContext db,
    IAiCostCalculator costCalculator,
    IUsageChargingService chargingService,
    IUsageCostControl costControl,
    ILogger<UsageLedgerService> logger) : IUsageLedgerService
{
    public async Task<UsageTransaction> GetOrCreatePendingAsync(
        Guid workspaceId,
        Guid userId,
        Guid? projectId,
        Guid? conversationId,
        string requestId,
        UsageFeature feature,
        CancellationToken cancellationToken = default,
        Guid? generationJobId = null,
        decimal? estimatedProviderCostUsd = null,
        string? costEstimateJson = null)
    {
        var existing = await db.UsageTransactions.SingleOrDefaultAsync(transaction =>
            transaction.WorkspaceId == workspaceId && transaction.RequestId == requestId && transaction.Feature == feature,
            cancellationToken);
        if (existing is not null)
        {
            EnsureRequestScopeMatches(existing, userId, projectId, conversationId, generationJobId);
            // A generation transaction is permanently tied to its job idempotency key.
            // Never reopen a terminal generation after a retry or duplicate worker delivery.
            if (existing.GenerationJobId.HasValue && existing.Status is (UsageTransactionStatus.Failed or UsageTransactionStatus.Cancelled or UsageTransactionStatus.Completed or UsageTransactionStatus.Refunded))
                return existing;
            if (existing.Status is UsageTransactionStatus.Failed or UsageTransactionStatus.Cancelled)
            {
                existing.Status = UsageTransactionStatus.Pending;
                existing.ProviderCostUsd = 0m;
                existing.ProviderCostKnown = false;
                existing.ChargedAmount = 0m;
                existing.ReversedAmount = 0m;
                existing.IsBillable = false;
                existing.EstimatedProviderCostUsd = estimatedProviderCostUsd;
                existing.CostEstimateJson = costEstimateJson;
                existing.ReservedAt = DateTime.UtcNow;
                existing.ActualRecordedAt = null;
                existing.BillableAt = null;
                existing.CompletedAt = null;
                existing.RefundedAt = null;
                existing.FailureCode = null;
                existing.CostBasis = null;
                existing.PricingVersion = null;
                existing.PricingSnapshotJson = null;
                existing.IsAnomalous = false;
                existing.AnomalyCode = null;
                existing.AnomalyDetectedAt = null;
                existing.Provider = "pending";
                existing.Model = "pending";
                await db.SaveChangesAsync(cancellationToken);
            }
            return existing;
        }

        var transaction = new UsageTransaction
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UserId = userId,
            ProjectId = projectId,
            ConversationId = conversationId,
            GenerationJobId = generationJobId,
            RequestId = requestId,
            Feature = feature,
            Provider = "pending",
            Model = "pending",
            Status = UsageTransactionStatus.Pending,
            EstimatedProviderCostUsd = estimatedProviderCostUsd,
            CostEstimateJson = costEstimateJson,
            ProviderCostUsd = 0m,
            ProviderCostKnown = false,
            ChargedAmount = 0m,
            ReversedAmount = 0m,
            IsBillable = false,
            ChargedUnit = UsageChargeUnit.Usd,
            Currency = UsageCurrencies.Usd,
            CreatedAt = DateTime.UtcNow,
            ReservedAt = DateTime.UtcNow,
        };
        db.UsageTransactions.Add(transaction);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return transaction;
        }
        catch (DbUpdateException)
        {
            db.Entry(transaction).State = EntityState.Detached;
            var concurrent = await db.UsageTransactions.SingleAsync(item =>
                item.WorkspaceId == workspaceId && item.RequestId == requestId && item.Feature == feature,
                cancellationToken);
            EnsureRequestScopeMatches(concurrent, userId, projectId, conversationId, generationJobId);
            logger.LogInformation("Usage transaction already exists for idempotent request. WorkspaceId={WorkspaceId}; Feature={Feature}", workspaceId, feature);
            return concurrent;
        }
    }

    private static void EnsureRequestScopeMatches(
        UsageTransaction existing,
        Guid userId,
        Guid? projectId,
        Guid? conversationId,
        Guid? generationJobId)
    {
        if (existing.UserId != userId
            || existing.ProjectId != projectId
            || existing.ConversationId != conversationId
            || existing.GenerationJobId != generationJobId)
            throw new UsageRequestScopeConflictException();
    }

    public async Task CompleteAsync(UsageTransaction transaction, AiUsageMetadata usage, CancellationToken cancellationToken = default)
    {
        IDbContextTransaction? settlementTransaction = null;
        try
        {
            if (costControl.HasWorkspaceSpendCeilings)
            {
                if (db.Database.CurrentTransaction is null)
                    settlementTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await costControl.LockWorkspaceForAdmissionAsync(transaction.WorkspaceId, cancellationToken);
                var entry = db.Entry(transaction);
                if (entry.State != EntityState.Added)
                {
                    await entry.ReloadAsync(cancellationToken);
                    if (entry.State == EntityState.Detached) return;
                }
            }

            if (transaction.Status is UsageTransactionStatus.Completed or UsageTransactionStatus.Refunded or UsageTransactionStatus.Failed or UsageTransactionStatus.Cancelled)
            {
                if (settlementTransaction is not null) await settlementTransaction.CommitAsync(cancellationToken);
                return;
            }
            if (transaction.Feature == UsageFeature.Music)
            {
                var resolution = await ResolveMusicSpendEvidenceAsync(transaction, requireReceipt: true, cancellationToken);
                if (!resolution.CanSettle || resolution.VerifiedUsage is null)
                {
                    await KeepMusicReservationPendingAsync(transaction, cancellationToken);
                    if (settlementTransaction is not null) await settlementTransaction.CommitAsync(cancellationToken);
                    return;
                }
                usage = resolution.VerifiedUsage;
            }

            var now = DateTime.UtcNow;
            var providerCost = costCalculator.Calculate(usage);
            var snapshot = string.IsNullOrWhiteSpace(usage.PricingSnapshotJson) ? costCalculator.GetPricingSnapshot(usage)?.ToJson() : usage.PricingSnapshotJson;
            transaction.Provider = usage.ProviderKey;
            transaction.Model = usage.ModelKey;
            transaction.Status = UsageTransactionStatus.Completed;
            transaction.InputTokens = usage.InputTokens;
            transaction.CachedInputTokens = usage.CachedInputTokens;
            transaction.OutputTokens = usage.OutputTokens;
            transaction.ImageInputTokens = usage.ImageInputTokens;
            transaction.ImageOutputTokens = usage.ImageOutputTokens;
            transaction.LatencyMs = usage.LatencyMs;
            transaction.ProviderCostUsd = providerCost ?? 0m;
            transaction.ProviderCostKnown = providerCost.HasValue;
            transaction.ChargedAmount = chargingService.CalculateCustomerCharge(transaction);
            transaction.ReversedAmount = 0m;
            transaction.IsBillable = true;
            transaction.Currency = string.IsNullOrWhiteSpace(usage.Currency) ? transaction.Currency : usage.Currency.Trim().ToUpperInvariant();
            transaction.CostBasis = string.IsNullOrWhiteSpace(usage.CostBasis)
                ? usage.ActualCost.HasValue ? UsageCostBasis.Actual : providerCost.HasValue ? UsageCostBasis.Estimated : UsageCostBasis.Unknown
                : usage.CostBasis;
            transaction.PricingVersion = string.IsNullOrWhiteSpace(usage.PricingVersion) ? costCalculator.GetPricingSnapshot(usage)?.Version : usage.PricingVersion;
            transaction.PricingSnapshotJson = snapshot;
            transaction.CostEstimateJson = usage.EstimatedCost.HasValue && string.IsNullOrWhiteSpace(transaction.CostEstimateJson)
                ? JsonSerializer.Serialize(new { amountUsd = usage.EstimatedCost, pricingVersion = usage.PricingVersion })
                : transaction.CostEstimateJson;
            transaction.SafeMetadataJson = usage.SafeMetadataJson;
            transaction.ActualRecordedAt = now;
            transaction.BillableAt = now;
            transaction.CompletedAt = now;
            transaction.FailureCode = null;
            await costControl.MarkAnomalyAsync(transaction, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            if (settlementTransaction is not null) await settlementTransaction.CommitAsync(cancellationToken);
            logger.LogInformation("Usage transaction completed. TransactionId={TransactionId}; Feature={Feature}; ProviderCostUsd={ProviderCostUsd}; PricingVersion={PricingVersion}", transaction.Id, transaction.Feature, transaction.ProviderCostUsd, transaction.PricingVersion ?? "none");
        }
        finally
        {
            if (settlementTransaction is not null) await settlementTransaction.DisposeAsync();
        }
    }

    public async Task ReconcileVerifiedTerminalSpendAsync(
        UsageTransaction transaction,
        GenerationJobStatus terminalJobStatus,
        string failureCode,
        AiUsageMetadata verifiedUsage,
        CancellationToken cancellationToken = default)
    {
        if (!transaction.GenerationJobId.HasValue
            || terminalJobStatus is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled)
            || verifiedUsage.ActualCost is not { } actualCost
            || actualCost < 0m
            || !string.Equals(verifiedUsage.Currency, UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(verifiedUsage.CostBasis, UsageCostBasis.Actual, StringComparison.Ordinal))
            return;

        IDbContextTransaction? settlementTransaction = null;
        try
        {
            if (costControl.HasWorkspaceSpendCeilings)
            {
                if (db.Database.CurrentTransaction is null)
                    settlementTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await costControl.LockWorkspaceForAdmissionAsync(transaction.WorkspaceId, cancellationToken);
                var entry = db.Entry(transaction);
                if (entry.State != EntityState.Added)
                {
                    await entry.ReloadAsync(cancellationToken);
                    if (entry.State == EntityState.Detached) return;
                }
            }

            if (transaction.Status == UsageTransactionStatus.Pending)
            {
                if (terminalJobStatus == GenerationJobStatus.Cancelled)
                    await CancelAsync(transaction, failureCode, verifiedUsage, cancellationToken);
                else
                    await FailAsync(transaction, failureCode, verifiedUsage, cancellationToken);
                if (settlementTransaction is not null) await settlementTransaction.CommitAsync(cancellationToken);
                return;
            }

            if (transaction.Status is not (UsageTransactionStatus.Failed or UsageTransactionStatus.Cancelled)
                || transaction.IsBillable
                || transaction.ChargedAmount != 0m
                || transaction.ReversedAmount != 0m)
            {
                if (settlementTransaction is not null) await settlementTransaction.CommitAsync(cancellationToken);
                return;
            }

            var providerCost = costCalculator.Calculate(verifiedUsage);
            if (providerCost is not { } finalCost || finalCost != actualCost)
            {
                if (settlementTransaction is not null) await settlementTransaction.CommitAsync(cancellationToken);
                return;
            }

            var expectedStatus = transaction.Status;
            var now = DateTime.UtcNow;
            var updated = await db.UsageTransactions
                .Where(item => item.Id == transaction.Id
                    && item.GenerationJobId == transaction.GenerationJobId
                    && item.Status == expectedStatus
                    && !item.IsBillable
                    && item.ChargedAmount == 0m
                    && item.ReversedAmount == 0m)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Provider, verifiedUsage.ProviderKey)
                    .SetProperty(item => item.Model, verifiedUsage.ModelKey)
                    .SetProperty(item => item.ProviderCostUsd, finalCost)
                    .SetProperty(item => item.ProviderCostKnown, true)
                    .SetProperty(item => item.Currency, UsageCurrencies.Usd)
                    .SetProperty(item => item.CostBasis, UsageCostBasis.Actual)
                    .SetProperty(item => item.ActualRecordedAt, now)
                    .SetProperty(item => item.SafeMetadataJson, item => verifiedUsage.SafeMetadataJson ?? item.SafeMetadataJson)
                    .SetProperty(item => item.InputTokens, verifiedUsage.InputTokens)
                    .SetProperty(item => item.CachedInputTokens, verifiedUsage.CachedInputTokens)
                    .SetProperty(item => item.OutputTokens, verifiedUsage.OutputTokens)
                    .SetProperty(item => item.ImageInputTokens, verifiedUsage.ImageInputTokens)
                    .SetProperty(item => item.ImageOutputTokens, verifiedUsage.ImageOutputTokens)
                    .SetProperty(item => item.LatencyMs, verifiedUsage.LatencyMs),
                    cancellationToken);

            if (updated == 1)
            {
                transaction.Provider = verifiedUsage.ProviderKey;
                transaction.Model = verifiedUsage.ModelKey;
                transaction.ProviderCostUsd = finalCost;
                transaction.ProviderCostKnown = true;
                transaction.Currency = UsageCurrencies.Usd;
                transaction.CostBasis = UsageCostBasis.Actual;
                transaction.ActualRecordedAt = now;
                transaction.SafeMetadataJson = verifiedUsage.SafeMetadataJson ?? transaction.SafeMetadataJson;
                transaction.InputTokens = verifiedUsage.InputTokens;
                transaction.CachedInputTokens = verifiedUsage.CachedInputTokens;
                transaction.OutputTokens = verifiedUsage.OutputTokens;
                transaction.ImageInputTokens = verifiedUsage.ImageInputTokens;
                transaction.ImageOutputTokens = verifiedUsage.ImageOutputTokens;
                transaction.LatencyMs = verifiedUsage.LatencyMs;
                db.Entry(transaction).OriginalValues.SetValues(db.Entry(transaction).CurrentValues);
            }

            if (settlementTransaction is not null) await settlementTransaction.CommitAsync(cancellationToken);
        }
        finally
        {
            if (settlementTransaction is not null) await settlementTransaction.DisposeAsync();
        }
    }

    public async Task FailAsync(UsageTransaction transaction, string failureCode, AiUsageMetadata? usage = null, CancellationToken cancellationToken = default)
    {
        if (transaction.Status is UsageTransactionStatus.Completed or UsageTransactionStatus.Refunded or UsageTransactionStatus.Failed or UsageTransactionStatus.Cancelled) return;
        if (transaction.Feature == UsageFeature.Music)
        {
            var resolution = await ResolveMusicSpendEvidenceAsync(transaction, requireReceipt: false, cancellationToken);
            if (!resolution.CanSettle)
            {
                await KeepMusicReservationPendingAsync(transaction, cancellationToken);
                return;
            }
            usage = resolution.VerifiedUsage;
        }
        var now = DateTime.UtcNow;
        transaction.Status = UsageTransactionStatus.Failed;
        var providerCost = usage is null ? null : costCalculator.Calculate(usage);
        transaction.ProviderCostUsd = providerCost ?? 0m;
        transaction.ProviderCostKnown = providerCost.HasValue;
        transaction.ChargedAmount = 0m;
        transaction.ReversedAmount = 0m;
        transaction.IsBillable = false;
        transaction.BillableAt = null;
        transaction.InputTokens = usage?.InputTokens;
        transaction.CachedInputTokens = usage?.CachedInputTokens;
        transaction.OutputTokens = usage?.OutputTokens;
        transaction.ImageInputTokens = usage?.ImageInputTokens;
        transaction.ImageOutputTokens = usage?.ImageOutputTokens;
        transaction.LatencyMs = usage?.LatencyMs;
        transaction.Provider = usage?.ProviderKey ?? transaction.Provider;
        transaction.Model = usage?.ModelKey ?? transaction.Model;
        transaction.Currency = string.IsNullOrWhiteSpace(usage?.Currency) ? transaction.Currency : usage.Currency.Trim().ToUpperInvariant();
        transaction.CostBasis = string.IsNullOrWhiteSpace(usage?.CostBasis)
            ? usage?.ActualCost.HasValue == true ? UsageCostBasis.Actual : providerCost.HasValue ? UsageCostBasis.Estimated : UsageCostBasis.Unknown
            : usage.CostBasis;
        transaction.PricingVersion = string.IsNullOrWhiteSpace(usage?.PricingVersion) ? transaction.PricingVersion : usage.PricingVersion;
        transaction.PricingSnapshotJson = string.IsNullOrWhiteSpace(usage?.PricingSnapshotJson) ? transaction.PricingSnapshotJson : usage.PricingSnapshotJson;
        transaction.SafeMetadataJson = usage?.SafeMetadataJson ?? transaction.SafeMetadataJson;
        transaction.FailureCode = failureCode;
        transaction.ActualRecordedAt = usage is null ? null : now;
        transaction.CompletedAt = null;
        transaction.RefundedAt = null;
        await costControl.MarkAnomalyAsync(transaction, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Usage transaction failed. TransactionId={TransactionId}; Feature={Feature}; FailureCode={FailureCode}; ProviderCostUsd={ProviderCostUsd}", transaction.Id, transaction.Feature, failureCode, transaction.ProviderCostUsd);
    }

    public Task CancelAsync(UsageTransaction transaction, string cancellationCode, CancellationToken cancellationToken = default) =>
        CancelAsync(transaction, cancellationCode, null, cancellationToken);

    public async Task CancelAsync(UsageTransaction transaction, string cancellationCode, AiUsageMetadata? usage, CancellationToken cancellationToken = default)
    {
        if (transaction.Status is UsageTransactionStatus.Completed or UsageTransactionStatus.Refunded or UsageTransactionStatus.Failed or UsageTransactionStatus.Cancelled) return;
        if (transaction.Feature == UsageFeature.Music)
        {
            var resolution = await ResolveMusicSpendEvidenceAsync(transaction, requireReceipt: false, cancellationToken);
            if (!resolution.CanSettle)
            {
                await KeepMusicReservationPendingAsync(transaction, cancellationToken);
                return;
            }
            usage = resolution.VerifiedUsage;
        }
        // The guard above reads this context's copy, which a worker may have loaded at
        // reservation time and held across the whole provider window. While that copy says
        // Pending, the charge leg and the refund leg can both have committed elsewhere, and
        // assigning the cancellation onto the stale copy lets Entity Framework write back
        // exactly the columns that differ from it - Status and FailureCode - restating a
        // committed Refunded row as Cancelled while leaving the durable ChargedAmount,
        // ReversedAmount, RefundedAt and the paid-out Refund adjustment untouched. That is the
        // asymmetry PR #1077 closed for GenerationProviderAttempt with an atomic
        // UPDATE ... WHERE Status = Started: the attempt row got a compare-and-set, the
        // charge/refund leg it fences did not.
        // Cancel is now the same shape: one durable compare-and-set that lands only while the
        // row in the database still carries the status this context read. On PostgreSQL the
        // losing finalizer blocks on the row lock, re-evaluates the predicate against the
        // committed row and matches zero rows; on SQLite it simply matches zero rows.
        // Zero rows is fail-closed: the cancellation is not applied, the durable terminal
        // outcome is adopted instead, so a Cancelled row can never disagree with its ledger.
        var expectedStatus = transaction.Status;
        var now = DateTime.UtcNow;
        var providerCost = usage is null ? null : costCalculator.Calculate(usage);
        var currency = string.IsNullOrWhiteSpace(usage?.Currency) ? transaction.Currency : usage.Currency.Trim().ToUpperInvariant();
        var costBasis = usage is null ? null : string.IsNullOrWhiteSpace(usage.CostBasis)
            ? usage.ActualCost.HasValue ? UsageCostBasis.Actual : providerCost.HasValue ? UsageCostBasis.Estimated : UsageCostBasis.Unknown
            : usage.CostBasis;
        var provider = usage?.ProviderKey ?? transaction.Provider;
        var model = usage?.ModelKey ?? transaction.Model;
        DateTime? actualRecordedAt = usage is null ? null : now;
        var safeMetadataJson = usage?.SafeMetadataJson;
        var inputTokens = usage?.InputTokens;
        var cachedInputTokens = usage?.CachedInputTokens;
        var outputTokens = usage?.OutputTokens;
        var imageInputTokens = usage?.ImageInputTokens;
        var imageOutputTokens = usage?.ImageOutputTokens;
        var latencyMs = usage?.LatencyMs;
        if (db.Entry(transaction).State == EntityState.Added)
        {
            // A reservation this context has not saved yet has no durable row to race, so there
            // is nothing to guard: stage the cancellation on the pending insert as before.
            ApplyCancellation(transaction, cancellationCode, usage, providerCost, currency, costBasis, provider, model, now);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Usage transaction cancelled before its reservation was saved. TransactionId={TransactionId}; Feature={Feature}; FailureCode={FailureCode}", transaction.Id, transaction.Feature, cancellationCode);
            return;
        }

        var settled = await db.UsageTransactions
            .Where(item => item.Id == transaction.Id && item.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, UsageTransactionStatus.Cancelled)
                .SetProperty(item => item.ProviderCostUsd, providerCost ?? 0m)
                .SetProperty(item => item.ProviderCostKnown, providerCost.HasValue)
                .SetProperty(item => item.ChargedAmount, 0m)
                .SetProperty(item => item.ReversedAmount, 0m)
                .SetProperty(item => item.IsBillable, false)
                .SetProperty(item => item.BillableAt, (DateTime?)null)
                .SetProperty(item => item.ActualRecordedAt, actualRecordedAt)
                .SetProperty(item => item.CompletedAt, (DateTime?)null)
                .SetProperty(item => item.Provider, provider)
                .SetProperty(item => item.Model, model)
                .SetProperty(item => item.Currency, currency)
                .SetProperty(item => item.CostBasis, costBasis)
                .SetProperty(item => item.SafeMetadataJson, item => safeMetadataJson ?? item.SafeMetadataJson)
                .SetProperty(item => item.InputTokens, inputTokens)
                .SetProperty(item => item.CachedInputTokens, cachedInputTokens)
                .SetProperty(item => item.OutputTokens, outputTokens)
                .SetProperty(item => item.ImageInputTokens, imageInputTokens)
                .SetProperty(item => item.ImageOutputTokens, imageOutputTokens)
                .SetProperty(item => item.LatencyMs, latencyMs)
                .SetProperty(item => item.FailureCode, cancellationCode),
                cancellationToken);
        if (settled == 1)
        {
            ApplyCancellation(transaction, cancellationCode, usage, providerCost, currency, costBasis, provider, model, now);
            AcceptDurableCancellation(transaction);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Usage transaction cancelled. TransactionId={TransactionId}; Feature={Feature}; FailureCode={FailureCode}", transaction.Id, transaction.Feature, cancellationCode);
            return;
        }

        // Zero rows: this copy is behind the durable row, or the row is gone. Neither case may
        // write a cancellation, so the committed outcome is adopted onto the caller's object.
        var committed = await db.UsageTransactions
            .AsNoTracking()
            .Where(item => item.Id == transaction.Id)
            .Select(item => new
            {
                item.Status,
                item.ProviderCostUsd,
                item.ProviderCostKnown,
                item.ChargedAmount,
                item.ReversedAmount,
                item.IsBillable,
                item.BillableAt,
                item.ActualRecordedAt,
                item.CompletedAt,
                item.RefundedAt,
                item.Provider,
                item.Model,
                item.Currency,
                item.CostBasis,
                item.SafeMetadataJson,
                item.InputTokens,
                item.CachedInputTokens,
                item.OutputTokens,
                item.ImageInputTokens,
                item.ImageOutputTokens,
                item.LatencyMs,
                item.FailureCode,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (committed is null)
        {
            logger.LogWarning("Usage transaction cancellation matched no durable row. TransactionId={TransactionId}; Feature={Feature}; ObservedStatus={ObservedStatus}; CancellationCode={CancellationCode}", transaction.Id, transaction.Feature, expectedStatus, cancellationCode);
            return;
        }

        logger.LogWarning("Usage transaction cancellation lost the terminal-status race; adopting the committed outcome. TransactionId={TransactionId}; Feature={Feature}; CommittedStatus={CommittedStatus}; SupersededCancellationCode={CancellationCode}; CommittedChargedAmount={ChargedAmount}; CommittedReversedAmount={ReversedAmount}", transaction.Id, transaction.Feature, committed.Status, cancellationCode, committed.ChargedAmount, committed.ReversedAmount);
        transaction.Status = committed.Status;
        transaction.ProviderCostUsd = committed.ProviderCostUsd;
        transaction.ProviderCostKnown = committed.ProviderCostKnown;
        transaction.ChargedAmount = committed.ChargedAmount;
        transaction.ReversedAmount = committed.ReversedAmount;
        transaction.IsBillable = committed.IsBillable;
        transaction.BillableAt = committed.BillableAt;
        transaction.ActualRecordedAt = committed.ActualRecordedAt;
        transaction.CompletedAt = committed.CompletedAt;
        transaction.RefundedAt = committed.RefundedAt;
        transaction.Provider = committed.Provider;
        transaction.Model = committed.Model;
        transaction.Currency = committed.Currency;
        transaction.CostBasis = committed.CostBasis;
        transaction.SafeMetadataJson = committed.SafeMetadataJson;
        transaction.InputTokens = committed.InputTokens;
        transaction.CachedInputTokens = committed.CachedInputTokens;
        transaction.OutputTokens = committed.OutputTokens;
        transaction.ImageInputTokens = committed.ImageInputTokens;
        transaction.ImageOutputTokens = committed.ImageOutputTokens;
        transaction.LatencyMs = committed.LatencyMs;
        transaction.FailureCode = committed.FailureCode;
        AcceptDurableCancellation(transaction);
    }

    private async Task<(bool CanSettle, AiUsageMetadata? VerifiedUsage)> ResolveMusicSpendEvidenceAsync(
        UsageTransaction transaction,
        bool requireReceipt,
        CancellationToken cancellationToken)
    {
        if (transaction.GenerationJobId is not Guid jobId)
            return (false, null);

        var attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJobId == jobId)
            .OrderBy(attempt => attempt.AttemptNumber)
            .ToListAsync(cancellationToken);
        if (attempts.Count == 0
            || attempts.Any(attempt => !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt)
                && !ProviderSpendReceiptValidation.IsPersistedAndValid(attempt)))
            return (false, null);

        var receiptAttempts = attempts
            .Where(attempt => attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                && ProviderSpendReceiptValidation.IsPersistedAndValid(attempt))
            .ToArray();
        if (receiptAttempts.Length == 0)
            return !requireReceipt && attempts.All(ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof)
                ? (true, null)
                : (false, null);

        var representative = receiptAttempts[^1];
        var receipt = new VerifiedProviderSpendReceipt(
            representative.GenerationJobId,
            representative.Id,
            representative.JobConcurrencyToken,
            representative.Provider,
            representative.ProviderAccountKey!,
            representative.ProviderExecutionId,
            representative.ProviderSpendReceiptId!,
            representative.ProviderSpendReceiptCurrency!,
            Enum.Parse<ProviderSpendReceiptKind>(representative.ProviderSpendReceiptKind!, ignoreCase: false),
            representative.ActualProviderCostUsd!.Value,
            representative.ProviderSpendReceiptDigest!,
            Enum.Parse<ProviderSpendReceiptSource>(representative.ProviderSpendReceiptSource!, ignoreCase: false));
        var aggregateCost = receiptAttempts.Sum(attempt => attempt.ActualProviderCostUsd.GetValueOrDefault());
        return (true, ProviderSpendReceiptValidation.WithVerifiedCost(null, representative, receipt, aggregateCost));
    }

    private async Task KeepMusicReservationPendingAsync(UsageTransaction transaction, CancellationToken cancellationToken)
    {
        transaction.FailureCode = GenerationJobErrorCodes.ProviderSpendReceiptRequired;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static void ApplyCancellation(
        UsageTransaction transaction,
        string cancellationCode,
        AiUsageMetadata? usage = null,
        decimal? providerCost = null,
        string? currency = null,
        string? costBasis = null,
        string? provider = null,
        string? model = null,
        DateTime? now = null)
    {
        transaction.Status = UsageTransactionStatus.Cancelled;
        transaction.ProviderCostUsd = providerCost ?? 0m;
        transaction.ProviderCostKnown = providerCost.HasValue;
        transaction.ChargedAmount = 0m;
        transaction.ReversedAmount = 0m;
        transaction.IsBillable = false;
        transaction.BillableAt = null;
        transaction.ActualRecordedAt = usage is null ? null : now;
        transaction.CompletedAt = null;
        transaction.Provider = provider ?? transaction.Provider;
        transaction.Model = model ?? transaction.Model;
        transaction.Currency = currency ?? transaction.Currency;
        transaction.CostBasis = costBasis;
        transaction.SafeMetadataJson = usage?.SafeMetadataJson ?? transaction.SafeMetadataJson;
        transaction.InputTokens = usage?.InputTokens;
        transaction.CachedInputTokens = usage?.CachedInputTokens;
        transaction.OutputTokens = usage?.OutputTokens;
        transaction.ImageInputTokens = usage?.ImageInputTokens;
        transaction.ImageOutputTokens = usage?.ImageOutputTokens;
        transaction.LatencyMs = usage?.LatencyMs;
        transaction.FailureCode = cancellationCode;
    }

    /// <summary>
    /// Keeps the cancellation to exactly one durable write. The compare-and-set above already
    /// persisted the row, and the local copy was just brought in line with it, so the tracking
    /// snapshot is advanced over the same values: a later SaveChangesAsync of this context must
    /// not re-send them, because another finalizer may have moved the row again since the
    /// compare-and-set landed. Marking the individual properties unmodified is not enough here -
    /// that reverts the current value to the old snapshot - so the whole snapshot is advanced.
    /// </summary>
    private void AcceptDurableCancellation(UsageTransaction transaction)
    {
        var entry = db.Entry(transaction);
        if (entry.State is not (EntityState.Modified or EntityState.Unchanged)) return;
        entry.OriginalValues.SetValues(entry.CurrentValues);
    }

    public Task<UsageAdjustmentResult?> RefundAsync(UsageTransaction transaction, CancellationToken cancellationToken = default) =>
        AddAdjustmentAsync(transaction, UsageTransactionAdjustmentType.Refund, $"usage:{transaction.Id:N}:refund", "Usage transaction refund", cancellationToken);

    public Task<UsageAdjustmentResult?> ReverseAsync(UsageTransaction transaction, string idempotencyKey, string reason, CancellationToken cancellationToken = default) =>
        AddAdjustmentAsync(transaction, UsageTransactionAdjustmentType.Reversal, idempotencyKey, reason, cancellationToken);

    private async Task<UsageAdjustmentResult?> AddAdjustmentAsync(
        UsageTransaction transaction,
        UsageTransactionAdjustmentType type,
        string idempotencyKey,
        string reason,
        CancellationToken cancellationToken)
    {
        var normalizedKey = string.IsNullOrWhiteSpace(idempotencyKey) ? throw new ArgumentException("An adjustment idempotency key is required.", nameof(idempotencyKey)) : idempotencyKey.Trim();
        if (normalizedKey.Length > 180) throw new ArgumentException("The adjustment idempotency key is too long.", nameof(idempotencyKey));
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "Usage transaction adjustment" : reason.Trim();
        if (normalizedReason.Length > 500) throw new ArgumentException("The adjustment reason is too long.", nameof(reason));
        var existing = await db.UsageTransactionAdjustments.SingleOrDefaultAsync(item => item.WorkspaceId == transaction.WorkspaceId && item.IdempotencyKey == normalizedKey, cancellationToken);
        if (existing is not null)
        {
            if (existing.UsageTransactionId != transaction.Id) throw new InvalidOperationException("The adjustment idempotency key belongs to a different usage transaction.");
            return new UsageAdjustmentResult(existing, false);
        }
        if (transaction.Status != UsageTransactionStatus.Completed || !transaction.IsBillable) return null;
        var remaining = Math.Round(transaction.ChargedAmount - transaction.ReversedAmount, 8, MidpointRounding.AwayFromZero);
        if (remaining <= 0m) return null;
        var now = DateTime.UtcNow;
        var adjustment = new UsageTransactionAdjustment
        {
            Id = Guid.NewGuid(),
            WorkspaceId = transaction.WorkspaceId,
            UsageTransactionId = transaction.Id,
            Type = type,
            AmountUsd = remaining,
            Currency = transaction.Currency,
            IdempotencyKey = normalizedKey,
            Reason = normalizedReason,
            CreatedAt = now,
        };
        transaction.ReversedAmount += remaining;
        transaction.Status = UsageTransactionStatus.Refunded;
        transaction.IsBillable = false;
        transaction.RefundedAt = now;
        db.UsageTransactionAdjustments.Add(adjustment);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Usage transaction adjustment recorded. TransactionId={TransactionId}; Type={Type}; AmountUsd={AmountUsd}", transaction.Id, type, remaining);
            return new UsageAdjustmentResult(adjustment, true);
        }
        catch (DbUpdateException)
        {
            db.Entry(adjustment).State = EntityState.Detached;
            db.Entry(transaction).State = EntityState.Unchanged;
            var concurrent = await db.UsageTransactionAdjustments.SingleOrDefaultAsync(item => item.WorkspaceId == transaction.WorkspaceId && item.IdempotencyKey == normalizedKey, cancellationToken);
            if (concurrent is not null)
            {
                if (concurrent.UsageTransactionId != transaction.Id) throw new InvalidOperationException("The adjustment idempotency key belongs to a different usage transaction.");
                return new UsageAdjustmentResult(concurrent, false);
            }

            // The transaction-level unique index is the concurrency guard for
            // different retry keys. Replay the winning full adjustment rather
            // than leaking a second audit row or surfacing a transient conflict.
            concurrent = await db.UsageTransactionAdjustments.SingleOrDefaultAsync(item => item.WorkspaceId == transaction.WorkspaceId && item.UsageTransactionId == transaction.Id, cancellationToken);
            if (concurrent is null) throw;
            return new UsageAdjustmentResult(concurrent, false);
        }
    }
}

public static class UsageFailureCodes
{
    public static string FromException(Exception exception) => exception switch
    {
        AiProviderTimeoutException => "PROVIDER_TIMEOUT",
        AiProviderUnavailableException => "PROVIDER_UNAVAILABLE",
        AiProviderException => "PROVIDER_FAILED",
        MockAiProviderException => "MOCK_PROVIDER_FAILED",
        AiGenerationException => "GENERATION_INCOMPLETE",
        OperationCanceledException => "GENERATION_CANCELLED",
        _ => "AI_GENERATION_FAILED",
    };
}
