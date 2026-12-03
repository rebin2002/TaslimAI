using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Usage;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize(Policy = AdminPolicies.Usage)]
[Route("api/admin/usage")]
public sealed class AdminUsageController(IAdminUsageService usage) : ControllerBase
{
    private static readonly JsonSerializerOptions ExactAmountJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, string> ExactAmountFieldNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["totalProviderCostUsd"] = "totalProviderCostUsdExact",
        ["totalCustomerChargesUsd"] = "totalCustomerChargesUsdExact",
        ["pendingEstimatedProviderCostUsd"] = "pendingEstimatedProviderCostUsdExact",
        ["providerCostUsd"] = "providerCostUsdExact",
        ["estimatedProviderCostUsd"] = "estimatedProviderCostUsdExact",
        ["customerChargesUsd"] = "customerChargesUsdExact",
        ["excessReversedAmountUsd"] = "excessReversedAmountUsdExact",
        ["chargedAmount"] = "chargedAmountExact",
        ["grossChargedAmount"] = "grossChargedAmountExact",
        ["reversedAmount"] = "reversedAmountExact",
        ["excessReversedAmount"] = "excessReversedAmountExact",
    };

    [HttpGet("report")]
    public async Task<ActionResult<AdminUsageReportDto>> Report([FromQuery] AdminUsageQuery query, CancellationToken cancellationToken)
    {
        var report = await usage.GetReportAsync(query.ToFilter(), cancellationToken);
        return Ok(WithExactAmountStrings(report));
    }

    [HttpGet("summary")]
    public async Task<ActionResult<AdminUsageSummaryDto>> Summary([FromQuery] AdminUsageQuery query, CancellationToken cancellationToken)
    {
        var report = await usage.GetReportAsync(query.ToFilter(), cancellationToken);
        return Ok(WithExactAmountStrings(report.Summary));
    }

    [HttpGet("breakdowns")]
    public async Task<ActionResult<AdminUsageBreakdownsDto>> Breakdowns([FromQuery] AdminUsageQuery query, CancellationToken cancellationToken)
    {
        var report = await usage.GetReportAsync(query.ToFilter(), cancellationToken);
        return Ok(WithExactAmountStrings(report.Breakdowns));
    }

    [HttpGet("transactions")]
    public async Task<ActionResult<AdminUsageTransactionListDto>> Transactions([FromQuery] AdminUsageQuery query, CancellationToken cancellationToken)
    {
        var report = await usage.GetReportAsync(query.ToFilter(), cancellationToken);
        return Ok(WithExactAmountStrings(report.Transactions));
    }

    [HttpGet("transactions/{id:guid}")]
    public async Task<ActionResult<AdminUsageTransactionDto>> Transaction(Guid id, CancellationToken cancellationToken)
    {
        var result = await usage.GetTransactionAsync(id, cancellationToken);
        return result is null ? NotFound(new { error = new { code = "USAGE_TRANSACTION_NOT_FOUND", message = "The usage transaction was not found." } }) : Ok(WithExactAmountStrings(result));
    }

    private static JsonNode WithExactAmountStrings<T>(T value)
    {
        var node = JsonSerializer.SerializeToNode(value, ExactAmountJsonOptions)
            ?? throw new InvalidOperationException("The admin usage response could not be serialized.");
        AddExactAmountStrings(node);
        return node;
    }

    private static void AddExactAmountStrings(JsonNode? node)
    {
        if (node is JsonObject jsonObject)
        {
            foreach (var (name, child) in jsonObject.ToArray())
            {
                if (ExactAmountFieldNames.TryGetValue(name, out var exactName))
                {
                    if (child is null)
                    {
                        jsonObject[exactName] = null;
                    }
                    else if (child is JsonValue amountValue && amountValue.TryGetValue<decimal>(out var amount))
                    {
                        jsonObject[exactName] = amount.ToString("F8", CultureInfo.InvariantCulture);
                    }
                }

                AddExactAmountStrings(child);
            }
        }
        else if (node is JsonArray jsonArray)
        {
            foreach (var child in jsonArray)
            {
                AddExactAmountStrings(child);
            }
        }
    }

    [HttpGet("credit-ledger-attribution-review")]
    public async Task<ActionResult<AdminCreditLedgerAttributionReviewReportDto>> CreditLedgerAttributionReview(
        [FromQuery] AdminCreditLedgerAttributionReviewQuery query,
        CancellationToken cancellationToken) =>
        Ok(await usage.GetCreditLedgerAttributionReviewAsync(query.ToFilter(), cancellationToken));
}

public sealed class AdminUsageQuery
{
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public UsageFeature? Feature { get; set; }
    public UsageTransactionStatus? Status { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? UserId { get; set; }
    public Guid? GenerationJobId { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;

    public AdminUsageFilter ToFilter() => new(FromUtc, ToUtc, Feature, Status, WorkspaceId, UserId, GenerationJobId, Page, PageSize);
}

public sealed class AdminCreditLedgerAttributionReviewQuery
{
    public Guid? WorkspaceId { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;

    public AdminCreditLedgerAttributionReviewFilter ToFilter() => new(WorkspaceId, Page, PageSize);
}
