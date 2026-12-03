using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Music;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MusicQuoteAdmissionApiFactory(
    bool configureRate,
    string currency = UsageCurrencies.Usd,
    string rate = "0.001") : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;

    private string ProviderKey => configureRate ? "test-music" : "unpriced-test-music";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("MusicGeneration:Enabled", "true");
        builder.UseSetting("MusicGeneration:ProviderKey", ProviderKey);
        builder.UseSetting("MusicGeneration:Model", "test-music-model");
        builder.UseSetting("UsageControls:GuardrailsEnabled", "false");
        builder.UseSetting("GenerationCostPricing:Currency", currency);
        builder.UseSetting("GenerationCostPricing:Version", "music-route-quote-test-v1");
        builder.UseSetting("GenerationCostPricing:Source", "synthetic-test-fixture-only");
        if (configureRate)
            builder.UseSetting($"GenerationCostPricing:Providers:{ProviderKey}:MusicUsdPerSecond", rate);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMusicGenerationProvider>();
            services.AddSingleton<IMusicGenerationProvider>(new QuoteAdmissionMusicProvider("test-music"));
            services.AddSingleton<IMusicGenerationProvider>(new QuoteAdmissionMusicProvider("unpriced-test-music"));
        });
    }
}

public sealed class MusicDispatchPricingApiFactory : GenerationJobsApiFactory
{
    public DispatchProbeMusicProvider Provider { get; } = new();
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("MusicGeneration:Enabled", "true");
        builder.UseSetting("MusicGeneration:ProviderKey", "test-music");
        builder.UseSetting("MusicGeneration:Model", "test-music-model");
        builder.UseSetting("UsageControls:GuardrailsEnabled", "false");
        builder.UseSetting("GenerationCostPricing:Currency", UsageCurrencies.Usd);
        builder.UseSetting("GenerationCostPricing:Version", "music-dispatch-current-v2");
        builder.UseSetting("GenerationCostPricing:Source", "synthetic-test-fixture-only");
        builder.UseSetting("GenerationCostPricing:Providers:test-music:MusicUsdPerSecond", "0.002");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMusicOwnerMarginService>();
            services.AddSingleton<IMusicOwnerMarginService, SyntheticTestMusicOwnerMarginService>();
            services.RemoveAll<IMusicGenerationProvider>();
            services.AddSingleton<IMusicGenerationProvider>(Provider);
        });
    }
}

public sealed class DispatchProbeMusicProvider : IMusicGenerationProvider
{
    private int calls;
    public int Calls => Volatile.Read(ref calls);
    public string Key => "test-music";

    public Task<MusicProviderResult> GenerateAsync(MusicGenerationInput request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls);
        cancellationToken.ThrowIfCancellationRequested();
        var content = new byte[417];
        content[0] = 0xFF;
        content[1] = 0xFB;
        content[2] = 0x90;
        content[3] = 0x64;
        return Task.FromResult(new MusicProviderResult(
            content,
            "audio/mpeg",
            "mp3",
            request.DurationSeconds,
            new MusicProviderUsage(0, 0, 0m, 0m, 1, CostBasis: UsageCostBasis.Actual)));
    }
}

public sealed class MusicGenerationQuoteAdmissionTests
{
    [Fact]
    public async Task Controller_created_music_job_persists_configured_usd_quote_and_matching_reservation()
    {
        using var factory = new MusicQuoteAdmissionApiFactory(configureRate: true);
        using var startupScope = factory.Services.CreateScope();
        await startupScope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreatedAsync();

        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var response = await SendWithCsrfAsync(client, auth.PersonalWorkspace.Id);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = Assert.IsType<CreateMusicGenerationResponse>(await response.Content.ReadFromJsonAsync<CreateMusicGenerationResponse>());
        Assert.NotEqual(Guid.Empty, created.Job.Id);

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == created.Job.Id);
        var reservation = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == job.Id);

        Assert.Equal(GenerationJobTypes.MusicGenerate, job.JobType);
        Assert.True(job.EstimatedProviderCostKnown);
        Assert.Equal(0.03m, job.EstimatedProviderCostUsd);
        Assert.NotNull(job.CostEstimateJson);
        Assert.Equal(UsageFeature.Music, reservation.Feature);
        Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
        Assert.Equal(UsageCurrencies.Usd, reservation.Currency);
        Assert.Equal(UsageChargeUnit.Usd, reservation.ChargedUnit);
        Assert.NotNull(reservation.ReservedAt);
        Assert.Equal(0.03m, reservation.EstimatedProviderCostUsd);
        Assert.False(reservation.ProviderCostKnown);
        Assert.Equal(0m, reservation.ProviderCostUsd);
        Assert.Equal(0m, reservation.ChargedAmount);
        Assert.False(reservation.IsBillable);

        var jobQuote = JsonSerializer.Deserialize<GenerationCostEstimate>(job.CostEstimateJson!);
        var reservationQuote = JsonSerializer.Deserialize<GenerationCostEstimate>(reservation.CostEstimateJson!);
        Assert.NotNull(jobQuote);
        Assert.NotNull(reservationQuote);
        Assert.True(jobQuote!.IsKnown);
        Assert.Equal(0.03m, jobQuote.AmountUsd);
        Assert.Equal(UsageCurrencies.Usd, jobQuote.Currency);
        Assert.Equal("music-route-quote-test-v1", jobQuote.PricingVersion);
        Assert.Equal("synthetic-test-fixture-only", jobQuote.PricingSource);
        var component = Assert.Single(jobQuote.Components);
        Assert.Equal(GenerationCostDimension.MusicDurationSeconds, component.Dimension);
        Assert.Equal(30m, component.Quantity);
        Assert.Equal(0.001m, component.UnitPriceUsd);
        Assert.Equal(0.03m, component.AmountUsd);
        Assert.Equal(jobQuote.AmountUsd, reservationQuote!.AmountUsd);
        Assert.Equal(jobQuote.PricingVersion, reservationQuote.PricingVersion);
        Assert.Equal(jobQuote.PricingSource, reservationQuote.PricingSource);
        Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking().Where(item => item.GenerationJobId == job.Id).ToListAsync());
    }

    [Fact]
    public async Task Worker_reprices_music_at_dispatch_and_refuses_a_quote_above_the_durable_reservation()
    {
        using var factory = new MusicDispatchPricingApiFactory();
        using (var startup = factory.Services.CreateScope())
            await startup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreatedAsync();

        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        using var response = await SendWithCsrfAsync(client, auth.PersonalWorkspace.Id);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateMusicGenerationResponse>())!;
        var jobId = created.Job.Id;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = await db.GenerationJobs.SingleAsync(item => item.Id == jobId);
            var reservation = await db.UsageTransactions.SingleAsync(item => item.GenerationJobId == jobId);
            var previouslyQuoted = new GenerationCostEstimate(true, 0.03m, UsageCurrencies.Usd,
                "music-route-quote-test-v1", DateTime.UtcNow, "synthetic-test-fixture-only",
                [new GenerationCostComponent(GenerationCostDimension.MusicDurationSeconds, 30m, "seconds", 0.001m, 0.03m, "musicPerSecond")]);
            job.EstimatedProviderCostUsd = 0.03m;
            job.EstimatedProviderCostKnown = true;
            job.CostEstimateJson = previouslyQuoted.ToJson();
            reservation.EstimatedProviderCostUsd = 0.03m;
            reservation.CostEstimateJson = previouslyQuoted.ToJson();
            await db.SaveChangesAsync();

            var current = scope.ServiceProvider.GetRequiredService<IGenerationCostEstimator>().Estimate(
                new GenerationCostEstimationRequest("test-music", "test-music-model", MusicDurationSeconds: 30m));
            Assert.True(current.IsKnown);
            Assert.Equal(0.06m, current.AmountUsd);
            Assert.Equal("music-dispatch-current-v2", current.PricingVersion);
        }

        using var worker = new GenerationJobWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new GenerationJobOptions
            {
                WorkerEnabled = true,
                WorkerConcurrency = 1,
                PollIntervalMilliseconds = 25,
                CancellationPollMilliseconds = 10,
                ClaimRecoveryIntervalMilliseconds = 60_000,
                ClaimLeaseMinutes = 2,
                MaxAutomaticRetries = 1,
            }),
            NullLogger<GenerationJobWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        GenerationJobDto? terminal = null;
        try
        {
            for (var attempt = 0; attempt < 400; attempt++)
            {
                terminal = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
                if (terminal?.Status is "Succeeded" or "Failed" or "Cancelled") break;
                await Task.Delay(25);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.NotNull(terminal);
        Assert.Equal(0, factory.Provider.Calls);
        Assert.Equal("Failed", terminal!.Status);
        Assert.Equal("GENERATION_RESERVATION_REQUIRED", terminal.ErrorCode);
        using var finalScope = factory.Services.CreateScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await finalDb.GenerationProviderAttempts.AsNoTracking().Where(item => item.GenerationJobId == jobId).ToListAsync());
        var finalReservation = await finalDb.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == jobId);
        Assert.Equal(0m, finalReservation.ChargedAmount);
        Assert.False(finalReservation.IsBillable);
    }

    [Theory]
    [InlineData(false, "USD", "0.001")]
    [InlineData(true, "EUR", "0.001")]
    [InlineData(true, "USD", "0")]
    public async Task Missing_non_usd_or_zero_music_rate_is_rejected_before_preflight_reservation_or_dispatch(
        bool configureRate,
        string currency,
        string rate)
    {
        using var factory = new MusicQuoteAdmissionApiFactory(configureRate, currency, rate);
        using var startupScope = factory.Services.CreateScope();
        await startupScope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreatedAsync();

        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var response = await SendWithCsrfAsync(client, auth.PersonalWorkspace.Id);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MUSIC_PRICING_UNAVAILABLE", body.GetProperty("error").GetProperty("code").GetString());

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.GenerationJobs.AsNoTracking().Where(item => item.CreatedByUserId == auth.User.Id).ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().Where(item => item.UserId == auth.User.Id).ToListAsync());
        Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking().Where(item => item.GenerationJob.CreatedByUserId == auth.User.Id).ToListAsync());
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Content = JsonContent.Create(new
        {
            displayName = "Music Quote Tester",
            email = $"music-quote-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, Guid workspaceId)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/music-generation/jobs");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Headers.Add("Idempotency-Key", $"music-quote-{Guid.NewGuid():N}");
        request.Content = JsonContent.Create(new
        {
            workspaceId,
            description = "A gentle instrumental bed for a short scene.",
            purpose = "Controller route quote acceptance",
            genre = "ambient",
            mood = "calm",
            durationSeconds = 30,
            vocalPreference = "instrumental",
            language = "auto",
            title = "Quoted test music",
        });
        return await client.SendAsync(request);
    }
}

internal sealed class QuoteAdmissionMusicProvider(string key) : IMusicGenerationProvider
{
    public string Key { get; } = key;

    public Task<MusicProviderResult> GenerateAsync(
        MusicGenerationInput request,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("The quote-admission test provider must never be invoked.");
}
