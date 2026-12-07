using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

// Synthetic provider: no worker or paid call. A deliberately small declared
// prompt limit distinguishes ordinary creative text from the JSON direction
// that the actual video adapters also include in their assembled prompts.
public sealed class MovieStructuredPromptBudgetFactory : MovieOperationalApiFactory
{
    public bool IncludeWorldContextInPrompt { get; init; }
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieVideoProvider>();
            services.AddSingleton<IMovieVideoProvider>(sp => new FakeMovieVideoProvider(
                sp.GetRequiredService<FakeProviderScenarioCatalog>(),
                sp.GetRequiredService<FakeProviderCallLog>())
            {
                SceneClipPromptMaxCharacters = 220,
                SceneClipWorldContextInPrompt = IncludeWorldContextInPrompt,
                SceneClipDurationRange = new MovieClipDurationRange(2, 10),
            });
        });
    }
}

public sealed class MovieProductionStructuredPromptAdmissionTests
{
    [Fact]
    public async Task Legacy_shot_generation_rejects_provider_prompt_format_overhead_before_reservation()
    {
        using var factory = new MovieStructuredPromptBudgetFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Prompt formatting film", sceneDurationSeconds: 5);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject)
            .SingleAsync(item => item.Id == fixture.Shot.Id);
        var movie = shot.Scene.MovieProject;
        var continuity = scope.ServiceProvider.GetRequiredService<IMovieCharacterContinuityService>();
        var snapshot = await continuity.BuildSnapshotForTargetAsync(
            movie.Id, shot.Scene.Id, shot.Id, persist: false);
        var baseLength = (long)shot.Description.Trim().Length
            + (movie.Style?.Trim().Length ?? 0)
            + (movie.AdditionalInstructions?.Trim().Length ?? 0)
            + MovieStudioService.SceneSnapshot(shot.Scene).Length
            + MovieStudioService.ShotSnapshot(shot).Length
            + snapshot.SnapshotJson.Trim().Length;
        var provider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        provider.SceneClipPromptMaxCharacters = checked((int)baseLength + 1);
        provider.SceneClipPromptFormattingOverheadCharacters = 2;
        Assert.True(baseLength < provider.SceneClipPromptMaxCharacters.Value);
        Assert.True(baseLength + provider.SceneClipPromptFormattingOverheadCharacters
            > provider.SceneClipPromptMaxCharacters.Value);

        var snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync();
        var clipsBefore = await db.MovieClips.CountAsync();
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/generate",
            new { title = "Prompt formatting test", sourceResolution = "720p",
                targetResolution = "720p", qualityTier = "Standard", confirmationAccepted = true },
            idempotencyKey: "legacy-provider-format-overflow");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_PROMPT_UNSUPPORTED",
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(snapshotsBefore, await db.MovieCharacterContinuitySnapshots.CountAsync());
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync());
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Legacy_shot_generation_rejects_oversized_structured_direction_before_reservation()
    {
        using var factory = new MovieStructuredPromptBudgetFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Short Movie", sceneDurationSeconds: 5);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject)
            .SingleAsync(item => item.Id == fixture.Shot.Id);
        var movie = shot.Scene.MovieProject;

        // The readable description and style fit the declared prompt budget.
        // Required serialized shot direction does not; legacy admission must
        // reject that overflow before estimating or reserving paid usage.
        var readableLength = (long)shot.Description.Trim().Length
            + (movie.Style?.Trim().Length ?? 0)
            + (movie.AdditionalInstructions?.Trim().Length ?? 0);
        Assert.True(readableLength < 220, $"Fixture must fit before structured direction: {readableLength}");
        shot.CameraAndFraming = new string('C', 240);
        await db.SaveChangesAsync();

        var clipsBefore = await db.MovieClips.CountAsync();
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/generate",
            new { title = "Short clip", sourceResolution = "720p",
                targetResolution = "720p", qualityTier = "Standard",
                confirmationAccepted = true },
            idempotencyKey: "legacy-structured-prompt-overflow");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_PROMPT_UNSUPPORTED",
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync());
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Legacy_shot_generation_counts_world_context_before_cost_reservation_when_provider_embeds_it()
    {
        // The synthetic adapter opts into using the world snapshot, as Manus
        // does. The other creative sections fit exactly within the configured
        // capacity; even the smallest world snapshot ("{}") exceeds it.
        // Provider calls and generation workers are disabled.
        using var factory = new MovieStructuredPromptBudgetFactory
        {
            IncludeWorldContextInPrompt = true,
        };
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "World Prompt Film", sceneDurationSeconds: 5);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject)
            .SingleAsync(item => item.Id == movie.Shot.Id);
        var project = shot.Scene.MovieProject;
        var withoutWorld = (long)shot.Description.Trim().Length
            + (project.Style?.Trim().Length ?? 0)
            + (project.AdditionalInstructions?.Trim().Length ?? 0)
            + MovieStudioService.SceneSnapshot(shot.Scene).Length
            + MovieStudioService.ShotSnapshot(shot).Length;
        Assert.InRange(withoutWorld, 1, int.MaxValue - 2);
        var provider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        provider.SceneClipPromptMaxCharacters = checked((int)withoutWorld + 1);

        var clipsBefore = await db.MovieClips.CountAsync();
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/generate",
            new { title = "Five-second world shot", sourceResolution = "720p",
                targetResolution = "720p", qualityTier = "Standard",
                confirmationAccepted = true },
            idempotencyKey: "legacy-world-context-overflow");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_PROMPT_UNSUPPORTED",
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync());
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Legacy_shot_generation_rejects_oversized_character_continuity_without_persisting_a_snapshot()
    {
        // The provider would receive the selected character's continuity card,
        // which is not part of the readable description or scene/shot JSON.
        using var factory = new MovieStructuredPromptBudgetFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Character Continuity Film", sceneDurationSeconds: 5);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject)
            .SingleAsync(item => item.Id == fixture.Shot.Id);
        shot.Description = "Liora crosses the courtyard.";
        await db.SaveChangesAsync();

        var continuity = scope.ServiceProvider.GetRequiredService<IMovieCharacterContinuityService>();
        var emptySnapshot = await continuity.BuildSnapshotForTargetAsync(
            shot.Scene.MovieProjectId, shot.Scene.Id, shot.Id, false);

        var now = DateTime.UtcNow;
        db.MovieCharacters.Add(new MovieCharacter
        {
            Id = Guid.NewGuid(),
            MovieProjectId = shot.Scene.MovieProjectId,
            Name = "Liora",
            Description = new string('L', 1_500),
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();

        var expandedSnapshot = await continuity.BuildSnapshotForTargetAsync(
            shot.Scene.MovieProjectId, shot.Scene.Id, shot.Id, false);
        Assert.True(expandedSnapshot.SnapshotJson.Length > emptySnapshot.SnapshotJson.Length + 500,
            "The relevant character's continuity card must expand the provider prompt.");

        var movie = shot.Scene.MovieProject;
        var otherCreativeLength = (long)shot.Description.Trim().Length
            + (movie.Style?.Trim().Length ?? 0)
            + (movie.AdditionalInstructions?.Trim().Length ?? 0)
            + MovieStudioService.SceneSnapshot(shot.Scene).Length
            + MovieStudioService.ShotSnapshot(shot).Length;
        var provider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        provider.SceneClipPromptMaxCharacters = checked((int)
            (otherCreativeLength + emptySnapshot.SnapshotJson.Trim().Length + 50));
        Assert.True(otherCreativeLength + expandedSnapshot.SnapshotJson.Trim().Length
            > provider.SceneClipPromptMaxCharacters.Value);

        var snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync();
        var clipsBefore = await db.MovieClips.CountAsync();
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/generate",
            new { title = "Character continuity shot", sourceResolution = "720p",
                targetResolution = "720p", qualityTier = "Standard",
                confirmationAccepted = true },
            idempotencyKey: "character-continuity-prompt-overflow");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_PROMPT_UNSUPPORTED",
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(snapshotsBefore, await db.MovieCharacterContinuitySnapshots.CountAsync());
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync());
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Approved_render_rejects_provider_prompt_format_overhead_before_reservation()
    {
        using var factory = new MovieStructuredPromptBudgetFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Formatting production", sceneDurationSeconds: 5);
        var shotId = fixture.Shot.Id;
        var storyboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{storyboard.Id}/review",
            new { approve = true });
        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe,
                sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"approved\"}" });
        var approvedKeyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{keyframe.Id}/review",
            new { approve = true });
        var motion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/motion-preview",
            new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{motion.Id}/review",
            new { approve = true });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var quoteProvider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(
            db, shotId, fixture.Owner.User.Id);
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(
            db, quoteProvider.Key, Assert.IsType<string>(quoteProvider.SceneClipPricingModelKey));
        using var quoteResponse = await client.GetAsync(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=720p&qualityTier=Standard");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = (await quoteResponse.Content.ReadFromJsonAsync<MovieProductionPreflightDto>())!;
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(quote.PriceIntent);
        quoteProvider.SupportsProductionShotPrompt = false; // Simulate an adapter limited to the original structured payload.
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject).ThenInclude(item => item.Guide)
            .SingleAsync(item => item.Id == shotId);
        var movie = shot.Scene.MovieProject;
        var title = "Formatting production";
        var guide = movie.Guide is null ? null : JsonSerializer.Serialize(new
        {
            movie.Guide.VisualLanguage, movie.Guide.CameraLanguage,
            movie.Guide.ColorAndLighting, movie.Guide.SoundAndNarration,
            movie.Guide.ContinuityRules,
        });
        var sceneJson = JsonSerializer.Serialize(new
        {
            shot.Scene.Title, shot.Scene.Summary, shot.Scene.DurationSeconds,
        });
        var shotJson = JsonSerializer.Serialize(new
        {
            shot.Description, shot.Purpose, shot.Subjects,
            shot.CameraAndFraming, shot.CameraMotion, shot.DurationSeconds,
        });
        var continuity = scope.ServiceProvider.GetRequiredService<IMovieCharacterContinuityService>();
        var snapshot = await continuity.BuildSnapshotForTargetAsync(
            movie.Id, shot.Scene.Id, shot.Id, persist: false);
        var baseLength = (long)title.Length
            + (movie.Style?.Trim().Length ?? 0)
            + (movie.AdditionalInstructions?.Trim().Length ?? 0)
            + (guide?.Length ?? 0) + sceneJson.Length + shotJson.Length
            + snapshot.SnapshotJson.Trim().Length;
        var provider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        provider.SceneClipPromptMaxCharacters = checked((int)baseLength + 1);
        provider.SceneClipPromptFormattingOverheadCharacters = 2;

        var snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync();
        var versionsBefore = await db.MovieProductionVersions.CountAsync();
        var clipsBefore = await db.MovieClips.CountAsync();
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, title, targetResolution = "720p",
                qualityTier = "Standard", confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint },
            idempotencyKey: "approved-provider-format-overflow");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_PROMPT_UNSUPPORTED",
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(snapshotsBefore, await db.MovieCharacterContinuitySnapshots.CountAsync());
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync());
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync());
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Approved_render_rejects_oversized_structured_direction_before_job_or_usage_reservation()
    {
        using var factory = new MovieStructuredPromptBudgetFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Short Movie", sceneDurationSeconds: 5);
        var shotId = movie.Shot.Id;

        var storyboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{storyboard.Id}/review",
            new { approve = true });
        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe,
                sourceVersionId = approvedStoryboard.Id,
                compositionJson = "{\"frame\":\"approved\"}" });
        var approvedKeyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{keyframe.Id}/review",
            new { approve = true });
        var motion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/motion-preview",
            new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{motion.Id}/review",
            new { approve = true });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var quoteProvider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(
            db, shotId, movie.Owner.User.Id);
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(
            db, quoteProvider.Key, Assert.IsType<string>(quoteProvider.SceneClipPricingModelKey));
        using var quoteResponse = await client.GetAsync(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=720p&qualityTier=Standard");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = (await quoteResponse.Content.ReadFromJsonAsync<MovieProductionPreflightDto>())!;
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(quote.PriceIntent);
        quoteProvider.SupportsProductionShotPrompt = false; // Simulate an adapter limited to the original structured payload.
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject)
            .SingleAsync(item => item.Id == shotId);
        var plainCreativeLength = "Short Movie".Length
            + (shot.Scene.MovieProject.Style?.Trim().Length ?? 0)
            + (shot.Scene.MovieProject.AdditionalInstructions?.Trim().Length ?? 0)
            + shot.Description.Trim().Length;
        // The legacy check counted these readable fields only. The scene,
        // shot and guide JSON cause the *actual* provider prompt to overflow.
        Assert.True(plainCreativeLength < 220,
            $"Fixture must be short before structured JSON: {plainCreativeLength}");

        var versionsBefore = await db.MovieProductionVersions.CountAsync();
        var clipsBefore = await db.MovieClips.CountAsync();
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, title = "Short Movie",
                targetResolution = "720p", qualityTier = "Standard",
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint }, idempotencyKey: "structured-prompt-too-long");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_PROMPT_UNSUPPORTED",
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync());
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync());
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Approved_render_rejects_oversized_character_context_without_snapshot_job_or_usage()
    {
        // Production render must account for the selected character bible just
        // as legacy shot generation does, before any cost or clip reservation.
        // The fake provider never submits paid work; workers are disabled.
        using var factory = new MovieStructuredPromptBudgetFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Character Production", sceneDurationSeconds: 5);
        var shotId = fixture.Shot.Id;

        var storyboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{storyboard.Id}/review",
            new { approve = true });
        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe,
                sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"approved\"}" });
        var approvedKeyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{keyframe.Id}/review",
            new { approve = true });
        var motion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/motion-preview",
            new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{motion.Id}/review",
            new { approve = true });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var quoteProvider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(
            db, shotId, fixture.Owner.User.Id);
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(
            db, quoteProvider.Key, Assert.IsType<string>(quoteProvider.SceneClipPricingModelKey));
        using var quoteResponse = await client.GetAsync(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=720p&qualityTier=Standard");
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = (await quoteResponse.Content.ReadFromJsonAsync<MovieProductionPreflightDto>())!;
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(quote.PriceIntent);
        quoteProvider.SupportsProductionShotPrompt = false; // Simulate an adapter limited to the original structured payload.
        var shot = await db.MovieShots
            .Include(item => item.Scene).ThenInclude(item => item.MovieProject).ThenInclude(item => item.Guide)
            .SingleAsync(item => item.Id == shotId);
        shot.Description = "Liora crosses the courtyard.";
        var now = DateTime.UtcNow;
        db.MovieCharacters.Add(new MovieCharacter
        {
            Id = Guid.NewGuid(),
            MovieProjectId = shot.Scene.MovieProjectId,
            Name = "Liora",
            Description = new string('L', 1_500),
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();

        var movie = shot.Scene.MovieProject;
        var title = "Continuity render";
        var guide = movie.Guide is null ? null : JsonSerializer.Serialize(new
        {
            movie.Guide.VisualLanguage, movie.Guide.CameraLanguage,
            movie.Guide.ColorAndLighting, movie.Guide.SoundAndNarration,
            movie.Guide.ContinuityRules,
        });
        var sceneJson = JsonSerializer.Serialize(new
        {
            shot.Scene.Title, shot.Scene.Summary, shot.Scene.DurationSeconds,
        });
        var shotJson = JsonSerializer.Serialize(new
        {
            shot.Description, shot.Purpose, shot.Subjects,
            shot.CameraAndFraming, shot.CameraMotion, shot.DurationSeconds,
        });
        var plainLength = (long)title.Length
            + (movie.Style?.Trim().Length ?? 0)
            + (movie.AdditionalInstructions?.Trim().Length ?? 0)
            + (guide?.Length ?? 0) + sceneJson.Length + shotJson.Length;
        var provider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        provider.SceneClipPromptMaxCharacters = checked((int)plainLength + 50);
        var continuity = scope.ServiceProvider.GetRequiredService<IMovieCharacterContinuityService>();
        var preview = await continuity.BuildSnapshotForTargetAsync(
            movie.Id, shot.Scene.Id, shot.Id, persist: false);
        Assert.Contains("Liora", preview.SnapshotJson, StringComparison.Ordinal);
        Assert.True(preview.SnapshotJson.Trim().Length > 50);

        var snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync();
        var versionsBefore = await db.MovieProductionVersions.CountAsync();
        var clipsBefore = await db.MovieClips.CountAsync();
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, title,
                targetResolution = "720p", qualityTier = "Standard",
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint }, idempotencyKey: "approved-character-prompt-overflow");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_PROMPT_UNSUPPORTED",
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(snapshotsBefore, await db.MovieCharacterContinuitySnapshots.CountAsync());
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync());
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync());
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }
}
