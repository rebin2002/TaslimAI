using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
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
    private DbTransaction? targetTransaction;
    private DbConnection? targetConnection;
    private int mode;
    private int claimed;
    private int observedCommands;
    private int transactionCallbacks;

    public Task FaultReached => reached.Task;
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

public sealed class DocumentPublicationCommitAckApiFactory : DocumentExportCancellationAttemptApiFactory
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

internal sealed class PublicationAckResearchSearchProvider : IResearchSearchProvider
{
    public async Task<ResearchSearchResult> SearchAsync(
        ResearchSearchRequest request,
        ResearchGenerationOptions options,
        CancellationToken cancellationToken = default)
    {
        var result = await new SyntheticResearchSearchProvider().SearchAsync(request, options, cancellationToken);
        var usage = result.Usage with
        {
            IsTestResponse = false,
            Currency = UsageCurrencies.Usd,
            CostBasis = UsageCostBasis.Actual,
            ProviderReport = (0m, UsageCurrencies.Usd),
            SafeMetadataJson = """{"researchStage":"search","providerCostScope":"stage"}""",
        };
        return result with { Usage = usage };
    }
}

internal sealed class PublicationAckResearchReportProvider(ResearchExportCancellationGateHolder holder) : IResearchReportProvider
{
    private readonly GatedResearchReportProvider gated = new(holder);

    public async Task<ResearchReportProviderResult> GenerateAsync(
        ResearchReportPrompt prompt,
        ResearchGenerationOptions options,
        CancellationToken cancellationToken = default)
    {
        var result = await gated.GenerateAsync(prompt, options, cancellationToken);
        return result with
        {
            Usage = result.Usage with
            {
                SafeMetadataJson = """{"researchStage":"report","providerCostScope":"stage"}""",
            },
        };
    }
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
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IResearchSearchProvider>();
            services.AddSingleton<IResearchSearchProvider, PublicationAckResearchSearchProvider>();
            services.RemoveAll<IResearchReportProvider>();
            services.AddSingleton<IResearchReportProvider, PublicationAckResearchReportProvider>();
        });
        builder.ConfigureServices(services => DocumentPublicationCommitAckApiFactory.AddCommitFaultInterceptors(
            services, CommitFault, $"Data Source={databasePath};Cache=Shared;Default Timeout=30"));
    }
}

public sealed class GenerationPublicationCommitAcknowledgementTests
{
    [Fact(Timeout = 90_000)]
    public async Task Document_lost_publication_commit_ack_reconciles_job_usage_output_attempt_and_late_receipt()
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

        const decimal durableReceipt = 0.0047m;
        using (var verification = factory.CreateVerificationContext())
        {
            await AssertDurableSuccessAsync(verification, jobId);
            var attempt = Assert.Single(await verification.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == jobId).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.Started, attempt.Status);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.Null(attempt.ActualProviderCostUsd);

            var affected = await verification.GenerationProviderAttempts
                .Where(item => item.Id == attempt.Id && item.Status == GenerationProviderAttemptStatus.Started)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.ActualProviderCostUsd, (decimal?)durableReceipt)
                    .SetProperty(item => item.ActualProviderCostKnown, true));
            Assert.Equal(1, affected);
        }

        factory.CommitFault.ReleaseAfterCommit();
        var terminal = await WaitForTerminalAsync(client, jobId);
        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), terminal.Status);
        var finalized = await WaitForAttemptTerminalAsync(factory, jobId);
        Assert.Equal(GenerationProviderAttemptStatus.Succeeded, finalized.Status);
        Assert.Equal(1, finalized.AttemptNumber);
        Assert.Equal("Succeeded", finalized.ResultClassification);
        Assert.Null(finalized.FailureCode);
        Assert.True(finalized.ActualProviderCostKnown);
        Assert.Equal(durableReceipt, finalized.ActualProviderCostUsd);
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
            Assert.Equal(GenerationProviderAttemptStatus.Started, attempt.Status);
        }

        factory.CommitFault.ReleaseAfterCommit();
        var terminal = await WaitForTerminalAsync(client, jobId);
        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), terminal.Status);
        var finalized = await WaitForAttemptTerminalAsync(factory, jobId);
        Assert.Equal(1, finalized.AttemptNumber);
        Assert.Equal(GenerationProviderAttemptStatus.Succeeded, finalized.Status);
        Assert.True(finalized.ActualProviderCostKnown);
        Assert.Equal(0.0011m, finalized.ActualProviderCostUsd);

        using var finalVerification = factory.CreateVerificationContext();
        await AssertDurableSuccessAsync(finalVerification, jobId);
        var files = await GetPublishedFilesAsync(finalVerification, jobId);
        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.NotEqual(StoredFileStatus.Deleted, file.Status));
        Assert.Equal(1, await finalVerification.GenerationProviderAttempts.AsNoTracking()
            .CountAsync(item => item.GenerationJobId == jobId));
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
        Assert.Equal(UsageTransactionStatus.Failed, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);

        var attempt = await WaitForAttemptTerminalAsync(factory, jobId);
        Assert.Equal(GenerationProviderAttemptStatus.Failed, attempt.Status);
        Assert.Equal(1, attempt.AttemptNumber);
        Assert.NotNull(attempt.FailureCode);
        Assert.NotNull(attempt.CompletedAt);
        Assert.Contains(await verification.StoredFiles.AsNoTracking()
            .Where(item => item.WorkspaceId == auth.PersonalWorkspace.Id)
            .Select(item => item.Status).ToListAsync(), status => status == StoredFileStatus.Deleted);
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
        Assert.Equal(UsageTransactionStatus.Completed, usage.Status);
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
