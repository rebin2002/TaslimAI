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
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchSocialLateReceiptWorkerTests
{
    [Theory]
    [InlineData(GenerationJobTypes.SocialGenerate, false)]
    [InlineData(GenerationJobTypes.SocialGenerate, true)]
    [InlineData(GenerationJobTypes.ResearchGenerate, false)]
    [InlineData(GenerationJobTypes.ResearchGenerate, true)]
    public async Task Original_worker_preserves_real_provider_receipt_after_another_worker_recovers_its_claim(
        string capability, bool stageFailure)
    {
        var handler = new HeldProviderHandler(capability, stageFailure);
        using var factory = new LateReceiptFactory(handler);
        var jobId = await QueueReservedJobAsync(factory, capability);
        using var original = CreateWorker(factory);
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

            // Recovery takes its first sweep now, while the old provider call is waiting to return.
            await recovery.StartAsync(timeout.Token);
            await WaitAsync(factory, db => db.GenerationJobs.AnyAsync(row => row.Id == jobId
                && row.Status == GenerationJobStatus.Failed && row.ErrorCode == GenerationJobErrorCodes.ProviderOutcomeUnconfirmed), timeout.Token);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var ledger = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
                Assert.Equal(UsageTransactionStatus.Failed, ledger.Status);
                Assert.False(ledger.ProviderCostKnown);
                Assert.Equal(0m, ledger.ChargedAmount);
                Assert.False(await db.GenerationProviderAttempts.AnyAsync(row => row.Id == attemptId && row.ActualProviderCostKnown));
            }

            handler.Release();
            await WaitAsync(factory, db => db.UsageTransactions.AnyAsync(row => row.GenerationJobId == jobId
                && row.ProviderCostKnown && row.ProviderCostUsd == HeldProviderHandler.ReceiptUsd), timeout.Token);
            using var final = factory.Services.CreateScope();
            var finalDb = final.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var stored = await finalDb.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.Equal(attemptId, stored.Id);
            Assert.Equal(claim, stored.JobConcurrencyToken);
            Assert.True(stored.ActualProviderCostKnown);
            Assert.Equal(HeldProviderHandler.ReceiptUsd, stored.ActualProviderCostUsd);
            var durable = await finalDb.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == jobId);
            Assert.NotEqual(claim, durable.ConcurrencyToken);
            Assert.Equal(GenerationJobStatus.Failed, durable.Status);
            Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeUnconfirmed, durable.ErrorCode);
            var reservation = await finalDb.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == jobId);
            Assert.Equal(UsageTransactionStatus.Failed, reservation.Status);
            Assert.False(reservation.IsBillable);
            Assert.Equal(0m, reservation.ChargedAmount);
            Assert.Equal(0m, reservation.ReversedAmount);
            Assert.False(await finalDb.GenerationJobOutputs.AnyAsync(row => row.GenerationJobId == jobId));
            Assert.Equal(1, handler.Dispatches);
        }
        finally
        {
            handler.Release();
            await original.StopAsync(CancellationToken.None);
            await recovery.StopAsync(CancellationToken.None);
        }
    }

    private static GenerationJobWorker CreateWorker(LateReceiptFactory factory) => new(
        factory.Services.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new GenerationJobOptions { WorkerEnabled = true, WorkerConcurrency = 1, PollIntervalMilliseconds = 60_000,
            ClaimRecoveryIntervalMilliseconds = 60_000, CancellationPollMilliseconds = 20, ClaimLeaseMinutes = 2, MaxAutomaticRetries = 3 }),
        NullLogger<GenerationJobWorker>.Instance);

    private static async Task WaitAsync(LateReceiptFactory factory, Func<TaslimDbContext, Task<bool>> observed, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            using var scope = factory.Services.CreateScope();
            if (await observed(scope.ServiceProvider.GetRequiredService<TaslimDbContext>())) return;
            await Task.Delay(40, cancellation);
        }
    }

    private static async Task<Guid> QueueReservedJobAsync(LateReceiptFactory factory, string capability)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = user, UserName = user.ToString("N"), DisplayName = "Synthetic worker" });
        db.Workspaces.Add(new Workspace { Id = workspace, Name = "Synthetic", Slug = workspace.ToString("N"), Type = WorkspaceType.Personal });
        var input = capability == GenerationJobTypes.ResearchGenerate
            ? ResearchGenerationContractMapper.SerializeInput(ResearchGenerationContractMapper.ToInput(new ResearchGenerationRequest
                { WorkspaceId = workspace, Question = "Synthetic question", UseWebSources = false }))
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
