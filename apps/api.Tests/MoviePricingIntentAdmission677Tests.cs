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

        var confirmed = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "Legacy native defaults" });
        var quotedIntent = JsonSerializer.Deserialize<MovieGenerationCostRequest>(
            confirmed["expectedPriceIntent"].GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var quotedProviderKey = confirmed["expectedProviderKey"].GetString()!;
        var quotedModelKey = confirmed["expectedProviderModelKey"].GetString()!;
        Assert.Equal("fake-movie", quotedProviderKey);
        Assert.Equal("fake-model", quotedModelKey);
        Assert.Equal(quotedMaximum, confirmed["expectedProviderCostUsd"].GetDecimal());
        Assert.Equal(
            MovieClipPricedIntent.CreateQuoteFingerprint(
                quotedProviderKey, quotedModelKey, quotedIntent, quotedMaximum),
            confirmed["expectedQuoteFingerprint"].GetString());

        // An omitted profile retains the legacy 1080p/1080p/Standard/native quote.
        var response = await MovieOperationalFixtures.PostAsync<MovieStudioGenerationResponse>(
            client, path, confirmed, idempotencyKey: $"movie-priced-default-{Guid.NewGuid():N}");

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
            expectedPriceIntent = new MovieGenerationCostRequest(5, "1080p", "1080p", "Standard", "native"),
            expectedQuoteFingerprint = MovieClipPricedIntent.CreateQuoteFingerprint(
                "fake-movie",
                "fake-model",
                new MovieGenerationCostRequest(5, "1080p", "1080p", "Standard", "native"),
                0.01m),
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

    [Fact]
    public async Task Accepted_generation_without_a_complete_quote_fails_before_any_paid_write()
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie unbound accepted quote");
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        using var baselineScope = factory.Services.CreateScope();
        var ledgerEntriesBefore = await baselineScope.ServiceProvider.GetRequiredService<TaslimDbContext>()
            .CreditLedgerEntries.AsNoTracking().CountAsync();
        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, new { title = "Unbound accepted quote", confirmationAccepted = true });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MOVIE_SCENE_QUOTE_REQUIRED", body, StringComparison.Ordinal);
        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();
        Assert.Equal(0, provider.SubmitCalls);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MovieClips.AsNoTracking().ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().ToListAsync());
        Assert.Equal(ledgerEntriesBefore, await db.CreditLedgerEntries.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Quote_amount_mismatch_and_changed_price_intent_fail_before_job_clip_reservation_or_provider_call()
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie stale quote intent");
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();

        var amountMismatch = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "Changed quote amount" });
        using var baselineScope = factory.Services.CreateScope();
        var ledgerEntriesBefore = await baselineScope.ServiceProvider.GetRequiredService<TaslimDbContext>()
            .CreditLedgerEntries.AsNoTracking().CountAsync();
        var expectedAmount = amountMismatch["expectedProviderCostUsd"].GetDecimal() + 0.01m;
        var expectedIntent = JsonSerializer.Deserialize<MovieGenerationCostRequest>(
            amountMismatch["expectedPriceIntent"].GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var providerKey = amountMismatch["expectedProviderKey"].GetString()!;
        var modelKey = amountMismatch["expectedProviderModelKey"].GetString()!;
        amountMismatch["expectedProviderCostUsd"] = JsonSerializer.SerializeToElement(expectedAmount);
        amountMismatch["expectedQuoteFingerprint"] = JsonSerializer.SerializeToElement(
            MovieClipPricedIntent.CreateQuoteFingerprint(providerKey, modelKey, expectedIntent, expectedAmount));

        using (var response = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, amountMismatch))
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("MOVIE_SCENE_QUOTE_STALE", body, StringComparison.Ordinal);
        }

        var intentMismatch = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "Changed price-affecting intent" });
        intentMismatch["targetResolution"] = JsonSerializer.SerializeToElement("720p");
        using (var response = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, intentMismatch))
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("MOVIE_SCENE_QUOTE_STALE", body, StringComparison.Ordinal);
        }

        Assert.Equal(0, provider.SubmitCalls);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MovieClips.AsNoTracking().ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().ToListAsync());
        Assert.Equal(ledgerEntriesBefore, await db.CreditLedgerEntries.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Reused_idempotency_key_rejects_a_changed_accepted_quote_without_second_job_or_reservation()
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie quote replay binding");
        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var idempotencyKey = $"movie-quote-replay-{Guid.NewGuid():N}";
        var confirmed = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = "Quote replay" });
        _ = await MovieOperationalFixtures.PostAsync<MovieStudioGenerationResponse>(
            client, path, confirmed, idempotencyKey: idempotencyKey);

        using var beforeScope = factory.Services.CreateScope();
        var beforeDb = beforeScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var jobsBefore = await beforeDb.GenerationJobs.AsNoTracking().CountAsync();
        var clipsBefore = await beforeDb.MovieClips.AsNoTracking().CountAsync();
        var usageBefore = await beforeDb.UsageTransactions.AsNoTracking().CountAsync();
        var ledgerBefore = await beforeDb.CreditLedgerEntries.AsNoTracking().CountAsync();
        var amount = confirmed["expectedProviderCostUsd"].GetDecimal() + 0.01m;
        var priceIntent = JsonSerializer.Deserialize<MovieGenerationCostRequest>(
            confirmed["expectedPriceIntent"].GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        confirmed["expectedProviderCostUsd"] = JsonSerializer.SerializeToElement(amount);
        confirmed["expectedQuoteFingerprint"] = JsonSerializer.SerializeToElement(
            MovieClipPricedIntent.CreateQuoteFingerprint(
                confirmed["expectedProviderKey"].GetString()!,
                confirmed["expectedProviderModelKey"].GetString()!,
                priceIntent,
                amount));

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, path, confirmed, idempotencyKey: idempotencyKey);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(MovieStudioClipIdempotency.ReusedCode, body, StringComparison.Ordinal);
        Assert.Equal(0, ((FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>()).SubmitCalls);
        Assert.Equal(jobsBefore, await beforeDb.GenerationJobs.AsNoTracking().CountAsync());
        Assert.Equal(clipsBefore, await beforeDb.MovieClips.AsNoTracking().CountAsync());
        Assert.Equal(usageBefore, await beforeDb.UsageTransactions.AsNoTracking().CountAsync());
        Assert.Equal(ledgerBefore, await beforeDb.CreditLedgerEntries.AsNoTracking().CountAsync());
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task Adapter_duration_boundary_is_checked_before_priced_admission(int durationSeconds, bool admitted)
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: $"Movie duration admission {durationSeconds}");
        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();
        provider.MaxSceneClipDurationSeconds = 10;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var shot = await db.MovieShots.SingleAsync(item => item.Id == fixture.Shot.Id);
            shot.DurationSeconds = durationSeconds;
            await db.SaveChangesAsync();
        }

        var path = $"/api/movie-studio/shots/{fixture.Shot.Id}/generate";
        var confirmed = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, path, new { title = $"Duration {durationSeconds}" });
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var jobsBefore = await verifyDb.GenerationJobs.AsNoTracking().CountAsync();
        var ledgerBefore = await verifyDb.CreditLedgerEntries.AsNoTracking().CountAsync();
        if (!admitted)
        {
            using var response = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, confirmed);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED", body, StringComparison.Ordinal);
            Assert.Equal(jobsBefore, await verifyDb.GenerationJobs.AsNoTracking().CountAsync());
            Assert.Empty(await verifyDb.MovieClips.AsNoTracking().ToListAsync());
            Assert.Empty(await verifyDb.UsageTransactions.AsNoTracking().ToListAsync());
            Assert.Equal(ledgerBefore, await verifyDb.CreditLedgerEntries.AsNoTracking().CountAsync());
            Assert.Equal(0, provider.SubmitCalls);
            return;
        }

        var queued = await MovieOperationalFixtures.PostAsync<MovieStudioGenerationResponse>(client, path, confirmed);
        Assert.NotEqual(Guid.Empty, queued.ClipId);
        Assert.Single(await verifyDb.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Single(await verifyDb.MovieClips.AsNoTracking().ToListAsync());
        Assert.Equal(0, provider.SubmitCalls);
    }

    [Theory]
    [InlineData(1, false, 0, "MOVIE_GENERATION_OPTIONS_UNSUPPORTED")]
    [InlineData(0, true, 0, "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED")]
    [InlineData(0, false, 1, "MOVIE_GENERATION_OPTIONS_UNSUPPORTED")]
    public async Task Retry_and_upscale_pass_requests_are_rejected_before_any_priced_write(
        int retryAttempts,
        bool upscalingRequested,
        int upscalePasses,
        string expectedErrorCode)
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
        var confirmed = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(factory, path, payload);
        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post, path, confirmed);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expectedErrorCode, body, StringComparison.Ordinal);
        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();
        Assert.Equal(0, provider.SubmitCalls);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MovieClips.AsNoTracking().ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().ToListAsync());
    }
}
