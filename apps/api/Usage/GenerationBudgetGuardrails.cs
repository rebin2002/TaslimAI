using Microsoft.EntityFrameworkCore;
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
    Task<GenerationProviderAttempt> BeginAttemptAsync(GenerationJob job, string provider, string? model, GenerationCostEstimate estimate, CancellationToken cancellationToken = default);
    Task RevalidateReservedAttemptAsync(GenerationJob job, GenerationProviderAttempt original, GenerationCostEstimate estimate,
        CancellationToken cancellationToken = default) =>
        throw new GenerationBudgetRejectedException("COST_ESTIMATE_UNKNOWN", "The existing provider reservation could not be revalidated.");
    Task CompleteAttemptAsync(GenerationProviderAttempt attempt, decimal? actualProviderCostUsd, bool actualCostKnown, GenerationProviderAttemptStatus status, string? failureCode = null, CancellationToken cancellationToken = default);
}

public sealed class GenerationBudgetService(
    TaslimDbContext db,
    IOptions<GenerationBudgetOptions> options,
    ILogger<GenerationBudgetService> logger) : IGenerationBudgetService
{
    internal const string MovieNotSubmitted = "MovieNotSubmitted";
    private readonly GenerationBudgetOptions settings = options.Value;

    public async Task<GenerationProviderAttempt> BeginAttemptAsync(GenerationJob job, string provider, string? model, GenerationCostEstimate estimate, CancellationToken cancellationToken = default)
    {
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
        return attempt;
    }

    public async Task RevalidateReservedAttemptAsync(GenerationJob job, GenerationProviderAttempt original,
        GenerationCostEstimate estimate, CancellationToken cancellationToken = default)
    {
        if (original.GenerationJobId != job.Id || original.Status != GenerationProviderAttemptStatus.Started
            || !original.EstimatedProviderCostKnown || !estimate.IsKnown || estimate.AmountUsd != original.EstimatedProviderCostUsd)
            throw new GenerationBudgetRejectedException("COST_ESTIMATE_UNKNOWN", "The existing provider reservation could not be revalidated.");
        await EvaluateAttemptAsync(job, estimate, original.Id, cancellationToken);
    }

    private async Task<GenerationBudgetSnapshot> EvaluateAttemptAsync(GenerationJob job, GenerationCostEstimate estimate,
        Guid? excludedReservation, CancellationToken cancellationToken)
    {
        // The worker owns the job row while replacing the old claim. Reprice its single reservation
        // against current exposure; every other in-flight reservation remains part of the snapshot.
        var attempts = db.GenerationProviderAttempts.AsNoTracking();
        if (excludedReservation.HasValue) attempts = attempts.Where(row => row.GenerationJobId != job.Id || row.Id != excludedReservation.Value);
        var priorAttempts = await attempts.Where(item => item.GenerationJobId == job.Id).ToListAsync(cancellationToken);
        var snapshot = new GenerationBudgetSnapshot(
            priorAttempts.Count(item => item.Status != GenerationProviderAttemptStatus.Rejected),
            priorAttempts.Where(item => item.EstimatedProviderCostKnown && item.ResultClassification != MovieNotSubmitted).Sum(item => item.EstimatedProviderCostUsd ?? 0m),
            await ScopeCostAsync(attempts.Where(item => item.GenerationJob.WorkspaceId == job.WorkspaceId), cancellationToken, excludedReservation.HasValue),
            await ScopeCostAsync(attempts.Where(item => item.GenerationJob.CreatedByUserId == job.CreatedByUserId), cancellationToken, excludedReservation.HasValue),
            excludedReservation.HasValue && settings.ProjectEstimatedCostCeilingUsd.HasValue && job.ProjectId.HasValue
                ? await ScopeCostAsync(attempts.Where(item => item.GenerationJob.ProjectId == job.ProjectId
                    && item.GenerationJob.WorkspaceId == job.WorkspaceId), cancellationToken, includeOverruns: true)
                : 0m);
        var decision = GenerationBudgetGuardrail.Evaluate(estimate, snapshot, settings);
        if (!decision.Allowed)
        {
            logger.LogWarning("Generation provider attempt rejected by budget guardrail. JobId={JobId}; Code={Code}", job.Id, decision.RejectionCode);
            throw new GenerationBudgetRejectedException(decision.RejectionCode!, decision.RejectionMessage!);
        }

        return snapshot;
    }

    public async Task CompleteAttemptAsync(GenerationProviderAttempt attempt, decimal? actualProviderCostUsd, bool actualCostKnown, GenerationProviderAttemptStatus status, string? failureCode = null, CancellationToken cancellationToken = default)
    {
        if (attempt.Status is GenerationProviderAttemptStatus.Succeeded or GenerationProviderAttemptStatus.Failed or GenerationProviderAttemptStatus.Cancelled) return;
        attempt.Status = status;
        attempt.ActualProviderCostUsd = actualCostKnown ? actualProviderCostUsd : null;
        attempt.ActualProviderCostKnown = actualCostKnown && actualProviderCostUsd.HasValue;
        attempt.FailureCode = failureCode;
        attempt.ResultClassification = status.ToString();
        attempt.RateLimited = HasFailureToken(failureCode, "RATE_LIMIT");
        attempt.TimedOut = HasFailureToken(failureCode, "TIMEOUT") || HasFailureToken(failureCode, "TIMED_OUT");
        attempt.QualityControlRejected = HasFailureToken(failureCode, "QUALITY")
            || HasFailureToken(failureCode, "OUTPUT_INVALID")
            || HasFailureToken(failureCode, "CITATION_VALIDATION");
        attempt.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static bool HasFailureToken(string? value, string token) =>
        value?.Contains(token, StringComparison.OrdinalIgnoreCase) == true;

    private async Task<decimal> ScopeCostAsync(IQueryable<GenerationProviderAttempt> attempts, CancellationToken cancellationToken, bool includeOverruns = false)
    {
        attempts = attempts.Where(row => row.ResultClassification != MovieNotSubmitted);
        var standard = attempts.Where(attempt => !(attempt.GenerationJob.JobType == GenerationJobTypes.PresentationGenerate
                && attempt.GenerationJob.Status == GenerationJobStatus.Cancelled && attempt.Status == GenerationProviderAttemptStatus.Cancelled));
        var estimates = standard.Where(row => row.EstimatedProviderCostKnown).Select(row => row.EstimatedProviderCostUsd ?? 0m);
        if (includeOverruns)
            estimates = standard.Select(row => row.ActualProviderCostKnown && row.Currency == UsageCurrencies.Usd
                    && row.ActualProviderCostUsd >= 0m
                    && (!row.EstimatedProviderCostKnown || row.EstimatedProviderCostUsd == null || row.ActualProviderCostUsd > row.EstimatedProviderCostUsd)
                ? row.ActualProviderCostUsd!.Value : row.EstimatedProviderCostKnown ? row.EstimatedProviderCostUsd ?? 0m : 0m);
        // Replace the cancelled attempt's reservation estimate with its reported actual at most once.
        var amounts = estimates.Concat(CancelledPresentationSpend.ReportedUsd(attempts));
        if (db.Database.IsNpgsql())
            return await amounts.SumAsync(cancellationToken);

        // SQLite has no exact decimal aggregate.
        var total = 0m;
        await foreach (var amount in amounts.AsAsyncEnumerable().WithCancellation(cancellationToken))
            total += amount;
        return total;
    }
}

public sealed class GenerationBudgetRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
