using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Music;
using Taslim.Api.Notifications;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public enum PublicationCommitFaultMode
{
    None,
    BeforeCommit,
    AfterCommit,
}

/// <summary>
/// Targets only the durable generation-job publication UPDATE (the command that writes
/// ResultJson), so file-preparation transactions and unrelated worker transactions are not faulted.
/// </summary>
public sealed class PublicationCommitFaultProbe
{
    private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource releaseAfterCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource outcomeReadFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DbTransaction? targetTransaction;
    private DbConnection? targetConnection;
    private int mode;
    private int claimed;
    private int observedCommands;
    private int transactionCallbacks;
    private int failNextOutcomeRead;

    public Task FaultReached => reached.Task;
    public Task OutcomeReadFailed => outcomeReadFailed.Task;
    public bool WasInjected => Volatile.Read(ref claimed) == 1;
    public string Diagnostic => $"mode={(PublicationCommitFaultMode)Volatile.Read(ref mode)}, publicationCommands={Volatile.Read(ref observedCommands)}, transactionCallbacks={Volatile.Read(ref transactionCallbacks)}, target={(Volatile.Read(ref targetTransaction) is not null || Volatile.Read(ref targetConnection) is not null)}";

    public void Arm(PublicationCommitFaultMode faultMode)
    {
        Volatile.Write(ref targetTransaction, null);
        Volatile.Write(ref targetConnection, null);
        Interlocked.Exchange(ref claimed, 0);
        Volatile.Write(ref mode, (int)faultMode);
    }

    public void ReleaseAfterCommit() => releaseAfterCommit.TrySetResult();

    public void ArmOutcomeReadFailure() => Interlocked.Exchange(ref failNextOutcomeRead, 1);

    public bool TryFailOutcomeRead(DbCommand command)
    {
        if (Volatile.Read(ref claimed) != 1
            || !command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
            || !command.CommandText.Contains("GenerationJobs", StringComparison.OrdinalIgnoreCase)
            || !command.CommandText.Contains("ResultJson", StringComparison.OrdinalIgnoreCase)
            || Interlocked.CompareExchange(ref failNextOutcomeRead, 0, 1) != 1)
            return false;

        outcomeReadFailed.TrySetResult();
        return true;
    }

    public void ObserveCommand(DbCommand command)
    {
        if (command.CommandText.Contains("GenerationJobs", StringComparison.OrdinalIgnoreCase))
            Interlocked.Increment(ref observedCommands);
        if (Volatile.Read(ref mode) == (int)PublicationCommitFaultMode.None
            || !command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            || !command.CommandText.Contains("GenerationJobs", StringComparison.OrdinalIgnoreCase)
            || !command.CommandText.Contains("ResultJson", StringComparison.OrdinalIgnoreCase))
            return;

        if (command.Transaction is not null)
            Interlocked.CompareExchange(ref targetTransaction, command.Transaction, null);
        else if (command.Connection is not null)
            Interlocked.CompareExchange(ref targetConnection, command.Connection, null);
    }

    public bool TryClaim(DbTransaction transaction, PublicationCommitFaultMode expectedMode)
    {
        Interlocked.Increment(ref transactionCallbacks);
        if (Volatile.Read(ref mode) != (int)expectedMode)
            return false;

        var target = Volatile.Read(ref targetTransaction);
        var targetDbConnection = Volatile.Read(ref targetConnection);
        if (target is not null ? !ReferenceEquals(target, transaction)
            : targetDbConnection is null || !ReferenceEquals(targetDbConnection, transaction.Connection))
            return false;

        if (Interlocked.CompareExchange(ref claimed, 1, 0) != 0)
            return false;
        reached.TrySetResult();
        return true;
    }

    public async Task WaitForReleaseAfterCommitAsync() => await releaseAfterCommit.Task;
}

internal sealed class PublicationCommitCommandInterceptor(PublicationCommitFaultProbe probe) : DbCommandInterceptor
{
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        if (probe.TryFailOutcomeRead(command))
            throw new IOException("Synthetic publication outcome read failure.");
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (probe.TryFailOutcomeRead(command))
            throw new IOException("Synthetic publication outcome read failure.");
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        probe.ObserveCommand(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        probe.ObserveCommand(command);
        return new ValueTask<InterceptionResult<int>>(result);
    }
}

internal sealed class PublicationCommitTransactionInterceptor(PublicationCommitFaultProbe probe) : DbTransactionInterceptor
{
    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (probe.TryClaim(transaction, PublicationCommitFaultMode.BeforeCommit))
            throw new IOException("Synthetic publication transaction rollback before commit.");
        return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (probe.TryClaim(transaction, PublicationCommitFaultMode.AfterCommit))
        {
            await probe.WaitForReleaseAfterCommitAsync();
            throw new IOException("Synthetic publication commit acknowledgement lost after durable commit.");
        }

        await base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }
}

public class DocumentPublicationCommitAckApiFactory : DocumentExportCancellationAttemptApiFactory
{
    public PublicationCommitFaultProbe CommitFault { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => AddCommitFaultInterceptors(
            services, CommitFault, $"Data Source={databasePath};Cache=Shared;Default Timeout=30"));
    }

    internal static void AddCommitFaultInterceptors(
        IServiceCollection services,
        PublicationCommitFaultProbe probe,
        string connectionString)
    {
        services.AddSingleton(probe);
        services.AddSingleton<PublicationCommitCommandInterceptor>();
        services.AddSingleton<PublicationCommitTransactionInterceptor>();
        services.RemoveAll<DbContextOptions<TaslimDbContext>>();
        services.AddDbContext<TaslimDbContext>((provider, options) => options
            .UseSqlite(connectionString)
            .AddInterceptors(
                provider.GetRequiredService<PublicationCommitCommandInterceptor>(),
                provider.GetRequiredService<PublicationCommitTransactionInterceptor>()));
    }
}

public sealed class UnknownPublicationRecoveryApiFactory : DocumentPublicationCommitAckApiFactory
{
    protected override bool WorkerEnabled => false;
}

public sealed class ResearchPublicationCommitAckApiFactory : ResearchExportCancellationAttemptBoundaryApiFactory
{
    public PublicationCommitFaultProbe CommitFault { get; } = new();

    public TaslimDbContext CreateVerificationContext()
    {
        var options = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseSqlite($"Data Source={databasePath};Cache=Shared;Default Timeout=30")
            .Options;
        return new TaslimDbContext(options);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => DocumentPublicationCommitAckApiFactory.AddCommitFaultInterceptors(
            services, CommitFault, $"Data Source={databasePath};Cache=Shared;Default Timeout=30"));
    }
}

public sealed class MusicPublicationCommitAckApiFactory : DocumentPublicationCommitAckApiFactory
{
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("MusicGeneration:Enabled", "true");
        builder.UseSetting("MusicGeneration:ProviderKey", "test");
        builder.UseSetting("MusicGeneration:Model", "music-test");
        builder.UseSetting("GenerationCostPricing:Version", "music-publication-ack-test-v1");
        builder.UseSetting("GenerationCostPricing:Source", "synthetic-test-fixture-only");
        builder.UseSetting("GenerationCostPricing:Providers:test:MusicUsdPerSecond", "0.001");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMusicGenerationProvider>();
            services.AddSingleton<IMusicGenerationProvider, DeterministicMusicProvider>();
        });
    }
}

public sealed class GenerationPublicationCommitAcknowledgementTests
{
    [Fact(Timeout = 90_000)]
    public Task Document_rollback_with_unreadable_publication_outcome_is_not_redispatched()
        => AssertUnknownPublicationOutcomeRecoveryAsync(PublicationCommitFaultMode.BeforeCommit, "document-rollback-unreadable");

    [Fact(Timeout = 90_000)]
    public Task Document_committed_but_unreadable_publication_outcome_is_not_redispatched()
        => AssertUnknownPublicationOutcomeRecoveryAsync(PublicationCommitFaultMode.AfterCommit, "document-committed-unreadable");

    [Fact(Timeout = 90_000)]
    public async Task Document_lost_publication_commit_ack_reconciles_output_and_keeps_provider_spend_pending()
    {
        using var factory = new DocumentPublicationCommitAckApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        var gate = factory.InstallGate();
        gate.ReturnedActualCost = null;
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "document-publication-ack");
        var jobId = await CreateDocumentJobAsync(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));
        factory.CommitFault.Arm(PublicationCommitFaultMode.AfterCommit);
        gate.ReleasePublisher();
        await WaitForCommitFaultAsync(factory.CommitFault);

        using (var verification = factory.CreateVerificationContext())
        {
            await AssertDurableSuccessAsync(verification, jobId);
            var attempt = Assert.Single(await verification.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == jobId).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.Null(attempt.ActualProviderCostUsd);

        }

        factory.CommitFault.ReleaseAfterCommit();
        var terminal = await WaitForTerminalAsync(client, jobId);
        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), terminal.Status);
        var finalized = await WaitForAttemptTerminalAsync(factory, jobId);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, finalized.Status);
        Assert.Equal(1, finalized.AttemptNumber);
        Assert.Equal("SpendPending", finalized.ResultClassification);
        Assert.Null(finalized.FailureCode);
        Assert.False(finalized.ActualProviderCostKnown);
        Assert.Null(finalized.ActualProviderCostUsd);
        Assert.NotNull(finalized.CompletedAt);

        using var finalVerification = factory.CreateVerificationContext();
        await AssertDurableSuccessAsync(finalVerification, jobId);
        var files = await GetPublishedFilesAsync(finalVerification, jobId);
        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.NotEqual(StoredFileStatus.Deleted, file.Status));
        Assert.Equal(1, await finalVerification.GenerationProviderAttempts.AsNoTracking()
            .CountAsync(item => item.GenerationJobId == jobId));
    }

    [Fact(Timeout = 90_000)]
    public async Task Research_lost_publication_commit_ack_reconciles_success_without_discarding_report_files()
    {
        using var factory = new ResearchPublicationCommitAckApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "research-publication-ack");
        var jobId = await CreateResearchJobAsync(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PdfPublicationStarted.WaitAsync(TimeSpan.FromSeconds(20));
        factory.CommitFault.Arm(PublicationCommitFaultMode.AfterCommit);
        gate.ReleasePdfPublication();
        await WaitForCommitFaultAsync(factory.CommitFault);

        using (var verification = factory.CreateVerificationContext())
        {
            await AssertDurableSuccessAsync(verification, jobId);
            var attempt = Assert.Single(await verification.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == jobId).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        }

        factory.CommitFault.ReleaseAfterCommit();
        var terminal = await WaitForTerminalAsync(client, jobId);
        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), terminal.Status);
        var finalized = await WaitForAttemptTerminalAsync(factory, jobId);
        Assert.Equal(1, finalized.AttemptNumber);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, finalized.Status);
        Assert.Equal("SpendPending", finalized.ResultClassification);
        Assert.False(finalized.ActualProviderCostKnown);
        Assert.Null(finalized.ActualProviderCostUsd);

        using var finalVerification = factory.CreateVerificationContext();
        await AssertDurableSuccessAsync(finalVerification, jobId);
        var files = await GetPublishedFilesAsync(finalVerification, jobId);
        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.NotEqual(StoredFileStatus.Deleted, file.Status));
        Assert.Equal(1, await finalVerification.GenerationProviderAttempts.AsNoTracking()
            .CountAsync(item => item.GenerationJobId == jobId));
    }

    [Fact(Timeout = 90_000)]
    public async Task Music_lost_publication_commit_ack_keeps_committed_audio_asset_and_file()
    {
        using var factory = new MusicPublicationCommitAckApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "music-publication-ack");
        var jobId = await CreateMusicJobAsync(client, auth.PersonalWorkspace.Id);
        using var worker = CreateRecoveryTestWorker(factory);
        await worker.StartAsync(CancellationToken.None);
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));
        factory.CommitFault.Arm(PublicationCommitFaultMode.AfterCommit);
        gate.ReleasePublisher();
        await WaitForCommitFaultAsync(factory.CommitFault);

        try
        {
            using var verification = factory.CreateVerificationContext();
            await AssertDurableSuccessAsync(verification, jobId);
        }
        finally
        {
            factory.CommitFault.ReleaseAfterCommit();
        }

        var terminal = await WaitForTerminalAsync(client, jobId);
        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), terminal.Status);
        var finalized = await WaitForAttemptTerminalAsync(factory, jobId);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, finalized.Status);

        using var finalVerification = factory.CreateVerificationContext();
        await AssertDurableSuccessAsync(finalVerification, jobId);
        var files = await GetPublishedFilesAsync(finalVerification, jobId);
        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.NotEqual(StoredFileStatus.Deleted, file.Status));
        Assert.True(await finalVerification.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == jobId));
        Assert.Equal(1, await finalVerification.GenerationProviderAttempts.AsNoTracking()
            .CountAsync(item => item.GenerationJobId == jobId));
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact(Timeout = 90_000)]
    public async Task Document_genuine_publication_transaction_rollback_remains_failure_and_discards_unreferenced_files()
    {
        using var factory = new DocumentPublicationCommitAckApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "document-publication-rollback");
        var jobId = await CreateDocumentJobAsync(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));
        factory.CommitFault.Arm(PublicationCommitFaultMode.BeforeCommit);
        gate.ReleasePublisher();
        await WaitForCommitFaultAsync(factory.CommitFault);

        var terminal = await WaitForTerminalAsync(client, jobId);
        Assert.Equal(GenerationJobStatus.Failed.ToString(), terminal.Status);

        using var verification = factory.CreateVerificationContext();
        var job = await verification.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        Assert.Equal(GenerationJobStatus.Failed, job.Status);
        Assert.False(await verification.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == jobId));
        Assert.False(await verification.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == jobId));

        var usage = Assert.Single(await verification.UsageTransactions.AsNoTracking()
            .Where(item => item.RequestId == $"generation:{jobId:N}").ToListAsync());
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);

        var attempt = await WaitForAttemptTerminalAsync(factory, jobId);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.Equal(1, attempt.AttemptNumber);
        Assert.NotNull(attempt.FailureCode);
        Assert.NotNull(attempt.CompletedAt);
        Assert.Contains(await verification.StoredFiles.AsNoTracking()
            .Where(item => item.WorkspaceId == auth.PersonalWorkspace.Id)
            .Select(item => item.Status).ToListAsync(), status => status == StoredFileStatus.Deleted);
    }

    private static async Task AssertUnknownPublicationOutcomeRecoveryAsync(
        PublicationCommitFaultMode faultMode,
        string emailPrefix)
    {
        using var factory = new UnknownPublicationRecoveryApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, emailPrefix);
        var jobId = await CreateDocumentJobAsync(client, auth.PersonalWorkspace.Id);

        using var executionWorker = CreateRecoveryTestWorker(factory);
        await executionWorker.StartAsync(CancellationToken.None);
        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));
        var activeWorker = await WaitForWorkerActiveAsync(factory, jobId);

        factory.CommitFault.Arm(faultMode);
        factory.CommitFault.ArmOutcomeReadFailure();
        gate.ReleasePublisher();
        await WaitForCommitFaultAsync(factory.CommitFault);
        if (faultMode == PublicationCommitFaultMode.AfterCommit)
            factory.CommitFault.ReleaseAfterCommit();
        await factory.CommitFault.OutcomeReadFailed.WaitAsync(TimeSpan.FromSeconds(20));
        await WaitForWorkerIdleAsync(factory, activeWorker.WorkerId, activeWorker.LastSeenAt);
        await executionWorker.StopAsync(CancellationToken.None);

        var expectedAttemptStatus = faultMode == PublicationCommitFaultMode.BeforeCommit
            ? GenerationProviderAttemptStatus.Started
            : GenerationProviderAttemptStatus.SpendPending;
        Guid originalAttemptId;
        using (var verification = factory.CreateVerificationContext())
        {
            var attempt = Assert.Single(await verification.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == jobId).ToListAsync());
            originalAttemptId = attempt.Id;
            Assert.Equal(expectedAttemptStatus, attempt.Status);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.Null(attempt.ActualProviderCostUsd);

            var job = await verification.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            if (faultMode == PublicationCommitFaultMode.BeforeCommit)
            {
                Assert.Equal(GenerationJobStatus.Running, job.Status);
                Assert.Null(job.ResultJson);
                Assert.False(await verification.GenerationJobOutputs.AsNoTracking()
                    .AnyAsync(item => item.GenerationJobId == jobId));
                var usage = Assert.Single(await verification.UsageTransactions.AsNoTracking()
                    .Where(item => item.RequestId == $"generation:{jobId:N}").ToListAsync());
                Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
            }
            else
            {
                await AssertDurableSuccessAsync(verification, jobId);
            }
        }

        using var recoveryScope = factory.Services.CreateScope();
        var recoveryDb = recoveryScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Guid priorClaimToken;
        if (faultMode == PublicationCommitFaultMode.BeforeCommit)
        {
            var job = await recoveryDb.GenerationJobs.SingleAsync(item => item.Id == jobId);
            priorClaimToken = job.ConcurrencyToken;
            job.ClaimExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await recoveryDb.SaveChangesAsync();
        }
        else
        {
            priorClaimToken = Guid.Empty;
        }

        using var recoveryWorker = CreateRecoveryTestWorker(factory);
        await recoveryWorker.RecoverExpiredClaimsAsync(
            recoveryDb,
            recoveryScope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>(),
            recoveryScope.ServiceProvider.GetRequiredService<MovieVideoExecutionStore>(),
            recoveryScope.ServiceProvider.GetRequiredService<INotificationEventWriter>(),
            recoveryScope.ServiceProvider.GetRequiredService<IGenerationBudgetService>(),
            CancellationToken.None);

        var claim = await recoveryWorker.ClaimAsync(recoveryDb, CancellationToken.None);
        Assert.Null(claim);
        var recoveredJob = await recoveryDb.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        if (faultMode == PublicationCommitFaultMode.BeforeCommit)
        {
            Assert.Equal(GenerationJobStatus.Running, recoveredJob.Status);
            Assert.Equal(0, recoveredJob.RetryCount);
            Assert.Equal(priorClaimToken, recoveredJob.ConcurrencyToken);
            Assert.True(recoveredJob.ClaimExpiresAt < DateTime.UtcNow);
        }
        else
        {
            Assert.Equal(GenerationJobStatus.Succeeded, recoveredJob.Status);
            Assert.Null(recoveredJob.ClaimExpiresAt);
        }
        var recoveredAttempt = await recoveryDb.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == jobId);
        Assert.Equal(originalAttemptId, recoveredAttempt.Id);
        Assert.Equal(expectedAttemptStatus, recoveredAttempt.Status);
        Assert.False(recoveredAttempt.ProviderSpendReceiptVerified);
        Assert.False(recoveredAttempt.ActualProviderCostKnown);
        Assert.Null(recoveredAttempt.ActualProviderCostUsd);
        if (faultMode == PublicationCommitFaultMode.BeforeCommit)
        {
            var reservation = await recoveryDb.UsageTransactions.AsNoTracking()
                .SingleAsync(item => item.GenerationJobId == jobId);
            Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
            Assert.False(reservation.ProviderCostKnown);
            Assert.False(reservation.IsBillable);
            Assert.Equal(0m, reservation.ChargedAmount);
        }
    }

    private static GenerationJobWorker CreateRecoveryTestWorker(GenerationJobsApiFactory factory)
        => new(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new GenerationJobOptions
            {
                WorkerEnabled = true,
                WorkerConcurrency = 1,
                PollIntervalMilliseconds = 60_000,
                CancellationPollMilliseconds = 10,
                ClaimRecoveryIntervalMilliseconds = 600_000,
                ClaimLeaseMinutes = 2,
                MaxAutomaticRetries = 3,
            }),
            NullLogger<GenerationJobWorker>.Instance);

    private static async Task<(string WorkerId, DateTime LastSeenAt)> WaitForWorkerActiveAsync(
        UnknownPublicationRecoveryApiFactory factory,
        Guid jobId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            using var verification = factory.CreateVerificationContext();
            var heartbeat = await verification.GenerationWorkerHeartbeats.AsNoTracking()
                .Where(item => item.ActiveJobId == jobId)
                .OrderByDescending(item => item.LastSeenAt)
                .FirstOrDefaultAsync();
            if (heartbeat is not null)
                return (heartbeat.WorkerId, heartbeat.LastSeenAt);
            await Task.Delay(25);
        }
        throw new TimeoutException($"No worker heartbeat observed active job {jobId}.");
    }

    private static async Task WaitForWorkerIdleAsync(
        UnknownPublicationRecoveryApiFactory factory,
        string workerId,
        DateTime after)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            using var verification = factory.CreateVerificationContext();
            var idle = await verification.GenerationWorkerHeartbeats.AsNoTracking()
                .AnyAsync(item => item.WorkerId == workerId
                    && item.ActiveJobId == null
                    && item.LastCompletedAt.HasValue
                    && item.LastCompletedAt.Value >= after);
            if (idle) return;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Worker {workerId} did not leave its publication job after the outcome became unreadable.");
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string prefix)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Publication acknowledgement test",
            email = $"{prefix}-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<Guid> CreateDocumentJobAsync(HttpClient client, Guid workspaceId)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId,
            title = "Commit acknowledgement brief",
            description = "A synthetic document used to test durable publication recovery.",
            documentType = "report",
            length = "short",
            tone = "professional",
            language = "en",
            outputFormat = "both",
            attachmentIds = Array.Empty<Guid>(),
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("job").GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateResearchJobAsync(HttpClient client, Guid workspaceId)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/research-generation/jobs", new
        {
            workspaceId,
            question = "How should durable research publication recover an ambiguous commit?",
            depth = "standard",
            reportType = "research_report",
            language = "en",
            useWebSources = true,
            attachmentIds = Array.Empty<Guid>(),
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("job").GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateMusicJobAsync(HttpClient client, Guid workspaceId)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/music-generation/jobs", new
        {
            workspaceId,
            title = "Commit acknowledgement music",
            description = "A synthetic instrumental cue used to test durable publication recovery.",
            purpose = "Publication acknowledgement regression",
            genre = "ambient",
            mood = "calm",
            durationSeconds = 30,
            vocalPreference = "instrumental",
            language = "auto",
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("job").GetProperty("id").GetGuid();
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (method == HttpMethod.Post && (path == "/api/document-generation/jobs" || path == "/api/research-generation/jobs"))
            request.Headers.TryAddWithoutValidation("Idempotency-Key", $"publication-ack-{Guid.NewGuid():N}");
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    private static async Task<GenerationJobDto> WaitForTerminalAsync(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
            if (job?.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Generation job {jobId} did not reach a terminal state.");
    }

    private static async Task<GenerationProviderAttempt> WaitForAttemptTerminalAsync(
        GenerationJobsApiFactory factory,
        Guid jobId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var row = await db.GenerationProviderAttempts.AsNoTracking().SingleOrDefaultAsync(item => item.GenerationJobId == jobId);
            if (row is not null && row.Status != GenerationProviderAttemptStatus.Started) return row;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Provider attempt for generation job {jobId} did not reach a terminal state.");
    }

    private static async Task WaitForCommitFaultAsync(PublicationCommitFaultProbe probe)
    {
        try
        {
            await probe.FaultReached.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"Publication commit fault was not observed: {probe.Diagnostic}", exception);
        }
    }

    private static async Task AssertDurableSuccessAsync(TaslimDbContext db, Guid jobId)
    {
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        Assert.Equal(GenerationJobStatus.Succeeded, job.Status);
        Assert.Contains("assetId", job.ResultJson ?? string.Empty);
        Assert.True(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == jobId));
        Assert.True(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == jobId));
        var usage = Assert.Single(await db.UsageTransactions.AsNoTracking()
            .Where(item => item.RequestId == $"generation:{jobId:N}").ToListAsync());
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
    }

    private static async Task<List<StoredFile>> GetPublishedFilesAsync(TaslimDbContext db, Guid jobId)
    {
        var storedFileIds = await db.GenerationJobOutputs.AsNoTracking()
            .Where(item => item.GenerationJobId == jobId && item.StoredFileId.HasValue)
            .Select(item => item.StoredFileId!.Value)
            .ToListAsync();
        Assert.NotEmpty(storedFileIds);
        return await db.StoredFiles.AsNoTracking().Where(item => storedFileIds.Contains(item.Id)).ToListAsync();
    }
}
