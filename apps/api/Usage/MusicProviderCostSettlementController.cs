using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

/// <summary>
/// Lists unresolved Music provider-cost candidates. Operator-entered amounts and references are not
/// authenticated provider evidence, so this controller deliberately has no manual settlement path.
/// </summary>
[ApiController]
[Authorize(Policy = AdminPolicies.Usage)]
[Route("api/admin/usage/music-provider-cost-settlements")]
public sealed class MusicProviderCostSettlementController(TaslimDbContext db) : ControllerBase
{
    [HttpGet("pending")]
    public async Task<ActionResult<IReadOnlyList<MusicProviderCostSettlementCandidateDto>>> Pending(CancellationToken cancellationToken)
    {
        var attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.Capability == GenerationJobTypes.MusicGenerate
                && !attempt.ActualProviderCostKnown
                && attempt.Status != GenerationProviderAttemptStatus.Started
                && attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                && attempt.Status != GenerationProviderAttemptStatus.Rejected
                && (attempt.GenerationJob.Status == GenerationJobStatus.Succeeded
                    || attempt.GenerationJob.Status == GenerationJobStatus.Failed
                    || attempt.GenerationJob.Status == GenerationJobStatus.Cancelled))
            .OrderBy(attempt => attempt.CompletedAt)
            .ThenBy(attempt => attempt.StartedAt)
            .Select(attempt => new
            {
                attempt.Id,
                attempt.GenerationJobId,
                JobStatus = attempt.GenerationJob.Status,
                AttemptStatus = attempt.Status,
                attempt.Provider,
                attempt.ProviderExecutionId,
                attempt.ResultClassification,
                attempt.FailureCode,
                attempt.StartedAt,
                attempt.CompletedAt,
                attempt.EstimatedProviderCostUsd,
                attempt.EstimatedProviderCostKnown,
                attempt.SafeMetadataJson,
            })
            .ToListAsync(cancellationToken);
        if (attempts.Count == 0) return Ok(Array.Empty<MusicProviderCostSettlementCandidateDto>());

        var jobIds = attempts.Select(attempt => attempt.GenerationJobId).Distinct().ToArray();
        var ledgers = await db.UsageTransactions.AsNoTracking()
            .Where(transaction => transaction.GenerationJobId.HasValue
                && jobIds.Contains(transaction.GenerationJobId.Value)
                && transaction.Feature == UsageFeature.Music
                && !transaction.ProviderCostKnown
                && (transaction.Status == UsageTransactionStatus.Completed
                    || transaction.Status == UsageTransactionStatus.Failed
                    || transaction.Status == UsageTransactionStatus.Cancelled))
            .ToDictionaryAsync(transaction => transaction.GenerationJobId!.Value, cancellationToken);

        var candidates = attempts
            .Where(attempt => ledgers.ContainsKey(attempt.GenerationJobId))
            .Select(attempt =>
            {
                var ledger = ledgers[attempt.GenerationJobId];
                return new MusicProviderCostSettlementCandidateDto(
                    attempt.Id,
                    attempt.GenerationJobId,
                    attempt.JobStatus.ToString(),
                    attempt.AttemptStatus.ToString(),
                    attempt.Provider,
                    attempt.ProviderExecutionId,
                    attempt.ResultClassification,
                    attempt.FailureCode,
                    attempt.StartedAt,
                    attempt.CompletedAt,
                    attempt.EstimatedProviderCostUsd,
                    attempt.EstimatedProviderCostKnown,
                    attempt.SafeMetadataJson,
                    ledger.ProviderCostUsd,
                    ledger.ProviderCostKnown,
                    ledger.ChargedAmount,
                    ledger.ReversedAmount);
            })
            .ToArray();
        return Ok(candidates);
    }

    [HttpPost("{attemptId:guid}")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public Task<ActionResult<SettleMusicProviderCostResponse>> Settle(
        Guid attemptId,
        [FromBody] SettleMusicProviderCostRequest request,
        CancellationToken cancellationToken)
    {
        _ = attemptId;
        _ = request;
        _ = cancellationToken;
        ActionResult<SettleMusicProviderCostResponse> result = Conflict(new
        {
            error = new
            {
                code = "MUSIC_PROVIDER_COST_RECEIPT_REQUIRED",
                message = "Operator-entered amounts and references are audit input only and cannot settle provider spend, release a reservation, or authorize a retry. A matching persisted authenticated provider receipt is required.",
            },
        });
        return Task.FromResult(result);
    }
}
