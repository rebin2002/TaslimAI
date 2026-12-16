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

    public async Task<MovieRoute> SelectAsync(IMovieVideoProvider fallback, MovieProductionAdaptivePlan plan,
        int duration, string ratio, CancellationToken ct)
    {
        var state = ProviderRouting.Read(db, "movie-video");
        if (state == null) return new(fallback.ForProductionProfile(plan.TargetResolution,plan.QualityTier));
        var eligible = new Dictionary<string, IMovieVideoProvider>();
        var prices = new List<RouteOption>();
        foreach (var key in registry.Keys)
        {
            var provider = registry.Resolve(key).ForProductionProfile(plan.TargetResolution,plan.QualityTier);
            if (!provider.IsAvailable || !provider.SupportsApprovedProductionFrame || !provider.SupportsProductionShotPrompt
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
