using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

public sealed class GenerationBudgetOptions
{
    public bool Enabled { get; set; }
    public decimal? MaxEstimatedCostPerJobUsd { get; set; }
    public int? MaxProviderAttemptsPerJob { get; set; }
    public decimal? MaxCumulativeEstimatedCostPerJobUsd { get; set; }
    public decimal? WorkspaceInternalSafetyCeilingUsd { get; set; }
    public decimal? UserInternalSafetyCeilingUsd { get; set; }
    public decimal? UserEstimatedCostCeilingUsd { get; set; }
    // Admission exposure: active attempts reserve estimates; settled attempts use known actuals.
    // This cannot guarantee a provider will not bill more than an estimate before that actual is reported.
    public decimal? ProjectEstimatedCostCeilingUsd { get; set; }
    public decimal? ExpensiveGenerationWarningThresholdUsd { get; set; }
    public bool RequireConfirmationForExpensiveGeneration { get; set; } = true;
    public bool RequireConfirmationForUnknownEstimates { get; set; } = true;
    public bool RejectUnknownEstimates { get; set; } = true;
}

public sealed record GenerationBudgetSnapshot(
    int ProviderAttempts,
    decimal CumulativeEstimatedCostUsd,
    decimal WorkspaceEstimatedCostUsd,
    decimal UserEstimatedCostUsd,
    // For admission, known actual cost replaces the estimate; otherwise the estimate remains reserved.
    decimal ProjectEstimatedCostUsd = 0m);

public sealed record GenerationBudgetDecision(
    bool Allowed,
    string? RejectionCode = null,
    string? RejectionMessage = null)
{
    public static GenerationBudgetDecision Allow() => new(true);
    public static GenerationBudgetDecision Reject(string code, string message) => new(false, code, message);
}

public static class GenerationBudgetGuardrail
{
    public static GenerationBudgetDecision Evaluate(
        GenerationCostEstimate estimate,
        GenerationBudgetSnapshot snapshot,
        GenerationBudgetOptions options)
    {
        // An unrepresentable Movie price cannot be authorized by an optional budget policy.
        if (estimate.UnknownReason == MovieGenerationCostEstimateReasons.ArithmeticOverflow)
            return GenerationBudgetDecision.Reject("COST_ESTIMATE_UNKNOWN", "The provider cost could not be estimated safely.");
        if (!options.Enabled) return GenerationBudgetDecision.Allow();
        if (!estimate.IsKnown || !estimate.AmountUsd.HasValue)
        {
            return options.RejectUnknownEstimates
                ? GenerationBudgetDecision.Reject("COST_ESTIMATE_UNKNOWN", "The provider cost could not be estimated safely.")
                : GenerationBudgetDecision.Allow();
        }

        var amount = Math.Max(0m, estimate.AmountUsd.Value);
        if (options.MaxEstimatedCostPerJobUsd is { } perJob && amount > perJob)
            return GenerationBudgetDecision.Reject("MAX_ESTIMATED_COST_PER_JOB_EXCEEDED", "This generation exceeds the configured per-job provider safety ceiling.");
        if (options.MaxProviderAttemptsPerJob is { } attempts && snapshot.ProviderAttempts >= attempts)
            return GenerationBudgetDecision.Reject("MAX_PROVIDER_ATTEMPTS_EXCEEDED", "This generation has reached the configured provider-attempt safety ceiling.");
        if (options.MaxCumulativeEstimatedCostPerJobUsd is { } cumulative && snapshot.CumulativeEstimatedCostUsd + amount > cumulative)
            return GenerationBudgetDecision.Reject("MAX_CUMULATIVE_ESTIMATED_COST_EXCEEDED", "This generation has reached the configured cumulative provider safety ceiling.");
        if (options.WorkspaceInternalSafetyCeilingUsd is { } workspace && snapshot.WorkspaceEstimatedCostUsd + amount > workspace)
            return GenerationBudgetDecision.Reject("WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", "This workspace has reached its internal provider safety ceiling.");
        if (options.UserInternalSafetyCeilingUsd is { } user && snapshot.UserEstimatedCostUsd + amount > user)
            return GenerationBudgetDecision.Reject("USER_INTERNAL_SAFETY_CEILING_EXCEEDED", "This user has reached the internal provider safety ceiling.");
        if (options.UserEstimatedCostCeilingUsd is { } userCap && snapshot.UserEstimatedCostUsd + amount > userCap)
            return GenerationBudgetDecision.Reject("USER_COST_CAP_EXCEEDED", "This user has reached the configured generation cost cap.");
        if (options.ProjectEstimatedCostCeilingUsd is { } projectCap && snapshot.ProjectEstimatedCostUsd + amount > projectCap)
            return GenerationBudgetDecision.Reject("PROJECT_COST_CAP_EXCEEDED", "This project has reached the configured generation cost cap.");
        return GenerationBudgetDecision.Allow();
    }
}

public interface IGenerationBudgetService
{
    // Preserve existing test and extension implementations that do not use the durable
    // shared-cap receipt path; the production GenerationBudgetService overrides this.
    bool TracksProviderReceipts(GenerationJob job) => false;
    Task<GenerationProviderAttempt> BeginAttemptAsync(GenerationJob job, string provider, string? model, GenerationCostEstimate estimate, CancellationToken cancellationToken = default);
    Task RecordReportedCostAsync(GenerationJob job, GenerationProviderAttempt attempt, decimal reportedUsd, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task RevalidateReservedAttemptAsync(GenerationJob job, GenerationProviderAttempt original, GenerationCostEstimate estimate,
        CancellationToken cancellationToken = default) =>
        throw new GenerationBudgetRejectedException("COST_ESTIMATE_UNKNOWN", "The existing provider reservation could not be revalidated.");
    Task CompleteAttemptAsync(GenerationProviderAttempt attempt, decimal? actualProviderCostUsd, bool actualCostKnown, GenerationProviderAttemptStatus status, string? failureCode = null, CancellationToken cancellationToken = default);
}

public sealed class GenerationAttemptStartRejectedException(Guid jobId)
    : Exception("The generation claim is no longer current.")
{
    public Guid JobId { get; } = jobId;
}

public sealed class GenerationBudgetService(
    TaslimDbContext db,
    IOptions<GenerationBudgetOptions> options,
    ILogger<GenerationBudgetService> logger) : IGenerationBudgetService
{
    internal const string MovieNotSubmitted = "MovieNotSubmitted";
    private readonly GenerationBudgetOptions settings = options.Value;
    private bool HasUserCeiling => settings.UserInternalSafetyCeilingUsd.HasValue || settings.UserEstimatedCostCeilingUsd.HasValue;
    private bool HasSharedCeiling => settings.WorkspaceInternalSafetyCeilingUsd.HasValue || HasUserCeiling;

    private bool UsesProjectCap(GenerationJob job) => settings.Enabled && settings.ProjectEstimatedCostCeilingUsd.HasValue && job.ProjectId.HasValue;

    public bool TracksProviderReceipts(GenerationJob job) => UsesProjectCap(job) || (settings.Enabled && HasSharedCeiling);

    public async Task<GenerationProviderAttempt> BeginAttemptAsync(GenerationJob job, string provider, string? model, GenerationCostEstimate estimate, CancellationToken cancellationToken = default)
    {
        // Admission caps and attempt/recovery serialization share one transaction. The cap
        // rows are locked first in their established order; the job row is then fenced before
        // reading attempt counts and remains locked until the Started receipt is durable.
        await using var attemptStart = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var admissionTransaction = await BeginAdmissionTransactionAsync(
            job.ProjectId, job.WorkspaceId, job.CreatedByUserId, cancellationToken);

        var activeClaim = await db.GenerationJobs
            .Where(item => item.Id == job.Id
                && item.Status == GenerationJobStatus.Running
                && item.ConcurrencyToken == job.ConcurrencyToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ConcurrencyToken, item => item.ConcurrencyToken), cancellationToken);
        if (activeClaim == 0)
        {
            if (attemptStart is not null)
                await attemptStart.RollbackAsync(cancellationToken);
            else if (admissionTransaction is not null)
                await admissionTransaction.RollbackAsync(cancellationToken);
            throw new GenerationAttemptStartRejectedException(job.Id);
        }

        var snapshot = await EvaluateAttemptAsync(job, estimate, excludedReservation: null, cancellationToken);

        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = job.Id,
            JobConcurrencyToken = job.ConcurrencyToken,
            IdempotencyKey = $"generation:{job.Id:N}:attempt:{snapshot.ProviderAttempts + 1}",
            Capability = job.JobType,
            AttemptNumber = snapshot.ProviderAttempts + 1,
            Provider = string.IsNullOrWhiteSpace(provider) ? "unknown" : provider.Trim(),
            Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            Status = GenerationProviderAttemptStatus.Started,
            ResultClassification = "Started",
            EstimatedProviderCostUsd = estimate.AmountUsd,
            EstimatedProviderCostKnown = estimate.IsKnown && estimate.AmountUsd.HasValue,
            CostEstimateJson = estimate.ToJson(),
            PricingVersion = estimate.PricingVersion,
            Currency = estimate.Currency,
            FinalizationKey = $"generation:{job.Id:N}:attempt:{snapshot.ProviderAttempts + 1}",
            StartedAt = DateTime.UtcNow,
        };
        db.GenerationProviderAttempts.Add(attempt);
        await db.SaveChangesAsync(cancellationToken);
        if (attemptStart is not null)
            await attemptStart.CommitAsync(cancellationToken);
        else if (admissionTransaction is not null)
            await admissionTransaction.CommitAsync(cancellationToken);
        return attempt;
    }

    public async Task RevalidateReservedAttemptAsync(GenerationJob job, GenerationProviderAttempt original,
        GenerationCostEstimate estimate, CancellationToken cancellationToken = default)
    {
        if (original.GenerationJobId != job.Id || original.Status != GenerationProviderAttemptStatus.Started
            || !original.EstimatedProviderCostKnown || !estimate.IsKnown || estimate.AmountUsd != original.EstimatedProviderCostUsd)
            throw new GenerationBudgetRejectedException("COST_ESTIMATE_UNKNOWN", "The existing provider reservation could not be revalidated.");
        // Reuse the configured project, workspace and user admission locks. The Movie worker's
        // outer claim transaction retains them until reattachment of the original reservation commits.
        await using var transaction = await BeginAdmissionTransactionAsync(job.ProjectId, job.WorkspaceId, job.CreatedByUserId, cancellationToken);
        await EvaluateAttemptAsync(job, estimate, original.Id, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    private async Task<GenerationBudgetSnapshot> EvaluateAttemptAsync(GenerationJob job, GenerationCostEstimate estimate,
        Guid? excludedReservation, CancellationToken cancellationToken)
    {
        var attempts = db.GenerationProviderAttempts.AsNoTracking();
        if (excludedReservation.HasValue) attempts = attempts.Where(row => row.GenerationJobId != job.Id || row.Id != excludedReservation.Value);
        var priorAttempts = await attempts.Where(item => item.GenerationJobId == job.Id).ToListAsync(cancellationToken);
        var exposure = attempts.Where(row => row.ResultClassification != MovieNotSubmitted);
        var projectCost = UsesProjectCap(job)
            ? await ProjectCostAsync(exposure.Where(attempt =>
                attempt.GenerationJob.WorkspaceId == job.WorkspaceId && attempt.GenerationJob.ProjectId == job.ProjectId), cancellationToken)
            : 0m;
        var snapshot = new GenerationBudgetSnapshot(
            priorAttempts.Count(item => item.Status != GenerationProviderAttemptStatus.Rejected),
            priorAttempts.Where(item => item.EstimatedProviderCostKnown && item.ResultClassification != MovieNotSubmitted).Sum(item => item.EstimatedProviderCostUsd ?? 0m),
            settings.Enabled && settings.WorkspaceInternalSafetyCeilingUsd.HasValue
                ? await ScopeCostAsync(exposure.Where(item => item.GenerationJob.WorkspaceId == job.WorkspaceId), cancellationToken) : 0m,
            settings.Enabled && HasUserCeiling
                ? await ScopeCostAsync(exposure.Where(item => item.GenerationJob.CreatedByUserId == job.CreatedByUserId), cancellationToken) : 0m,
            projectCost);
        var decision = GenerationBudgetGuardrail.Evaluate(estimate, snapshot, settings);
        if (!decision.Allowed)
        {
            logger.LogWarning("Generation provider attempt rejected by budget guardrail. JobId={JobId}; Code={Code}", job.Id, decision.RejectionCode);
            throw new GenerationBudgetRejectedException(decision.RejectionCode!, decision.RejectionMessage!);
        }
        return snapshot;
    }

    public async Task RecordReportedCostAsync(GenerationJob job, GenerationProviderAttempt attempt, decimal reportedUsd, CancellationToken cancellationToken = default)
    {
        var recordsCancelledProviderSpend = string.Equals(job.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase)
            || string.Equals(job.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase);
        if ((!TracksProviderReceipts(job) && !recordsCancelledProviderSpend) || reportedUsd < 0m)
            return;

        await using var transaction = await BeginAdmissionTransactionAsync(job.ProjectId, job.WorkspaceId, job.CreatedByUserId, cancellationToken);
        var now = DateTime.UtcNow;
        // Capture the first valid USD receipt on the original attempt. A late Document/Social
        // receipt may arrive after cancellation; recording its cost must not change the terminal
        // outcome. Configured caps keep #519's shared locks; Presentation evidence stays lease-bound.
        var recorded = await db.GenerationProviderAttempts.Where(row => row.Id == attempt.Id && row.GenerationJobId == job.Id
                && row.JobConcurrencyToken == job.ConcurrencyToken && row.GenerationJob.ProjectId == job.ProjectId
                && row.GenerationJob.WorkspaceId == job.WorkspaceId && row.GenerationJob.CreatedByUserId == job.CreatedByUserId
                && row.GenerationJob.JobType == job.JobType
                && (row.Status == GenerationProviderAttemptStatus.Started
                    || (recordsCancelledProviderSpend && row.Status == GenerationProviderAttemptStatus.Cancelled))
                && (!row.ActualProviderCostKnown || !row.ActualProviderCostUsd.HasValue || row.ActualProviderCostUsd < 0m || row.Currency != UsageCurrencies.Usd)
                && (row.GenerationJob.JobType != GenerationJobTypes.PresentationGenerate
                    || (row.GenerationJob.Status == GenerationJobStatus.Running
                        && row.GenerationJob.ConcurrencyToken == row.JobConcurrencyToken && row.GenerationJob.ClaimExpiresAt > now)))
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.ActualProviderCostUsd, reportedUsd)
                .SetProperty(row => row.ActualProviderCostKnown, true)
                .SetProperty(row => row.Currency, UsageCurrencies.Usd), cancellationToken);
        if (recorded == 1)
        {
            attempt.ActualProviderCostUsd = reportedUsd;
            attempt.ActualProviderCostKnown = true;
            attempt.Currency = UsageCurrencies.Usd;
        }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public async Task CompleteAttemptAsync(GenerationProviderAttempt attempt, decimal? actualProviderCostUsd, bool actualCostKnown, GenerationProviderAttemptStatus status, string? failureCode = null, CancellationToken cancellationToken = default)
    {
        IDbContextTransaction? transaction = null;
        var tracksReceipts = false;
        if (settings.Enabled && (settings.ProjectEstimatedCostCeilingUsd.HasValue || HasSharedCeiling))
        {
            var scope = await db.GenerationJobs.AsNoTracking().Where(job => job.Id == attempt.GenerationJobId)
                .Select(job => new { job.ProjectId, job.WorkspaceId, job.CreatedByUserId }).SingleOrDefaultAsync(cancellationToken);
            if (scope is not null)
            {
                tracksReceipts = HasSharedCeiling || (settings.ProjectEstimatedCostCeilingUsd.HasValue && scope.ProjectId.HasValue);
                transaction = await BeginAdmissionTransactionAsync(scope.ProjectId, scope.WorkspaceId, scope.CreatedByUserId, cancellationToken);
            }
        }

        // A caller may finalize an Added attempt. Publish its insert and terminal election atomically.
        if (db.Entry(attempt).State == EntityState.Added && db.Database.CurrentTransaction is null)
            transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await using (transaction)
        {
            var known = actualCostKnown && actualProviderCostUsd >= 0m;
            var classification = status.ToString();
            var rateLimited = HasFailureToken(failureCode, "RATE_LIMIT");
            var timedOut = HasFailureToken(failureCode, "TIMEOUT") || HasFailureToken(failureCode, "TIMED_OUT");
            var qualityRejected = HasFailureToken(failureCode, "QUALITY") || HasFailureToken(failureCode, "OUTPUT_INVALID")
                || HasFailureToken(failureCode, "CITATION_VALIDATION");
            var now = DateTime.UtcNow;
            // #1077's durable Started-to-terminal election. A known receipt survives an unknown
            // cancellation and a competing terminal writer can never change the winning outcome.
            if (db.Entry(attempt).State == EntityState.Added) await db.SaveChangesAsync(cancellationToken);
            await db.GenerationProviderAttempts.Where(row => row.Id == attempt.Id && row.Status == GenerationProviderAttemptStatus.Started)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.Status, status)
                    .SetProperty(row => row.ActualProviderCostUsd, row => !known || (row.ActualProviderCostKnown && row.ActualProviderCostUsd.HasValue
                        && (!tracksReceipts || (row.ActualProviderCostUsd >= 0m && row.Currency == UsageCurrencies.Usd)))
                        ? row.ActualProviderCostUsd : actualProviderCostUsd)
                    .SetProperty(row => row.ActualProviderCostKnown, row => row.ActualProviderCostKnown || known)
                    .SetProperty(row => row.Currency, row => tracksReceipts && known ? UsageCurrencies.Usd : row.Currency)
                    .SetProperty(row => row.FailureCode, failureCode)
                    .SetProperty(row => row.ResultClassification, classification)
                    .SetProperty(row => row.RateLimited, rateLimited)
                    .SetProperty(row => row.TimedOut, timedOut)
                    .SetProperty(row => row.QualityControlRejected, qualityRejected)
                    .SetProperty(row => row.CompletedAt, now), cancellationToken);
            await db.Entry(attempt).ReloadAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        }
    }

    private async Task<IDbContextTransaction?> BeginAdmissionTransactionAsync(
        Guid? projectId,
        Guid workspaceId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var lockProject = settings.ProjectEstimatedCostCeilingUsd.HasValue && projectId.HasValue;
        if (!settings.Enabled || (!lockProject && !HasSharedCeiling))
            return null;

        var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            // Admissions and receipts take configured rows in the same order before reading or
            // writing exposure. An existing caller transaction retains the locks until it ends.
            if (lockProject)
            {
                var locked = await db.Projects.Where(project => project.Id == projectId && project.WorkspaceId == workspaceId)
                    .ExecuteUpdateAsync(update => update.SetProperty(project => project.UpdatedAt, project => project.UpdatedAt), cancellationToken);
                if (locked != 1) throw new InvalidOperationException("The generation budget project could not be locked.");
            }
            if (settings.WorkspaceInternalSafetyCeilingUsd.HasValue)
            {
                var locked = await db.Workspaces.Where(workspace => workspace.Id == workspaceId)
                    .ExecuteUpdateAsync(update => update.SetProperty(workspace => workspace.UpdatedAt, workspace => workspace.UpdatedAt), cancellationToken);
                if (locked != 1) throw new InvalidOperationException("The generation budget workspace could not be locked.");
            }
            if (HasUserCeiling)
            {
                // A user's existing exposure includes jobs from all workspaces.
                var locked = await db.Users.Where(user => user.Id == userId)
                    .ExecuteUpdateAsync(update => update.SetProperty(user => user.UpdatedAt, user => user.UpdatedAt), cancellationToken);
                if (locked != 1) throw new InvalidOperationException("The generation budget user could not be locked.");
            }
            return transaction;
        }
        catch
        {
            if (transaction is not null) await transaction.DisposeAsync();
            throw;
        }
    }

    private Task<decimal> ScopeCostAsync(IQueryable<GenerationProviderAttempt> attempts, CancellationToken cancellationToken)
    {
        // A shared ceiling reserves at least the estimate and includes any verified overrun.
        // A cancelled generation contributes one settled USD receipt or known-estimate fallback;
        // non-cancelled in-flight attempts retain their reservation and verified overrun.
        var exposure = attempts.Where(item => !((item.GenerationJob.JobType == GenerationJobTypes.PresentationGenerate
                    || item.GenerationJob.JobType == GenerationJobTypes.DocumentGenerate
                    || item.GenerationJob.JobType == GenerationJobTypes.SocialGenerate)
                && item.GenerationJob.Status == GenerationJobStatus.Cancelled && item.Status == GenerationProviderAttemptStatus.Cancelled))
            .Select(item => new
            {
                Reservation = item.EstimatedProviderCostKnown && item.EstimatedProviderCostUsd > 0m
                    ? item.EstimatedProviderCostUsd!.Value : 0m,
                Receipt = item.Status != GenerationProviderAttemptStatus.Rejected
                    && !(item.GenerationJob.JobType == GenerationJobTypes.PresentationGenerate
                        && item.Status == GenerationProviderAttemptStatus.Cancelled)
                    && item.ActualProviderCostKnown && item.Currency == UsageCurrencies.Usd && item.ActualProviderCostUsd >= 0m
                    ? item.ActualProviderCostUsd!.Value : 0m,
            })
            .Select(item => item.Receipt > item.Reservation ? item.Receipt : item.Reservation);
        return SumAmountsAsync(exposure.Concat(CancelledGenerationSpend.ExposureUsd(attempts)), cancellationToken);
    }

    private Task<decimal> ProjectCostAsync(
        IQueryable<GenerationProviderAttempt> attempts,
        CancellationToken cancellationToken)
    {
        var costs = attempts.AsNoTracking()
            .Where(item => item.Status != GenerationProviderAttemptStatus.Rejected
                && !(item.GenerationJob.JobType == GenerationJobTypes.PresentationGenerate
                    && item.GenerationJob.Status == GenerationJobStatus.Cancelled && item.Status == GenerationProviderAttemptStatus.Cancelled))
            // A cancelled Presentation attempt on a recovered job keeps its original reservation.
            .Select(item => !(item.GenerationJob.JobType == GenerationJobTypes.PresentationGenerate && item.Status == GenerationProviderAttemptStatus.Cancelled)
                && item.ActualProviderCostKnown && item.ActualProviderCostUsd >= 0m && item.Currency == UsageCurrencies.Usd
                ? item.ActualProviderCostUsd!.Value
                : item.EstimatedProviderCostKnown ? item.EstimatedProviderCostUsd ?? 0m : 0m)
            .Select(cost => cost < 0m ? 0m : cost)
            .Concat(CancelledPresentationSpend.ReportedUsd(attempts));
        return SumAmountsAsync(costs, cancellationToken);
    }

    private async Task<decimal> SumAmountsAsync(IQueryable<decimal> amounts, CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql()) return await amounts.SumAsync(cancellationToken);
        // SQLite cannot aggregate decimals exactly. Keep the exact sum and bounded memory.
        var total = 0m;
        await foreach (var cost in amounts.AsAsyncEnumerable().WithCancellation(cancellationToken)) total += cost;
        return total;
    }

    private static bool HasFailureToken(string? value, string token) =>
        value?.Contains(token, StringComparison.OrdinalIgnoreCase) == true;
}

public sealed class GenerationBudgetRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
