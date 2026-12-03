using System.Linq.Expressions;
using Taslim.Api.Ai;
using Taslim.Api.Domain;

namespace Taslim.Api.Usage;

/// <summary>
/// The kind of final provider evidence returned by a provider-specific authenticated verifier.
/// A zero-valued final cost is not interchangeable with explicit proof that no spend occurred.
/// </summary>
public enum ProviderSpendReceiptKind
{
    FinalCost,
    ExplicitNoSpend,
}

/// <summary>
/// How the provider-specific verifier obtained its authenticated evidence. Adapter usage fields,
/// estimates, local status strings, and provider execution IDs alone are not receipt sources. A direct
/// response must be bound by the verifier to this dispatched attempt; readback requires a concrete,
/// exact provider execution ID already recorded on the attempt.
/// </summary>
public enum ProviderSpendReceiptSource
{
    AuthenticatedProviderResponse,
    AuthenticatedReadback,
}

/// <summary>
/// Authenticated evidence returned by a trusted provider-specific verifier. This is an internal
/// service contract, never an API request/response DTO and never populated from client/operator input.
/// Provider adapters must authenticate the upstream response/readback before returning this value.
/// </summary>
public sealed record VerifiedProviderSpendReceipt(
    Guid GenerationJobId,
    Guid ProviderAttemptId,
    Guid JobConcurrencyToken,
    string ProviderKey,
    string ProviderAccountKey,
    string? ProviderExecutionId,
    string ReceiptId,
    string Currency,
    ProviderSpendReceiptKind Kind,
    decimal FinalCostUsd,
    string EvidenceDigest,
    ProviderSpendReceiptSource Source);

/// <summary>
/// Minimal server-side context for a provider-specific verifier. AdapterUsage is untrusted and is
/// provided only as a hint; a verifier must authenticate the provider's final response or readback.
/// </summary>
public sealed record ProviderSpendReceiptVerificationRequest(
    Guid GenerationJobId,
    Guid JobConcurrencyToken,
    Guid ProviderAttemptId,
    string ProviderKey,
    string? ProviderAccountKey,
    string? ProviderExecutionId,
    string AttemptIdempotencyKey,
    AiUsageMetadata? AdapterUsage);

/// <summary>
/// Supplies a stable opaque identity for the provider account selected at dispatch time. Return null
/// when the configured credential/account cannot be represented safely; such attempts cannot settle
/// from a receipt and remain held. Never return credentials or secret material.
/// </summary>
public interface IProviderAccountScopeResolver
{
    string? ResolveAccountScopeKey(string providerKey, Guid workspaceId);
}

/// <summary>
/// Provider-specific authentication boundary. Implementations may validate an authenticated final
/// response captured by the adapter or perform an authenticated upstream readback using only
/// server-side credentials and the durable attempt correlation. There is deliberately no generic
/// metadata-based implementation.
/// </summary>
public interface IProviderSpendReceiptVerifier
{
    bool CanVerify(string providerKey);

    Task<VerifiedProviderSpendReceipt?> VerifyAsync(
        ProviderSpendReceiptVerificationRequest request,
        CancellationToken cancellationToken = default);
}

public static class ProviderSpendReceiptValidation
{
    private const decimal MaximumStoredUsd = 9_999_999_999.99999999m;

    private static readonly Expression<Func<GenerationProviderAttempt, bool>> DurableCleanNonDispatchPredicate = attempt =>
        attempt.Status == GenerationProviderAttemptStatus.NotDispatched
        && !attempt.ActualProviderCostKnown
        && attempt.ActualProviderCostUsd == null
        && !attempt.ProviderSpendReceiptVerified
        && attempt.ProviderSpendReceiptId == null
        && attempt.ProviderSpendReceiptDigest == null
        && attempt.ProviderSpendReceiptKind == null
        && attempt.ProviderSpendReceiptCurrency == null
        && attempt.ProviderSpendReceiptSource == null
        && attempt.ProviderSpendReceiptVerifiedAt == null
        && attempt.ProviderExecutionId == null;

    private static readonly Func<GenerationProviderAttempt, bool> DurableCleanNonDispatchCheck =
        DurableCleanNonDispatchPredicate.Compile();

    private static readonly Expression<Func<GenerationProviderAttempt, bool>> NotDurableCleanNonDispatchPredicate =
        Expression.Lambda<Func<GenerationProviderAttempt, bool>>(
            Expression.Not(DurableCleanNonDispatchPredicate.Body),
            DurableCleanNonDispatchPredicate.Parameters);

    /// <summary>
    /// Only a durable NotDispatched row with no actual-cost claim, receipt metadata, or
    /// provider execution identifier proves non-submission. Preallocated attempt IDs,
    /// idempotency/finalization keys, selected provider/account, and estimates are allowed.
    /// </summary>
    public static bool HasDurableCleanNonDispatchProof(GenerationProviderAttempt attempt) =>
        DurableCleanNonDispatchCheck(attempt);

    // Used before changing a Started row to NotDispatched: the caller supplies the
    // pre-dispatch event, while these durable fields must independently show no
    // contradictory provider outcome or spend evidence.
    public static bool HasCleanNonDispatchEvidenceFields(GenerationProviderAttempt attempt) =>
        !attempt.ActualProviderCostKnown
        && attempt.ActualProviderCostUsd == null
        && !attempt.ProviderSpendReceiptVerified
        && attempt.ProviderSpendReceiptId == null
        && attempt.ProviderSpendReceiptDigest == null
        && attempt.ProviderSpendReceiptKind == null
        && attempt.ProviderSpendReceiptCurrency == null
        && attempt.ProviderSpendReceiptSource == null
        && attempt.ProviderSpendReceiptVerifiedAt == null
        && attempt.ProviderExecutionId == null;

    public static Expression<Func<GenerationProviderAttempt, bool>> DurableCleanNonDispatchExpression =>
        DurableCleanNonDispatchPredicate;

    public static Expression<Func<GenerationProviderAttempt, bool>> NotDurableCleanNonDispatchExpression =>
        NotDurableCleanNonDispatchPredicate;

    public static bool IsPersistedAndValid(GenerationProviderAttempt attempt) =>
        attempt.ProviderSpendReceiptVerified
        && attempt.ActualProviderCostKnown
        && attempt.ActualProviderCostUsd is >= 0m and <= MaximumStoredUsd
        && !string.IsNullOrWhiteSpace(attempt.ProviderAccountKey)
        && !string.IsNullOrWhiteSpace(attempt.ProviderSpendReceiptId)
        && attempt.ProviderSpendReceiptId.Length <= 240
        && IsSha256Hex(attempt.ProviderSpendReceiptDigest)
        && attempt.ProviderSpendReceiptCurrency == UsageCurrencies.Usd
        && Enum.TryParse<ProviderSpendReceiptKind>(attempt.ProviderSpendReceiptKind, out var kind)
        && Enum.IsDefined(kind)
        && (kind != ProviderSpendReceiptKind.ExplicitNoSpend || attempt.ActualProviderCostUsd == 0m)
        && Enum.TryParse<ProviderSpendReceiptSource>(attempt.ProviderSpendReceiptSource, out var source)
        && Enum.IsDefined(source)
        && (source != ProviderSpendReceiptSource.AuthenticatedReadback || IsConcreteProviderExecutionId(attempt.ProviderExecutionId))
        && attempt.ProviderSpendReceiptVerifiedAt.HasValue;

    public static VerifiedProviderSpendReceipt? TryGetPersistedReceipt(GenerationProviderAttempt attempt)
    {
        if (!IsPersistedAndValid(attempt)
            || !Enum.TryParse<ProviderSpendReceiptKind>(attempt.ProviderSpendReceiptKind, out var kind)
            || !Enum.TryParse<ProviderSpendReceiptSource>(attempt.ProviderSpendReceiptSource, out var source))
            return null;

        var receipt = new VerifiedProviderSpendReceipt(
            attempt.GenerationJobId,
            attempt.Id,
            attempt.JobConcurrencyToken,
            attempt.Provider,
            attempt.ProviderAccountKey!,
            attempt.ProviderExecutionId,
            attempt.ProviderSpendReceiptId!,
            attempt.ProviderSpendReceiptCurrency!,
            kind,
            attempt.ActualProviderCostUsd!.Value,
            attempt.ProviderSpendReceiptDigest!,
            source);
        return PersistedReceiptMatches(attempt, receipt) ? receipt : null;
    }

    public static bool PersistedReceiptMatches(GenerationProviderAttempt attempt, VerifiedProviderSpendReceipt receipt) =>
        IsPersistedAndValid(attempt)
        && Matches(attempt, receipt)
        && string.Equals(attempt.ProviderSpendReceiptId, receipt.ReceiptId, StringComparison.Ordinal)
        && string.Equals(attempt.ProviderSpendReceiptDigest, receipt.EvidenceDigest, StringComparison.OrdinalIgnoreCase)
        && string.Equals(attempt.ProviderSpendReceiptKind, receipt.Kind.ToString(), StringComparison.Ordinal)
        && string.Equals(attempt.ProviderSpendReceiptCurrency, receipt.Currency, StringComparison.Ordinal)
        && string.Equals(attempt.ProviderSpendReceiptSource, receipt.Source.ToString(), StringComparison.Ordinal)
        && attempt.ActualProviderCostUsd == receipt.FinalCostUsd;

    public static bool Matches(GenerationProviderAttempt attempt, VerifiedProviderSpendReceipt receipt)
    {
        if (attempt.Status == GenerationProviderAttemptStatus.NotDispatched
            || attempt.Id == Guid.Empty
            || attempt.GenerationJobId == Guid.Empty
            || attempt.JobConcurrencyToken == Guid.Empty
            || string.IsNullOrWhiteSpace(attempt.ProviderAccountKey)
            || !string.Equals(receipt.ProviderAccountKey, attempt.ProviderAccountKey, StringComparison.Ordinal)
            || receipt.GenerationJobId != attempt.GenerationJobId
            || receipt.ProviderAttemptId != attempt.Id
            || receipt.JobConcurrencyToken != attempt.JobConcurrencyToken
            || !string.Equals(receipt.ProviderKey, attempt.Provider, StringComparison.Ordinal)
            || !IsOptionalProviderExecutionId(attempt.ProviderExecutionId)
            || !IsOptionalProviderExecutionId(receipt.ProviderExecutionId)
            || receipt.Source == ProviderSpendReceiptSource.AuthenticatedReadback
                && (!IsConcreteProviderExecutionId(attempt.ProviderExecutionId)
                    || !IsConcreteProviderExecutionId(receipt.ProviderExecutionId))
            || !string.Equals(receipt.ProviderExecutionId, attempt.ProviderExecutionId, StringComparison.Ordinal)
            || !string.Equals(receipt.Currency, UsageCurrencies.Usd, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(receipt.ReceiptId)
            || receipt.ReceiptId.Length > 240
            || receipt.ReceiptId.Any(char.IsControl)
            || receipt.FinalCostUsd < 0m
            || receipt.FinalCostUsd > MaximumStoredUsd
            || !Enum.IsDefined(receipt.Kind)
            || !Enum.IsDefined(receipt.Source)
            || receipt.Kind == ProviderSpendReceiptKind.ExplicitNoSpend && receipt.FinalCostUsd != 0m
            || !IsSha256Hex(receipt.EvidenceDigest))
            return false;

        return true;
    }

    public static AiUsageMetadata WithVerifiedCost(
        AiUsageMetadata? adapterUsage,
        GenerationProviderAttempt attempt,
        VerifiedProviderSpendReceipt receipt,
        decimal? aggregateFinalCostUsd = null)
    {
        var usage = adapterUsage ?? new AiUsageMetadata(
            attempt.Provider,
            attempt.Model ?? "unknown",
            null,
            null,
            null,
            null,
            null,
            0,
            receipt.Kind == ProviderSpendReceiptKind.ExplicitNoSpend ? "verified_no_spend" : "verified_final_cost",
            false);

        return usage with
        {
            ProviderKey = attempt.Provider,
            ModelKey = attempt.Model ?? usage.ModelKey,
            ActualCost = aggregateFinalCostUsd ?? receipt.FinalCostUsd,
            Currency = UsageCurrencies.Usd,
            CostBasis = UsageCostBasis.Actual,
        };
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsOptionalProviderExecutionId(string? value) =>
        value is null || IsConcreteProviderExecutionId(value);

    private static bool IsConcreteProviderExecutionId(string? value) =>
        value is { Length: > 0 and <= 240 }
        && !string.IsNullOrWhiteSpace(value)
        && !value.Any(char.IsControl);
}
