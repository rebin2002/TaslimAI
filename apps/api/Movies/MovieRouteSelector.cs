using Microsoft.EntityFrameworkCore;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed record MovieRoute(IMovieVideoProvider Provider, decimal Markup = 30m, Guid? Revision = null, bool VoiceSync = false);

// Reserve a distinct key for offline work. An owner ranking mode named
// "Economy" is a price preference, never permission to put a shot in a batch.
public static class MovieEconomyRender
{
    public const string ProviderKey = "sandbatch";
    public const string Model = "magi-2";

    public static bool IsBatch(string? key) =>
        string.Equals(key, ProviderKey, StringComparison.OrdinalIgnoreCase);

    public static Task<bool> AllowedAsync(TaslimDbContext db, Guid userId, CancellationToken ct) =>
        db.MovieEconomyRenderOptIns.AnyAsync(entry => entry.UserId == userId, ct);

    public static MovieRoute Fallback(IMovieVideoProvider configured, MovieProductionAdaptivePlan plan, bool economy)
    {
        var profile = configured.ForProductionProfile(plan.TargetResolution, plan.QualityTier);
        return economy || IsBatch(profile.Key) ? new(new UnavailableMovieVideoProvider()) : new(profile);
    }
}

// Preflight and queue admission use the same pricing metadata and capability checks.
// Once approved, use only the pinned identifier for execution and recovery.
public sealed class MovieRouteSelector(TaslimDbContext db, IMovieVideoProviderRegistry registry,
    IMovieGenerationCostEstimator pricing, MovieRoutingAccess? access = null, IHostEnvironment? environment = null)
{
    internal async Task<RoutingSnapshot?> ReadForActorAsync(Guid? actor)
    {
        var state = ProviderRouting.Read(db, MovieRoutingAccess.Department);
        return access == null ? state : await access.ForActorAsync(state, actor);
    }

    public IMovieVideoProvider Resolve(string? key) => registry.Resolve(key);

    internal static bool Managed(RoutingSnapshot? state) => state?.Rule.Choices.Any(c =>
        c.Enabled && MovieOutputProfile.ByRoute(c.Key) != null) == true;

    internal static MovieProductionAdaptivePlan Native(MovieProductionAdaptivePlan plan) => plan with
    {
        SourceResolution = plan.TargetResolution, ProcessingPath = MovieResolutionPathKinds.Native,
        QualityTier = plan.QualityTier == "Studio" ? "Cinematic" : plan.QualityTier
    };

    internal MovieRoute? Pick(RoutingSnapshot state, int duration, string ratio, string resolution, string tier, string? scene = null)
    {
        var preferred = scene == null ? null : state.Rule.MovieSceneModels?.GetValueOrDefault(scene);
        var qualified = new List<(int Priority, RouteOption Option, IMovieVideoProvider Provider)>();
        foreach (var c in state.Rule.Choices)
        {
            var rank = MovieOutputProfile.Priority(c,tier);
            var p = MovieOutputProfile.ByRoute(c.Key);
            if (rank <= 0 || p == null || !p.Supports(duration,ratio,resolution)) continue;
            var provider = registry.Resolve(p.Key);
            if (MovieEconomyRender.IsBatch(provider.Key) || !provider.IsAvailable || provider.SceneClipPricingModelKey != p.Model) continue;
            var estimate = p.Price(new(duration,resolution,resolution,tier,"native"),state.RequestLimit);
            if (estimate.MaximumAmountUsd is not > 0) continue;
            qualified.Add((rank,new(c.Key,estimate.MaximumAmountUsd.Value),provider));
        }
        // Resolve the same tier and price as the settings card before considering
        // the detected scene. Run both choices through the same admission gates.
        RouteDecision? decision = null;
        foreach (var group in qualified.GroupBy(x => x.Priority).OrderByDescending(g=>g.Key))
        {
            try
            {
                decision = RouteRanking.Choose(state, group.Select(x => x.Option));
                break;
            }
            catch (RouteBlockedException) { }
        }
        if (decision == null) return null;

        // Scene preferences may save money, but never raise the customer price
        // (including the route's markup) for this resolution, duration and tier.
        if (preferred != null && preferred != decision.Key &&
            qualified.FirstOrDefault(x => x.Option.Key == preferred).Option is { } option)
        {
            try
            {
                var alternative = RouteRanking.Choose(state, [option]);
                if (alternative.QuotedUsd <= decision.QuotedUsd) decision = alternative;
            }
            catch (RouteBlockedException) { } // Keep the eligible tier choice.
        }

        return new(qualified.Single(x => x.Option.Key == decision.Key).Provider,
            state.Rule.Choices.Single(c => c.Key == decision.Key).MarkupPercent, state.Revision,
            state.Rule.MovieVoiceSync && MovieOutputProfile.ByRoute(decision.Key)?.Sand == true);
    }

    public bool HasEconomyAdapter => registry.Resolve(MovieEconomyRender.ProviderKey) is
        { IsAvailable: true, SupportsApprovedProductionFrame: true, SupportsProductionShotPrompt: true };

    public async Task<MovieRoute> SelectAsync(IMovieVideoProvider fallback, MovieProductionAdaptivePlan plan,
        int duration, string ratio, CancellationToken ct, Guid? userId = null, bool economyRender = false, string? scene = null)
    {
        var state = await ReadForActorAsync(userId);
        if (state == null)
        {
            var route = MovieEconomyRender.Fallback(fallback, plan, economyRender);
            if (environment?.IsProduction() == true &&
                !MovieRoutingAccess.AllowedModel(route.Provider.Key + "/" + route.Provider.SceneClipPricingModelKey))
                return new(new UnavailableMovieVideoProvider());
            return route;
        }
        if (economyRender && (!HasEconomyAdapter || userId == null || plan.TargetResolution != MovieResolutionTiers.P1080
            || !await MovieEconomyRender.AllowedAsync(db, userId.Value, ct)))
            return new(new UnavailableMovieVideoProvider());
        // Owner tier priorities apply to real-time choices only. A separately
        // confirmed Economy request can never fall through to a real-time job.
        if (!economyRender && Managed(state))
            return Pick(state,duration,ratio,plan.TargetResolution,Native(plan).QualityTier,scene)
                ?? new MovieRoute(new UnavailableMovieVideoProvider());
        var eligible = new Dictionary<string, IMovieVideoProvider>();
        var prices = new List<RouteOption>();
        foreach (var key in registry.Keys)
        {
            var provider = registry.Resolve(key).ForProductionProfile(plan.TargetResolution,plan.QualityTier);
            if (MovieEconomyRender.IsBatch(provider.Key) != economyRender
                || (economyRender && provider.SceneClipPricingModelKey != MovieEconomyRender.Model)) continue;
            if (MovieOutputProfile.Find(key) != null || !provider.IsAvailable || !provider.SupportsApprovedProductionFrame || !provider.SupportsProductionShotPrompt
                || string.IsNullOrWhiteSpace(provider.SceneClipPricingModelKey)) continue;
            var id = provider.Key + "/" + provider.SceneClipPricingModelKey;
            if (!state.Rule.Choices.Any(x => x.Enabled && x.Key == id)
                || MovieProductionGenerationOrchestrator.EvaluateProductionClipAdmission(provider,duration,
                    plan.SourceResolution,plan.TargetResolution,plan.QualityTier,plan.ProcessingPath,ratio) != null) continue;
            var estimate = await pricing.EstimateAsync(new MovieGenerationCostRequest(duration, plan.SourceResolution,
                plan.TargetResolution,plan.QualityTier,plan.ProcessingPath),provider.Key,provider.SceneClipPricingModelKey,ct);
            if (!estimate.IsEstimated || estimate.Currency != "USD" || estimate.MaximumAmountUsd is not > 0) continue;
            eligible.Add(id,provider);
            prices.Add(new(id,estimate.MaximumAmountUsd.Value));
        }
        try
        {
            var selected = RouteRanking.Choose(state,prices);
            return new(eligible[selected.Key],state.Rule.Choices.Single(c => c.Key == selected.Key).MarkupPercent,state.Revision);
        }
        catch (RouteBlockedException) { return new(new UnavailableMovieVideoProvider()); }
    }
}
