using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Controllers;
using Taslim.Api.Documents;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// One-shot deterministic provider response used to exercise the original Document invocation.
/// The provider intentionally ignores cancellation while waiting so the worker can observe a
/// durable cancellation and then receive the provider's genuine result, matching a late return.
/// </summary>
public sealed class DocumentProviderReceiptGate
{
    private readonly TaskCompletionSource providerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource releaseProvider = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int providerCallCount;

    public DocumentProviderReceiptGate(AiUsageMetadata usage) => Usage = usage;

    public AiUsageMetadata Usage { get; }
    public Task ProviderStarted => providerStarted.Task;
    public int ProviderCallCount => Volatile.Read(ref providerCallCount);

    public void SignalProviderStarted()
    {
        Interlocked.Increment(ref providerCallCount);
        providerStarted.TrySetResult();
    }

    public void Release() => releaseProvider.TrySetResult();

    public Task WaitForReleaseAsync() => releaseProvider.Task;
}

public sealed class DocumentProviderReceiptGateHolder
{
    public DocumentProviderReceiptGate? Current { get; set; }
}

internal sealed class ReceiptControlledDocumentProvider(DocumentProviderReceiptGateHolder holder) : IDocumentGenerationProvider
{
    public async Task<DocumentProviderResult> GenerateAsync(
        DocumentGenerationPrompt prompt,
        DocumentGenerationOptions options,
        CancellationToken cancellationToken)
    {
        var gate = holder.Current ?? throw new InvalidOperationException("A test receipt gate must be installed before dispatch.");
        gate.SignalProviderStarted();
        await gate.WaitForReleaseAsync();
        return new DocumentProviderResult(CreateDraft(), gate.Usage);
    }

    private static DocumentDraft CreateDraft() => new()
    {
        Title = "Provider receipt reconciliation brief",
        Summary = "A synthetic Document response used to qualify late actual-cost capture.",
        Sections =
        [
            new DocumentSection
            {
                Heading = "Verified response",
                Blocks = [new DocumentBlock { Type = DocumentBlockTypes.BulletList, Items = ["The provider response is deterministic.", "The test makes no paid provider call."] }],
            },
        ],
    };
}

public sealed class DocumentProviderReceiptApiFactory : GenerationJobsApiFactory
{
    private readonly DocumentProviderReceiptGateHolder holder = new();

    public DocumentProviderReceiptGate InstallReceipt(AiUsageMetadata usage)
    {
        var gate = new DocumentProviderReceiptGate(usage);
        holder.Current = gate;
        return gate;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("DocumentGeneration:Enabled", "true");
        builder.UseSetting("DocumentGeneration:RequestedTier", "Fast");
        builder.ConfigureServices(services =>
        {
            services.AddSingleton(holder);
            services.RemoveAll<IDocumentGenerationProvider>();
            services.AddSingleton<IDocumentGenerationProvider, ReceiptControlledDocumentProvider>();
        });
    }
}

public sealed class DocumentProviderReceiptReconciliationTests : IClassFixture<DocumentProviderReceiptApiFactory>
{
    private readonly DocumentProviderReceiptApiFactory factory;

    public DocumentProviderReceiptReconciliationTests(DocumentProviderReceiptApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Theory(Timeout = 90_000)]
    [InlineData("positive-usd-actual")]
    [InlineData("zero-usd-actual")]
    [InlineData("estimated-usd-only")]
    [InlineData("actual-non-usd")]
    [InlineData("negative-usd-actual")]
    [InlineData("missing-cost")]
    public async Task Unverified_adapter_usage_never_settles_cancelled_spend_or_reopens_the_attempt(string receiptCase)
    {
        var (usage, expectedKnown, expectedUsd) = CreateUsage(receiptCase);
        var gate = factory.InstallReceipt(usage);
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        using var rivalScope = factory.Services.CreateScope();
        var rivalDb = rivalScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var staleAttempt = await rivalDb.GenerationProviderAttempts.SingleAsync(item => item.GenerationJobId == created.Job.Id);
        Assert.Equal(GenerationProviderAttemptStatus.Started, staleAttempt.Status);
        var initialProvider = staleAttempt.Provider;
        var initialModel = staleAttempt.Model;
        var initialEstimate = staleAttempt.EstimatedProviderCostUsd;
        var initialCurrency = staleAttempt.Currency;

        var cancellation = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancellation.StatusCode);
        await WaitForCancellationVisible(client, created.Job.Id);
        gate.Release();

        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentCancelled, terminal.ErrorCode);
        Assert.DoesNotContain("assetId", terminal.ResultJson ?? string.Empty);
        Assert.Equal(1, gate.ProviderCallCount);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id);
            Assert.Equal(auth.User.Id, job.CreatedByUserId);
            Assert.Equal(auth.PersonalWorkspace.Id, job.WorkspaceId);
            Assert.Equal(GenerationJobTypes.DocumentGenerate, job.JobType);

            var attempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync();
            var attempt = Assert.Single(attempts);
            Assert.Equal(1, attempt.AttemptNumber);
            Assert.Equal(created.Job.Id, attempt.GenerationJobId);
            Assert.Equal(job.ConcurrencyToken, attempt.JobConcurrencyToken);
            Assert.Equal(GenerationJobTypes.DocumentGenerate, attempt.Capability);
            Assert.Equal(initialProvider, attempt.Provider);
            Assert.Equal(initialModel, attempt.Model);
            Assert.Equal(initialEstimate, attempt.EstimatedProviderCostUsd);
            Assert.Equal(initialCurrency, attempt.Currency);
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
            Assert.Equal("SpendPending", attempt.ResultClassification);
            Assert.Equal(GenerationJobErrorCodes.Cancelled, attempt.FailureCode);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.Null(attempt.ActualProviderCostUsd);
            Assert.False(attempt.ProviderSpendReceiptVerified);
            Assert.NotNull(attempt.CompletedAt);

            Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
            Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Job.Id));
            Assert.Equal(1, await db.GenerationJobs.AsNoTracking().CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.JobType == GenerationJobTypes.DocumentGenerate));

            var usageReceipt = Assert.Single(await db.UsageTransactions.AsNoTracking()
                .Where(item => item.RequestId == $"generation:{created.Job.Id:N}").ToListAsync());
            Assert.Equal(UsageTransactionStatus.Pending, usageReceipt.Status);
            Assert.Equal(0m, usageReceipt.ChargedAmount);
            Assert.False(usageReceipt.IsBillable);
            Assert.False(usageReceipt.ProviderCostKnown);
            Assert.Equal(0m, usageReceipt.ProviderCostUsd);
        }

        // This independent stale copy observed Started before cancellation. Its attempted
        // success must adopt the durable cancelled winner, not replace status or attribution.
        var rivalBudget = rivalScope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
        await rivalBudget
            .CompleteAttemptAsync(staleAttempt, 0.0099m, true, GenerationProviderAttemptStatus.Succeeded, null, CancellationToken.None);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, staleAttempt.Status);
        Assert.False(staleAttempt.ActualProviderCostKnown);
        Assert.Null(staleAttempt.ActualProviderCostUsd);
        await rivalBudget
            .CompleteAttemptAsync(staleAttempt, expectedUsd, expectedKnown, GenerationProviderAttemptStatus.Cancelled,
                GenerationJobErrorCodes.Cancelled, CancellationToken.None);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
            Assert.Equal("SpendPending", attempt.ResultClassification);
            Assert.Equal(GenerationJobErrorCodes.Cancelled, attempt.FailureCode);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.Null(attempt.ActualProviderCostUsd);
            Assert.False(attempt.ProviderSpendReceiptVerified);
            Assert.Equal(GenerationJobStatus.Cancelled, (await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id)).Status);
            Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
            Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Job.Id));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task Normal_document_success_control_still_publishes_and_keeps_customer_debit_zero()
    {
        const decimal actualUsd = 0.0012m;
        var usage = CreateProviderUsage(estimatedUsd: 0.02m, actualUsd: actualUsd, currency: UsageCurrencies.Usd, costBasis: UsageCostBasis.Actual);
        var gate = factory.InstallReceipt(usage);
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var created = await CreateDocumentJob(client, auth.PersonalWorkspace.Id);

        await gate.ProviderStarted.WaitAsync(TimeSpan.FromSeconds(20));
        gate.Release();
        var terminal = await WaitForTerminal(client, created.Job.Id);

        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), terminal.Status);
        Assert.Equal(1, gate.ProviderCallCount);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == created.Job.Id).ToListAsync());
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.Null(attempt.ActualProviderCostUsd);
        Assert.False(attempt.ActualProviderCostKnown);
        Assert.False(attempt.ProviderSpendReceiptVerified);
        Assert.Equal(UsageCurrencies.Usd, attempt.Currency);
        Assert.True(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));

        var usageReceipt = Assert.Single(await db.UsageTransactions.AsNoTracking()
            .Where(item => item.RequestId == $"generation:{created.Job.Id:N}").ToListAsync());
        Assert.Equal(UsageTransactionStatus.Pending, usageReceipt.Status);
        Assert.Equal(0m, usageReceipt.ChargedAmount);
        Assert.False(usageReceipt.IsBillable);
        Assert.False(usageReceipt.ProviderCostKnown);
        Assert.Equal(0m, usageReceipt.ProviderCostUsd);
    }

    private static (AiUsageMetadata Usage, bool ExpectedKnown, decimal? ExpectedUsd) CreateUsage(string receiptCase) => receiptCase switch
    {
        "positive-usd-actual" => (CreateProviderUsage(0.02m, 0.0012m, UsageCurrencies.Usd, UsageCostBasis.Actual), true, 0.0012m),
        "zero-usd-actual" => (CreateProviderUsage(0.02m, 0m, UsageCurrencies.Usd, UsageCostBasis.Actual), true, 0m),
        "estimated-usd-only" => (CreateProviderUsage(0.02m, null, UsageCurrencies.Usd, UsageCostBasis.Estimated), false, null),
        "actual-non-usd" => (CreateProviderUsage(0.02m, 0.75m, "EUR", UsageCostBasis.Actual), false, null),
        "negative-usd-actual" => (CreateProviderUsage(0.02m, -0.0012m, UsageCurrencies.Usd, UsageCostBasis.Actual), false, null),
        "missing-cost" => (CreateProviderUsage(null, null, null, UsageCostBasis.Unknown), false, null),
        _ => throw new ArgumentOutOfRangeException(nameof(receiptCase), receiptCase, "Unrecognized receipt control."),
    };

    private static AiUsageMetadata CreateProviderUsage(decimal? estimatedUsd, decimal? actualUsd, string? currency, string costBasis) => new(
        ProviderKey: "document-receipt-fixture",
        ModelKey: "document-model-fixture",
        InputTokens: 80,
        CachedInputTokens: null,
        OutputTokens: 120,
        EstimatedCost: estimatedUsd,
        ActualCost: actualUsd,
        LatencyMs: 8,
        FinishReason: "completed",
        IsTestResponse: true,
        PricingVersion: "document-receipt-fixture-v1",
        Currency: currency,
        CostBasis: costBasis);

    private static async Task<CreateDocumentGenerationResponse> CreateDocumentJob(HttpClient client, Guid workspaceId)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId,
            title = "Provider receipt reconciliation brief",
            description = "Create a concise professional brief for a deterministic provider-receipt test.",
            documentType = "report",
            length = "short",
            tone = "professional",
            language = "en",
            outputFormat = "both",
            attachmentIds = Array.Empty<Guid>(),
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>())!;
    }

    private static async Task<AuthResponse> Register(HttpClient client)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Document Receipt Tester",
            email = $"document-receipt-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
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
        throw new TimeoutException($"Cancellation for Document job {jobId} never became observable.");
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

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (method == HttpMethod.Post && path == "/api/document-generation/jobs")
            request.Headers.TryAddWithoutValidation(DocumentTestRequests.IdempotencyHeader, DocumentTestRequests.NewKey());
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}
