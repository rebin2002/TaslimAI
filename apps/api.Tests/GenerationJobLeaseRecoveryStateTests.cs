using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Notifications;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

// Focused regressions for the shared ("provider-free") generation-job resume path:
// when a worker's lease expires, the recovery sweep resumes the stalled job by
// requeueing it. The requeued attempt executes the handler from the beginning,
// so the dead attempt's progress must not survive the Running -> Queued
// transition. The poison terminal (Running -> Failed) keeps the last attempt's
// progress so failure displays retain the point where the job died.

public sealed class GenerationJobLeaseRecoveryStateFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ResearchGeneration:Enabled", "true");
        builder.UseSetting("SocialGeneration:Enabled", "true");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGenerationJobHandler>();
            services.AddSingleton<IGenerationJobHandler, BlockingGenerationJobHandler>();
        });
    }
}

public sealed class BlockingGenerationJobHandler : IGenerationJobHandler
{
    private readonly ConcurrentDictionary<Guid, int> dispatches = new();

    public bool CanHandle(string jobType) => true;

    public int DispatchCount(Guid jobId) => dispatches.TryGetValue(jobId, out var count) ? count : 0;

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        dispatches.AddOrUpdate(job.Id, 1, (_, count) => count + 1);
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("The blocking recovery-test handler must be cancelled before it completes.");
    }
}

public sealed class GenerationJobLeaseRecoveryStateTests : IClassFixture<GenerationJobLeaseRecoveryStateFactory>
{
    private readonly GenerationJobLeaseRecoveryStateFactory factory;

    public GenerationJobLeaseRecoveryStateTests(GenerationJobLeaseRecoveryStateFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Lease_recovery_requeues_the_stalled_job_with_reset_attempt_progress()
    {
        using var client = factory.CreateClient();
        var workspaceId = await RegisterAsync(client);
        var stalled = await CreateJobAsync(client, workspaceId, "recovery-progress-stalled");
        var blocker = await CreateJobAsync(client, workspaceId, "recovery-progress-blocker");

        Guid staleToken;
        var claimStart = DateTime.UtcNow;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = await db.GenerationJobs.FirstAsync(item => item.Id == stalled.Id);
            job.Status = GenerationJobStatus.Running;
            job.StartedAt = claimStart.AddMinutes(-5);
            job.ProgressPercent = 40;
            job.ClaimExpiresAt = claimStart.AddMinutes(-1); // expired lease: stuck Running
            staleToken = job.ConcurrencyToken;
            await db.SaveChangesAsync();
        }

        // A single manually owned worker generation performs the expired-claim
        // recovery sweep on its first iteration, then claims the oldest queued
        // job. The blocker's handler never returns, so the recovered job stays
        // Queued while it is observed.
        using var stopping = new CancellationTokenSource();
        var worker = CreateWorker(maxAutomaticRetries: 3);
        await StartWorkerAsync(worker, stopping.Token);

        var resumed = await WaitForStatusAsync(client, stalled.Id, "Queued");
        Assert.Equal("Queued", resumed.Status);
        Assert.Equal(0, resumed.ProgressPercent);
        Assert.Equal(1, resumed.RetryCount);
        Assert.False(resumed.CancellationRequested);
        Assert.Null(resumed.ErrorCode);
        Assert.Null(resumed.ErrorMessage);
        Assert.NotNull(resumed.QueuedAt);
        Assert.True(resumed.QueuedAt > claimStart);
        Assert.True(resumed.CreatedAt < resumed.QueuedAt);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var durable = await db.GenerationJobs.AsNoTracking().FirstAsync(item => item.Id == stalled.Id);
            Assert.Equal(GenerationJobStatus.Queued, durable.Status);
            Assert.Equal(0, durable.ProgressPercent);
            Assert.Null(durable.StartedAt);
            Assert.Null(durable.ClaimExpiresAt);
            Assert.False(durable.CancellationRequested);
            Assert.NotEqual(staleToken, durable.ConcurrencyToken);
        }

        // The worker is parked on the blocker; the recovered job was not claimed.
        var blockerState = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{blocker.Id}");
        Assert.Equal("Running", blockerState!.Status);

        stopping.Cancel();
        await StopWorkerAsync(worker);
    }

    [Fact]
    public async Task Expired_movie_claim_with_a_persisted_provider_operation_remains_held()
    {
        // The Movie handler can still issue remote CancelAsync after losing its
        // generation claim, so a durable provider ID alone is not safe to reattach.
        var now = DateTime.UtcNow;
        var workspaceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var clipId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var claimToken = Guid.NewGuid();
        var providerJobId = "persisted-provider-operation";
        var workspace = new Workspace
        {
            Id = workspaceId,
            Name = "Movie recovery hold",
            Slug = $"movie-recovery-{workspaceId:N}",
            Type = WorkspaceType.Personal,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var user = new ApplicationUser
        {
            Id = userId,
            UserName = $"movie-recovery-{userId:N}@example.test",
            NormalizedUserName = $"MOVIE-RECOVERY-{userId:N}@EXAMPLE.TEST",
            Email = $"movie-recovery-{userId:N}@example.test",
            NormalizedEmail = $"MOVIE-RECOVERY-{userId:N}@EXAMPLE.TEST",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            DisplayName = "Movie recovery hold",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var movie = new MovieProject
        {
            Id = projectId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            Title = "Recovery hold project",
            Description = "Provider-free recovery fixture.",
            DurationSeconds = 5,
            CreatedAt = now,
            UpdatedAt = now,
            Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), MovieProjectId = projectId, UpdatedAt = now },
        };
        var clip = new MovieClip
        {
            Id = clipId,
            MovieProjectId = projectId,
            GenerationJobId = jobId,
            Status = MovieClipStatuses.Generating,
            ProviderKey = "synthetic-provider",
            ProviderClipId = providerJobId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var input = new MovieGenerationInput(
            MovieStudioOperations.SceneClip,
            projectId,
            clipId,
            null,
            null,
            "Synthetic recovery hold",
            5,
            "16:9",
            "cinematic",
            "en",
            null,
            null,
            null,
            null);
        var job = new GenerationJob
        {
            Id = jobId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            JobType = GenerationJobTypes.MovieClipGenerate,
            Status = GenerationJobStatus.Running,
            InputJson = JsonSerializer.Serialize(input),
            EstimatedProviderCostUsd = 0m,
            EstimatedProviderCostKnown = true,
            ConcurrencyToken = claimToken,
            ClaimExpiresAt = now.AddMinutes(-1),
            CreatedAt = now.AddMinutes(-5),
            QueuedAt = now.AddMinutes(-4),
            StartedAt = now.AddMinutes(-3),
        };

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.AddRange(
            workspace,
            user,
            new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspaceId,
                UserId = userId,
                Role = WorkspaceRole.Owner,
                JoinedAt = now,
            },
            movie,
            clip,
            job,
            new MovieVideoProviderExecution
            {
                Id = Guid.NewGuid(),
                GenerationJobId = jobId,
                MovieClipId = clipId,
                ProviderKey = "synthetic-provider",
                ProviderJobId = providerJobId,
                Status = MovieVideoExecutionStatuses.Queued,
                AttemptCount = 1,
                CreatedAt = now,
                UpdatedAt = now,
            },
            new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(),
                GenerationJobId = jobId,
                JobConcurrencyToken = claimToken,
                IdempotencyKey = $"generation:{jobId:N}:attempt:1",
                Capability = GenerationJobTypes.MovieClipGenerate,
                AttemptNumber = 1,
                Provider = "synthetic-provider",
                Model = "video-test",
                ProviderExecutionId = providerJobId,
                Status = GenerationProviderAttemptStatus.Started,
                ResultClassification = "Started",
                EstimatedProviderCostUsd = 0m,
                EstimatedProviderCostKnown = true,
                FinalizationKey = $"generation:{jobId:N}:attempt:1",
                Currency = UsageCurrencies.Usd,
                StartedAt = now,
            });
        await db.SaveChangesAsync();
        var reservation = await scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>()
            .BeginAsync(job, 0m, CancellationToken.None);

        var worker = CreateWorker(maxAutomaticRetries: 3);
        await worker.RecoverExpiredClaimsAsync(
            db,
            scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>(),
            new MovieVideoExecutionStore(db, Options.Create(new MovieVideoOptions())),
            scope.ServiceProvider.GetRequiredService<INotificationEventWriter>(),
            scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>(),
            CancellationToken.None);

        var held = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        Assert.Equal(GenerationJobStatus.Queued, held.Status);
        Assert.Equal(1, held.RetryCount);
        Assert.NotEqual(claimToken, held.ConcurrencyToken);
        Assert.Null(held.ClaimExpiresAt);
        var heldAttempt = await db.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == jobId);
        Assert.Equal(GenerationProviderAttemptStatus.Started, heldAttempt.Status);
        Assert.Equal(held.ConcurrencyToken, heldAttempt.JobConcurrencyToken);
        Assert.Equal(providerJobId, heldAttempt.ProviderExecutionId);
        var persistedOperation = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync(item => item.GenerationJobId == jobId);
        Assert.Equal(providerJobId, persistedOperation.ProviderJobId);
        Assert.Equal(1, persistedOperation.AttemptCount);
        Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
        Assert.Equal(0m, reservation.ChargedAmount);
        Assert.Equal(1, await db.GenerationProviderAttempts.AsNoTracking().CountAsync(item => item.GenerationJobId == jobId));
        Assert.Equal(1, await db.MovieVideoProviderExecutions.AsNoTracking().CountAsync(item => item.GenerationJobId == jobId));
    }

    [Fact]
    public async Task Lease_poison_terminalizes_the_stalled_job_and_keeps_the_dead_attempt_progress()
    {
        using var client = factory.CreateClient();
        var workspaceId = await RegisterAsync(client);
        var stalled = await CreateJobAsync(client, workspaceId, "recovery-poison-progress");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = await db.GenerationJobs.FirstAsync(item => item.Id == stalled.Id);
            job.Status = GenerationJobStatus.Running;
            job.StartedAt = DateTime.UtcNow.AddMinutes(-5);
            job.ProgressPercent = 77;
            job.RetryCount = 3; // at the default bounded automatic-retry limit
            job.ClaimExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        using var stopping = new CancellationTokenSource();
        var worker = CreateWorker(maxAutomaticRetries: 3);
        await StartWorkerAsync(worker, stopping.Token);

        var poisoned = await WaitForStatusAsync(client, stalled.Id, "Failed");
        Assert.Equal("Failed", poisoned.Status);
        Assert.Equal(77, poisoned.ProgressPercent);
        Assert.Equal(GenerationJobErrorCodes.Poisoned, poisoned.ErrorCode);
        Assert.NotNull(poisoned.FailedAt);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var durable = await db.GenerationJobs.AsNoTracking().FirstAsync(item => item.Id == stalled.Id);
            Assert.Null(durable.ClaimExpiresAt);

            // The reservation is finalized as failed with zero customer charge.
            var usage = await db.UsageTransactions.AsNoTracking()
                .SingleAsync(item => item.RequestId == $"generation:{stalled.Id:N}");
            Assert.Equal(UsageTransactionStatus.Failed, usage.Status);
            Assert.Equal(0m, usage.ChargedAmount);
        }

        stopping.Cancel();
        await StopWorkerAsync(worker);
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate, false, 0)]
    [InlineData(GenerationJobTypes.SocialGenerate, false, 0)]
    [InlineData(GenerationJobTypes.ResearchGenerate, true, 0)]
    [InlineData(GenerationJobTypes.SocialGenerate, true, 0)]
    [InlineData(GenerationJobTypes.ResearchGenerate, false, 3)]
    [InlineData(GenerationJobTypes.SocialGenerate, false, 3)]
    public async Task Expired_paid_provider_attempt_with_unknown_cost_is_not_redispatched_or_manually_retried(
        string jobType, bool cancellationRequested, int priorRetries)
    {
        using var client = factory.CreateClient();
        var workspaceId = await RegisterAsync(client);
        var stalled = await CreateJobAsync(client, workspaceId, $"unknown-cost-{jobType}", jobType);
        var handler = factory.Services.GetServices<IGenerationJobHandler>().OfType<BlockingGenerationJobHandler>().Single();

        Guid staleToken;
        var claimStart = DateTime.UtcNow;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = await db.GenerationJobs.FirstAsync(item => item.Id == stalled.Id);
            job.Status = GenerationJobStatus.Running;
            job.StartedAt = claimStart.AddMinutes(-5);
            job.ProgressPercent = 35;
            job.CancellationRequested = cancellationRequested;
            job.RetryCount = priorRetries;
            job.ClaimExpiresAt = claimStart.AddMinutes(-1);
            staleToken = job.ConcurrencyToken;
            db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(),
                GenerationJobId = job.Id,
                JobConcurrencyToken = staleToken,
                IdempotencyKey = $"generation:{job.Id:N}:accepted-lease-test",
                Capability = jobType,
                AttemptNumber = 1,
                Provider = "synthetic-provider",
                ProviderExecutionId = "synthetic-accepted-operation",
                Status = GenerationProviderAttemptStatus.Cancelled,
                ResultClassification = nameof(GenerationProviderAttemptStatus.Cancelled),
                ActualProviderCostKnown = false,
                FinalizationKey = $"generation:{job.Id:N}:accepted-lease-test",
                StartedAt = claimStart.AddMinutes(-4),
                CompletedAt = claimStart.AddMinutes(-3),
            });
            await db.SaveChangesAsync();
        }

        using var stopping = new CancellationTokenSource();
        var worker = CreateWorker(maxAutomaticRetries: 3);
        var workerStarted = false;
        try
        {
            await StartWorkerAsync(worker, stopping.Token);
            workerStarted = true;

            // If recovery requeues this expired accepted attempt, the blocking
            // synthetic handler records that duplicate dispatch without any provider call.
            var recovered = await WaitForFailureOrDuplicateDispatchAsync(client, stalled.Id, handler);
            Assert.Equal(0, handler.DispatchCount(stalled.Id));
            Assert.Equal(cancellationRequested ? "Cancelled" : "Failed", recovered.Status);
            Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeUnconfirmed, recovered.ErrorCode);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var durable = await db.GenerationJobs.AsNoTracking().FirstAsync(item => item.Id == stalled.Id);
                var attempt = await db.GenerationProviderAttempts.AsNoTracking()
                    .SingleAsync(item => item.GenerationJobId == stalled.Id && item.JobConcurrencyToken == staleToken);
                var usageRows = await db.UsageTransactions.AsNoTracking()
                    .Where(item => item.GenerationJobId == stalled.Id || item.RequestId == $"generation:{stalled.Id:N}")
                    .ToListAsync();

                Assert.Equal(cancellationRequested ? GenerationJobStatus.Cancelled : GenerationJobStatus.Failed, durable.Status);
                Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeUnconfirmed, durable.ErrorCode);
                Assert.Equal(cancellationRequested, durable.CancellationRequested);
                Assert.Null(durable.ClaimExpiresAt);
                Assert.NotEqual(staleToken, durable.ConcurrencyToken);
                Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
                Assert.False(attempt.ActualProviderCostKnown);
                Assert.Null(attempt.ActualProviderCostUsd);
                Assert.False(attempt.ProviderSpendReceiptVerified);
                Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeUnconfirmed, attempt.FailureCode);
                Assert.NotEmpty(usageRows);
                Assert.All(usageRows, item =>
                {
                    Assert.Equal(UsageTransactionStatus.Pending, item.Status);
                    Assert.False(item.ProviderCostKnown);
                    Assert.False(item.IsBillable);
                    Assert.Equal(0m, item.ChargedAmount);
                    Assert.Null(item.BillableAt);
                });
            }

            using var retry = await SendWithCsrfAsync(client, HttpMethod.Post,
                $"/api/generation/jobs/{stalled.Id}/retry", null,
                $"unknown-cost-retry-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
            Assert.Contains(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, await retry.Content.ReadAsStringAsync());
        }
        finally
        {
            stopping.Cancel();
            if (workerStarted) await StopWorkerAsync(worker);
        }
    }

    [Theory]
    [InlineData(GenerationProviderAttemptStatus.Rejected, false, true, null)]
    [InlineData(GenerationProviderAttemptStatus.Cancelled, true, true, null)]
    [InlineData(GenerationProviderAttemptStatus.Cancelled, false, false, null)]
    [InlineData(GenerationProviderAttemptStatus.NotDispatched, true, true, null)]
    [InlineData(GenerationProviderAttemptStatus.NotDispatched, false, true, "actual-cost")]
    [InlineData(GenerationProviderAttemptStatus.NotDispatched, false, true, "receipt-digest")]
    [InlineData(GenerationProviderAttemptStatus.NotDispatched, false, true, "provider-execution-id")]
    public async Task Unverified_attempt_status_cost_or_previous_claim_does_not_prove_safe_recovery(
        GenerationProviderAttemptStatus status, bool knownZero, bool sameClaim, string? malformedEvidence)
    {
        using var isolatedFactory = new GenerationJobLeaseRecoveryStateFactory();
        using var client = isolatedFactory.CreateClient();
        var workspaceId = await RegisterAsync(client);
        var blocker = await CreateJobAsync(client, workspaceId, "hold-ordinary-recovery-dispatch");
        var job = await CreateJobAsync(client, workspaceId, "unverified-research-recovery", GenerationJobTypes.ResearchGenerate);
        Guid expiredClaimToken;
        using (var scope = isolatedFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var tracked = await db.GenerationJobs.SingleAsync(item => item.Id == job.Id);
            var priorClaimToken = tracked.ConcurrencyToken;
            var now = DateTime.UtcNow;
            tracked.Status = GenerationJobStatus.Running;
            tracked.StartedAt = now.AddMinutes(-5);
            tracked.ClaimExpiresAt = now.AddMinutes(-1);
            var attempt = new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(), GenerationJobId = job.Id, JobConcurrencyToken = priorClaimToken,
                IdempotencyKey = $"generation:{job.Id:N}:control", Capability = GenerationJobTypes.ResearchGenerate,
                Provider = "synthetic-provider", AttemptNumber = 1, Status = status, ResultClassification = status.ToString(),
                ActualProviderCostKnown = knownZero, ActualProviderCostUsd = knownZero ? 0m : null,
                FinalizationKey = $"generation:{job.Id:N}:control", StartedAt = now.AddMinutes(-4), CompletedAt = now.AddMinutes(-3),
            };
            switch (malformedEvidence)
            {
                case "actual-cost": attempt.ActualProviderCostUsd = 0.19m; break;
                case "receipt-digest": attempt.ProviderSpendReceiptDigest = new string('C', 64); break;
                case "provider-execution-id": attempt.ProviderExecutionId = "synthetic-submission-evidence"; break;
            }
            db.GenerationProviderAttempts.Add(attempt);
            await db.SaveChangesAsync();
            if (sameClaim)
            {
                expiredClaimToken = priorClaimToken;
            }
            else
            {
                // Persist an attempt under the prior claim, then model a later current
                // claim whose lease expires while that older provider outcome is unresolved.
                expiredClaimToken = Guid.NewGuid();
                tracked.ConcurrencyToken = expiredClaimToken;
                await db.SaveChangesAsync();
            }
        }

        var handler = isolatedFactory.Services.GetServices<IGenerationJobHandler>().OfType<BlockingGenerationJobHandler>().Single();
        using var stopping = new CancellationTokenSource();
        var worker = CreateWorker(3, isolatedFactory);
        await StartWorkerAsync(worker, stopping.Token);
        try
        {
            var terminal = await WaitForFailureOrDuplicateDispatchAsync(client, job.Id, handler);
            Assert.Equal(0, handler.DispatchCount(job.Id));
            Assert.Equal("Failed", terminal.Status);
            Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeUnconfirmed, terminal.ErrorCode);
            Assert.Equal("Running", (await WaitForStatusAsync(client, blocker.Id, "Running")).Status);

            using (var scope = isolatedFactory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var durable = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == job.Id);
                var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == job.Id);
                var usageRows = await db.UsageTransactions.AsNoTracking()
                    .Where(item => item.GenerationJobId == job.Id || item.RequestId == $"generation:{job.Id:N}")
                    .ToListAsync();
                Assert.Equal(GenerationJobStatus.Failed, durable.Status);
                Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeUnconfirmed, durable.ErrorCode);
                Assert.Null(durable.ClaimExpiresAt);
                Assert.NotEqual(expiredClaimToken, durable.ConcurrencyToken);
                Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
                Assert.False(attempt.ActualProviderCostKnown);
                Assert.Null(attempt.ActualProviderCostUsd);
                Assert.False(attempt.ProviderSpendReceiptVerified);
                Assert.NotEmpty(usageRows);
                Assert.All(usageRows, item =>
                {
                    Assert.Equal(UsageTransactionStatus.Pending, item.Status);
                    Assert.False(item.ProviderCostKnown);
                    Assert.False(item.IsBillable);
                    Assert.Equal(0m, item.ChargedAmount);
                });
            }

            using var retry = await SendWithCsrfAsync(client, HttpMethod.Post,
                $"/api/generation/jobs/{job.Id}/retry", null, $"unverified-retry-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
            Assert.Contains(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, await retry.Content.ReadAsStringAsync());
        }
        finally
        {
            stopping.Cancel();
            await StopWorkerAsync(worker);
        }
    }

    [Fact]
    public async Task Expired_research_claim_with_a_proven_not_dispatched_attempt_requeues()
    {
        using var isolatedFactory = new GenerationJobLeaseRecoveryStateFactory();
        using var client = isolatedFactory.CreateClient();
        var workspaceId = await RegisterAsync(client);
        var blocker = await CreateJobAsync(client, workspaceId, "hold-proven-recovery-dispatch");
        var job = await CreateJobAsync(client, workspaceId, "proven-not-dispatched-recovery", GenerationJobTypes.ResearchGenerate);
        Guid staleToken;
        using (var scope = isolatedFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var tracked = await db.GenerationJobs.SingleAsync(item => item.Id == job.Id);
            var now = DateTime.UtcNow;
            tracked.Status = GenerationJobStatus.Running;
            tracked.StartedAt = now.AddMinutes(-5);
            tracked.ClaimExpiresAt = now.AddMinutes(-1);
            staleToken = tracked.ConcurrencyToken;
            db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(),
                GenerationJobId = job.Id,
                JobConcurrencyToken = staleToken,
                IdempotencyKey = $"generation:{job.Id:N}:not-dispatched",
                Capability = GenerationJobTypes.ResearchGenerate,
                AttemptNumber = 1,
                Provider = "synthetic-provider",
                Status = GenerationProviderAttemptStatus.NotDispatched,
                ResultClassification = nameof(GenerationProviderAttemptStatus.NotDispatched),
                ActualProviderCostKnown = false,
                FinalizationKey = $"generation:{job.Id:N}:not-dispatched",
                StartedAt = now.AddMinutes(-4),
                CompletedAt = now.AddMinutes(-3),
            });
            await db.SaveChangesAsync();
        }

        var handler = isolatedFactory.Services.GetServices<IGenerationJobHandler>().OfType<BlockingGenerationJobHandler>().Single();
        using var stopping = new CancellationTokenSource();
        var worker = CreateWorker(3, isolatedFactory);
        await StartWorkerAsync(worker, stopping.Token);
        try
        {
            var resumed = await WaitForStatusAsync(client, job.Id, "Queued");
            Assert.Equal(1, resumed.RetryCount);
            Assert.Null(resumed.ErrorCode);
            Assert.Equal(0, handler.DispatchCount(job.Id));
            Assert.Equal("Running", (await WaitForStatusAsync(client, blocker.Id, "Running")).Status);

            using var scope = isolatedFactory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var durable = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == job.Id);
            var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == job.Id);
            Assert.Equal(GenerationJobStatus.Queued, durable.Status);
            Assert.NotEqual(staleToken, durable.ConcurrencyToken);
            Assert.Equal(GenerationProviderAttemptStatus.NotDispatched, attempt.Status);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.Null(attempt.ActualProviderCostUsd);
        }
        finally
        {
            stopping.Cancel();
            await StopWorkerAsync(worker);
        }
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    public async Task Provider_attempt_reservation_requires_the_original_live_claim(
        bool expired, bool cancellationRequested, bool replaced, bool expected)
    {
        using var client = factory.CreateClient();
        var workspaceId = await RegisterAsync(client);
        var created = await CreateJobAsync(client, workspaceId, "provider reservation fence", GenerationJobTypes.ResearchGenerate);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var claimed = await db.GenerationJobs.SingleAsync(job => job.Id == created.Id);
        claimed.Status = GenerationJobStatus.Running;
        claimed.ClaimExpiresAt = DateTime.UtcNow.AddMinutes(expired ? -1 : 1);
        claimed.CancellationRequested = cancellationRequested;
        await db.SaveChangesAsync();
        db.Entry(claimed).State = EntityState.Detached;
        if (replaced)
        {
            var nextClaim = Guid.NewGuid();
            await db.GenerationJobs.Where(job => job.Id == claimed.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.ConcurrencyToken, nextClaim));
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        Assert.Equal(expected, await GenerationProviderRecovery.LockClaimAsync(db, claimed, expired: false, CancellationToken.None));
        await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData(GenerationJobTypes.MusicGenerate, "actual-cost")]
    [InlineData(GenerationJobTypes.MusicGenerate, "receipt-id")]
    [InlineData(GenerationJobTypes.MusicGenerate, "receipt-digest")]
    [InlineData(GenerationJobTypes.MusicGenerate, "provider-execution-id")]
    [InlineData(GenerationJobTypes.MusicGenerate, "rejected")]
    [InlineData(GenerationJobTypes.MusicGenerate, "previous-claim")]
    [InlineData(GenerationJobTypes.MusicGenerate, "movie-not-submitted")]
    [InlineData(GenerationJobTypes.ResearchGenerate, "actual-cost")]
    [InlineData(GenerationJobTypes.ResearchGenerate, "receipt-id")]
    [InlineData(GenerationJobTypes.ResearchGenerate, "receipt-digest")]
    [InlineData(GenerationJobTypes.ResearchGenerate, "provider-execution-id")]
    [InlineData(GenerationJobTypes.ResearchGenerate, "rejected")]
    [InlineData(GenerationJobTypes.ResearchGenerate, "previous-claim")]
    [InlineData(GenerationJobTypes.ResearchGenerate, "movie-not-submitted")]
    [InlineData(GenerationJobTypes.SocialGenerate, "actual-cost")]
    [InlineData(GenerationJobTypes.SocialGenerate, "receipt-id")]
    [InlineData(GenerationJobTypes.SocialGenerate, "receipt-digest")]
    [InlineData(GenerationJobTypes.SocialGenerate, "provider-execution-id")]
    [InlineData(GenerationJobTypes.SocialGenerate, "rejected")]
    [InlineData(GenerationJobTypes.SocialGenerate, "previous-claim")]
    [InlineData(GenerationJobTypes.SocialGenerate, "movie-not-submitted")]
    [InlineData(GenerationJobTypes.MovieClipGenerate, "actual-cost")]
    [InlineData(GenerationJobTypes.MovieClipGenerate, "receipt-id")]
    [InlineData(GenerationJobTypes.MovieClipGenerate, "receipt-digest")]
    [InlineData(GenerationJobTypes.MovieClipGenerate, "provider-execution-id")]
    [InlineData(GenerationJobTypes.MovieClipGenerate, "rejected")]
    [InlineData(GenerationJobTypes.MovieClipGenerate, "previous-claim")]
    [InlineData(GenerationJobTypes.MovieClipGenerate, "movie-not-submitted")]
    public async Task Dirty_attempt_evidence_stays_unresolved_tracked_and_reloaded_and_counts_as_workspace_exposure(
        string heldJobType, string evidence)
    {
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var heldJobId = Guid.NewGuid();
        var candidateJobId = Guid.NewGuid();
        var claimToken = Guid.NewGuid();
        var workspace = new Workspace
        {
            Id = workspaceId, Name = "Dirty marker exposure", Slug = $"dirty-{workspaceId:N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var user = new ApplicationUser
        {
            Id = userId, UserName = $"dirty-{userId:N}@example.test", NormalizedUserName = $"DIRTY-{userId:N}@EXAMPLE.TEST",
            Email = $"dirty-{userId:N}@example.test", NormalizedEmail = $"DIRTY-{userId:N}@EXAMPLE.TEST",
            SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            DisplayName = "Dirty marker test", CreatedAt = now, UpdatedAt = now,
        };
        var heldJob = new GenerationJob
        {
            Id = heldJobId, WorkspaceId = workspaceId, CreatedByUserId = userId, JobType = heldJobType,
            Status = GenerationJobStatus.Failed, InputJson = "{}", Title = "Held exposure",
            ConcurrencyToken = claimToken, CreatedAt = now.AddMinutes(-5), QueuedAt = now.AddMinutes(-4),
            StartedAt = now.AddMinutes(-3), FailedAt = now,
        };
        var candidateJob = new GenerationJob
        {
            Id = candidateJobId, WorkspaceId = workspaceId, CreatedByUserId = userId,
            JobType = GenerationJobTypes.ResearchGenerate, Status = GenerationJobStatus.Running,
            InputJson = "{}", Title = "Exposure candidate", EstimatedProviderCostUsd = 0.10m,
            EstimatedProviderCostKnown = true, ConcurrencyToken = Guid.NewGuid(),
            CreatedAt = now, QueuedAt = now, StartedAt = now, ClaimExpiresAt = now.AddMinutes(2),
        };
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = heldJobId, JobConcurrencyToken = claimToken,
            IdempotencyKey = $"generation:{heldJobId:N}:attempt:1", FinalizationKey = $"generation:{heldJobId:N}:attempt:1",
            Capability = heldJobType, AttemptNumber = 1, Provider = "synthetic-provider", Model = "synthetic-model",
            Status = GenerationProviderAttemptStatus.NotDispatched,
            ResultClassification = nameof(GenerationProviderAttemptStatus.NotDispatched),
            EstimatedProviderCostUsd = 0.60m, EstimatedProviderCostKnown = true,
            Currency = UsageCurrencies.Usd, StartedAt = now.AddMinutes(-2), CompletedAt = now.AddMinutes(-1),
        };
        switch (evidence)
        {
            case "actual-cost":
                attempt.ActualProviderCostKnown = true;
                attempt.ActualProviderCostUsd = 0.19m;
                break;
            case "receipt-id":
                attempt.ProviderSpendReceiptId = "unverified-receipt-marker";
                break;
            case "receipt-digest":
                attempt.ProviderSpendReceiptDigest = new string('C', 64);
                break;
            case "provider-execution-id":
                attempt.ProviderExecutionId = "synthetic-submission-evidence";
                break;
            case "rejected":
                attempt.Status = GenerationProviderAttemptStatus.Rejected;
                attempt.ResultClassification = nameof(GenerationProviderAttemptStatus.Rejected);
                break;
            case "previous-claim":
                attempt.Status = GenerationProviderAttemptStatus.Cancelled;
                attempt.ResultClassification = nameof(GenerationProviderAttemptStatus.Cancelled);
                attempt.JobConcurrencyToken = Guid.NewGuid();
                break;
            case "movie-not-submitted":
                attempt.Status = GenerationProviderAttemptStatus.Started;
                attempt.ResultClassification = GenerationBudgetService.MovieNotSubmitted;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(evidence));
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.AddRange(workspace, user,
            new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Owner, JoinedAt = now },
            heldJob, candidateJob, attempt);
        await db.SaveChangesAsync();

        var trackedJob = await db.GenerationJobs.SingleAsync(item => item.Id == heldJobId);
        var trackedAttempt = await db.GenerationProviderAttempts.SingleAsync(item => item.Id == attempt.Id);
        Assert.False(ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(trackedAttempt));
        var trackedSelection = await GenerationJobWorker.FindUnresolvedProviderAttemptAsync(
            db, trackedJob, trackedAttempt, CancellationToken.None);
        Assert.Equal(attempt.Id, trackedSelection?.Id);

        db.Entry(trackedAttempt).State = EntityState.Detached;
        var reloaded = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == attempt.Id);
        Assert.False(ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(reloaded));
        var reloadedSelection = await GenerationJobWorker.FindUnresolvedProviderAttemptAsync(
            db, trackedJob, currentAttempt: null, CancellationToken.None);
        Assert.Equal(attempt.Id, reloadedSelection?.Id);

        await scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>()
            .BeginAsync(candidateJob, 0.10m, CancellationToken.None);
        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 0.50m }),
            NullLogger<GenerationBudgetService>.Instance);
        var estimate = new GenerationCostEstimate(true, 0.10m, UsageCurrencies.Usd, "synthetic-test", now, "synthetic", []);
        var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
            budget.BeginAttemptAsync(candidateJob, "synthetic-candidate", "test-model", estimate, CancellationToken.None));
        Assert.Equal("WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", rejection.Code);
        Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == candidateJobId).ToListAsync());
    }

    private GenerationJobWorker CreateWorker(int maxAutomaticRetries, GenerationJobLeaseRecoveryStateFactory? testFactory = null)
        => new(
            (testFactory ?? factory).Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new GenerationJobOptions
            {
                WorkerEnabled = true,
                WorkerConcurrency = 1,
                PollIntervalMilliseconds = 60_000,
                CancellationPollMilliseconds = 10,
                ClaimRecoveryIntervalMilliseconds = 60_000,
                ClaimLeaseMinutes = 2,
                MaxAutomaticRetries = maxAutomaticRetries,
            }),
            NullLogger<GenerationJobWorker>.Instance);

    private static Task StartWorkerAsync(GenerationJobWorker worker, CancellationToken token)
        => ((IHostedService)worker).StartAsync(token);

    private static Task StopWorkerAsync(GenerationJobWorker worker)
        => ((IHostedService)worker).StopAsync(CancellationToken.None);

    private static async Task<GenerationJobDto> WaitForStatusAsync(HttpClient client, Guid jobId, string status)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
            Assert.NotNull(job);
            if (job.Status == status) return job;
            await Task.Delay(50);
        }

        throw new TimeoutException($"Job {jobId} never reached {status}.");
    }

    private static async Task<GenerationJobDto> WaitForFailureOrDuplicateDispatchAsync(
        HttpClient client, Guid jobId, BlockingGenerationJobHandler handler)
    {
        for (var attempt = 0; attempt < 240; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
            Assert.NotNull(job);
            if (job.Status is "Failed" or "Cancelled" || handler.DispatchCount(jobId) > 0) return job;
            await Task.Delay(50);
        }

        throw new TimeoutException($"Job {jobId} neither failed closed nor exposed a duplicate dispatch.");
    }

    private static async Task<Guid> RegisterAsync(HttpClient client)
    {
        var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Lease Recovery Tester",
            email = $"lease-recovery-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var auth = (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
        return auth.PersonalWorkspace.Id;
    }

    private static async Task<GenerationJobDto> CreateJobAsync(HttpClient client, Guid workspaceId, string title, string jobType = GenerationJobTypes.SystemTest)
    {
        var idempotencyKey = string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
            ? $"lease-recovery-{Guid.NewGuid():N}"
            : null;
        var inputJson = string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
            ? SocialGenerationContractMapper.SerializeInput(SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
                { WorkspaceId = workspaceId, Prompt = title }))
            : "{}";
        var job = await SendWithCsrfAsync<GenerationJobDto>(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId,
            jobType,
            inputJson,
            title,
        }, idempotencyKey);
        return job;
    }

    private static async Task<T> SendWithCsrfAsync<T>(HttpClient client, HttpMethod method, string path, object payload, string? idempotencyKey = null)
    {
        var response = await SendWithCsrfAsync(client, method, path, payload, idempotencyKey);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        using var csrfResponse = await client.GetAsync("/api/auth/csrf");
        Assert.True(csrfResponse.IsSuccessStatusCode,
            $"CSRF endpoint returned {(int)csrfResponse.StatusCode}: {await csrfResponse.Content.ReadAsStringAsync()}");
        var csrf = await csrfResponse.Content.ReadFromJsonAsync<JsonElement>();
        using var request = new HttpRequestMessage(method, path)
        {
            Content = payload is null ? null : JsonContent.Create(payload),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (!string.IsNullOrWhiteSpace(idempotencyKey)) request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }
}
