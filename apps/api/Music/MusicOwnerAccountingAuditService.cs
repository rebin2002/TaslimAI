using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Music;

public interface IMusicOwnerAccountingAuditService
{
    Task<MusicOwnerAccountingAuditResponse> GetAsync(int page, int pageSize, CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only owner accounting view. It reports application-recorded attempt facts and internal
/// usage-ledger amounts, but deliberately does not turn estimates, opaque references, or ledger
/// charges into verified provider invoices or merchant net revenue.
/// </summary>
public sealed class MusicOwnerAccountingAuditService(
    TaslimDbContext db,
    IMusicOwnerMarginService marginService,
    IMusicOwnerMarginEvidenceSource evidenceSource,
    IOptions<MusicGenerationOptions> musicOptions,
    IOptions<BillingOptions> billingOptions) : IMusicOwnerAccountingAuditService
{
    public async Task<MusicOwnerAccountingAuditResponse> GetAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = (int)Math.Min(int.MaxValue, ((long)page - 1L) * pageSize);

        var attemptsQuery = db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJob.JobType == GenerationJobTypes.MusicGenerate);
        var providerAttemptCount = await attemptsQuery.CountAsync(cancellationToken);
        // A manually entered or adapter-reported amount is not a receipt and cannot release
        // the reservation. Validate the small set of rows marked verified before using their IDs
        // in aggregate queries; receipt flags are written only by the authenticated verifier.
        var candidateReceipts = await attemptsQuery
            .Where(attempt => attempt.ProviderSpendReceiptVerified)
            .ToListAsync(cancellationToken);
        var verifiedReceiptIds = candidateReceipts
            .Where(attempt => attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                && ProviderSpendReceiptValidation.IsPersistedAndValid(attempt))
            .Select(attempt => attempt.Id)
            .ToArray();
        var knownCostAttempts = attemptsQuery.Where(attempt => verifiedReceiptIds.Contains(attempt.Id)
            && attempt.ActualProviderCostKnown
            && attempt.ActualProviderCostUsd.HasValue
            && attempt.ActualProviderCostUsd.Value >= 0m
            && attempt.Currency == UsageCurrencies.Usd);
        var recordedKnownProviderCostAttemptCount = await knownCostAttempts.CountAsync(cancellationToken);
        var recordedKnownProviderCostUsd = await SumDecimalAsync(
            knownCostAttempts.Select(attempt => attempt.ActualProviderCostUsd!.Value), db, cancellationToken);

        var unresolvedQuery = attemptsQuery.Where(attempt =>
            attempt.Status != GenerationProviderAttemptStatus.NotDispatched
            && !verifiedReceiptIds.Contains(attempt.Id));
        var unresolvedReservationCount = await unresolvedQuery.CountAsync(cancellationToken);
        var estimatedReservations = unresolvedQuery.Where(attempt =>
            attempt.EstimatedProviderCostKnown
            && attempt.EstimatedProviderCostUsd.HasValue
            && attempt.EstimatedProviderCostUsd.Value >= 0m
            && attempt.Currency == UsageCurrencies.Usd);
        var unresolvedReservationEstimateUsd = await SumDecimalAsync(
            estimatedReservations.Select(attempt => attempt.EstimatedProviderCostUsd!.Value), db, cancellationToken);
        var unresolvedReservationWithoutUsdEstimateCount = await unresolvedQuery
            .CountAsync(attempt => attempt.Currency != UsageCurrencies.Usd
                || !attempt.EstimatedProviderCostKnown
                || !attempt.EstimatedProviderCostUsd.HasValue
                || attempt.EstimatedProviderCostUsd.Value < 0m, cancellationToken);
        var nonUsdProviderAttemptCount = await attemptsQuery
            .CountAsync(attempt => attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                && attempt.Currency != UsageCurrencies.Usd, cancellationToken);

        var ledgerQuery = db.UsageTransactions.AsNoTracking()
            .Where(transaction => transaction.Feature == UsageFeature.Music
                && transaction.GenerationJobId.HasValue
                && transaction.GenerationJob != null
                && transaction.GenerationJob.JobType == GenerationJobTypes.MusicGenerate);
        var attributableUsageTransactionCount = await ledgerQuery.CountAsync(cancellationToken);
        var usdLedgerQuery = ledgerQuery.Where(transaction => transaction.Currency == UsageCurrencies.Usd);
        var grossAttributableCustomerChargesUsd = await SumDecimalAsync(
            usdLedgerQuery.Select(transaction => transaction.ChargedAmount), db, cancellationToken);
        var reversedAttributableCustomerChargesUsd = await SumDecimalAsync(
            usdLedgerQuery.Select(transaction => transaction.ReversedAmount), db, cancellationToken);
        var nonUsdAttributableUsageTransactionCount = await ledgerQuery
            .CountAsync(transaction => transaction.Currency != UsageCurrencies.Usd, cancellationToken);
        var unattributedMusicLedgerTransactionCount = await db.UsageTransactions.AsNoTracking()
            .Where(transaction => transaction.Feature == UsageFeature.Music
                && (!transaction.GenerationJobId.HasValue
                    || transaction.GenerationJob == null
                    || transaction.GenerationJob.JobType != GenerationJobTypes.MusicGenerate))
            .CountAsync(cancellationToken);

        var attemptItems = await attemptsQuery
            .OrderByDescending(attempt => attempt.StartedAt)
            .ThenByDescending(attempt => attempt.Id)
            .Skip(offset)
            .Take(pageSize)
            .Select(attempt => new AttemptRow(
                attempt.Id,
                attempt.GenerationJobId,
                attempt.AttemptNumber,
                attempt.Provider,
                attempt.Model,
                attempt.Status,
                attempt.GenerationJob.Status,
                attempt.ProviderExecutionId,
                attempt.StartedAt,
                attempt.CompletedAt,
                attempt.Currency,
                attempt.EstimatedProviderCostUsd,
                attempt.EstimatedProviderCostKnown,
                attempt.ActualProviderCostUsd,
                attempt.ActualProviderCostKnown,
                attempt.ProviderSpendReceiptVerified,
                attempt.ProviderSpendReceiptKind,
                attempt.SafeMetadataJson))
            .ToListAsync(cancellationToken);
        var attemptsPage = ToPage<MusicOwnerProviderAttemptAuditDto>(
            attemptItems.Select(attempt => ToAttemptDto(attempt, verifiedReceiptIds.Contains(attempt.Id))).ToArray(),
            page,
            pageSize,
            providerAttemptCount);

        var unresolvedItems = await unresolvedQuery
            .OrderByDescending(attempt => attempt.StartedAt)
            .ThenByDescending(attempt => attempt.Id)
            .Skip(offset)
            .Take(pageSize)
            .Select(attempt => new AttemptRow(
                attempt.Id,
                attempt.GenerationJobId,
                attempt.AttemptNumber,
                attempt.Provider,
                attempt.Model,
                attempt.Status,
                attempt.GenerationJob.Status,
                attempt.ProviderExecutionId,
                attempt.StartedAt,
                attempt.CompletedAt,
                attempt.Currency,
                attempt.EstimatedProviderCostUsd,
                attempt.EstimatedProviderCostKnown,
                attempt.ActualProviderCostUsd,
                attempt.ActualProviderCostKnown,
                attempt.ProviderSpendReceiptVerified,
                attempt.ProviderSpendReceiptKind,
                attempt.SafeMetadataJson))
            .ToListAsync(cancellationToken);
        var unresolvedPage = ToPage<MusicOwnerProviderAttemptAuditDto>(
            unresolvedItems.Select(attempt => ToAttemptDto(attempt, authenticatedReceipt: false)).ToArray(),
            page,
            pageSize,
            unresolvedReservationCount);

        var ledgerItems = await ledgerQuery
            .OrderByDescending(transaction => transaction.CreatedAt)
            .ThenByDescending(transaction => transaction.Id)
            .Skip(offset)
            .Take(pageSize)
            .Select(transaction => new MusicOwnerUsageLedgerAuditDto(
                transaction.Id,
                transaction.GenerationJobId!.Value,
                transaction.Status.ToString(),
                transaction.CreatedAt,
                transaction.Currency,
                transaction.IsBillable,
                transaction.ChargedAmount,
                transaction.ReversedAmount,
                transaction.ChargedAmount - transaction.ReversedAmount,
                transaction.ProviderCostUsd,
                transaction.ProviderCostKnown,
                transaction.CostBasis))
            .ToListAsync(cancellationToken);
        var ledgerPage = ToPage<MusicOwnerUsageLedgerAuditDto>(ledgerItems, page, pageSize, attributableUsageTransactionCount);

        var minimumMarginPercent = await marginService.GetMinimumMarginPercentAsync(cancellationToken);
        var options = musicOptions.Value;
        var summary = new MusicOwnerAccountingAuditSummaryDto(
            UsageCurrencies.Usd,
            minimumMarginPercent,
            options.Enabled,
            billingOptions.Value.CustomerChargingEnabled,
            HasConfiguredCredentials(options),
            evidenceSource is not UnavailableMusicOwnerMarginEvidenceSource,
            providerAttemptCount,
            recordedKnownProviderCostAttemptCount,
            recordedKnownProviderCostUsd,
            unresolvedReservationCount,
            unresolvedReservationEstimateUsd,
            unresolvedReservationWithoutUsdEstimateCount,
            nonUsdProviderAttemptCount,
            recordedKnownProviderCostUsd + unresolvedReservationEstimateUsd,
            CumulativeMaximumProviderCostProven: false,
            CumulativeMaximumProviderCostUsd: null,
            VerifiedProviderInvoiceEvidenceAvailable: false,
            VerifiedProviderInvoiceCostUsd: null,
            attributableUsageTransactionCount,
            grossAttributableCustomerChargesUsd,
            reversedAttributableCustomerChargesUsd,
            grossAttributableCustomerChargesUsd - reversedAttributableCustomerChargesUsd,
            nonUsdAttributableUsageTransactionCount,
            unattributedMusicLedgerTransactionCount,
            MerchantNetRevenueAfterFeesProven: false,
            MerchantNetRevenueAfterFeesUsd: null);

        return new MusicOwnerAccountingAuditResponse(summary, attemptsPage, unresolvedPage, ledgerPage);
    }

    private static bool HasConfiguredCredentials(MusicGenerationOptions options) =>
        options.ProviderKey.Trim().ToLowerInvariant() switch
        {
            "mubert" => !string.IsNullOrWhiteSpace(options.MubertCustomerId)
                && !string.IsNullOrWhiteSpace(options.MubertAccessToken),
            "stable-audio" => !string.IsNullOrWhiteSpace(options.StableAudioApiKey),
            _ => false,
        };

    private static MusicOwnerProviderAttemptAuditDto ToAttemptDto(AttemptRow attempt, bool authenticatedReceipt)
    {
        var notDispatched = attempt.Status == GenerationProviderAttemptStatus.NotDispatched;
        var unresolved = !notDispatched && !authenticatedReceipt;
        var reservationUsd = unresolved
            && attempt.EstimatedProviderCostKnown
            && attempt.EstimatedProviderCostUsd is >= 0m
            && attempt.Currency == UsageCurrencies.Usd
                ? attempt.EstimatedProviderCostUsd
                : null;
        var hasUnknownUsdExposure = unresolved && !reservationUsd.HasValue;
        var evidenceReference = ReadManualEvidenceReference(attempt.SafeMetadataJson, attempt.Id);
        string evidenceStatus;
        if (notDispatched)
            evidenceStatus = "not_dispatched";
        else if (authenticatedReceipt)
            evidenceStatus = string.Equals(attempt.ProviderSpendReceiptKind, nameof(ProviderSpendReceiptKind.ExplicitNoSpend), StringComparison.Ordinal)
                ? "verified_no_spend"
                : "authenticated_final_cost";
        else if (HasProviderDeclaredNoCharge(attempt.SafeMetadataJson))
            evidenceStatus = "provider_declared_no_charge_unverified";
        else if (attempt.ActualProviderCostKnown && attempt.ActualProviderCostUsd.HasValue)
            evidenceStatus = evidenceReference is null ? "recorded_unverified" : "manual_entry_unverified";
        else if (attempt.EstimatedProviderCostKnown && attempt.EstimatedProviderCostUsd.HasValue)
            evidenceStatus = "estimate_only";
        else
            evidenceStatus = "unknown";

        return new MusicOwnerProviderAttemptAuditDto(
            attempt.Id,
            attempt.GenerationJobId,
            attempt.AttemptNumber,
            attempt.Provider,
            attempt.Model,
            attempt.Status.ToString(),
            attempt.JobStatus.ToString(),
            attempt.ProviderExecutionId,
            attempt.StartedAt,
            attempt.CompletedAt,
            attempt.Currency,
            attempt.EstimatedProviderCostUsd,
            attempt.EstimatedProviderCostKnown,
            attempt.ActualProviderCostUsd,
            attempt.ActualProviderCostKnown,
            unresolved,
            reservationUsd,
            hasUnknownUsdExposure,
            evidenceStatus,
            evidenceReference,
            ProviderInvoiceEvidenceVerified: false);
    }

    private static string? ReadManualEvidenceReference(string? json, Guid attemptId)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("manualProviderCostSettlements", out var settlements)
                || !settlements.TryGetProperty(attemptId.ToString("D"), out var settlement)
                || !settlement.TryGetProperty("evidenceReference", out var reference)
                || reference.ValueKind != JsonValueKind.String)
                return null;
            var value = reference.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasProviderDeclaredNoCharge(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("musicSubmissionSafety", out var safety)
                && safety.ValueKind == JsonValueKind.Object
                && safety.TryGetProperty("state", out var state)
                && state.ValueKind == JsonValueKind.String
                && string.Equals(state.GetString(), "provider_declared_no_charge", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static MusicOwnerAccountingAuditPageDto<T> ToPage<T>(IReadOnlyList<T> items, int page, int pageSize, int totalCount) =>
        new(items, page, pageSize, totalCount, totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)pageSize));

    private static async Task<decimal> SumDecimalAsync(
        IQueryable<decimal> amounts,
        TaslimDbContext db,
        CancellationToken cancellationToken)
    {
        // SQLite lacks EF decimal SUM support. Materializing the already-filtered numeric column
        // vector keeps relational integration tests faithful; production PostgreSQL aggregates on
        // the server using numeric precision.
        if (string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
            return (await amounts.ToListAsync(cancellationToken)).Sum();
        return await amounts.SumAsync(cancellationToken);
    }

    private sealed record AttemptRow(
        Guid Id,
        Guid GenerationJobId,
        int AttemptNumber,
        string Provider,
        string? Model,
        GenerationProviderAttemptStatus Status,
        GenerationJobStatus JobStatus,
        string? ProviderExecutionId,
        DateTime StartedAt,
        DateTime? CompletedAt,
        string Currency,
        decimal? EstimatedProviderCostUsd,
        bool EstimatedProviderCostKnown,
        decimal? ActualProviderCostUsd,
        bool ActualProviderCostKnown,
        bool ProviderSpendReceiptVerified,
        string? ProviderSpendReceiptKind,
        string? SafeMetadataJson);
}
