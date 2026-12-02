using Microsoft.EntityFrameworkCore;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Generation;

internal static class ResearchSocialProviderReceipt
{
    // Called by the original worker after terminal settlement finishes. Never accept client usage here.
    internal static async Task<bool> RecordAsync(TaslimDbContext db, GenerationJob job,
        GenerationProviderAttempt attempt, AiUsageMetadata? usage, CancellationToken cancellationToken)
    {
        if (ReportedUsd(usage) is not decimal amount || attempt.GenerationJobId != job.Id
            || attempt.JobConcurrencyToken != job.ConcurrencyToken || attempt.Capability != job.JobType)
            return false;

        var research = job.JobType == GenerationJobTypes.ResearchGenerate;
        if (!research && job.JobType != GenerationJobTypes.SocialGenerate) return false;
        if (research && (!ResearchGenerationContractMapper.TryDeserializeInput(job.InputJson, out var input)
                || input is null || input.WorkspaceId != job.WorkspaceId || input.ProjectId != job.ProjectId
                || (input.UseWebSources && !IsOriginalWebResearchTotal(usage, job, amount))))
            return false;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize with lease recovery and reservation on this job. The terminal job has a new
        // token. The worker token identifies its original attempt and must never match a new claim.
        var locked = await db.GenerationJobs.Where(row => row.Id == job.Id && row.JobType == job.JobType
                && row.WorkspaceId == job.WorkspaceId && row.CreatedByUserId == job.CreatedByUserId
                && row.ProjectId == job.ProjectId && row.InputJson == job.InputJson
                && (row.Status == GenerationJobStatus.Failed || row.Status == GenerationJobStatus.Cancelled))
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, row => row.Status), cancellationToken);
        if (locked != 1) return false;

        var attempts = db.GenerationProviderAttempts.Where(row => row.GenerationJobId == job.Id
            && row.Status != GenerationProviderAttemptStatus.Rejected);
        var original = attempts.Where(row => row.Id == attempt.Id && row.JobConcurrencyToken == job.ConcurrencyToken
            && row.Capability == job.JobType);
        var evidence = await original.AsNoTracking().Select(row => new
        {
            row.ActualProviderCostKnown, row.ActualProviderCostUsd, row.Currency,
        }).SingleOrDefaultAsync(cancellationToken);
        if (evidence is null || (evidence.ActualProviderCostKnown
                && (evidence.ActualProviderCostUsd != amount || evidence.Currency != UsageCurrencies.Usd)))
            return false;

        if (!evidence.ActualProviderCostKnown)
        {
            var updated = await original.Where(row => !row.ActualProviderCostKnown)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.ActualProviderCostUsd, amount)
                    .SetProperty(row => row.ActualProviderCostKnown, true)
                    .SetProperty(row => row.Currency, UsageCurrencies.Usd), cancellationToken);
            if (updated != 1 && !await original.AnyAsync(row => row.ActualProviderCostKnown
                    && row.ActualProviderCostUsd == amount && row.Currency == UsageCurrencies.Usd, cancellationToken))
                return false;
        }

        Guid? reservationId = null;
        // A single worker receipt proves the job total only for a single non-rejected attempt.
        if (!await attempts.AnyAsync(row => row.Id != attempt.Id, cancellationToken))
        {
            var feature = research ? UsageFeature.Research : UsageFeature.Social;
            var key = $"generation:{job.Id:N}";
            var reservation = db.UsageTransactions.Where(row => row.GenerationJobId == job.Id
                && row.RequestId == key && row.WorkspaceId == job.WorkspaceId && row.UserId == job.CreatedByUserId
                && row.ProjectId == job.ProjectId && row.Feature == feature && !row.IsBillable
                && row.ChargedAmount == 0m && row.ReversedAmount == 0m && row.BillableAt == null
                && (row.Status == UsageTransactionStatus.Failed || row.Status == UsageTransactionStatus.Cancelled));
            var ledger = await reservation.AsNoTracking().Select(row => new
            {
                row.Id, row.ProviderCostKnown, row.ProviderCostUsd, row.Currency, row.CostBasis,
                row.EstimatedProviderCostUsd,
            }).SingleOrDefaultAsync(cancellationToken);
            if (ledger is not null)
            {
                var wasEstimate = ledger.ProviderCostKnown && ledger.CostBasis == UsageCostBasis.Estimated
                    && ledger.Currency == UsageCurrencies.Usd && ledger.ProviderCostUsd >= 0m;
                if (ledger.ProviderCostKnown && !wasEstimate && (ledger.ProviderCostUsd != amount
                    || ledger.Currency != UsageCurrencies.Usd || ledger.CostBasis != UsageCostBasis.Actual))
                    return false;
                if (!ledger.ProviderCostKnown || wasEstimate)
                {
                    var now = DateTime.UtcNow;
                    var retainedEstimate = ledger.EstimatedProviderCostUsd ?? (wasEstimate ? ledger.ProviderCostUsd : (decimal?)null);
                    var updated = await reservation.Where(row => row.Id == ledger.Id && (!row.ProviderCostKnown
                            || (wasEstimate && row.CostBasis == UsageCostBasis.Estimated
                                && row.Currency == UsageCurrencies.Usd && row.ProviderCostUsd == ledger.ProviderCostUsd)))
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(row => row.EstimatedProviderCostUsd, row => row.EstimatedProviderCostUsd ?? retainedEstimate)
                            .SetProperty(row => row.ProviderCostUsd, amount)
                            .SetProperty(row => row.ProviderCostKnown, true)
                            .SetProperty(row => row.CostBasis, UsageCostBasis.Actual)
                            .SetProperty(row => row.Currency, UsageCurrencies.Usd)
                            .SetProperty(row => row.ActualRecordedAt, now), cancellationToken);
                    if (updated != 1 && !await reservation.AnyAsync(row => row.Id == ledger.Id
                            && row.ProviderCostKnown && row.ProviderCostUsd == amount
                            && row.Currency == UsageCurrencies.Usd && row.CostBasis == UsageCostBasis.Actual,
                            cancellationToken))
                        return false;
                }
                reservationId = ledger.Id;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        // ExecuteUpdate bypasses EF tracking. A later SaveChanges from this worker must see the
        // same terminal state and evidence as a fresh DbContext.
        var trackedAttempt = db.GenerationProviderAttempts.Local.FirstOrDefault(row => row.Id == attempt.Id);
        if (trackedAttempt is not null) await db.Entry(trackedAttempt).ReloadAsync(cancellationToken);
        var trackedUsage = db.UsageTransactions.Local.FirstOrDefault(row => row.Id == reservationId);
        if (trackedUsage is not null) await db.Entry(trackedUsage).ReloadAsync(cancellationToken);
        return true;
    }

    private static bool IsOriginalWebResearchTotal(AiUsageMetadata? usage, GenerationJob job, decimal amount) =>
        usage is { VerifiedWebResearchCost: { } verified, CostBasis: UsageCostBasis.Actual, Currency: UsageCurrencies.Usd }
        && verified.JobId == job.Id && verified.ClaimToken == job.ConcurrencyToken
        && verified.AmountUsd == amount && usage.ActualCost == amount;

    private static decimal? ReportedUsd(AiUsageMetadata? usage)
    {
        if (usage is null || usage.IsTestResponse) return null;
        // Enrichment can label catalog pricing USD even when a vendor reported another currency.
        var raw = usage.ProviderReport;
        if (!raw.HasValue && !string.Equals(usage.CostBasis, UsageCostBasis.Actual, StringComparison.OrdinalIgnoreCase))
            return null;
        var amount = raw.HasValue ? raw.Value.Amount : usage.ActualCost;
        var currency = raw.HasValue ? raw.Value.Currency : usage.Currency;
        if (amount is not >= 0m || amount > 9_999_999_999.99999999m
            || !string.Equals(currency?.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase))
            return null;
        return decimal.Round(amount.Value, 8) == amount ? amount : null;
    }
}
