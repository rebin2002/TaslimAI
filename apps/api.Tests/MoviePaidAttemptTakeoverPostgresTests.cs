using System.Data.Common;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MoviePaidAttemptTakeoverPostgresTests
{
    [DisposablePostgresFact]
    public Task Losing_worker_cannot_cancel_the_submitted_movie_or_finalize_its_transferred_attempt() =>
        VerifyTakeoverAsync(Outcome.FinishPolling);

    [DisposablePostgresFact]
    public Task Cancelling_while_the_new_owner_polls_cancels_the_remote_operation_once() =>
        VerifyTakeoverAsync(Outcome.CancelWhilePolling);

    [DisposablePostgresFact]
    public Task Cancelling_a_requeued_paid_job_settles_the_original_attempt_before_a_new_claim() =>
        VerifyTakeoverAsync(Outcome.CancelWhileQueued);

    [DisposablePostgresFact]
    public Task Recovering_an_expired_cancellation_commits_the_original_attempt_even_if_the_vendor_is_unreachable() =>
        VerifyTakeoverAsync(Outcome.ExpiredCancellation);

    private enum Outcome { FinishPolling, CancelWhilePolling, CancelWhileQueued, ExpiredCancellation }

    private static async Task VerifyTakeoverAsync(Outcome outcome)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"movie_paid_takeover_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA \"{schema}\"";
        await command.ExecuteNonQueryAsync();
        try
        {
            var scopedConnection = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;
            var gate = new PollPersistenceGate();
            using var baseline = new MovieOperationalNoWorkerFactory();
            using var host = baseline.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options.UseNpgsql(scopedConnection).AddInterceptors(gate));
                services.PostConfigure<GenerationBudgetOptions>(limits =>
                {
                    limits.Enabled = true;
                    // Leave headroom so an erroneous second reservation cannot mask the race.
                    limits.WorkspaceInternalSafetyCeilingUsd = 10m;
                    limits.RejectUnknownEstimates = true;
                });
            }));
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            using var client = host.CreateClient();
            var movie = await MovieOperationalFixtures.CreateFullMovieAsync(client, sceneDurationSeconds: 5);
            var source = await MovieOperationalFixtures.CreateApprovedMotionPreviewAsync(client, movie.Shot.Id);
            var provider = Assert.IsType<FakeMovieVideoProvider>(scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
            await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(db, movie.Shot.Id, movie.Owner.User.Id,
                storage: scope.ServiceProvider.GetRequiredService<Taslim.Api.Files.IFileStorageService>());
            await MovieOperationalFixtures.AddMoviePricingRouteAsync(db, provider.Key, provider.SceneClipPricingModelKey!);
            var route = $"/api/movie-studio/shots/{movie.Shot.Id}/production";
            var preview = await MovieOperationalFixtures.GetAsync<MovieProductionPreflightDto>(client,
                $"{route}/preflight?sourceVersionId={source.Id}&targetResolution=1080p&qualityTier=Standard");
            var quote = Assert.IsType<MovieProductionPriceIntentDto>(preview.PriceIntent);
            var providerMaximum = quote.ExpectedMaximumAmountUsd / 1.30m;
            var render = await MovieOperationalFixtures.PostAsync<MovieProductionRenderResponse>(client, $"{route}/render", new
            {
                sourceVersionId = source.Id, targetResolution = "1080p", qualityTier = "Standard",
                confirmationAccepted = true, expectedMaximumAmountUsd = quote.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = quote.QuoteFingerprint,
            }, idempotencyKey: "movie-paid-takeover");
            var jobId = render.Job.Id;
            var job = db.GenerationJobs.AsNoTracking().Where(row => row.Id == jobId);
            var attempts = db.GenerationProviderAttempts.AsNoTracking().Where(row => row.GenerationJobId == jobId);
            using var first = ActivatorUtilities.CreateInstance<GenerationJobWorker>(host.Services);
            using var replacement = ActivatorUtilities.CreateInstance<GenerationJobWorker>(host.Services);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var token = timeout.Token;
            await first.StartAsync(token);
            try
            {
                await gate.OriginalPolling.Task.WaitAsync(token);
                var original = await attempts.SingleAsync(token);
                var providerJobId = await db.MovieVideoProviderExecutions.Where(row => row.GenerationJobId == jobId)
                    .Select(row => row.ProviderJobId).SingleAsync(token);
                Assert.False(string.IsNullOrWhiteSpace(providerJobId));
                Assert.Equal(GenerationProviderAttemptStatus.Started, original.Status);
                Assert.Equal(1, provider.SubmitCalls);

                var terminalHandoff = outcome is Outcome.CancelWhileQueued or Outcome.ExpiredCancellation;
                var committedBeforeRemote = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (outcome != Outcome.FinishPolling)
                {
                    provider.OnCancelAsync = async (_, _) =>
                    {
                        // An independent connection sees settlement only after PostgreSQL commits.
                        using var observer = host.Services.CreateScope();
                        var durable = observer.ServiceProvider.GetRequiredService<TaslimDbContext>();
                        var jobSettled = await durable.GenerationJobs.AnyAsync(row => row.Id == jobId && row.Status == GenerationJobStatus.Cancelled);
                        var attemptHeld = await durable.GenerationProviderAttempts.AnyAsync(row =>
                            row.Id == original.Id && row.Status == GenerationProviderAttemptStatus.SpendPending
                                && !row.ActualProviderCostKnown && row.ActualProviderCostUsd == null);
                        var ledgerHeld = await durable.UsageTransactions.AnyAsync(row =>
                            row.RequestId == $"generation:{jobId:N}" && row.Status == UsageTransactionStatus.Pending
                                && !row.ProviderCostKnown && row.ChargedAmount == 0m
                                && row.EstimatedProviderCostUsd == providerMaximum);
                        committedBeforeRemote.TrySetResult(jobSettled && attemptHeld && ledgerHeld);
                        if (outcome == Outcome.ExpiredCancellation)
                            throw new HttpRequestException("Synthetic cancellation endpoint unavailable");
                    };
                }
                if (outcome == Outcome.ExpiredCancellation)
                {
                    using var requested = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post,
                        $"/api/generation/jobs/{jobId}/cancel", null);
                    Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
                }
                // The old worker has submitted, persisted the provider ID and read its first
                // status. Expiring the lease lets the normal recovery loop claim the same job.
                Assert.Equal(1, await job.Where(row => row.ConcurrencyToken == original.JobConcurrencyToken)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimExpiresAt, DateTime.UtcNow.AddMinutes(-1)), token));
                gate.PauseNextClaim = terminalHandoff;
                await replacement.StartAsync(token);
                await (gate.PauseNextClaim ? gate.BeforeClaim.Task : gate.ReplacementPolling.Task).WaitAsync(token);
                var recovered = await job.SingleAsync(token);
                var recoveredStatus = outcome switch
                {
                    Outcome.ExpiredCancellation => GenerationJobStatus.Cancelled,
                    Outcome.CancelWhileQueued => GenerationJobStatus.Queued,
                    _ => GenerationJobStatus.Running,
                };
                Assert.Equal(recoveredStatus, recovered.Status);
                var newClaim = recovered.ConcurrencyToken;
                Assert.NotEqual(original.JobConcurrencyToken, newClaim);
                gate.ReleaseOriginal.TrySetResult();
                await first.StopAsync(token);

                var active = Assert.Single(await attempts.ToListAsync(token));
                Assert.Equal(original.Id, active.Id);
                if (outcome != Outcome.ExpiredCancellation)
                {
                    Assert.Equal(newClaim, active.JobConcurrencyToken);
                    Assert.Equal(GenerationProviderAttemptStatus.Started, active.Status);
                    Assert.Empty(provider.CancelledProviderJobIds);
                }
                if (outcome == Outcome.FinishPolling)
                {
                    gate.ReleaseReplacement.TrySetResult();
                }
                else if (outcome != Outcome.ExpiredCancellation)
                {
                    using var cancel = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post,
                        $"/api/generation/jobs/{jobId}/cancel", null);
                    Assert.Equal(outcome == Outcome.CancelWhileQueued ? HttpStatusCode.OK : HttpStatusCode.Accepted, cancel.StatusCode);
                }
                while (await job.AnyAsync(row => row.Status == GenerationJobStatus.Running || row.Status == GenerationJobStatus.Queued, token))
                    await Task.Delay(20, token);
                var succeeded = outcome == Outcome.FinishPolling;
                Assert.Equal(succeeded ? GenerationJobStatus.Succeeded : GenerationJobStatus.Cancelled,
                    await job.Select(row => row.Status).SingleAsync(token));
                var completed = await attempts.SingleAsync(token);
                Assert.Equal(original.Id, completed.Id);
                Assert.Equal(1, completed.AttemptNumber);
                Assert.Equal(outcome == Outcome.ExpiredCancellation ? original.JobConcurrencyToken : newClaim, completed.JobConcurrencyToken);
                Assert.Equal(GenerationProviderAttemptStatus.SpendPending, completed.Status);
                Assert.False(completed.ActualProviderCostKnown);
                Assert.Null(completed.ActualProviderCostUsd);
                Assert.Equal(providerMaximum, completed.EstimatedProviderCostUsd);
                Assert.Equal(providerJobId, completed.ProviderExecutionId);
                Assert.Equal(1, provider.SubmitCalls);
                if (succeeded) Assert.Empty(provider.CancelledProviderJobIds);
                else
                {
                    // The local commit is visible before the worker dispatches provider cleanup.
                    Assert.True(await committedBeforeRemote.Task.WaitAsync(token));
                    Assert.Equal(providerJobId, Assert.Single(provider.CancelledProviderJobIds));
                }
                var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.RequestId == $"generation:{jobId:N}", token);
                Assert.Equal(0m, usage.ChargedAmount);
                Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
                Assert.False(usage.ProviderCostKnown);
                Assert.Equal(providerMaximum, usage.EstimatedProviderCostUsd);
                if (outcome == Outcome.ExpiredCancellation)
                {
                    var executions = db.MovieVideoProviderExecutions.AsNoTracking().Where(row => row.GenerationJobId == jobId);
                    var pending = await executions.SingleAsync(token);
                    Assert.Equal("MOVIE_PROVIDER_CANCELLATION_PENDING", pending.LastErrorCode);
                    Assert.NotNull(pending.NextPollAt);
                    await replacement.StopAsync(token);
                    provider.OnCancelAsync = null;
                    var clip = db.MovieClips.Where(row => row.Id == pending.MovieClipId);
                    await clip.ExecuteUpdateAsync(update => update.SetProperty(row => row.ProviderClipId, "different-operation"), token);
                    await executions.ExecuteUpdateAsync(update => update.SetProperty(row => row.NextPollAt, DateTime.UtcNow.AddMinutes(-1)), token);
                    using var retry = host.Services.CreateScope();
                    var cleanup = retry.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>();
                    await cleanup.TryCancelPendingAsync(jobId, token);
                    Assert.Equal(providerJobId, Assert.Single(provider.CancelledProviderJobIds));
                    Assert.Equal("MOVIE_PROVIDER_CANCELLATION_PENDING", (await executions.SingleAsync(token)).LastErrorCode);
                    await clip.ExecuteUpdateAsync(update => update.SetProperty(row => row.ProviderClipId, providerJobId), token);
                    await cleanup.TryCancelPendingAsync(jobId, token);
                    var acknowledged = await executions.SingleAsync(token);
                    Assert.Equal(GenerationJobErrorCodes.MovieCancelled, acknowledged.LastErrorCode);
                    Assert.Null(acknowledged.NextPollAt);
                    Assert.Equal(new[] { providerJobId, providerJobId }, provider.CancelledProviderJobIds);
                    Assert.Equal(1, provider.SubmitCalls);
                    Assert.Equal(completed.Id, (await attempts.SingleAsync(token)).Id);
                    Assert.Equal(0m, await db.UsageTransactions.Where(row => row.Id == usage.Id).Select(row => row.ChargedAmount).SingleAsync(token));
                }
            }
            finally
            {
                gate.ReleaseOriginal.TrySetResult();
                gate.ReleaseReplacement.TrySetResult();
                gate.ReleaseClaim.TrySetResult();
                await first.StopAsync(CancellationToken.None);
                await replacement.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA \"{schema}\" CASCADE";
            await command.ExecuteNonQueryAsync();
        }
    }

    // Pause each worker after its first status response and before its database update.
    // Holding the old poll through the lease transfer reproduces a late in-flight response.
    private sealed class PollPersistenceGate : DbCommandInterceptor
    {
        public TaskCompletionSource OriginalPolling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReplacementPolling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseOriginal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseReplacement { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool PauseNextClaim;
        public TaskCompletionSource BeforeClaim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseClaim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int polls;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (PauseNextClaim && command.CommandText.Contains("FOR UPDATE SKIP LOCKED", StringComparison.Ordinal))
            {
                BeforeClaim.TrySetResult();
                await ReleaseClaim.Task.WaitAsync(cancellationToken);
            }
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("UPDATE \"MovieVideoProviderExecutions\"", StringComparison.Ordinal)
                || !command.CommandText.Contains("\"PollCount\"", StringComparison.Ordinal))
                return result;
            var arrival = Interlocked.Increment(ref polls);
            if (arrival == 1)
            {
                OriginalPolling.TrySetResult();
                await ReleaseOriginal.Task.WaitAsync(TimeSpan.FromSeconds(45));
                cancellationToken.ThrowIfCancellationRequested();
            }
            else if (arrival == 2)
            {
                ReplacementPolling.TrySetResult();
                await ReleaseReplacement.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
