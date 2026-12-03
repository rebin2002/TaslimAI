using Microsoft.EntityFrameworkCore;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Generation;

internal static class ResearchSocialProviderReceipt
{
    [Obsolete("Adapter usage metadata is not provider spend proof.")]
    internal static Task<bool> RecordAsync(
        TaslimDbContext db,
        GenerationJob job,
        GenerationProviderAttempt attempt,
        AiUsageMetadata? adapterUsage,
        CancellationToken cancellationToken) => Task.FromResult(false);

    // Reconcile only a receipt already persisted by GenerationBudgetService's authenticated
    // verifier path. Adapter AiUsageMetadata is deliberately not accepted by this method.
    internal static async Task<bool> RecordAsync(
        TaslimDbContext db,
        GenerationJob job,
        GenerationProviderAttempt attempt,
        VerifiedProviderSpendReceipt receipt,
        CancellationToken cancellationToken)
    {
        var research = string.Equals(job.JobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase);
        var social = string.Equals(job.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase);
        if ((!research && !social)
            || attempt.GenerationJobId != job.Id
            || !string.Equals(attempt.Capability, job.JobType, StringComparison.OrdinalIgnoreCase))
            return false;

        if (research && (!ResearchGenerationContractMapper.TryDeserializeInput(job.InputJson, out var input)
                || input is null || input.WorkspaceId != job.WorkspaceId || input.ProjectId != job.ProjectId))
            return false;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize late reconciliation with retry admission and lease recovery. The worker's
        // original claim token is intentionally not compared to the terminal job token: the
        // receipt is bound to its durable attempt row, which retains that original token.
        var locked = await db.GenerationJobs
            .Where(row => row.Id == job.Id && row.JobType == job.JobType
                && row.WorkspaceId == job.WorkspaceId && row.CreatedByUserId == job.CreatedByUserId
                && row.ProjectId == job.ProjectId && row.InputJson == job.InputJson
                && (row.Status == GenerationJobStatus.Failed || row.Status == GenerationJobStatus.Cancelled))
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, row => row.Status), cancellationToken);
        if (locked != 1) return false;

        var attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(row => row.GenerationJobId == job.Id)
            .OrderBy(row => row.AttemptNumber)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken);
        var original = attempts.SingleOrDefault(row => row.Id == attempt.Id);
        if (original is null
            || !ProviderSpendReceiptValidation.PersistedReceiptMatches(original, receipt)
            || ProviderSpendReceiptValidation.TryGetPersistedReceipt(original) is null)
            return false;

        // Every possibly-dispatched attempt needs its own matching final receipt. One
        // receipt cannot be used to collapse another unknown exposure into an actual.
        if (attempts.Any(row => row.Status == GenerationProviderAttemptStatus.NotDispatched
                && (row.ActualProviderCostKnown || row.ProviderSpendReceiptVerified
                    || row.ProviderSpendReceiptId is not null))
            || attempts.Where(row => row.Status != GenerationProviderAttemptStatus.NotDispatched)
                .Any(row => !ProviderSpendReceiptValidation.IsPersistedAndValid(row)))
            return false;

        var dispatched = attempts.Where(row => row.Status != GenerationProviderAttemptStatus.NotDispatched).ToList();
        if (dispatched.Count == 0
            || dispatched.GroupBy(row => (row.Provider, row.ProviderAccountKey, row.ProviderSpendReceiptId))
                .Any(group => group.Count() > 1))
            return false;

        var totalFinalCost = dispatched.Sum(row => string.Equals(row.ProviderSpendReceiptKind,
                nameof(ProviderSpendReceiptKind.FinalCost), StringComparison.Ordinal)
            ? row.ActualProviderCostUsd.GetValueOrDefault() : 0m);
        var latest = dispatched[^1];
        var durableJob = await db.GenerationJobs.AsNoTracking()
            .Where(row => row.Id == job.Id && (row.Status == GenerationJobStatus.Failed || row.Status == GenerationJobStatus.Cancelled))
            .Select(row => new { row.Status, row.ErrorCode })
            .SingleOrDefaultAsync(cancellationToken);
        if (durableJob is null) return false;

        var feature = research ? UsageFeature.Research : UsageFeature.Social;
        var key = $"generation:{job.Id:N}";
        var reservation = db.UsageTransactions.Where(row => row.GenerationJobId == job.Id
            && row.RequestId == key && row.WorkspaceId == job.WorkspaceId && row.UserId == job.CreatedByUserId
            && row.ProjectId == job.ProjectId && row.Feature == feature && !row.IsBillable
            && row.ChargedAmount == 0m && row.ReversedAmount == 0m && row.BillableAt == null
            && (row.Status == UsageTransactionStatus.Pending
                || row.Status == UsageTransactionStatus.Failed
                || row.Status == UsageTransactionStatus.Cancelled));
        var ledger = await reservation.AsNoTracking().Select(row => new
        {
            row.Id, row.Status, row.ProviderCostKnown, row.ProviderCostUsd, row.Currency, row.CostBasis,
            row.EstimatedProviderCostUsd, row.ChargedAmount, row.ReversedAmount, row.IsBillable, row.BillableAt,
        }).SingleOrDefaultAsync(cancellationToken);
        if (ledger is null
            || ledger.ChargedAmount != 0m || ledger.ReversedAmount != 0m || ledger.IsBillable || ledger.BillableAt.HasValue)
            return false;

        var wasEstimate = ledger.ProviderCostKnown && ledger.CostBasis == UsageCostBasis.Estimated
            && ledger.Currency == UsageCurrencies.Usd && ledger.ProviderCostUsd >= 0m;
        var wasMatchingActual = ledger.ProviderCostKnown && ledger.CostBasis == UsageCostBasis.Actual
            && ledger.Currency == UsageCurrencies.Usd && ledger.ProviderCostUsd == totalFinalCost;
        if (ledger.ProviderCostKnown && !wasEstimate && !wasMatchingActual) return false;

        var targetStatus = durableJob.Status == GenerationJobStatus.Cancelled
            ? UsageTransactionStatus.Cancelled : UsageTransactionStatus.Failed;
        if (wasMatchingActual && ledger.Status == targetStatus)
        {
            await transaction.CommitAsync(cancellationToken);
            return true;
        }

        var now = DateTime.UtcNow;
        var retainedEstimate = ledger.EstimatedProviderCostUsd ?? (wasEstimate ? ledger.ProviderCostUsd : (decimal?)null);
        var updated = await reservation.Where(row => row.Id == ledger.Id
                && (row.Status == UsageTransactionStatus.Pending
                    || row.Status == UsageTransactionStatus.Failed
                    || row.Status == UsageTransactionStatus.Cancelled)
                && (!row.ProviderCostKnown
                    || (wasEstimate && row.CostBasis == UsageCostBasis.Estimated
                        && row.Currency == UsageCurrencies.Usd && row.ProviderCostUsd == ledger.ProviderCostUsd)
                    || (wasMatchingActual && row.CostBasis == UsageCostBasis.Actual
                        && row.Currency == UsageCurrencies.Usd && row.ProviderCostUsd == totalFinalCost)))
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.Status, targetStatus)
                .SetProperty(row => row.EstimatedProviderCostUsd, row => row.EstimatedProviderCostUsd ?? retainedEstimate)
                .SetProperty(row => row.ProviderCostUsd, totalFinalCost)
                .SetProperty(row => row.ProviderCostKnown, true)
                .SetProperty(row => row.Currency, UsageCurrencies.Usd)
                .SetProperty(row => row.CostBasis, UsageCostBasis.Actual)
                .SetProperty(row => row.Provider, latest.Provider)
                .SetProperty(row => row.Model, row => latest.Model ?? row.Model)
                .SetProperty(row => row.ActualRecordedAt, now)
                .SetProperty(row => row.CompletedAt, (DateTime?)null)
                .SetProperty(row => row.RefundedAt, (DateTime?)null)
                .SetProperty(row => row.FailureCode, durableJob.ErrorCode), cancellationToken);
        if (updated != 1)
        {
            var committed = await reservation.AsNoTracking().AnyAsync(row => row.Id == ledger.Id
                && row.Status == targetStatus && row.ProviderCostKnown && row.ProviderCostUsd == totalFinalCost
                && row.Currency == UsageCurrencies.Usd && row.CostBasis == UsageCostBasis.Actual
                && !row.IsBillable && row.ChargedAmount == 0m && row.ReversedAmount == 0m && row.BillableAt == null,
                cancellationToken);
            if (!committed) return false;
        }

        await transaction.CommitAsync(cancellationToken);
        var trackedAttempt = db.GenerationProviderAttempts.Local.FirstOrDefault(row => row.Id == attempt.Id);
        if (trackedAttempt is not null) await db.Entry(trackedAttempt).ReloadAsync(cancellationToken);
        var trackedUsage = db.UsageTransactions.Local.FirstOrDefault(row => row.Id == ledger.Id);
        if (trackedUsage is not null) await db.Entry(trackedUsage).ReloadAsync(cancellationToken);
        return true;
    }
}
