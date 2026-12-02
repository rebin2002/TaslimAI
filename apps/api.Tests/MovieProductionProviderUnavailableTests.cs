using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieProductionProviderUnavailableTests
{
    [Fact]
    public async Task Approved_render_rejects_provider_unavailable_after_preview_without_clip_job_or_usage_write()
    {
        // Prepare a fully approved source while the synthetic adapter is ready.
        // Flipping availability afterwards exercises admission at queue time.
        using var factory = new MovieClipDurationApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Approved render provider unavailable", sceneDurationSeconds: 5);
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
        var calls = scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>();
        var priceIntent = await ReadCurrentPriceIntentAsync(
            scope.ServiceProvider, client, shotId, approvedMotion.Id, fixture.Owner.User.Id);
        var versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId);
        var transactionsBefore = await db.UsageTransactions.CountAsync();

        scope.ServiceProvider.GetRequiredService<FakeProviderScenarioCatalog>()[FakeProviderKind.Movie] =
            FakeProviderScenario.AllProvidersUnavailable;

        // The read-only preview must not claim the approved render is safe
        // when the selected adapter becomes unavailable after source approval.
        // A valid five-second clip remains within the duration range, so this
        // explicitly exercises provider readiness rather than duration rejection.
        using var preflightResponse = await client.GetAsync(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceProductionVersionId={approvedMotion.Id}&targetResolution=720p&qualityTier=Standard&confirmationAccepted=true");
        Assert.Equal(HttpStatusCode.OK, preflightResponse.StatusCode);
        var preview = (await preflightResponse.Content.ReadFromJsonAsync<MovieProductionPreflightDto>())!;
        Assert.False(preview.CanProceed);
        // The read-only endpoint must bind the documented source alias, rather
        // than quietly losing the selected approved motion version.
        Assert.Equal(approvedMotion.Id, preview.SourceProductionVersionId);
        Assert.Contains(preview.Checks, check =>
            check.Key == MovieProductionPreflightCheckKeys.MotionPreview
            && check.Required && check.Satisfied);
        Assert.Contains(preview.Checks, check =>
            check.Key == MovieProductionPreflightCheckKeys.ProviderAdmission
            && check.Required && !check.Satisfied
            && check.Detail.Contains("unavailable", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(preview.Checks, check =>
            check.Key == MovieProductionPreflightCheckKeys.ClipDuration
            && check.Required && check.Satisfied);
        // Conflicting source identifiers must not silently select one version.
        // Even this invalid GET must remain provider-free and write-free.
        using var conflictingPreview = await client.GetAsync(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceVersionId={Guid.NewGuid()}&sourceProductionVersionId={approvedMotion.Id}&confirmationAccepted=true");
        Assert.Equal(HttpStatusCode.BadRequest, conflictingPreview.StatusCode);
        Assert.Contains("MOVIE_PREFLIGHT_SOURCE_CONFLICT",
            await conflictingPreview.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.Equal(transactionsBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));

        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, label = "Must not queue",
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint }, idempotencyKey: "approved-provider-unavailable");

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("MOVIE_PROVIDER_UNAVAILABLE",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.False(await db.MovieClips.AnyAsync(item => item.MovieProjectId == fixture.Project.Project.Id));
        Assert.False(await db.GenerationJobs.AnyAsync(item => item.IdempotencyKey == "approved-provider-unavailable"));
        Assert.Equal(transactionsBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approved_render_rejects_unsupported_single_clip_duration_without_persisting_or_reserving_usage(bool confirmationAccepted)
    {
        // The production route must enforce the selected adapter's per-clip
        // duration range even when an approved source already exists.
        // This does not call a paid provider or execute a generation worker.
        using var factory = new MovieClipDurationApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Approved render unsupported duration", sceneDurationSeconds: 5);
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
        var calls = scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>();
        var priceIntent = await ReadCurrentPriceIntentAsync(
            scope.ServiceProvider, client, shotId, approvedMotion.Id, fixture.Owner.User.Id);
        var shot = await db.MovieShots.SingleAsync(item => item.Id == fixture.Shot.Id);
        shot.DurationSeconds = 11;
        await db.SaveChangesAsync();
        var versionCountBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId);
        var transactionCountBefore = await db.UsageTransactions.CountAsync();

        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, label = "Do not queue unsupported clip",
                targetResolution = "720p", qualityTier = "Standard",
                confirmationAccepted,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint }, idempotencyKey: $"approved-duration-unsupported-11-{confirmationAccepted}");

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("MOVIE_CLIP_DURATION_UNSUPPORTED",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionCountBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.False(await db.MovieClips.AnyAsync(item => item.MovieProjectId == fixture.Project.Project.Id));
        Assert.False(await db.GenerationJobs.AnyAsync(item => item.IdempotencyKey == $"approved-duration-unsupported-11-{confirmationAccepted}"));
        Assert.Equal(transactionCountBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }
    [Fact]
    public async Task Approved_render_rejects_unsupported_priced_execution_intent_without_persisting_or_reserving_usage()
    {
        // The production route must reject a priced output profile that its selected
        // adapter cannot honor, even with an approved source and cost confirmation.
        // This does not call a paid provider or execute a generation worker.
        using var factory = new MovieClipIntentDeniedApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Approved render unsupported priced intent", sceneDurationSeconds: 5);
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
        var calls = scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>();
        var provider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        provider.SceneClipCostIntentSupported = true;
        var priceIntent = await ReadCurrentPriceIntentAsync(
            scope.ServiceProvider, client, shotId, approvedMotion.Id, fixture.Owner.User.Id);
        provider.SceneClipCostIntentSupported = false;
        var versionCountBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId);
        var transactionCountBefore = await db.UsageTransactions.CountAsync();

        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, label = "Do not queue unsupported output",
                targetResolution = "720p", qualityTier = "Standard",
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint }, idempotencyKey: "approved-cost-intent-unsupported");

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionCountBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.False(await db.MovieClips.AnyAsync(item => item.MovieProjectId == fixture.Project.Project.Id));
        Assert.False(await db.GenerationJobs.AnyAsync(item => item.IdempotencyKey == "approved-cost-intent-unsupported"));
        Assert.Equal(transactionCountBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Approved_render_rejects_unverified_or_non_scene_clip_adapter_without_side_effects(
        bool missingDurationContract)
    {
        // Preflight and queue must share the selected adapter's declared
        // scene-clip contract. Neither a missing duration range nor a provider
        // that supports only Quick Movie can authorize a paid render.
        using var factory = new MovieClipDurationApiFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();

        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Approved render requires verified clip adapter", sceneDurationSeconds: 5);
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
        var provider = Assert.IsType<FakeMovieVideoProvider>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        var priceIntent = await ReadCurrentPriceIntentAsync(
            scope.ServiceProvider, client, shotId, approvedMotion.Id, fixture.Owner.User.Id);
        if (missingDurationContract)
            provider.SceneClipDurationRange = null;
        else
            provider.SupportedOperations = [MovieStudioOperations.QuickMovie];

        var versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId);
        var clipsBefore = await db.MovieClips.CountAsync();
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();
        var expectedCode = missingDurationContract
            ? "MOVIE_CLIP_DURATION_UNSUPPORTED" : "MOVIE_PROVIDER_UNAVAILABLE";
        var expectedDecision = missingDurationContract
            ? MovieProductionPreflightDecisionCodes.ClipDurationUnsupported
            : MovieProductionPreflightDecisionCodes.ProviderUnavailable;
        var idempotencyKey = missingDurationContract
            ? "approved-no-clip-duration-contract" : "approved-quick-only-adapter";

        using var previewResponse = await client.GetAsync(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceProductionVersionId={approvedMotion.Id}&targetResolution=720p&qualityTier=Standard&confirmationAccepted=true");
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = (await previewResponse.Content.ReadFromJsonAsync<MovieProductionPreflightDto>())!;
        Assert.False(preview.CanProceed);
        Assert.Equal(expectedDecision, preview.Decision);
        Assert.Equal(expectedCode, preview.RejectionCode);
        Assert.Contains(preview.Checks, check =>
            check.Key == MovieProductionPreflightCheckKeys.ProviderAdmission
            && check.Required && !check.Satisfied);
        Assert.Contains(preview.Checks, check =>
            check.Key == MovieProductionPreflightCheckKeys.ClipDuration
            && check.Required && check.Satisfied == !missingDurationContract);

        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, label = "Do not queue unverified adapter",
                targetResolution = "720p", qualityTier = "Standard",
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint }, idempotencyKey: idempotencyKey);

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains(expectedCode,
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync());
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.False(await db.GenerationJobs.AnyAsync(item => item.IdempotencyKey == idempotencyKey));
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }

    private static async Task<MovieProductionPriceIntentDto> ReadCurrentPriceIntentAsync(
        IServiceProvider services,
        HttpClient client,
        Guid shotId,
        Guid sourceVersionId,
        Guid userId)
    {
        var db = services.GetRequiredService<TaslimDbContext>();
        var provider = Assert.IsType<FakeMovieVideoProvider>(services.GetRequiredService<IMovieVideoProvider>());
        await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(db, shotId, userId);
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(
            db, provider.Key, Assert.IsType<string>(provider.SceneClipPricingModelKey));
        using var response = await client.GetAsync(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceVersionId={sourceVersionId}&targetResolution=720p&qualityTier=Standard");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preflight = (await response.Content.ReadFromJsonAsync<MovieProductionPreflightDto>())!;
        return Assert.IsType<MovieProductionPriceIntentDto>(preflight.PriceIntent);
    }

}
