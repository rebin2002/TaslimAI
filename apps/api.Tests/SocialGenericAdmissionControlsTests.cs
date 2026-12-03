using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Controllers;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class SocialGenericAdmissionControlsApiFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("SocialGeneration:Enabled", "true");
        builder.UseSetting("SocialGeneration:MaxOutputTokens", "2000");
        builder.UseSetting("SocialGeneration:EstimatedOutputUsdPer1KTokens", "0.002");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IUsageCostControl>();
            services.AddSingleton<CountingSocialUsageCostControl>();
            services.AddSingleton<IUsageCostControl>(provider => provider.GetRequiredService<CountingSocialUsageCostControl>());
        });
    }
}

public sealed class CountingSocialUsageCostControl : IUsageCostControl
{
    private readonly List<SocialPreflightCall> calls = [];
    private readonly object gate = new();

    public bool RejectPreflight { get; set; }

    public IReadOnlyList<SocialPreflightCall> Calls
    {
        get { lock (gate) return calls.ToArray(); }
    }

    public Task<UsagePreflightResult> CheckPreflightAsync(
        Guid workspaceId,
        UsageFeature feature,
        decimal? estimatedProviderCostUsd,
        CancellationToken cancellationToken = default)
    {
        lock (gate) calls.Add(new SocialPreflightCall(workspaceId, feature, estimatedProviderCostUsd));
        return Task.FromResult(RejectPreflight
            ? new UsagePreflightResult(false, estimatedProviderCostUsd, "SYNTHETIC_SOCIAL_COST_REJECTED", "Synthetic test preflight rejection.")
            : new UsagePreflightResult(true, estimatedProviderCostUsd));
    }

    public Task MarkAnomalyAsync(UsageTransaction transaction, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed record SocialPreflightCall(Guid WorkspaceId, UsageFeature Feature, decimal? EstimatedProviderCostUsd);

public sealed class SocialGenericAdmissionControlsTests : IClassFixture<SocialGenericAdmissionControlsApiFactory>
{
    private readonly SocialGenericAdmissionControlsApiFactory factory;

    public SocialGenericAdmissionControlsTests(SocialGenericAdmissionControlsApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Generic_social_requires_key_before_cost_preflight_or_admission()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-generic-key-required");
        var before = CostControl.Calls.Count;

        using var response = await SendGeneric(client, Input(auth.PersonalWorkspace.Id), key: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", body.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(before, CostControl.Calls.Count);
        await AssertNoAdmission(auth.PersonalWorkspace.Id);
    }

    [Fact]
    public async Task Generic_social_uses_configured_server_estimate_and_rejected_preflight_never_reserves()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-generic-cost-control");
        var fake = CostControl;
        var before = fake.Calls.Count;
        fake.RejectPreflight = true;
        HttpResponseMessage response;
        try
        {
            response = await SendGeneric(client, Input(auth.PersonalWorkspace.Id), "social-preflight-denied");
        }
        finally
        {
            fake.RejectPreflight = false;
        }
        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("SYNTHETIC_SOCIAL_COST_REJECTED", body.GetProperty("error").GetProperty("code").GetString());
        }

        var call = Assert.Single(fake.Calls.Skip(before));
        Assert.Equal(auth.PersonalWorkspace.Id, call.WorkspaceId);
        Assert.Equal(UsageFeature.Social, call.Feature);
        Assert.Equal(0.004m, call.EstimatedProviderCostUsd);
        await AssertNoAdmission(auth.PersonalWorkspace.Id);
    }

    [Fact]
    public async Task Generic_social_retry_requires_dedicated_confirmation_and_rejected_preflight_never_reserves()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-retry-preflight-denied");
        var input = Input(auth.PersonalWorkspace.Id);
        using var createdResponse = await SendGeneric(client, input, "social-retry-preflight-source");
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var source = await createdResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(source);
        await SeedFailedCleanNonDispatchSourceAsync(source!.Id);

        var fake = CostControl;
        var before = fake.Calls.Count;
        using (var genericRetry = await SendRetry(client, source.Id, "social-generic-retry-refused"))
        {
            Assert.Equal(HttpStatusCode.Conflict, genericRetry.StatusCode);
            var body = await genericRetry.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(ResearchSocialRetryAdmissionService.DedicatedRetryRouteRequiredCode,
                body.GetProperty("error").GetProperty("code").GetString());
        }
        var genericPreflight = Assert.Single(fake.Calls.Skip(before));
        Assert.Equal(auth.PersonalWorkspace.Id, genericPreflight.WorkspaceId);
        Assert.Equal(UsageFeature.Social, genericPreflight.Feature);
        Assert.Equal(0.004m, genericPreflight.EstimatedProviderCostUsd);

        var beforeQuote = fake.Calls.Count;
        var quote = await GetDedicatedRetryQuoteAsync(client, source.Id);
        Assert.Equal(0.004m, quote.EstimatedNextAttemptProviderCostUsd);
        Assert.False(quote.ConfirmationRequired);
        var quotePreflight = Assert.Single(fake.Calls.Skip(beforeQuote));
        Assert.Equal(0.004m, quotePreflight.EstimatedProviderCostUsd);

        var beforeConfirmation = fake.Calls.Count;
        fake.RejectPreflight = true;
        HttpResponseMessage retryResponse;
        try
        {
            retryResponse = await SendDedicatedRetry(client, source.Id, quote.ConfirmationToken,
                "social-dedicated-retry-preflight-rejected", confirmed: true);
        }
        finally
        {
            fake.RejectPreflight = false;
        }
        using (retryResponse)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, retryResponse.StatusCode);
            var body = await retryResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("SYNTHETIC_SOCIAL_COST_REJECTED", body.GetProperty("error").GetProperty("code").GetString());
        }
        var confirmationPreflight = Assert.Single(fake.Calls.Skip(beforeConfirmation));
        Assert.Equal(0.004m, confirmationPreflight.EstimatedProviderCostUsd);

        using var afterScope = factory.Services.CreateScope();
        var afterDb = afterScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await afterDb.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(1, await afterDb.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.False(await afterDb.GenerationJobs.AnyAsync(item => item.RetryOfJobId == source.Id));
    }

    [Fact]
    public async Task Dedicated_social_retry_uses_current_estimate_and_same_key_replay_skips_preflight_and_second_reservation()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-retry-replay");
        using var createdResponse = await SendGeneric(client, Input(auth.PersonalWorkspace.Id), "social-retry-replay-source");
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var source = await createdResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(source);
        await SeedFailedCleanNonDispatchSourceAsync(source!.Id);

        const string retryKey = "social-retry-replay-key";
        var fake = CostControl;
        var beforeQuote = fake.Calls.Count;
        var quote = await GetDedicatedRetryQuoteAsync(client, source.Id);
        Assert.Equal(0.004m, quote.EstimatedNextAttemptProviderCostUsd);
        Assert.False(quote.ConfirmationRequired);
        Assert.Single(fake.Calls.Skip(beforeQuote));

        using var firstRetryResponse = await SendDedicatedRetry(client, source.Id, quote.ConfirmationToken, retryKey, confirmed: true);
        Assert.Equal(HttpStatusCode.Accepted, firstRetryResponse.StatusCode);
        var firstRetry = await firstRetryResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(firstRetry);
        Assert.Equal(source.Id, firstRetry!.RetryOfJobId);

        var beforeReplay = fake.Calls.Count;
        fake.RejectPreflight = true;
        try
        {
            using var replayResponse = await SendDedicatedRetry(client, source.Id, quote.ConfirmationToken, retryKey, confirmed: true);
            Assert.Equal(HttpStatusCode.Accepted, replayResponse.StatusCode);
            var replay = await replayResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
            Assert.Equal(firstRetry.Id, replay!.Id);
        }
        finally
        {
            fake.RejectPreflight = false;
        }
        Assert.Equal(beforeReplay, fake.Calls.Count);
        Assert.All(fake.Calls.Skip(beforeQuote), call =>
        {
            Assert.Equal(auth.PersonalWorkspace.Id, call.WorkspaceId);
            Assert.Equal(UsageFeature.Social, call.Feature);
            Assert.Equal(0.004m, call.EstimatedProviderCostUsd);
        });

        using var afterScope = factory.Services.CreateScope();
        var afterDb = afterScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var retryJob = await afterDb.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == firstRetry.Id);
        Assert.Equal(source.Id, retryJob.RetryOfJobId);
        Assert.Equal(0.004m, retryJob.EstimatedProviderCostUsd);
        Assert.Equal(2, await afterDb.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        var usage = await afterDb.UsageTransactions.AsNoTracking().Where(item => item.WorkspaceId == auth.PersonalWorkspace.Id).ToListAsync();
        Assert.Equal(2, usage.Count);
        Assert.All(usage, item => Assert.Equal(UsageFeature.Social, item.Feature));
        Assert.Contains(usage, item => item.GenerationJobId == firstRetry.Id && item.EstimatedProviderCostUsd == 0.004m);
    }

    [Fact]
    public async Task Generic_and_dedicated_routes_replay_one_key_without_a_second_reservation_and_reject_changed_intent()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-cross-route-replay");
        var input = Input(auth.PersonalWorkspace.Id);
        const string key = "social-cross-route-replay-key";

        using var firstResponse = await SendGeneric(client, input, key);
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(first);
        Assert.Equal(GenerationJobTypes.SocialGenerate, first!.JobType);

        using var genericReplayResponse = await SendGeneric(client, input, key);
        Assert.Equal(HttpStatusCode.Created, genericReplayResponse.StatusCode);
        var genericReplay = await genericReplayResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.Equal(first.Id, genericReplay!.Id);

        using var dedicatedReplayResponse = await SendDedicated(client, ToRequest(input), key);
        Assert.Equal(HttpStatusCode.Accepted, dedicatedReplayResponse.StatusCode);
        var dedicatedReplay = await dedicatedReplayResponse.Content.ReadFromJsonAsync<CreateSocialGenerationResponse>();
        Assert.Equal(first.Id, dedicatedReplay!.Job.Id);

        var changed = input with { Prompt = input.Prompt + " Updated objective." };
        using var changedResponse = await SendGeneric(client, changed, key);
        Assert.Equal(HttpStatusCode.BadRequest, changedResponse.StatusCode);
        var changedError = await changedResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", changedError.GetProperty("error").GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.IdempotencyKey == key);
        Assert.Equal(first.Id, job.Id);
        Assert.Equal(0.004m, job.EstimatedProviderCostUsd);
        var usage = await db.UsageTransactions.AsNoTracking().Where(item => item.GenerationJobId == first.Id).ToListAsync();
        Assert.Single(usage);
        Assert.Equal(UsageFeature.Social, usage[0].Feature);
        Assert.Equal(0.004m, usage[0].EstimatedProviderCostUsd);
        Assert.Equal(0m, usage[0].ChargedAmount);
    }

    [Fact]
    public async Task Legacy_active_generic_social_row_without_fingerprint_and_estimate_replays_by_exact_normalized_content()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-legacy-active");
        var input = Input(auth.PersonalWorkspace.Id);
        const string key = "social-legacy-active-key";
        using var originalResponse = await SendGeneric(client, input, key);
        Assert.Equal(HttpStatusCode.Created, originalResponse.StatusCode);
        var original = await originalResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(original);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = await db.GenerationJobs.SingleAsync(item => item.Id == original!.Id);
            job.InputJson = LegacyRequestJson(input);
            job.RequestFingerprint = null;
            job.EstimatedProviderCostUsd = null;
            job.EstimatedProviderCostKnown = false;
            await db.SaveChangesAsync();
        }

        using var replayResponse = await SendGeneric(client, input, key);
        Assert.Equal(HttpStatusCode.Created, replayResponse.StatusCode);
        var replay = await replayResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.Equal(original!.Id, replay!.Id);

        using var scopeAfterReplay = factory.Services.CreateScope();
        var persisted = scopeAfterReplay.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await persisted.GenerationJobs.CountAsync(item => item.IdempotencyKey == key));
        Assert.Single(await persisted.UsageTransactions.AsNoTracking().Where(item => item.GenerationJobId == original.Id).ToListAsync());

        var changed = input with { Prompt = input.Prompt + " Different content." };
        using var changedResponse = await SendGeneric(client, changed, key);
        Assert.Equal(HttpStatusCode.BadRequest, changedResponse.StatusCode);
        var error = await changedResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Legacy_completed_receipt_with_different_fingerprint_replays_without_new_charge_or_provider_work()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-legacy-completed");
        var input = Input(auth.PersonalWorkspace.Id);
        const string key = "social-legacy-completed-key";
        using var createdResponse = await SendGeneric(client, input, key);
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var created = await createdResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(created);
        const string originalReceipt = "{\"syntheticReceipt\":\"legacy-success\"}";
        var completedAt = DateTime.UtcNow;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = await db.GenerationJobs.SingleAsync(item => item.Id == created!.Id);
            job.InputJson = LegacyRequestJson(input);
            job.RequestFingerprint = "historical-social-fingerprint-with-different-estimate";
            job.EstimatedProviderCostUsd = 0.123m;
            job.EstimatedProviderCostKnown = true;
            job.Status = GenerationJobStatus.Succeeded;
            job.ResultJson = originalReceipt;
            job.ProgressPercent = 100;
            job.CompletedAt = completedAt;

            var usage = await db.UsageTransactions.SingleAsync(item => item.GenerationJobId == created.Id);
            usage.Status = UsageTransactionStatus.Completed;
            usage.ProviderCostUsd = 0m;
            usage.ProviderCostKnown = true;
            usage.ChargedAmount = 0m;
            usage.CompletedAt = completedAt;
            usage.ActualRecordedAt = completedAt;
            await db.SaveChangesAsync();
        }

        var fake = CostControl;
        var preflightCallsBeforeReplay = fake.Calls.Count;
        fake.RejectPreflight = true;
        try
        {
            using var genericReplayResponse = await SendGeneric(client, input, key);
            Assert.Equal(HttpStatusCode.Created, genericReplayResponse.StatusCode);
            var genericReplay = await genericReplayResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
            Assert.Equal(created!.Id, genericReplay!.Id);
            Assert.Equal("Succeeded", genericReplay.Status);
            Assert.Equal(originalReceipt, genericReplay.ResultJson);

            using var dedicatedReplayResponse = await SendDedicated(client, ToRequest(input), key);
            Assert.Equal(HttpStatusCode.Accepted, dedicatedReplayResponse.StatusCode);
            var dedicatedReplay = await dedicatedReplayResponse.Content.ReadFromJsonAsync<CreateSocialGenerationResponse>();
            Assert.Equal(created.Id, dedicatedReplay!.Job.Id);
            Assert.Equal("Succeeded", dedicatedReplay.Job.Status);
            Assert.Equal(originalReceipt, dedicatedReplay.Job.ResultJson);

            var changed = input with { Prompt = input.Prompt + " New paid work." };
            using var changedResponse = await SendGeneric(client, changed, key);
            Assert.Equal(HttpStatusCode.TooManyRequests, changedResponse.StatusCode);
            var changedError = await changedResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("SYNTHETIC_SOCIAL_COST_REJECTED", changedError.GetProperty("error").GetProperty("code").GetString());
        }
        finally
        {
            fake.RejectPreflight = false;
        }
        Assert.Equal(preflightCallsBeforeReplay + 1, fake.Calls.Count);

        using var scopeAfterReplay = factory.Services.CreateScope();
        var persisted = scopeAfterReplay.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await persisted.GenerationJobs.CountAsync(item => item.IdempotencyKey == key));
        var usageReceipt = await persisted.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == created.Id);
        Assert.Equal(UsageTransactionStatus.Completed, usageReceipt.Status);
        Assert.Equal(0m, usageReceipt.ChargedAmount);
    }

    [Fact]
    public async Task Generic_and_dedicated_social_submissions_share_one_expensive_ai_quota_without_limiting_ordinary_jobs()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-cross-route-quota");

        for (var index = 0; index < 10; index++)
        {
            var input = Input(auth.PersonalWorkspace.Id, prompt: $"Quota fixture request {index:D2} for normal Social submission.");
            var useUtf16 = index < 2;
            using var response = index % 2 == 0
                ? await SendGeneric(client, input, $"social-quota-{index:D2}", utf16: useUtf16)
                : await SendDedicated(client, ToRequest(input), $"social-quota-{index:D2}", utf16: useUtf16);
            Assert.Equal(index % 2 == 0 ? HttpStatusCode.Created : HttpStatusCode.Accepted, response.StatusCode);
        }

        using var ordinaryResponse = await SendOrdinaryGeneric(client, auth.PersonalWorkspace.Id);
        Assert.Equal(HttpStatusCode.Created, ordinaryResponse.StatusCode);

        using var overQuota = await SendDedicated(client, ToRequest(Input(auth.PersonalWorkspace.Id, prompt: "The eleventh synthetic social request.")), "social-quota-over-limit");
        Assert.Equal(HttpStatusCode.TooManyRequests, overQuota.StatusCode);
        var limitBody = await overQuota.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("RATE_LIMITED", limitBody.GetProperty("error").GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(10, await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.JobType == GenerationJobTypes.SocialGenerate));
        Assert.Equal(1, await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.JobType == GenerationJobTypes.SystemTest));
        Assert.Equal(10, await db.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.Feature == UsageFeature.Social));
        Assert.Equal(1, await db.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.Feature == UsageFeature.Generation));
    }

    [Fact]
    public async Task Dedicated_social_retry_joins_generic_and_dedicated_expensive_ai_quota_while_replay_is_not_new_work()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "social-retry-cross-route-quota");
        var sourceInput = Input(auth.PersonalWorkspace.Id, prompt: "Quota source that will be retried.");
        using var sourceResponse = await SendGeneric(client, sourceInput, "social-retry-quota-source");
        Assert.Equal(HttpStatusCode.Created, sourceResponse.StatusCode);
        var source = await sourceResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(source);
        await SeedFailedCleanNonDispatchSourceAsync(source!.Id);

        for (var index = 1; index < 9; index++)
        {
            var input = Input(auth.PersonalWorkspace.Id, prompt: $"Quota fixture retry route request {index:D2}.");
            using var response = index % 2 == 1
                ? await SendDedicated(client, ToRequest(input), $"social-retry-quota-{index:D2}")
                : await SendGeneric(client, input, $"social-retry-quota-{index:D2}");
            Assert.Equal(index % 2 == 1 ? HttpStatusCode.Accepted : HttpStatusCode.Created, response.StatusCode);
        }

        using var ordinaryResponse = await SendOrdinaryGeneric(client, auth.PersonalWorkspace.Id);
        Assert.Equal(HttpStatusCode.Created, ordinaryResponse.StatusCode);

        const string retryKey = "social-retry-quota-final";
        var quote = await GetDedicatedRetryQuoteAsync(client, source!.Id);
        Assert.Equal(0.004m, quote.EstimatedNextAttemptProviderCostUsd);
        using var retryResponse = await SendDedicatedRetry(client, source.Id, quote.ConfirmationToken, retryKey, confirmed: true);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);
        var retry = await retryResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(retry);

        using var replayResponse = await SendDedicatedRetry(client, source.Id, quote.ConfirmationToken, retryKey, confirmed: true);
        Assert.Equal(HttpStatusCode.Accepted, replayResponse.StatusCode);
        var replay = await replayResponse.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.Equal(retry!.Id, replay!.Id);

        using var overQuota = await SendDedicated(client, ToRequest(Input(auth.PersonalWorkspace.Id, prompt: "The eleventh new Social request.")), "social-retry-quota-over-limit");
        Assert.Equal(HttpStatusCode.TooManyRequests, overQuota.StatusCode);
        var limitBody = await overQuota.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("RATE_LIMITED", limitBody.GetProperty("error").GetProperty("code").GetString());

        using var afterScope = factory.Services.CreateScope();
        var afterDb = afterScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(10, await afterDb.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.JobType == GenerationJobTypes.SocialGenerate));
        Assert.Equal(1, await afterDb.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.JobType == GenerationJobTypes.SystemTest));
        Assert.Equal(10, await afterDb.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.Feature == UsageFeature.Social));
        Assert.Equal(1, await afterDb.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.Feature == UsageFeature.Generation));
    }

    private CountingSocialUsageCostControl CostControl => factory.Services.GetRequiredService<CountingSocialUsageCostControl>();

    private async Task SeedFailedCleanNonDispatchSourceAsync(Guid sourceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await db.GenerationJobs.SingleAsync(item => item.Id == sourceId);
        var now = DateTime.UtcNow;
        source.Status = GenerationJobStatus.Failed;
        source.ErrorCode = GenerationJobErrorCodes.Poisoned;
        source.FailedAt = now;
        source.ClaimExpiresAt = null;
        source.EstimatedProviderCostUsd = 0.123m;
        source.EstimatedProviderCostKnown = true;

        var usage = await db.UsageTransactions.SingleAsync(item => item.GenerationJobId == sourceId);
        usage.Status = UsageTransactionStatus.Failed;
        usage.ProviderCostKnown = true;
        usage.ProviderCostUsd = 0m;
        usage.Currency = UsageCurrencies.Usd;
        usage.CostBasis = UsageCostBasis.Actual;

        var attemptKey = $"generation:{source.Id:N}:attempt:1";
        db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = source.Id,
            JobConcurrencyToken = source.ConcurrencyToken,
            IdempotencyKey = attemptKey,
            FinalizationKey = attemptKey,
            Capability = source.JobType,
            AttemptNumber = 1,
            Provider = "synthetic-social-provider",
            Model = "synthetic-social-model",
            ProviderAccountKey = $"synthetic-social-account:{source.WorkspaceId:N}",
            Status = GenerationProviderAttemptStatus.NotDispatched,
            ResultClassification = GenerationProviderAttemptStatus.NotDispatched.ToString(),
            EstimatedProviderCostUsd = source.EstimatedProviderCostUsd,
            EstimatedProviderCostKnown = source.EstimatedProviderCostKnown.GetValueOrDefault(),
            Currency = UsageCurrencies.Usd,
            StartedAt = now.AddMinutes(-2),
            CompletedAt = now.AddMinutes(-1),
        });
        await db.SaveChangesAsync();
    }

    private async Task AssertNoAdmission(Guid workspaceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(item => item.WorkspaceId == workspaceId));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(item => item.WorkspaceId == workspaceId));
    }

    private static SocialGenerationInput Input(Guid workspaceId, string? prompt = null) =>
        SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
        {
            WorkspaceId = workspaceId,
            Prompt = prompt ?? "Announce our new customer workshop to local business owners.",
            SocialType = "announcement",
            Platform = "linkedin",
            Tone = "professional",
            Language = "en",
            IncludeHashtags = true,
            IncludeEmojis = false,
            GenerateVariants = false,
            AssetIds = [],
            AttachmentIds = [],
        });

    private static SocialGenerationRequest ToRequest(SocialGenerationInput input) => new()
    {
        WorkspaceId = input.WorkspaceId,
        ProjectId = input.ProjectId,
        Prompt = input.Prompt,
        SocialType = input.SocialType,
        Platform = input.Platform,
        Tone = input.Tone,
        Language = input.Language,
        Audience = input.Audience,
        BrandVoice = input.BrandVoice,
        CallToAction = input.CallToAction,
        IncludeHashtags = input.IncludeHashtags,
        IncludeEmojis = input.IncludeEmojis,
        GenerateVariants = input.GenerateVariants,
        AssetIds = input.AssetIds,
        AttachmentIds = input.AttachmentIds,
    };

    private static string LegacyRequestJson(SocialGenerationInput input) => JsonSerializer.Serialize(new SocialGenerationRequest
    {
        WorkspaceId = input.WorkspaceId,
        ProjectId = input.ProjectId,
        Prompt = input.Prompt,
        SocialType = input.SocialType,
        Platform = input.Platform,
        Tone = input.Tone,
        Language = input.Language,
        Audience = input.Audience,
        BrandVoice = input.BrandVoice,
        CallToAction = input.CallToAction,
        IncludeHashtags = input.IncludeHashtags,
        IncludeEmojis = input.IncludeEmojis,
        GenerateVariants = input.GenerateVariants,
        AssetIds = input.AssetIds,
        AttachmentIds = input.AttachmentIds,
    });

    private static async Task<HttpResponseMessage> SendGeneric(HttpClient client, SocialGenerationInput input, string? key, bool utf16 = false)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/generation/jobs");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        var payload = new
        {
            workspaceId = input.WorkspaceId,
            projectId = input.ProjectId,
            jobType = GenerationJobTypes.SocialGenerate,
            inputJson = SocialGenerationContractMapper.SerializeInput(input),
        };
        request.Content = CreateJsonContent(payload, utf16);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendDedicated(HttpClient client, SocialGenerationRequest input, string key, bool utf16 = false)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/social-generation/jobs");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Headers.Add("Idempotency-Key", key);
        request.Content = CreateJsonContent(input, utf16);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendRetry(HttpClient client, Guid jobId, string key)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/generation/jobs/{jobId}/retry");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<ResearchSocialRetryQuoteDto> GetDedicatedRetryQuoteAsync(HttpClient client, Guid jobId)
    {
        using var response = await client.GetAsync($"/api/social-generation/jobs/{jobId}/retry-quote");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var quote = await response.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(quote);
        return quote!;
    }

    private static async Task<HttpResponseMessage> SendDedicatedRetry(
        HttpClient client,
        Guid jobId,
        string confirmationToken,
        string idempotencyKey,
        bool confirmed)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/social-generation/jobs/{jobId}/retry");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = JsonContent.Create(new { confirmationToken, confirmed });
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendOrdinaryGeneric(HttpClient client, Guid workspaceId)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/generation/jobs");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(new { workspaceId, jobType = GenerationJobTypes.SystemTest, inputJson = "{}" });
        return await client.SendAsync(request);
    }

    private static HttpContent CreateJsonContent<T>(T value, bool utf16) => utf16
        ? new StringContent(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.Unicode, "application/json")
        : JsonContent.Create(value);

    private static async Task<AuthResponse> Register(HttpClient client, string prefix)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(new
        {
            displayName = "Social Admission Controls Tester",
            email = $"{prefix}-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }
}
