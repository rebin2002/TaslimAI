using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

internal static class MovieVideoBudgetAttempt
{
    private const string AwaitingFirstSubmission = "MovieAwaitingFirstSubmission";

    internal static bool IsVideoJob(string jobType) =>
        jobType == GenerationJobTypes.MovieClipGenerate || jobType == GenerationJobTypes.MovieQuickGenerate;

    internal static async Task<GenerationProviderAttempt> BeginOrResumeAsync(TaslimDbContext db,
        IGenerationBudgetService budget, GenerationJob job, GenerationCostEstimate estimate, IMovieGenerationCostEstimator estimator, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var owned = await db.GenerationJobs.Where(row => row.Id == job.Id && row.Status == GenerationJobStatus.Running
                && row.ConcurrencyToken == job.ConcurrencyToken && row.ClaimExpiresAt > DateTime.UtcNow && !row.CancellationRequested)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ConcurrencyToken, row => row.ConcurrencyToken), token);
        if (owned != 1) throw new MovieVideoStaleWorkerException();

        var execution = await db.MovieVideoProviderExecutions.AsNoTracking()
            .SingleOrDefaultAsync(row => row.GenerationJobId == job.Id, token);
        var attempts = await db.GenerationProviderAttempts.Where(row => row.GenerationJobId == job.Id
                && row.Status != GenerationProviderAttemptStatus.Rejected)
            .Take(2).ToListAsync(token);
        var input = ReadInput(job);
        GenerationProviderAttempt attempt;
        if (attempts.Count == 0 && (execution is null
                || (execution.AttemptCount == 0 && string.IsNullOrWhiteSpace(execution.ProviderJobId))))
        {
            attempt = await budget.BeginAttemptAsync(job, input?.SelectedProviderKey ?? job.Provider ?? "selected",
                input?.SelectedProviderModelKey ?? job.ProviderModel, estimate, token);
        }
        else if (attempts.Count == 1 && attempts[0].ResultClassification == AwaitingFirstSubmission
            && await MatchesUnsubmittedReservationAsync(db, job, input, execution, attempts[0], token))
        {
            attempt = attempts[0];
            if (!await CurrentQuoteMatchesAsync(db, job, input!, estimator, token))
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false,
                    "The original Movie quote changed before its first submission.");
            await budget.RevalidateReservedAttemptAsync(job, attempt, estimate, token);
            attempt.JobConcurrencyToken = job.ConcurrencyToken;
            attempt.ResultClassification = "Started";
            await db.SaveChangesAsync(token);
        }
        else
        {
            if (attempts.Count != 1 || execution is null || string.IsNullOrWhiteSpace(execution.ProviderJobId)
                || attempts[0].ProviderExecutionId != execution.ProviderJobId
                || !await MatchesSubmittedOperationAsync(db, job, input, execution, attempts[0], token))
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false,
                    "The original Movie provider attempt could not be verified for recovery.");
            attempt = attempts[0];
            // The winning claimant now owns the same reservation and receipt. The financial
            // idempotency key, attempt number, estimate and provider operation stay unchanged.
            attempt.JobConcurrencyToken = job.ConcurrencyToken;
            await db.SaveChangesAsync(token);
        }
        await transaction.CommitAsync(token);
        return attempt;
    }

    // Called inside the winning expired-job requeue transaction, while the original claim is known.
    // Older releases saved the remote ID on the execution but not the budget row. Bind it only
    // when the original claim, canonical clip, provider, amount and unique attempt all agree.
    internal static async Task BindLegacyBeforeRequeueAsync(TaslimDbContext db, GenerationJob job, Guid queuedToken,
        CancellationToken token)
    {
        if (!IsVideoJob(job.JobType)) return;
        var attempts = await db.GenerationProviderAttempts.Where(row => row.GenerationJobId == job.Id
                && row.Status != GenerationProviderAttemptStatus.Rejected).Take(2).ToListAsync(token);
        if (attempts.Count != 1) return;
        var original = attempts[0];
        var ownsReservation = original.JobConcurrencyToken == job.ConcurrencyToken || original.ResultClassification == AwaitingFirstSubmission;
        if (!ownsReservation && original.ProviderExecutionId is null) return;
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking()
            .SingleOrDefaultAsync(row => row.GenerationJobId == job.Id, token);
        var input = ReadInput(job);
        if (ownsReservation && await MatchesUnsubmittedReservationAsync(db, job, input, execution, original, token))
        {
            // Only the expiring owner can hand off an unsubmitted reservation. A remote
            // submission marker without an operation ID never enters this branch.
            original.ResultClassification = AwaitingFirstSubmission;
            original.Provider = input!.SelectedProviderKey!;
            original.Model = input.SelectedProviderModelKey;
        }
        else
        {
            if (execution is null || !await MatchesSubmittedOperationAsync(db, job, input, execution, original, token)) return;
            original.ProviderExecutionId = execution.ProviderJobId;
            original.Provider = execution.ProviderKey;
            original.Model ??= input?.SelectedProviderModelKey;
        }
        original.JobConcurrencyToken = queuedToken;
        await db.SaveChangesAsync(token);
    }

    internal static async Task<bool> CanRecoverUnsubmittedAsync(TaslimDbContext db, GenerationJob job,
        CancellationToken token)
    {
        if (!IsVideoJob(job.JobType)) return false;
        var unresolved = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression)
            .Where(row => row.GenerationJobId == job.Id)
            .Take(2)
            .ToArrayAsync(token);
        if (unresolved.Length != 1 || unresolved[0].Status != GenerationProviderAttemptStatus.Started) return false;
        var input = ReadInput(job);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking()
            .SingleOrDefaultAsync(row => row.GenerationJobId == job.Id, token);
        return await MatchesUnsubmittedReservationAsync(db, job, input, execution, unresolved[0], token);
    }

    internal static async Task<bool> CanResumeSubmittedAsync(TaslimDbContext db, GenerationJob job,
        GenerationProviderAttempt attempt, CancellationToken token)
    {
        if (!IsVideoJob(job.JobType) || attempt.GenerationJobId != job.Id
            || attempt.Status != GenerationProviderAttemptStatus.Started
            || attempt.ResultClassification == GenerationBudgetService.MovieNotSubmitted)
            return false;
        var input = ReadInput(job);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking()
            .SingleOrDefaultAsync(row => row.GenerationJobId == job.Id, token);
        return execution is not null
            && await MatchesSubmittedOperationAsync(db, job, input, execution, attempt, token);
    }

    internal static async Task<bool> IsProvenUnsubmittedAsync(TaslimDbContext db, GenerationJob job,
        GenerationProviderAttempt attempt, CancellationToken token)
    {
        if (!IsVideoJob(job.JobType) || attempt.GenerationJobId != job.Id
            || attempt.Status != GenerationProviderAttemptStatus.Started) return false;
        var input = ReadInput(job);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking()
            .SingleOrDefaultAsync(row => row.GenerationJobId == job.Id, token);
        return await MatchesUnsubmittedReservationAsync(db, job, input, execution, attempt, token);
    }

    private static async Task<bool> MatchesUnsubmittedReservationAsync(TaslimDbContext db, GenerationJob job, MovieGenerationInput? input,
        MovieVideoProviderExecution? execution, GenerationProviderAttempt attempt, CancellationToken token)
    {
        if (input is null || !MovieClipPricedIntent.HasCompleteSelectedPricingProvider(input)
            || attempt.GenerationJobId != job.Id || attempt.Capability != job.JobType || attempt.Status != GenerationProviderAttemptStatus.Started
            || job.EstimatedProviderCostKnown != true || job.EstimatedProviderCostUsd is not >= 0m
            || !attempt.EstimatedProviderCostKnown || attempt.EstimatedProviderCostUsd != job.EstimatedProviderCostUsd
            || attempt.Currency != UsageCurrencies.Usd || attempt.ProviderExecutionId is not null
            || attempt.ActualProviderCostKnown || attempt.ActualProviderCostUsd is not null
            || attempt.ProviderSpendReceiptVerified
            || attempt.ProviderSpendReceiptId is not null
            || attempt.ProviderSpendReceiptDigest is not null
            || attempt.ProviderSpendReceiptKind is not null
            || attempt.ProviderSpendReceiptCurrency is not null
            || attempt.ProviderSpendReceiptSource is not null
            || attempt.ProviderSpendReceiptVerifiedAt.HasValue
            || (attempt.Provider != "selected" && !SameKey(attempt.Provider, input.SelectedProviderKey!))
            || (attempt.Model is not null && !SameKey(attempt.Model, input.SelectedProviderModelKey!))
            || (execution is not null && (execution.AttemptCount != 0 || execution.ProviderJobId is not null
                || execution.MovieClipId != input.MovieClipId || !SameKey(execution.ProviderKey, input.SelectedProviderKey!))))
            return false;
        return await db.MovieClips.AnyAsync(clip => clip.Id == input.MovieClipId && clip.GenerationJobId == job.Id
            && clip.MovieProjectId == input.MovieProjectId && clip.MovieProject.WorkspaceId == job.WorkspaceId
            && clip.MovieProject.ProjectId == job.ProjectId && clip.ProviderClipId == null, token);
    }

    private static async Task<bool> CurrentQuoteMatchesAsync(TaslimDbContext db, GenerationJob job, MovieGenerationInput input,
        IMovieGenerationCostEstimator estimator, CancellationToken token)
    {
        // No submission marker proves zero provider spend independently of whether this
        // Movie entry point persisted enough priced intent to authorize the first submission.
        if (input.ExpectedPriceIntent is not { } intent || string.IsNullOrWhiteSpace(input.QuoteFingerprint)
            || !MovieClipPricedIntent.HasCompletePricedProfile(input)
            || !MovieClipPricedIntent.MatchesQuoteIntent(intent, new MovieGenerationCostRequest(input.DurationSeconds,
                input.SourceResolution!, input.TargetResolution!, input.QualityTier!, input.ProcessingPath!, UpscalingRequested: input.UpscalingRequested)))
            return false;
        var current = await estimator.EstimateAsync(intent, input.SelectedProviderKey, input.SelectedProviderModelKey, token);
        if (!current.IsEstimated || current.Currency != UsageCurrencies.Usd || current.MaximumAmountUsd != job.EstimatedProviderCostUsd)
            return false;
        if (!GenerationJobPublicationContract.ReadMarker(job.InputJson).IsApprovedMovieProduction)
            return input.QuoteFingerprint == MovieClipPricedIntent.CreateQuoteFingerprint(input.SelectedProviderKey!,
                input.SelectedProviderModelKey!, intent, current.MaximumAmountUsd!.Value);
        if (input.MovieShotId is null || input.SourceProductionVersionId is null) return false;
        var shot = await db.MovieShots.AsNoTracking().Include(row => row.Scene).ThenInclude(scene => scene.MovieProject)
            .SingleOrDefaultAsync(row => row.Id == input.MovieShotId && row.MovieSceneId == input.MovieSceneId
                && row.Scene.MovieProjectId == input.MovieProjectId, token);
        if (shot is null) return false;
        var plan = MovieProductionAdaptivePlanBuilder.Build(shot, intent.TargetResolution, intent.QualityTier);
        if (MovieOutputProfile.Find(input.SelectedProviderKey) != null) plan = MovieRouteSelector.Native(plan);
        var quote = MovieProductionQuoteFingerprint.Create(shot.Id, input.SourceProductionVersionId,
            shot.Scene.MovieProject.AspectRatio, input.DurationSeconds, input.SelectedProviderKey, input.SelectedProviderModelKey, plan, current,
            legacyProviderQuote: input.ConfirmedCustomerMaximumUsd is null, approvedFrameId: input.ApprovedFrameAssetId, shotPrompt: input.ProductionShotPrompt,
            markupPercent: input.RoutingMarkup, routingRevision: input.RoutingRevision, generateAudio: input.GenerateAudio, speechRevision: input.SpeechRevision, soundLayers: input.SoundLayers);
        return input.QuoteFingerprint == input.SelectedProviderQuoteFingerprint
            && MovieProductionQuoteFingerprint.Matches(quote, input.ConfirmedCustomerMaximumUsd ?? job.EstimatedProviderCostUsd, input.QuoteFingerprint);
    }

    private static async Task<bool> MatchesSubmittedOperationAsync(TaslimDbContext db, GenerationJob job,
        MovieGenerationInput? input, MovieVideoProviderExecution execution, GenerationProviderAttempt attempt, CancellationToken token)
    {
        if (input is null || execution.MovieClipId != input.MovieClipId || execution.AttemptCount != 1
            || string.IsNullOrWhiteSpace(execution.ProviderKey) || string.IsNullOrWhiteSpace(execution.ProviderJobId)
            || attempt.Status != GenerationProviderAttemptStatus.Started || attempt.Capability != job.JobType
            || attempt.EstimatedProviderCostKnown != (job.EstimatedProviderCostKnown == true)
            || attempt.EstimatedProviderCostUsd != job.EstimatedProviderCostUsd
            || (attempt.EstimatedProviderCostKnown && attempt.Currency != UsageCurrencies.Usd)
            || (attempt.ProviderExecutionId is not null && attempt.ProviderExecutionId != execution.ProviderJobId)
            || (attempt.Provider != "selected" && !SameKey(attempt.Provider, execution.ProviderKey))
            || (input.SelectedProviderKey is not null && !SameKey(input.SelectedProviderKey, execution.ProviderKey))
            || (attempt.Model is not null && input.SelectedProviderModelKey is not null && !SameKey(attempt.Model, input.SelectedProviderModelKey)))
            return false;
        var ownsClip = await db.MovieClips.AnyAsync(clip => clip.Id == input.MovieClipId && clip.GenerationJobId == job.Id
            && clip.MovieProjectId == input.MovieProjectId && clip.MovieProject.WorkspaceId == job.WorkspaceId
            && clip.MovieProject.ProjectId == job.ProjectId
            && (clip.ProviderKey == null || clip.ProviderKey == execution.ProviderKey)
            && (clip.ProviderClipId == null || clip.ProviderClipId == execution.ProviderJobId), token);
        return ownsClip && !await db.MovieVideoProviderExecutions.AnyAsync(other => other.GenerationJobId != job.Id
            && other.ProviderKey.ToLower() == execution.ProviderKey.ToLower() && other.ProviderJobId == execution.ProviderJobId, token);
    }

    private static bool SameKey(string left, string right) => string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static MovieGenerationInput? ReadInput(GenerationJob job)
    {
        try { return JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson); }
        catch (JsonException) { return null; }
    }

    // The caller holds a terminal transaction. Return true only when the durable
    // submission-marker, reservation, attempt and canonical clip checks prove no dispatch.
    internal static async Task<bool> CompleteOwnedAsync(TaslimDbContext db, IGenerationBudgetService budget,
        GenerationJob job, string? failureCode, CancellationToken token)
    {
        if (!IsVideoJob(job.JobType)) return false;
        var attempts = await db.GenerationProviderAttempts.Where(row => row.GenerationJobId == job.Id
                && row.Capability == job.JobType && row.Status == GenerationProviderAttemptStatus.Started)
            .Take(2).ToListAsync(token);
        if (attempts.Count != 1) return false;
        var attempt = attempts[0];
        await db.Entry(attempt).ReloadAsync(token);
        if (!await IsProvenUnsubmittedAsync(db, job, attempt, token)) return false;
        await budget.CompleteAttemptAsync(attempt, null, false, GenerationProviderAttemptStatus.NotDispatched,
            failureCode, token);
        return true;
    }

}
