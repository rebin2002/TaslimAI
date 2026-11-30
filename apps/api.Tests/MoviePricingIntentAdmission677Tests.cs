using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Usage;
using Xunit;
using Xunit.Abstractions;

namespace Taslim.Api.Tests;

public sealed class MoviePricingIntentAdmission677Tests(ITestOutputHelper output)
{
    [Fact]
    public async Task Legacy_native_defaults_are_quoted_persisted_and_submitted_unchanged()
    {
        using var factory = new MovieOperationalApiFactory();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie pricing-intent default admission");
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        decimal quotedMaximum;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await MovieOperationalFixtures.AddMoviePricingRouteAsync(
                db, "fake-movie", "fake-model", 0.01m, 0.02m, 0.01m, 0.02m);
            var shot = await db.MovieShots
                .Include(item => item.Scene)
                .ThenInclude(item => item.MovieProject)
                .SingleAsync(item => item.Id == fixture.Shot.Id);
            var durationSeconds = shot.DurationSeconds
                ?? shot.Scene.DurationSeconds
                ?? Math.Min(shot.Scene.MovieProject.DurationSeconds, 60);
            var estimator = scope.ServiceProvider.GetRequiredService<IMovieGenerationCostEstimator>();
            var estimate = await estimator.EstimateAsync(
                new MovieGenerationCostRequest(
                    durationSeconds,
                    "1080p",
                    "1080p",
                    shot.Scene.MovieProject.QualityLevel,
                    "native",
                    0,
                    false,
                    0),
                "fake-movie",
                selectedModelKey: "fake-model");
            Assert.True(estimate.IsEstimated, estimate.Reason);
            Assert.NotNull(estimate.MaximumAmountUsd);
            quotedMaximum = estimate.MaximumAmountUsd!.Value;
        }

        // An omitted profile retains the legacy 1080p/1080p/Standard/native quote.
        var response = await MovieOperationalFixtures.PostAsync<MovieStudioGenerationResponse>(
            client, path, new { title = "Legacy native defaults" }, idempotencyKey: $"movie-priced-default-{Guid.NewGuid():N}");

        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();
        for (var attempt = 0; attempt < 100 && provider.SubmitCalls == 0; attempt++)
            await Task.Delay(50);
        var invocation = Assert.Single(provider.CapturedRequests);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await verifyDb.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == response.Job.Id);
        var input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson)!;

        Assert.Equal("fake-movie", input.SelectedProviderKey);
        Assert.Equal("fake-model", input.SelectedProviderModelKey);
        Assert.Equal("1080p", input.SourceResolution);
        Assert.Equal("1080p", input.TargetResolution);
        Assert.Equal("standard", input.QualityTier);
        Assert.Equal("native", input.ProcessingPath);
        Assert.False(input.UpscalingRequested);
        Assert.Equal(quotedMaximum, job.EstimatedProviderCostUsd);
        Assert.Equal(input.SourceResolution, invocation.SourceResolution);
        Assert.Equal(input.TargetResolution, invocation.TargetResolution);
        Assert.Equal(input.QualityTier, invocation.QualityTier);
        Assert.Equal(input.ProcessingPath, invocation.ProcessingPath);
        Assert.Equal(input.SelectedProviderKey, invocation.SelectedProviderKey);
        Assert.Equal(input.SelectedProviderModelKey, invocation.SelectedProviderModelKey);
        Assert.Null(invocation.MasterResolution);
        Assert.False(invocation.UpscalingRequested);
        output.WriteLine(
            $"fake invocation: provider={provider.Key}; model={provider.SceneClipPricingModelKey}; " +
            $"quoteMaxUsd={quotedMaximum}; source={input.SourceResolution}; target={input.TargetResolution}; " +
            $"quality={input.QualityTier}; path={input.ProcessingPath}; upscale={input.UpscalingRequested}; " +
            $"calls={provider.SubmitCalls}");
    }

    [Fact]
    public async Task Unsupported_profile_is_rejected_before_job_clip_reservation_or_provider_call()
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie unsupported priced profile");
        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();
        provider.SceneClipCostIntentSupported = false;
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var payload = new
        {
            title = "Unsupported priced profile",
            sourceResolution = "720p",
            targetResolution = "2160p",
            qualityTier = "Studio",
            processingPath = "native",
        };
        var confirmed = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(factory, path, payload);
        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, confirmed);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED", body, StringComparison.Ordinal);
        Assert.Equal(0, provider.SubmitCalls);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MovieClips.AsNoTracking().ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Missing_model_specific_pricing_fails_closed_without_creating_a_clip_or_reservation()
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie missing pricing route");
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var payload = new
        {
            title = "Missing pricing route",
            sourceResolution = "1080p",
            targetResolution = "1080p",
            qualityTier = "Standard",
            processingPath = "native",
            confirmationAccepted = true,
            expectedProviderKey = "fake-movie",
            expectedProviderModelKey = "fake-model",
            expectedProviderCostUsd = 0.01m,
        };
        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, payload);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_SCENE_QUOTE_STALE", body, StringComparison.Ordinal);
        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();
        Assert.Equal(0, provider.SubmitCalls);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MovieClips.AsNoTracking().ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(1, false, 0)]
    [InlineData(0, true, 0)]
    [InlineData(0, false, 1)]
    public async Task Retry_and_upscale_pass_requests_are_rejected_before_any_priced_write(
        int retryAttempts,
        bool upscalingRequested,
        int upscalePasses)
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie unsupported retry or upscale");
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var payload = new
        {
            title = "Unsupported retry/upscale",
            retryAttempts,
            upscalingRequested,
            upscalePasses,
        };
        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, payload);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED", body, StringComparison.Ordinal);
        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();
        Assert.Equal(0, provider.SubmitCalls);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MovieClips.AsNoTracking().ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().ToListAsync());
    }
}
