using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieApprovedQuoteConfirmationTests
{
    [Fact]
    public async Task Fresh_render_with_tampered_maximum_usd_is_rejected_before_any_generation_or_override_write()
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Tampered approved quote", sceneDurationSeconds: 5);
        var source = await MovieOperationalFixtures.CreateApprovedMotionPreviewAsync(client, movie.Shot.Id);

        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<TaslimDbContext>();
        await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(db, movie.Shot.Id, movie.Owner.User.Id);
        var provider = Assert.IsType<FakeMovieVideoProvider>(services.GetRequiredService<IMovieVideoProvider>());
        var modelKey = Assert.IsType<string>(provider.SceneClipPricingModelKey);
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(db, provider.Key, modelKey);

        var preflightPath = $"/api/movie-studio/shots/{movie.Shot.Id}/production/preflight"
            + $"?sourceVersionId={source.Id}&targetResolution=1080p&qualityTier=Standard";
        using var preflightResponse = await client.GetAsync(preflightPath);
        Assert.Equal(HttpStatusCode.OK, preflightResponse.StatusCode);
        var preflight = await preflightResponse.Content.ReadFromJsonAsync<MovieProductionPreflightDto>();
        Assert.NotNull(preflight);
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(preflight!.PriceIntent);

        var projectId = movie.Project.Project.Id;
        var shotId = movie.Shot.Id;
        var snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == projectId);
        var clipsBefore = await db.MovieClips.CountAsync(item => item.MovieProjectId == projectId);
        var versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId);
        var transitionsBefore = await db.Set<MovieProductionStageTransition>().CountAsync(item => item.MovieShotId == shotId);
        var jobsBefore = await db.GenerationJobs.CountAsync();
        var usageBefore = await db.UsageTransactions.CountAsync();
        var overrideAuditsBefore = await db.MovieReferenceReadinessOverrideAudits.CountAsync();
        var providerCallsBefore = services.GetRequiredService<FakeProviderCallLog>().Calls(FakeProviderKind.Movie);

        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client,
            HttpMethod.Post,
            $"/api/movie-studio/shots/{shotId}/production/render",
            new
            {
                sourceVersionId = source.Id,
                label = "Tampered quote",
                targetResolution = "1080p",
                qualityTier = DirectorQualityLevels.Standard,
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd + 0.01m,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint,
                allowReferenceReadinessOverride = true,
                referenceReadinessOverrideReason = "quote mismatch must not leave an audit",
            },
            idempotencyKey: "approved-quote-amount-tampered");

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("MOVIE_PRODUCTION_QUOTE_STALE",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(snapshotsBefore,
            await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == projectId));
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync(item => item.MovieProjectId == projectId));
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.Equal(transitionsBefore,
            await db.Set<MovieProductionStageTransition>().CountAsync(item => item.MovieShotId == shotId));
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(overrideAuditsBefore, await db.MovieReferenceReadinessOverrideAudits.CountAsync());
        Assert.Equal(providerCallsBefore,
            services.GetRequiredService<FakeProviderCallLog>().Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Stale_selected_model_quote_is_rejected_when_only_its_route_disappears_and_other_model_has_same_maximum()
    {
        // A route for the same provider but a different model must never price
        // or authorize this selected model. The worker is disabled; this test
        // exercises admission only and cannot call a video provider.
        using var factory = new MovieOperationalNoWorkerFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Reject other-model pricing", sceneDurationSeconds: 5);

        string providerKey;
        string selectedModelKey;
        string differentModelKey;
        var generatePath = $"/api/movie-studio/shots/{movie.Shot.Id}/generate";
        const string title = "Do not queue using another model's quote";
        Guid selectedModelRouteId;
        Guid differentModelRouteId;
        decimal? sharedMaximumPricePerSecond;
        int snapshotsBefore;
        int clipsBefore;
        int takesBefore;
        int versionsBefore;
        int transitionsBefore;
        int jobsBefore;
        int usageBefore;
        int ledgerEntriesBefore;
        int overrideAuditsBefore;
        int providerCallsBefore;
        using (var scope = factory.Services.CreateScope())
        {
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<TaslimDbContext>();
            var provider = services.GetRequiredService<IMovieVideoProvider>();
            providerKey = provider.Key;
            selectedModelKey = Assert.IsType<string>(provider.SceneClipPricingModelKey);
            differentModelKey = selectedModelKey + "-unverified";
            var selectedModelRoute = await MovieOperationalFixtures.AddMoviePricingRouteAsync(
                db, providerKey, selectedModelKey,
                basePriceUsdPerSecondMin: 0.001m,
                basePriceUsdPerSecondMax: 0.002m);
            selectedModelRouteId = selectedModelRoute.Id;
            sharedMaximumPricePerSecond = selectedModelRoute.BasePriceUsdPerSecondMax;
            var differentModelRoute = await MovieOperationalFixtures.AddMoviePricingRouteAsync(
                db, providerKey, differentModelKey,
                basePriceUsdPerSecondMin: 0.001m,
                basePriceUsdPerSecondMax: 0.002m);
            differentModelRouteId = differentModelRoute.Id;
            Assert.Equal(sharedMaximumPricePerSecond, differentModelRoute.BasePriceUsdPerSecondMax);

            snapshotsBefore = await db.MovieCharacterContinuitySnapshots.CountAsync(
                item => item.MovieProjectId == movie.Project.Project.Id);
            clipsBefore = await db.MovieClips.CountAsync(
                item => item.MovieProjectId == movie.Project.Project.Id);
            takesBefore = await db.MovieTakes.CountAsync(item => item.MovieShotId == movie.Shot.Id);
            versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == movie.Shot.Id);
            transitionsBefore = await db.Set<MovieProductionStageTransition>().CountAsync(item => item.MovieShotId == movie.Shot.Id);
            jobsBefore = await db.GenerationJobs.CountAsync();
            usageBefore = await db.UsageTransactions.CountAsync();
            ledgerEntriesBefore = await db.CreditLedgerEntries.CountAsync();
            overrideAuditsBefore = await db.MovieReferenceReadinessOverrideAudits.CountAsync();
            providerCallsBefore = services.GetRequiredService<FakeProviderCallLog>()
                .Calls(FakeProviderKind.Movie);
        }

        // Obtain a real confirmation against the selected model's priced route,
        // then remove only that route while the different model's identical
        // maximum remains available. Amount drift alone cannot make this stale.
        var confirmedRequest = await MovieOperationalFixtures.BuildConfirmedMovieGenerationRequestAsync(
            factory, generatePath, new { title });
        Assert.Equal(selectedModelKey, confirmedRequest["expectedProviderModelKey"].GetString());
        var quotedAmount = confirmedRequest["expectedProviderCostUsd"].GetDecimal();
        var quotedIntent = JsonSerializer.Deserialize<MovieGenerationCostRequest>(
            confirmedRequest["expectedPriceIntent"].GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(quotedAmount > 0m);
        Assert.Equal(
            MovieClipPricedIntent.CreateQuoteFingerprint(providerKey, selectedModelKey, quotedIntent, quotedAmount),
            confirmedRequest["expectedQuoteFingerprint"].GetString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var selectedModelRoute = await db.ProviderCapabilityPricings
                .SingleAsync(item => item.Id == selectedModelRouteId);
            db.ProviderCapabilityPricings.Remove(selectedModelRoute);
            await db.SaveChangesAsync();
            Assert.False(await db.ProviderCapabilityPricings.AnyAsync(item =>
                item.ProviderKey == providerKey && item.ModelKey == selectedModelKey));
            var survivingOtherModelRoute = await db.ProviderCapabilityPricings
                .SingleAsync(item => item.Id == differentModelRouteId);
            Assert.Equal(differentModelKey, survivingOtherModelRoute.ModelKey);
            Assert.Equal(sharedMaximumPricePerSecond, survivingOtherModelRoute.BasePriceUsdPerSecondMax);
        }

        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client,
            HttpMethod.Post,
            generatePath,
            confirmedRequest,
            idempotencyKey: "movie-wrong-model-price-must-not-queue");

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("MOVIE_SCENE_QUOTE_STALE",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var verify = factory.Services.CreateScope();
        var verifyServices = verify.ServiceProvider;
        var verifyDb = verifyServices.GetRequiredService<TaslimDbContext>();
        Assert.Equal(snapshotsBefore, await verifyDb.MovieCharacterContinuitySnapshots.CountAsync(
            item => item.MovieProjectId == movie.Project.Project.Id));
        Assert.Equal(clipsBefore, await verifyDb.MovieClips.CountAsync(
            item => item.MovieProjectId == movie.Project.Project.Id));
        Assert.Equal(takesBefore, await verifyDb.MovieTakes.CountAsync(item => item.MovieShotId == movie.Shot.Id));
        Assert.Equal(versionsBefore, await verifyDb.MovieProductionVersions.CountAsync(item => item.MovieShotId == movie.Shot.Id));
        Assert.Equal(transitionsBefore, await verifyDb.Set<MovieProductionStageTransition>().CountAsync(item => item.MovieShotId == movie.Shot.Id));
        Assert.Equal(jobsBefore, await verifyDb.GenerationJobs.CountAsync());
        Assert.Equal(usageBefore, await verifyDb.UsageTransactions.CountAsync());
        Assert.Equal(ledgerEntriesBefore, await verifyDb.CreditLedgerEntries.CountAsync());
        Assert.Equal(overrideAuditsBefore, await verifyDb.MovieReferenceReadinessOverrideAudits.CountAsync());
        Assert.Equal(providerCallsBefore, verifyServices.GetRequiredService<FakeProviderCallLog>()
            .Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Replay_with_missing_canonical_version_fails_closed_without_duplicate_reservation_or_clip()
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using (var setup = factory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Incomplete approved linkage replay", sceneDurationSeconds: 5);
        var source = await MovieOperationalFixtures.CreateApprovedMotionPreviewAsync(client, movie.Shot.Id);

        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<TaslimDbContext>();
        var provider = Assert.IsType<FakeMovieVideoProvider>(services.GetRequiredService<IMovieVideoProvider>());
        var modelKey = Assert.IsType<string>(provider.SceneClipPricingModelKey);
        await MovieProductionReferenceFixture.AddRenderableApprovedKeyframeAsync(
            db, movie.Shot.Id, movie.Owner.User.Id);
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(db, provider.Key, modelKey);

        var preflightPath = $"/api/movie-studio/shots/{movie.Shot.Id}/production/preflight"
            + $"?sourceVersionId={source.Id}&targetResolution=1080p&qualityTier=Standard";
        using var preflightResponse = await client.GetAsync(preflightPath);
        Assert.Equal(HttpStatusCode.OK, preflightResponse.StatusCode);
        var preflight = await preflightResponse.Content.ReadFromJsonAsync<MovieProductionPreflightDto>();
        Assert.NotNull(preflight);
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(preflight!.PriceIntent);
        const string idempotencyKey = "approved-incomplete-link-replay";
        var renderPath = $"/api/movie-studio/shots/{movie.Shot.Id}/production/render";
        var payload = new
        {
            sourceVersionId = source.Id,
            label = "Recover canonical linkage",
            targetResolution = "1080p",
            qualityTier = DirectorQualityLevels.Standard,
            confirmationAccepted = true,
            expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
            expectedQuoteFingerprint = priceIntent.QuoteFingerprint,
        };

        using var accepted = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, payload, idempotencyKey: idempotencyKey);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var canonical = await accepted.Content.ReadFromJsonAsync<MovieProductionRenderResponse>();
        Assert.NotNull(canonical);

        var canonicalVersion = await db.MovieProductionVersions.SingleAsync(
            item => item.GenerationJobId == canonical!.Job.Id);
        var transitions = await db.Set<MovieProductionStageTransition>()
            .Where(item => item.MovieProductionVersionId == canonicalVersion.Id)
            .ToListAsync();
        db.Set<MovieProductionStageTransition>().RemoveRange(transitions);
        db.MovieProductionVersions.Remove(canonicalVersion);
        await db.SaveChangesAsync();

        var snapshotsBeforeReplay = await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == movie.Project.Project.Id);
        var clipsBeforeReplay = await db.MovieClips.CountAsync(item => item.MovieProjectId == movie.Project.Project.Id);
        var versionsBeforeReplay = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == movie.Shot.Id);
        var transitionsBeforeReplay = await db.Set<MovieProductionStageTransition>().CountAsync(item => item.MovieShotId == movie.Shot.Id);
        var jobsBeforeReplay = await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == idempotencyKey);
        var usageBeforeReplay = await db.UsageTransactions.CountAsync();
        var providerCallsBeforeReplay = services.GetRequiredService<FakeProviderCallLog>().Calls(FakeProviderKind.Movie);

        using var replay = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, payload, idempotencyKey: idempotencyKey);

        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Contains("IDEMPOTENCY_INCOMPLETE",
            await replay.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(snapshotsBeforeReplay,
            await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == movie.Project.Project.Id));
        Assert.Equal(clipsBeforeReplay, await db.MovieClips.CountAsync(item => item.MovieProjectId == movie.Project.Project.Id));
        Assert.Equal(versionsBeforeReplay, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == movie.Shot.Id));
        Assert.Equal(transitionsBeforeReplay,
            await db.Set<MovieProductionStageTransition>().CountAsync(item => item.MovieShotId == movie.Shot.Id));
        Assert.Equal(jobsBeforeReplay, await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == idempotencyKey));
        Assert.Equal(usageBeforeReplay, await db.UsageTransactions.CountAsync());
        Assert.Equal(providerCallsBeforeReplay,
            services.GetRequiredService<FakeProviderCallLog>().Calls(FakeProviderKind.Movie));
    }
}
