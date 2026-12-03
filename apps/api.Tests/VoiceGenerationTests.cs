using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Taslim.Api.Voice;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class VoiceGenerationApiFactory : GenerationJobsApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("VoiceGeneration:Enabled", "true");
        builder.UseSetting("VoiceGeneration:ProviderKey", "test");
        builder.UseSetting("VoiceGeneration:Model", "voice-test-model");
        builder.UseSetting("VoiceGeneration:PricingUsdPerMillionCharacters", "1000");
        builder.ConfigureServices(services => services.AddSingleton<IVoiceGenerationProvider, DeterministicVoiceProvider>());
    }
}

internal sealed class VoiceBlockingApiFactory(bool pauseBeforeAttempt) : GenerationJobsApiFactory
{
    public BlockingVoiceProvider Provider { get; } = new();
    public TaskCompletionSource BeforeAttemptEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ResumeBeforeAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource AttemptScopeFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("VoiceGeneration:Enabled", "true");
        builder.UseSetting("VoiceGeneration:ProviderKey", "blocking");
        builder.UseSetting("VoiceGeneration:Model", "voice-test-model");
        builder.UseSetting("VoiceGeneration:PricingUsdPerMillionCharacters", "1000");
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IVoiceGenerationProvider>(Provider);
            if (!pauseBeforeAttempt) return;
            var handler = services.Single(service => service.ServiceType == typeof(IGenerationJobHandler)
                && service.ImplementationType == typeof(VoiceGenerationJobHandler));
            services.Remove(handler);
            services.AddScoped<IGenerationJobHandler>(_ => new VoiceAttemptGate(this));
        });
    }
}

internal sealed class VoiceAttemptGate(VoiceBlockingApiFactory factory) : IGenerationJobHandler, IDisposable
{
    private bool observedClaim;

    public bool CanHandle(string jobType) => jobType == GenerationJobTypes.VoiceGenerate;

    public string ProviderKeyForAttempt(GenerationJob job)
    {
        observedClaim = true;
        factory.BeforeAttemptEntered.TrySetResult();
        factory.ResumeBeforeAttempt.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        return "blocking";
    }

    public void Dispose()
    {
        if (observedClaim) factory.AttemptScopeFinished.TrySetResult();
    }

    public Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A job cancelled before the attempt must never execute.");
}

public sealed class VoiceNoPricingApiFactory : GenerationJobsApiFactory
{
    public RecordingVoiceProvider Provider { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("VoiceGeneration:Enabled", "true");
        builder.UseSetting("VoiceGeneration:ProviderKey", RecordingVoiceProvider.ProviderKey);
        builder.UseSetting("VoiceGeneration:Model", "voice-no-price-model");
        builder.ConfigureServices(services => services.AddSingleton<IVoiceGenerationProvider>(Provider));
    }
}

public sealed class VoiceUnavailableApiFactory : GenerationJobsApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("VoiceGeneration:Enabled", "true");
        builder.UseSetting("VoiceGeneration:ProviderKey", "unconfigured");
        builder.UseSetting("VoiceGeneration:Model", "unconfigured");
    }
}

public sealed class VoiceGenerationTests : IClassFixture<VoiceGenerationApiFactory>
{
    private readonly VoiceGenerationApiFactory factory;

    public VoiceGenerationTests(VoiceGenerationApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Successful_voice_job_publishes_private_project_audio_asset_activity_and_zero_customer_charge()
    {
        using var owner = factory.CreateClient();
        var auth = await Register(owner, "Voice Owner", "ar");
        var project = await CreateProject(owner, auth.PersonalWorkspace.Id, "Narration Project");
        var create = await SendWithCsrf(owner, HttpMethod.Post, "/api/voice-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            projectId = project.Id,
            title = "Welcome narration",
            text = "مرحبا بكم في تسليم",
            language = "ar",
            voiceStyle = "warm",
            speakingStyle = "clear",
            instructions = "Speak clearly.",
        });
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var created = (await create.Content.ReadFromJsonAsync<CreateVoiceGenerationResponse>())!;
        var completed = await WaitForTerminal(owner, created.Job.Id);
        Assert.Equal("Succeeded", completed.Status);
        Assert.Single(completed.Outputs);

        using var result = JsonDocument.Parse(completed.ResultJson!);
        var assetId = result.RootElement.GetProperty("assetId").GetGuid();
        Assert.Equal("audio", result.RootElement.GetProperty("assetType").GetString());
        Assert.DoesNotContain("openai", completed.ResultJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("provider", completed.ResultJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("voice-test-model", completed.ResultJson!, StringComparison.OrdinalIgnoreCase);

        var assets = await owner.GetFromJsonAsync<AssetListDto>($"/api/assets?workspaceId={auth.PersonalWorkspace.Id}&projectId={project.Id}&assetType=audio&status=Active");
        var asset = Assert.Single(assets!.Items);
        Assert.Equal(assetId, asset.Id);
        Assert.Equal(project.Id, asset.ProjectId);
        Assert.Equal("audio", asset.AssetType);
        Assert.Equal("audio/mpeg", asset.MimeType);

        var inline = await owner.GetAsync($"/api/assets/{asset.Id}/download?inline=true");
        Assert.Equal(HttpStatusCode.OK, inline.StatusCode);
        Assert.Equal("audio/mpeg", inline.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFB, 0x90, 0x64 }, await inline.Content.ReadAsByteArrayAsync());
        var download = await owner.GetAsync($"/api/assets/{asset.Id}/download");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Contains("attachment", download.Content.Headers.ContentDisposition?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var activity = await owner.GetFromJsonAsync<ActivityListDto>($"/api/activity?workspaceId={auth.PersonalWorkspace.Id}&jobType=voice.generate");
        var item = Assert.Single(activity!.Items);
        Assert.Equal("voice", item.JobType);
        Assert.Equal("Completed", item.Status);
        Assert.Equal(asset.Id, item.AssetId);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var stored = await db.Assets.AsNoTracking().Include(item => item.StoredFile).SingleAsync(item => item.Id == asset.Id);
        Assert.Equal(StoredFileStatus.Ready, stored.StoredFile!.Status);
        Assert.Equal(project.Id, stored.StoredFile.ProjectId);
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == created.Job.Id);
        Assert.Equal(UsageFeature.Voice, usage.Feature);
        var expectedQuote = VoiceGenerationCostEstimator.Estimate(
            "مرحبا بكم في تسليم".Length,
            new VoiceGenerationOptions { PricingUsdPerMillionCharacters = 1000m });
        var storedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id);
        Assert.Equal(expectedQuote.AmountUsd, storedJob.EstimatedProviderCostUsd);
        Assert.True(storedJob.EstimatedProviderCostKnown);
        Assert.Contains("VoiceGeneration:PricingUsdPerMillionCharacters", storedJob.CostEstimateJson);
        Assert.Equal(expectedQuote.AmountUsd, usage.EstimatedProviderCostUsd);
        var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == created.Job.Id).ToArrayAsync());
        Assert.Equal("test", attempt.Provider);
        Assert.Equal("voice-test-model", attempt.Model);
        Assert.Equal(expectedQuote.AmountUsd, attempt.EstimatedProviderCostUsd);
        ProviderSpendPendingAssertions.AssertUsageHeld(usage);
        await ProviderSpendPendingAssertions.AssertSpendPendingAttempts(db, created.Job.Id);

        using var other = factory.CreateClient();
        await Register(other, "Other Voice User", "en");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/generation/jobs/{created.Job.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/assets/{asset.Id}/download")).StatusCode);
    }

    [Fact]
    public async Task Invalid_voice_request_is_rejected_without_creating_a_job()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Voice Invalid", "en");
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/voice-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            text = "hello",
            language = "fr",
            voiceStyle = "neutral",
            speakingStyle = "clear",
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GenerationJobErrorCodes.VoiceRequestInvalid, body.GetProperty("error").GetProperty("code").GetString());
    }

    private static async Task<AuthResponse> Register(HttpClient client, string displayName, string language)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"voice-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = language,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static Task<ProjectDto> CreateProject(HttpClient client, Guid workspaceId, string name) =>
        SendWithCsrf<ProjectDto>(client, HttpMethod.Post, $"/api/workspaces/{workspaceId}/projects", new { name, type = "General" });

    private static async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
            Assert.NotNull(job);
            if (job!.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Voice job {id} did not reach a terminal state.");
    }

    private static async Task<T> SendWithCsrf<T>(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var response = await SendWithCsrf(client, method, path, payload);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}

public sealed class VoiceGenerationCancellationTests
{
    [Fact]
    public Task In_flight_voice_cancellation_holds_unverified_spend_and_publishes_no_asset() =>
        VerifyCancellationAsync(beforeAttempt: false);

    [Fact]
    public Task Cancellation_after_claim_before_provider_attempt_releases_the_hold_and_publishes_no_asset() =>
        VerifyCancellationAsync(beforeAttempt: true);

    [Fact]
    public Task A_replaced_claim_cannot_finalize_the_new_owners_cancellation() =>
        VerifyCancellationAsync(beforeAttempt: true, replaceClaim: true);

    private static async Task VerifyCancellationAsync(bool beforeAttempt, bool replaceClaim = false)
    {
        using var factory = new VoiceBlockingApiFactory(beforeAttempt);
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/voice-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            text = "This request will be cancelled.",
            language = "en",
            voiceStyle = "neutral",
            speakingStyle = "clear",
        });
        var created = (await response.Content.ReadFromJsonAsync<CreateVoiceGenerationResponse>())!;
        var replacementToken = Guid.NewGuid();
        try
        {
            var reached = beforeAttempt ? factory.BeforeAttemptEntered.Task : factory.Provider.Entered.Task;
            await reached.WaitAsync(TimeSpan.FromSeconds(30));
            var running = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{created.Job.Id}");
            Assert.Equal("Running", running?.Status);
            using var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Job.Id}/cancel", null);
            Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
            if (replaceClaim)
            {
                using var takeover = factory.Services.CreateScope();
                var takeoverDb = takeover.ServiceProvider.GetRequiredService<TaslimDbContext>();
                Assert.Equal(1, await takeoverDb.GenerationJobs
                    .Where(item => item.Id == created.Job.Id && item.Status == GenerationJobStatus.Running && item.CancellationRequested)
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.ConcurrencyToken, replacementToken)));
            }
        }
        finally
        {
            factory.ResumeBeforeAttempt.TrySetResult();
        }
        if (beforeAttempt) await factory.AttemptScopeFinished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        if (replaceClaim)
        {
            var ownedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id);
            Assert.Equal(replacementToken, ownedJob.ConcurrencyToken);
            Assert.True(ownedJob.CancellationRequested);
            Assert.Equal(GenerationJobStatus.Running, ownedJob.Status);
            Assert.Null(ownedJob.CancelledAt);
        }
        else
        {
            var terminal = await WaitForTerminal(client, created.Job.Id);
            Assert.Equal("Cancelled", terminal.Status);
            Assert.Empty(terminal.Outputs);
        }
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == created.Job.Id);
        Assert.Equal(UsageFeature.Voice, usage.Feature);
        if (beforeAttempt)
        {
            Assert.False(factory.Provider.Entered.Task.IsCompleted);
            Assert.Equal(replaceClaim ? UsageTransactionStatus.Pending : UsageTransactionStatus.Cancelled, usage.Status);
            Assert.Equal(0m, usage.ChargedAmount);
            Assert.False(usage.IsBillable);
            Assert.False(await db.GenerationProviderAttempts.AnyAsync(item => item.GenerationJobId == created.Job.Id));
        }
        else
        {
            ProviderSpendPendingAssertions.AssertUsageHeld(usage);
            await ProviderSpendPendingAssertions.AssertSpendPendingAttempts(db, created.Job.Id);
        }
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
    }

    private static async Task<AuthResponse> Register(HttpClient client)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Voice Cancellation",
            email = $"voice-cancel-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
            if (job!.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Voice job {id} did not reach a terminal state.");
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}

public sealed class VoiceUnavailableTests : IClassFixture<VoiceUnavailableApiFactory>
{
    private readonly VoiceUnavailableApiFactory factory;

    public VoiceUnavailableTests(VoiceUnavailableApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Unconfigured_provider_fails_before_reservation_or_queueing()
    {
        using var client = factory.CreateClient();
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var register = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        register.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        register.Content = JsonContent.Create(new { displayName = "Unavailable Voice", email = $"voice-unavailable-{Guid.NewGuid():N}@example.com", password = "StrongPassword!123", preferredLanguage = "en" });
        var registered = await client.SendAsync(register);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var auth = (await registered.Content.ReadFromJsonAsync<AuthResponse>())!;

        var createCsrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/voice-generation/jobs");
        create.Headers.Add("X-CSRF-TOKEN", createCsrf.GetProperty("token").GetString());
        create.Content = JsonContent.Create(new { workspaceId = auth.PersonalWorkspace.Id, text = "This request must not be queued.", language = "en", voiceStyle = "neutral", speakingStyle = "clear" });
        var response = await client.SendAsync(create);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("VOICE_STUDIO_UNAVAILABLE", error.GetProperty("error").GetProperty("code").GetString());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(item => item.CreatedByUserId == auth.User.Id));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(item => item.UserId == auth.User.Id));
    }
}

public sealed class VoiceMissingPricingTests : IClassFixture<VoiceNoPricingApiFactory>
{
    private readonly VoiceNoPricingApiFactory factory;

    public VoiceMissingPricingTests(VoiceNoPricingApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Controller_created_voice_job_without_a_valid_usd_price_is_refused_before_preflight_or_dispatch()
    {
        using var client = factory.CreateClient();
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var register = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        register.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        register.Content = JsonContent.Create(new
        {
            displayName = "Voice Missing Pricing",
            email = $"voice-no-price-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        var registered = await client.SendAsync(register);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var auth = (await registered.Content.ReadFromJsonAsync<AuthResponse>())!;

        var createCsrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/voice-generation/jobs");
        create.Headers.Add("X-CSRF-TOKEN", createCsrf.GetProperty("token").GetString());
        create.Content = JsonContent.Create(new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            text = "No configured rate must mean no paid dispatch.",
            language = "en",
            voiceStyle = "neutral",
            speakingStyle = "clear",
        });
        var response = await client.SendAsync(create);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("VOICE_PRICING_UNAVAILABLE", error.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0, factory.Provider.Calls);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(item => item.CreatedByUserId == auth.User.Id));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(item => item.UserId == auth.User.Id));
    }
}

internal sealed class DeterministicVoiceProvider : IVoiceGenerationProvider
{
    private static readonly byte[] Mp3 = [0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFB, 0x90, 0x64];
    public string Key => "test";

    public Task<VoiceProviderResult> GenerateAsync(VoiceGenerationInput request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new VoiceProviderResult(
            Mp3,
            "audio/mpeg",
            "mp3",
            1000,
            24000,
            new VoiceProviderUsage("voice-test-model", request.Text.Length, 11, 0.004m, 3, CostBasis: UsageCostBasis.Actual)));
}

internal sealed class BlockingVoiceProvider : IVoiceGenerationProvider
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Key => "blocking";

    public async Task<VoiceProviderResult> GenerateAsync(VoiceGenerationInput request, CancellationToken cancellationToken = default)
    {
        Entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Cancellation should have ended voice generation.");
    }
}
