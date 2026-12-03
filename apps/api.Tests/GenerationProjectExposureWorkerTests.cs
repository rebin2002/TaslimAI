using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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

    [Fact]
    public async Task Recovered_shared_user_reservation_in_another_workspace_blocks_before_handler_dispatch()
    {
        var handler = new CountingDocumentHandler();
        using var app = new DocumentEnabledGenerationJobsApiFactory();
        using var host = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGenerationJobHandler>();
            services.AddSingleton<IGenerationJobHandler>(handler);
            services.PostConfigure<GenerationBudgetOptions>(options =>
            {
                options.Enabled = true;
                options.UserEstimatedCostCeilingUsd = 1m;
            });
        }));

        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = userId,
            UserName = $"budget-{userId:N}@example.test",
            NormalizedUserName = $"BUDGET-{userId:N}@EXAMPLE.TEST",
            Email = $"budget-{userId:N}@example.test",
            NormalizedEmail = $"BUDGET-{userId:N}@EXAMPLE.TEST",
            DisplayName = "Shared budget test",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var firstWorkspace = new Workspace
        {
            Id = Guid.NewGuid(), Name = "Recovered workspace", Slug = $"recovered-{Guid.NewGuid():N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var secondWorkspace = new Workspace
        {
            Id = Guid.NewGuid(), Name = "Dispatch workspace", Slug = $"dispatch-{Guid.NewGuid():N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var interruptedJobId = Guid.NewGuid();
        var oldClaimToken = Guid.NewGuid();
        var interruptedJob = new GenerationJob
        {
            Id = interruptedJobId,
            WorkspaceId = firstWorkspace.Id,
            CreatedByUserId = userId,
            JobType = GenerationJobTypes.DocumentGenerate,
            Status = GenerationJobStatus.Failed,
            InputJson = "{}",
            ConcurrencyToken = Guid.NewGuid(), // Recovery replaced the claim; the attempt keeps the old token.
            CreatedAt = now,
            FailedAt = now,
        };
        var interruptedAttempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = interruptedJobId,
            JobConcurrencyToken = oldClaimToken,
            IdempotencyKey = $"generation:{interruptedJobId:N}:attempt:1",
            AttemptNumber = 1,
            Provider = "synthetic",
            Capability = GenerationJobTypes.DocumentGenerate,
            Status = GenerationProviderAttemptStatus.Started,
            ResultClassification = "Started",
            Currency = UsageCurrencies.Usd,
            StartedAt = now,
            FinalizationKey = $"generation:{interruptedJobId:N}:finalization:1",
            EstimatedProviderCostUsd = 0.80m,
            EstimatedProviderCostKnown = true,
        };
        var blockedJobId = Guid.NewGuid();
        var blockedJob = new GenerationJob
        {
            Id = blockedJobId,
            WorkspaceId = secondWorkspace.Id,
            CreatedByUserId = userId,
            JobType = GenerationJobTypes.DocumentGenerate,
            Status = GenerationJobStatus.Queued,
            InputJson = "{}",
            ConcurrencyToken = Guid.NewGuid(),
            EstimatedProviderCostUsd = 0.30m,
            EstimatedProviderCostKnown = true,
            CreatedAt = now,
            QueuedAt = now,
        };
        await using (var seed = host.Services.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await using var seedTransaction = await db.Database.BeginTransactionAsync();
            db.AddRange(user, firstWorkspace, secondWorkspace, interruptedJob, interruptedAttempt, blockedJob);
            await db.SaveChangesAsync();
            await seed.ServiceProvider.GetRequiredService<IGenerationJobUsageService>().BeginAsync(blockedJob, 0.30m);
            await seedTransaction.CommitAsync();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var observer = host.Services.CreateAsyncScope();
        var observedDb = observer.ServiceProvider.GetRequiredService<TaslimDbContext>();
        GenerationJob? terminal = null;
        while (timeout.Token.CanBeCanceled)
        {
            terminal = await observedDb.GenerationJobs.AsNoTracking().SingleAsync(job => job.Id == blockedJobId, timeout.Token);
            if (terminal.Status is GenerationJobStatus.Failed or GenerationJobStatus.Succeeded or GenerationJobStatus.Cancelled)
                break;
            await Task.Delay(25, timeout.Token);
        }

        Assert.NotNull(terminal);
        Assert.Equal(GenerationJobStatus.Failed, terminal.Status);
        Assert.Equal("USER_COST_CAP_EXCEEDED", terminal.ErrorCode);
        Assert.Equal(0, handler.Calls);
        Assert.False(await observedDb.GenerationProviderAttempts.AnyAsync(attempt => attempt.GenerationJobId == blockedJobId, timeout.Token));
        var persistedReservation = await observedDb.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(attempt => attempt.Id == interruptedAttempt.Id, timeout.Token);
        Assert.Equal(oldClaimToken, persistedReservation.JobConcurrencyToken);
        Assert.Equal(GenerationProviderAttemptStatus.Started, persistedReservation.Status);
        Assert.Equal(0.80m, persistedReservation.EstimatedProviderCostUsd);
    }

    private static async Task CheckPublicationInterleavingAsync(bool replaceClaim, bool sharedOnly = false)
    {
        var publisher = new DelayedPublicationAssetPublisher();
        using var app = new DocumentEnabledGenerationJobsApiFactory();
        using var host = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGenerationJobHandler>();
            services.AddSingleton<IGenerationJobHandler>(new DocumentWithReceipt());
            SyntheticProviderSpendReceiptTestRegistration.AddNullReceiptVerifierForUnknownProvider(services);
            services.RemoveAll<IProviderSpendReceiptVerifier>();
            services.AddSingleton<IProviderSpendReceiptVerifier>(new SyntheticDocumentCancellationSpendReceiptVerifier(ActualCost));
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
        var next = Job(user.Id, project, GenerationJobStatus.Running, 0.30m, now);
        var replacementToken = Guid.NewGuid();
        Guid originalToken;
        Guid originalAttemptId;
        try
        {
            await using (var seed = host.Services.CreateAsyncScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<TaslimDbContext>();
                await using var seedTransaction = await db.Database.BeginTransactionAsync();
                db.AddRange(user, workspace, project, first, next,
                    new WorkspaceMember { Id = Guid.NewGuid(), UserId = user.Id, WorkspaceId = workspace.Id, Role = WorkspaceRole.Owner, JoinedAt = now });
                await db.SaveChangesAsync();
                var usageService = seed.ServiceProvider.GetRequiredService<IGenerationJobUsageService>();
                await usageService.BeginAsync(first, 0.10m);
                await usageService.BeginAsync(next, 0.30m);
                await seedTransaction.CommitAsync();
            }

            await publisher.PublicationEntered.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(first.Id, publisher.PreparedJobId);
            await using var concurrent = host.Services.CreateAsyncScope();
            var observer = concurrent.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = await observer.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == first.Id);
            originalToken = attempt.JobConcurrencyToken;
            originalAttemptId = attempt.Id;
            Assert.Equal(GenerationProviderAttemptStatus.Started, attempt.Status);
            Assert.True(attempt.ProviderSpendReceiptVerified);
            Assert.Null(attempt.CompletedAt);
            Assert.True(attempt.ActualProviderCostKnown);
            Assert.Equal(ActualCost, attempt.ActualProviderCostUsd);
            var estimate = new GenerationCostEstimate(true, 0.30m, UsageCurrencies.Usd, "fixture", now, "fixture", []);
            var budget = concurrent.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
            // A competing adapter finalizer cannot erase the authenticated amount.
            await budget.CompleteAttemptAsync(attempt, 0m, true, GenerationProviderAttemptStatus.NotDispatched);
            var stillActive = await observer.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.Id == attempt.Id);
            Assert.Equal(GenerationProviderAttemptStatus.Started, stillActive.Status);
            Assert.True(stillActive.ProviderSpendReceiptVerified);
            Assert.Equal(ActualCost, stillActive.ActualProviderCostUsd);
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
        if (replaceClaim)
        {
            var estimate = new GenerationCostEstimate(true, 0.30m, UsageCurrencies.Usd, "fixture", now, "fixture", []);
            var workspaceBudget = new GenerationBudgetService(durable, Options.Create(new GenerationBudgetOptions
            {
                Enabled = true,
                WorkspaceInternalSafetyCeilingUsd = 1m,
            }), NullLogger<GenerationBudgetService>.Instance);
            var workspaceRejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
                workspaceBudget.BeginAttemptAsync(next, "fixture", "document", estimate, timeout.Token));
            Assert.Equal("WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", workspaceRejection.Code);
            Assert.False(await durable.GenerationProviderAttempts.AnyAsync(attempt => attempt.GenerationJobId == next.Id, timeout.Token));

            var secondWorkspace = new Workspace
            {
                Id = Guid.NewGuid(), Name = "Cross-workspace user cap", Slug = Guid.NewGuid().ToString("N"),
                Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
            };
            var crossWorkspaceCandidate = new GenerationJob
            {
                Id = Guid.NewGuid(), WorkspaceId = secondWorkspace.Id, CreatedByUserId = user.Id,
                JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
                RequestId = Guid.NewGuid().ToString("N"), InputJson = "{}", ConcurrencyToken = Guid.NewGuid(),
                EstimatedProviderCostKnown = true, EstimatedProviderCostUsd = 0.30m, CreatedAt = now, QueuedAt = now,
            };
            durable.AddRange(secondWorkspace, crossWorkspaceCandidate);
            await durable.SaveChangesAsync(timeout.Token);
            await settled.ServiceProvider.GetRequiredService<IGenerationJobUsageService>()
                .BeginAsync(crossWorkspaceCandidate, 0.30m, timeout.Token);
            var userBudget = new GenerationBudgetService(durable, Options.Create(new GenerationBudgetOptions
            {
                Enabled = true,
                UserEstimatedCostCeilingUsd = 1m,
            }), NullLogger<GenerationBudgetService>.Instance);
            var userRejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
                userBudget.BeginAttemptAsync(crossWorkspaceCandidate, "fixture", "document", estimate, timeout.Token));
            Assert.Equal("USER_COST_CAP_EXCEEDED", userRejection.Code);
            Assert.False(await durable.GenerationProviderAttempts.AnyAsync(attempt => attempt.GenerationJobId == crossWorkspaceCandidate.Id, timeout.Token));
        }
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
            var receipt = new AiUsageMetadata("fixture", "document", null, null, null, 0.10m, 0.17m, 1, "completed", true,
                Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual);
            var output = new GenerationHandlerOutput("document", null, "{}", Asset: new GeneratedAssetDescriptor("Fixture", null, AssetTypes.Document));
            return Task.FromResult(new GenerationHandlerResult("{}", [output], receipt));
        }
    }

    private sealed class CountingDocumentHandler : IGenerationJobHandler
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public bool CanHandle(string jobType) => jobType == GenerationJobTypes.DocumentGenerate;

        public Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("The paid Document handler must not execute for an exhausted shared budget.");
        }
    }

    private sealed class DocumentEnabledGenerationJobsApiFactory : GenerationJobsApiFactory
    {
        protected override bool DocumentEnabled => true;
    }
}
