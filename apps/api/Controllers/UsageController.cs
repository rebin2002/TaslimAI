using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/workspaces/{workspaceId:guid}/usage")]
public sealed class UsageController(
    TaslimDbContext db,
    WorkspaceAccessService access) : ControllerBase
{
    [HttpGet("summary")]
    public async Task<IActionResult> Summary(Guid workspaceId, CancellationToken cancellationToken)
    {
        if (!await access.IsMemberAsync(GetUserId(), workspaceId, cancellationToken)) return Forbid();

        var aggregate = new UsageSummaryAccumulator();
        var rows = db.UsageTransactions.AsNoTracking()
            .Where(transaction => transaction.WorkspaceId == workspaceId)
            .Select(transaction => new
            {
                transaction.Status,
                transaction.InputTokens,
                transaction.CachedInputTokens,
                transaction.OutputTokens,
                transaction.ChargedAmount,
                transaction.ReversedAmount,
            });

        // Stream only the required columns so every provider retains exact ledger-scale decimal precision.
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            aggregate.Add(row.Status, row.InputTokens, row.CachedInputTokens, row.OutputTokens,
                row.ChargedAmount, row.ReversedAmount);
        }

        var summary = new UsageSummaryDto(
            aggregate.TotalRequests,
            aggregate.CompletedRequests,
            aggregate.FailedRequests,
            aggregate.CancelledRequests,
            aggregate.RefundedRequests,
            aggregate.InputTokens,
            aggregate.CachedInputTokens,
            aggregate.OutputTokens,
            aggregate.CustomerChargedAmount,
            aggregate.ReversalCreditAmount,
            Domain.UsageChargeUnit.Usd.ToString());
        return Ok(summary);
    }

    [HttpGet]
    public async Task<IActionResult> History(Guid workspaceId, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken cancellationToken = default)
    {
        if (!await access.IsMemberAsync(GetUserId(), workspaceId, cancellationToken)) return Forbid();
        page = ApiPagination.NormalizePage(page);
        pageSize = ApiPagination.NormalizePageSize(pageSize);

        var query = db.UsageTransactions.AsNoTracking()
            .Where(transaction => transaction.WorkspaceId == workspaceId)
            .OrderByDescending(transaction => transaction.CreatedAt)
            .ThenByDescending(transaction => transaction.Id);
        var totalCount = await query.CountAsync(cancellationToken);
        var items = await query.Skip(ApiPagination.GetOffset(page, pageSize)).Take(pageSize).Select(transaction => new UsageTransactionDto(
            transaction.Id,
            transaction.Feature.ToString(),
            transaction.Status.ToString(),
            transaction.InputTokens,
            transaction.CachedInputTokens,
            transaction.OutputTokens,
            transaction.ChargedAmount - transaction.ReversedAmount,
            transaction.ReversedAmount > transaction.ChargedAmount
                ? transaction.ReversedAmount - transaction.ChargedAmount
                : 0m,
            transaction.ChargedUnit.ToString(),
            transaction.CreatedAt,
            transaction.CompletedAt,
            transaction.FailureCode)).ToListAsync(cancellationToken);
        return Ok(new UsageHistoryDto(items, page, pageSize, totalCount, (int)Math.Ceiling(totalCount / (double)pageSize)));
    }

    private sealed class UsageSummaryAccumulator
    {
        internal int TotalRequests { get; private set; }
        internal int CompletedRequests { get; private set; }
        internal int FailedRequests { get; private set; }
        internal int CancelledRequests { get; private set; }
        internal int RefundedRequests { get; private set; }
        internal long InputTokens { get; private set; }
        internal long CachedInputTokens { get; private set; }
        internal long OutputTokens { get; private set; }
        internal decimal CustomerChargedAmount { get; private set; }
        internal decimal ReversalCreditAmount { get; private set; }

        internal void Add(
            Domain.UsageTransactionStatus status,
            int? inputTokens,
            int? cachedInputTokens,
            int? outputTokens,
            decimal chargedAmount,
            decimal reversedAmount)
        {
            TotalRequests++;
            if (status == Domain.UsageTransactionStatus.Completed) CompletedRequests++;
            if (status == Domain.UsageTransactionStatus.Failed) FailedRequests++;
            if (status == Domain.UsageTransactionStatus.Cancelled) CancelledRequests++;
            if (status == Domain.UsageTransactionStatus.Refunded) RefundedRequests++;
            InputTokens += inputTokens ?? 0;
            CachedInputTokens += cachedInputTokens ?? 0;
            OutputTokens += outputTokens ?? 0;
            CustomerChargedAmount += chargedAmount - reversedAmount;
            if (reversedAmount > chargedAmount) ReversalCreditAmount += reversedAmount - chargedAmount;
        }
    }

    private Guid GetUserId() => Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? throw new InvalidOperationException("Authenticated user identifier is missing."));
}
