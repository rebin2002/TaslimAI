namespace Taslim.Api.Contracts;

public sealed record MusicOwnerAccountingAuditResponse(
    MusicOwnerAccountingAuditSummaryDto Summary,
    MusicOwnerAccountingAuditPageDto<MusicOwnerProviderAttemptAuditDto> Attempts,
    MusicOwnerAccountingAuditPageDto<MusicOwnerProviderAttemptAuditDto> UnresolvedReservations,
    MusicOwnerAccountingAuditPageDto<MusicOwnerUsageLedgerAuditDto> UsageLedger);

public sealed record MusicOwnerAccountingAuditSummaryDto(
    string Currency,
    decimal MinimumMarginPercent,
    bool MusicGenerationEnabled,
    bool CustomerChargingEnabled,
    bool ProviderCredentialsConfigured,
    bool MarginEvidenceSourceConfigured,
    int ProviderAttemptCount,
    int RecordedKnownProviderCostAttemptCount,
    decimal RecordedKnownProviderCostUsd,
    int UnresolvedReservationCount,
    decimal UnresolvedReservationEstimateUsd,
    int UnresolvedReservationWithoutUsdEstimateCount,
    int NonUsdProviderAttemptCount,
    decimal RecordedAndEstimatedProviderExposureUsd,
    bool CumulativeMaximumProviderCostProven,
    decimal? CumulativeMaximumProviderCostUsd,
    bool VerifiedProviderInvoiceEvidenceAvailable,
    decimal? VerifiedProviderInvoiceCostUsd,
    int AttributableUsageTransactionCount,
    decimal GrossAttributableCustomerChargesUsd,
    decimal ReversedAttributableCustomerChargesUsd,
    decimal NetAttributableCustomerChargesUsd,
    int NonUsdAttributableUsageTransactionCount,
    int UnattributedMusicLedgerTransactionCount,
    bool MerchantNetRevenueAfterFeesProven,
    decimal? MerchantNetRevenueAfterFeesUsd);

public sealed record MusicOwnerProviderAttemptAuditDto(
    Guid AttemptId,
    Guid GenerationJobId,
    int AttemptNumber,
    string Provider,
    string? Model,
    string Status,
    string JobStatus,
    string? ProviderExecutionId,
    DateTime StartedAt,
    DateTime? CompletedAt,
    string Currency,
    decimal? EstimatedProviderCost,
    bool EstimatedProviderCostKnown,
    decimal? RecordedActualProviderCost,
    bool RecordedActualProviderCostKnown,
    bool IsUnresolvedReservation,
    decimal? UnresolvedReservationEstimateUsd,
    bool HasUnknownUsdExposure,
    string CostEvidenceStatus,
    string? EvidenceReference,
    bool ProviderInvoiceEvidenceVerified);

public sealed record MusicOwnerUsageLedgerAuditDto(
    Guid TransactionId,
    Guid GenerationJobId,
    string Status,
    DateTime CreatedAt,
    string Currency,
    bool IsBillable,
    decimal GrossCustomerCharge,
    decimal ReversedCustomerAmount,
    decimal NetCustomerCharge,
    decimal ProviderCostUsd,
    bool ProviderCostKnown,
    string? CostBasis);

public sealed record MusicOwnerAccountingAuditPageDto<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages);
