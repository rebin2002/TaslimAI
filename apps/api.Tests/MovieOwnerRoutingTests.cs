using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;
using static Taslim.Api.Tests.MovieOperationalFixtures;

namespace Taslim.Api.Tests;

public sealed class MovieOwnerRoutingTests
{
    [Fact]
    public async Task Movie_quotes_exclude_older_models_even_when_saved_with_highest_priority()
    {
        var choices = MovieOutputProfile.All.Select(p =>
            new RouteChoice(p.Route, true, 90, 50, 30, [100, 100, 100])).ToArray();
        var state = new RoutingSnapshot("movie-video", Guid.NewGuid(), Rule with { Choices = choices }, 0, 0, [], null);
        var access = new MovieRoutingAccess(Options.Create(new ConfiguredPlatformOwnerOptions()), null!);
        var filtered = await access.ForActorAsync(state, null);
        Assert.Equal(new[] { "sand", "sd26", "sd26flash" }, filtered!.Rule.Choices
            .Where(c => c.Enabled).Select(c => MovieOutputProfile.ByRoute(c.Key)!.Key).OrderBy(k => k).ToArray());
        Assert.All(choices, c => Assert.True(c.Enabled));
    }

    private sealed class Fixture : MovieOperationalApiFactory
    {
        protected override bool WorkerEnabled => false;
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("SAND_API_KEY", "fixture-only");
            builder.UseSetting("ProviderRouting:Seedance:ApiKey", "fixture-only");
        }
    }

    private const string Output = "/api/movie-studio/output";
    private static readonly MovieOutputProfile Sand = MovieOutputProfile.Find("sand")!;
    private static readonly MovieOutputProfile Seed = MovieOutputProfile.Find("sd26")!;
    private static readonly RoutingRule Rule = new("Smart", null, 1m, 10m, 100m, 60, 0, 70,
        [new(Sand.Route, true, 90, 50, 30, [0,80,70]), new(Seed.Route, true, 90, 50, 30, [0,50,90])]);

    private static async Task<ProviderRoutePolicy> ConfigureAsync(IServiceProvider services, AuthResponse owner)
    {
        services.GetRequiredService<IOptions<ConfiguredPlatformOwnerOptions>>().Value.SubjectId = owner.User.Id.ToString();
        var db = services.GetRequiredService<TaslimDbContext>();
        var row = new ProviderRoutePolicy { Department = "movie-video", Revision = Guid.NewGuid(),
            SettingsJson = JsonSerializer.Serialize(Rule), UpdatedUtc = DateTime.UtcNow };
        db.ProviderRoutePolicies.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static async Task<int> MaximumAsync(HttpClient client, string resolution)
    {
        var menu = await client.GetFromJsonAsync<JsonElement>(Output);
        Assert.True(menu.GetProperty("managed").GetBoolean());
        return menu.GetProperty("options").EnumerateArray().Where(o =>
            o.GetProperty("resolution").GetString() == resolution && o.GetProperty("quality").GetString() == "Standard")
            .Select(o => o.GetProperty("maximum").GetInt32()).SingleOrDefault();
    }

    private static async Task<string> DraftAsync(HttpClient client, AuthResponse actor,
        int seconds = 30, string description = "A valley at sunrise.")
    {
        var draft = await PostAsync<MovieStudioProjectResponse>(client, "/api/movie-studio/projects", new {
            workspaceId = actor.PersonalWorkspace.Id, mode = "Quick", title = "Owner test", description,
            durationSeconds = seconds, aspectRatio = "16:9", style = "cinematic", language = "en",
            outputSettings = new { quality = "Standard", resolution = "1080p", audio = false }
        });
        return $"{Output}/{draft.Project.Id}/quick";
    }

    [Fact]
    public async Task Landscape_preference_cannot_raise_standard_card_price_for_quick_or_production_retry()
    {
        using var factory = new Fixture();
        using var client = factory.CreateClient();
        var owner = await RegisterAsync(client, "Owner");
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var row = await ConfigureAsync(services, owner);
        await AdminTestUsers.GrantConfirmedRoleAsync(services, owner.User.Email);
        var db = services.GetRequiredService<TaslimDbContext>();
        row.SettingsJson = JsonSerializer.Serialize(Rule with { MovieSceneModels = new() { ["landscape"] = Seed.Route } });
        await db.SaveChangesAsync();

        var menu = await client.GetFromJsonAsync<JsonElement>(Output);
        decimal Card(string tier) => menu.GetProperty("options").EnumerateArray().Single(o =>
            o.GetProperty("resolution").GetString() == "1080p" && o.GetProperty("quality").GetString() == tier)
            .GetProperty("amounts").GetProperty("7").GetDecimal();
        var standard = Card("Standard");
        Assert.Equal(.728m, standard);
        Assert.Equal(5.660928m, Card("Cinematic"));

        var path = await DraftAsync(client, owner, 7, "A wide shot of a valley at sunrise.");
        var quick = await PostAsync<JsonElement>(client, path, new { confirm = false, confirmNoSpeech = true });
        Assert.Equal("landscape", quick.GetProperty("scene").GetString());
        Assert.Equal(standard, quick.GetProperty("maximumUsd").GetDecimal());

        var routes = services.GetRequiredService<MovieRouteSelector>();
        var plan = new MovieProductionAdaptivePlan("1080p", "1080p", "native", "Standard", null!);
        var route = await routes.SelectAsync(services.GetRequiredService<IMovieVideoProvider>(), plan,
            7, "16:9", default, owner.User.Id, scene: "landscape");
        Assert.Equal(Sand.Key, route.Provider.Key);
        var estimate = await services.GetRequiredService<IMovieGenerationCostEstimator>().EstimateAsync(
            new MovieGenerationCostRequest(7, "1080p", "1080p", "Standard", "native"),
            route.Provider.Key, route.Provider.SceneClipPricingModelKey!, default);
        var retry = MovieProductionQuoteFingerprint.Create(Guid.NewGuid(), Guid.NewGuid(), "16:9", 7,
            route.Provider.Key, route.Provider.SceneClipPricingModelKey, plan, estimate,
            markupPercent: route.Markup, routingRevision: route.Revision);
        Assert.NotNull(retry);
        Assert.Equal(standard, retry.ExpectedMaximumAmountUsd);
        Assert.False(MovieProductionQuoteFingerprint.Matches(retry, Card("Cinematic"), retry.QuoteFingerprint));
        Assert.False(await db.GenerationJobs.AnyAsync());
    }

    [Fact]
    public async Task Only_active_confirmed_owner_admin_gets_long_clips_and_customer_probe_stays_capped()
    {
        using var factory = new Fixture();
        using var client = factory.CreateClient();
        using var other = factory.CreateClient();
        var owner = await RegisterAsync(client, "Owner");
        var admin = await RegisterAsync(other, "Another admin");
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, owner);
        Assert.Equal(12, await MaximumAsync(client, "1080p"));
        await AdminTestUsers.GrantConfirmedRoleAsync(services, owner.User.Email);
        Assert.Equal(30, await MaximumAsync(client, "1080p"));
        Assert.Equal(30, await MaximumAsync(client, "2160p"));
        Assert.Equal(12, await MaximumAsync(other, "1080p"));
        await AdminTestUsers.GrantConfirmedRoleAsync(services, admin.User.Email);
        Assert.Equal(12, await MaximumAsync(other, "1080p"));
        Assert.Equal(0, await MaximumAsync(other, "2160p"));
        var blocked = await SendWithCsrfAsync(other, HttpMethod.Post, await DraftAsync(other, admin),
            new { confirm = false, confirmNoSpeech = true, ownerMovieTest = true });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var preview = await PostAsync<JsonElement>(client, "/api/admin/owner/provider-routing/movie-video/check",
            new { rule = Rule, seconds = 30, ratio = "16:9", resolution = "1080p" });
        Assert.All(preview.GetProperty("results").EnumerateArray(), r => Assert.False(r.TryGetProperty("model", out _)));

        var routes = services.GetRequiredService<MovieRouteSelector>();
        var plan = new MovieProductionAdaptivePlan("2160p", "2160p", "native", "Cinematic", null!);
        var fallback = services.GetRequiredService<IMovieVideoProvider>();
        Assert.Equal(Seed.Key, (await routes.SelectAsync(fallback, plan, 30, "16:9", default, owner.User.Id)).Provider.Key);
        Assert.False((await routes.SelectAsync(fallback, plan, 30, "16:9", default, admin.User.Id)).Provider.IsAvailable);
        Assert.False((await routes.SelectAsync(fallback, plan, 31, "16:9", default, owner.User.Id)).Provider.IsAvailable);
        var db = services.GetRequiredService<TaslimDbContext>();
        var pause = new ProviderRoutePolicy { Department = "all", Revision = Guid.NewGuid(),
            SettingsJson = JsonSerializer.Serialize(Rule with { Mode = "Paused", Choices = [] }), UpdatedUtc = DateTime.UtcNow };
        db.ProviderRoutePolicies.Add(pause);
        await db.SaveChangesAsync();
        Assert.False((await routes.SelectAsync(fallback, plan, 30, "16:9", default, owner.User.Id)).Provider.IsAvailable);
        db.ProviderRoutePolicies.Remove(pause);
        var actor = await db.Users.SingleAsync(u => u.Id == owner.User.Id);
        actor.IsActive = false;
        await db.SaveChangesAsync();
        Assert.False((await routes.SelectAsync(fallback, plan, 30, "16:9", default, owner.User.Id)).Provider.IsAvailable);
    }

    [Fact]
    public async Task Owner_quote_confirmation_and_worker_keep_actual_spend_without_consuming_customer_budget()
    {
        using var factory = new Fixture();
        using var client = factory.CreateClient();
        var owner = await RegisterAsync(client, "Owner");
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var row = await ConfigureAsync(services, owner);
        await AdminTestUsers.GrantConfirmedRoleAsync(services, owner.User.Email);
        var db = services.GetRequiredService<TaslimDbContext>();
        var now = DateTime.UtcNow;
        db.ProviderRouteAttempts.Add(new ProviderRouteAttempt { Id = Guid.NewGuid(), Department = row.Department,
            Route = Sand.Route, Revision = row.Revision, ReservedUsd = 100, StartedUtc = now });
        await db.SaveChangesAsync();
        var path = await DraftAsync(client, owner);
        var quote = await PostAsync<JsonElement>(client, path, new { confirm = false, confirmNoSpeech = true });
        var maximumUsd = quote.GetProperty("maximumUsd").GetDecimal();
        Assert.Equal(3.12m, maximumUsd);
        Assert.False(await db.GenerationJobs.AnyAsync());
        var fingerprint = quote.GetProperty("fingerprint").GetString();
        await PostAsync<JsonElement>(client, path, new { confirm = true, confirmNoSpeech = true, maximumUsd, fingerprint });
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync();
        var catalog = services.GetRequiredService<ProviderRouteCatalog>();
        var estimate = Sand.Price(new(30,"1080p","1080p","Standard","native"), null).ToGenerationCostEstimate();
        // A stale in-memory authorization cannot grant a reservation when the
        // persisted identity loses its eligibility between admission and dispatch.
        var routing = services.GetRequiredService<ProviderRouting>();
        var decision = new RouteDecision(row.Department, row.Revision, Sand.Route, 2.40m, maximumUsd);
        await Assert.ThrowsAsync<RouteBlockedException>(() => routing.ReserveAsync(decision, default, Guid.NewGuid()));
        await db.Users.Where(u => u.Id == owner.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false));
        await Assert.ThrowsAsync<RouteBlockedException>(() => routing.ReserveAsync(decision, default, job.Id));
        await db.Users.Where(u => u.Id == owner.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, true));
        await using (var lease = await catalog.AdmitJobAsync(db, job, estimate, default))
        {
            Assert.NotNull(lease);
            var pending = ProviderRouting.Inspect(db, row, now);
            Assert.Equal(102.40m, pending.MonthUsd);
            Assert.Equal(2.40m, pending.OwnerMonthUsd);
            lease!.Complete(2.25m);
        }
        await Assert.ThrowsAsync<RouteBlockedException>(() => catalog.AdmitJobAsync(db, job, estimate, default));
        var state = ProviderRouting.Inspect(db, row, now);
        Assert.Equal(102.25m, state.MonthUsd);
        Assert.Equal(2.25m, state.OwnerTodayUsd);
        Assert.Equal(1m, state.Rule.MaxRequestUsd);
        Assert.Throws<RouteBlockedException>(() => RouteRanking.Choose(state, [new(Sand.Route, .8m)]));
        var customer = state with { Rule = Rule with { DayUsd = 101, MonthUsd = 101 } };
        Assert.Equal(1m, RouteRanking.Choose(customer, [new(Sand.Route, 1m)]).CostUsd);
        Assert.Throws<RouteBlockedException>(() => RouteRanking.Choose(customer, [new(Sand.Route, 1.01m)]));
    }
}
