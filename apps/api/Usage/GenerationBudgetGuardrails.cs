using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Taslim.Api.Music;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Documents;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Npgsql;

namespace Taslim.Api.Usage;

public sealed class GenerationBudgetOptions
{
    public bool Enabled { get; set; }
    public bool RequireVerifiedProviderCostForPublication { get; set; }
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
    // Existing optional implementations remain source-compatible; the production service
    // opts into the configured shared-cap receipt contract.
    bool TracksProviderReceipts(GenerationJob job) => false;
    bool RequiresVerifiedProviderCostForPublication => false;
    Task<GenerationProviderAttempt> BeginAttemptAsync(GenerationJob job, string provider, string? model, GenerationCostEstimate estimate, CancellationToken cancellationToken = default);
    Task RecordReportedCostAsync(GenerationJob job, GenerationProviderAttempt attempt, decimal reportedUsd, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task RevalidateReservedAttemptAsync(GenerationJob job, GenerationProviderAttempt original, GenerationCostEstimate estimate,
        CancellationToken cancellationToken = default) =>
        throw new GenerationBudgetRejectedException("COST_ESTIMATE_UNKNOWN", "The existing provider reservation could not be revalidated.");
    Task CompleteAttemptAsync(GenerationProviderAttempt attempt, decimal? actualProviderCostUsd, bool actualCostKnown, GenerationProviderAttemptStatus status, string? failureCode = null, CancellationToken cancellationToken = default);

    Task<VerifiedProviderSpendReceipt?> VerifyProviderSpendReceiptAsync(
        GenerationJob job,
        GenerationProviderAttempt attempt,
        AiUsageMetadata? adapterUsage,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<VerifiedProviderSpendReceipt?>(null);

    Task<bool> FinalizeWithVerifiedProviderSpendReceiptAsync(
        GenerationProviderAttempt attempt,
        VerifiedProviderSpendReceipt receipt,
        GenerationProviderAttemptStatus status,
        string? failureCode = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

public sealed class GenerationAttemptStartRejectedException(Guid jobId)
    : Exception("The generation claim is no longer current.")
{
    public Guid JobId { get; } = jobId;
}

public sealed class GenerationBudgetService(
    TaslimDbContext db,
    IOptions<GenerationBudgetOptions> options,
    ILogger<GenerationBudgetService> logger,
    IMusicOwnerMarginService? musicOwnerMargin = null,
    IEnumerable<IMusicGenerationProvider>? musicProviders = null,
    IOptions<MusicGenerationOptions>? musicOptions = null,
    IEnumerable<IProviderSpendReceiptVerifier>? receiptVerifiers = null,
    IProviderAccountScopeResolver? accountScopeResolver = null,
    IOptions<DocumentGenerationOptions>? documentOptions = null,
    IOptions<MovieSoundOptions>? movieSoundOptions = null) : IGenerationBudgetService
{
    internal const string MovieNotSubmitted = "MovieNotSubmitted";
    private readonly GenerationBudgetOptions settings = options.Value;
    private readonly IProviderSpendReceiptVerifier[] registeredReceiptVerifiers = receiptVerifiers?.ToArray() ?? [];
    private readonly bool documentStudioEnabled = documentOptions?.Value.Enabled ?? true;
    private readonly bool movieSoundEnabled = movieSoundOptions?.Value.Enabled ?? true;

    private bool HasUserCeiling => settings.UserInternalSafetyCeilingUsd.HasValue || settings.UserEstimatedCostCeilingUsd.HasValue;
    private bool HasSharedCeiling => settings.WorkspaceInternalSafetyCeilingUsd.HasValue || HasUserCeiling;
    private bool UsesProjectCap(GenerationJob job) => settings.Enabled && settings.ProjectEstimatedCostCeilingUsd.HasValue && job.ProjectId.HasValue;
    public bool TracksProviderReceipts(GenerationJob job) => UsesProjectCap(job) || (settings.Enabled && HasSharedCeiling);
    public bool RequiresVerifiedProviderCostForPublication => settings.RequireVerifiedProviderCostForPublication;

    public async Task<GenerationProviderAttempt> BeginAttemptAsync(GenerationJob job, string provider, string? model, GenerationCostEstimate estimate, CancellationToken cancellationToken = default)
    {
        var musicProviderBound = false;
        if (string.Equals(job.JobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase))
        {
            // The worker may pass the placeholder "selected" when the job has no provider yet.
            // Classify the same configured provider the Music handler will actually invoke.
            // Missing configuration and unknown registrations are treated as billable.
            var selectedProvider = musicOptions?.Value.ProviderKey;
            var selected = musicProviders?.FirstOrDefault(item =>
                string.Equals(item.Key, selectedProvider, StringComparison.OrdinalIgnoreCase));
            if (selected is not INonBillableMusicGenerationProvider)
            {
                if (musicOwnerMargin is null)
                    throw new GenerationBudgetRejectedException(
                        "MUSIC_MARGIN_POLICY_UNAVAILABLE",
                        "Paid Music dispatch is unavailable because the owner-margin policy is not configured.");

                await musicOwnerMargin.EnsurePaidDispatchAllowedAsync(selectedProvider, job.Id, cancellationToken);
            }

            if (selected is not null)
            {
                // Recovery must reconcile against the actual selected adapter, even if the
                // incoming job row contains an old provider or the worker uses a placeholder.
                provider = selected.Key;
                musicProviderBound = true;
            }
        }

        // Recovery uses this same durable row as its serialization point. Lock and validate
        // the claim before reading attempt counts, then keep the transaction open until the
        // Started receipt is durable so recovery can never observe a false empty window.
        await using var attemptStart = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var activeClaim = await db.GenerationJobs
            .Where(item => item.Id == job.Id
                && item.Status == GenerationJobStatus.Running
                && item.ConcurrencyToken == job.ConcurrencyToken
                && !item.CancellationRequested)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ConcurrencyToken, item => item.ConcurrencyToken), cancellationToken);
        if (activeClaim == 0)
        {
            if (attemptStart is not null) await attemptStart.RollbackAsync(cancellationToken);
            throw new GenerationAttemptStartRejectedException(job.Id);
        }

        await AcquireSpendingScopeLocksAsync(job, cancellationToken);
        var providerFreeSystemTest = string.Equals(job.JobType, GenerationJobTypes.SystemTest, StringComparison.OrdinalIgnoreCase);
        var disabledDocumentJob = string.Equals(job.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase)
            && !documentStudioEnabled;
        var disabledMovieSoundJob = string.Equals(job.JobType, GenerationJobTypes.MovieSoundGenerate, StringComparison.OrdinalIgnoreCase)
            && !movieSoundEnabled;
        var providerFreePreDispatch = providerFreeSystemTest || disabledDocumentJob || disabledMovieSoundJob;
        var reservation = providerFreePreDispatch
            ? null
            : await db.UsageTransactions.AsNoTracking().SingleOrDefaultAsync(item =>
                item.GenerationJobId == job.Id
                && item.WorkspaceId == job.WorkspaceId
                && item.UserId == job.CreatedByUserId
                && item.ProjectId == job.ProjectId
                && item.RequestId == $"generation:{job.Id:N}"
                && item.Feature == GenerationJobUsageFeatureMapper.ForJobType(job.JobType), cancellationToken);
        if (!providerFreePreDispatch && (reservation is null
            || reservation.Status != UsageTransactionStatus.Pending
            || !reservation.ReservedAt.HasValue
            || !reservation.EstimatedProviderCostUsd.HasValue
            || reservation.EstimatedProviderCostUsd.Value < 0m
            || reservation.Currency != UsageCurrencies.Usd
            || reservation.ChargedUnit != UsageChargeUnit.Usd
            || reservation.ProviderCostKnown
            || reservation.ProviderCostUsd != 0m
            || reservation.ChargedAmount != 0m
            || reservation.ReversedAmount != 0m
            || reservation.IsBillable))
            throw MissingReservation(job.Id);

        var reservedCostUsd = providerFreePreDispatch ? 0m : reservation?.EstimatedProviderCostUsd ?? 0m;
        if (!providerFreePreDispatch
            && string.Equals(job.JobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase)
            && (!estimate.IsKnown
                || estimate.AmountUsd is not { } musicQuoteUsd
                || musicQuoteUsd <= 0m
                || !string.Equals(estimate.Currency, UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase)))
            throw new GenerationBudgetRejectedException(
                GenerationJobErrorCodes.MusicPricingUnavailable,
                "The configured music provider has no valid USD cost estimate.");

        if (!providerFreePreDispatch && ((estimate.IsKnown
                && (!estimate.AmountUsd.HasValue
                    || !string.Equals(estimate.Currency, UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase)))
            || (job.EstimatedProviderCostKnown == true
                && (!job.EstimatedProviderCostUsd.HasValue || job.EstimatedProviderCostUsd.Value > reservedCostUsd))
            || (estimate.IsKnown && estimate.AmountUsd is { } requestedCostUsd && requestedCostUsd > reservedCostUsd))
            || (providerFreeSystemTest && (reservedCostUsd != 0m || estimate.AmountUsd.GetValueOrDefault() != 0m)))
            throw MissingReservation(job.Id);
        // Budget admission and every later exposure calculation use the durable amount
        // held for this job, not adapter-reported usage or a smaller transient estimate.
        var reservedEstimate = providerFreePreDispatch
            ? new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, null, null, "provider-free-pre-dispatch", [])
            : estimate with
            {
                IsKnown = estimate.IsKnown,
                AmountUsd = reservedCostUsd,
                Currency = UsageCurrencies.Usd,
            };

        var priorAttempts = await db.GenerationProviderAttempts.AsNoTracking().Where(item => item.GenerationJobId == job.Id).ToListAsync(cancellationToken);
        var isMusicJob = string.Equals(job.JobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase);
        if (priorAttempts.Any(item => isMusicJob
                ? !IsSafeForNextMusicAttempt(item, isMusic: true)
                : !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item)
                    && (item.Status == GenerationProviderAttemptStatus.NotDispatched
                        || !ProviderSpendReceiptValidation.IsPersistedAndValid(item))))
        {
            if (attemptStart is not null) await attemptStart.RollbackAsync(cancellationToken);
            throw new GenerationBudgetRejectedException(
                GenerationJobErrorCodes.ProviderSpendReceiptRequired,
                "A matching provider receipt proving final cost or no spend is unavailable. The reservation remains held and this job cannot start another provider attempt.");
        }
        if (isMusicJob && job.RetryOfJobId.HasValue)
            await EnsureMusicRetryLineageSafeAsync(job, cancellationToken);
        var nextAttemptNumber = priorAttempts.Count == 0 ? 1 : priorAttempts.Max(item => item.AttemptNumber) + 1;
        var billablePriorAttempts = priorAttempts
            .Where(item => !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item)).ToArray();
        var cumulativeProviderCost = billablePriorAttempts.Sum(item => ProviderSpendReceiptValidation.IsPersistedAndValid(item)
            ? item.ActualProviderCostUsd.GetValueOrDefault()
            : item.EstimatedProviderCostKnown ? item.EstimatedProviderCostUsd.GetValueOrDefault() : 0m);
        var snapshot = new GenerationBudgetSnapshot(
            billablePriorAttempts.Length,
            cumulativeProviderCost,
            await ScopeCostWithPendingReservationsAsync(
                db.GenerationProviderAttempts.Where(item => item.GenerationJob.WorkspaceId == job.WorkspaceId),
                db.UsageTransactions.Where(item => item.WorkspaceId == job.WorkspaceId), job.Id,
                settings.Enabled && settings.WorkspaceInternalSafetyCeilingUsd.HasValue, cancellationToken),
            await ScopeCostWithPendingReservationsAsync(
                db.GenerationProviderAttempts.Where(item => item.GenerationJob.CreatedByUserId == job.CreatedByUserId),
                db.UsageTransactions.Where(item => item.UserId == job.CreatedByUserId), job.Id,
                settings.Enabled && HasUserCeiling, cancellationToken),
            job.ProjectId.HasValue
                ? await ScopeCostWithPendingReservationsAsync(
                    db.GenerationProviderAttempts.Where(item => item.GenerationJob.ProjectId == job.ProjectId.Value),
                    db.UsageTransactions.Where(item => item.ProjectId == job.ProjectId.Value), job.Id,
                    UsesProjectCap(job), cancellationToken)
                : 0m);
        var decision = providerFreePreDispatch
            ? GenerationBudgetDecision.Allow()
            : GenerationBudgetGuardrail.Evaluate(reservedEstimate, snapshot, settings);
        if (!decision.Allowed)
        {
            logger.LogWarning("Generation provider attempt rejected by budget guardrail. JobId={JobId}; Code={Code}", job.Id, decision.RejectionCode);
            throw new GenerationBudgetRejectedException(decision.RejectionCode!, decision.RejectionMessage!);
        }

        var normalizedProvider = string.IsNullOrWhiteSpace(provider) ? "unknown" : provider.Trim();
        string? accountScopeKey;
        int verifierCount;
        try
        {
            accountScopeKey = accountScopeResolver?.ResolveAccountScopeKey(normalizedProvider, job.WorkspaceId);
            verifierCount = registeredReceiptVerifiers.Count(item => item.CanVerify(normalizedProvider));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Provider spend verifier/account-scope discovery failed closed; provider dispatch is disabled. JobId={JobId}; Provider={Provider}",
                job.Id, normalizedProvider);
            throw ProviderReceiptVerifierUnavailable(normalizedProvider);
        }

        if (string.IsNullOrWhiteSpace(accountScopeKey) || accountScopeKey.Length > 180 || accountScopeKey.Any(char.IsControl))
            accountScopeKey = null;
        var canVerifySpend = accountScopeKey is not null && verifierCount == 1;
        var hasPossiblyDispatchedPriorAttempt = priorAttempts.Any(item =>
            !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item));
        if (settings.RequireVerifiedProviderCostForPublication && !canVerifySpend)
            throw ProviderReceiptVerifierUnavailable(normalizedProvider);
        if (verifierCount > 1 || (!canVerifySpend && hasPossiblyDispatchedPriorAttempt))
            throw ProviderReceiptVerifierUnavailable(normalizedProvider);
        if (!canVerifySpend)
            logger.LogWarning("First provider dispatch is proceeding under a durable reservation without receipt verification. Any resulting spend remains held and a second paid attempt is blocked until matching proof is available. JobId={JobId}; Provider={Provider}",
                job.Id, normalizedProvider);

        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = job.Id,
            JobConcurrencyToken = job.ConcurrencyToken,
            IdempotencyKey = $"generation:{job.Id:N}:attempt:{nextAttemptNumber}",
            Capability = job.JobType,
            AttemptNumber = nextAttemptNumber,
            Provider = normalizedProvider,
            Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            ProviderAccountKey = accountScopeKey,
            Status = GenerationProviderAttemptStatus.Started,
            ResultClassification = "Started",
            EstimatedProviderCostUsd = reservedCostUsd,
            EstimatedProviderCostKnown = true,
            CostEstimateJson = reservation?.CostEstimateJson ?? reservedEstimate.ToJson(),
            SafeMetadataJson = string.Equals(job.JobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase)
                ? (musicProviderBound
                    ? "{\"musicDispatchProtocol\":\"durable_marker_v1\",\"musicProviderBound\":true}"
                    : "{\"musicDispatchProtocol\":\"durable_marker_v1\"}")
                : null,
            PricingVersion = estimate.PricingVersion,
            Currency = UsageCurrencies.Usd,
            FinalizationKey = $"generation:{job.Id:N}:attempt:{nextAttemptNumber}",
            StartedAt = DateTime.UtcNow,
        };
        db.GenerationProviderAttempts.Add(attempt);
        await db.SaveChangesAsync(cancellationToken);
        if (attemptStart is not null) await attemptStart.CommitAsync(cancellationToken);
        return attempt;
    }

    private async Task EnsureMusicRetryLineageSafeAsync(GenerationJob job, CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid> { job.Id };
        var parentId = job.RetryOfJobId;
        while (parentId.HasValue)
        {
            if (!visited.Add(parentId.Value))
                throw MusicRetryEvidenceRequired();

            var parent = await db.GenerationJobs.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == parentId.Value, cancellationToken);
            if (parent is null
                || !string.Equals(parent.JobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase))
                throw MusicRetryEvidenceRequired();

            var attempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == parent.Id)
                .OrderBy(item => item.AttemptNumber)
                .ToListAsync(cancellationToken);
            if (attempts.Count == 0 || attempts.Any(item => !IsSafeForNextMusicAttempt(item, isMusic: true)))
                throw MusicRetryEvidenceRequired();

            parentId = parent.RetryOfJobId;
        }
    }

    private static bool IsSafeForNextMusicAttempt(GenerationProviderAttempt attempt, bool isMusic)
    {
        if (attempt.Status == GenerationProviderAttemptStatus.NotDispatched)
            return ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt)
                && (!isMusic || HasMusicDispatchProtocol(attempt.SafeMetadataJson));

        if (!ProviderSpendReceiptValidation.IsPersistedAndValid(attempt))
            return false;

        return !isMusic || string.Equals(
            attempt.ProviderSpendReceiptKind,
            ProviderSpendReceiptKind.ExplicitNoSpend.ToString(),
            StringComparison.Ordinal);
    }

    private static bool HasMusicDispatchProtocol(string? safeMetadataJson)
    {
        if (string.IsNullOrWhiteSpace(safeMetadataJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(safeMetadataJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("musicDispatchProtocol", out var protocol)
                && protocol.ValueKind == JsonValueKind.String
                && string.Equals(protocol.GetString(), "durable_marker_v1", StringComparison.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    private static GenerationBudgetRejectedException MusicRetryEvidenceRequired() => new(
        GenerationJobErrorCodes.ProviderSpendReceiptRequired,
        "Music can be retried only after a durable NotDispatched result or a matching authenticated ExplicitNoSpend receipt; missing attempt evidence or a FinalCost receipt does not authorize another paid attempt.");


    public async Task RevalidateReservedAttemptAsync(GenerationJob job, GenerationProviderAttempt original,
        GenerationCostEstimate estimate, CancellationToken cancellationToken = default)
    {
        if (original.GenerationJobId != job.Id || original.Status != GenerationProviderAttemptStatus.Started
            || !original.EstimatedProviderCostKnown || !estimate.IsKnown
            || !estimate.AmountUsd.HasValue || estimate.AmountUsd.Value < 0m
            || !string.Equals(estimate.Currency?.Trim(), UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase)
            || estimate.AmountUsd != original.EstimatedProviderCostUsd)
            throw new GenerationBudgetRejectedException("COST_ESTIMATE_UNKNOWN", "The existing provider reservation could not be revalidated.");

        await using var revalidation = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var activeClaim = await db.GenerationJobs
            .Where(item => item.Id == job.Id && item.Status == GenerationJobStatus.Running
                && item.ConcurrencyToken == job.ConcurrencyToken && item.ClaimExpiresAt > DateTime.UtcNow
                && !item.CancellationRequested)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ConcurrencyToken, item => item.ConcurrencyToken), cancellationToken);
        if (activeClaim == 0) throw new GenerationAttemptStartRejectedException(job.Id);

        await AcquireSpendingScopeLocksAsync(job, cancellationToken);
        var reservation = await db.UsageTransactions.AsNoTracking().SingleOrDefaultAsync(item =>
            item.GenerationJobId == job.Id
            && item.WorkspaceId == job.WorkspaceId
            && item.UserId == job.CreatedByUserId
            && item.ProjectId == job.ProjectId
            && item.RequestId == $"generation:{job.Id:N}"
            && item.Feature == GenerationJobUsageFeatureMapper.ForJobType(job.JobType), cancellationToken);
        if (reservation is null
            || reservation.Status != UsageTransactionStatus.Pending
            || !reservation.ReservedAt.HasValue
            || !reservation.EstimatedProviderCostUsd.HasValue
            || reservation.EstimatedProviderCostUsd.Value < 0m
            || reservation.Currency != UsageCurrencies.Usd
            || reservation.ChargedUnit != UsageChargeUnit.Usd
            || reservation.ProviderCostKnown
            || reservation.ProviderCostUsd != 0m
            || reservation.ChargedAmount != 0m
            || reservation.ReversedAmount != 0m
            || reservation.IsBillable
            || reservation.EstimatedProviderCostUsd.Value != original.EstimatedProviderCostUsd
            || job.EstimatedProviderCostKnown != true
            || job.EstimatedProviderCostUsd != original.EstimatedProviderCostUsd)
            throw MissingReservation(job.Id);

        await EvaluateAttemptAsync(job, estimate, original.Id, cancellationToken);
        if (revalidation is not null) await revalidation.CommitAsync(cancellationToken);
    }

    private async Task<GenerationBudgetSnapshot> EvaluateAttemptAsync(GenerationJob job, GenerationCostEstimate estimate,
        Guid? excludedReservation, CancellationToken cancellationToken)
    {
        var attempts = db.GenerationProviderAttempts.AsNoTracking();
        if (excludedReservation.HasValue)
            attempts = attempts.Where(row => row.GenerationJobId != job.Id || row.Id != excludedReservation.Value);
        var priorAttempts = await attempts.Where(item => item.GenerationJobId == job.Id).ToListAsync(cancellationToken);
        var billablePriorAttempts = priorAttempts.Where(item =>
            !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(item)).ToArray();
        if (billablePriorAttempts.Any(item => item.Status == GenerationProviderAttemptStatus.NotDispatched
                || !ProviderSpendReceiptValidation.IsPersistedAndValid(item)))
            throw new GenerationBudgetRejectedException(GenerationJobErrorCodes.ProviderSpendReceiptRequired,
                "A matching receipt is required before resuming this reserved provider attempt.");
        var snapshot = new GenerationBudgetSnapshot(
            billablePriorAttempts.Length,
            billablePriorAttempts.Sum(item => ProviderSpendReceiptValidation.IsPersistedAndValid(item)
                ? item.ActualProviderCostUsd.GetValueOrDefault()
                : item.EstimatedProviderCostKnown ? item.EstimatedProviderCostUsd.GetValueOrDefault() : 0m),
            await ScopeCostWithPendingReservationsAsync(
                attempts.Where(item => item.GenerationJob.WorkspaceId == job.WorkspaceId),
                db.UsageTransactions.Where(item => item.WorkspaceId == job.WorkspaceId), job.Id, settings.Enabled && settings.WorkspaceInternalSafetyCeilingUsd.HasValue, cancellationToken),
            await ScopeCostWithPendingReservationsAsync(
                attempts.Where(item => item.GenerationJob.CreatedByUserId == job.CreatedByUserId),
                db.UsageTransactions.Where(item => item.UserId == job.CreatedByUserId), job.Id, settings.Enabled && HasUserCeiling, cancellationToken),
            excludedReservation.HasValue && settings.ProjectEstimatedCostCeilingUsd.HasValue && job.ProjectId.HasValue
                ? await ScopeCostWithPendingReservationsAsync(
                    attempts.Where(item => item.GenerationJob.ProjectId == job.ProjectId.Value
                        && item.GenerationJob.WorkspaceId == job.WorkspaceId),
                    db.UsageTransactions.Where(item => item.ProjectId == job.ProjectId.Value
                        && item.WorkspaceId == job.WorkspaceId), job.Id, UsesProjectCap(job), cancellationToken, includeOverruns: true)
                : 0m);
        var decision = GenerationBudgetGuardrail.Evaluate(estimate, snapshot, settings);
        if (!decision.Allowed)
        {
            logger.LogWarning("Generation provider attempt rejected by budget guardrail. JobId={JobId}; Code={Code}", job.Id, decision.RejectionCode);
            throw new GenerationBudgetRejectedException(decision.RejectionCode!, decision.RejectionMessage!);
        }

        return snapshot;
    }

    public async Task RecordReportedCostAsync(
        GenerationJob job,
        GenerationProviderAttempt attempt,
        decimal reportedUsd,
        CancellationToken cancellationToken = default)
    {
        var recordsCancelledProviderSpend = string.Equals(job.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase)
            || string.Equals(job.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase);
        if ((!TracksProviderReceipts(job) && !recordsCancelledProviderSpend) || reportedUsd < 0m)
            return;

        await using var admissionTransaction = await BeginAdmissionTransactionAsync(
            job.ProjectId, job.WorkspaceId, job.CreatedByUserId, cancellationToken);
        var now = DateTime.UtcNow;
        // Adapter-reported cost is diagnostic/cancellation metadata only: this write never
        // sets receipt-verification fields and shared-cap readers ignore it without proof.
        var recorded = await db.GenerationProviderAttempts
            .Where(row => row.Id == attempt.Id && row.GenerationJobId == job.Id
                && row.JobConcurrencyToken == job.ConcurrencyToken
                && row.GenerationJob.ProjectId == job.ProjectId
                && row.GenerationJob.WorkspaceId == job.WorkspaceId
                && row.GenerationJob.CreatedByUserId == job.CreatedByUserId
                && row.GenerationJob.JobType == job.JobType
                && !row.ProviderSpendReceiptVerified
                && (row.Status == GenerationProviderAttemptStatus.Started
                    || (recordsCancelledProviderSpend && row.Status == GenerationProviderAttemptStatus.Cancelled))
                && (!row.ActualProviderCostKnown || !row.ActualProviderCostUsd.HasValue
                    || row.ActualProviderCostUsd < 0m || row.Currency != UsageCurrencies.Usd)
                && (row.GenerationJob.JobType != GenerationJobTypes.PresentationGenerate
                    || (row.GenerationJob.Status == GenerationJobStatus.Running
                        && row.GenerationJob.ConcurrencyToken == row.JobConcurrencyToken
                        && row.GenerationJob.ClaimExpiresAt > now)))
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
        if (admissionTransaction is not null)
            await admissionTransaction.CommitAsync(cancellationToken);
    }

    private async Task AcquireSpendingScopeLocksAsync(GenerationJob job, CancellationToken cancellationToken) =>
        await LockSpendingScopeRowsAsync(job.ProjectId, job.WorkspaceId, job.CreatedByUserId, cancellationToken);

    private async Task<IDbContextTransaction?> BeginAdmissionTransactionAsync(
        Guid? projectId,
        Guid workspaceId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var lockUser = settings.Enabled && HasUserCeiling;
        var lockWorkspace = settings.Enabled && settings.WorkspaceInternalSafetyCeilingUsd.HasValue;
        var lockProject = settings.Enabled && settings.ProjectEstimatedCostCeilingUsd.HasValue && projectId.HasValue;
        if (!lockUser && !lockWorkspace && !lockProject) return null;

        var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            await LockSpendingScopeRowsAsync(projectId, workspaceId, userId, cancellationToken);
            return transaction;
        }
        catch
        {
            if (transaction is not null) await transaction.DisposeAsync();
            throw;
        }
    }

    private async Task LockSpendingScopeRowsAsync(
        Guid? projectId,
        Guid workspaceId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        if (!settings.Enabled) return;

        // Match CreateAsync and UsageCostControl: user, then workspace, then project.
        // Row locks work across replicas and serialize durable reservations and receipt settlement.
        if (HasUserCeiling)
        {
            var locked = await db.Users.Where(user => user.Id == userId)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.UpdatedAt, user => user.UpdatedAt), cancellationToken);
            if (locked != 1) throw new InvalidOperationException("The generation budget user could not be locked.");
        }
        if (settings.WorkspaceInternalSafetyCeilingUsd.HasValue)
        {
            var locked = await db.Workspaces.Where(workspace => workspace.Id == workspaceId)
                .ExecuteUpdateAsync(update => update.SetProperty(workspace => workspace.UpdatedAt, workspace => workspace.UpdatedAt), cancellationToken);
            if (locked != 1) throw new InvalidOperationException("The generation budget workspace could not be locked.");
        }
        if (settings.ProjectEstimatedCostCeilingUsd.HasValue && projectId.HasValue)
        {
            var locked = await db.Projects.Where(project => project.Id == projectId && project.WorkspaceId == workspaceId)
                .ExecuteUpdateAsync(update => update.SetProperty(project => project.UpdatedAt, project => project.UpdatedAt), cancellationToken);
            if (locked != 1) throw new InvalidOperationException("The generation budget project could not be locked.");
        }
    }

    private static GenerationBudgetRejectedException MissingReservation(Guid jobId) => new(
        "GENERATION_RESERVATION_REQUIRED",
        $"Generation job '{jobId}' has no valid durable USD reservation covering its provider attempt.");

    public async Task<VerifiedProviderSpendReceipt?> VerifyProviderSpendReceiptAsync(
        GenerationJob job,
        GenerationProviderAttempt attempt,
        AiUsageMetadata? adapterUsage,
        CancellationToken cancellationToken = default)
    {
        var terminalRecovery = job.Status is GenerationJobStatus.Failed or GenerationJobStatus.Cancelled;
        if (job.Id != attempt.GenerationJobId
            || (job.ConcurrencyToken != attempt.JobConcurrencyToken && !terminalRecovery)
            || ProviderSpendReceiptValidation.IsPersistedAndValid(attempt)
            || string.IsNullOrWhiteSpace(attempt.ProviderAccountKey))
            return null;

        try
        {
            var verifiers = registeredReceiptVerifiers.Where(item => item.CanVerify(attempt.Provider)).Take(2).ToArray();
            if (verifiers.Length != 1) return null;

            var verified = await verifiers[0].VerifyAsync(new ProviderSpendReceiptVerificationRequest(
                job.Id,
                attempt.JobConcurrencyToken,
                attempt.Id,
                attempt.Provider,
                attempt.ProviderAccountKey,
                attempt.ProviderExecutionId,
                attempt.IdempotencyKey,
                adapterUsage), cancellationToken);
            if (verified is null || !ProviderSpendReceiptValidation.Matches(attempt, verified))
            {
                logger.LogWarning("Provider spend evidence did not match the active opaque attempt/account/currency scope; the reservation remains held. JobId={JobId}; AttemptId={AttemptId}; Provider={Provider}",
                    job.Id, attempt.Id, attempt.Provider);
                return null;
            }

            var alreadyUsed = await db.GenerationProviderAttempts.AsNoTracking().AnyAsync(item =>
                item.Id != attempt.Id
                && item.Provider == verified.ProviderKey
                && item.ProviderAccountKey == verified.ProviderAccountKey
                && item.ProviderSpendReceiptId == verified.ReceiptId,
                cancellationToken);
            return alreadyUsed ? null : verified;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Provider spend receipt verification failed closed. JobId={JobId}; AttemptId={AttemptId}; Provider={Provider}",
                job.Id, attempt.Id, attempt.Provider);
            return null;
        }
    }

    public async Task<bool> FinalizeWithVerifiedProviderSpendReceiptAsync(
        GenerationProviderAttempt attempt,
        VerifiedProviderSpendReceipt receipt,
        GenerationProviderAttemptStatus status,
        string? failureCode = null,
        CancellationToken cancellationToken = default)
    {
        if (status == GenerationProviderAttemptStatus.NotDispatched
            || !ProviderSpendReceiptValidation.Matches(attempt, receipt))
            return false;

        var scope = await db.GenerationJobs.AsNoTracking().Where(job => job.Id == attempt.GenerationJobId)
            .Select(job => new { job.ProjectId, job.WorkspaceId, job.CreatedByUserId })
            .SingleOrDefaultAsync(cancellationToken);
        if (scope is null) return false;
        await using var admissionTransaction = await BeginAdmissionTransactionAsync(
            scope.ProjectId, scope.WorkspaceId, scope.CreatedByUserId, cancellationToken);

        var durable = await db.GenerationProviderAttempts.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == attempt.Id, cancellationToken);
        if (durable is null || !ProviderSpendReceiptValidation.Matches(durable, receipt)) return false;
        var receiptAlreadyBound = ProviderSpendReceiptValidation.IsPersistedAndValid(durable);
        if (receiptAlreadyBound)
        {
            if (!ProviderSpendReceiptValidation.PersistedReceiptMatches(durable, receipt)) return false;
            if (durable.Status != GenerationProviderAttemptStatus.Started || status == GenerationProviderAttemptStatus.Started)
                return true;
        }
        if (ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(durable)) return false;

        var receiptAlreadyUsed = await db.GenerationProviderAttempts.AsNoTracking().AnyAsync(item =>
            item.Id != durable.Id
            && item.Provider == receipt.ProviderKey
            && item.ProviderAccountKey == receipt.ProviderAccountKey
            && item.ProviderSpendReceiptId == receipt.ReceiptId,
            cancellationToken);
        if (receiptAlreadyUsed) return false;

        var finalStatus = status != GenerationProviderAttemptStatus.Started
            && durable.Status is (GenerationProviderAttemptStatus.Started or GenerationProviderAttemptStatus.SpendPending)
            ? status
            : durable.Status;
        var now = DateTime.UtcNow;
        var verifiedAt = receiptAlreadyBound ? durable.ProviderSpendReceiptVerifiedAt!.Value : now;
        var finalFailureCode = failureCode ?? durable.FailureCode;
        var transaction = db.Database.IsNpgsql() ? db.Database.CurrentTransaction : null;
        var savepoint = $"provider_receipt_{durable.Id:N}";
        if (transaction is not null)
            await transaction.CreateSavepointAsync(savepoint, cancellationToken);
        int affectedRows;
        try
        {
            affectedRows = await db.GenerationProviderAttempts
                .Where(item => item.Id == durable.Id
                    && item.Status == durable.Status
                    && item.ProviderSpendReceiptVerified == receiptAlreadyBound)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, finalStatus)
                    .SetProperty(item => item.ActualProviderCostUsd, receipt.FinalCostUsd)
                    .SetProperty(item => item.ActualProviderCostKnown, true)
                    .SetProperty(item => item.Currency, UsageCurrencies.Usd)
                    .SetProperty(item => item.ProviderSpendReceiptVerified, true)
                    .SetProperty(item => item.ProviderSpendReceiptId, receipt.ReceiptId)
                    .SetProperty(item => item.ProviderSpendReceiptDigest, receipt.EvidenceDigest.ToUpperInvariant())
                    .SetProperty(item => item.ProviderSpendReceiptKind, receipt.Kind.ToString())
                    .SetProperty(item => item.ProviderSpendReceiptCurrency, receipt.Currency)
                    .SetProperty(item => item.ProviderSpendReceiptSource, receipt.Source.ToString())
                    .SetProperty(item => item.ProviderSpendReceiptVerifiedAt, verifiedAt)
                    .SetProperty(item => item.FailureCode, finalFailureCode)
                    .SetProperty(item => item.ResultClassification, finalStatus.ToString())
                    .SetProperty(item => item.CompletedAt, item => finalStatus == GenerationProviderAttemptStatus.Started
                        ? item.CompletedAt : item.CompletedAt ?? now),
                    cancellationToken);
        }
        catch (Exception exception) when (exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
            or DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } })
        {
            // PostgreSQL aborts the statement's transaction on a duplicate. Restore the
            // caller's transaction so the worker can still persist its pending spend.
            if (transaction is not null)
            {
                await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                await transaction.ReleaseSavepointAsync(savepoint, CancellationToken.None);
            }
            logger.LogWarning("Provider receipt reuse lost a concurrent uniqueness race. AttemptId={AttemptId}; Provider={Provider}",
                durable.Id, durable.Provider);
            return false;
        }
        if (transaction is not null)
            await transaction.ReleaseSavepointAsync(savepoint, cancellationToken);

        if (affectedRows == 0)
        {
            var committed = await db.GenerationProviderAttempts.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == attempt.Id, cancellationToken);
            if (committed is null || !ProviderSpendReceiptValidation.PersistedReceiptMatches(committed, receipt))
                return false;

            // Another writer can bind the same receipt before publication closes. Preserve
            // the original verified cost and allow exactly one terminal transition.
            if (committed.Status == GenerationProviderAttemptStatus.Started && status != GenerationProviderAttemptStatus.Started)
            {
                var finished = await db.GenerationProviderAttempts
                    .Where(row => row.Id == committed.Id && row.Status == GenerationProviderAttemptStatus.Started
                        && row.JobConcurrencyToken == receipt.JobConcurrencyToken
                        && row.ProviderSpendReceiptVerified && row.ProviderSpendReceiptId == receipt.ReceiptId)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(row => row.Status, status)
                        .SetProperty(row => row.ResultClassification, status.ToString())
                        .SetProperty(row => row.FailureCode, failureCode ?? committed.FailureCode)
                        .SetProperty(row => row.CompletedAt, row => row.CompletedAt ?? now), cancellationToken);
                if (finished == 1)
                {
                    attempt.Status = status;
                    attempt.ResultClassification = status.ToString();
                    attempt.FailureCode = failureCode ?? committed.FailureCode;
                    attempt.CompletedAt = committed.CompletedAt ?? now;
                }
                if (admissionTransaction is not null) await admissionTransaction.CommitAsync(cancellationToken);
            }
            return true;
        }

        attempt.Status = finalStatus;
        attempt.ActualProviderCostUsd = receipt.FinalCostUsd;
        attempt.ActualProviderCostKnown = true;
        attempt.Currency = UsageCurrencies.Usd;
        attempt.ProviderSpendReceiptVerified = true;
        attempt.ProviderSpendReceiptId = receipt.ReceiptId;
        attempt.ProviderSpendReceiptDigest = receipt.EvidenceDigest.ToUpperInvariant();
        attempt.ProviderSpendReceiptKind = receipt.Kind.ToString();
        attempt.ProviderSpendReceiptCurrency = receipt.Currency;
        attempt.ProviderSpendReceiptSource = receipt.Source.ToString();
        attempt.ProviderSpendReceiptVerifiedAt = verifiedAt;
        attempt.FailureCode = finalFailureCode;
        attempt.ResultClassification = finalStatus.ToString();
        if (finalStatus != GenerationProviderAttemptStatus.Started) attempt.CompletedAt ??= now;
        await db.SaveChangesAsync(cancellationToken);
        if (admissionTransaction is not null) await admissionTransaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task CompleteAttemptAsync(GenerationProviderAttempt attempt, decimal? actualProviderCostUsd, bool actualCostKnown, GenerationProviderAttemptStatus status, string? failureCode = null, CancellationToken cancellationToken = default)
    {
        var scope = await db.GenerationJobs.AsNoTracking().Where(job => job.Id == attempt.GenerationJobId)
            .Select(job => new { job.ProjectId, job.WorkspaceId, job.CreatedByUserId })
            .SingleOrDefaultAsync(cancellationToken);
        await using var admissionTransaction = scope is null
            ? null
            : await BeginAdmissionTransactionAsync(scope.ProjectId, scope.WorkspaceId, scope.CreatedByUserId, cancellationToken);
        var isMusicAttempt = string.Equals(attempt.Capability, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase);
        var durableAttempt = await db.GenerationProviderAttempts.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == attempt.Id, cancellationToken);
        if (durableAttempt is not null && ProviderSpendReceiptValidation.IsPersistedAndValid(durableAttempt))
        {
            // A receipt finalizer already won. Refresh the tracked instance so a later SaveChanges in
            // this scope cannot overwrite authenticated spend with stale adapter usage or status.
            var entry = db.Entry(attempt);
            if (entry.State != EntityState.Added && entry.State != EntityState.Detached)
                await entry.ReloadAsync(cancellationToken);
            return;
        }

        if (status == GenerationProviderAttemptStatus.NotDispatched
            && durableAttempt is not null
            && !ProviderSpendReceiptValidation.HasCleanNonDispatchEvidenceFields(durableAttempt))
        {
            status = GenerationProviderAttemptStatus.SpendPending;
            failureCode ??= GenerationJobErrorCodes.ProviderSpendReceiptRequired;
        }

        if (isMusicAttempt)
        {
            var provenNotDispatched = status == GenerationProviderAttemptStatus.NotDispatched
                && durableAttempt is { Status: GenerationProviderAttemptStatus.Started }
                && HasMusicDispatchProtocol(durableAttempt.SafeMetadataJson)
                && ProviderSpendReceiptValidation.HasCleanNonDispatchEvidenceFields(durableAttempt);
            if (!provenNotDispatched)
            {
                // Adapter usage, estimated cost and provider IDs are not authenticated settlement.
                // Keep the durable reservation in flight until a verifier persists a receipt.
                status = GenerationProviderAttemptStatus.SpendPending;
                failureCode ??= GenerationJobErrorCodes.ProviderSpendReceiptRequired;
            }
            actualProviderCostUsd = null;
            actualCostKnown = false;
        }

        // The tracked status may reflect a finalization inside an enclosing transaction
        // that later rolled back. Let the durable Started compare-and-set below decide;
        // a zero-row result adopts the actual committed outcome.
        var finalStatus = status;
        var finalActualCost = actualCostKnown ? actualProviderCostUsd : null;
        var finalActualCostKnown = actualCostKnown && actualProviderCostUsd.HasValue;
        var preserveExistingReceiptOnUnknownCancellation = status == GenerationProviderAttemptStatus.Cancelled && !actualCostKnown;
        var finalFailureCode = failureCode;
        var finalClassification = status.ToString();
        var finalRateLimited = HasFailureToken(failureCode, "RATE_LIMIT");
        var finalTimedOut = HasFailureToken(failureCode, "TIMEOUT") || HasFailureToken(failureCode, "TIMED_OUT");
        var finalQualityRejected = HasFailureToken(failureCode, "QUALITY")
            || HasFailureToken(failureCode, "OUTPUT_INVALID")
            || HasFailureToken(failureCode, "CITATION_VALIDATION");
        var finalCompletedAt = DateTime.UtcNow;

        // Atomic compare-and-set against the durable row. The UPDATE only lands while
        // the attempt is still Started, so concurrent finalizers - a late provider
        // success, a resilience-layer failure and a cancellation fence - elect exactly
        // one winner: on PostgreSQL the loser blocks on the row lock, its
        // Status = Started predicate is re-evaluated against the committed row and
        // matches zero rows, so a stale reader can never overwrite the committed
        // terminal status or misattribute the winning finalization's provider cost.
        // The previous read-check-write guarded only on the caller's in-memory copy,
        // which let two contexts that had each observed Started last-write-win the row.
        var affectedRows = await db.GenerationProviderAttempts
            .Where(item => item.Id == attempt.Id && item.Status == GenerationProviderAttemptStatus.Started
                && !item.ProviderSpendReceiptVerified)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, finalStatus)
                .SetProperty(item => item.EstimatedProviderCostUsd, item => finalStatus == GenerationProviderAttemptStatus.NotDispatched ? null : item.EstimatedProviderCostUsd)
                .SetProperty(item => item.EstimatedProviderCostKnown, item => finalStatus == GenerationProviderAttemptStatus.NotDispatched ? false : item.EstimatedProviderCostKnown)
                .SetProperty(item => item.ActualProviderCostUsd, item => preserveExistingReceiptOnUnknownCancellation ? item.ActualProviderCostUsd : finalActualCost)
                .SetProperty(item => item.ActualProviderCostKnown, item => preserveExistingReceiptOnUnknownCancellation ? item.ActualProviderCostKnown : finalActualCostKnown)
                .SetProperty(item => item.FailureCode, finalFailureCode)
                .SetProperty(item => item.ResultClassification, finalClassification)
                .SetProperty(item => item.RateLimited, finalRateLimited)
                .SetProperty(item => item.TimedOut, finalTimedOut)
                .SetProperty(item => item.QualityControlRejected, finalQualityRejected)
                .SetProperty(item => item.CompletedAt, finalCompletedAt),
                cancellationToken);

        if (affectedRows == 1)
        {
            if (preserveExistingReceiptOnUnknownCancellation)
            {
                // The receipt may have been recorded after this scope loaded the attempt.
                // Adopt the durable values before SaveChanges so the stale tracked copy
                // cannot erase spend evidence used by shared-budget admission.
                var committedReceipt = await db.GenerationProviderAttempts
                    .AsNoTracking()
                    .Where(item => item.Id == attempt.Id)
                    .Select(item => new { item.ActualProviderCostUsd, item.ActualProviderCostKnown })
                    .SingleAsync(cancellationToken);
                finalActualCost = committedReceipt.ActualProviderCostUsd;
                finalActualCostKnown = committedReceipt.ActualProviderCostKnown;
            }

            // This finalization is the committed winner; mirror it onto the local copy
            // so the caller and any later flush of this context agree with the database.
            ApplyFinalization(attempt, finalStatus, finalActualCost, finalActualCostKnown, finalFailureCode, finalClassification, finalRateLimited, finalTimedOut, finalQualityRejected, finalCompletedAt);
        }
        else
        {
            // Explicit zero-row behaviour: another finalizer committed a terminal
            // outcome between this context's read and the compare-and-set. Adopt the
            // durable winner so the tracked copy - and the flush below - repeats the
            // committed outcome instead of overwriting it.
            var committed = await db.GenerationProviderAttempts
                .AsNoTracking()
                .Where(item => item.Id == attempt.Id)
                .Select(item => new
                {
                    item.Status,
                    item.ActualProviderCostUsd,
                    item.ActualProviderCostKnown,
                    item.FailureCode,
                    item.ResultClassification,
                    item.RateLimited,
                    item.TimedOut,
                    item.QualityControlRejected,
                    item.CompletedAt,
                })
                .SingleOrDefaultAsync(cancellationToken);
            if (committed is not null)
            {
                logger.LogInformation(
                    "Provider attempt finalization lost the finalization race; adopting the committed outcome. AttemptId={AttemptId}; JobId={JobId}; CommittedStatus={CommittedStatus}; SupersededStatus={SupersededStatus}",
                    attempt.Id, attempt.GenerationJobId, committed.Status, status);
                ApplyFinalization(attempt, committed.Status, committed.ActualProviderCostUsd, committed.ActualProviderCostKnown, committed.FailureCode, committed.ResultClassification, committed.RateLimited, committed.TimedOut, committed.QualityControlRejected, committed.CompletedAt);
            }
            else
            {
                // The row is not durable yet (an attempt its owning context has not
                // saved). Preserve the previous behaviour and let the flush below
                // persist this finalization together with the row.
                ApplyFinalization(attempt, finalStatus, finalActualCost, finalActualCostKnown, finalFailureCode, finalClassification, finalRateLimited, finalTimedOut, finalQualityRejected, finalCompletedAt);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        if (admissionTransaction is not null) await admissionTransaction.CommitAsync(cancellationToken);
    }

    private static void ApplyFinalization(
        GenerationProviderAttempt attempt,
        GenerationProviderAttemptStatus status,
        decimal? actualProviderCostUsd,
        bool actualCostKnown,
        string? failureCode,
        string resultClassification,
        bool rateLimited,
        bool timedOut,
        bool qualityControlRejected,
        DateTime? completedAt)
    {
        attempt.Status = status;
        if (status == GenerationProviderAttemptStatus.NotDispatched)
        {
            attempt.EstimatedProviderCostUsd = null;
            attempt.EstimatedProviderCostKnown = false;
        }
        attempt.ActualProviderCostUsd = actualProviderCostUsd;
        attempt.ActualProviderCostKnown = actualCostKnown;
        attempt.FailureCode = failureCode;
        attempt.ResultClassification = resultClassification;
        attempt.RateLimited = rateLimited;
        attempt.TimedOut = timedOut;
        attempt.QualityControlRejected = qualityControlRejected;
        attempt.CompletedAt = completedAt;
    }

    private static bool HasFailureToken(string? value, string token) =>
        value?.Contains(token, StringComparison.OrdinalIgnoreCase) == true;

    private static GenerationBudgetRejectedException ProviderReceiptVerifierUnavailable(string provider) => new(
        GenerationJobErrorCodes.ProviderSpendReceiptRequired,
        $"Provider dispatch for '{provider}' is disabled until a trusted verifier can authenticate final USD cost or explicit no-spend evidence correlated to the exact job, attempt, concurrency token, provider account, and provider execution.");

    private async Task<decimal> ScopeCostWithPendingReservationsAsync(
        IQueryable<GenerationProviderAttempt> attempts,
        IQueryable<UsageTransaction> reservations,
        Guid currentJobId,
        bool failOnUnknownExposure,
        CancellationToken cancellationToken, bool includeOverruns = false)
    {
        var attemptExposure = await ScopeCostAsync(attempts, failOnUnknownExposure, cancellationToken, includeOverruns);

        // Until a possibly-dispatched attempt exists, the pending usage row is the
        // durable exposure for that queued job. Once dispatch may have happened, the
        // attempt carries the original held amount, so including both would double-count.
        var attemptsWithPossibleDispatch = attempts
            .Where(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression);
        var queuedCandidates = reservations.Where(reservation =>
                reservation.Status == UsageTransactionStatus.Pending
                && (reservation.GenerationJobId == null || reservation.GenerationJobId != currentJobId)
                && !attemptsWithPossibleDispatch.Any(attempt =>
                    attempt.GenerationJobId == reservation.GenerationJobId));
        if (failOnUnknownExposure && await queuedCandidates.AnyAsync(reservation =>
                !reservation.ReservedAt.HasValue
                || !reservation.EstimatedProviderCostUsd.HasValue
                || reservation.EstimatedProviderCostUsd.Value < 0m
                || reservation.Currency != UsageCurrencies.Usd
                || reservation.ChargedUnit != UsageChargeUnit.Usd
                || reservation.ProviderCostKnown
                || reservation.ProviderCostUsd != 0m
                || reservation.ChargedAmount != 0m
                || reservation.ReversedAmount != 0m
                || reservation.IsBillable,
                cancellationToken))
            throw UnknownExposure();

        var queuedReservations = queuedCandidates.Where(reservation =>
                reservation.ReservedAt.HasValue
                && reservation.EstimatedProviderCostUsd.HasValue
                && reservation.EstimatedProviderCostUsd.Value >= 0m
                && reservation.Currency == UsageCurrencies.Usd
                && reservation.ChargedUnit == UsageChargeUnit.Usd
                && !reservation.ProviderCostKnown
                && reservation.ProviderCostUsd == 0m
                && reservation.ChargedAmount == 0m
                && reservation.ReversedAmount == 0m
                && !reservation.IsBillable)
            .Select(reservation => reservation.EstimatedProviderCostUsd!.Value);

        decimal queuedReservationExposure = 0m;
        if (db.Database.IsNpgsql())
            queuedReservationExposure = await queuedReservations.SumAsync(cancellationToken);
        else
        {
            await foreach (var amount in queuedReservations.AsAsyncEnumerable().WithCancellation(cancellationToken))
                queuedReservationExposure += amount;
        }
        return attemptExposure + queuedReservationExposure;
    }

    private async Task<decimal> ScopeCostAsync(
        IQueryable<GenerationProviderAttempt> attempts,
        bool failOnUnknownExposure,
        CancellationToken cancellationToken, bool includeOverruns = false)
    {
        var rows = await attempts.AsNoTracking().ToListAsync(cancellationToken);
        var distinctAttempts = rows
            .GroupBy(attempt => attempt.Id)
            .Select(group => group.First())
            .ToArray();
        var verifiedReceipts = new Dictionary<Guid, decimal>();
        var heldEstimates = new Dictionary<Guid, decimal>();
        foreach (var attempt in distinctAttempts)
        {
            if (ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt)) continue;

            if (attempt.Status != GenerationProviderAttemptStatus.NotDispatched
                && attempt.Currency == UsageCurrencies.Usd
                && ProviderSpendReceiptValidation.TryGetPersistedReceipt(attempt) is not null)
            {
                var actual = attempt.ActualProviderCostUsd!.Value;
                verifiedReceipts[attempt.Id] = includeOverruns && attempt.EstimatedProviderCostKnown
                    ? Math.Max(actual, attempt.EstimatedProviderCostUsd.GetValueOrDefault()) : actual;
                continue;
            }

            if (attempt.EstimatedProviderCostKnown
                && attempt.EstimatedProviderCostUsd.HasValue
                && attempt.EstimatedProviderCostUsd.Value >= 0m)
            {
                heldEstimates[attempt.Id] = attempt.EstimatedProviderCostUsd.Value;
                continue;
            }

            if (failOnUnknownExposure) throw UnknownExposure();
        }

        var verifiedSnapshotTotal = verifiedReceipts.Values.Sum();
        var heldSnapshotTotal = heldEstimates.Values.Sum();
        if (!db.Database.IsNpgsql())
        {
            // SQLite cannot translate exact decimal MAX/SUM. Attempts are materialized
            // and grouped by durable attempt identity before client-side decimal addition.
            return verifiedSnapshotTotal + heldSnapshotTotal;
        }

        // On PostgreSQL, validate receipt snapshots canonically first, then aggregate
        // distinct attempts using numeric SQL sums. Queued reservations are handled by
        // the caller and never overlap these possibly-dispatched attempts.
        var verifiedIds = verifiedReceipts.Keys.ToArray();
        var estimateIds = heldEstimates.Keys.ToArray();
        var verifiedTotal = verifiedIds.Length == 0
            ? 0m
            : await attempts.AsNoTracking()
                .Where(attempt => verifiedIds.Contains(attempt.Id))
                .GroupBy(attempt => attempt.Id)
                .Select(group => group.Max(attempt => includeOverruns && attempt.EstimatedProviderCostKnown
                    && attempt.EstimatedProviderCostUsd > attempt.ActualProviderCostUsd
                        ? attempt.EstimatedProviderCostUsd ?? 0m : attempt.ActualProviderCostUsd ?? 0m))
                .SumAsync(cancellationToken);
        var heldTotal = estimateIds.Length == 0
            ? 0m
            : await attempts.AsNoTracking()
                .Where(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression)
                .Where(attempt => estimateIds.Contains(attempt.Id)
                    && attempt.EstimatedProviderCostKnown
                    && attempt.EstimatedProviderCostUsd.HasValue
                    && attempt.EstimatedProviderCostUsd.Value >= 0m)
                .GroupBy(attempt => attempt.Id)
                .Select(group => group.Max(attempt => attempt.EstimatedProviderCostUsd ?? 0m))
                .SumAsync(cancellationToken);
        if (verifiedTotal != verifiedSnapshotTotal || heldTotal != heldSnapshotTotal)
            throw UnknownExposure();
        return verifiedTotal + heldTotal;
    }

    private static GenerationBudgetRejectedException UnknownExposure() => new(
        "GENERATION_EXPOSURE_UNKNOWN",
        "Provider exposure in this spending scope cannot be estimated safely.");
}

public sealed class GenerationBudgetRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
