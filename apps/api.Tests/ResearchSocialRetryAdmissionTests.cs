using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public class ResearchSocialRetryAdmissionFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ResearchGeneration:Enabled", "true");
        builder.UseSetting("SocialGeneration:Enabled", "true");
    }
}

public sealed class ResearchSocialRetryConfirmationFactory : ResearchSocialRetryAdmissionFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ResearchGeneration:EstimatedOutputUsdPer1KTokens", "0.01");
        builder.UseSetting("GenerationBudget:Enabled", "true");
        builder.UseSetting("GenerationBudget:RejectUnknownEstimates", "false");
        builder.UseSetting("GenerationBudget:RequireConfirmationForUnknownEstimates", "false");
        builder.UseSetting("GenerationBudget:ExpensiveGenerationWarningThresholdUsd", "0.01");
        builder.UseSetting("GenerationBudget:RequireConfirmationForExpensiveGeneration", "true");
    }
}

public sealed class ResearchSocialRetryCapFactory : ResearchSocialRetryAdmissionFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ResearchGeneration:EstimatedOutputUsdPer1KTokens", "0.01");
        builder.UseSetting("UsageControls:GuardrailsEnabled", "true");
        builder.UseSetting("UsageControls:DailyWorkspaceProviderCostCeilingUsd", "0.50");
    }
}

public sealed class ResearchSocialRetryAdmissionTests(ResearchSocialRetryAdmissionFactory factory)
    : IClassFixture<ResearchSocialRetryAdmissionFactory>
{
    [Fact]
    public async Task Free_pre_dispatch_retry_is_available_and_duplicate_confirmation_returns_the_same_child()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.SocialGenerate);
        await MarkFailedAsync(sourceId);

        var quoteResponse = await client.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.False(quote.ConfirmationRequired);
        Assert.Equal(0m, quote.PriorVerifiedProviderSpendUsd);

        using var first = await PostRetryAsync(client, $"/api/social-generation/jobs/{sourceId}/retry", quote.ConfirmationToken, confirmed: false, "retry-click-1");
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var firstJob = await first.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(firstJob);

        // Simulates a repeated click/network replay, including a new request key.
        // The server binds the retry's durable idempotency key to the source job.
        using var second = await PostRetryAsync(client, $"/api/social-generation/jobs/{sourceId}/retry", quote.ConfirmationToken, confirmed: false, "retry-click-2");
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        var secondJob = await second.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.Equal(firstJob.Id, secondJob?.Id);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await db.GenerationJobs.CountAsync(job => job.RetryOfJobId == sourceId));
    }

    [Fact]
    public async Task Confirmation_is_stale_when_the_source_job_changes_after_the_quote()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.ResearchGenerate);
        await MarkFailedAsync(sourceId);

        var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
            source.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync();
        }

        using var response = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry", quote.ConfirmationToken, confirmed: false, "stale-retry-1");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal("RESEARCH_SOCIAL_RETRY_CONFIRMATION_STALE", error?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Fact]
    public async Task Retry_quote_is_not_available_to_a_nonmember_of_the_source_workspace()
    {
        using var owner = factory.CreateClient();
        var auth = await RegisterAsync(owner);
        var sourceId = await CreateGenericJobAsync(owner, auth.PersonalWorkspace.Id, GenerationJobTypes.SocialGenerate);
        await MarkFailedAsync(sourceId);

        using var outsider = factory.CreateClient();
        await RegisterAsync(outsider);
        using var response = await outsider.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Adapter_only_actual_cost_is_not_authenticated_proof_and_cannot_authorize_a_second_dispatch()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.SocialGenerate);
        GenerationProviderAttempt attempt;
        GenerationJob source;
        const decimal adapterReportedUsd = 0.23m;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
            source.Status = GenerationJobStatus.Failed;
            source.ErrorCode = GenerationJobErrorCodes.Poisoned;
            source.FailedAt = DateTime.UtcNow;
            source.ClaimExpiresAt = null;
            var key = $"generation:{source.Id:N}:attempt:1";
            attempt = new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(),
                GenerationJobId = source.Id,
                JobConcurrencyToken = source.ConcurrencyToken,
                IdempotencyKey = key,
                FinalizationKey = key,
                Capability = source.JobType,
                AttemptNumber = 1,
                Provider = "synthetic-adapter",
                ProviderExecutionId = "adapter-reported-only",
                Status = GenerationProviderAttemptStatus.Failed,
                ResultClassification = "Failed",
                Currency = UsageCurrencies.Usd,
                StartedAt = DateTime.UtcNow.AddMinutes(-2),
                CompletedAt = DateTime.UtcNow.AddMinutes(-1),
            };
            db.GenerationProviderAttempts.Add(attempt);
            var reservation = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == source.Id);
            reservation.Status = UsageTransactionStatus.Failed;
            reservation.ProviderCostKnown = false;
            reservation.ProviderCostUsd = 0m;
            reservation.IsBillable = false;
            reservation.ChargedAmount = 0m;
            reservation.ReversedAmount = 0m;
            reservation.BillableAt = null;
            await db.SaveChangesAsync();

            // This is precisely the adapter AiUsageMetadata input consumed by
            // ResearchSocialProviderReceipt.RecordAsync, not a provider-authenticated
            // final receipt. The persisted amount must not release the hold.
            var metadata = new AiUsageMetadata(
                ProviderKey: "synthetic-adapter",
                ModelKey: "synthetic-model",
                InputTokens: 100,
                CachedInputTokens: null,
                OutputTokens: 20,
                EstimatedCost: 0.05m,
                ActualCost: adapterReportedUsd,
                LatencyMs: 5,
                FinishReason: "stop",
                IsTestResponse: false,
                Currency: UsageCurrencies.Usd,
                CostBasis: UsageCostBasis.Actual);
            Assert.True(await ResearchSocialProviderReceipt.RecordAsync(db, source, attempt, metadata, CancellationToken.None));
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var storedAttempt = await db.GenerationProviderAttempts.SingleAsync(row => row.GenerationJobId == sourceId);
            var storedUsage = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
            Assert.True(storedAttempt.ActualProviderCostKnown);
            Assert.Equal(adapterReportedUsd, storedAttempt.ActualProviderCostUsd);
            Assert.True(storedUsage.ProviderCostKnown);
            Assert.Equal(adapterReportedUsd, storedUsage.ProviderCostUsd);
            Assert.Equal(UsageCostBasis.Actual, storedUsage.CostBasis);
        }

        using var quoteResponse = await client.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.Conflict, quoteResponse.StatusCode);
        var error = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        Assert.Contains("not an authenticated final-spend receipt", error?.Error.Message, StringComparison.OrdinalIgnoreCase);
        using var genericRetry = await PostAsync(client, $"/api/generation/jobs/{sourceId}/retry", "generic-retry");
        Assert.Equal(HttpStatusCode.BadRequest, genericRetry.StatusCode);
        var genericError = await genericRetry.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, genericError?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Fact]
    public async Task Positive_usage_without_a_persisted_provider_attempt_remains_held()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.SocialGenerate);
        await MarkFailedAsync(sourceId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.False(await db.GenerationProviderAttempts.AnyAsync(attempt => attempt.GenerationJobId == sourceId));
            var usage = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
            usage.Status = UsageTransactionStatus.Completed;
            usage.ProviderCostKnown = true;
            usage.ProviderCostUsd = 0.23m;
            usage.CostBasis = UsageCostBasis.Actual;
            usage.IsBillable = false;
            usage.ChargedAmount = 0m;
            usage.ReversedAmount = 0m;
            usage.BillableAt = null;
            await db.SaveChangesAsync();
        }

        using var quoteResponse = await client.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.Conflict, quoteResponse.StatusCode);
        var error = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Fact]
    public async Task Pending_usage_without_a_persisted_provider_attempt_remains_held()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.ResearchGenerate);
        await MarkFailedAsync(sourceId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.False(await db.GenerationProviderAttempts.AnyAsync(attempt => attempt.GenerationJobId == sourceId));
            var usage = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
            usage.Status = UsageTransactionStatus.Pending;
            usage.EstimatedProviderCostUsd = 0.06m;
            usage.ProviderCostKnown = false;
            usage.ProviderCostUsd = 0m;
            await db.SaveChangesAsync();
        }

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.Conflict, quoteResponse.StatusCode);
        var error = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    private async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        using var response = await PostAsync(client, "/api/auth/register", "register", new
        {
            displayName = "Retry Admission Tester",
            email = $"retry-admission-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<Guid> CreateGenericJobAsync(HttpClient client, Guid workspaceId, string jobType)
    {
        using var response = await PostAsync(client, "/api/generation/jobs", $"source-{Guid.NewGuid():N}", new
        {
            workspaceId,
            jobType,
            inputJson = "{}",
            title = "Synthetic retry source",
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var job = await response.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(job);
        return job.Id;
    }

    private async Task MarkFailedAsync(Guid sourceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
        source.Status = GenerationJobStatus.Failed;
        source.ErrorCode = GenerationJobErrorCodes.Poisoned;
        source.FailedAt = DateTime.UtcNow;
        source.ClaimExpiresAt = null;
        var usage = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
        usage.Status = UsageTransactionStatus.Failed;
        usage.ProviderCostKnown = true;
        usage.ProviderCostUsd = 0m;
        usage.CostBasis = UsageCostBasis.Actual;
        usage.Currency = UsageCurrencies.Usd;
        await db.SaveChangesAsync();
    }

    private static async Task<HttpResponseMessage> PostRetryAsync(HttpClient client, string path, string token, bool confirmed, string idempotencyKey) =>
        await PostAsync(client, path, idempotencyKey, new { confirmationToken = token, confirmed });

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string idempotencyKey, object? payload = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}

public sealed class ResearchSocialRetryExplicitConfirmationTests(ResearchSocialRetryConfirmationFactory factory)
    : IClassFixture<ResearchSocialRetryConfirmationFactory>
{
    [Fact]
    public async Task Expensive_retry_requires_an_explicit_confirmation_before_creating_a_child()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        using var create = await PostAsync(client, "/api/generation/jobs", "research-source", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.ResearchGenerate,
            inputJson = "{}",
            title = "Synthetic retry source",
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(created);
        var sourceId = created.Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
            source.Status = GenerationJobStatus.Failed;
            source.ErrorCode = GenerationJobErrorCodes.Poisoned;
            source.FailedAt = DateTime.UtcNow;
            var reservation = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
            reservation.Status = UsageTransactionStatus.Failed;
            reservation.ProviderCostKnown = true;
            reservation.ProviderCostUsd = 0m;
            reservation.CostBasis = UsageCostBasis.Actual;
            reservation.Currency = UsageCurrencies.Usd;
            await db.SaveChangesAsync();
        }

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.True(quote.ConfirmationRequired);
        Assert.Equal(0.06m, quote.EstimatedNextAttemptProviderCostUsd);

        using var unconfirmed = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry", quote.ConfirmationToken, confirmed: false, "retry-not-confirmed");
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        var error = await unconfirmed.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal("RESEARCH_SOCIAL_RETRY_CONFIRMATION_REQUIRED", error?.Error.Code);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.False(await db.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
        }

        using var confirmed = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry", quote.ConfirmationToken, confirmed: true, "retry-confirmed");
        Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);
        using var resultScope = factory.Services.CreateScope();
        var resultDb = resultScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await resultDb.GenerationJobs.CountAsync(job => job.RetryOfJobId == sourceId));
        var retry = await resultDb.GenerationJobs.SingleAsync(job => job.RetryOfJobId == sourceId);
        Assert.Equal(0.06m, retry.EstimatedProviderCostUsd);
        var retryUsage = await resultDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == retry.Id);
        Assert.Equal(0.06m, retryUsage.EstimatedProviderCostUsd);
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        using var response = await PostAsync(client, "/api/auth/register", "register", new
        {
            displayName = "Retry Confirmation Tester",
            email = $"retry-confirm-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HttpResponseMessage> PostRetryAsync(HttpClient client, string path, string token, bool confirmed, string idempotencyKey) =>
        await PostAsync(client, path, idempotencyKey, new { confirmationToken = token, confirmed });

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string idempotencyKey, object? payload = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}

public sealed class ResearchSocialRetryCurrentCapTests(ResearchSocialRetryCapFactory factory)
    : IClassFixture<ResearchSocialRetryCapFactory>
{
    [Fact]
    public async Task Current_shared_cap_is_rechecked_at_confirmation_and_rejects_without_a_child()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        using var create = await PostAsync(client, "/api/generation/jobs", "research-source", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.ResearchGenerate,
            inputJson = "{}",
            title = "A current cost-cap test",
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(created);
        var sourceId = created.Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
            source.Status = GenerationJobStatus.Failed;
            source.ErrorCode = GenerationJobErrorCodes.Poisoned;
            source.FailedAt = DateTime.UtcNow;
            var reservation = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
            reservation.Status = UsageTransactionStatus.Failed;
            reservation.ProviderCostKnown = true;
            reservation.ProviderCostUsd = 0m;
            reservation.CostBasis = UsageCostBasis.Actual;
            reservation.Currency = UsageCurrencies.Usd;
            await db.SaveChangesAsync();
        }

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.False(quote.ConfirmationRequired);
        Assert.Equal(0.06m, quote.EstimatedNextAttemptProviderCostUsd);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.UsageTransactions.Add(new UsageTransaction
            {
                Id = Guid.NewGuid(),
                WorkspaceId = auth.PersonalWorkspace.Id,
                UserId = auth.User.Id,
                RequestId = $"synthetic-existing-spend-{Guid.NewGuid():N}",
                Feature = UsageFeature.Generation,
                Provider = "synthetic",
                Model = "synthetic",
                Status = UsageTransactionStatus.Completed,
                ProviderCostUsd = 0.45m,
                ProviderCostKnown = true,
                Currency = UsageCurrencies.Usd,
                CostBasis = UsageCostBasis.Actual,
                CreatedAt = DateTime.UtcNow,
                IsBillable = false,
            });
            await db.SaveChangesAsync();
        }

        using var confirmed = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry", quote.ConfirmationToken, confirmed: true, "cap-confirmed");
        Assert.Equal(HttpStatusCode.TooManyRequests, confirmed.StatusCode);
        var capError = await confirmed.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal("DAILY_COST_CEILING_EXCEEDED", capError?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
        Assert.Equal(2, await verifyDb.UsageTransactions.CountAsync(row => row.WorkspaceId == auth.PersonalWorkspace.Id));
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        using var response = await PostAsync(client, "/api/auth/register", "register", new
        {
            displayName = "Retry Cap Tester",
            email = $"retry-cap-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string idempotencyKey, object? payload = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostRetryAsync(HttpClient client, string path, string token, bool confirmed, string idempotencyKey) =>
        await PostAsync(client, path, idempotencyKey, new { confirmationToken = token, confirmed });
}
