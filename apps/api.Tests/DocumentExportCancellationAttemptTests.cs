using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Controllers;
using Taslim.Api.Domain;
using Taslim.Api.Documents;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Cross-test coordination gate. The assembly disables parallel test collections,
/// so a single active gate holder is sufficient; each test installs its own gate.
/// </summary>
public sealed class DocumentExportCancellationGateHolder
{
    public DocumentExportCancellationGate Gate { get; set; } = new();
}

public sealed class DocumentExportCancellationGate
{
    private readonly TaskCompletionSource providerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource providerRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource publisherStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource publisherRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource successfulAttemptFinalizationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<(decimal? Cost, bool Known)> successfulAttemptReconciled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int providerCallCount;
    private int successfulAttemptInterruptionClaimed;
    private int successfulAttemptInterruptionInjected;

    public Task ProviderStarted => providerStarted.Task;
    public Task PublisherStarted => publisherStarted.Task;
    public Task SuccessfulAttemptFinalizationStarted => successfulAttemptFinalizationStarted.Task;
    public Task<(decimal? Cost, bool Known)> SuccessfulAttemptReconciled => successfulAttemptReconciled.Task;
    public int ProviderCallCount => Volatile.Read(ref providerCallCount);

    // Only the linked-token regression should abort the synthetic provider on cancellation.
    // Other tests intentionally model a provider returning after cancellation to exercise
    // the publication-fence finalizer rather than the existing exception handler.
    public decimal? ReturnedActualCost { get; set; } = 0.0012m;
    public bool ReturnVerifiedSpendReceipt { get; set; }
    public bool HonorProviderCancellation { get; set; }
    public Exception? FailureAfterRelease { get; set; }
    public bool InterruptNextSuccessfulAttemptFinalization { get; set; }
    public bool CommitSuccessfulAttemptBeforeInterruption { get; set; }

    public void SignalProviderStarted()
    {
        Interlocked.Increment(ref providerCallCount);
        providerStarted.TrySetResult();
    }
    public void ReleaseProvider() => providerRelease.TrySetResult();
    public void SignalPublisherStarted() => publisherStarted.TrySetResult();
    public void ReleasePublisher() => publisherRelease.TrySetResult();
    public bool TryClaimSuccessfulAttemptInterruption() =>
        InterruptNextSuccessfulAttemptFinalization && Interlocked.CompareExchange(ref successfulAttemptInterruptionClaimed, 1, 0) == 0;
    public void SignalSuccessfulAttemptFinalizationStarted() => successfulAttemptFinalizationStarted.TrySetResult();
    public Task WaitForSuccessfulAttemptInterruptionAsync(CancellationToken cancellationToken) =>
        Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    public void MarkSuccessfulAttemptInterruptionInjected() => Interlocked.Exchange(ref successfulAttemptInterruptionInjected, 1);
    public bool SuccessfulAttemptInterruptionWasInjected => Volatile.Read(ref successfulAttemptInterruptionInjected) == 1;
    public void SignalSuccessfulAttemptReconciled(decimal? cost, bool known) => successfulAttemptReconciled.TrySetResult((cost, known));

    public async Task<bool> WaitForProviderReleaseAsync(CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(providerRelease.Task, Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        return completed == providerRelease.Task;
    }

    public async Task<bool> WaitForPublisherReleaseAsync(CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(publisherRelease.Task, Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        return completed == publisherRelease.Task;
    }
}

/// <summary>
/// Test-only one-shot interruption at the provider-attempt success CAS boundary. It
/// can model either a command cancelled before commit or a committed CAS whose reply
/// is lost before the worker updates its tracked copy.
/// </summary>
internal sealed class PublicationFenceInterruptionBudgetService(
    IGenerationBudgetService inner,
    DocumentExportCancellationGateHolder holder) : IGenerationBudgetService
{
    public Task<GenerationProviderAttempt> BeginAttemptAsync(
        GenerationJob job,
        string provider,
        string? model,
        GenerationCostEstimate estimate,
        CancellationToken cancellationToken = default) =>
        inner.BeginAttemptAsync(job, provider, model, estimate, cancellationToken);

    public bool TracksProviderReceipts(GenerationJob job) => inner.TracksProviderReceipts(job);

    public Task<VerifiedProviderSpendReceipt?> VerifyProviderSpendReceiptAsync(
        GenerationJob job,
        GenerationProviderAttempt attempt,
        AiUsageMetadata? adapterUsage,
        CancellationToken cancellationToken = default) =>
        inner.VerifyProviderSpendReceiptAsync(job, attempt, adapterUsage, cancellationToken);

    public Task<bool> FinalizeWithVerifiedProviderSpendReceiptAsync(
        GenerationProviderAttempt attempt,
        VerifiedProviderSpendReceipt receipt,
        GenerationProviderAttemptStatus status,
        string? failureCode = null,
        CancellationToken cancellationToken = default) =>
        inner.FinalizeWithVerifiedProviderSpendReceiptAsync(attempt, receipt, status, failureCode, cancellationToken);

    public Task RecordReportedCostAsync(
        GenerationJob job,
        GenerationProviderAttempt attempt,
        decimal reportedUsd,
        CancellationToken cancellationToken = default) =>
        inner.RecordReportedCostAsync(job, attempt, reportedUsd, cancellationToken);

    public async Task CompleteAttemptAsync(
        GenerationProviderAttempt attempt,
        decimal? actualProviderCostUsd,
        bool actualCostKnown,
        GenerationProviderAttemptStatus status,
        string? failureCode = null,
        CancellationToken cancellationToken = default)
    {
        var gate = holder.Gate;
        if (status == GenerationProviderAttemptStatus.SpendPending && gate.TryClaimSuccessfulAttemptInterruption())
        {
            gate.SignalSuccessfulAttemptFinalizationStarted();
            try
            {
                await gate.WaitForSuccessfulAttemptInterruptionAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (gate.CommitSuccessfulAttemptBeforeInterruption)
                {
                    await inner.CompleteAttemptAsync(attempt, actualProviderCostUsd, actualCostKnown, status, failureCode, CancellationToken.None);
                    ResetTrackedAttemptToStarted(attempt);
                }

                gate.MarkSuccessfulAttemptInterruptionInjected();
                throw;
            }
        }

        await inner.CompleteAttemptAsync(attempt, actualProviderCostUsd, actualCostKnown, status, failureCode, cancellationToken);
        if (status == GenerationProviderAttemptStatus.SpendPending && gate.SuccessfulAttemptInterruptionWasInjected)
            gate.SignalSuccessfulAttemptReconciled(actualProviderCostUsd, actualCostKnown);
    }

    private static void ResetTrackedAttemptToStarted(GenerationProviderAttempt attempt)
    {
        attempt.Status = GenerationProviderAttemptStatus.Started;
        attempt.ActualProviderCostUsd = null;
        attempt.ActualProviderCostKnown = false;
        attempt.FailureCode = null;
        attempt.ResultClassification = null;
        attempt.RateLimited = false;
        attempt.TimedOut = false;
        attempt.QualityControlRejected = false;
        attempt.CompletedAt = null;
    }
}

internal sealed class GatedDocumentProvider(DocumentExportCancellationGateHolder holder) : IDocumentGenerationProvider
{
    public async Task<DocumentProviderResult> GenerateAsync(DocumentGenerationPrompt prompt, DocumentGenerationOptions options, CancellationToken cancellationToken)
    {
        holder.Gate.SignalProviderStarted();
        if (!await holder.Gate.WaitForProviderReleaseAsync(holder.Gate.HonorProviderCancellation ? cancellationToken : CancellationToken.None))
            throw new OperationCanceledException(cancellationToken);
        if (holder.Gate.FailureAfterRelease is { } failure)
            throw failure;

        var draft = new DocumentDraft
        {
            Title = "Cancellation gate brief",
            Summary = "A deterministic draft used to hold the worker at the publication boundary.",
            Sections =
            [
                new DocumentSection
                {
                    Heading = "Key points",
                    Blocks = [new DocumentBlock { Type = DocumentBlockTypes.BulletList, Items = ["Cancellation must win over late completion.", "Publication stays fenced."] }],
                },
            ],
        };
        var usage = new AiUsageMetadata("document-gate", "document-gate", 80, null, 120, 0.0012m, holder.Gate.ReturnedActualCost, 8, "completed", false, PricingVersion: "document-gate-v1", Currency: "USD", CostBasis: UsageCostBasis.Actual);
        return new DocumentProviderResult(draft, usage);
    }
}

internal sealed class SyntheticDocumentAccountScopeResolver : IProviderAccountScopeResolver
{
    public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) =>
        string.Equals(providerKey, "unknown", StringComparison.Ordinal)
            ? $"synthetic-document-account:{workspaceId:N}"
            : null;
}

internal sealed class SyntheticDocumentCancellationAccountScopeResolver : IProviderAccountScopeResolver
{
    public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) =>
        string.IsNullOrWhiteSpace(providerKey) ? null : $"synthetic-document-account:{providerKey}:{workspaceId:N}";
}

internal sealed class ConditionalDocumentSpendReceiptVerifier(DocumentExportCancellationGateHolder holder) : IProviderSpendReceiptVerifier
{
    public bool CanVerify(string providerKey) => string.Equals(providerKey, "unknown", StringComparison.Ordinal);

    public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
        ProviderSpendReceiptVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!holder.Gate.ReturnVerifiedSpendReceipt || string.IsNullOrWhiteSpace(request.ProviderAccountKey))
            return Task.FromResult<VerifiedProviderSpendReceipt?>(null);

        return Task.FromResult<VerifiedProviderSpendReceipt?>(new VerifiedProviderSpendReceipt(
            request.GenerationJobId,
            request.ProviderAttemptId,
            request.JobConcurrencyToken,
            request.ProviderKey,
            request.ProviderAccountKey,
            request.ProviderExecutionId,
            $"synthetic-document-receipt:{request.ProviderAttemptId:N}",
            UsageCurrencies.Usd,
            ProviderSpendReceiptKind.FinalCost,
            0.0012m,
            new string('B', 64),
            ProviderSpendReceiptSource.AuthenticatedProviderResponse));
    }
}

internal sealed class NoDocumentSpendReceiptVerifier : IProviderSpendReceiptVerifier
{
    public bool CanVerify(string providerKey) => string.Equals(providerKey, "unknown", StringComparison.Ordinal);

    public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
        ProviderSpendReceiptVerificationRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<VerifiedProviderSpendReceipt?>(null);
}

internal sealed class SyntheticDocumentCancellationSpendReceiptVerifier(decimal finalCostUsd = SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd) : IProviderSpendReceiptVerifier
{
    public const decimal FinalCostUsd = 25m;
    private int calls;

    public int CallCount => Volatile.Read(ref calls);

    public bool CanVerify(string providerKey) => !string.IsNullOrWhiteSpace(providerKey);

    public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
        ProviderSpendReceiptVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls);
        if (string.IsNullOrWhiteSpace(request.ProviderAccountKey))
            return Task.FromResult<VerifiedProviderSpendReceipt?>(null);

        var evidence = $"synthetic-document-cancel|{request.GenerationJobId:N}|{request.ProviderAttemptId:N}|{request.JobConcurrencyToken:N}|{request.ProviderKey}|{request.ProviderAccountKey}|{finalCostUsd:0.00000000}|{UsageCurrencies.Usd}";
        return Task.FromResult<VerifiedProviderSpendReceipt?>(new VerifiedProviderSpendReceipt(
            request.GenerationJobId,
            request.ProviderAttemptId,
            request.JobConcurrencyToken,
            request.ProviderKey,
            request.ProviderAccountKey,
            request.ProviderExecutionId,
            $"synthetic-document-cancel:{request.ProviderAttemptId:N}",
            UsageCurrencies.Usd,
            ProviderSpendReceiptKind.FinalCost,
            finalCostUsd,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence))),
            ProviderSpendReceiptSource.AuthenticatedProviderResponse));
    }
}

/// <summary>
/// Delegates every publication call but pauses on the first representation
/// publication so a test can commit a cancellation inside the publication window.
/// Resolves the real publisher lazily so the decorator never captures services
/// outside the worker scope that asked for it.
/// </summary>
internal sealed class GatedDocumentAssetPublisher(
    IServiceProvider serviceProvider,
    DocumentExportCancellationGateHolder holder) : IGeneratedAssetPublisher
{
    private int prepareCount;

    public async Task<PreparedGenerationOutput> PrepareAsync(GenerationJob job, GenerationHandlerOutput output, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref prepareCount) == 1)
        {
            holder.Gate.SignalPublisherStarted();
            if (!await holder.Gate.WaitForPublisherReleaseAsync(cancellationToken))
                throw new OperationCanceledException(cancellationToken);
        }
        return await Inner.PrepareAsync(job, output, cancellationToken);
    }

    public Task DiscardAsync(PreparedGenerationOutput publication, CancellationToken cancellationToken = default) =>
        Inner.DiscardAsync(publication, cancellationToken);

    private GeneratedAssetPublisher Inner =>
        (GeneratedAssetPublisher)serviceProvider.GetRequiredService(typeof(GeneratedAssetPublisher));
}

public class DocumentExportCancellationAttemptApiFactory : GenerationJobsApiFactory
{
    private readonly DocumentExportCancellationGateHolder holder = new();
    public bool EnableSharedUserCap { get; set; }

    public DocumentExportCancellationGate InstallGate()
    {
        var gate = new DocumentExportCancellationGate();
        holder.Gate = gate;
        return gate;
    }

    public Task StopHostAsync() => Task.Run(Dispose);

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
        builder.UseSetting("DocumentGeneration:Enabled", "true");
        builder.UseSetting("DocumentGeneration:RequestedTier", "Fast");
        builder.ConfigureServices(services =>
        {
            services.AddSingleton(holder);
            services.AddSingleton<IProviderAccountScopeResolver, SyntheticDocumentAccountScopeResolver>();
            services.AddSingleton<IProviderSpendReceiptVerifier, ConditionalDocumentSpendReceiptVerifier>();
            services.RemoveAll<IGenerationBudgetService>();
            services.AddScoped<GenerationBudgetService>();
            services.AddScoped<IGenerationBudgetService>(provider =>
                new PublicationFenceInterruptionBudgetService(provider.GetRequiredService<GenerationBudgetService>(), holder));
            if (EnableSharedUserCap)
                services.PostConfigure<GenerationBudgetOptions>(options =>
                {
                    options.Enabled = true;
                    options.UserEstimatedCostCeilingUsd = 5m;
                });
            services.RemoveAll<IDocumentGenerationProvider>();
            services.AddSingleton<IDocumentGenerationProvider, GatedDocumentProvider>();
            services.RemoveAll<IGeneratedAssetPublisher>();
            services.AddScoped<GeneratedAssetPublisher>();
            services.AddScoped<IGeneratedAssetPublisher, GatedDocumentAssetPublisher>();
        });
    }
}

internal sealed class VerifiedDocumentCancellationApiFactory : DocumentExportCancellationAttemptApiFactory
{
    public SyntheticDocumentCancellationSpendReceiptVerifier ReceiptVerifier { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IProviderAccountScopeResolver>();
            services.AddSingleton<IProviderAccountScopeResolver, SyntheticDocumentCancellationAccountScopeResolver>();
            services.RemoveAll<IProviderSpendReceiptVerifier>();
            services.AddSingleton<IProviderSpendReceiptVerifier>(ReceiptVerifier);
            services.PostConfigure<UsageControlOptions>(options =>
            {
                options.GuardrailsEnabled = true;
                options.RejectUnknownEstimates = true;
                options.DailyWorkspaceProviderCostCeilingUsd = SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd;
                options.MonthlyWorkspaceProviderCostCeilingUsd = SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd;
            });
        });
    }
}

public sealed class DocumentExportCancellationAttemptTests : IClassFixture<DocumentExportCancellationAttemptApiFactory>
{
    private readonly DocumentExportCancellationAttemptApiFactory factory;

    public DocumentExportCancellationAttemptTests(DocumentExportCancellationAttemptApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Theory(Timeout = 90_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_failure_after_durable_cancellation_settles_only_verified_spend_and_keeps_unknown_spend_pending(bool seedKnownReceipt)
    {
        const decimal reportedCostUsd = 0.0012m;
        var gate = factory.InstallGate();
        gate.FailureAfterRelease = new AiProviderUnavailableException();
        gate.ReturnVerifiedSpendReceipt = seedKnownReceipt;
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        await WaitForCancellationVisible(client, created.Job.Id);
        gate.ReleaseProvider();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentCancelled, terminal.ErrorCode);
        Assert.Equal(1, gate.ProviderCallCount);

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var attemptAfterFailure = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
        Assert.Equal(seedKnownReceipt ? GenerationProviderAttemptStatus.Cancelled : GenerationProviderAttemptStatus.SpendPending,
            attemptAfterFailure.Status);
        Assert.Equal(seedKnownReceipt ? "Cancelled" : "SpendPending", attemptAfterFailure.ResultClassification);
        Assert.Equal(seedKnownReceipt ? GenerationJobErrorCodes.DocumentCancelled : GenerationJobErrorCodes.Cancelled,
            attemptAfterFailure.FailureCode);
        Assert.Equal(seedKnownReceipt, attemptAfterFailure.ActualProviderCostKnown);
        Assert.Equal(seedKnownReceipt ? reportedCostUsd : null, attemptAfterFailure.ActualProviderCostUsd);
        Assert.Equal(seedKnownReceipt, attemptAfterFailure.ProviderSpendReceiptVerified);
        Assert.NotNull(attemptAfterFailure.CompletedAt);

        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
        Assert.Equal(seedKnownReceipt ? UsageTransactionStatus.Cancelled : UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(seedKnownReceipt ? reportedCostUsd : 0m, usage.ProviderCostUsd);
        Assert.Equal(seedKnownReceipt, usage.ProviderCostKnown);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
        Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Job.Id));
    }

    [Fact(Timeout = 90_000)]
    public async Task Provider_failure_that_wins_before_cancellation_fails_job_attempt_and_usage_without_customer_debit()
    {
        var gate = factory.InstallGate();
        gate.ReturnVerifiedSpendReceipt = true;
        var failureUsage = new AiUsageMetadata("document-gate", "document-gate", 80, null, 120, 0.0012m, 0.0012m, 8,
            "failed", false, PricingVersion: "document-gate-v1", Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual);
        gate.FailureAfterRelease = new DocumentGenerationStageException(DocumentGenerationStages.Provider,
            GenerationJobErrorCodes.DocumentProviderUnavailable, "The synthetic provider failed with a known receipt.",
            failureUsage, new AiProviderUnavailableException());
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        var terminal = await WaitForTerminal(client, created.Job.Id);

        Assert.Equal(GenerationJobStatus.Failed.ToString(), terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentProviderUnavailable, terminal.ErrorCode);
        Assert.False(terminal.CancellationRequested);
        Assert.Equal(1, gate.ProviderCallCount);

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
        Assert.Equal(GenerationProviderAttemptStatus.Failed, attempt.Status);
        Assert.Equal("Failed", attempt.ResultClassification);
        Assert.Equal(terminal.ErrorCode, attempt.FailureCode);
        Assert.True(attempt.ActualProviderCostKnown);
        Assert.Equal(0.0012m, attempt.ActualProviderCostUsd);

        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
        Assert.Equal(UsageTransactionStatus.Failed, usage.Status);
        Assert.True(usage.ProviderCostKnown);
        Assert.Equal(0.0012m, usage.ProviderCostUsd);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
    }

    [Fact(Timeout = 90_000)]
    public async Task Ordinary_provider_success_still_succeeds_and_records_usage_without_customer_debit()
    {
        var gate = factory.InstallGate();
        gate.ReturnVerifiedSpendReceipt = true;
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleasePublisher();
        var terminal = await WaitForTerminal(client, created.Job.Id);

        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), terminal.Status);
        Assert.Equal(1, gate.ProviderCallCount);

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
        Assert.Equal(GenerationProviderAttemptStatus.Succeeded, attempt.Status);
        Assert.Equal(0.0012m, attempt.ActualProviderCostUsd);
        Assert.True(attempt.ActualProviderCostKnown);

        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
        Assert.Equal(UsageTransactionStatus.Completed, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.True(usage.IsBillable);
        Assert.True(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
    }

    [Fact(Timeout = 90_000)]
    public async Task Verified_document_cancellation_counts_in_all_scopes_and_blocks_second_paid_request_at_cap()
    {
        using var isolatedFactory = new VerifiedDocumentCancellationApiFactory();
        using (var setupScope = isolatedFactory.Services.CreateScope())
            setupScope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        var gate = isolatedFactory.InstallGate();
        using var client = isolatedFactory.CreateClient();
        var auth = await Register(client);
        var workspaceId = auth.PersonalWorkspace.Id;
        var projectId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        using (var setupScope = isolatedFactory.Services.CreateScope())
        {
            var setupDb = setupScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            setupDb.Projects.Add(new Project
            {
                Id = projectId,
                WorkspaceId = workspaceId,
                Name = "Verified cancellation cap",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await setupDb.SaveChangesAsync();
        }

        var created = await CreateDocumentJob(client, workspaceId, projectId);
        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        using (var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null))
            Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        await WaitForCancellationVisible(client, created.Job.Id);
        gate.ReleaseProvider();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentCancelled, terminal.ErrorCode);

        using var verifyScope = isolatedFactory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id);
        var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
        Assert.True(isolatedFactory.ReceiptVerifier.CallCount == 1,
            $"Provider={attempt.Provider}; Account={attempt.ProviderAccountKey}; Status={attempt.Status}; ActualKnown={attempt.ActualProviderCostKnown}");
        var reservation = await db.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");

        Assert.Equal(GenerationJobTypes.DocumentGenerate, job.JobType);
        Assert.Equal(projectId, job.ProjectId);
        Assert.Equal(GenerationProviderAttemptStatus.Cancelled, attempt.Status);
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(attempt));
        Assert.Equal(SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd, attempt.ActualProviderCostUsd);
        Assert.True(attempt.ActualProviderCostKnown);
        Assert.Equal(UsageFeature.Document, reservation.Feature);
        Assert.Equal($"generation:{job.Id:N}", reservation.RequestId);
        Assert.Equal(job.WorkspaceId, reservation.WorkspaceId);
        Assert.Equal(job.CreatedByUserId, reservation.UserId);
        Assert.Equal(job.ProjectId, reservation.ProjectId);
        Assert.Equal(UsageTransactionStatus.Cancelled, reservation.Status);
        Assert.Equal(SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd, reservation.ProviderCostUsd);
        Assert.True(reservation.ProviderCostKnown);
        Assert.False(reservation.IsBillable);
        Assert.Equal(0m, reservation.ChargedAmount);

        var capService = new GenerationCostGuardrailService(db, Options.Create(new GenerationBudgetOptions
        {
            Enabled = true,
            WorkspaceInternalSafetyCeilingUsd = SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd,
            UserEstimatedCostCeilingUsd = SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd,
            ProjectEstimatedCostCeilingUsd = SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd,
        }));
        var atCap = await capService.EvaluateAsync(auth.User.Id, workspaceId, projectId,
            new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, "synthetic-test", now, "synthetic-document-test", []), true);
        Assert.True(atCap.Allowed);
        Assert.Equal(SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd, atCap.WorkspaceCap!.UsedUsd);
        Assert.Equal(SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd, atCap.UserCap!.UsedUsd);
        Assert.Equal(SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd, atCap.ProjectCap!.UsedUsd);

        var oneMore = await capService.EvaluateAsync(auth.User.Id, workspaceId, projectId,
            new GenerationCostEstimate(true, 0.00000001m, UsageCurrencies.Usd, "synthetic-test", now, "synthetic-document-test", []), true);
        Assert.False(oneMore.Allowed);
        Assert.Equal(SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd, oneMore.WorkspaceCap!.UsedUsd);
        Assert.Equal(SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd, oneMore.UserCap!.UsedUsd);
        Assert.Equal(SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd, oneMore.ProjectCap!.UsedUsd);

        var windowCheck = await verifyScope.ServiceProvider.GetRequiredService<IUsageCostControl>()
            .CheckPreflightAsync(workspaceId, UsageFeature.Document, 0.00000001m);
        Assert.Equal("DAILY_COST_CEILING_EXCEEDED", windowCheck.RejectionCode);
        var monthlyControl = new UsageCostControl(db, Options.Create(new UsageControlOptions
        {
            GuardrailsEnabled = true,
            MonthlyWorkspaceProviderCostCeilingUsd = SyntheticDocumentCancellationSpendReceiptVerifier.FinalCostUsd,
        }), NullLogger<UsageCostControl>.Instance);
        var monthlyWindowCheck = await monthlyControl.CheckPreflightAsync(
            workspaceId, UsageFeature.Document, 0.00000001m);
        Assert.Equal("MONTHLY_COST_CEILING_EXCEEDED", monthlyWindowCheck.RejectionCode);
        using var secondRequest = await SubmitDocumentJob(client, workspaceId, projectId);
        Assert.Equal(HttpStatusCode.TooManyRequests, secondRequest.StatusCode);
        using var responseBody = JsonDocument.Parse(await secondRequest.Content.ReadAsStringAsync());
        Assert.Equal("DAILY_COST_CEILING_EXCEEDED", responseBody.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(1, await db.GenerationJobs.AsNoTracking().CountAsync(item => item.CreatedByUserId == auth.User.Id));
        Assert.Equal(1, await db.GenerationProviderAttempts.AsNoTracking().CountAsync(item => item.GenerationJobId == job.Id));
    }

    [Fact(Timeout = 90_000)]
    public async Task Cancellation_after_provider_start_keeps_spend_pending_and_blocks_retry()
    {
        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        await WaitForCancellationVisible(client, created.Job.Id);
        gate.ReleaseProvider();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentCancelled, terminal.ErrorCode);
        Assert.DoesNotContain("assetId", terminal.ResultJson ?? string.Empty);

        using (var retry = await SendWithCsrf(client, HttpMethod.Post,
            $"/api/generation/jobs/{created.Job.Id}/retry", null, $"held-provider-retry-{Guid.NewGuid():N}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
            using var body = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
            Assert.Equal(GenerationJobErrorCodes.ProviderSpendReceiptRequired,
                body.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
        Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Job.Id));

        var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking().Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.NotNull(attempt.CompletedAt);
        Assert.Equal("SpendPending", attempt.ResultClassification);
        Assert.StartsWith("synthetic-document-account:", attempt.ProviderAccountKey);
        Assert.False(attempt.ProviderSpendReceiptVerified);
        Assert.Null(attempt.ActualProviderCostUsd);
        Assert.False(attempt.ActualProviderCostKnown);

        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
    }

    [Fact(Timeout = 90_000)]
    public async Task Cancellation_committed_while_a_representation_publication_is_in_flight_discards_it_and_finalizes_the_attempt()
    {
        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));

        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        await WaitForCancellationVisible(client, created.Job.Id);
        gate.ReleasePublisher();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentCancelled, terminal.ErrorCode);
        Assert.DoesNotContain("assetId", terminal.ResultJson ?? string.Empty);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
        Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Job.Id));
        Assert.Equal(0, await db.StoredFiles.AsNoTracking().CountAsync(item => item.Status == StoredFileStatus.Ready && item.ConversationId == null && item.OriginalFileName.Contains("cancellation-gate-brief")));

        var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking().Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.NotNull(attempt.CompletedAt);
        Assert.Equal("SpendPending", attempt.ResultClassification);

        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
    }

    [Fact(Timeout = 90_000)]
    public async Task Cancellation_at_publication_fence_does_not_treat_adapter_cost_as_a_provider_receipt()
    {
        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));

        const decimal reportedCostUsd = 0.0012m;
        // Test-only direct column mutation after handler return but before publication.
        // It is not provider-authenticated evidence; the worker still holds a stale
        // Started copy and must leave final spend unresolved.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = await db.GenerationProviderAttempts.SingleAsync(item => item.GenerationJobId == created.Job.Id);
            Assert.Equal(GenerationProviderAttemptStatus.Started, attempt.Status);
            attempt.ActualProviderCostUsd = reportedCostUsd;
            attempt.ActualProviderCostKnown = true;
            attempt.Currency = UsageCurrencies.Usd;
            await db.SaveChangesAsync();
        }

        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        await WaitForCancellationVisible(client, created.Job.Id);
        gate.ReleasePublisher();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentCancelled, terminal.ErrorCode);
        Assert.DoesNotContain("assetId", terminal.ResultJson ?? string.Empty);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
        Assert.False(await verifyDb.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Job.Id));

        var finalizedAttempt = Assert.Single(await verifyDb.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, finalizedAttempt.Status);
        Assert.Equal("SpendPending", finalizedAttempt.ResultClassification);
        Assert.Equal(GenerationJobErrorCodes.Cancelled, finalizedAttempt.FailureCode);
        Assert.Null(finalizedAttempt.ActualProviderCostUsd);
        Assert.False(finalizedAttempt.ActualProviderCostKnown);
        Assert.Equal(UsageCurrencies.Usd, finalizedAttempt.Currency);
        Assert.NotNull(finalizedAttempt.CompletedAt);

        var usage = await verifyDb.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
    }

    [Fact(Timeout = 90_000)]
    public async Task Cancellation_observed_by_the_linked_worker_token_keeps_the_attempt_spend_pending()
    {
        var gate = factory.InstallGate();
        gate.HonorProviderCancellation = true;
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        gate.ReleaseProvider();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));

        var attempts = await db.GenerationProviderAttempts.AsNoTracking().Where(item => item.GenerationJobId == created.Job.Id).ToListAsync();
        var attempt = Assert.Single(attempts);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.NotNull(attempt.CompletedAt);
    }

    [Theory(Timeout = 90_000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Shutdown_interruption_during_publication_transaction_rolls_back_success_and_holds_spend(
        bool successCasCommittedBeforeInterruption, bool providerReportsCostMetadata)
    {
        using var isolatedFactory = new DocumentExportCancellationAttemptApiFactory();
        isolatedFactory.EnableSharedUserCap = true;
        using (var setupScope = isolatedFactory.Services.CreateScope())
            setupScope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        var gate = isolatedFactory.InstallGate();
        gate.InterruptNextSuccessfulAttemptFinalization = true;
        gate.CommitSuccessfulAttemptBeforeInterruption = successCasCommittedBeforeInterruption;
        if (!providerReportsCostMetadata) gate.ReturnedActualCost = null;
        using var client = isolatedFactory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));
        using (var scope = isolatedFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var receipt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.Started, receipt.Status);
            // Adapter metadata alone is not persisted as an authenticated provider receipt.
            Assert.Null(receipt.ActualProviderCostUsd);
            Assert.False(receipt.ActualProviderCostKnown);
        }
        gate.ReleasePublisher();
        await gate.SuccessfulAttemptFinalizationStarted.WaitAsync(TimeSpan.FromSeconds(20));

        // The spend hold is now written in the publication transaction. Interrupting
        // while that transaction is open must roll back success and preserve a hold.
        var stopTask = isolatedFactory.StopHostAsync();
        var interruptedSpend = await gate.SuccessfulAttemptReconciled.WaitAsync(TimeSpan.FromSeconds(20));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(interruptedSpend.Known);
        Assert.Null(interruptedSpend.Cost);

        using (var db = isolatedFactory.CreateVerificationContext())
        {
            var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id);
            Assert.Equal(GenerationJobStatus.Cancelled, job.Status);
            Assert.DoesNotContain("assetId", job.ResultJson ?? string.Empty);
            Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Job.Id));
            Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));

            var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
            Assert.Equal("SpendPending", attempt.ResultClassification);
            Assert.Null(attempt.ActualProviderCostUsd);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.NotNull(attempt.CompletedAt);
            Assert.False(attempt.ProviderSpendReceiptVerified);

            var usage = await db.UsageTransactions.AsNoTracking()
                .SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
            Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
            Assert.Equal(0m, usage.ChargedAmount);
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task Late_success_finalization_after_a_fence_cancel_cannot_overwrite_SpendPending()
    {
        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        await WaitForCancellationVisible(client, created.Job.Id);
        gate.ReleaseProvider();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);

        Assert.Equal(GenerationJobErrorCodes.DocumentCancelled, terminal.ErrorCode);

        // The first fence exit records the unresolved provider spend separately from
        // the job cancellation; a late callback cannot overwrite that terminal hold.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        }

        // A late adapter success from an independent scope must not mutate the
        // terminal SpendPending attempt or turn its adapter cost into a receipt.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
            var attempt = await db.GenerationProviderAttempts.SingleAsync(item => item.GenerationJobId == created.Job.Id);
            await budget.CompleteAttemptAsync(attempt, 0.0012m, true, GenerationProviderAttemptStatus.Succeeded, null, CancellationToken.None);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
            Assert.Equal("SpendPending", attempt.ResultClassification);
            Assert.Null(attempt.ActualProviderCostUsd);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.Equal(GenerationJobErrorCodes.Cancelled, attempt.FailureCode);

            Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
            var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
            Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
            Assert.Equal(0m, usage.ChargedAmount);
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task Concurrent_late_finalizations_cannot_overwrite_SpendPending_or_release_the_reservation()
    {
        var gate = factory.InstallGate();
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.ReleaseProvider();
        await gate.PublisherStarted.WaitAsync(TimeSpan.FromSeconds(20));

        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        await WaitForCancellationVisible(client, created.Job.Id);
        gate.ReleasePublisher();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);

        // The cancellation fence records an unresolved-spend terminal attempt before
        // the job becomes Cancelled; late finalizers must leave it held.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        }

        // Race late adapter outcomes and a duplicate cancel from independent scopes.
        // The SpendPending terminal-state guard makes every finalization a no-op and
        // leaves the reservation held without attributing adapter cost.
        var finalizers = new[]
        {
            (Status: GenerationProviderAttemptStatus.Succeeded, Cost: (decimal?)0.0012m, FailureCode: (string?)null),
            (Status: GenerationProviderAttemptStatus.Succeeded, Cost: (decimal?)0.0009m, FailureCode: (string?)null),
            (Status: GenerationProviderAttemptStatus.Failed, Cost: (decimal?)0.0012m, FailureCode: (string?)"PROVIDER_TIMEOUT"),
            (Status: GenerationProviderAttemptStatus.Cancelled, Cost: (decimal?)null, FailureCode: (string?)GenerationJobErrorCodes.Cancelled),
        };
        await Task.WhenAll(finalizers.Select(async finalizer =>
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
            var attempt = await db.GenerationProviderAttempts.SingleAsync(item => item.GenerationJobId == created.Job.Id);
            await budget.CompleteAttemptAsync(attempt, finalizer.Cost, finalizer.Cost.HasValue, finalizer.Status, finalizer.FailureCode, CancellationToken.None);
        }));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempts = await db.GenerationProviderAttempts.AsNoTracking().Where(item => item.GenerationJobId == created.Job.Id).ToListAsync();
            var attempt = Assert.Single(attempts);
            Assert.Equal(1, attempt.AttemptNumber);
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
            Assert.Equal("SpendPending", attempt.ResultClassification);
            Assert.Null(attempt.ActualProviderCostUsd);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.NotNull(attempt.CompletedAt);

            Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
            Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Job.Id));

            var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{created.Job.Id:N}");
            Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
            Assert.Equal(0m, usage.ChargedAmount);
        }

        var afterRace = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{created.Job.Id}");
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), afterRace!.Status);
        Assert.DoesNotContain("assetId", afterRace.ResultJson ?? string.Empty);
    }

    [Fact(Timeout = 90_000)]
    public async Task Two_finalizers_that_both_observed_the_started_attempt_elect_one_winner_and_the_stale_writer_adopts_it()
    {
        // Synthetic deterministic contention: two independent scopes read the same
        // provider attempt while it is still Started - the interleaving the previous
        // read-check-write mishandled - and then each finalizes with a different
        // terminal outcome. The compare-and-set must let the first writer commit and
        // force the stale second writer to adopt it instead of last-write-winning.
        using var client = factory.CreateClient();
        var auth = await Register(client);

        Guid attemptId;
        var succeededCost = 0.0007m;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = new GenerationJob
            {
                Id = Guid.NewGuid(),
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                JobType = GenerationJobTypes.DocumentGenerate,
                Status = GenerationJobStatus.Cancelled,
                InputJson = "{}",
                CreatedAt = DateTime.UtcNow,
            };
            var attempt = new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(),
                GenerationJobId = job.Id,
                JobConcurrencyToken = job.ConcurrencyToken,
                IdempotencyKey = $"generation:{job.Id:N}:attempt:1",
                Capability = job.JobType,
                AttemptNumber = 1,
                Provider = "synthetic-contender",
                Status = GenerationProviderAttemptStatus.Started,
                ResultClassification = "Started",
                EstimatedProviderCostUsd = succeededCost,
                EstimatedProviderCostKnown = true,
                FinalizationKey = $"generation:{job.Id:N}:attempt:1",
                StartedAt = DateTime.UtcNow,
            };
            db.GenerationJobs.Add(job);
            db.GenerationProviderAttempts.Add(attempt);
            await db.SaveChangesAsync();
            attemptId = attempt.Id;
        }

        using var staleScope = factory.Services.CreateScope();
        using var winnerScope = factory.Services.CreateScope();
        var staleDb = staleScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var winnerDb = winnerScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var staleCopy = await staleDb.GenerationProviderAttempts.SingleAsync(item => item.Id == attemptId);
        var winnerCopy = await winnerDb.GenerationProviderAttempts.SingleAsync(item => item.Id == attemptId);
        Assert.Equal(GenerationProviderAttemptStatus.Started, staleCopy.Status);
        Assert.Equal(GenerationProviderAttemptStatus.Started, winnerCopy.Status);

        await winnerScope.ServiceProvider.GetRequiredService<IGenerationBudgetService>()
            .CompleteAttemptAsync(winnerCopy, succeededCost, true, GenerationProviderAttemptStatus.Succeeded, null, CancellationToken.None);
        await staleScope.ServiceProvider.GetRequiredService<IGenerationBudgetService>()
            .CompleteAttemptAsync(staleCopy, null, false, GenerationProviderAttemptStatus.Cancelled, GenerationJobErrorCodes.Cancelled, CancellationToken.None);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking().Where(item => item.Id == attemptId).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.Succeeded, attempt.Status);
            Assert.Equal("Succeeded", attempt.ResultClassification);
            Assert.Equal(succeededCost, attempt.ActualProviderCostUsd);
            Assert.True(attempt.ActualProviderCostKnown);
            Assert.Null(attempt.FailureCode);
            Assert.NotNull(attempt.CompletedAt);
        }

        // The losing scope adopted the committed winner instead of carrying its own
        // superseded outcome, so any later use of its copy - and its own flush -
        // repeats the committed outcome rather than overwriting status or cost.
        Assert.Equal(GenerationProviderAttemptStatus.Succeeded, staleCopy.Status);
        Assert.Equal(succeededCost, staleCopy.ActualProviderCostUsd);
        Assert.Null(staleCopy.FailureCode);
    }

    [DisposablePostgresFact]
    public async Task Concurrent_postgres_finalizers_that_both_observed_the_started_attempt_commit_exactly_one_outcome()
    {
        // Deterministic contention regression against the disposable PostgreSQL the
        // API CI job provisions (skipped elsewhere; never against production data).
        // Two independent contexts read the attempt while it is still Started and,
        // gated by a command barrier so both compare-and-set UPDATEs reach the engine
        // while the other is in flight, finalize with different terminal outcomes.
        // Exactly one UPDATE may affect a row; the loser must adopt the committed
        // winner so the attempt status and provider-cost attribution never disagree.
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"attempt_cas_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = admin.CreateCommand();
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        var costedOutcome = (Status: GenerationProviderAttemptStatus.Succeeded, Cost: (decimal?)0.0042m, CostKnown: true, FailureCode: (string?)null, Classification: "Succeeded");
        var cancelledOutcome = (Status: GenerationProviderAttemptStatus.Cancelled, Cost: (decimal?)null, CostKnown: false, FailureCode: (string?)GenerationJobErrorCodes.Cancelled, Classification: "Cancelled");
        try
        {
            var scopedBuilder = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false };
            Guid attemptId;
            var plainOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scopedBuilder.ConnectionString).Options;
            await using (var db = new TaslimDbContext(plainOptions))
            {
                await db.Database.EnsureCreatedAsync();
                var now = DateTime.UtcNow;
                var userId = Guid.NewGuid();
                db.Users.Add(new ApplicationUser
                {
                    Id = userId,
                    UserName = $"attempt-cas-{userId:N}@example.com",
                    NormalizedUserName = $"ATTEMPT-CAS-{userId:N}@EXAMPLE.COM",
                    Email = $"attempt-cas-{userId:N}@example.com",
                    NormalizedEmail = $"ATTEMPT-CAS-{userId:N}@EXAMPLE.COM",
                    DisplayName = "Attempt CAS Tester",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                var workspaceId = Guid.NewGuid();
                db.Workspaces.Add(new Workspace
                {
                    Id = workspaceId,
                    Name = "Attempt CAS Workspace",
                    Slug = $"attempt-cas-{workspaceId:N}",
                    Type = WorkspaceType.Personal,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                var jobId = Guid.NewGuid();
                db.GenerationJobs.Add(new GenerationJob
                {
                    Id = jobId,
                    WorkspaceId = workspaceId,
                    CreatedByUserId = userId,
                    JobType = GenerationJobTypes.DocumentGenerate,
                    Status = GenerationJobStatus.Cancelled,
                    InputJson = "{}",
                    CreatedAt = now,
                });
                var attempt = new GenerationProviderAttempt
                {
                    Id = Guid.NewGuid(),
                    GenerationJobId = jobId,
                    JobConcurrencyToken = Guid.NewGuid(),
                    IdempotencyKey = $"generation:{jobId:N}:attempt:1",
                    Capability = GenerationJobTypes.DocumentGenerate,
                    AttemptNumber = 1,
                    Provider = "synthetic-contender",
                    Status = GenerationProviderAttemptStatus.Started,
                    ResultClassification = "Started",
                    EstimatedProviderCostUsd = 0.0042m,
                    EstimatedProviderCostKnown = true,
                    FinalizationKey = $"generation:{jobId:N}:attempt:1",
                    StartedAt = now,
                };
                db.GenerationProviderAttempts.Add(attempt);
                await db.SaveChangesAsync();
                attemptId = attempt.Id;
            }

            var barrier = new AttemptFinalizationCasBarrierInterceptor();
            var contendedOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedBuilder.ConnectionString)
                .AddInterceptors(barrier)
                .Options;

            var loadCountdown = new CountdownEvent(2);

            async Task<GenerationProviderAttempt> FinalizeOnFreshContext(
                (GenerationProviderAttemptStatus Status, decimal? Cost, bool CostKnown, string? FailureCode, string Classification) outcome)
            {
                await using var db = new TaslimDbContext(contendedOptions);
                var budget = new GenerationBudgetService(db, Options.Create(new GenerationBudgetOptions()), NullLogger<GenerationBudgetService>.Instance);
                var attempt = await db.GenerationProviderAttempts.SingleAsync(item => item.Id == attemptId);
                Assert.Equal(GenerationProviderAttemptStatus.Started, attempt.Status);
                // Both finalizers must pass the read phase before either compare-and-set runs.
                loadCountdown.Signal();
                loadCountdown.Wait(TimeSpan.FromSeconds(30));
                await budget.CompleteAttemptAsync(attempt, outcome.Cost, outcome.CostKnown, outcome.Status, outcome.FailureCode, CancellationToken.None);
                return attempt;
            }

            var costedTask = Task.Run(() => FinalizeOnFreshContext(costedOutcome));
            var cancelledTask = Task.Run(() => FinalizeOnFreshContext(cancelledOutcome));
            await barrier.WaitForBothCasCommandsAsync(TimeSpan.FromSeconds(60));
            barrier.ReleaseCasCommands();
            var costedCopy = await costedTask;
            var cancelledCopy = await cancelledTask;

            // The signature of the atomic guard: exactly one compare-and-set committed.
            Assert.Equal(new[] { 0, 1 }, barrier.AffectedRows.OrderBy(count => count).ToArray());

            using (var verify = new TaslimDbContext(plainOptions))
            {
                var attempt = Assert.Single(await verify.GenerationProviderAttempts.AsNoTracking().Where(item => item.Id == attemptId).ToListAsync());
                Assert.NotNull(attempt.CompletedAt);
                var committedCosted = attempt.Status == costedOutcome.Status
                    && attempt.ActualProviderCostUsd == costedOutcome.Cost
                    && attempt.ActualProviderCostKnown == costedOutcome.CostKnown
                    && attempt.FailureCode == costedOutcome.FailureCode
                    && attempt.ResultClassification == costedOutcome.Classification;
                var committedCancelled = attempt.Status == cancelledOutcome.Status
                    && attempt.ActualProviderCostUsd == cancelledOutcome.Cost
                    && attempt.ActualProviderCostKnown == cancelledOutcome.CostKnown
                    && attempt.FailureCode == cancelledOutcome.FailureCode
                    && attempt.ResultClassification == cancelledOutcome.Classification;
                Assert.True(committedCosted || committedCancelled, "The committed attempt mixes status and cost attribution across finalizers.");

                // Whichever finalizer lost, its in-context copy adopted the durable
                // winner, so a later flush of that context cannot rewrite the outcome.
                Assert.Equal(attempt.Status, costedCopy.Status);
                Assert.Equal(attempt.ActualProviderCostUsd, costedCopy.ActualProviderCostUsd);
                Assert.Equal(attempt.FailureCode, costedCopy.FailureCode);
                Assert.Equal(attempt.Status, cancelledCopy.Status);
                Assert.Equal(attempt.ActualProviderCostUsd, cancelledCopy.ActualProviderCostUsd);
                Assert.Equal(attempt.FailureCode, cancelledCopy.FailureCode);
            }
        }
        finally
        {
            await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// Holds the two contending compare-and-set UPDATE statements in flight until both
    /// reach the engine, so the loser's Status = Started predicate is re-evaluated
    /// against the winner's committed row. Plain SaveChanges flushes (WHERE only on Id)
    /// pass through unheld.
    /// </summary>
    private sealed class AttemptFinalizationCasBarrierInterceptor : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<int> affectedRows = new();
        private readonly TaskCompletionSource<bool> bothCasCommands = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> releaseCasCommands = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int casCommandCount;

        public int[] AffectedRows => affectedRows.ToArray();
        public Task WaitForBothCasCommandsAsync(TimeSpan timeout) => bothCasCommands.Task.WaitAsync(timeout);
        public void ReleaseCasCommands() => releaseCasCommands.TrySetResult(true);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!IsAttemptStatusCompareAndSet(command)) return result;
            var count = Interlocked.Increment(ref casCommandCount);
            if (count == 2) bothCasCommands.TrySetResult(true);
            if (count > 2) throw new InvalidOperationException("Expected exactly two compare-and-set finalization commands in the PostgreSQL contention test.");
            await releaseCasCommands.Task.WaitAsync(cancellationToken);
            return result;
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (IsAttemptStatusCompareAndSet(command)) affectedRows.Enqueue(result);
            return ValueTask.FromResult(result);
        }

        private static bool IsAttemptStatusCompareAndSet(DbCommand command)
        {
            var sql = command.CommandText;
            if (!IsAttemptUpdate(command)) return false;
            var whereIndex = sql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
            if (whereIndex < 0) return false;
            return System.Text.RegularExpressions.Regex.IsMatch(
                sql[whereIndex..],
                @"""?Status""?\s*=",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }

        private static bool IsAttemptUpdate(DbCommand command) =>
            command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && command.CommandText.Contains("GenerationProviderAttempts", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<CreateDocumentGenerationResponse> CreateDocumentJob(HttpClient client, Guid workspaceId, Guid? projectId = null)
    {
        using var response = await SubmitDocumentJob(client, workspaceId, projectId);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>())!;
    }

    private Task<HttpResponseMessage> SubmitDocumentJob(HttpClient client, Guid workspaceId, Guid? projectId = null) =>
        SendWithCsrf(client, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId,
            projectId,
            title = "Cancellation gate brief",
            description = "Create a concise professional brief that reaches the publication boundary.",
            documentType = "report",
            length = "short",
            tone = "professional",
            language = "en",
            outputFormat = "both",
            attachmentIds = Array.Empty<Guid>(),
        });

    private static async Task AssertCommittedSuccessfulPublicationAsync(TaslimDbContext db, Guid jobId)
    {
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        Assert.Equal(GenerationJobStatus.Succeeded, job.Status);
        Assert.Contains("assetId", job.ResultJson ?? string.Empty);
        Assert.True(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == jobId));
        Assert.True(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == jobId));

        var usage = Assert.Single(await db.UsageTransactions.AsNoTracking()
            .Where(item => item.RequestId == $"generation:{jobId:N}").ToListAsync());
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
    }

    private static async Task WaitForCancellationVisible(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
            if (job is { CancellationRequested: true }) return;
            Assert.False(job?.Status is "Succeeded" or "Failed" or "Cancelled", $"The job reached {job?.Status} before the cancellation was observable.");
            await Task.Delay(25);
        }
        throw new TimeoutException($"Cancellation for document job {jobId} never became observable.");
    }

    private static async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
            if (job?.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Document job {jobId} did not reach a terminal state.");
    }

    private static async Task<AuthResponse> Register(HttpClient client)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new { displayName = "Export Cancel Tester", email = $"document-export-cancel-{Guid.NewGuid():N}@example.com", password = "StrongPassword!123", preferredLanguage = "en" });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        // Integration reconciliation (vehicle-only, 2026-11-22): main now fails closed without a
        // unique Idempotency-Key on document-generation creation (cost-safety guardrail merged
        // after this lane was cut; the shipped browser client always sends one). Mirror the
        // main-suite convention so the lane's cancellation assertions exercise the live contract.
        if (method == HttpMethod.Post && path == "/api/document-generation/jobs")
            request.Headers.TryAddWithoutValidation(DocumentTestRequests.IdempotencyHeader, DocumentTestRequests.NewKey());
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}
