using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Notifications;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchSocialLateReceiptWorkerTests
{
    [Theory]
    [InlineData(GenerationJobTypes.SocialGenerate, false)]
    [InlineData(GenerationJobTypes.SocialGenerate, true)]
    [InlineData(GenerationJobTypes.ResearchGenerate, false)]
    [InlineData(GenerationJobTypes.ResearchGenerate, true)]
    public async Task Original_worker_settles_its_claim_after_recovery_holds_a_started_attempt(
        string capability, bool stageFailure)
    {
        var handler = new HeldProviderHandler(capability, stageFailure);
        using var factory = new LateReceiptFactory(handler);
        var jobId = await QueueReservedJobAsync(factory, capability);
        using var original = CreateWorker(factory, cancellationPollMilliseconds: 60_000);
        using var recovery = CreateWorker(factory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await original.StartAsync(timeout.Token);
            var claim = await handler.Started.Task.WaitAsync(timeout.Token);
            Guid attemptId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
                Assert.Equal(claim, attempt.JobConcurrencyToken);
                Assert.False(attempt.ActualProviderCostKnown);
                attemptId = attempt.Id;
                var past = DateTime.UtcNow.AddMinutes(-1);
                Assert.Equal(1, await db.GenerationJobs.Where(row => row.Id == jobId && row.ConcurrencyToken == claim)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimExpiresAt, past)));
            }

            // Expired Started attempts remain held; the original claim and reservation are untouched.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                await recovery.RecoverExpiredClaimsAsync(db,
                    scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>(),
                    scope.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>(),
                    scope.ServiceProvider.GetRequiredService<INotificationEventWriter>(),
                    scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>(), timeout.Token, jobId);
                var heldJob = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == jobId);
                Assert.Equal(GenerationJobStatus.Running, heldJob.Status);
                Assert.Equal(claim, heldJob.ConcurrencyToken);
                Assert.True(heldJob.ClaimExpiresAt.HasValue && heldJob.ClaimExpiresAt.Value < DateTime.UtcNow);
                var heldAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
                Assert.Equal(attemptId, heldAttempt.Id);
                Assert.Equal(claim, heldAttempt.JobConcurrencyToken);
                Assert.Equal(GenerationProviderAttemptStatus.Started, heldAttempt.Status);
                Assert.False(heldAttempt.ActualProviderCostKnown);
                var ledger = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
                Assert.Equal(UsageTransactionStatus.Pending, ledger.Status);
                Assert.False(ledger.ProviderCostKnown);
                Assert.Equal(0m, ledger.ChargedAmount);
                Assert.Equal(1, handler.Dispatches);
                // The hold assertion is complete. Restore this same owner's lease so the normal
                // completion path can settle the provider receipt without changing its claim.
                Assert.Equal(1, await db.GenerationJobs.Where(row => row.Id == jobId && row.ConcurrencyToken == claim)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimExpiresAt, DateTime.UtcNow.AddMinutes(2))));
            }

            handler.Release();
            // The synthetic non-stage-failure response has no outputs, so production correctly
            // finalizes it as NoBillableAsset rather than a successful generation.
            var expectedStatus = GenerationJobStatus.Failed;
            await WaitAsync(factory, db => db.GenerationJobs.AnyAsync(row => row.Id == jobId && row.Status == expectedStatus), timeout.Token);
            using var final = factory.Services.CreateScope();
            var finalDb = final.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var stored = await finalDb.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.Equal(attemptId, stored.Id);
            Assert.Equal(claim, stored.JobConcurrencyToken);
            Assert.True(stored.ActualProviderCostKnown);
            Assert.Equal(HeldProviderHandler.ReceiptUsd, stored.ActualProviderCostUsd);
            var durable = await finalDb.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == jobId);
            Assert.Equal(claim, durable.ConcurrencyToken);
            Assert.Equal(expectedStatus, durable.Status);
            Assert.Equal(stageFailure
                ? capability == GenerationJobTypes.SocialGenerate ? GenerationJobErrorCodes.SocialStorageFailed : GenerationJobErrorCodes.ResearchStorageFailed
                : GenerationJobErrorCodes.NoBillableAsset, durable.ErrorCode);
            Assert.Equal(GenerationProviderAttemptStatus.Failed, stored.Status);
            var reservation = await finalDb.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.True(reservation.ProviderCostKnown);
            Assert.Equal(HeldProviderHandler.ReceiptUsd, reservation.ProviderCostUsd);
            Assert.Equal(1, handler.Dispatches);
        }
        finally
        {
            handler.Release();
            await original.StopAsync(CancellationToken.None);
            await recovery.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(WebReceiptCase.Complete, true)]
    [InlineData(WebReceiptCase.MissingSearch, false)]
    [InlineData(WebReceiptCase.ReportSubtotalWithCompleteJson, false)]
    [InlineData(WebReceiptCase.ChangedAmount, false)]
    [InlineData(WebReceiptCase.DifferentClaim, false)]
    public async Task Late_web_research_records_only_the_original_workers_verified_two_stage_total(WebReceiptCase kind, bool shouldRecord)
    {
        using var factory = new HeldWebResearchFactory(kind);
        var jobId = await QueueReservedJobAsync(factory, GenerationJobTypes.ResearchGenerate, webSources: true);
        using var original = CreateWorker(factory, cancellationPollMilliseconds: 60_000);
        using var recovery = CreateWorker(factory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            await original.StartAsync(timeout.Token);
            var (claim, receipt) = await factory.Ready.Task.WaitAsync(timeout.Token);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.Equal(claim.ConcurrencyToken, attempt.JobConcurrencyToken);
            var past = DateTime.UtcNow.AddMinutes(-1);
            Assert.Equal(1, await db.GenerationJobs.Where(row => row.Id == jobId && row.ConcurrencyToken == claim.ConcurrencyToken)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimExpiresAt, past)
                    .SetProperty(row => row.CancellationRequested, true)));
            await recovery.RecoverExpiredClaimsAsync(db,
                scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>(),
                scope.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>(),
                scope.ServiceProvider.GetRequiredService<INotificationEventWriter>(),
                scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>(), timeout.Token, jobId);
            var heldJob = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == jobId);
            Assert.Equal(GenerationJobStatus.Running, heldJob.Status);
            Assert.Equal(claim.ConcurrencyToken, heldJob.ConcurrencyToken);
            Assert.True(heldJob.CancellationRequested);
            var heldAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.Equal(attempt.Id, heldAttempt.Id);
            Assert.Equal(claim.ConcurrencyToken, heldAttempt.JobConcurrencyToken);
            Assert.Equal(GenerationProviderAttemptStatus.Started, heldAttempt.Status);
            var heldLedger = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.Equal(UsageTransactionStatus.Pending, heldLedger.Status);
            Assert.False(heldLedger.ProviderCostKnown);
            Assert.Equal(0m, heldLedger.ChargedAmount);
            Assert.Equal(1, await db.GenerationJobs.Where(row => row.Id == jobId && row.ConcurrencyToken == claim.ConcurrencyToken)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimExpiresAt, DateTime.UtcNow.AddMinutes(2))));

            factory.Release.TrySetResult();
            // The original worker must first settle cancellation on its current claim. Receipt
            // validation below is idempotent whether its cancellation path has already recorded it.
            await WaitAsync(factory, async context =>
                await context.GenerationJobs.AnyAsync(row => row.Id == jobId && row.Status == GenerationJobStatus.Cancelled)
                && await context.GenerationProviderAttempts.AnyAsync(row => row.GenerationJobId == jobId
                    && row.Status == GenerationProviderAttemptStatus.Cancelled), timeout.Token);
            var durable = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == jobId);
            Assert.Equal(GenerationJobStatus.Cancelled, durable.Status);
            Assert.Equal(claim.ConcurrencyToken, durable.ConcurrencyToken);
            Assert.Equal(shouldRecord, await ResearchSocialProviderReceipt.RecordAsync(db, claim, attempt, receipt, timeout.Token));
            var ledger = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            var stored = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.Equal(attempt.Id, stored.Id);
            Assert.Equal(shouldRecord, stored.ActualProviderCostKnown);
            Assert.Equal(shouldRecord ? 0.10m : (decimal?)null, stored.ActualProviderCostUsd);
            Assert.Equal(shouldRecord, ledger.ProviderCostKnown);
            Assert.Equal(shouldRecord ? 0.10m : 0m, ledger.ProviderCostUsd);
            Assert.Equal(UsageTransactionStatus.Cancelled, ledger.Status);
            Assert.False(ledger.IsBillable);
            Assert.Equal(0m, ledger.ChargedAmount);
            Assert.Equal(0m, ledger.ReversedAmount);
            Assert.Equal(0, await db.GenerationJobOutputs.CountAsync(row => row.GenerationJobId == jobId));
            var replay = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.Equal(ledger.ActualRecordedAt, replay.ActualRecordedAt);
            Assert.Equal(ledger.ProviderCostUsd, replay.ProviderCostUsd);
        }
        finally
        {
            factory.Release.TrySetResult();
            await original.StopAsync(CancellationToken.None);
            await recovery.StopAsync(CancellationToken.None);
        }
    }

    public enum WebReceiptCase { Complete, MissingSearch, ReportSubtotalWithCompleteJson, ChangedAmount, DifferentClaim }

    private sealed class HeldWebResearchFactory(WebReceiptCase kind) : GenerationJobsApiFactory
    {
        internal TaskCompletionSource<(GenerationJob, AiUsageMetadata)> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool WorkerEnabled => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("ResearchGeneration:Enabled", "true");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IResearchSearchProvider>();
                services.AddSingleton<IResearchSearchProvider>(new StageOnlyResearchSearchProvider(kind == WebReceiptCase.MissingSearch
                    ? ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.MissingUsd
                    : ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.ActualUsd));
                services.RemoveAll<IResearchReportProvider>();
                services.AddSingleton<IResearchReportProvider, StageOnlyResearchReportProvider>();
                services.RemoveAll<IGenerationJobHandler>();
                services.AddScoped<ResearchGenerationJobHandler>();
                services.AddScoped<IGenerationJobHandler>(provider => new HoldCompletedResearchHandler(
                    provider.GetRequiredService<ResearchGenerationJobHandler>(), this, kind));
            });
        }
    }

    private sealed class HoldCompletedResearchHandler(ResearchGenerationJobHandler handler, HeldWebResearchFactory gate, WebReceiptCase kind)
        : IGenerationJobHandler
    {
        public bool CanHandle(string jobType) => handler.CanHandle(jobType);

        public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
        {
            var result = await handler.ExecuteAsync(job, progress, cancellationToken);
            var receipt = Assert.IsType<AiUsageMetadata>(result.Usage);
            if (kind == WebReceiptCase.ReportSubtotalWithCompleteJson)
                receipt = JsonSerializer.Deserialize<AiUsageMetadata>(JsonSerializer.Serialize(receipt))! with { ActualCost = 0.06m };
            if (kind == WebReceiptCase.ChangedAmount)
                receipt = receipt with { ActualCost = 0.06m, ProviderReport = (0.06m, "USD") };
            if (kind == WebReceiptCase.DifferentClaim)
                receipt = receipt with { VerifiedWebResearchCost = receipt.VerifiedWebResearchCost! with { ClaimToken = Guid.NewGuid() } };
            gate.Ready.SetResult((job, receipt));
            await gate.Release.Task.WaitAsync(TimeSpan.FromSeconds(45));
            return result with { Usage = receipt };
        }
    }

    private static GenerationJobWorker CreateWorker(GenerationJobsApiFactory factory, int cancellationPollMilliseconds = 20) => new(
        factory.Services.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new GenerationJobOptions { WorkerEnabled = true, WorkerConcurrency = 1, PollIntervalMilliseconds = 50,
            ClaimRecoveryIntervalMilliseconds = 60_000, CancellationPollMilliseconds = cancellationPollMilliseconds, ClaimLeaseMinutes = 2, MaxAutomaticRetries = 3 }),
        NullLogger<GenerationJobWorker>.Instance);

    private static async Task WaitAsync(GenerationJobsApiFactory factory, Func<TaslimDbContext, Task<bool>> observed, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            using var scope = factory.Services.CreateScope();
            if (await observed(scope.ServiceProvider.GetRequiredService<TaslimDbContext>())) return;
            await Task.Delay(40, cancellation);
        }
    }

    private static async Task<Guid> QueueReservedJobAsync(GenerationJobsApiFactory factory, string capability, bool webSources = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = user, UserName = user.ToString("N"), DisplayName = "Synthetic worker" });
        db.Workspaces.Add(new Workspace { Id = workspace, Name = "Synthetic", Slug = workspace.ToString("N"), Type = WorkspaceType.Personal });
        var input = capability == GenerationJobTypes.ResearchGenerate
            ? ResearchGenerationContractMapper.SerializeInput(ResearchGenerationContractMapper.ToInput(new ResearchGenerationRequest
                { WorkspaceId = workspace, Question = "Synthetic question", UseWebSources = webSources }))
            : SocialGenerationContractMapper.SerializeInput(SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
                { WorkspaceId = workspace, Prompt = "Synthetic prompt" }));
        var job = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = workspace, CreatedByUserId = user, JobType = capability,
            InputJson = input, Provider = "synthetic", ProviderModel = "model", Status = GenerationJobStatus.Queued,
            CreatedAt = DateTime.UtcNow, QueuedAt = DateTime.UtcNow };
        db.GenerationJobs.Add(job);
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>().BeginAsync(job);
        return job.Id;
    }

    private sealed class LateReceiptFactory(HeldProviderHandler handler) : GenerationJobsApiFactory
    {
        protected override bool WorkerEnabled => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("SocialGeneration:Enabled", "true");
            builder.UseSetting("ResearchGeneration:Enabled", "true");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGenerationJobHandler>();
                services.AddSingleton<IGenerationJobHandler>(handler);
            });
        }
    }

    private sealed class HeldProviderHandler(string capability, bool stageFailure) : IGenerationJobHandler
    {
        internal const decimal ReceiptUsd = 0.23845678m;
        private int calls;
        private readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Guid> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Dispatches => Volatile.Read(ref calls);
        internal void Release() => finish.TrySetResult();
        public bool CanHandle(string jobType) => jobType == capability;

        public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            Started.TrySetResult(job.ConcurrencyToken);
            // An external provider already accepted this call and can still report spend after lease cancellation.
            await finish.Task.WaitAsync(TimeSpan.FromSeconds(35));
            var receipt = new AiUsageMetadata("synthetic", "model", null, null, null, null, ReceiptUsd, 55, "stop", false,
                Currency: "USD", CostBasis: UsageCostBasis.Actual);
            if (stageFailure && capability == GenerationJobTypes.SocialGenerate)
                throw new SocialGenerationStageException(SocialGenerationStages.Storage, GenerationJobErrorCodes.SocialStorageFailed, "Synthetic stage failure", receipt);
            if (stageFailure)
                throw new ResearchGenerationStageException(ResearchGenerationStages.StorageDocx, GenerationJobErrorCodes.ResearchStorageFailed, "Synthetic stage failure", receipt);
            return new GenerationHandlerResult("{}", [], receipt);
        }
    }
}
