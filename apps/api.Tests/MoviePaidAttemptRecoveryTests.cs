using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Music;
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
        using var factory = new MoviePaidAttemptRecoveryFactory();
        using var client = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(client, sceneDurationSeconds: 5);
        var source = await MovieOperationalFixtures.CreateApprovedMotionPreviewAsync(client, movie.Shot.Id);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var provider = Assert.IsType<FakeMovieVideoProvider>(scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        var model = Assert.IsType<string>(provider.SceneClipPricingModelKey);
        var accountScope = scope.ServiceProvider.GetRequiredService<IProviderAccountScopeResolver>();
        Assert.Equal($"synthetic-test-account:{provider.Key}:{movie.Owner.PersonalWorkspace.Id:N}",
            accountScope.ResolveAccountScopeKey(provider.Key, movie.Owner.PersonalWorkspace.Id));
        Assert.IsType<SyntheticFakeGenerationSpendReceiptVerifier>(Assert.Single(
            scope.ServiceProvider.GetServices<IProviderSpendReceiptVerifier>().Where(item => item.CanVerify(provider.Key))));
        await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(db, movie.Shot.Id, movie.Owner.User.Id,
                storage: scope.ServiceProvider.GetRequiredService<Taslim.Api.Files.IFileStorageService>());
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(db, provider.Key, model);
        var path = $"/api/movie-studio/shots/{movie.Shot.Id}/production";
        var preview = await MovieOperationalFixtures.GetAsync<MovieProductionPreflightDto>(client,
            $"{path}/preflight?sourceVersionId={source.Id}&targetResolution=1080p&qualityTier=Standard");
        var quote = Assert.IsType<MovieProductionPriceIntentDto>(preview.PriceIntent);
        var providerMaximum = quote.ExpectedMaximumAmountUsd / 1.30m;
        Assert.True(providerMaximum > 0.01m);
        var limits = scope.ServiceProvider.GetRequiredService<IOptions<GenerationBudgetOptions>>().Value;
        limits.Enabled = true;
        limits.RejectUnknownEstimates = true;
        const decimal competingMusicQuote = 0.005m;
        var cap = providerMaximum * (extraHeadroom ? 3 : 1)
            + (prior == StoredSubmission.ReservationOverrun ? competingMusicQuote : 0m);
        limits.WorkspaceInternalSafetyCeilingUsd = cap;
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
        Assert.Equal(providerMaximum, job.EstimatedProviderCostUsd);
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
            await CreatePendingMusicReservationAsync(db, scope.ServiceProvider, job, 0.01m);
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
            var originalAttempt = await budget.BeginAttemptAsync(job, provider.Key, model,
                new GenerationCostEstimate(true, providerMaximum, UsageCurrencies.Usd, null, null, null, []));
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
                    var other = await CreatePendingMusicReservationAsync(db, scope.ServiceProvider, job, competingMusicQuote);
                    const string musicModel = "synthetic-music-model";
                    var otherAttempt = await budget.BeginAttemptAsync(other, "fake-music", musicModel,
                        new GenerationCostEstimate(true, competingMusicQuote, UsageCurrencies.Usd, null, null, null, []));
                    otherAttempt.ProviderExecutionId = $"{otherAttempt.Provider}-{Guid.NewGuid():N}";
                    await db.SaveChangesAsync();
                    var syntheticUsage = new AiUsageMetadata(otherAttempt.Provider, otherAttempt.Model, null, null, null, null, 0.01m, 0,
                        "completed", true, Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual,
                        SafeMetadataJson: "{\"deterministic\":true}");
                    var receipt = await budget.VerifyProviderSpendReceiptAsync(other, otherAttempt, syntheticUsage);
                    Assert.NotNull(receipt);
                    Assert.True(ProviderSpendReceiptValidation.Matches(otherAttempt, receipt!));
                    Assert.True(await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
                        otherAttempt, receipt!, GenerationProviderAttemptStatus.Succeeded));
                    Assert.True(ProviderSpendReceiptValidation.PersistedReceiptMatches(otherAttempt, receipt!));
                    Assert.Equal(0.01m, otherAttempt.ActualProviderCostUsd);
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
        await worker.StartAsync(deadline.Token);
        try
        {
            var unreconciledDispatch = prior is StoredSubmission.ForeignOperation
                or StoredSubmission.MissingAttempt or StoredSubmission.MissingOperation;
            var current = await MovieOperationalFixtures.GetAsync<GenerationJobDto>(client, $"/api/generation/jobs/{job.Id}");
            if (unreconciledDispatch)
            {
                for (var observation = 0; observation < 40; observation++)
                {
                    await Task.Delay(50, deadline.Token);
                    current = await MovieOperationalFixtures.GetAsync<GenerationJobDto>(client, $"/api/generation/jobs/{job.Id}");
                }
            }
            else
            {
                while (current.Status is not ("Succeeded" or "Failed" or "Cancelled"))
                {
                    await Task.Delay(35, deadline.Token);
                    current = await MovieOperationalFixtures.GetAsync<GenerationJobDto>(client, $"/api/generation/jobs/{job.Id}");
                }
            }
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
                Assert.Null(original.EstimatedProviderCostUsd);
                Assert.False(original.EstimatedProviderCostKnown);
                Assert.Null(original.ActualProviderCostUsd);
                Assert.False(original.ActualProviderCostKnown);
                Assert.Equal(GenerationProviderAttemptStatus.NotDispatched, original.Status);
                Assert.Equal(GenerationProviderAttemptStatus.NotDispatched.ToString(), original.ResultClassification);
                Assert.Equal(0, provider.SubmitCalls);
                Assert.Null(original.ProviderExecutionId);
                Assert.False(await db.MovieVideoProviderExecutions.AnyAsync(row => row.GenerationJobId == job.Id));

                var available = cap - (prior == StoredSubmission.ReservationOverrun ? 0.01m : 0m);
                var followup = await CreatePendingMusicReservationAsync(db, scope.ServiceProvider, job, available);
                await scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>().BeginAttemptAsync(followup,
                    provider.Key, model, new GenerationCostEstimate(true, available, UsageCurrencies.Usd, null, null, null, []));
            }
            else if (unreconciledDispatch)
            {
                // A mismatched or missing attempt/operation link is not proof of no spend.
                // Keep the expired job and reservation recoverable for reconciliation;
                // neither poll a foreign operation nor submit again.
                Assert.Equal("Running", current.Status);
                Assert.Equal(1, provider.SubmitCalls);
                var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync(row => row.GenerationJobId == job.Id);
                Assert.Equal(0, execution.PollCount);
                Assert.Equal(1, execution.AttemptCount);
                if (prior == StoredSubmission.MissingOperation)
                    Assert.Null(execution.ProviderJobId);
                else
                    Assert.False(string.IsNullOrWhiteSpace(execution.ProviderJobId));
                if (prior == StoredSubmission.MissingAttempt)
                    Assert.Empty(attempts);
                else
                {
                    var unresolved = Assert.Single(attempts);
                    Assert.Equal(originalAttemptId, unresolved.Id);
                    Assert.Equal(GenerationProviderAttemptStatus.Started, unresolved.Status);
                    Assert.Equal(providerMaximum, unresolved.EstimatedProviderCostUsd);
                    Assert.False(unresolved.ProviderSpendReceiptVerified);
                }
                var heldUsage = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == job.Id);
                Assert.Equal(UsageTransactionStatus.Pending, heldUsage.Status);
                Assert.Equal(providerMaximum, heldUsage.EstimatedProviderCostUsd);
                Assert.Equal(0m, heldUsage.ProviderCostUsd);
                Assert.False(heldUsage.ProviderCostKnown);
                Assert.Equal(0m, heldUsage.ChargedAmount);
                Assert.False(heldUsage.IsBillable);
                Assert.Empty(await db.GenerationJobOutputs.AsNoTracking().Where(row => row.GenerationJobId == job.Id).ToListAsync());
                Assert.False(await db.Assets.AsNoTracking().AnyAsync(row => row.SourceGenerationJobId == job.Id));
            }
            else if (prior == StoredSubmission.ForeignClaim)
            {
                Assert.Equal("Failed", current.Status);
                Assert.Equal(GenerationJobErrorCodes.MovieGenerationFailed, current.ErrorCode);
                Assert.Equal(1, provider.SubmitCalls);
                var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync(row => row.GenerationJobId == job.Id);
                Assert.Equal(0, execution.PollCount);
                var unresolved = Assert.Single(attempts);
                Assert.Equal(GenerationProviderAttemptStatus.SpendPending, unresolved.Status);
                Assert.Null(unresolved.ProviderExecutionId);
                Assert.False(unresolved.ProviderSpendReceiptVerified);
                Assert.Null(unresolved.ActualProviderCostUsd);
                Assert.False(unresolved.ActualProviderCostKnown);
                var heldUsage = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == job.Id);
                Assert.Equal(UsageTransactionStatus.Pending, heldUsage.Status);
                Assert.Equal(providerMaximum, heldUsage.EstimatedProviderCostUsd);
                Assert.Equal(0m, heldUsage.ChargedAmount);
                Assert.False(heldUsage.IsBillable);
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
                Assert.Equal(job.Id, attempt.GenerationJobId);
                Assert.Equal(provider.Key, attempt.Provider);
                Assert.Equal(model, attempt.Model);
                Assert.Equal($"synthetic-test-account:{provider.Key}:{job.WorkspaceId:N}", attempt.ProviderAccountKey);
                var verifier = scope.ServiceProvider.GetRequiredService<SyntheticFakeGenerationSpendReceiptVerifier>();
                var matchingReceipts = verifier.VerifiedReceipts.Where(item => item.ProviderAttemptId == attempt.Id).ToArray();
                Assert.True(matchingReceipts.Length == 1,
                    $"Expected one authenticated synthetic receipt. Attempt={attempt.Id:N}, provider={attempt.Provider}, "
                    + $"account={attempt.ProviderAccountKey}, execution={attempt.ProviderExecutionId}, token={attempt.JobConcurrencyToken:N}, "
                    + $"verified={attempt.ProviderSpendReceiptVerified}; requests={string.Join(" || ", verifier.VerificationRequests.Select(item =>
                        $"provider={item.ProviderKey},account={item.ProviderAccountKey},execution={item.ProviderExecutionId},token={item.JobConcurrencyToken:N},safe={item.AdapterUsage?.SafeMetadataJson}"))}");
                var receipt = matchingReceipts[0];
                Assert.Equal(job.Id, receipt.GenerationJobId);
                Assert.Equal(attempt.GenerationJobId, receipt.GenerationJobId);
                Assert.Equal(attempt.Id, receipt.ProviderAttemptId);
                Assert.Equal(attempt.JobConcurrencyToken, receipt.JobConcurrencyToken);
                Assert.Equal(attempt.Provider, receipt.ProviderKey);
                Assert.Equal(attempt.ProviderAccountKey, receipt.ProviderAccountKey);
                Assert.Equal(attempt.ProviderExecutionId, receipt.ProviderExecutionId);
                Assert.True(ProviderSpendReceiptValidation.PersistedReceiptMatches(attempt, receipt));
                Assert.Equal(0.01m, attempt.ActualProviderCostUsd);
                Assert.Equal(providerMaximum, attempt.EstimatedProviderCostUsd);
                Assert.True(attempt.EstimatedProviderCostKnown);
                Assert.True(attempt.ProviderSpendReceiptVerified);
                Assert.Equal(ProviderSpendReceiptSource.AuthenticatedReadback.ToString(), attempt.ProviderSpendReceiptSource);
                Assert.NotNull(attempt.ProviderSpendReceiptId);
                Assert.Equal($"synthetic-movie-readback:{attempt.Id:N}", attempt.ProviderSpendReceiptId);
                Assert.Equal(ProviderSpendReceiptKind.FinalCost.ToString(), attempt.ProviderSpendReceiptKind);
                Assert.Equal(UsageCurrencies.Usd, attempt.ProviderSpendReceiptCurrency);
                Assert.Matches("^[A-Fa-f0-9]{64}$", attempt.ProviderSpendReceiptDigest!);
                Assert.NotNull(attempt.ProviderSpendReceiptVerifiedAt);
                Assert.Equal(GenerationProviderAttemptStatus.Succeeded, attempt.Status);
                var submitted = Assert.Single(provider.CapturedRequests);
                if (prior is StoredSubmission.None or StoredSubmission.ReservedOnly or StoredSubmission.EmptyExecution)
                {
                    Assert.StartsWith("data:image/png;base64,iVBOR", submitted.SourceImageUri);
                    Assert.Equal(input.ProductionShotPrompt, submitted.ProductionShotPrompt);
                    Assert.NotNull(submitted.ApprovedFrameAssetId);
                }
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

    private static async Task<GenerationJob> CreatePendingMusicReservationAsync(
        TaslimDbContext db, IServiceProvider services, GenerationJob parent, decimal estimatedCostUsd)
    {
        var now = DateTime.UtcNow;
        var reservation = new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = parent.WorkspaceId,
            ProjectId = parent.ProjectId,
            CreatedByUserId = parent.CreatedByUserId,
            JobType = GenerationJobTypes.MusicGenerate,
            Status = GenerationJobStatus.Running,
            EstimatedProviderCostKnown = true,
            EstimatedProviderCostUsd = estimatedCostUsd,
            StartedAt = now,
            ClaimExpiresAt = now.AddMinutes(2),
            CreatedAt = now,
        };
        db.Add(reservation);
        await db.SaveChangesAsync();
        await services.GetRequiredService<IUsageLedgerService>().GetOrCreatePendingAsync(
            reservation.WorkspaceId,
            reservation.CreatedByUserId,
            reservation.ProjectId,
            null,
            $"generation:{reservation.Id:N}",
            UsageFeature.Music,
            generationJobId: reservation.Id,
            estimatedProviderCostUsd: estimatedCostUsd,
            costEstimateJson: JsonSerializer.Serialize(new
            {
                amountUsd = estimatedCostUsd,
                currency = UsageCurrencies.Usd,
                source = "synthetic-movie-recovery-test",
            }));
        return reservation;
    }
}


public sealed class MoviePaidAttemptRecoveryFactory : MovieOperationalApiFactory
{
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("MusicGeneration:ProviderKey", "fake-music");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMusicOwnerMarginService>();
            services.AddSingleton<IMusicOwnerMarginService, SyntheticTestMusicOwnerMarginService>();
            services.RemoveAll<IMusicGenerationProvider>();
            services.AddSingleton<IMusicGenerationProvider>(serviceProvider => new FakeMusicGenerationProvider(
                serviceProvider.GetRequiredService<FakeProviderScenarioCatalog>(),
                serviceProvider.GetRequiredService<FakeProviderCallLog>()));
            services.RemoveAll<IProviderAccountScopeResolver>();
            services.RemoveAll<IProviderSpendReceiptVerifier>();
            services.AddSingleton<IProviderAccountScopeResolver, SyntheticFakeGenerationAccountScopeResolver>();
            services.AddSingleton<SyntheticFakeGenerationSpendReceiptVerifier>();
            services.AddSingleton<IProviderSpendReceiptVerifier>(serviceProvider =>
                serviceProvider.GetRequiredService<SyntheticFakeGenerationSpendReceiptVerifier>());
        });
    }
}

internal sealed class SyntheticFakeGenerationAccountScopeResolver : IProviderAccountScopeResolver
{
    public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) =>
        providerKey is "fake-movie" or "fake-music"
            ? $"synthetic-test-account:{providerKey}:{workspaceId:N}"
            : null;
}

internal sealed class SyntheticFakeGenerationSpendReceiptVerifier : IProviderSpendReceiptVerifier
{
    private static readonly string[] SupportedProviders = ["fake-movie", "fake-music"];
    private readonly ConcurrentQueue<VerifiedProviderSpendReceipt> receipts = new();
    private readonly ConcurrentQueue<ProviderSpendReceiptVerificationRequest> verificationRequests = new();

    public IReadOnlyList<VerifiedProviderSpendReceipt> VerifiedReceipts => receipts.ToArray();
    public IReadOnlyList<ProviderSpendReceiptVerificationRequest> VerificationRequests => verificationRequests.ToArray();

    public bool CanVerify(string providerKey) =>
        SupportedProviders.Contains(providerKey, StringComparer.Ordinal);

    public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
        ProviderSpendReceiptVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        verificationRequests.Enqueue(request);
        var accountScopePrefix = $"synthetic-test-account:{request.ProviderKey}:";
        var executionPrefix = $"{request.ProviderKey}-";
        var executionId = request.ProviderExecutionId;
        if (!CanVerify(request.ProviderKey)
            || string.IsNullOrWhiteSpace(request.ProviderAccountKey)
            || !request.ProviderAccountKey.StartsWith(accountScopePrefix, StringComparison.Ordinal)
            || executionId is null
            || !executionId.StartsWith(executionPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(executionId[executionPrefix.Length..], "N", out _)
            || !string.Equals(request.AdapterUsage?.SafeMetadataJson, "{\"deterministic\":true}", StringComparison.Ordinal))
            return Task.FromResult<VerifiedProviderSpendReceipt?>(null);

        // This test-only verifier models a successful authenticated provider readback.
        // It ignores adapter-reported cost and settles only the fixed synthetic amount.
        const decimal verifiedCostUsd = 0.01m;
        var evidence = string.Join('|',
            request.GenerationJobId.ToString("N"),
            request.ProviderAttemptId.ToString("N"),
            request.JobConcurrencyToken.ToString("N"),
            request.ProviderKey,
            request.ProviderAccountKey,
            executionId,
            request.AttemptIdempotencyKey,
            "0.01",
            UsageCurrencies.Usd);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence)));
        var studioLabel = request.ProviderKey == "fake-movie" ? "movie" : "music";
        var receipt = new VerifiedProviderSpendReceipt(
            request.GenerationJobId,
            request.ProviderAttemptId,
            request.JobConcurrencyToken,
            request.ProviderKey,
            request.ProviderAccountKey,
            executionId,
            $"synthetic-{studioLabel}-readback:{request.ProviderAttemptId:N}",
            UsageCurrencies.Usd,
            ProviderSpendReceiptKind.FinalCost,
            verifiedCostUsd,
            digest,
            ProviderSpendReceiptSource.AuthenticatedReadback);
        receipts.Enqueue(receipt);
        return Task.FromResult<VerifiedProviderSpendReceipt?>(receipt);
    }
}
