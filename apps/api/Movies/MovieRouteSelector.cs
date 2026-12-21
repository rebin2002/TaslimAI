using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed record MovieRoute(IMovieVideoProvider Provider, decimal Markup = 30m, Guid? Revision = null);

// Preflight and queue admission use the same pricing metadata and capability checks.
// Once approved, use only the pinned identifier for execution and recovery.
public sealed class MovieRouteSelector(TaslimDbContext db, IMovieVideoProviderRegistry registry,
    IMovieGenerationCostEstimator pricing)
{
    public IMovieVideoProvider Resolve(string? key) => registry.Resolve(key);

    internal static bool Managed(RoutingSnapshot? state) => state?.Rule.Choices.Any(c =>
        c.Enabled && MovieOutputProfile.ByRoute(c.Key) != null) == true;

    internal static MovieProductionAdaptivePlan Native(MovieProductionAdaptivePlan plan) => plan with
    {
        SourceResolution = plan.TargetResolution, ProcessingPath = MovieResolutionPathKinds.Native,
        QualityTier = plan.QualityTier == "Studio" ? "Cinematic" : plan.QualityTier
    };

    internal MovieRoute? Pick(RoutingSnapshot state, int duration, string ratio, string resolution, string tier)
    {
        var qualified = new List<(int Priority, RouteOption Option, IMovieVideoProvider Provider)>();
        foreach (var c in state.Rule.Choices)
        {
            var rank = MovieOutputProfile.Priority(c,tier);
            var p = MovieOutputProfile.ByRoute(c.Key);
            if (rank <= 0 || p == null || !p.Supports(duration,ratio,resolution)) continue;
            var provider = registry.Resolve(p.Key);
            if (!provider.IsAvailable || provider.SceneClipPricingModelKey != p.Model) continue;
            var estimate = p.Price(new(duration,resolution,resolution,tier,"native"),state.Rule.MaxRequestUsd);
            if (estimate.MaximumAmountUsd is not > 0) continue;
            qualified.Add((rank,new(c.Key,estimate.MaximumAmountUsd.Value),provider));
        }
        // An owner's priority is per tier. Ranking breaks ties after price, health,
        // manual pins, margin and spending limits have been applied.
        foreach (var group in qualified.GroupBy(x => x.Priority).OrderByDescending(g=>g.Key))
        {
            try
            {
                var decision = RouteRanking.Choose(state,group.Select(x=>x.Option));
                return new(group.Single(x=>x.Option.Key == decision.Key).Provider,
                    state.Rule.Choices.Single(c => c.Key == decision.Key).MarkupPercent,state.Revision);
            }
            catch (RouteBlockedException) { }
        }
        return null;
    }

    public async Task<MovieRoute> SelectAsync(IMovieVideoProvider fallback, MovieProductionAdaptivePlan plan,
        int duration, string ratio, CancellationToken ct)
    {
        var state = ProviderRouting.Read(db, "movie-video");
        if (state == null) return new(fallback.ForProductionProfile(plan.TargetResolution,plan.QualityTier));
        if (Managed(state))
            return Pick(state!,duration,ratio,plan.TargetResolution,Native(plan).QualityTier)
                ?? new MovieRoute(new UnavailableMovieVideoProvider());
        var eligible = new Dictionary<string, IMovieVideoProvider>();
        var prices = new List<RouteOption>();
        foreach (var key in registry.Keys)
        {
            var provider = registry.Resolve(key).ForProductionProfile(plan.TargetResolution,plan.QualityTier);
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
