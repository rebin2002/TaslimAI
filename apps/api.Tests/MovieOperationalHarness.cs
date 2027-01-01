using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Usage;
using Xunit;
using Xunit.Abstractions;

namespace Taslim.Api.Tests;

/// <summary>
/// A provider-safe Movie V2 test host. The application still uses the real HTTP
/// controllers, authorization, persistence, job worker, output validation, and
/// asset publication path; only IMovieVideoProvider is replaced with a
/// deterministic in-memory adapter.
/// </summary>
public class MovieOperationalApiFactory : GenerationJobsApiFactory
{
    // Worker and HTTP connections share a file, not SQLite table locks.
    // WAL lets the replay and project reads see the last committed snapshot.
    protected override Microsoft.Data.Sqlite.SqliteCacheMode TestCacheMode => Microsoft.Data.Sqlite.SqliteCacheMode.Private;

    public FakeProviderScenarioCatalog Scenarios { get; } = new();
    public FakeProviderCallLog Calls { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("MovieVideo:Enabled", "true");
        builder.UseSetting("MovieVideo:ProviderKey", "fake-movie");
        builder.UseSetting("MovieVideo:StatusPollIntervalSeconds", "0");
        builder.UseSetting("MovieVideo:MaxStatusPolls", "3");
        builder.UseSetting("MovieVideo:MaxTransientRetries", "0");
        builder.UseSetting("MovieVideo:RetryBaseDelaySeconds", "0");
        builder.UseSetting("MovieVideo:RetryMaxDelaySeconds", "0");
        builder.ConfigureServices(services =>
        {
            services.AddSingleton(Scenarios);
            services.AddSingleton(Calls);
            services.RemoveAll<IMovieVideoProvider>();
            services.AddSingleton<IMovieVideoProvider>(sp =>
                new FakeMovieVideoProvider(
                    sp.GetRequiredService<FakeProviderScenarioCatalog>(),
                    sp.GetRequiredService<FakeProviderCallLog>()));
        });
    }
}

public sealed class MovieOperationalNoWorkerFactory : MovieOperationalApiFactory
{
    protected override bool WorkerEnabled => false;
}

public sealed record MovieOperationalFixture(
    AuthResponse Owner,
    MovieStudioProjectResponse Project,
    MovieV2ActDto Act,
    MovieV2SequenceDto Sequence,
    MovieV2SceneDto Scene,
    MovieShotDto Shot,
    MovieStoryDto Story,
    MovieCharacterDto Character,
    MovieLocationDto Location,
    MovieSetDto Set,
    MoviePropDto Prop,
    MovieSetVariationDto SetVariation,
    MovieGuideRevisionResponse LockedGuide);

public sealed record MovieRequestSample(string Method, string Path, int StatusCode, long ElapsedMilliseconds);

/// <summary>
/// Captures request timing and status for diagnosis. It intentionally records
/// observations instead of enforcing wall-clock thresholds, keeping tests
/// useful in CI and on slower development machines.
/// </summary>
public sealed class MovieOperationalDiagnostics
{
    private readonly List<MovieRequestSample> samples = [];

    public IReadOnlyList<MovieRequestSample> Samples => samples;

    public void Record(string method, string path, HttpStatusCode statusCode, long elapsedMilliseconds) =>
        samples.Add(new MovieRequestSample(method, path, (int)statusCode, elapsedMilliseconds));

    public string Summary() => string.Join(
        Environment.NewLine,
        samples.Select(sample =>
            $"{sample.Method} {sample.Path} -> {sample.StatusCode} ({sample.ElapsedMilliseconds}ms)"));
}

/// <summary>
/// Builds the minimum real records needed to exercise the integrated Movie V2
/// journey. It is deliberately API-facing so later UI branches can call the
/// same deterministic contract without inventing production-only shortcuts.
/// </summary>
public static class MovieOperationalFixtures
{
    public static async Task<MovieOperationalFixture> CreateFullMovieAsync(
        HttpClient client,
        MovieOperationalDiagnostics? diagnostics = null,
        string title = "Operational E2E Feature",
        bool lastSeedStory = false,
        int? sceneDurationSeconds = null,
        int projectDurationSeconds = 30,
        AuthResponse? existingOwner = null)
    {
        var storyPremise = lastSeedStory
            ? "A young farmer must protect the last seed through drought until the first rain."
            : "A courier must deliver a message before dawn.";
        var storyLogline = lastSeedStory
            ? "When the dry village loses hope, a young farmer chooses to protect one last seed until rain returns."
            : "When the city goes dark, a reluctant courier crosses a hostile district to deliver one message.";
        var storySynopsis = lastSeedStory
            ? "The young farmer carries the grandfather's last seed across a dry village and chooses hope over surrender."
            : "The courier discovers that the message is connected to a missing sibling.";
        var storyTreatment = lastSeedStory
            ? "The drought tests the farmer's resolve; the last seed survives long enough for the first rain."
            : "The route becomes a moral test and ends in a public choice.";
        var storySlugline = lastSeedStory ? "EXT. DRY VILLAGE FIELD - DUSK" : "EXT. HARBOR WAREHOUSE - BLUE HOUR";
        var storySceneSynopsis = lastSeedStory ? "The farmer protects the last seed as the first rain arrives." : "The courier arrives as the lights fail.";
        var storyAction = lastSeedStory ? "The young farmer closes a hand around the last seed as dust gives way to rain." : "The last streetlamp flickers out.";
        var storyDialogue = lastSeedStory ? "We can still begin." : "We have one hour.";
        var storyCharacter = lastSeedStory ? "YOUNG FARMER" : "MARA";
        var characterName = lastSeedStory ? "Young Farmer" : "Mara";
        var characterRole = lastSeedStory ? "Farmer" : "Courier";
        var locationName = lastSeedStory ? "Dry Village" : "Old Harbor";
        var locationDescription = lastSeedStory ? "A drought-struck village whose fields wait for rain." : "A repeatable waterfront location under repair.";
        var setName = lastSeedStory ? "Old Tree Field" : "Harbor Warehouse";
        var setDescription = lastSeedStory ? "A dry field beneath an old tree." : "A practical warehouse interior.";
        var propName = lastSeedStory ? "Last Seed" : "Brass Compass";
        var propDescription = lastSeedStory ? "The grandfather's final seed, kept safe for the first rain." : "A worn brass compass with a cracked glass face.";
        // Reuse the same authenticated owner when a test needs multiple movies.
        // Registering again on the shared client would replace its auth cookie.
        var owner = existingOwner ?? await RegisterAsync(client, "Movie Operational Owner", diagnostics);
        var project = await PostAsync<MovieStudioProjectResponse>(client, "/api/movie-studio/projects", new
        {
            workspaceId = owner.PersonalWorkspace.Id,
            mode = MovieProjectModes.Full,
            title,
            description = "A deterministic operational Movie V2 journey.",
            durationSeconds = projectDurationSeconds,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
            visualLanguage = "Naturalistic 35mm texture",
            cameraLanguage = "Measured dolly movement",
            colorAndLighting = "Warm practicals with cool moonlight",
            soundAndNarration = "Sparse diegetic sound",
            continuityRules = "The brass compass remains in the left hand.",
        }, diagnostics);

        var act = await PostAsync<MovieV2ActDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/acts", new
        {
            title = "Act One",
            summary = "The first irreversible choice.",
        }, diagnostics);
        var sequence = await PostAsync<MovieV2SequenceDto>(client, $"/api/movie-studio/acts/{act.Id}/sequences", new
        {
            title = "The Arrival",
            summary = "The courier reaches the harbor.",
        }, diagnostics);
        var scene = sceneDurationSeconds.HasValue
            ? ToV2Scene(await PostAsync<MovieSceneDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new
            {
                title = lastSeedStory ? "Dry Village Field" : "Blue Hour Harbor",
                summary = lastSeedStory ? "The farmer protects the last seed as the first rain arrives." : "The courier enters the rain-soaked warehouse.",
                durationSeconds = sceneDurationSeconds,
            }, diagnostics))
            : await PostAsync<MovieV2SceneDto>(client, $"/api/movie-studio/sequences/{sequence.Id}/scenes", new
            {
                title = "Blue Hour Harbor",
                summary = "The courier enters the rain-soaked warehouse.",
            }, diagnostics);
        var shot = await PostAsync<MovieShotDto>(client, $"/api/movie-studio/scenes/{scene.Id}/shots", new
        {
            description = "A slow push toward the compass on a crate.",
            purpose = "Reveal the compass as the courier's decision point.",
            subjects = "Brass compass on the crate.",
            locationSet = "Harbor Warehouse.",
            productionRequirements = "Wet practical surface and readable compass face.",
            cameraAndFraming = "24mm wide, subject left",
            cameraMotion = "slow push",
            durationSeconds = sceneDurationSeconds ?? 5,
            visualContinuityNotes = "Keep the red practical in frame.",
            cinematography = new
            {
                intent = "natural",
                shotSize = "wide",
                focalLength = "24mm",
                lensIntent = "environmental",
                apertureDepthOfField = "deep focus",
                cameraAngle = "eye level",
                cameraMovement = "slow push",
                frameRateIntent = "24fps",
                lighting = "warm practicals",
                paletteLook = "teal and amber",
                compositionNotes = "Subject left, leading lines to the compass.",
            },
        }, diagnostics);

        var story = await PostAsync<MovieStoryDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/story/revisions", new
        {
            premise = storyPremise,
            logline = storyLogline,
            synopsis = storySynopsis,
            treatment = storyTreatment,
            authorship = MovieStoryAuthorship.Human,
            changeSummary = "Operational human story pass",
            scenes = new[]
            {
                new
                {
                    sceneIdentifier = lastSeedStory ? "ACT-1-SEQUENCE-1-SCENE-1-LAST-SEED" : "ACT-1-SEQUENCE-1-SCENE-1",
                    actNumber = 1,
                    sequenceNumber = 1,
                    movieSceneId = scene.Id,
                    slugline = storySlugline,
                    synopsis = storySceneSynopsis,
                    elements = new object[]
                    {
                        new { elementType = MovieScreenplayElementTypes.Action, content = storyAction },
                        new { elementType = MovieScreenplayElementTypes.Dialogue, content = storyDialogue, characterName = storyCharacter, parenthetical = "quietly" },
                    },
                },
            },
        }, diagnostics);
        _ = await PostAsync<MovieStoryRevisionDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/story/revisions/{story.CurrentRevisionId}/submit", null, diagnostics);
        _ = await PostAsync<MovieStoryRevisionDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/story/revisions/{story.CurrentRevisionId}/approve", null, diagnostics);

        var character = await PostAsync<MovieCharacterDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/characters", new
        {
            name = characterName,
            role = characterRole,
            description = lastSeedStory ? "A determined farmer who refuses to surrender the last seed." : "A guarded courier who refuses to abandon the message.",
            appearance = lastSeedStory ? "Sun-worn face, dust-covered hands, and a faded work shirt." : "Short dark hair and a weathered navy coat.",
            wardrobe = lastSeedStory ? "Faded work shirt, field boots, and the grandfather's cloth pouch." : "Navy coat, brass compass, worn boots.",
            voiceAndPerformance = lastSeedStory ? "Quiet, deliberate, protective, and increasingly hopeful." : "Quiet, deliberate, increasingly urgent.",
            continuityNotes = lastSeedStory ? "The last seed remains in the left hand until planted." : "Compass stays in the left hand.",
        }, diagnostics);
        var location = await PostAsync<MovieLocationDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/locations", new
        {
            name = locationName,
            description = locationDescription,
            visualContinuityNotes = lastSeedStory ? "Ochre dust, the old tree, and the first rain remain visible references." : "Rust-red cranes remain on the east horizon.",
        }, diagnostics);
        var set = await PostAsync<MovieSetDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/sets", new
        {
            name = setName,
            description = setDescription,
            environmentType = "practical",
            movieLocationId = location.Id,
            visualDescription = lastSeedStory ? "Cracked earth, an old tree, and a narrow strip of green." : "Wet concrete and sodium spill.",
            timeOfDay = lastSeedStory ? "dusk" : "blue hour",
            weather = lastSeedStory ? "dry heat turning to first rain" : "light rain",
        }, diagnostics);
        var setVariation = await PostAsync<MovieSetVariationDto>(client, $"/api/movie-studio/sets/{set.Id}/variations", new
        {
            name = "Storm night",
            timeOfDay = "night",
            weather = "heavy rain",
            lighting = "cold moonlight and sodium spill",
            isDefault = true,
        }, diagnostics);
        var prop = await PostAsync<MoviePropDto>(client, $"/api/movie-studio/projects/{project.Project.Id}/props", new
        {
            name = propName,
            description = propDescription,
            category = lastSeedStory ? "hero prop" : "hero prop",
            continuityNotes = lastSeedStory ? "The seed remains dry and visible before the rain." : "The crack faces camera in close shots.",
        }, diagnostics);
        _ = await PostAsync<MovieWorldUsageDto>(client, $"/api/movie-studio/scenes/{scene.Id}/world-usage", new
        {
            entityType = MovieWorldEntityTypes.Set,
            entityId = set.Id,
            role = "primary environment",
        }, diagnostics);
        _ = await PostAsync<MovieWorldUsageDto>(client, $"/api/movie-studio/scenes/{scene.Id}/world-usage", new
        {
            entityType = MovieWorldEntityTypes.Prop,
            entityId = prop.Id,
            movieShotId = shot.Id,
            role = "hero prop",
        }, diagnostics);

        var guide = await PostAsync<MovieGuideRevisionResponse>(client, $"/api/movie-studio/projects/{project.Project.Id}/guide/lock", new { }, diagnostics);
        return new MovieOperationalFixture(owner, project, act, sequence, scene, shot, story, character, location, set, prop, setVariation, guide);
    }

    public static async Task<AuthResponse> RegisterAsync(
        HttpClient client,
        string displayName,
        MovieOperationalDiagnostics? diagnostics = null)
    {
        return await PostAsync<AuthResponse>(client, "/api/auth/register", new
        {
            displayName,
            email = $"movie-operational-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        }, diagnostics);
    }

    public static async Task<T> PostAsync<T>(
        HttpClient client,
        string path,
        object? payload,
        MovieOperationalDiagnostics? diagnostics = null,
        string? idempotencyKey = null)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, path, payload, diagnostics, idempotencyKey);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"POST {path} failed with {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, JsonOptions)!;
    }

    public static async Task<HttpResponseMessage> SendWithCsrfAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        object? payload,
        MovieOperationalDiagnostics? diagnostics = null,
        string? idempotencyKey = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        var stopwatch = Stopwatch.StartNew();
        var response = await client.SendAsync(request);
        stopwatch.Stop();
        diagnostics?.Record(method.Method, path, response.StatusCode, stopwatch.ElapsedMilliseconds);
        return response;
    }

    public static async Task<T> GetAsync<T>(
        HttpClient client,
        string path,
        MovieOperationalDiagnostics? diagnostics = null)
    {
        var stopwatch = Stopwatch.StartNew();
        using var response = await client.GetAsync(path);
        stopwatch.Stop();
        diagnostics?.Record(HttpMethod.Get.Method, path, response.StatusCode, stopwatch.ElapsedMilliseconds);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"GET {path} failed with {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, JsonOptions)!;
    }

    public static async Task<ProviderCapabilityPricing> AddMoviePricingRouteAsync(
        TaslimDbContext db,
        string providerKey,
        string modelKey,
        decimal basePriceUsdPerSecondMin = 0.01m,
        decimal basePriceUsdPerSecondMax = 0.02m,
        decimal upscalePriceUsdPerSecondMin = 0.01m,
        decimal upscalePriceUsdPerSecondMax = 0.02m)
    {
        var now = DateTime.UtcNow;
        var route = new ProviderCapabilityPricing
        {
            Id = Guid.NewGuid(),
            CapabilityKey = "movie.video",
            ProviderKey = providerKey,
            ModelKey = modelKey,
            SourceResolution = string.Empty,
            TargetResolution = string.Empty,
            QualityTier = string.Empty,
            ProcessingPath = string.Empty,
            SupportsUpscaling = true,
            MaxDurationSeconds = 3_600,
            MaxRetryAttempts = 8,
            MaxUpscalePasses = 3,
            BasePriceUsdPerSecondMin = basePriceUsdPerSecondMin,
            BasePriceUsdPerSecondMax = basePriceUsdPerSecondMax,
            UpscalePriceUsdPerSecondMin = upscalePriceUsdPerSecondMin,
            UpscalePriceUsdPerSecondMax = upscalePriceUsdPerSecondMax,
            Currency = UsageCurrencies.Usd,
            PricingVersion = "movie-test-v1",
            EffectiveAtUtc = now,
            Source = "provider-free-movie-test",
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ProviderCapabilityPricings.Add(route);
        await db.SaveChangesAsync();
        return route;
    }

    public static async Task<Dictionary<string, JsonElement>> BuildConfirmedMovieGenerationRequestAsync(
        GenerationJobsApiFactory factory,
        string path,
        object? payload)
    {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<TaslimDbContext>();
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var shotIndex = Array.IndexOf(segments, "shots");
        MovieShot? shot = null;
        MovieScene scene;
        MovieProject movie;
        if (shotIndex >= 0
            && shotIndex + 1 < segments.Length
            && Guid.TryParse(segments[shotIndex + 1], out var shotId))
        {
            shot = await db.MovieShots
                .Include(item => item.Scene)
                .ThenInclude(item => item.MovieProject)
                .SingleAsync(item => item.Id == shotId);
            scene = shot.Scene;
            movie = scene.MovieProject;
        }
        else
        {
            var sceneIndex = Array.IndexOf(segments, "scenes");
            if (sceneIndex < 0
                || sceneIndex + 1 >= segments.Length
                || !Guid.TryParse(segments[sceneIndex + 1], out var sceneId))
                throw new ArgumentException("A Movie scene or shot generation route is required.", nameof(path));
            scene = await db.MovieScenes
                .Include(item => item.MovieProject)
                .SingleAsync(item => item.Id == sceneId);
            movie = scene.MovieProject;
        }

        var requestJson = JsonSerializer.SerializeToElement(
            payload ?? new Dictionary<string, object?>(), JsonOptions);
        static JsonElement GetProperty(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
                ? property
                : default;
        static string? ReadString(JsonElement value, string name) =>
            GetProperty(value, name) is { ValueKind: JsonValueKind.String } property
                ? property.GetString()
                : null;
        static int ReadInt(JsonElement value, string name, int fallback) =>
            GetProperty(value, name) is { ValueKind: JsonValueKind.Number } property
                && property.TryGetInt32(out var number)
                    ? number
                    : fallback;
        static bool ReadBool(JsonElement value, string name, bool fallback = false) =>
            GetProperty(value, name) is { ValueKind: JsonValueKind.True } ? true
            : GetProperty(value, name) is { ValueKind: JsonValueKind.False } ? false
            : fallback;

        var provider = services.GetRequiredService<IMovieVideoProvider>();
        var providerModelKey = provider.SceneClipPricingModelKey?.Trim();
        if (string.IsNullOrWhiteSpace(providerModelKey))
            throw new InvalidOperationException("The provider-free Movie fixture has no declared quote model.");
        var durationSeconds = shot?.DurationSeconds
            ?? scene.DurationSeconds
            ?? Math.Min(movie.DurationSeconds, 60);
        var sourceResolution = ReadString(requestJson, "sourceResolution") ?? "1080p";
        var targetResolution = ReadString(requestJson, "targetResolution") ?? "1080p";
        var qualityTier = ReadString(requestJson, "qualityTier") ?? movie.QualityLevel;
        var processingPath = ReadString(requestJson, "processingPath") ?? "native";
        var retryAttempts = ReadInt(requestJson, "retryAttempts", 0);
        var upscalingRequested = ReadBool(requestJson, "upscalingRequested");
        var upscalePasses = ReadInt(requestJson, "upscalePasses", 0);
        var estimator = services.GetRequiredService<IMovieGenerationCostEstimator>();
        var estimateRequest = new MovieGenerationCostRequest(
            durationSeconds,
            sourceResolution,
            targetResolution,
            qualityTier,
            processingPath,
            retryAttempts,
            upscalingRequested,
            upscalePasses);
        var estimate = await estimator.EstimateAsync(
            estimateRequest,
            provider.Key,
            providerModelKey);
        if (!estimate.IsEstimated || !estimate.MaximumAmountUsd.HasValue)
        {
            await AddMoviePricingRouteAsync(
                db,
                provider.Key,
                providerModelKey,
                basePriceUsdPerSecondMin: 0m,
                basePriceUsdPerSecondMax: 0m,
                upscalePriceUsdPerSecondMin: 0m,
                upscalePriceUsdPerSecondMax: 0m);
            estimate = await estimator.EstimateAsync(
                estimateRequest,
                provider.Key,
                providerModelKey);
        }
        if (!estimate.IsEstimated || estimate.MaximumAmountUsd is not { } maximumAmountUsd)
            throw new InvalidOperationException(
                $"The provider-free Movie test could not compute an exact quote ({estimate.Reason ?? estimate.State}).");

        var confirmedRequest = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (requestJson.ValueKind == JsonValueKind.Object)
            foreach (var property in requestJson.EnumerateObject())
                confirmedRequest[property.Name] = property.Value.Clone();
        confirmedRequest["confirmationAccepted"] = JsonSerializer.SerializeToElement(true, JsonOptions);
        confirmedRequest["expectedProviderKey"] = JsonSerializer.SerializeToElement(provider.Key, JsonOptions);
        confirmedRequest["expectedProviderModelKey"] = JsonSerializer.SerializeToElement(providerModelKey, JsonOptions);
        confirmedRequest["expectedProviderCostUsd"] = JsonSerializer.SerializeToElement(maximumAmountUsd, JsonOptions);
        confirmedRequest["expectedPriceIntent"] = JsonSerializer.SerializeToElement(estimateRequest, JsonOptions);
        confirmedRequest["expectedQuoteFingerprint"] = JsonSerializer.SerializeToElement(
            MovieClipPricedIntent.CreateQuoteFingerprint(provider.Key, providerModelKey, estimateRequest, maximumAmountUsd),
            JsonOptions);
        return confirmedRequest;
    }

    public static async Task<T> PostWithConfirmedMovieQuoteAsync<T>(
        GenerationJobsApiFactory factory,
        HttpClient client,
        string path,
        object? payload,
        MovieOperationalDiagnostics? diagnostics = null,
        string? idempotencyKey = null)
    {
        var confirmedRequest = await BuildConfirmedMovieGenerationRequestAsync(factory, path, payload);
        return await PostAsync<T>(client, path, confirmedRequest, diagnostics, idempotencyKey);
    }

    public static async Task<HttpResponseMessage> SendWithConfirmedMovieQuoteAsync(
        GenerationJobsApiFactory factory,
        HttpClient client,
        HttpMethod method,
        string path,
        object? payload,
        MovieOperationalDiagnostics? diagnostics = null,
        string? idempotencyKey = null)
    {
        var confirmedRequest = await BuildConfirmedMovieGenerationRequestAsync(factory, path, payload);
        return await SendWithCsrfAsync(client, method, path, confirmedRequest, diagnostics, idempotencyKey);
    }

    public static async Task<MovieProductionVersionDto> CreateApprovedMotionPreviewAsync(
        HttpClient client,
        Guid shotId,
        MovieOperationalDiagnostics? diagnostics = null)
    {
        var versionsPath = $"/api/movie-studio/shots/{shotId}/production/versions";
        var storyboard = await PostAsync<MovieProductionVersionDto>(client, versionsPath,
            new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" }, diagnostics);
        var approvedStoryboard = await PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true }, diagnostics);
        var keyframe = await PostAsync<MovieProductionVersionDto>(client, versionsPath,
            new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = approvedStoryboard.Id,
                compositionJson = "{\"frame\":\"approved\"}" }, diagnostics);
        var approvedKeyframe = await PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true }, diagnostics);
        var motion = await PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shotId}/production/motion-preview",
            new { sourceVersionId = approvedKeyframe.Id }, diagnostics);
        return await PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true }, diagnostics);
    }

    private static MovieV2SceneDto ToV2Scene(MovieSceneDto scene) => new(
        scene.Id,
        scene.Sequence,
        scene.Title,
        scene.Summary,
        "Planned",
        null,
        null,
        DateTime.UtcNow,
        DateTime.UtcNow,
        []);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

internal static class SyntheticProviderBudgetQuotes
{
    public const decimal FakeMovieUsdPerSecond = 0.0001m;
    public const string FakeMoviePricingVersion = "synthetic-fake-movie-v1";

    public static GenerationCostEstimate CreateMovieVideoQuote(decimal durationSeconds)
    {
        var amount = decimal.Round(durationSeconds * FakeMovieUsdPerSecond, 8, MidpointRounding.AwayFromZero);
        return new GenerationCostEstimate(
            true,
            amount,
            UsageCurrencies.Usd,
            FakeMoviePricingVersion,
            DateTime.UtcNow,
            "test-fixture",
            [new GenerationCostComponent(
                GenerationCostDimension.VideoDurationSeconds,
                durationSeconds,
                "seconds",
                FakeMovieUsdPerSecond,
                amount,
                "videoPerSecond")]);
    }

    public static void EnsureMovieVideoQuote(TaslimDbContext db)
    {
        if (db.ProviderCapabilityPricings.Any(item =>
                item.ProviderKey == "fake-movie" && item.PricingVersion == FakeMoviePricingVersion))
            return;

        var now = DateTime.UtcNow;
        db.ProviderCapabilityPricings.Add(new ProviderCapabilityPricing
        {
            Id = Guid.NewGuid(),
            CapabilityKey = "movie.video",
            ProviderKey = "fake-movie",
            ModelKey = "gen4.5",
            SourceResolution = "",
            TargetResolution = "",
            QualityTier = "",
            ProcessingPath = "",
            SupportsUpscaling = true,
            MaxDurationSeconds = 3_600,
            MaxRetryAttempts = 8,
            MaxUpscalePasses = 3,
            BasePriceUsdPerSecondMin = FakeMovieUsdPerSecond,
            BasePriceUsdPerSecondMax = FakeMovieUsdPerSecond,
            UpscalePriceUsdPerSecondMin = FakeMovieUsdPerSecond,
            UpscalePriceUsdPerSecondMax = FakeMovieUsdPerSecond,
            Currency = UsageCurrencies.Usd,
            PricingVersion = FakeMoviePricingVersion,
            EffectiveAtUtc = now,
            Source = "test-fixture",
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.SaveChanges();
    }
}

public sealed class MovieOperationalE2ETests : IClassFixture<MovieOperationalApiFactory>
{
    private readonly MovieOperationalApiFactory factory;
    private readonly ITestOutputHelper output;

    public MovieOperationalE2ETests(MovieOperationalApiFactory factory, ITestOutputHelper output)
    {
        this.factory = factory;
        this.output = output;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.Database.EnsureCreated();
        SyntheticProviderBudgetQuotes.EnsureMovieVideoQuote(db);
    }

    [Fact]
    public async Task Full_movie_operational_journey_persists_approved_story_world_production_take_and_director_boundary()
    {
        using var client = factory.CreateClient();
        var diagnostics = new MovieOperationalDiagnostics();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, diagnostics);

        var storyboardCandidate = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/production/versions", new
            {
                stage = MovieProductionStages.StoryboardCandidate,
                label = "Deterministic storyboard candidate",
                compositionJson = "{\"blocking\":\"subject-left\",\"seed\":42}",
                stageProvenanceJson = "{\"source\":\"deterministic-test-path\"}",
            }, diagnostics);
        Assert.Equal(MovieProductionStages.StoryboardCandidate, storyboardCandidate.Stage);
        Assert.Equal(MovieProductionVersionStatuses.PendingApproval, storyboardCandidate.Status);
        Assert.Null(storyboardCandidate.AssetId);
        Assert.Null(storyboardCandidate.GenerationJobId);

        var approvedStoryboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{storyboardCandidate.Id}/review", new
            { approve = true, reason = "Storyboard composition is approved." }, diagnostics);
        Assert.Equal(MovieProductionStages.ApprovedStoryboard, approvedStoryboard.Stage);
        Assert.Equal(MovieProductionVersionStatuses.Approved, approvedStoryboard.Status);

        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/production/versions", new
            {
                stage = MovieProductionStages.ProductionKeyframe,
                sourceVersionId = storyboardCandidate.Id,
                compositionJson = "{\"frame\":\"approved-keyframe\",\"seed\":42}",
                stageProvenanceJson = "{\"source\":\"approved-storyboard\"}",
            }, diagnostics);
        Assert.Equal(MovieProductionStages.ProductionKeyframe, keyframe.Stage);
        Assert.Equal(storyboardCandidate.Id, keyframe.SourceVersionId);
        Assert.Null(keyframe.AssetId);

        var approvedKeyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{keyframe.Id}/review", new
            { approve = true, reason = "Keyframe continuity is approved." }, diagnostics);
        Assert.Equal(MovieProductionStages.ApprovedKeyframe, approvedKeyframe.Stage);

        factory.Scenarios[FakeProviderKind.Movie] = FakeProviderScenario.QueuedRunningCompleted;
        var generated = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(factory, client,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/generate", new { title = "Deterministic shot output" }, diagnostics, "movie-operational-shot-001");
        var completedJob = await WaitForTerminalAsync(client, generated.Job.Id, diagnostics);
        Assert.Equal("Succeeded", completedJob.Status);
        Assert.Single(completedJob.Outputs);

        MovieStudioProjectDto? persistedAfterGeneration = null;
        MovieClipDto? persistedClip = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            persistedAfterGeneration = await MovieOperationalFixtures.GetAsync<MovieStudioProjectDto>(client,
                $"/api/movie-studio/projects/{fixture.Project.Project.Id}", diagnostics);
            persistedClip = persistedAfterGeneration.Clips.Concat(persistedAfterGeneration.Scenes
                    .SelectMany(scene => scene.Clips.Concat(scene.Shots.SelectMany(shot => shot.Clips))))
                .SingleOrDefault(item => item.Id == generated.ClipId);
            if (persistedClip?.AssetId is not null) break;
            await Task.Delay(25);
        }
        Assert.NotNull(persistedClip);
        Assert.Equal(generated.Job.Id, persistedClip.GenerationJobId);
        Assert.NotNull(persistedClip.AssetId);
        Assert.Equal(1, persistedClip.DurationSeconds);

        var take = await MovieOperationalFixtures.PostAsync<MovieV2TakeDto>(client,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/takes", new
            {
                label = "Deterministic production take",
                qualityLevel = MovieQualityLevels.Standard,
                autoDirectorEnabled = false,
                movieClipId = generated.ClipId,
                generationJobId = generated.Job.Id,
                assetId = persistedClip.AssetId,
                notes = "Backed by the deterministic Movie Asset record.",
            }, diagnostics);
        Assert.Equal(persistedClip.AssetId, take.AssetId);
        var approvedTake = await MovieOperationalFixtures.PostAsync<MovieV2TakeDto>(client,
            $"/api/movie-studio/takes/{take.Id}/approvals", new { decision = MovieApprovalDecisions.Approved, comment = "Take is reviewable." }, diagnostics);
        Assert.Equal(MovieTakeStatuses.Approved, approvedTake.Status);
        using (var selectResponse = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, $"/api/movie-studio/takes/{take.Id}/select", null, diagnostics))
            Assert.Equal(HttpStatusCode.NoContent, selectResponse.StatusCode);
        using (var finalizeResponse = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, $"/api/movie-studio/takes/{take.Id}/finalize", null, diagnostics))
            Assert.Equal(HttpStatusCode.NoContent, finalizeResponse.StatusCode);

        var hierarchy = await MovieOperationalFixtures.GetAsync<MovieV2HierarchyDto>(client,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/hierarchy", diagnostics);
        var hierarchyTake = hierarchy.Acts.Single().Sequences.Single().Scenes.Single().Shots.Single().Takes.Single();
        Assert.Equal(take.Id, hierarchyTake.Id);
        Assert.NotNull(hierarchyTake.FinalizedAt);

        var proposalResponse = await MovieOperationalFixtures.PostAsync<DirectorProposalResponse>(client,
            $"/api/movie-director/projects/{fixture.Project.Project.Id}/proposals", new
            {
                shotId = fixture.Shot.Id,
                goal = "Prepare the approved harbor shot",
                importance = 80,
                complexity = 60,
                budgetSensitivity = 20,
                requestedQuality = DirectorQualityLevels.Auto,
                budgetLimitUsd = 5,
            }, diagnostics);
        var proposal = proposalResponse.Proposal;
        var action = Assert.Single(proposal.Actions);
        Assert.Equal(DirectorProposalStatuses.PendingApproval, proposal.Status);
        Assert.Equal(DirectorActionStatuses.PendingApproval, action.Status);
        using (var beforeApproval = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, $"/api/movie-director/actions/{action.Id}/execute", null, diagnostics))
        {
            Assert.Equal(HttpStatusCode.Conflict, beforeApproval.StatusCode);
            Assert.Contains("DIRECTOR_APPROVAL_REQUIRED", await beforeApproval.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        var approvedProposal = await MovieOperationalFixtures.PostAsync<DirectorProposalDto>(client,
            $"/api/movie-director/proposals/{proposal.Id}/approve", null, diagnostics);
        Assert.Equal(DirectorProposalStatuses.Approved, approvedProposal.Status);
        Assert.Equal(DirectorActionStatuses.Ready, approvedProposal.Actions.Single().Status);

        int jobsBeforeDirector;
        int clipsBeforeDirector;
        int usageBeforeDirector;
        int snapshotsBeforeDirector;
        using (var beforeDirectorExecution = factory.Services.CreateScope())
        {
            var beforeDirectorDb = beforeDirectorExecution.ServiceProvider.GetRequiredService<TaslimDbContext>();
            jobsBeforeDirector = await beforeDirectorDb.GenerationJobs.CountAsync();
            clipsBeforeDirector = await beforeDirectorDb.MovieClips.CountAsync(item => item.MovieProjectId == fixture.Project.Project.Id);
            usageBeforeDirector = await beforeDirectorDb.UsageTransactions.CountAsync();
            snapshotsBeforeDirector = await beforeDirectorDb.MovieCharacterContinuitySnapshots.CountAsync();
        }
        var providerCallsBeforeDirector = factory.Calls.Calls(FakeProviderKind.Movie);
        factory.Scenarios[FakeProviderKind.Movie] = FakeProviderScenario.ImmediateSuccess;
        var executed = await MovieOperationalFixtures.PostAsync<DirectorActionExecutionResponse>(client,
            $"/api/movie-director/actions/{action.Id}/execute", null, diagnostics);
        Assert.Equal(DirectorActionStatuses.Failed, executed.Action.Status);
        Assert.Equal("MOVIE_SCENE_QUOTE_REQUIRED", executed.Action.FailureCode);
        Assert.Contains("exact shot-duration provider/model quote", executed.Result.SafeMessage, StringComparison.Ordinal);
        using (var afterDirectorExecution = factory.Services.CreateScope())
        {
            var afterDirectorDb = afterDirectorExecution.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Equal(jobsBeforeDirector, await afterDirectorDb.GenerationJobs.CountAsync());
            Assert.Equal(clipsBeforeDirector, await afterDirectorDb.MovieClips.CountAsync(item => item.MovieProjectId == fixture.Project.Project.Id));
            Assert.Equal(usageBeforeDirector, await afterDirectorDb.UsageTransactions.CountAsync());
            Assert.Equal(snapshotsBeforeDirector, await afterDirectorDb.MovieCharacterContinuitySnapshots.CountAsync());
        }
        Assert.Equal(providerCallsBeforeDirector, factory.Calls.Calls(FakeProviderKind.Movie));

        var afterReload = await MovieOperationalFixtures.GetAsync<MovieStudioProjectDto>(client,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}", diagnostics);
        Assert.Equal(fixture.Project.Project.Id, afterReload.Id);
        Assert.Contains(afterReload.Characters, item => item.Id == fixture.Character.Id && item.Name == "Mara");
        Assert.Contains(afterReload.World.Locations, item => item.Id == fixture.Location.Id);
        Assert.Contains(afterReload.World.Sets, item => item.Id == fixture.Set.Id && item.Variations.Any(variation => variation.Id == fixture.SetVariation.Id && variation.IsDefault));
        Assert.Contains(afterReload.World.Props, item => item.Id == fixture.Prop.Id);
        Assert.Contains(afterReload.Scenes, item => item.Id == fixture.Scene.Id && item.Shots.Any(item => item.Id == fixture.Shot.Id));
        Assert.Contains(afterReload.Scenes.SelectMany(item => item.Shots), item => item.ProductionVersions.Any(version => version.Id == storyboardCandidate.Id && version.Stage == MovieProductionStages.ApprovedStoryboard));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.True(await db.Assets.AsNoTracking().AnyAsync(item => item.Id == persistedClip.AssetId && item.SourceGenerationJobId == generated.Job.Id));
        Assert.DoesNotContain(await db.MovieProductionVersions.AsNoTracking().Where(item => item.MovieShotId == fixture.Shot.Id).ToListAsync(), version =>
            (version.Stage is MovieProductionStages.StoryboardCandidate or MovieProductionStages.ProductionKeyframe)
            && (version.AssetId is not null || version.GenerationJobId is not null));
        Assert.True(factory.Calls.Calls(FakeProviderKind.Movie) > 0);
        Assert.DoesNotContain(diagnostics.Samples, sample => sample.StatusCode >= 500);
        output.WriteLine("Movie operational diagnostics:");
        output.WriteLine(diagnostics.Summary());
    }

    [Fact]
    public async Task Owner_editor_reviewer_commenter_and_cross_workspace_users_keep_separate_boundaries()
    {
        using var owner = factory.CreateClient();
        var diagnostics = new MovieOperationalDiagnostics();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(owner, diagnostics, "Role Matrix Movie");
        using var editor = factory.CreateClient();
        var editorAuth = await MovieOperationalFixtures.RegisterAsync(editor, "Movie Operational Editor", diagnostics);
        using var reviewer = factory.CreateClient();
        var reviewerAuth = await MovieOperationalFixtures.RegisterAsync(reviewer, "Movie Operational Reviewer", diagnostics);
        using var outsider = factory.CreateClient();
        await MovieOperationalFixtures.RegisterAsync(outsider, "Movie Operational Outsider", diagnostics);

        await AddWorkspaceMemberAsync(fixture.Owner.PersonalWorkspace.Id, editorAuth.User.Id);
        await AddWorkspaceMemberAsync(fixture.Owner.PersonalWorkspace.Id, reviewerAuth.User.Id);
        _ = await MovieOperationalFixtures.PostAsync<MovieTeamMemberDto>(owner,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/collaboration/team", new
            { userId = editorAuth.User.Id, role = MovieTeamRoles.Editor, permissions = Array.Empty<string>() }, diagnostics);
        _ = await MovieOperationalFixtures.PostAsync<MovieTeamMemberDto>(owner,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/collaboration/team", new
            {
                userId = reviewerAuth.User.Id,
                role = MovieTeamRoles.Writer,
                permissions = Array.Empty<string>(),
                permissionOverrides = new[] { new { permission = MoviePermissions.Approve, granted = true } },
            }, diagnostics);

        var editorView = await MovieOperationalFixtures.GetAsync<MovieCollaborationDto>(editor,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/collaboration", diagnostics);
        Assert.Contains(MoviePermissions.Edit, editorView.CurrentUserPermissions);
        var editorScene = await MovieOperationalFixtures.PostAsync<MovieSceneDto>(editor,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/scenes", new
            { title = "Editor addition", summary = "An editor-like member can persist planning edits." }, diagnostics);
        Assert.Equal("Editor addition", editorScene.Title);

        var reviewerView = await MovieOperationalFixtures.GetAsync<MovieCollaborationDto>(reviewer,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/collaboration", diagnostics);
        Assert.Contains(MoviePermissions.Comment, reviewerView.CurrentUserPermissions);
        Assert.Contains(MoviePermissions.Approve, reviewerView.CurrentUserPermissions);
        Assert.DoesNotContain(MoviePermissions.Generate, reviewerView.CurrentUserPermissions);
        var comment = await MovieOperationalFixtures.PostAsync<MovieCommentDto>(reviewer,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/collaboration/comments", new
            {
                targetType = MovieCollaborationTargetTypes.Scene,
                targetId = fixture.Scene.Id,
                body = "Reviewer note: preserve the compass continuity.",
                mentionedUserIds = Array.Empty<Guid>(),
            }, diagnostics);
        Assert.Equal(reviewerAuth.User.Id, comment.AuthorUserId);
        var review = await MovieOperationalFixtures.PostAsync<MovieReviewDto>(owner,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/collaboration/reviews", new
            {
                targetType = MovieCollaborationTargetTypes.Scene,
                targetId = fixture.Scene.Id,
                reviewerUserId = reviewerAuth.User.Id,
                isFinal = false,
                requestNote = "Please review the scene continuity.",
            }, diagnostics);
        var decision = await MovieOperationalFixtures.PostAsync<MovieReviewDto>(reviewer,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/collaboration/reviews/{review.Id}/decision", new
            { status = MovieReviewStatuses.Approved, decisionNote = "Continuity is acceptable." }, diagnostics);
        Assert.Equal(MovieReviewStatuses.Approved, decision.Status);

        using (var reviewerGenerate = await MovieOperationalFixtures.SendWithCsrfAsync(reviewer, HttpMethod.Post,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/scenes/{fixture.Scene.Id}/generate", new { title = "Must not generate" }, diagnostics))
            Assert.Equal(HttpStatusCode.NotFound, reviewerGenerate.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/movie-studio/projects/{fixture.Project.Project.Id}")).StatusCode);
        using (var outsiderMutation = await MovieOperationalFixtures.SendWithCsrfAsync(outsider, HttpMethod.Post,
            $"/api/movie-studio/projects/{fixture.Project.Project.Id}/scenes", new { title = "Cross project", summary = "Must not persist." }, diagnostics))
            Assert.Equal(HttpStatusCode.NotFound, outsiderMutation.StatusCode);

        output.WriteLine("Role-matrix diagnostics:");
        output.WriteLine(diagnostics.Summary());
    }

    [Fact]
    public async Task Quick_movie_saves_only_the_brief_until_the_user_creates_a_scene_and_shot()
    {
        using var client = factory.CreateClient();
        var diagnostics = new MovieOperationalDiagnostics();
        var auth = await MovieOperationalFixtures.RegisterAsync(client, "Quick Movie Regression", diagnostics);
        var quick = await MovieOperationalFixtures.PostAsync<MovieStudioProjectResponse>(client, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "Quick Movie Regression",
            description = "A focused quick movie brief.",
            durationSeconds = 15,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        }, diagnostics);
        Assert.Equal(MovieProjectModes.Quick, quick.Project.Mode);
        Assert.Null(quick.Job);
        Assert.Empty(quick.Project.Scenes);
        Assert.Empty(quick.Project.Characters);
        Assert.Empty(quick.Project.World.Locations);
        Assert.Empty(quick.Project.World.Sets);
        Assert.Empty(quick.Project.World.Props);
        Assert.Empty(quick.Project.Clips);

        var scene = await MovieOperationalFixtures.PostAsync<MovieSceneDto>(client,
            $"/api/movie-studio/projects/{quick.Project.Id}/scenes",
            new { title = "Human-authored scene", summary = "A scene entered by the user." }, diagnostics);
        var shot = await MovieOperationalFixtures.PostAsync<MovieShotDto>(client,
            $"/api/movie-studio/scenes/{scene.Id}/shots",
            new { description = "A human-authored shot plan." }, diagnostics);
        Assert.Equal("Human-authored scene", scene.Title);
        Assert.Equal("A human-authored shot plan.", shot.Description);
        Assert.Equal(MovieProductionStages.ShotPlan, shot.ProductionStage);
        Assert.Empty(shot.ProductionVersions);
        Assert.All(diagnostics.Samples, sample => Assert.InRange(sample.StatusCode, 200, 299));
        output.WriteLine(diagnostics.Summary());
    }

    private async Task AddWorkspaceMemberAsync(Guid workspaceId, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UserId = userId,
            Role = WorkspaceRole.Member,
            JoinedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private async Task<GenerationJobDto> WaitForTerminalAsync(HttpClient client, Guid jobId, MovieOperationalDiagnostics diagnostics)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var current = await MovieOperationalFixtures.GetAsync<GenerationJobDto>(client, $"/api/generation/jobs/{jobId}", diagnostics);
            if (current.Status is "Succeeded" or "Failed" or "Cancelled") return current;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Generation job {jobId} did not reach a terminal state.");
    }

    private async Task<GenerationJobDto> FindLatestMovieJobAsync(Guid userId, Guid movieProjectId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking()
            .Where(item => item.CreatedByUserId == userId
                && item.JobType == GenerationJobTypes.MovieClipGenerate
                && item.InputJson.Contains(movieProjectId.ToString()))
            .OrderByDescending(item => item.CreatedAt)
            .FirstAsync();
        return GenerationJobContractMapper.ToDto(job);
    }
}
