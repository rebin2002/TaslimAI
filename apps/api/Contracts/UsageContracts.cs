using System.Globalization;

namespace Taslim.Api.Contracts;

public sealed record UsageSummaryDto(
    int TotalRequests,
    int CompletedRequests,
    int FailedRequests,
    int CancelledRequests,
    int RefundedRequests,
    long InputTokens,
    long CachedInputTokens,
    long OutputTokens,
    decimal CustomerChargedAmount,
    decimal ReversalCreditAmount,
    string ChargedUnit)
{
    public string CustomerChargedAmountExact => CustomerChargedAmount.ToString("F8", CultureInfo.InvariantCulture);
    public string ReversalCreditAmountExact => ReversalCreditAmount.ToString("F8", CultureInfo.InvariantCulture);
}

public sealed record UsageTransactionDto(
    Guid Id,
    string Feature,
    string Status,
    int? InputTokens,
    int? CachedInputTokens,
    int? OutputTokens,
    decimal ChargedAmount,
    decimal ReversalCreditAmount,
    string ChargedUnit,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    string? FailureCode)
{
    public string ChargedAmountExact => ChargedAmount.ToString("F8", CultureInfo.InvariantCulture);
    public string ReversalCreditAmountExact => ReversalCreditAmount.ToString("F8", CultureInfo.InvariantCulture);
}

public sealed record UsageHistoryDto(
    IReadOnlyList<UsageTransactionDto> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages);
