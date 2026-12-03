using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Music;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public class ConfiguredGenerationStudioApiFactory(bool studiosEnabled, bool workerEnabled, string providerKey = "synthetic") : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => workerEnabled;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        var enabled = studiosEnabled ? "true" : "false";
        builder.UseSetting("ResearchGeneration:Enabled", enabled);
        builder.UseSetting("ResearchGeneration:EstimatedSearchStageUsd", "0.000001");
        builder.UseSetting("ResearchGeneration:EstimatedInputUsdPer1KTokens", "0.000001");
        builder.UseSetting("ResearchGeneration:EstimatedOutputUsdPer1KTokens", "0.000001");
        builder.UseSetting("SocialGeneration:Enabled", enabled);
        builder.UseSetting("VoiceGeneration:Enabled", enabled);
        builder.UseSetting("MusicGeneration:Enabled", enabled);
        builder.UseSetting("VoiceGeneration:ProviderKey", providerKey);
        builder.UseSetting("VoiceGeneration:PricingUsdPerMillionCharacters", "1000");
        builder.UseSetting("MusicGeneration:ProviderKey", providerKey);
        if (string.Equals(providerKey, "synthetic", StringComparison.OrdinalIgnoreCase))
            builder.UseSetting($"GenerationCostPricing:Providers:{providerKey}:MusicUsdPerSecond", "0.001");
        builder.UseSetting("Files:StorageProvider", "Local");
        builder.UseSetting("Files:LocalRootPath", Path.Combine(Path.GetTempPath(), $"taslim-studio-availability-{Guid.NewGuid():N}"));

        if (workerEnabled)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGenerationJobHandler>();
                services.RemoveAll<IGenerationBudgetService>();
                services.AddSingleton<GenerationStudioDispatchProbe>();
                services.AddSingleton<IGenerationJobHandler, GenerationStudioSyntheticHandler>();
                services.AddScoped<IGenerationBudgetService, GenerationStudioSyntheticBudget>();
            });
        }
    }
}

public sealed class DisabledGenerationStudioNoWorkerFactory() : ConfiguredGenerationStudioApiFactory(false, false)
{
    // Document is an enabled positive control alongside the four disabled studios.
    protected override bool DocumentEnabled => true;
}
public sealed class EnabledGenerationStudioNoWorkerFactory() : ConfiguredGenerationStudioApiFactory(true, false)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMusicGenerationProvider>();
            services.AddSingleton<IMusicGenerationProvider>(new QuoteAdmissionMusicProvider("synthetic"));
        });
    }
}
public sealed class DisabledGenerationStudioWorkerFactory() : ConfiguredGenerationStudioApiFactory(false, true) { }
public sealed class EnabledGenerationStudioWorkerFactory() : ConfiguredGenerationStudioApiFactory(true, true) { }
public sealed class EnabledVoiceMusicUnconfiguredFactory() : ConfiguredGenerationStudioApiFactory(true, false, "unconfigured") { }

public sealed class ProductionLikeGenerationStudioApiFactory() : ConfiguredGenerationStudioApiFactory(true, false)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("VoiceGeneration:Enabled", "false");
        builder.UseSetting("MusicGeneration:Enabled", "false");
        builder.UseSetting("VoiceGeneration:ProviderKey", "openai");
        builder.UseSetting("MusicGeneration:ProviderKey", "mubert");
    }
}

public sealed class GenerationStudioDisabledAdmissionTests : IClassFixture<DisabledGenerationStudioNoWorkerFactory>
{
    private readonly DisabledGenerationStudioNoWorkerFactory factory;

    public GenerationStudioDisabledAdmissionTests(DisabledGenerationStudioNoWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate)]
    [InlineData(GenerationJobTypes.SocialGenerate)]
    [InlineData(GenerationJobTypes.VoiceGenerate)]
    [InlineData(GenerationJobTypes.MusicGenerate)]
    public async Task Disabled_dedicated_and_generic_create_return_the_same_unavailable_policy_before_enqueue(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"module-disabled-create-{jobType}-{Guid.NewGuid():N}@example.com");
        var idempotencyKey = $"disabled-create-{Guid.NewGuid():N}";

        using var generic = await SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType,
            inputJson = "{}",
        }, idempotencyKey);
        using var dedicated = await SendWithCsrf(client, HttpMethod.Post, DedicatedRoute(jobType), DedicatedPayload(jobType, auth.PersonalWorkspace.Id), $"dedicated-{idempotencyKey}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, generic.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, dedicated.StatusCode);
        var genericError = await ReadError(generic);
        var dedicatedError = await ReadError(dedicated);
        Assert.Equal(ExpectedUnavailableCode(jobType), genericError.Code);
        Assert.Equal(genericError.Code, dedicatedError.Code);
        Assert.Equal(genericError.Message, dedicatedError.Message);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(job => job.CreatedByUserId == auth.User.Id));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(transaction => transaction.UserId == auth.User.Id));

        var service = scope.ServiceProvider.GetRequiredService<IGenerationJobService>();
        var serviceFailure = await Assert.ThrowsAsync<GenerationJobValidationException>(() => service.CreateAsync(auth.User.Id, new CreateGenerationJobRequest
        {
            WorkspaceId = auth.PersonalWorkspace.Id,
            JobType = jobType,
            InputJson = "{}",
        }));
        Assert.Equal(ExpectedUnavailableCode(jobType), serviceFailure.Code);
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(job => job.CreatedByUserId == auth.User.Id));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(transaction => transaction.UserId == auth.User.Id));
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate)]
    [InlineData(GenerationJobTypes.SocialGenerate)]
    [InlineData(GenerationJobTypes.VoiceGenerate)]
    [InlineData(GenerationJobTypes.MusicGenerate)]
    public async Task Disabled_retry_rejects_without_creating_a_child_or_consuming_the_key(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"module-disabled-retry-{jobType}-{Guid.NewGuid():N}@example.com");
        var sourceId = await SeedFailedSource(factory.Services, auth, jobType);
        var retryKey = $"disabled-retry-{Guid.NewGuid():N}";

        using var first = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{sourceId}/retry", null, retryKey);
        using var replay = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{sourceId}/retry", null, retryKey);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, replay.StatusCode);
        Assert.Equal(ExpectedUnavailableCode(jobType), (await ReadError(first)).Code);
        Assert.Equal(ExpectedUnavailableCode(jobType), (await ReadError(replay)).Code);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IGenerationJobService>();
        var serviceFailure = await Assert.ThrowsAsync<GenerationJobValidationException>(() => service.RetryAsync(auth.User.Id, sourceId, idempotencyKey: retryKey));
        Assert.Equal(ExpectedUnavailableCode(jobType), serviceFailure.Code);

        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await db.GenerationJobs.AsNoTracking().CountAsync(job => job.CreatedByUserId == auth.User.Id));
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(job => job.CreatedByUserId == auth.User.Id && job.IdempotencyKey == retryKey));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(transaction => transaction.UserId == auth.User.Id));
    }

    [Fact]
    public async Task Disabled_generic_create_and_retry_do_not_change_workspace_permission_responses()
    {
        using var ownerClient = factory.CreateClient();
        var owner = await Register(ownerClient, $"module-disabled-owner-{Guid.NewGuid():N}@example.com");
        using var otherClient = factory.CreateClient();
        var other = await Register(otherClient, $"module-disabled-other-{Guid.NewGuid():N}@example.com");
        var sourceId = await SeedFailedSource(factory.Services, owner, GenerationJobTypes.ResearchGenerate);

        using var create = await SendWithCsrf(otherClient, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = owner.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.ResearchGenerate,
            inputJson = "{}",
        }, $"unauthorized-create-{Guid.NewGuid():N}");
        using var socialCreate = await SendWithCsrf(otherClient, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = owner.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.SocialGenerate,
            inputJson = "{}",
        }, $"unauthorized-social-create-{Guid.NewGuid():N}");
        using var retry = await SendWithCsrf(otherClient, HttpMethod.Post, $"/api/generation/jobs/{sourceId}/retry", null, $"unauthorized-retry-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, socialCreate.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, retry.StatusCode);
    }

    [Theory]
    [InlineData(GenerationJobTypes.DocumentGenerate)]
    [InlineData(GenerationJobTypes.PresentationGenerate)]
    public async Task Studio_switches_do_not_block_other_supported_generic_job_types(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"non-studio-control-{jobType}-{Guid.NewGuid():N}@example.com");
        using var response = await SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType,
            inputJson = "{}",
        }, $"non-studio-control-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    internal static string DedicatedRoute(string jobType) => jobType switch
    {
        GenerationJobTypes.ResearchGenerate => "/api/research-generation/jobs",
        GenerationJobTypes.SocialGenerate => "/api/social-generation/jobs",
        GenerationJobTypes.VoiceGenerate => "/api/voice-generation/jobs",
        GenerationJobTypes.MusicGenerate => "/api/music-generation/jobs",
        _ => throw new ArgumentOutOfRangeException(nameof(jobType)),
    };

    internal static object DedicatedPayload(string jobType, Guid workspaceId) => jobType switch
    {
        GenerationJobTypes.ResearchGenerate => new { workspaceId, question = "A synthetic question for the availability policy.", depth = "standard", reportType = "research_report", language = "en", useWebSources = true, attachmentIds = Array.Empty<Guid>() },
        GenerationJobTypes.SocialGenerate => new { workspaceId, prompt = "Write a synthetic launch announcement.", socialType = "announcement", platform = "linkedin", tone = "professional", language = "en", includeHashtags = true, includeEmojis = false, generateVariants = true, assetIds = Array.Empty<Guid>(), attachmentIds = Array.Empty<Guid>() },
        GenerationJobTypes.VoiceGenerate => new { workspaceId, text = "Synthetic voice availability check.", language = "en", voiceStyle = "warm", speakingStyle = "clear", instructions = "Speak clearly." },
        GenerationJobTypes.MusicGenerate => new { workspaceId, description = "A synthetic ambient track.", purpose = "Availability fixture", genre = "cinematic", mood = "calm", durationSeconds = 60, vocalPreference = "instrumental", language = "auto" },
        _ => throw new ArgumentOutOfRangeException(nameof(jobType)),
    };

    internal static string GenericInputJson(string jobType, Guid workspaceId)
    {
        if (jobType == GenerationJobTypes.MusicGenerate) return MusicInputJson();
        if (!string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)) return "{}";
        var input = SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
        {
            WorkspaceId = workspaceId,
            Prompt = "Write a synthetic launch announcement for the availability check.",
            SocialType = "announcement",
            Platform = "linkedin",
            Tone = "professional",
            Language = "en",
            IncludeHashtags = true,
            GenerateVariants = true,
            AssetIds = Array.Empty<Guid>(),
            AttachmentIds = Array.Empty<Guid>(),
        });
        return SocialGenerationContractMapper.SerializeInput(input);
    }

    private static string ExpectedUnavailableCode(string jobType) => jobType switch
    {
        GenerationJobTypes.ResearchGenerate => GenerationJobErrorCodes.ResearchStudioUnavailable,
        GenerationJobTypes.SocialGenerate => GenerationJobErrorCodes.SocialStudioUnavailable,
        GenerationJobTypes.VoiceGenerate => GenerationJobErrorCodes.VoiceStudioUnavailable,
        GenerationJobTypes.MusicGenerate => GenerationJobErrorCodes.MusicStudioUnavailable,
        _ => throw new ArgumentOutOfRangeException(nameof(jobType)),
    };

    internal static async Task<AuthResponse> Register(HttpClient client, string email)
    {
        using var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Synthetic Studio Availability",
            email,
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    internal static async Task<Guid> SeedFailedSource(IServiceProvider services, AuthResponse auth, string jobType)
    {
        var sourceId = Guid.NewGuid();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = NewFailedJob(sourceId, auth.User.Id, auth.PersonalWorkspace.Id, jobType);
        if (string.Equals(jobType, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase))
        {
            source.InputJson = MusicInputJson();
            var estimate = new GenerationCostEstimate(true, 0.06m, UsageCurrencies.Usd,
                "studio-availability-synthetic-v1", DateTime.UtcNow, "synthetic-test-fixture-only", []);
            source.EstimatedProviderCostUsd = estimate.AmountUsd;
            source.EstimatedProviderCostKnown = true;
            source.CostEstimateJson = estimate.ToJson();
            db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(),
                GenerationJobId = source.Id,
                JobConcurrencyToken = source.ConcurrencyToken,
                AttemptNumber = 1,
                Capability = GenerationJobTypes.MusicGenerate,
                Provider = "synthetic",
                IdempotencyKey = $"synthetic:{source.Id:N}",
                FinalizationKey = $"synthetic-final:{source.Id:N}",
                Status = GenerationProviderAttemptStatus.NotDispatched,
                ResultClassification = "NotDispatched",
                FailureCode = "MUSIC_PROVIDER_NOT_DISPATCHED",
                SafeMetadataJson = "{\"musicDispatchProtocol\":\"durable_marker_v1\"}",
                StartedAt = source.CreatedAt.AddSeconds(-1),
                CompletedAt = source.FailedAt,
            });
        }
        db.GenerationJobs.Add(source);
        await db.SaveChangesAsync();
        return sourceId;
    }

    internal static async Task<Guid> SeedQuoteEligibleFailedSource(IServiceProvider services, AuthResponse auth, string jobType)
    {
        var sourceId = Guid.NewGuid();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = NewFailedJob(sourceId, auth.User.Id, auth.PersonalWorkspace.Id, jobType);
        if (string.Equals(jobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase))
            source.InputJson = ResearchSocialRetryAdmissionFactory.ValidResearchInputJson(auth.PersonalWorkspace.Id);
        db.GenerationJobs.Add(source);
        await db.SaveChangesAsync();

        var now = DateTime.UtcNow;
        db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = sourceId,
            JobConcurrencyToken = source.ConcurrencyToken,
            IdempotencyKey = $"generation:{sourceId:N}:not-dispatched-proof",
            Capability = jobType,
            AttemptNumber = 1,
            Provider = "synthetic",
            Status = GenerationProviderAttemptStatus.NotDispatched,
            ResultClassification = nameof(GenerationProviderAttemptStatus.NotDispatched),
            ActualProviderCostKnown = false,
            FinalizationKey = $"generation:{sourceId:N}:not-dispatched-proof",
            StartedAt = now.AddSeconds(-1),
            CompletedAt = now,
        });
        await db.SaveChangesAsync();

        var usage = scope.ServiceProvider.GetRequiredService<IGenerationJobUsageService>();
        var reservation = await usage.BeginAsync(source);
        await usage.FailAsync(reservation, source.ErrorCode!, new AiUsageMetadata(
            "system", $"{jobType}.not-dispatched", null, null, null, 0m, 0m, 0,
            "not_dispatched", false, Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual));
        return sourceId;
    }

    internal static string MusicInputJson() => JsonSerializer.Serialize(new MusicGenerationInput(
        "A synthetic ambient track for an availability test.",
        "Generation Studio availability control",
        "ambient",
        "calm",
        60,
        "instrumental",
        "auto",
        null,
        null,
        null));

    internal static GenerationJob NewFailedJob(Guid id, Guid userId, Guid workspaceId, string jobType) => new()
    {
        Id = id,
        WorkspaceId = workspaceId,
        CreatedByUserId = userId,
        JobType = jobType,
        Status = GenerationJobStatus.Failed,
        InputJson = "{}",
        ErrorCode = "synthetic_failure",
        ErrorMessage = "Synthetic source failure.",
        CreatedAt = DateTime.UtcNow.AddMinutes(-1),
        FailedAt = DateTime.UtcNow.AddSeconds(-30),
        ConcurrencyToken = Guid.NewGuid(),
    };

    internal static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload = null, string? idempotencyKey = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    private static async Task<(string Code, string Message)> ReadError(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("error").GetProperty("code").GetString()!, body.GetProperty("error").GetProperty("message").GetString()!);
    }
}

public sealed class GenerationStudioEnabledAdmissionTests : IClassFixture<EnabledGenerationStudioNoWorkerFactory>
{
    private readonly EnabledGenerationStudioNoWorkerFactory factory;

    public GenerationStudioEnabledAdmissionTests(EnabledGenerationStudioNoWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Theory]
    [InlineData(GenerationJobTypes.VoiceGenerate)]
    [InlineData(GenerationJobTypes.MusicGenerate)]
    public async Task Enabled_non_research_social_generic_create_and_retry_remain_available(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"module-enabled-{jobType}-{Guid.NewGuid():N}@example.com");
        var createKey = $"enabled-create-{Guid.NewGuid():N}";
        using var create = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType,
            inputJson = GenerationStudioDisabledAdmissionTests.GenericInputJson(jobType, auth.PersonalWorkspace.Id),
        }, createKey);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var queued = (await create.Content.ReadFromJsonAsync<GenerationJobDto>())!;
        Assert.Equal("Queued", queued.Status);

        var sourceId = await GenerationStudioDisabledAdmissionTests.SeedFailedSource(factory.Services, auth, jobType);
        var retryKey = $"enabled-retry-{Guid.NewGuid():N}";
        using var retry = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{sourceId}/retry", null, retryKey);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        var retried = (await retry.Content.ReadFromJsonAsync<GenerationJobDto>())!;
        Assert.Equal("Queued", retried.Status);
        Assert.Equal(sourceId, retried.RetryOfJobId);
        Assert.Equal(1, retried.RetryCount);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.True(await db.GenerationJobs.AsNoTracking().AnyAsync(job => job.Id == queued.Id && job.IdempotencyKey == createKey));
        Assert.True(await db.GenerationJobs.AsNoTracking().AnyAsync(job => job.Id == retried.Id && job.IdempotencyKey == retryKey));
        var usageTransactions = await db.UsageTransactions.AsNoTracking()
            .Where(transaction => transaction.GenerationJobId == queued.Id || transaction.GenerationJobId == retried.Id)
            .ToListAsync();
        Assert.Equal(2, usageTransactions.Count);
        Assert.All(usageTransactions, transaction => Assert.Equal(0m, transaction.ChargedAmount));
        if (jobType == GenerationJobTypes.MusicGenerate)
        {
            Assert.All(usageTransactions, transaction => Assert.Equal(0.06m, transaction.EstimatedProviderCostUsd));
            var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == sourceId);
            Assert.Equal(GenerationProviderAttemptStatus.NotDispatched, attempt.Status);
            Assert.True(GenerationJobWorker.IsSafeMusicRetryEvidence(attempt));
        }
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate)]
    [InlineData(GenerationJobTypes.SocialGenerate)]
    public async Task Enabled_research_social_generic_retry_requires_the_dedicated_confirmation_route(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"module-retry-fenced-{jobType}-{Guid.NewGuid():N}@example.com");
        var sourceId = await GenerationStudioDisabledAdmissionTests.SeedQuoteEligibleFailedSource(factory.Services, auth, jobType);
        using var retry = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(
            client, HttpMethod.Post, $"/api/generation/jobs/{sourceId}/retry", null, $"fenced-retry-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        var body = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ResearchSocialRetryAdmissionService.DedicatedRetryRouteRequiredCode,
            body.GetProperty("error").GetProperty("code").GetString());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(job => job.RetryOfJobId == sourceId));
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate)]
    [InlineData(GenerationJobTypes.SocialGenerate)]
    [InlineData(GenerationJobTypes.VoiceGenerate)]
    [InlineData(GenerationJobTypes.MusicGenerate)]
    public async Task Enabled_dedicated_route_remains_available_with_configured_provider_readiness(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"dedicated-enabled-{jobType}-{Guid.NewGuid():N}@example.com");
        using var response = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(
            client,
            HttpMethod.Post,
            GenerationStudioDisabledAdmissionTests.DedicatedRoute(jobType),
            GenerationStudioDisabledAdmissionTests.DedicatedPayload(jobType, auth.PersonalWorkspace.Id),
            $"dedicated-enabled-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<TaslimDbContext>().GenerationJobs.AsNoTracking()
            .AnyAsync(job => job.CreatedByUserId == auth.User.Id && job.JobType == jobType));
    }
}

public sealed class GenerationStudioProviderReadinessTests : IClassFixture<EnabledVoiceMusicUnconfiguredFactory>
{
    private readonly EnabledVoiceMusicUnconfiguredFactory factory;

    public GenerationStudioProviderReadinessTests(EnabledVoiceMusicUnconfiguredFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Theory]
    [InlineData(GenerationJobTypes.VoiceGenerate)]
    [InlineData(GenerationJobTypes.MusicGenerate)]
    public async Task Voice_and_music_require_the_same_configured_provider_key_on_dedicated_and_generic_routes(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"module-provider-missing-{jobType}-{Guid.NewGuid():N}@example.com");
        using var generic = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType,
            inputJson = "{}",
        }, $"provider-missing-{Guid.NewGuid():N}");
        using var dedicated = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(client, HttpMethod.Post,
            jobType == GenerationJobTypes.VoiceGenerate ? "/api/voice-generation/jobs" : "/api/music-generation/jobs",
            GenerationStudioDisabledAdmissionTests.DedicatedPayload(jobType, auth.PersonalWorkspace.Id), $"dedicated-provider-missing-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, generic.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, dedicated.StatusCode);
        var genericBody = await generic.Content.ReadFromJsonAsync<JsonElement>();
        var dedicatedBody = await dedicated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ExpectedCode(jobType), genericBody.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(genericBody.GetProperty("error").GetProperty("code").GetString(), dedicatedBody.GetProperty("error").GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(job => job.CreatedByUserId == auth.User.Id));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(transaction => transaction.UserId == auth.User.Id));
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate)]
    [InlineData(GenerationJobTypes.SocialGenerate)]
    public async Task Enabled_research_and_social_remain_admissible_without_a_voice_or_music_provider_key(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"enabled-other-module-{jobType}-{Guid.NewGuid():N}@example.com");
        using var response = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType,
            inputJson = GenerationStudioDisabledAdmissionTests.GenericInputJson(jobType, auth.PersonalWorkspace.Id),
        }, $"enabled-other-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static string ExpectedCode(string jobType) => jobType == GenerationJobTypes.VoiceGenerate
        ? GenerationJobErrorCodes.VoiceStudioUnavailable
        : GenerationJobErrorCodes.MusicStudioUnavailable;
}

public sealed class GenerationStudioProductionPolicyParityTests : IClassFixture<ProductionLikeGenerationStudioApiFactory>
{
    private readonly ProductionLikeGenerationStudioApiFactory factory;

    public GenerationStudioProductionPolicyParityTests(ProductionLikeGenerationStudioApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate)]
    [InlineData(GenerationJobTypes.SocialGenerate)]
    [InlineData(GenerationJobTypes.VoiceGenerate)]
    [InlineData(GenerationJobTypes.MusicGenerate)]
    public async Task Production_like_switches_match_between_generic_and_dedicated_routes(string jobType)
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"production-policy-{jobType}-{Guid.NewGuid():N}@example.com");
        using var generic = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType,
            inputJson = GenerationStudioDisabledAdmissionTests.GenericInputJson(jobType, auth.PersonalWorkspace.Id),
        }, $"production-generic-{Guid.NewGuid():N}");
        using var dedicated = await GenerationStudioDisabledAdmissionTests.SendWithCsrf(
            client,
            HttpMethod.Post,
            GenerationStudioDisabledAdmissionTests.DedicatedRoute(jobType),
            GenerationStudioDisabledAdmissionTests.DedicatedPayload(jobType, auth.PersonalWorkspace.Id),
            $"production-dedicated-{Guid.NewGuid():N}");

        var enabled = jobType is GenerationJobTypes.ResearchGenerate or GenerationJobTypes.SocialGenerate;
        Assert.Equal(enabled ? HttpStatusCode.Created : HttpStatusCode.ServiceUnavailable, generic.StatusCode);
        Assert.Equal(enabled ? HttpStatusCode.Accepted : HttpStatusCode.ServiceUnavailable, dedicated.StatusCode);
        if (!enabled)
        {
            var genericBody = await generic.Content.ReadFromJsonAsync<JsonElement>();
            var dedicatedBody = await dedicated.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(ExpectedUnavailableCode(jobType), genericBody.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(genericBody.GetProperty("error").GetProperty("code").GetString(), dedicatedBody.GetProperty("error").GetProperty("code").GetString());
        }
        using var scope = factory.Services.CreateScope();
        var jobs = await scope.ServiceProvider.GetRequiredService<TaslimDbContext>().GenerationJobs.AsNoTracking()
            .Where(job => job.CreatedByUserId == auth.User.Id).ToListAsync();
        Assert.Equal(enabled ? 2 : 0, jobs.Count);
    }

    private static string ExpectedUnavailableCode(string jobType) => jobType switch
    {
        GenerationJobTypes.VoiceGenerate => GenerationJobErrorCodes.VoiceStudioUnavailable,
        GenerationJobTypes.MusicGenerate => GenerationJobErrorCodes.MusicStudioUnavailable,
        _ => throw new ArgumentOutOfRangeException(nameof(jobType)),
    };
}

public sealed class GenerationStudioDisabledWorkerTests : IClassFixture<DisabledGenerationStudioWorkerFactory>
{
    private readonly DisabledGenerationStudioWorkerFactory factory;

    public GenerationStudioDisabledWorkerTests(DisabledGenerationStudioWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Disabled_queued_and_recovered_jobs_fail_before_budget_handler_or_synthetic_provider_dispatch()
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"module-disabled-worker-{Guid.NewGuid():N}@example.com");
        var jobIds = new List<(string JobType, Guid Id)>();
        var uncertainMusicWithoutAttempt = new HashSet<Guid>();
        var now = DateTime.UtcNow;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            foreach (var jobType in ModuleTypes())
            {
                var queuedId = Guid.NewGuid();
                var expiredId = Guid.NewGuid();
                var queuedJob = NewQueuedJob(queuedId, auth, jobType, now);
                var expiredJob = NewExpiredRunningJob(expiredId, auth, jobType, now.AddMilliseconds(1));
                if (jobType == GenerationJobTypes.MusicGenerate)
                {
                    // No attempt after a lost Music lease is uncertainty, not proof of no dispatch.
                    // Seed the same durable reservation normal admission creates, then ensure both
                    // the queued and recovered disabled jobs retain it without attempt evidence.
                    var estimate = new GenerationCostEstimate(true, 0.06m, UsageCurrencies.Usd,
                        "studio-availability-synthetic-v1", now, "synthetic-test-fixture-only", []);
                    queuedJob.EstimatedProviderCostUsd = estimate.AmountUsd;
                    queuedJob.EstimatedProviderCostKnown = true;
                    queuedJob.CostEstimateJson = estimate.ToJson();
                    expiredJob.EstimatedProviderCostUsd = 0.06m;
                    expiredJob.EstimatedProviderCostKnown = true;
                    expiredJob.CostEstimateJson = estimate.ToJson();
                    db.UsageTransactions.Add(NewPendingMusicReservation(queuedJob, auth, estimate));
                    db.UsageTransactions.Add(NewPendingMusicReservation(expiredJob, auth, estimate));
                    uncertainMusicWithoutAttempt.Add(expiredId);
                }
                db.GenerationJobs.Add(queuedJob);
                db.GenerationJobs.Add(expiredJob);
                jobIds.Add((jobType, queuedId));
                jobIds.Add((jobType, expiredId));
            }
            await db.SaveChangesAsync();
        }

        foreach (var (jobType, id) in jobIds)
        {
            var terminal = await WaitForTerminal(client, id);
            Assert.Equal("Failed", terminal.Status);
            var expectedCode = uncertainMusicWithoutAttempt.Contains(id)
                ? GenerationJobErrorCodes.MusicProviderSubmissionUnconfirmed
                : ExpectedUnavailableCode(jobType);
            Assert.Equal(expectedCode, terminal.ErrorCode);
        }

        var probe = factory.Services.GetRequiredService<GenerationStudioDispatchProbe>();
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        foreach (var (jobType, id) in jobIds)
        {
            Assert.Equal(new StudioDispatchCounts(0, 0, 0), probe.Snapshot(id));
            var usage = await verifyDb.UsageTransactions.AsNoTracking().SingleAsync(transaction => transaction.GenerationJobId == id);
            Assert.Equal(jobType == GenerationJobTypes.MusicGenerate ? UsageTransactionStatus.Pending : UsageTransactionStatus.Failed, usage.Status);
            Assert.Equal(0m, usage.ChargedAmount);
            if (jobType == GenerationJobTypes.MusicGenerate)
            {
                Assert.Equal(0.06m, usage.EstimatedProviderCostUsd);
                Assert.False(usage.ProviderCostKnown);
                Assert.Equal(0m, usage.ProviderCostUsd);
                var expectedHoldCode = uncertainMusicWithoutAttempt.Contains(id)
                    ? GenerationJobErrorCodes.MusicProviderSubmissionUnconfirmed
                    : GenerationJobErrorCodes.ProviderSpendReceiptRequired;
                Assert.Equal(expectedHoldCode, usage.FailureCode);
            }
            Assert.False(await verifyDb.GenerationProviderAttempts.AsNoTracking().AnyAsync(attempt => attempt.GenerationJobId == id));
        }
    }

    [Theory]
    [InlineData("taslim:dispatch-pending")]
    [InlineData(null)]
    public async Task Disabled_music_recovery_preserves_uncertain_provider_submission(string? providerExecutionId)
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"music-disabled-recovery-{Guid.NewGuid():N}@example.com");
        var job = NewExpiredRunningJob(Guid.NewGuid(), auth, GenerationJobTypes.MusicGenerate, DateTime.UtcNow);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.GenerationJobs.Add(job);
            db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(),
                GenerationJobId = job.Id,
                JobConcurrencyToken = job.ConcurrencyToken,
                AttemptNumber = 1,
                Capability = GenerationJobTypes.MusicGenerate,
                Provider = "synthetic",
                ProviderExecutionId = providerExecutionId,
                IdempotencyKey = $"music:{job.Id:N}",
                FinalizationKey = $"music-final:{job.Id:N}",
                Status = GenerationProviderAttemptStatus.Started,
                StartedAt = DateTime.UtcNow.AddMinutes(-1),
            });
            await db.SaveChangesAsync();
        }

        var terminal = await WaitForTerminal(client, job.Id);
        Assert.Equal("Failed", terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.MusicProviderSubmissionUnconfirmed, terminal.ErrorCode);
        Assert.Equal(new StudioDispatchCounts(0, 0, 0), factory.Services.GetRequiredService<GenerationStudioDispatchProbe>().Snapshot(job.Id));

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await verifyDb.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == job.Id);
        Assert.False(usage.ProviderCostKnown);
        Assert.Equal(0m, usage.ChargedAmount);
    }

    private static IEnumerable<string> ModuleTypes() =>
    [
        GenerationJobTypes.ResearchGenerate,
        GenerationJobTypes.SocialGenerate,
        GenerationJobTypes.VoiceGenerate,
        GenerationJobTypes.MusicGenerate,
    ];

    private static UsageTransaction NewPendingMusicReservation(
        GenerationJob job,
        AuthResponse auth,
        GenerationCostEstimate estimate) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = job.WorkspaceId,
        UserId = auth.User.Id,
        ProjectId = job.ProjectId,
        GenerationJobId = job.Id,
        RequestId = $"generation:{job.Id:N}",
        Feature = UsageFeature.Music,
        Provider = "pending",
        Model = "pending",
        Status = UsageTransactionStatus.Pending,
        EstimatedProviderCostUsd = estimate.AmountUsd,
        CostEstimateJson = estimate.ToJson(),
        ProviderCostUsd = 0m,
        ProviderCostKnown = false,
        ChargedAmount = 0m,
        ReversedAmount = 0m,
        IsBillable = false,
        Currency = UsageCurrencies.Usd,
        CreatedAt = job.CreatedAt,
        ReservedAt = job.CreatedAt,
    };

    internal static GenerationJob NewQueuedJob(Guid id, AuthResponse auth, string jobType, DateTime queuedAt) => new()
    {
        Id = id,
        WorkspaceId = auth.PersonalWorkspace.Id,
        CreatedByUserId = auth.User.Id,
        JobType = jobType,
        Status = GenerationJobStatus.Queued,
        InputJson = "{}",
        CreatedAt = queuedAt,
        QueuedAt = queuedAt,
        RequestId = $"generation:{id:N}",
    };

    private static GenerationJob NewExpiredRunningJob(Guid id, AuthResponse auth, string jobType, DateTime createdAt) => new()
    {
        Id = id,
        WorkspaceId = auth.PersonalWorkspace.Id,
        CreatedByUserId = auth.User.Id,
        JobType = jobType,
        Status = GenerationJobStatus.Running,
        InputJson = "{}",
        CreatedAt = createdAt,
        StartedAt = createdAt,
        ClaimExpiresAt = DateTime.UtcNow.AddMinutes(-1),
        ConcurrencyToken = Guid.NewGuid(),
        RequestId = $"generation:{id:N}",
    };

    private static string ExpectedUnavailableCode(string jobType) => jobType switch
    {
        GenerationJobTypes.ResearchGenerate => GenerationJobErrorCodes.ResearchStudioUnavailable,
        GenerationJobTypes.SocialGenerate => GenerationJobErrorCodes.SocialStudioUnavailable,
        GenerationJobTypes.VoiceGenerate => GenerationJobErrorCodes.VoiceStudioUnavailable,
        GenerationJobTypes.MusicGenerate => GenerationJobErrorCodes.MusicStudioUnavailable,
        _ => throw new ArgumentOutOfRangeException(nameof(jobType)),
    };

    private static async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 240; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
            Assert.NotNull(job);
            if (job!.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Synthetic job {id} did not reach a terminal state.");
    }
}

public sealed class GenerationStudioEnabledWorkerTests : IClassFixture<EnabledGenerationStudioWorkerFactory>
{
    private readonly EnabledGenerationStudioWorkerFactory factory;

    public GenerationStudioEnabledWorkerTests(EnabledGenerationStudioWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Enabled_queued_jobs_reach_the_synthetic_handler_and_publish_controls_successfully()
    {
        using var client = factory.CreateClient();
        var auth = await GenerationStudioDisabledAdmissionTests.Register(client, $"module-enabled-worker-{Guid.NewGuid():N}@example.com");
        var jobIds = new List<(string JobType, Guid Id)>();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            // Music uses its bound provider and durable submission-evidence tests, not this
            // generic synthetic handler, which cannot prove a paid submission was marked.
            foreach (var jobType in new[] { GenerationJobTypes.ResearchGenerate, GenerationJobTypes.SocialGenerate, GenerationJobTypes.VoiceGenerate })
            {
                var id = Guid.NewGuid();
                db.GenerationJobs.Add(GenerationStudioDisabledWorkerTests.NewQueuedJob(id, auth, jobType, DateTime.UtcNow));
                jobIds.Add((jobType, id));
            }
            await db.SaveChangesAsync();
        }

        foreach (var (jobType, id) in jobIds)
        {
            var terminal = await WaitForTerminal(client, id);
            Assert.Equal("Succeeded", terminal.Status);
            Assert.Null(terminal.ErrorCode);
            Assert.Contains("synthetic", terminal.ResultJson, StringComparison.OrdinalIgnoreCase);
            var counts = factory.Services.GetRequiredService<GenerationStudioDispatchProbe>().Snapshot(id);
            Assert.Equal(new StudioDispatchCounts(1, 1, 1), counts);
        }

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        foreach (var (jobType, id) in jobIds)
        {
            var usage = await verifyDb.UsageTransactions.AsNoTracking().SingleAsync(transaction => transaction.GenerationJobId == id);
            Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
            Assert.Equal(0m, usage.ChargedAmount);
            Assert.False(usage.IsBillable);
            Assert.False(usage.ProviderCostKnown);
            Assert.Equal(0m, usage.ProviderCostUsd);
            Assert.Null(usage.ActualRecordedAt);
            Assert.Null(usage.CompletedAt);
            Assert.True(await verifyDb.Assets.AsNoTracking().AnyAsync(asset => asset.SourceGenerationJobId == id));
            var storedAttempts = await verifyDb.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == id).ToListAsync();
            if (jobType is GenerationJobTypes.ResearchGenerate or GenerationJobTypes.SocialGenerate)
            {
                // The first synthetic handler run may publish without a verifier, but
                // its durable exposure remains held and the attempt is not represented
                // as settled until authenticated provider proof is available.
                var storedAttempt = Assert.Single(storedAttempts);
                Assert.Equal(GenerationProviderAttemptStatus.SpendPending, storedAttempt.Status);
                Assert.False(storedAttempt.ActualProviderCostKnown);
                Assert.False(storedAttempt.ProviderSpendReceiptVerified);
            }
            else
            {
                Assert.Empty(storedAttempts);
            }
        }

        var researchSocialIds = jobIds
            .Where(job => job.JobType == GenerationJobTypes.ResearchGenerate || job.JobType == GenerationJobTypes.SocialGenerate)
            .Select(job => job.Id)
            .ToArray();
        var attempts = await verifyDb.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => researchSocialIds.Contains(attempt.GenerationJobId))
            .OrderBy(attempt => attempt.GenerationJobId)
            .ToListAsync();
        Assert.Equal(researchSocialIds.OrderBy(id => id), attempts.Select(attempt => attempt.GenerationJobId));
        Assert.All(attempts, attempt => Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status));
    }

    private static async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 240; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
            Assert.NotNull(job);
            if (job!.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Synthetic job {id} did not reach a terminal state.");
    }
}

public sealed record StudioDispatchCounts(int HandlerCalls, int BudgetBeginCalls, int ProviderCalls);

public sealed class GenerationStudioDispatchProbe
{
    private readonly ConcurrentDictionary<Guid, int> handlers = new();
    private readonly ConcurrentDictionary<Guid, int> budgets = new();
    private readonly ConcurrentDictionary<Guid, int> providers = new();

    public void RecordHandler(Guid id) => handlers.AddOrUpdate(id, 1, (_, count) => count + 1);
    public void RecordBudget(Guid id) => budgets.AddOrUpdate(id, 1, (_, count) => count + 1);
    public void RecordProvider(Guid id) => providers.AddOrUpdate(id, 1, (_, count) => count + 1);
    public StudioDispatchCounts Snapshot(Guid id) => new(handlers.GetValueOrDefault(id), budgets.GetValueOrDefault(id), providers.GetValueOrDefault(id));
}

public sealed class GenerationStudioSyntheticHandler(GenerationStudioDispatchProbe probe) : IGenerationJobHandler
{
    public bool CanHandle(string jobType) => ModuleTypes().Contains(jobType, StringComparer.OrdinalIgnoreCase);

    public Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        probe.RecordHandler(job.Id);
        probe.RecordProvider(job.Id);
        progress.Report(100);
        const string resultJson = "{\"synthetic\":true}";
        var metadata = JsonSerializer.Serialize(new { synthetic = true });
        var artifact = new GeneratedFileArtifact("synthetic-generation-result.json", "application/json", Encoding.UTF8.GetBytes(resultJson));
        var asset = new GeneratedAssetDescriptor("Synthetic generation result", "Provider-free availability test output.", AssetTypes.File, metadata);
        return Task.FromResult(new GenerationHandlerResult(
            resultJson,
            [new GenerationHandlerOutput(GenerationJobOutputTypes.StoredFile, null, metadata, artifact, asset)],
            new AiUsageMetadata("synthetic", "studio-availability-test", null, null, null, 0m, 0m, 0, "completed", true)));
    }

    private static string[] ModuleTypes() =>
    [
        GenerationJobTypes.ResearchGenerate,
        GenerationJobTypes.SocialGenerate,
        GenerationJobTypes.VoiceGenerate,
    ];
}

public sealed class GenerationStudioSyntheticBudget(TaslimDbContext db, GenerationStudioDispatchProbe probe) : IGenerationBudgetService
{
    public async Task<GenerationProviderAttempt> BeginAttemptAsync(GenerationJob job, string provider, string? model, GenerationCostEstimate estimate, CancellationToken cancellationToken = default)
    {
        probe.RecordBudget(job.Id);
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = job.Id,
            JobConcurrencyToken = job.ConcurrencyToken,
            IdempotencyKey = $"synthetic:{job.Id:N}",
            Capability = job.JobType,
            AttemptNumber = 1,
            Provider = "synthetic",
            Model = model,
            Status = GenerationProviderAttemptStatus.Started,
            ResultClassification = "Started",
            EstimatedProviderCostUsd = estimate.AmountUsd,
            EstimatedProviderCostKnown = estimate.IsKnown && estimate.AmountUsd.HasValue,
            CostEstimateJson = estimate.ToJson(),
            PricingVersion = estimate.PricingVersion,
            Currency = estimate.Currency,
            FinalizationKey = $"synthetic:{job.Id:N}",
            StartedAt = DateTime.UtcNow,
        };
        if (job.JobType == GenerationJobTypes.ResearchGenerate || job.JobType == GenerationJobTypes.SocialGenerate)
        {
            // #1244's Research/Social success path finalizes a durable row under the claim token.
            db.GenerationProviderAttempts.Add(attempt);
            await db.SaveChangesAsync(cancellationToken);
        }
        return attempt;
    }

    public async Task CompleteAttemptAsync(GenerationProviderAttempt attempt, decimal? actualProviderCostUsd, bool actualCostKnown, GenerationProviderAttemptStatus status, string? failureCode = null, CancellationToken cancellationToken = default)
    {
        var actualCost = actualCostKnown ? actualProviderCostUsd : null;
        var costKnown = actualCostKnown && actualProviderCostUsd.HasValue;
        var preserveReceiptOnUnknownCancellation = status == GenerationProviderAttemptStatus.Cancelled && !actualCostKnown;
        var rateLimited = failureCode?.Contains("RATE_LIMIT", StringComparison.OrdinalIgnoreCase) == true;
        var timedOut = failureCode?.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase) == true
            || failureCode?.Contains("TIMED_OUT", StringComparison.OrdinalIgnoreCase) == true;
        var qualityControlRejected = failureCode?.Contains("QUALITY", StringComparison.OrdinalIgnoreCase) == true
            || failureCode?.Contains("OUTPUT_INVALID", StringComparison.OrdinalIgnoreCase) == true
            || failureCode?.Contains("CITATION_VALIDATION", StringComparison.OrdinalIgnoreCase) == true;
        var completedAt = DateTime.UtcNow;
        var updated = await db.GenerationProviderAttempts
            .Where(item => item.Id == attempt.Id && item.Status == GenerationProviderAttemptStatus.Started)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, status)
                .SetProperty(item => item.EstimatedProviderCostUsd,
                    item => status == GenerationProviderAttemptStatus.NotDispatched ? null : item.EstimatedProviderCostUsd)
                .SetProperty(item => item.EstimatedProviderCostKnown,
                    item => status == GenerationProviderAttemptStatus.NotDispatched ? false : item.EstimatedProviderCostKnown)
                .SetProperty(item => item.ActualProviderCostUsd,
                    item => preserveReceiptOnUnknownCancellation ? item.ActualProviderCostUsd : actualCost)
                .SetProperty(item => item.ActualProviderCostKnown,
                    item => preserveReceiptOnUnknownCancellation ? item.ActualProviderCostKnown : costKnown)
                .SetProperty(item => item.FailureCode, failureCode)
                .SetProperty(item => item.ResultClassification, status.ToString())
                .SetProperty(item => item.RateLimited, rateLimited)
                .SetProperty(item => item.TimedOut, timedOut)
                .SetProperty(item => item.QualityControlRejected, qualityControlRejected)
                .SetProperty(item => item.CompletedAt, completedAt), cancellationToken);

        var entry = db.Entry(attempt);
        if (updated != 1)
        {
            if (entry.State != EntityState.Detached) await entry.ReloadAsync(cancellationToken);
            return;
        }

        attempt.Status = status;
        if (status == GenerationProviderAttemptStatus.NotDispatched)
        {
            attempt.EstimatedProviderCostUsd = null;
            attempt.EstimatedProviderCostKnown = false;
        }
        if (!preserveReceiptOnUnknownCancellation)
        {
            attempt.ActualProviderCostUsd = actualCost;
            attempt.ActualProviderCostKnown = costKnown;
        }
        attempt.FailureCode = failureCode;
        attempt.ResultClassification = status.ToString();
        attempt.RateLimited = rateLimited;
        attempt.TimedOut = timedOut;
        attempt.QualityControlRejected = qualityControlRejected;
        attempt.CompletedAt = completedAt;
        entry.OriginalValues.SetValues(entry.CurrentValues);
    }
}
