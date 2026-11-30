using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class GenerationProjectExposureWorkerTests
{
    private const decimal ActualCost = 0.80m;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Returned_document_cost_blocks_admission_before_publication_and_survives_cancellation(bool sharedOnly) =>
        CheckPublicationInterleavingAsync(replaceClaim: false, sharedOnly: sharedOnly);

    [Fact]
    public Task Losing_the_claim_after_a_provider_receipt_preserves_the_old_attempt_and_replacement_job() =>
        CheckPublicationInterleavingAsync(replaceClaim: true);

    private static async Task CheckPublicationInterleavingAsync(bool replaceClaim, bool sharedOnly = false)
    {
        var publisher = new DelayedPublicationAssetPublisher();
        using var app = new GenerationJobsApiFactory();
        using var host = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGenerationJobHandler>();
            services.AddSingleton<IGenerationJobHandler>(new DocumentWithReceipt());
            services.RemoveAll<IGeneratedAssetPublisher>();
            services.AddSingleton<IGeneratedAssetPublisher>(publisher);
            services.PostConfigure<GenerationBudgetOptions>(options =>
            {
                options.Enabled = true;
                if (sharedOnly) options.UserEstimatedCostCeilingUsd = 1m;
                else options.ProjectEstimatedCostCeilingUsd = 1m;
            });
        }));

        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), DisplayName = "Worker fixture", CreatedAt = now, UpdatedAt = now };
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Worker fixture", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now };
        var project = new Project { Id = Guid.NewGuid(), WorkspaceId = workspace.Id, Name = "Capped project", CreatedAt = now, UpdatedAt = now };
        var first = Job(user.Id, project, GenerationJobStatus.Queued, 0.10m, now);
        var next = Job(user.Id, project, GenerationJobStatus.Pending, 0.30m, now);
        var replacementToken = Guid.NewGuid();
        Guid originalToken;
        Guid originalAttemptId;
        try
        {
            await using (var seed = host.Services.CreateAsyncScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<TaslimDbContext>();
                db.AddRange(user, workspace, project, first, next,
                    new WorkspaceMember { Id = Guid.NewGuid(), UserId = user.Id, WorkspaceId = workspace.Id, Role = WorkspaceRole.Owner, JoinedAt = now });
                await db.SaveChangesAsync();
                await seed.ServiceProvider.GetRequiredService<IGenerationJobUsageService>().BeginAsync(first, 0.10m);
            }

            await publisher.PublicationEntered.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(first.Id, publisher.PreparedJobId);
            await using var concurrent = host.Services.CreateAsyncScope();
            var observer = concurrent.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = await observer.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == first.Id);
            originalToken = attempt.JobConcurrencyToken;
            originalAttemptId = attempt.Id;
            Assert.Equal(GenerationProviderAttemptStatus.Started, attempt.Status);
            Assert.True(attempt.ActualProviderCostKnown);
            Assert.Equal(ActualCost, attempt.ActualProviderCostUsd);
            var estimate = new GenerationCostEstimate(true, 0.30m, UsageCurrencies.Usd, "fixture", now, "fixture", []);
            var budget = concurrent.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
            var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => budget.BeginAttemptAsync(next, "fixture", "document", estimate));
            Assert.Equal(sharedOnly ? "USER_COST_CAP_EXCEEDED" : "PROJECT_COST_CAP_EXCEEDED", rejection.Code);
            Assert.False(await observer.GenerationProviderAttempts.AnyAsync(row => row.GenerationJobId == next.Id));

            if (replaceClaim)
            {
                var transferred = await observer.GenerationJobs.Where(row => row.Id == first.Id
                        && row.Status == GenerationJobStatus.Running && row.ConcurrencyToken == originalToken)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(row => row.ConcurrencyToken, replacementToken)
                        .SetProperty(row => row.Provider, "replacement-provider")
                        .SetProperty(row => row.ProviderModel, "replacement-model")
                        .SetProperty(row => row.ClaimExpiresAt, now.AddMinutes(5)));
                Assert.Equal(1, transferred);
            }
            else
            {
                var jobs = concurrent.ServiceProvider.GetRequiredService<IGenerationJobService>();
                Assert.Equal(GenerationJobCancelResult.CancellationRequested, await jobs.CancelAsync(user.Id, first.Id));
            }
        }
        finally
        {
            publisher.ReleasePublication();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var settled = host.Services.CreateAsyncScope();
        var durable = settled.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var expectedJobStatus = replaceClaim ? GenerationJobStatus.Running : GenerationJobStatus.Cancelled;
        while (!await durable.GenerationJobs.AnyAsync(row => row.Id == first.Id && row.Status == expectedJobStatus
            && durable.GenerationProviderAttempts.Any(attempt => attempt.Id == originalAttemptId && attempt.Status == GenerationProviderAttemptStatus.Cancelled), timeout.Token))
            await Task.Delay(20, timeout.Token);
        var finalJob = await durable.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == first.Id);
        if (replaceClaim)
        {
            Assert.Equal(replacementToken, finalJob.ConcurrencyToken);
            Assert.Equal("replacement-provider", finalJob.Provider);
            Assert.Equal("replacement-model", finalJob.ProviderModel);
            Assert.False(finalJob.CancellationRequested);
            Assert.Null(finalJob.CompletedAt);
            Assert.Null(finalJob.CancelledAt);
            Assert.Null(finalJob.ResultJson);
        }
        var cancelledAttempt = await durable.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == first.Id);
        Assert.Equal(originalAttemptId, cancelledAttempt.Id);
        Assert.Equal(originalToken, cancelledAttempt.JobConcurrencyToken);
        Assert.Equal(GenerationProviderAttemptStatus.Cancelled, cancelledAttempt.Status);
        Assert.True(cancelledAttempt.ActualProviderCostKnown);
        Assert.Equal(ActualCost, cancelledAttempt.ActualProviderCostUsd);
        var usage = await durable.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == first.Id);
        Assert.Equal(replaceClaim ? UsageTransactionStatus.Pending : UsageTransactionStatus.Cancelled, usage.Status);
        Assert.False(usage.IsBillable);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(await durable.GenerationJobOutputs.AnyAsync(row => row.GenerationJobId == first.Id));
        Assert.False(await durable.Assets.AnyAsync(row => row.SourceGenerationJobId == first.Id));
        Assert.Equal(1, publisher.DiscardCallCount);
    }

    private static GenerationJob Job(Guid userId, Project project, GenerationJobStatus status, decimal estimate, DateTime now) => new()
    {
        Id = Guid.NewGuid(), WorkspaceId = project.WorkspaceId, ProjectId = project.Id, CreatedByUserId = userId,
        JobType = GenerationJobTypes.DocumentGenerate, Status = status, RequestId = Guid.NewGuid().ToString("N"),
        EstimatedProviderCostKnown = true, EstimatedProviderCostUsd = estimate, CreatedAt = now, QueuedAt = now,
    };

    private sealed class DocumentWithReceipt : IGenerationJobHandler
    {
        public bool CanHandle(string jobType) => jobType == GenerationJobTypes.DocumentGenerate;

        public Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
        {
            var receipt = new AiUsageMetadata("fixture", "document", null, null, null, 0.10m, ActualCost, 1, "completed", true,
                Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual);
            var output = new GenerationHandlerOutput("document", null, "{}", Asset: new GeneratedAssetDescriptor("Fixture", null, AssetTypes.Document));
            return Task.FromResult(new GenerationHandlerResult("{}", [output], receipt));
        }
    }
}
