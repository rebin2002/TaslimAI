using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Notifications;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public class MoviePaidAttemptRecoveryTests
{
    public enum StoredSubmission { None, Bound, Legacy, ForeignOperation, ForeignClaim, MissingAttempt, MissingOperation, ReservedOnly, EmptyExecution, RepricedReservation, ReservationOverrun }
    [Theory]
    [InlineData(false, StoredSubmission.None, false)]
    [InlineData(true, StoredSubmission.None, false)]
    [InlineData(false, StoredSubmission.ReservedOnly, false)]
    [InlineData(false, StoredSubmission.EmptyExecution, false)]
    [InlineData(false, StoredSubmission.RepricedReservation, false)]
    [InlineData(false, StoredSubmission.ReservationOverrun, false)]
    [InlineData(false, StoredSubmission.Bound, false)]
    [InlineData(false, StoredSubmission.Bound, true)]
    [InlineData(false, StoredSubmission.Legacy, false)]
    [InlineData(false, StoredSubmission.ForeignOperation, true)]
    [InlineData(false, StoredSubmission.ForeignClaim, true)]
    [InlineData(false, StoredSubmission.MissingAttempt, true)]
    [InlineData(false, StoredSubmission.MissingOperation, true)]
    public async Task Approved_render_dispatch_observes_shared_exposure_after_confirmation(bool otherJobReserves, StoredSubmission prior, bool extraHeadroom)
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var client = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(client, sceneDurationSeconds: 5);
        var source = await MovieOperationalFixtures.CreateApprovedMotionPreviewAsync(client, movie.Shot.Id);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var provider = Assert.IsType<FakeMovieVideoProvider>(scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        var model = Assert.IsType<string>(provider.SceneClipPricingModelKey);
        await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(db, movie.Shot.Id, movie.Owner.User.Id);
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(db, provider.Key, model);
        var path = $"/api/movie-studio/shots/{movie.Shot.Id}/production";
        var preview = await MovieOperationalFixtures.GetAsync<MovieProductionPreflightDto>(client,
            $"{path}/preflight?sourceVersionId={source.Id}&targetResolution=1080p&qualityTier=Standard");
        var quote = Assert.IsType<MovieProductionPriceIntentDto>(preview.PriceIntent);
        Assert.True(quote.ExpectedMaximumAmountUsd > 0.01m);
        var limits = scope.ServiceProvider.GetRequiredService<IOptions<GenerationBudgetOptions>>().Value;
        limits.Enabled = true;
        limits.RejectUnknownEstimates = true;
        limits.WorkspaceInternalSafetyCeilingUsd = quote.ExpectedMaximumAmountUsd * (extraHeadroom ? 3 : 1);
        limits.UserEstimatedCostCeilingUsd = limits.WorkspaceInternalSafetyCeilingUsd;
        var body = new { sourceVersionId = source.Id, targetResolution = "1080p", qualityTier = "Standard",
            confirmationAccepted = true, expectedMaximumAmountUsd = quote.ExpectedMaximumAmountUsd,
            expectedQuoteFingerprint = quote.QuoteFingerprint };
        const string key = "movie-worker-budget-recovery";
        Task<MovieProductionRenderResponse> QueueAsync() => MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(
            client, $"{path}/render", body, idempotencyKey: key);
        var accepted = await QueueAsync();
        var replay = await QueueAsync();
        Assert.Equal(accepted.Job.Id, replay.Job.Id);
        Assert.Equal(accepted.ClipId, replay.ClipId);
        Assert.Equal(accepted.Version.Id, replay.Version.Id);
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == accepted.Job.Id);
        Assert.True(job.EstimatedProviderCostKnown);
        Assert.Equal(quote.ExpectedMaximumAmountUsd, job.EstimatedProviderCostUsd);
        var input = Assert.IsType<MovieGenerationInput>(JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson));
        Assert.Equal(quote.QuoteFingerprint, input.SelectedProviderQuoteFingerprint);
        Assert.Equal(provider.Key, input.SelectedProviderKey);
        Assert.Equal(model, input.SelectedProviderModelKey);
        Assert.False(string.IsNullOrWhiteSpace(input.QuoteFingerprint));
        Assert.NotNull(input.ExpectedPriceIntent);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.False(await db.GenerationProviderAttempts.AnyAsync(row => row.GenerationJobId == job.Id));

        if (otherJobReserves)
        {
            var other = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = job.WorkspaceId,
                ProjectId = job.ProjectId, CreatedByUserId = job.CreatedByUserId,
                JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running, CreatedAt = DateTime.UtcNow,
                StartedAt = DateTime.UtcNow, ConcurrencyToken = Guid.NewGuid(), ClaimExpiresAt = DateTime.UtcNow.AddMinutes(2) };
            db.Add(other);
            await db.SaveChangesAsync();
            var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
            await budget.BeginAttemptAsync(other, "fixture", "document",
                new GenerationCostEstimate(true, 0.01m, UsageCurrencies.Usd, null, null, null, []));
        }
        var unsubmitted = prior is StoredSubmission.ReservedOnly or StoredSubmission.EmptyExecution
            or StoredSubmission.RepricedReservation or StoredSubmission.ReservationOverrun;
        Guid? originalAttemptId = null;
        if (prior != StoredSubmission.None)
        {
            await db.GenerationJobs.Where(row => row.Id == job.Id).ExecuteUpdateAsync(update => update
                .SetProperty(row => row.Status, GenerationJobStatus.Running)
                .SetProperty(row => row.StartedAt, DateTime.UtcNow.AddMinutes(-2))
                .SetProperty(row => row.ClaimExpiresAt, DateTime.UtcNow.AddMinutes(1)));
            var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
            var originalAttempt = await budget.BeginAttemptAsync(job, "selected", null,
                new GenerationCostEstimate(true, quote.ExpectedMaximumAmountUsd, UsageCurrencies.Usd, null, null, null, []));
            originalAttemptId = originalAttempt.Id;
            var store = scope.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>();
            if (unsubmitted)
            {
                if (prior == StoredSubmission.EmptyExecution)
                    await store.GetOrCreateAsync(job, accepted.ClipId, provider.Key, CancellationToken.None);
                if (prior == StoredSubmission.RepricedReservation)
                    await db.ProviderCapabilityPricings.Where(row => row.ProviderKey == provider.Key && row.ModelKey == model)
                        .ExecuteUpdateAsync(update => update.SetProperty(row => row.BasePriceUsdPerSecondMax, 2m));
                if (prior == StoredSubmission.ReservationOverrun)
                {
                    var other = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = job.WorkspaceId, ProjectId = job.ProjectId,
                        CreatedByUserId = job.CreatedByUserId, JobType = GenerationJobTypes.DocumentGenerate,
                        Status = GenerationJobStatus.Running, CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow,
                        ConcurrencyToken = Guid.NewGuid(), ClaimExpiresAt = DateTime.UtcNow.AddMinutes(2) };
                    db.Add(other);
                    await db.SaveChangesAsync();
                    var otherAttempt = await budget.BeginAttemptAsync(other, "fixture", "document",
                        new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, null, null, null, []));
                    await budget.CompleteAttemptAsync(otherAttempt, 0.01m, true, GenerationProviderAttemptStatus.Succeeded);
                }
            }
            else
            {
                var execution = await store.GetOrCreateAsync(job, accepted.ClipId, provider.Key, CancellationToken.None);
                await store.MarkSubmissionAttemptAsync(execution, job.ConcurrencyToken, CancellationToken.None);
                var previous = await provider.SubmitAsync(new MovieVideoGenerationRequest(input.Operation,
                    job.Id, input.MovieProjectId, input.MovieClipId, input.MovieSceneId, input.MovieShotId,
                    input.Description, input.DurationSeconds, input.AspectRatio, input.Style, input.Language,
                    input.AdditionalInstructions, input.ContinuityGuideJson, input.SceneJson, input.ShotJson,
                    SelectedProviderKey: provider.Key, SelectedProviderModelKey: model,
                    ExpectedPriceIntent: input.ExpectedPriceIntent, QuoteFingerprint: input.QuoteFingerprint), CancellationToken.None);
                await store.PersistSubmittedAsync(execution, job.ConcurrencyToken, previous.ProviderJobId, CancellationToken.None);
                var rows = db.GenerationProviderAttempts.Where(row => row.Id == originalAttempt.Id);
                if (prior is StoredSubmission.Legacy or StoredSubmission.ForeignClaim)
                {
                    // Pre-fix workers recorded "selected" without a model or provider job ID.
                    var token = prior == StoredSubmission.Legacy ? job.ConcurrencyToken : Guid.NewGuid();
                    await rows.ExecuteUpdateAsync(update => update.SetProperty(row => row.ProviderExecutionId, (string?)null)
                        .SetProperty(row => row.Provider, "selected").SetProperty(row => row.Model, (string?)null)
                        .SetProperty(row => row.JobConcurrencyToken, token));
                }
                if (prior == StoredSubmission.ForeignOperation)
                    await rows.ExecuteUpdateAsync(update => update.SetProperty(row => row.ProviderExecutionId, "another-provider-operation"));
                if (prior == StoredSubmission.MissingAttempt) await rows.ExecuteDeleteAsync();
                if (prior == StoredSubmission.MissingOperation)
                {
                    await rows.ExecuteUpdateAsync(update => update.SetProperty(row => row.ProviderExecutionId, (string?)null));
                    await db.MovieVideoProviderExecutions.Where(row => row.Id == execution.Id)
                        .ExecuteUpdateAsync(update => update.SetProperty(row => row.ProviderJobId, (string?)null));
                }
            }
            await db.GenerationJobs.Where(row => row.Id == job.Id).ExecuteUpdateAsync(update => update
                .SetProperty(row => row.ClaimExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        }

        using var worker = ActivatorUtilities.CreateInstance<GenerationJobWorker>(factory.Services);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        if (prior is StoredSubmission.ForeignOperation or StoredSubmission.ForeignClaim or StoredSubmission.MissingOperation)
        {
            await worker.RecoverExpiredClaimsAsync(
                db,
                scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>(),
                scope.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>(),
                scope.ServiceProvider.GetRequiredService<INotificationEventWriter>(),
                scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>(),
                CancellationToken.None,
                job.Id);

            var held = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == job.Id);
            Assert.Equal(GenerationJobStatus.Running, held.Status);
            Assert.Equal(0, held.RetryCount);
            Assert.Equal(job.ConcurrencyToken, held.ConcurrencyToken);
            Assert.True(held.ClaimExpiresAt < DateTime.UtcNow);
            Assert.Equal(1, provider.SubmitCalls);
            Assert.Equal(0, (await db.MovieVideoProviderExecutions.AsNoTracking()
                .SingleAsync(row => row.GenerationJobId == job.Id)).PollCount);
            var heldAttempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(row => row.GenerationJobId == job.Id).ToListAsync());
            Assert.Equal(originalAttemptId, heldAttempt.Id);
            Assert.Equal(GenerationProviderAttemptStatus.Started, heldAttempt.Status);
            var pendingUsage = Assert.Single(await db.UsageTransactions.AsNoTracking()
                .Where(row => row.RequestId == $"generation:{job.Id:N}").ToListAsync());
            Assert.Equal(0m, pendingUsage.ChargedAmount);
            Assert.Equal(UsageTransactionStatus.Pending, pendingUsage.Status);
            return;
        }

        await worker.StartAsync(deadline.Token);
        try
        {
            GenerationJobDto current;
            do
            {
                await Task.Delay(35, deadline.Token);
                current = await MovieOperationalFixtures.GetAsync<GenerationJobDto>(client, $"/api/generation/jobs/{job.Id}");
            } while (current.Status is not ("Succeeded" or "Failed" or "Cancelled"));
            var attempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(row => row.GenerationJobId == job.Id).ToListAsync();
            if (otherJobReserves)
            {
                Assert.Equal("Failed", current.Status);
                Assert.Equal("WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", current.ErrorCode);
                Assert.Empty(attempts);
                Assert.Equal(0, provider.SubmitCalls);
            }
            else if (prior is StoredSubmission.RepricedReservation or StoredSubmission.ReservationOverrun)
            {
                Assert.Equal("Failed", current.Status);
                Assert.Equal(prior == StoredSubmission.RepricedReservation ? GenerationJobErrorCodes.MovieProviderUnsupportedRequest
                    : "WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", current.ErrorCode);
                var original = Assert.Single(attempts);
                Assert.Equal(originalAttemptId, original.Id);
                Assert.Equal(quote.ExpectedMaximumAmountUsd, original.EstimatedProviderCostUsd);
                Assert.Equal(0m, original.ActualProviderCostUsd);
                Assert.True(original.ActualProviderCostKnown);
                Assert.Equal(GenerationProviderAttemptStatus.Failed, original.Status);
                Assert.Equal("MovieNotSubmitted", original.ResultClassification);
                Assert.Equal(0, provider.SubmitCalls);
                Assert.Null(original.ProviderExecutionId);
                Assert.False(await db.MovieVideoProviderExecutions.AnyAsync(row => row.GenerationJobId == job.Id));

                var followup = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = job.WorkspaceId, ProjectId = job.ProjectId,
                    CreatedByUserId = job.CreatedByUserId, JobType = GenerationJobTypes.DocumentGenerate,
                    Status = GenerationJobStatus.Running, CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow,
                    ConcurrencyToken = Guid.NewGuid(), ClaimExpiresAt = DateTime.UtcNow.AddMinutes(2) };
                db.Add(followup);
                await db.SaveChangesAsync();
                var available = quote.ExpectedMaximumAmountUsd - (prior == StoredSubmission.ReservationOverrun ? 0.01m : 0m);
                await scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>().BeginAttemptAsync(followup, "fixture", "document",
                    new GenerationCostEstimate(true, available, UsageCurrencies.Usd, null, null, null, []));
            }
            else if (prior is StoredSubmission.ForeignOperation or StoredSubmission.ForeignClaim
                    or StoredSubmission.MissingAttempt or StoredSubmission.MissingOperation)
            {
                Assert.Equal("Failed", current.Status);
                Assert.Equal(GenerationJobErrorCodes.MovieGenerationFailed, current.ErrorCode);
                Assert.Equal(1, provider.SubmitCalls);
                var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync(row => row.GenerationJobId == job.Id);
                Assert.Equal(0, execution.PollCount);
                Assert.Equal(prior == StoredSubmission.MissingAttempt ? 0 : 1, attempts.Count);
                Assert.All(attempts, row => Assert.Equal(GenerationProviderAttemptStatus.Started, row.Status));
            }
            else
            {
                var stored = await db.MovieVideoProviderExecutions.AsNoTracking().SingleOrDefaultAsync(row => row.GenerationJobId == job.Id);
                var detail = $"status={current.Status}, error={current.ErrorCode}, attempts={attempts.Count}, "
                    + $"submissions={provider.SubmitCalls}, polls={stored?.PollCount}, attemptStates={string.Join(",", attempts.Select(a => a.Status))}";
                Assert.True(current.Status == "Succeeded", detail);
                Assert.True(attempts.Count == 1, detail);
                var attempt = Assert.Single(attempts);
                if (originalAttemptId.HasValue) Assert.Equal(originalAttemptId.Value, attempt.Id);
                Assert.Equal(1, attempt.AttemptNumber);
                Assert.Equal(stored!.ProviderJobId, attempt.ProviderExecutionId);
                Assert.Equal(0.01m, attempt.ActualProviderCostUsd);
                Assert.Equal(quote.ExpectedMaximumAmountUsd, attempt.EstimatedProviderCostUsd);
                Assert.True(attempt.EstimatedProviderCostKnown);
                Assert.Equal(GenerationProviderAttemptStatus.Succeeded, attempt.Status);
                var submitted = Assert.Single(provider.CapturedRequests);
                Assert.Equal(job.Id, submitted.GenerationJobId);
                Assert.Equal(accepted.ClipId, submitted.MovieClipId);
                Assert.Equal(provider.Key, submitted.SelectedProviderKey);
                Assert.Equal(model, submitted.SelectedProviderModelKey);
                Assert.Equal(input.QuoteFingerprint, submitted.QuoteFingerprint);
                Assert.Equal(input.ExpectedPriceIntent, submitted.ExpectedPriceIntent);
            }
            var clip = await db.MovieClips.AsNoTracking().SingleAsync(row => row.GenerationJobId == job.Id);
            Assert.Equal(accepted.ClipId, clip.Id);
            Assert.NotNull(clip.ContinuitySnapshotId);
            Assert.Equal(1, await db.MovieCharacterContinuitySnapshots.CountAsync(row => row.Id == clip.ContinuitySnapshotId));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
