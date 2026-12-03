using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Images;
using Taslim.Api.Movies;
using Taslim.Api.Music;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Usage;
using Taslim.Api.Voice;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderGenerationApiFactory : GenerationJobsApiFactory
{
    public FakeProviderScenarioCatalog Scenarios { get; } = new();
    public FakeProviderCallLog Calls { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ImageGeneration:Enabled", "true");
        builder.UseSetting("ImageGeneration:ProviderKey", "fake-image");
        builder.UseSetting("ImageGeneration:Model", "fake-image-model");
        builder.UseSetting("MusicGeneration:Enabled", "true");
        builder.UseSetting("MusicGeneration:ProviderKey", "fake-music");
        builder.UseSetting("MusicGeneration:Model", "fake-music-model");
        builder.UseSetting("VoiceGeneration:Enabled", "true");
        builder.UseSetting("VoiceGeneration:ProviderKey", "fake-voice");
        builder.UseSetting("VoiceGeneration:Model", "fake-voice-model");
        builder.UseSetting("VoiceGeneration:PricingUsdPerMillionCharacters", "100");
        builder.UseSetting("VoiceGeneration:PricingVersion", "synthetic-fake-voice-v1");
        builder.UseSetting("GenerationCostPricing:Version", "synthetic-provider-quotes-v1");
        builder.UseSetting("GenerationCostPricing:Source", "test-fixture");
        builder.UseSetting("GenerationCostPricing:Providers:fake-image:ImageGenerationUsdPerUnit", "0.01");
        builder.UseSetting("GenerationCostPricing:Providers:fake-music:MusicUsdPerSecond", "0.001");
        builder.UseSetting("GenerationCostPricing:Providers:fake-voice:VoiceUsdPerCharacter", "0.0001");
        builder.UseSetting("MovieVideo:MaxStatusPolls", "3");
        builder.UseSetting("MovieVideo:StatusPollIntervalSeconds", "1");
        builder.UseSetting("MovieVideo:MaxTransientRetries", "1");
        builder.ConfigureServices(services =>
        {
            SyntheticProviderSpendReceiptTestRegistration.AddNullReceiptVerifierForUnknownProvider(services);
            services.AddSingleton(Scenarios);
            services.AddSingleton(Calls);
            services.RemoveAll<IImageGenerationProvider>();
            services.AddSingleton<IImageGenerationProvider>(sp => new FakeImageGenerationProvider(sp.GetRequiredService<FakeProviderScenarioCatalog>(), sp.GetRequiredService<FakeProviderCallLog>()));
            services.RemoveAll<IMusicGenerationProvider>();
            services.AddSingleton<IMusicGenerationProvider>(sp => new FakeMusicGenerationProvider(sp.GetRequiredService<FakeProviderScenarioCatalog>(), sp.GetRequiredService<FakeProviderCallLog>()));
            services.RemoveAll<IVoiceGenerationProvider>();
            services.AddSingleton<IVoiceGenerationProvider>(sp => new FakeVoiceGenerationProvider(sp.GetRequiredService<FakeProviderScenarioCatalog>(), sp.GetRequiredService<FakeProviderCallLog>()));
            services.RemoveAll<IMovieVideoProvider>();
            services.AddSingleton<IMovieVideoProvider>(sp => new FakeMovieVideoProvider(sp.GetRequiredService<FakeProviderScenarioCatalog>(), sp.GetRequiredService<FakeProviderCallLog>()));
        });
    }
}

[CollectionDefinition("ProviderGeneration", DisableParallelization = true)]
public sealed class ProviderGenerationCollectionDefinition { }

[Collection("ProviderGeneration")]
public sealed class ProviderGenerationE2ETests : IClassFixture<ProviderGenerationApiFactory>
{
    private readonly ProviderGenerationApiFactory factory;

    public ProviderGenerationE2ETests(ProviderGenerationApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.Database.EnsureCreated();
        SyntheticProviderBudgetQuotes.EnsureMovieVideoQuote(db);
    }

    [Fact]
    public async Task Four_modalities_complete_through_request_job_provider_output_validation_storage_asset_and_usage()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Provider E2E Owner");

        factory.Scenarios[FakeProviderKind.Image] = FakeProviderScenario.ImmediateSuccess;
        var imageResponse = await SendWithCsrf<CreateImageGenerationResponse>(client, HttpMethod.Post, "/api/image-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            description = "A deterministic test image",
            style = "illustration",
            aspectRatio = "square",
            quality = "standard",
            title = "Fake image",
        });
        var image = await WaitForTerminal(client, imageResponse.Job.Id);
        await AssertSuccessfulLifecycle(image, auth.PersonalWorkspace.Id, UsageFeature.Image, AssetTypes.Image);

        factory.Scenarios[FakeProviderKind.Music] = FakeProviderScenario.AsynchronousSuccess;
        var musicResponse = await SendWithCsrf<CreateMusicGenerationResponse>(client, HttpMethod.Post, "/api/music-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            description = "A deterministic ambient music bed",
            purpose = "Provider contract testing",
            genre = "ambient",
            mood = "calm",
            durationSeconds = 30,
            vocalPreference = "instrumental",
            language = "auto",
            title = "Fake music",
        });
        var music = await WaitForTerminal(client, musicResponse.Job.Id);
        await AssertSuccessfulLifecycle(music, auth.PersonalWorkspace.Id, UsageFeature.Music, AssetTypes.Music);

        factory.Scenarios[FakeProviderKind.Voice] = FakeProviderScenario.QueuedRunningCompleted;
        var voiceResponse = await SendWithCsrf<CreateVoiceGenerationResponse>(client, HttpMethod.Post, "/api/voice-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            text = "A deterministic provider contract voice output.",
            language = "en",
            voiceStyle = "neutral",
            speakingStyle = "clear",
            title = "Fake voice",
        });
        var voice = await WaitForTerminal(client, voiceResponse.Job.Id);
        await AssertSuccessfulLifecycle(voice, auth.PersonalWorkspace.Id, UsageFeature.Voice, AssetTypes.Audio);

        factory.Scenarios[FakeProviderKind.Movie] = FakeProviderScenario.QueuedRunningCompleted;
        var movieFixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Fake movie", sceneDurationSeconds: 1);
        using (var movieResponse = await MovieOperationalFixtures.SendWithConfirmedMovieQuoteAsync(
                   factory,
                   client,
                   HttpMethod.Post,
                   $"/api/movie-studio/projects/{movieFixture.Project.Project.Id}/scenes/{movieFixture.Scene.Id}/generate",
                   new { title = "Fake movie" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, movieResponse.StatusCode);
            var queuedMovie = (await movieResponse.Content.ReadFromJsonAsync<MovieStudioGenerationResponse>())!;
            var movie = await WaitForTerminal(client, queuedMovie.Job.Id);
            await AssertSuccessfulLifecycle(
                movie, movieFixture.Owner.PersonalWorkspace.Id, UsageFeature.Movie, AssetTypes.Video);
        }

        // Keep the generic worker-level quick path covered independently from the
        // canonical #269 scene/clip route above. It has its own single clip/job/hold.
        Guid quickMovieJobId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var now = DateTime.UtcNow;
            var movieProject = new MovieProject
            {
                Id = Guid.NewGuid(),
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                Mode = MovieProjectModes.Quick,
                Status = MovieProjectStatuses.Draft,
                Title = "Fake movie",
                Description = "A deterministic movie provider contract output.",
                DurationSeconds = 1,
                AspectRatio = "16:9",
                Style = "cinematic",
                Language = "en",
                CreatedAt = now,
                UpdatedAt = now,
                Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now },
            };
            var clip = new MovieClip
            {
                Id = Guid.NewGuid(),
                MovieProjectId = movieProject.Id,
                Status = MovieClipStatuses.Queued,
                ContinuitySnapshotJson = "{}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.MovieProjects.Add(movieProject);
            db.MovieClips.Add(clip);
            await db.SaveChangesAsync();
            var jobs = scope.ServiceProvider.GetRequiredService<IGenerationJobService>();
            var movieQuote = SyntheticProviderBudgetQuotes.CreateMovieVideoQuote(movieProject.DurationSeconds);
            var job = await jobs.CreateAsync(auth.User.Id, new CreateGenerationJobRequest
            {
                WorkspaceId = auth.PersonalWorkspace.Id,
                JobType = GenerationJobTypes.MovieQuickGenerate,
                Title = movieProject.Title,
                EstimatedProviderCostUsd = movieQuote.AmountUsd,
                InternalCostEstimate = movieQuote,
                InternalCostEstimateJson = movieQuote.ToJson(),
                InputJson = JsonSerializer.Serialize(new MovieGenerationInput(
                    MovieStudioOperations.QuickMovie,
                    movieProject.Id,
                    clip.Id,
                    null,
                    null,
                    movieProject.Description,
                    movieProject.DurationSeconds,
                    movieProject.AspectRatio,
                    movieProject.Style,
                    movieProject.Language,
                    null,
                    "{}",
                    null,
                    null)),
            });
            await db.MovieClips
                .Where(item => item.Id == clip.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.GenerationJobId, job.Id));
            quickMovieJobId = job.Id;
        }
        var quickMovie = await WaitForTerminal(client, quickMovieJobId);
        await AssertSuccessfulLifecycle(quickMovie, auth.PersonalWorkspace.Id, UsageFeature.Movie, AssetTypes.Video);
        Assert.True(factory.Calls.Calls(FakeProviderKind.Image) > 0);
        Assert.True(factory.Calls.Calls(FakeProviderKind.Music) > 0);
        Assert.True(factory.Calls.Calls(FakeProviderKind.Voice) > 0);
        Assert.True(factory.Calls.Calls(FakeProviderKind.Movie) > 0);
    }

    [Fact]
    public async Task Malformed_output_and_rate_limit_fail_without_false_success_assets_or_usage_completion()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Provider Failure Owner");

        factory.Scenarios[FakeProviderKind.Image] = FakeProviderScenario.MalformedOutput;
        var imageResponse = await SendWithCsrf<CreateImageGenerationResponse>(client, HttpMethod.Post, "/api/image-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            description = "This output is intentionally malformed",
            style = "illustration",
            aspectRatio = "square",
            quality = "standard",
        });
        var image = await WaitForTerminal(client, imageResponse.Job.Id);
        await AssertFailedLifecycle(image, auth.PersonalWorkspace.Id, GenerationJobErrorCodes.ImageOutputInvalid);

        factory.Scenarios[FakeProviderKind.Music] = FakeProviderScenario.RateLimit;
        var musicResponse = await SendWithCsrf<CreateMusicGenerationResponse>(client, HttpMethod.Post, "/api/music-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            description = "This request is rate limited",
            purpose = "Failure contract testing",
            genre = "ambient",
            mood = "calm",
            durationSeconds = 30,
            vocalPreference = "instrumental",
            language = "auto",
        });
        var music = await WaitForTerminal(client, musicResponse.Job.Id);
        await AssertFailedLifecycle(music, auth.PersonalWorkspace.Id, GenerationJobErrorCodes.MusicGenerationFailed);
    }

    [Fact]
    public async Task Delayed_provider_cancellation_finalizes_cancelled_usage_without_an_asset()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Provider Cancellation Owner");
        factory.Scenarios[FakeProviderKind.Voice] = FakeProviderScenario.DelayedCompletion;
        var response = await SendWithCsrf<CreateVoiceGenerationResponse>(client, HttpMethod.Post, "/api/voice-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            text = "This delayed provider call will be cancelled.",
            language = "en",
            voiceStyle = "neutral",
            speakingStyle = "clear",
        });

        GenerationJobDto? running = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            running = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{response.Job.Id}");
            if (running?.Status == "Running") break;
            await Task.Delay(10);
        }
        Assert.Equal("Running", running?.Status);
        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{response.Job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        var cancelled = await WaitForTerminal(client, response.Job.Id);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Empty(cancelled.Outputs);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == response.Job.Id);
        ProviderSpendPendingAssertions.AssertUsageHeld(usage);
        await ProviderSpendPendingAssertions.AssertSpendPendingAttempts(db, response.Job.Id);
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == response.Job.Id));
        Assert.True(factory.Calls.Cancellations(FakeProviderKind.Voice) > 0);
    }

    private async Task AssertSuccessfulLifecycle(GenerationJobDto job, Guid workspaceId, UsageFeature feature, string assetType)
    {
        Assert.Equal("Succeeded", job.Status);
        Assert.Single(job.Outputs);
        Assert.NotNull(job.Outputs[0].StoredFileId);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == job.Id);
        Assert.Equal(feature, usage.Feature);
        ProviderSpendPendingAssertions.AssertUsageHeld(usage);
        await ProviderSpendPendingAssertions.AssertSpendPendingAttempts(db, job.Id);
        var asset = await db.Assets.AsNoTracking().Include(item => item.StoredFile).SingleAsync(item => item.SourceGenerationJobId == job.Id);
        Assert.Equal(assetType, asset.AssetType);
        Assert.Equal(StoredFileStatus.Ready, asset.StoredFile!.Status);
        Assert.Equal(workspaceId, asset.WorkspaceId);
    }

    private async Task AssertFailedLifecycle(GenerationJobDto job, Guid workspaceId, string expectedCode)
    {
        Assert.Equal("Failed", job.Status);
        Assert.Equal(expectedCode, job.ErrorCode);
        Assert.Empty(job.Outputs);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == job.Id);
        ProviderSpendPendingAssertions.AssertUsageHeld(usage);
        await ProviderSpendPendingAssertions.AssertSpendPendingAttempts(db, job.Id);
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == job.Id && item.WorkspaceId == workspaceId));
        Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == job.Id));
    }

    private static async Task<AuthResponse> Register(HttpClient client, string displayName)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"provider-e2e-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 180; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
            if (job?.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Generation job {id} did not reach a terminal state.");
    }

    private static async Task<T> SendWithCsrf<T>(HttpClient client, HttpMethod method, string path, object payload)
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

internal static class ProviderSpendPendingAssertions
{
    public static void AssertUsageHeld(UsageTransaction usage)
    {
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);
        Assert.False(usage.ProviderCostKnown);
        Assert.Equal(0m, usage.ProviderCostUsd);
        Assert.Null(usage.ActualRecordedAt);
        Assert.Null(usage.CompletedAt);
    }

    public static async Task AssertSpendPendingAttempts(TaslimDbContext db, Guid generationJobId)
    {
        var attempts = await db.Set<GenerationProviderAttempt>().AsNoTracking()
            .Where(item => item.GenerationJobId == generationJobId)
            .ToArrayAsync();
        Assert.NotEmpty(attempts);
        Assert.All(attempts, attempt =>
        {
            Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
            Assert.False(attempt.ActualProviderCostKnown);
            Assert.Null(attempt.ActualProviderCostUsd);
        });
    }
}
