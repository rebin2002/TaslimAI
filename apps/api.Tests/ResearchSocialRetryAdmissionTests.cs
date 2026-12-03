using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Controllers;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public class ResearchSocialRetryAdmissionFactory : GenerationJobsApiFactory
{
    internal SyntheticTerminalReceiptVerifier TerminalReceiptVerifier { get; } = new();

    protected override bool WorkerEnabled => false;

    internal static string ValidResearchInputJson(Guid workspaceId) => ResearchGenerationContractMapper.SerializeInput(
        ResearchGenerationContractMapper.ToInput(new ResearchGenerationRequest
        {
            WorkspaceId = workspaceId,
            Question = "Synthetic retry quote question",
            UseWebSources = true,
        }));

    internal static GenerationCostEstimate RouteAwareResearchQuote(IServiceProvider services, bool useWebSources)
    {
        var options = services.GetRequiredService<IOptions<ResearchGenerationOptions>>().Value;
        return ResearchGenerationCostEstimator.Quote(
            options,
            useWebSources,
            services.GetRequiredService<IAiModelRouter>(),
            services.GetRequiredService<AiModelCatalog>(),
            services.GetRequiredService<IOptions<AiOptions>>().Value.OpenAI.BaseUrl);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ResearchGeneration:Enabled", "true");
        builder.UseSetting("SocialGeneration:Enabled", "true");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProviderSpendReceiptVerifier>();
            services.AddSingleton<IProviderSpendReceiptVerifier>(TerminalReceiptVerifier);
        });
    }
}

public enum SyntheticTerminalReceiptMode
{
    Matching,
    Missing,
    WrongAttemptToken,
}

internal sealed class SyntheticTerminalReceiptVerifier : IProviderSpendReceiptVerifier
{
    internal const string ProviderKey = "synthetic-terminal-recovery";

    private sealed record Plan(
        SyntheticTerminalReceiptMode Mode,
        decimal FinalCostUsd,
        ProviderSpendReceiptKind Kind);

    private readonly ConcurrentDictionary<Guid, Plan> plans = new();
    internal ConcurrentQueue<ProviderSpendReceiptVerificationRequest> Requests { get; } = new();

    internal void SetPlan(
        Guid attemptId,
        SyntheticTerminalReceiptMode mode,
        decimal finalCostUsd,
        ProviderSpendReceiptKind kind = ProviderSpendReceiptKind.FinalCost) =>
        plans[attemptId] = new Plan(mode, finalCostUsd, kind);

    public bool CanVerify(string providerKey) =>
        string.Equals(providerKey, ProviderKey, StringComparison.Ordinal);

    public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
        ProviderSpendReceiptVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        Requests.Enqueue(request);
        if (!plans.TryGetValue(request.ProviderAttemptId, out var plan)
            || plan.Mode == SyntheticTerminalReceiptMode.Missing)
            return Task.FromResult<VerifiedProviderSpendReceipt?>(null);

        var token = plan.Mode == SyntheticTerminalReceiptMode.WrongAttemptToken
            ? Guid.NewGuid()
            : request.JobConcurrencyToken;
        var digestInput = string.Join("|", "synthetic-terminal-readback", request.GenerationJobId.ToString("N"),
            request.ProviderAttemptId.ToString("N"), token.ToString("N"),
            plan.FinalCostUsd.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var receipt = new VerifiedProviderSpendReceipt(
            request.GenerationJobId,
            request.ProviderAttemptId,
            token,
            request.ProviderKey,
            request.ProviderAccountKey!,
            request.ProviderExecutionId,
            $"synthetic-terminal-receipt:{request.ProviderAttemptId:N}",
            UsageCurrencies.Usd,
            plan.Kind,
            plan.FinalCostUsd,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestInput))),
            ProviderSpendReceiptSource.AuthenticatedReadback);
        return Task.FromResult<VerifiedProviderSpendReceipt?>(receipt);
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
        builder.UseSetting("UsageControls:DailyWorkspaceProviderCostCeilingUsd", "1.25");
    }
}

public sealed class ResearchSocialRetryTightCapFactory : ResearchSocialRetryAdmissionFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ResearchGeneration:EstimatedOutputUsdPer1KTokens", "0.01");
        builder.UseSetting("UsageControls:GuardrailsEnabled", "true");
        builder.UseSetting("UsageControls:DailyWorkspaceProviderCostCeilingUsd", "0.5");
    }
}

public sealed class ResearchSocialRetryUnknownPricingFactory : ResearchSocialRetryAdmissionFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ResearchGeneration:SearchModel", "unpriced-research-search-model");
        builder.UseSetting("ResearchGeneration:EstimatedOutputUsdPer1KTokens", "0.01");
    }
}

public sealed class ResearchSocialRetryAdmissionTests(ResearchSocialRetryAdmissionFactory factory)
    : IClassFixture<ResearchSocialRetryAdmissionFactory>
{
    private async Task AddNotDispatchedAttemptAsync(Guid sourceId, string? evidence)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
        var key = $"generation:{source.Id:N}:attempt:1";
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = source.Id,
            JobConcurrencyToken = source.ConcurrencyToken,
            IdempotencyKey = key,
            FinalizationKey = key,
            Capability = source.JobType,
            AttemptNumber = 1,
            Provider = "synthetic-preallocated-provider",
            Model = "synthetic-model",
            ProviderAccountKey = $"synthetic-account:{source.WorkspaceId:N}",
            Status = GenerationProviderAttemptStatus.NotDispatched,
            ResultClassification = nameof(GenerationProviderAttemptStatus.NotDispatched),
            EstimatedProviderCostUsd = 0.06m,
            EstimatedProviderCostKnown = true,
            Currency = UsageCurrencies.Usd,
            StartedAt = DateTime.UtcNow.AddMinutes(-2),
            CompletedAt = DateTime.UtcNow.AddMinutes(-1),
        };
        switch (evidence)
        {
            case "actual-cost": attempt.ActualProviderCostUsd = 0.17m; break;
            case "known-flag": attempt.ActualProviderCostKnown = true; break;
            case "receipt-verified": attempt.ProviderSpendReceiptVerified = true; break;
            case "receipt-id": attempt.ProviderSpendReceiptId = "orphan-receipt-id"; break;
            case "receipt-digest": attempt.ProviderSpendReceiptDigest = new string('A', 64); break;
            case "receipt-kind": attempt.ProviderSpendReceiptKind = nameof(ProviderSpendReceiptKind.FinalCost); break;
            case "receipt-currency": attempt.ProviderSpendReceiptCurrency = UsageCurrencies.Usd; break;
            case "receipt-source": attempt.ProviderSpendReceiptSource = nameof(ProviderSpendReceiptSource.AuthenticatedProviderResponse); break;
            case "receipt-verified-at": attempt.ProviderSpendReceiptVerifiedAt = DateTime.UtcNow; break;
            case "provider-execution-id": attempt.ProviderExecutionId = "synthetic-submission-evidence"; break;
        }
        db.GenerationProviderAttempts.Add(attempt);
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("actual-cost")]
    [InlineData("known-flag")]
    [InlineData("receipt-verified")]
    [InlineData("receipt-id")]
    [InlineData("receipt-digest")]
    [InlineData("receipt-kind")]
    [InlineData("receipt-currency")]
    [InlineData("receipt-source")]
    [InlineData("receipt-verified-at")]
    [InlineData("provider-execution-id")]
    public async Task Malformed_not_dispatched_evidence_blocks_retry_quote(string evidence)
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.ResearchGenerate);
        await MarkFailedAsync(sourceId);
        await AddNotDispatchedAttemptAsync(sourceId, evidence);

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.Conflict, quoteResponse.StatusCode);
        var error = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Fact]
    public async Task Clean_not_dispatched_attempt_with_preallocated_internal_ids_remains_retryable()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.SocialGenerate);
        await MarkFailedAsync(sourceId);
        await AddNotDispatchedAttemptAsync(sourceId, evidence: null);

        using var quoteResponse = await client.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.Equal(0m, quote.PriorVerifiedProviderSpendUsd);
        Assert.False(quote.ConfirmationRequired);

        using var retry = await PostRetryAsync(client, $"/api/social-generation/jobs/{sourceId}/retry",
            quote.ConfirmationToken, confirmed: false, "clean-nondispatch-retry");
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await verifyDb.GenerationJobs.CountAsync(job => job.RetryOfJobId == sourceId));
    }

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
        decimal? reservedEstimate;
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
            reservedEstimate = reservation.EstimatedProviderCostUsd;
            reservation.Status = UsageTransactionStatus.Failed;
            reservation.ProviderCostKnown = false;
            reservation.ProviderCostUsd = 0m;
            reservation.IsBillable = false;
            reservation.ChargedAmount = 0m;
            reservation.ReversedAmount = 0m;
            reservation.BillableAt = null;
            await db.SaveChangesAsync();

            // Adapter-only AiUsageMetadata is explicitly rejected and must not
            // overwrite the attempt or release its reservation.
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
            Assert.False(await ResearchSocialProviderReceipt.RecordAsync(db, source, attempt, metadata, CancellationToken.None));
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var storedAttempt = await db.GenerationProviderAttempts.SingleAsync(row => row.GenerationJobId == sourceId);
            var storedUsage = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
            Assert.False(storedAttempt.ActualProviderCostKnown);
            Assert.Null(storedAttempt.ActualProviderCostUsd);
            Assert.False(storedUsage.ProviderCostKnown);
            Assert.Equal(0m, storedUsage.ProviderCostUsd);
            Assert.Equal(reservedEstimate, storedUsage.EstimatedProviderCostUsd);
        }

        using var quoteResponse = await client.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.Conflict, quoteResponse.StatusCode);
        var error = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        Assert.Contains("matching persisted verified receipt", error?.Error.Message, StringComparison.OrdinalIgnoreCase);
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

    [Fact]
    public async Task Verified_paid_retry_quotes_prior_cost_requires_confirmation_and_creates_only_one_child()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.ResearchGenerate);
        await AddVerifiedAttemptAsync(sourceId, 0.40m, attemptNumber: 1);

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.Equal(0.40m, quote.PriorVerifiedProviderSpendUsd);
        Assert.True(quote.ConfirmationRequired);
        var expectedQuote = ResearchSocialRetryAdmissionFactory.RouteAwareResearchQuote(factory.Services, useWebSources: true);
        Assert.True(expectedQuote.IsKnown);
        Assert.Equal(expectedQuote.AmountUsd, quote.EstimatedNextAttemptProviderCostUsd);

        using var unconfirmed = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry", quote.ConfirmationToken,
            confirmed: false, "verified-retry-unconfirmed");
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        var unconfirmedError = await unconfirmed.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal("RESEARCH_SOCIAL_RETRY_CONFIRMATION_REQUIRED", unconfirmedError?.Error.Code);

        using var confirmed = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry", quote.ConfirmationToken,
            confirmed: true, "verified-retry-confirmed");
        Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);
        var firstChild = await confirmed.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(firstChild);

        using var replay = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry", quote.ConfirmationToken,
            confirmed: true, "verified-retry-replay-different-key");
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        var replayedChild = await replay.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.Equal(firstChild.Id, replayedChild?.Id);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await verifyDb.GenerationJobs.CountAsync(job => job.RetryOfJobId == sourceId));
        var settled = await verifyDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
        Assert.Equal(UsageTransactionStatus.Failed, settled.Status);
        Assert.True(settled.ProviderCostKnown);
        Assert.Equal(0.40m, settled.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Actual, settled.CostBasis);
    }

    [Fact]
    public async Task Changed_verified_proof_after_quote_makes_confirmation_stale()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.ResearchGenerate);
        await AddVerifiedAttemptAsync(sourceId, 0.40m, attemptNumber: 1);
        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.GenerationProviderAttempts.Where(attempt => attempt.GenerationJobId == sourceId)
                .ExecuteUpdateAsync(update => update.SetProperty(attempt => attempt.ActualProviderCostUsd, 0.41m));
            await db.UsageTransactions.Where(row => row.GenerationJobId == sourceId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ProviderCostUsd, 0.41m));
        }

        using var response = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry", quote.ConfirmationToken,
            confirmed: true, "changed-proof-confirmation");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal("RESEARCH_SOCIAL_RETRY_CONFIRMATION_STALE", error?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Fact]
    public async Task Same_receipt_id_in_same_provider_account_scope_remains_hold_only()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.SocialGenerate);
        var receiptId = $"same-scope-receipt:{Guid.NewGuid():N}";
        await AddVerifiedAttemptAsync(sourceId, 0.20m, attemptNumber: 1, provider: "synthetic-provider-a",
            account: "synthetic-account-a", receiptId: receiptId);
        await AddVerifiedAttemptAsync(sourceId, 0.20m, attemptNumber: 2, provider: "synthetic-provider-a",
            account: "synthetic-account-a", receiptId: receiptId, expectedFinalizationSucceeded: false);

        using var quoteResponse = await client.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.Conflict, quoteResponse.StatusCode);
        var error = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Theory]
    [InlineData("synthetic-provider-a", "synthetic-account-a", "synthetic-provider-b", "synthetic-account-b")]
    [InlineData("synthetic-provider-a", "synthetic-account-a", "synthetic-provider-a", "synthetic-account-b")]
    [InlineData("synthetic-provider-a", "synthetic-account-a", "synthetic-provider-b", "synthetic-account-a")]
    public async Task Same_receipt_id_in_distinct_provider_account_scopes_is_not_a_collision(
        string firstProvider, string firstAccount, string secondProvider, string secondAccount)
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.SocialGenerate);
        var sharedReceiptId = $"same-receipt-id:{Guid.NewGuid():N}";
        await AddVerifiedAttemptAsync(sourceId, 0.20m, attemptNumber: 1, provider: firstProvider,
            account: firstAccount, receiptId: sharedReceiptId);
        await AddVerifiedAttemptAsync(sourceId, 0.20m, attemptNumber: 2, provider: secondProvider,
            account: secondAccount, receiptId: sharedReceiptId);

        using var quoteResponse = await client.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.Equal(0.40m, quote.PriorVerifiedProviderSpendUsd);
        Assert.True(quote.ConfirmationRequired);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Fact]
    public async Task Malformed_persisted_receipt_remains_hold_only()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, GenerationJobTypes.SocialGenerate);
        await AddVerifiedAttemptAsync(sourceId, 0.20m, attemptNumber: 1);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.GenerationProviderAttempts.Where(attempt => attempt.GenerationJobId == sourceId)
                .ExecuteUpdateAsync(update => update.SetProperty(attempt => attempt.ProviderSpendReceiptDigest, "not-a-sha256"));
        }

        using var quoteResponse = await client.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.Conflict, quoteResponse.StatusCode);
        var error = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationJobStatus.Failed, 40, ProviderSpendReceiptKind.FinalCost)]
    [InlineData(GenerationJobTypes.SocialGenerate, GenerationJobStatus.Cancelled, 40, ProviderSpendReceiptKind.FinalCost)]
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationJobStatus.Cancelled, 0, ProviderSpendReceiptKind.ExplicitNoSpend)]
    public async Task Matching_terminal_readback_reconciles_before_quote_without_charging_or_replaying(
        string jobType,
        GenerationJobStatus terminalStatus,
        int costCents,
        ProviderSpendReceiptKind receiptKind)
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, jobType);
        var terminalAttempt = await AddTerminalSpendPendingAttemptAsync(sourceId, terminalStatus);
        var costUsd = costCents / 100m;
        factory.TerminalReceiptVerifier.SetPlan(
            terminalAttempt.AttemptId, SyntheticTerminalReceiptMode.Matching, costUsd, receiptKind);
        var route = jobType == GenerationJobTypes.ResearchGenerate ? "research-generation" : "social-generation";
        var retryPath = $"/api/{route}/jobs/{sourceId}/retry";

        using var quoteResponse = await client.GetAsync($"/api/{route}/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.Equal(costUsd, quote.PriorVerifiedProviderSpendUsd);
        Assert.Equal(costUsd > 0m, quote.ConfirmationRequired);

        using var repeatedQuoteResponse = await client.GetAsync($"/api/{route}/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, repeatedQuoteResponse.StatusCode);
        var repeatedQuote = await repeatedQuoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(repeatedQuote);
        Assert.Equal(quote.PriorVerifiedProviderSpendUsd, repeatedQuote.PriorVerifiedProviderSpendUsd);
        Assert.Equal(quote.EstimatedNextAttemptProviderCostUsd, repeatedQuote.EstimatedNextAttemptProviderCostUsd);

        var readbacks = factory.TerminalReceiptVerifier.Requests
            .Where(request => request.ProviderAttemptId == terminalAttempt.AttemptId)
            .ToArray();
        var readback = Assert.Single(readbacks);
        Assert.Equal(sourceId, readback.GenerationJobId);
        Assert.Equal(terminalAttempt.AttemptToken, readback.JobConcurrencyToken);
        Assert.NotEqual(terminalAttempt.TerminalToken, readback.JobConcurrencyToken);
        Assert.Equal(terminalAttempt.ProviderExecutionId, readback.ProviderExecutionId);
        Assert.Null(readback.AdapterUsage);

        using var retryResponse = await PostRetryAsync(
            client, retryPath, quote.ConfirmationToken, quote.ConfirmationRequired,
            $"terminal-matching-retry-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);
        var retryJob = await retryResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(retryJob);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await verifyDb.GenerationJobs.AsNoTracking().SingleAsync(job => job.Id == sourceId);
        Assert.Equal(terminalStatus, source.Status);
        Assert.Equal(terminalAttempt.TerminalToken, source.ConcurrencyToken);
        var attempt = await verifyDb.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(row => row.Id == terminalAttempt.AttemptId);
        Assert.Equal(terminalStatus == GenerationJobStatus.Cancelled
            ? GenerationProviderAttemptStatus.Cancelled
            : GenerationProviderAttemptStatus.Failed, attempt.Status);
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(attempt));
        Assert.Equal(receiptKind.ToString(), attempt.ProviderSpendReceiptKind);
        var originalUsage = await verifyDb.UsageTransactions.AsNoTracking()
            .SingleAsync(row => row.GenerationJobId == sourceId);
        Assert.Equal(terminalStatus == GenerationJobStatus.Cancelled
            ? UsageTransactionStatus.Cancelled
            : UsageTransactionStatus.Failed, originalUsage.Status);
        Assert.True(originalUsage.ProviderCostKnown);
        Assert.Equal(costUsd, originalUsage.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Actual, originalUsage.CostBasis);
        Assert.Equal(UsageCurrencies.Usd, originalUsage.Currency);
        Assert.False(originalUsage.IsBillable);
        Assert.Equal(0m, originalUsage.ChargedAmount);
        Assert.Equal(0m, originalUsage.ReversedAmount);
        Assert.Null(originalUsage.BillableAt);

        var retryUsage = await verifyDb.UsageTransactions.AsNoTracking()
            .SingleAsync(row => row.GenerationJobId == retryJob.Id);
        Assert.Equal(UsageTransactionStatus.Pending, retryUsage.Status);
        Assert.Equal(quote.EstimatedNextAttemptProviderCostUsd, retryUsage.EstimatedProviderCostUsd);
        Assert.False(retryUsage.IsBillable);
        Assert.Equal(0m, retryUsage.ChargedAmount);
        Assert.Equal(1, await verifyDb.GenerationJobs.CountAsync(job => job.RetryOfJobId == sourceId));
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate, SyntheticTerminalReceiptMode.Missing)]
    [InlineData(GenerationJobTypes.ResearchGenerate, SyntheticTerminalReceiptMode.WrongAttemptToken)]
    [InlineData(GenerationJobTypes.SocialGenerate, SyntheticTerminalReceiptMode.Missing)]
    [InlineData(GenerationJobTypes.SocialGenerate, SyntheticTerminalReceiptMode.WrongAttemptToken)]
    public async Task Missing_or_mismatched_terminal_readback_keeps_the_hold_and_blocks_dedicated_and_generic_retry(
        string jobType,
        SyntheticTerminalReceiptMode mode)
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var sourceId = await CreateGenericJobAsync(client, auth.PersonalWorkspace.Id, jobType);
        var terminalStatus = jobType == GenerationJobTypes.SocialGenerate
            ? GenerationJobStatus.Cancelled
            : GenerationJobStatus.Failed;
        var terminalAttempt = await AddTerminalSpendPendingAttemptAsync(sourceId, terminalStatus);
        factory.TerminalReceiptVerifier.SetPlan(
            terminalAttempt.AttemptId, mode, 0.40m, ProviderSpendReceiptKind.FinalCost);
        var route = jobType == GenerationJobTypes.ResearchGenerate ? "research-generation" : "social-generation";

        using var quoteResponse = await client.GetAsync($"/api/{route}/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.Conflict, quoteResponse.StatusCode);
        var error = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        var readback = Assert.Single(factory.TerminalReceiptVerifier.Requests,
            request => request.ProviderAttemptId == terminalAttempt.AttemptId);
        Assert.Equal(terminalAttempt.AttemptToken, readback.JobConcurrencyToken);
        Assert.NotEqual(terminalAttempt.TerminalToken, readback.JobConcurrencyToken);

        using var genericRetry = await PostAsync(
            client, $"/api/generation/jobs/{sourceId}/retry", $"generic-terminal-retry-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, genericRetry.StatusCode);
        var genericError = await genericRetry.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, genericError?.Error.Code);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var attempt = await verifyDb.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(row => row.Id == terminalAttempt.AttemptId);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.False(attempt.ProviderSpendReceiptVerified);
        Assert.Null(attempt.ProviderSpendReceiptId);
        var usage = await verifyDb.UsageTransactions.AsNoTracking()
            .SingleAsync(row => row.GenerationJobId == sourceId);
        Assert.Equal(terminalStatus == GenerationJobStatus.Cancelled
            ? UsageTransactionStatus.Cancelled
            : UsageTransactionStatus.Failed, usage.Status);
        Assert.False(usage.ProviderCostKnown);
        Assert.Equal(0m, usage.ProviderCostUsd);
        Assert.False(usage.IsBillable);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.Equal(0m, usage.ReversedAmount);
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    private async Task<(Guid AttemptId, Guid AttemptToken, Guid TerminalToken, string ProviderExecutionId)>
        AddTerminalSpendPendingAttemptAsync(Guid sourceId, GenerationJobStatus terminalStatus)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
        var attemptToken = source.ConcurrencyToken;
        var terminalToken = Guid.NewGuid();
        var providerExecutionId = $"synthetic-terminal-execution:{Guid.NewGuid():N}";
        var key = $"generation:{source.Id:N}:attempt:1";
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = source.Id,
            JobConcurrencyToken = attemptToken,
            IdempotencyKey = key,
            FinalizationKey = key,
            Capability = source.JobType,
            AttemptNumber = 1,
            Provider = SyntheticTerminalReceiptVerifier.ProviderKey,
            ProviderExecutionId = providerExecutionId,
            Model = "synthetic-terminal-model",
            ProviderAccountKey = $"synthetic-terminal-account:{source.WorkspaceId:N}",
            Status = GenerationProviderAttemptStatus.SpendPending,
            ResultClassification = GenerationProviderAttemptStatus.SpendPending.ToString(),
            FailureCode = GenerationJobErrorCodes.ProviderOutcomeUnconfirmed,
            EstimatedProviderCostUsd = source.EstimatedProviderCostUsd,
            EstimatedProviderCostKnown = source.EstimatedProviderCostKnown.GetValueOrDefault(),
            Currency = UsageCurrencies.Usd,
            StartedAt = DateTime.UtcNow.AddMinutes(-2),
            CompletedAt = DateTime.UtcNow.AddMinutes(-1),
        };
        source.Status = terminalStatus;
        source.ErrorCode = GenerationJobErrorCodes.ProviderOutcomeUnconfirmed;
        source.ConcurrencyToken = terminalToken;
        source.FailedAt = terminalStatus == GenerationJobStatus.Failed ? DateTime.UtcNow : null;
        source.CancelledAt = terminalStatus == GenerationJobStatus.Cancelled ? DateTime.UtcNow : null;
        source.ClaimExpiresAt = null;
        var usage = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == source.Id);
        usage.Status = terminalStatus == GenerationJobStatus.Cancelled
            ? UsageTransactionStatus.Cancelled
            : UsageTransactionStatus.Failed;
        usage.ProviderCostKnown = false;
        usage.ProviderCostUsd = 0m;
        usage.Currency = UsageCurrencies.Usd;
        usage.IsBillable = false;
        usage.ChargedAmount = 0m;
        usage.ReversedAmount = 0m;
        usage.BillableAt = null;
        db.GenerationProviderAttempts.Add(attempt);
        await db.SaveChangesAsync();
        return (attempt.Id, attemptToken, terminalToken, providerExecutionId);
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
        var inputJson = string.Equals(jobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)
            ? ResearchGenerationContractMapper.SerializeInput(ResearchGenerationContractMapper.ToInput(new ResearchGenerationRequest
                { WorkspaceId = workspaceId, Question = "Synthetic retry question", UseWebSources = true }))
            : string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
                ? SocialGenerationContractMapper.SerializeInput(SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
                    { WorkspaceId = workspaceId, Prompt = "Synthetic retry prompt" }))
                : "{}";
        using var response = await PostAsync(client, "/api/generation/jobs", $"source-{Guid.NewGuid():N}", new
        {
            workspaceId,
            jobType,
            inputJson,
            title = "Synthetic retry source",
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var job = await response.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(job);
        return job.Id;
    }

    private async Task AddVerifiedAttemptAsync(
        Guid sourceId,
        decimal amountUsd,
        int attemptNumber,
        string provider = "synthetic-retry-provider",
        string? account = null,
        string? receiptId = null,
        bool expectedFinalizationSucceeded = true)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
        source.Status = GenerationJobStatus.Failed;
        source.ErrorCode = GenerationJobErrorCodes.ProviderOutcomeUnconfirmed;
        source.FailedAt = DateTime.UtcNow;
        source.ClaimExpiresAt = null;
        var key = $"generation:{source.Id:N}:attempt:{attemptNumber}";
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = source.Id,
            JobConcurrencyToken = source.ConcurrencyToken,
            IdempotencyKey = key,
            FinalizationKey = key,
            Capability = source.JobType,
            AttemptNumber = attemptNumber,
            Provider = provider,
            Model = "synthetic-model",
            ProviderAccountKey = account ?? $"synthetic-account:{source.WorkspaceId:N}:{provider}",
            Status = GenerationProviderAttemptStatus.SpendPending,
            ResultClassification = GenerationProviderAttemptStatus.SpendPending.ToString(),
            Currency = UsageCurrencies.Usd,
            EstimatedProviderCostUsd = source.EstimatedProviderCostUsd,
            EstimatedProviderCostKnown = source.EstimatedProviderCostKnown.GetValueOrDefault(),
            StartedAt = DateTime.UtcNow.AddMinutes(-2),
        };
        db.GenerationProviderAttempts.Add(attempt);
        await db.SaveChangesAsync();
        var receipt = new VerifiedProviderSpendReceipt(
            source.Id, attempt.Id, attempt.JobConcurrencyToken, attempt.Provider, attempt.ProviderAccountKey!,
            attempt.ProviderExecutionId, receiptId ?? $"synthetic-receipt:{attempt.Id:N}", UsageCurrencies.Usd,
            ProviderSpendReceiptKind.FinalCost, amountUsd,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"synthetic-retry-proof|{source.Id:N}|{attempt.Id:N}|{amountUsd.ToString(System.Globalization.CultureInfo.InvariantCulture)}"))),
            ProviderSpendReceiptSource.AuthenticatedProviderResponse);
        var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
        Assert.Equal(expectedFinalizationSucceeded, await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
            attempt, receipt, GenerationProviderAttemptStatus.Failed, source.ErrorCode, CancellationToken.None));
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
    public async Task Confirmation_is_rejected_if_clean_non_dispatch_proof_changes_after_quote()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        using var create = await PostAsync(client, "/api/generation/jobs", "research-source-dirty-confirmation", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.ResearchGenerate,
            inputJson = ResearchSocialRetryAdmissionFactory.ValidResearchInputJson(auth.PersonalWorkspace.Id),
            title = "Synthetic non-dispatch confirmation source",
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(created);
        var sourceId = created.Id;
        Guid attemptId;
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
            var key = $"generation:{source.Id:N}:attempt:1";
            attemptId = Guid.NewGuid();
            db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
            {
                Id = attemptId,
                GenerationJobId = source.Id,
                JobConcurrencyToken = source.ConcurrencyToken,
                IdempotencyKey = key,
                FinalizationKey = key,
                Capability = source.JobType,
                AttemptNumber = 1,
                Provider = "synthetic-preallocated-provider",
                Model = "synthetic-model",
                ProviderAccountKey = $"synthetic-account:{source.WorkspaceId:N}",
                Status = GenerationProviderAttemptStatus.NotDispatched,
                ResultClassification = nameof(GenerationProviderAttemptStatus.NotDispatched),
                EstimatedProviderCostUsd = 0.06m,
                EstimatedProviderCostKnown = true,
                Currency = UsageCurrencies.Usd,
                StartedAt = DateTime.UtcNow.AddMinutes(-2),
                CompletedAt = DateTime.UtcNow.AddMinutes(-1),
            });
            await db.SaveChangesAsync();
        }

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.True(quote.ConfirmationRequired);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.GenerationProviderAttempts.Where(attempt => attempt.Id == attemptId)
                .ExecuteUpdateAsync(update => update.SetProperty(attempt => attempt.ProviderExecutionId, "synthetic-submission-evidence"));
        }

        using var response = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry",
            quote.ConfirmationToken, confirmed: true, "dirty-nondispatch-confirmation");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Contains(error?.Error.Code, new[]
        {
            "RESEARCH_SOCIAL_RETRY_CONFIRMATION_STALE",
            GenerationJobErrorCodes.ProviderOutcomeRetryBlocked,
        });
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Fact]
    public async Task Expensive_retry_requires_an_explicit_confirmation_before_creating_a_child()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        using var create = await PostAsync(client, "/api/generation/jobs", "research-source", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.ResearchGenerate,
            inputJson = ResearchSocialRetryAdmissionFactory.ValidResearchInputJson(auth.PersonalWorkspace.Id),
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
        var expectedQuote = ResearchSocialRetryAdmissionFactory.RouteAwareResearchQuote(factory.Services, useWebSources: true);
        Assert.True(expectedQuote.IsKnown);
        Assert.Equal(expectedQuote.AmountUsd, quote.EstimatedNextAttemptProviderCostUsd);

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
        Assert.Equal(expectedQuote.AmountUsd, retry.EstimatedProviderCostUsd);
        var retryUsage = await resultDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == retry.Id);
        Assert.Equal(expectedQuote.AmountUsd, retryUsage.EstimatedProviderCostUsd);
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
            inputJson = ResearchGenerationContractMapper.SerializeInput(ResearchGenerationContractMapper.ToInput(new ResearchGenerationRequest
                { WorkspaceId = auth.PersonalWorkspace.Id, Question = "Fresh cap retry question", UseWebSources = true })),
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
            source.ErrorCode = GenerationJobErrorCodes.ProviderOutcomeUnconfirmed;
            source.FailedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        await AddVerifiedAttemptAsync(factory, sourceId, 0.05m);

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.True(quote.ConfirmationRequired);
        Assert.Equal(0.05m, quote.PriorVerifiedProviderSpendUsd);
        var expectedQuote = ResearchSocialRetryAdmissionFactory.RouteAwareResearchQuote(factory.Services, useWebSources: true);
        Assert.True(expectedQuote.IsKnown);
        Assert.Equal(expectedQuote.AmountUsd, quote.EstimatedNextAttemptProviderCostUsd);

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
                ProviderCostUsd = 1.20m,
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

    [Fact]
    public async Task Confirmed_paid_retry_with_room_under_cap_reserves_the_current_whole_request_quote()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        using var create = await PostAsync(client, "/api/research-generation/jobs", $"research-funded-source-{Guid.NewGuid():N}", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            question = "A funded whole-quote retry question",
            useWebSources = true,
            attachmentIds = Array.Empty<Guid>(),
        });
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<CreateResearchGenerationResponse>();
        Assert.NotNull(created);
        var sourceId = created.Job.Id;
        var expectedQuote = ResearchSocialRetryAdmissionFactory.RouteAwareResearchQuote(factory.Services, useWebSources: true);
        var outputOnlyEstimate = ResearchGenerationCostEstimator.Estimate(
            factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ResearchGenerationOptions>>().Value);
        Assert.True(expectedQuote.IsKnown);
        Assert.NotNull(expectedQuote.AmountUsd);
        Assert.NotEqual(outputOnlyEstimate, expectedQuote.AmountUsd);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
            Assert.Equal(expectedQuote.AmountUsd, source.EstimatedProviderCostUsd);
            source.Status = GenerationJobStatus.Failed;
            source.ErrorCode = GenerationJobErrorCodes.ProviderOutcomeUnconfirmed;
            source.FailedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        await AddVerifiedAttemptAsync(factory, sourceId, 0.05m);

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        Assert.True(quote.ConfirmationRequired);
        Assert.Equal(0.05m, quote.PriorVerifiedProviderSpendUsd);
        Assert.Equal(expectedQuote.AmountUsd, quote.EstimatedNextAttemptProviderCostUsd);

        using var confirmed = await PostRetryAsync(client, $"/api/research-generation/jobs/{sourceId}/retry",
            quote.ConfirmationToken, confirmed: true, "funded-whole-quote-retry");
        Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var child = await verifyDb.GenerationJobs.SingleAsync(job => job.RetryOfJobId == sourceId);
        Assert.Equal(expectedQuote.AmountUsd, child.EstimatedProviderCostUsd);
        var childUsage = await verifyDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == child.Id);
        Assert.Equal(expectedQuote.AmountUsd, childUsage.EstimatedProviderCostUsd);
        var originalUsage = await verifyDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
        Assert.Equal(UsageTransactionStatus.Failed, originalUsage.Status);
        Assert.True(originalUsage.ProviderCostKnown);
        Assert.Equal(0.05m, originalUsage.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Actual, originalUsage.CostBasis);
        var originalAttempt = await verifyDb.GenerationProviderAttempts.SingleAsync(row => row.GenerationJobId == sourceId);
        Assert.True(originalAttempt.ProviderSpendReceiptVerified);
        Assert.NotNull(originalAttempt.ProviderSpendReceiptId);
    }

    internal static async Task<AuthResponse> RegisterAsync(HttpClient client)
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

    internal static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string idempotencyKey, object? payload = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    internal static async Task<HttpResponseMessage> PostRetryAsync(HttpClient client, string path, string token, bool confirmed, string idempotencyKey) =>
        await PostAsync(client, path, idempotencyKey, new { confirmationToken = token, confirmed });

    internal static async Task AddVerifiedAttemptAsync(ResearchSocialRetryAdmissionFactory factory, Guid sourceId, decimal amountUsd)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
        var key = $"generation:{source.Id:N}:attempt:1";
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = source.Id, JobConcurrencyToken = source.ConcurrencyToken,
            IdempotencyKey = key, FinalizationKey = key, Capability = source.JobType, AttemptNumber = 1,
            Provider = "synthetic-cap-provider", Model = "synthetic-model",
            ProviderAccountKey = $"synthetic-cap-account:{source.WorkspaceId:N}",
            Status = GenerationProviderAttemptStatus.SpendPending, ResultClassification = "SpendPending",
            Currency = UsageCurrencies.Usd, EstimatedProviderCostUsd = source.EstimatedProviderCostUsd,
            EstimatedProviderCostKnown = source.EstimatedProviderCostKnown.GetValueOrDefault(),
            StartedAt = DateTime.UtcNow.AddMinutes(-1),
        };
        db.GenerationProviderAttempts.Add(attempt);
        await db.SaveChangesAsync();
        var receipt = new VerifiedProviderSpendReceipt(source.Id, attempt.Id, attempt.JobConcurrencyToken,
            attempt.Provider, attempt.ProviderAccountKey!, attempt.ProviderExecutionId, "synthetic-cap-receipt",
            UsageCurrencies.Usd, ProviderSpendReceiptKind.FinalCost, amountUsd,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"synthetic-cap-proof|{source.Id:N}|{amountUsd}"))),
            ProviderSpendReceiptSource.AuthenticatedProviderResponse);
        var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
        Assert.True(await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(attempt, receipt,
            GenerationProviderAttemptStatus.Failed, source.ErrorCode, CancellationToken.None));
    }
}

public sealed class ResearchSocialRetryTightCapTests(ResearchSocialRetryTightCapFactory factory)
    : IClassFixture<ResearchSocialRetryTightCapFactory>
{
    [Fact]
    public async Task Whole_request_quote_rejects_a_retry_when_the_cap_fits_only_the_legacy_output_estimate()
    {
        using var client = factory.CreateClient();
        var auth = await ResearchSocialRetryCurrentCapTests.RegisterAsync(client);
        var options = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ResearchGenerationOptions>>().Value;
        var legacyOutputOnlyUsd = ResearchGenerationCostEstimator.Estimate(options);
        var fullQuote = ResearchSocialRetryAdmissionFactory.RouteAwareResearchQuote(factory.Services, useWebSources: true);
        Assert.True(fullQuote.IsKnown);
        Assert.NotNull(legacyOutputOnlyUsd);
        Assert.NotNull(fullQuote.AmountUsd);
        Assert.True(legacyOutputOnlyUsd.Value < 0.5m);
        Assert.True(0.5m < fullQuote.AmountUsd.Value);
        Assert.True(0.05m + legacyOutputOnlyUsd.Value <= 0.5m);
        Assert.True(0.05m + fullQuote.AmountUsd.Value > 0.5m);

        var sourceId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var inputJson = ResearchSocialRetryAdmissionFactory.ValidResearchInputJson(auth.PersonalWorkspace.Id);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = sourceId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                JobType = GenerationJobTypes.ResearchGenerate,
                Status = GenerationJobStatus.Failed,
                Title = "Synthetic tight-cap Research retry source",
                InputJson = inputJson,
                EstimatedProviderCostUsd = fullQuote.AmountUsd,
                EstimatedProviderCostKnown = true,
                CostEstimateJson = fullQuote.ToJson(),
                ErrorCode = GenerationJobErrorCodes.ProviderOutcomeUnconfirmed,
                CreatedAt = now.AddMinutes(-2),
                FailedAt = now,
                ConcurrencyToken = Guid.NewGuid(),
            });
            db.UsageTransactions.Add(new UsageTransaction
            {
                Id = Guid.NewGuid(),
                WorkspaceId = auth.PersonalWorkspace.Id,
                UserId = auth.User.Id,
                GenerationJobId = sourceId,
                RequestId = $"generation:{sourceId:N}",
                Feature = UsageFeature.Research,
                Provider = "synthetic",
                Model = "synthetic-research",
                Status = UsageTransactionStatus.Failed,
                EstimatedProviderCostUsd = fullQuote.AmountUsd,
                CostEstimateJson = fullQuote.ToJson(),
                ProviderCostUsd = 0.05m,
                ProviderCostKnown = true,
                Currency = UsageCurrencies.Usd,
                CostBasis = UsageCostBasis.Actual,
                IsBillable = false,
                ChargedAmount = 0m,
                ReversedAmount = 0m,
                CreatedAt = now.AddMinutes(-1),
            });
            await db.SaveChangesAsync();
        }
        await ResearchSocialRetryCurrentCapTests.AddVerifiedAttemptAsync(factory, sourceId, 0.05m);

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceId}/retry-quote");
        Assert.Equal(HttpStatusCode.TooManyRequests, quoteResponse.StatusCode);
        var quoteError = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal("DAILY_COST_CEILING_EXCEEDED", quoteError?.Error.Code);

        using var genericRetry = await ResearchSocialRetryCurrentCapTests.PostAsync(
            client, $"/api/generation/jobs/{sourceId}/retry", "generic-tight-cap-retry");
        Assert.Equal(HttpStatusCode.TooManyRequests, genericRetry.StatusCode);
        var genericError = await genericRetry.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal("DAILY_COST_CEILING_EXCEEDED", genericError?.Error.Code);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await verifyDb.GenerationJobs.CountAsync(job => job.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
        Assert.Equal(1, await verifyDb.UsageTransactions.CountAsync(row => row.WorkspaceId == auth.PersonalWorkspace.Id));
        var originalUsage = await verifyDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
        Assert.Equal(UsageTransactionStatus.Failed, originalUsage.Status);
        Assert.True(originalUsage.ProviderCostKnown);
        Assert.Equal(0.05m, originalUsage.ProviderCostUsd);
    }
}

public sealed class ResearchSocialRetryUnknownPricingTests(ResearchSocialRetryUnknownPricingFactory factory)
    : IClassFixture<ResearchSocialRetryUnknownPricingFactory>
{
    [Fact]
    public async Task Unknown_whole_request_pricing_matches_first_admission_and_never_creates_a_retry_hold()
    {
        using var client = factory.CreateClient();
        var auth = await ResearchSocialRetryCurrentCapTests.RegisterAsync(client);
        using var create = await ResearchSocialRetryCurrentCapTests.PostAsync(client, "/api/generation/jobs", $"research-unknown-price-source-{Guid.NewGuid():N}", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.ResearchGenerate,
            inputJson = ResearchSocialRetryAdmissionFactory.ValidResearchInputJson(auth.PersonalWorkspace.Id),
            title = "Synthetic unknown-price Research retry source",
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var sourceJob = await create.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(sourceJob);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceJob.Id);
            source.Status = GenerationJobStatus.Failed;
            source.ErrorCode = GenerationJobErrorCodes.Poisoned;
            source.FailedAt = DateTime.UtcNow;
            source.ClaimExpiresAt = null;
            var usage = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == source.Id);
            usage.Status = UsageTransactionStatus.Failed;
            usage.ProviderCostKnown = true;
            usage.ProviderCostUsd = 0m;
            usage.Currency = UsageCurrencies.Usd;
            usage.CostBasis = UsageCostBasis.Actual;
            usage.IsBillable = false;
            usage.ChargedAmount = 0m;
            usage.ReversedAmount = 0m;
            usage.BillableAt = null;
            await db.SaveChangesAsync();
        }

        using var quoteResponse = await client.GetAsync($"/api/research-generation/jobs/{sourceJob.Id}/retry-quote");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, quoteResponse.StatusCode);
        var quoteError = await quoteResponse.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(ResearchGenerationErrorCodes.PricingUnavailable, quoteError?.Error.Code);

        using var genericRetry = await ResearchSocialRetryCurrentCapTests.PostAsync(
            client, $"/api/generation/jobs/{sourceJob.Id}/retry", "generic-unknown-price-retry");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, genericRetry.StatusCode);
        var genericError = await genericRetry.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(ResearchGenerationErrorCodes.PricingUnavailable, genericError?.Error.Code);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await verifyDb.GenerationJobs.CountAsync(job => job.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.False(await verifyDb.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceJob.Id));
        Assert.Equal(1, await verifyDb.UsageTransactions.CountAsync(row => row.WorkspaceId == auth.PersonalWorkspace.Id));
    }
}
