using Microsoft.EntityFrameworkCore;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed record MovieRoute(IMovieVideoProvider Provider, decimal Markup = 30m, Guid? Revision = null);

// Reserve a distinct key for offline work. An owner ranking mode named
// "Economy" is a price preference, never permission to put a shot in a batch.
public static class MovieEconomyRender
{
    public const string ProviderKey = "sandbatch";
    public const string Model = "magi-2";

    public static bool IsBatch(string? key) =>
        string.Equals(key, ProviderKey, StringComparison.OrdinalIgnoreCase);

    public static Task<bool> AllowedAsync(TaslimDbContext db, Guid userId, CancellationToken ct) =>
        db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.AllowEconomyRender, ct);

    public static MovieRoute Fallback(IMovieVideoProvider configured, MovieProductionAdaptivePlan plan, bool economy)
    {
        var profile = configured.ForProductionProfile(plan.TargetResolution, plan.QualityTier);
        return economy || IsBatch(profile.Key) ? new(new UnavailableMovieVideoProvider()) : new(profile);
    }
}

// Preflight and queue admission use the same pricing metadata and capability checks.
// Once approved, use only the pinned identifier for execution and recovery.
public sealed class MovieRouteSelector(TaslimDbContext db, IMovieVideoProviderRegistry registry,
    IMovieGenerationCostEstimator pricing)
{
    public IMovieVideoProvider Resolve(string? key) => registry.Resolve(key);

    public bool HasEconomyAdapter => registry.Resolve(MovieEconomyRender.ProviderKey) is
        { IsAvailable: true, SupportsApprovedProductionFrame: true, SupportsProductionShotPrompt: true };

    public async Task<MovieRoute> SelectAsync(IMovieVideoProvider fallback, MovieProductionAdaptivePlan plan,
        int duration, string ratio, CancellationToken ct, Guid? userId = null, bool economyRender = false)
    {
        var state = ProviderRouting.Read(db, "movie-video");
        if (state == null) return MovieEconomyRender.Fallback(fallback, plan, economyRender);
        if (economyRender && (userId == null || plan.TargetResolution != MovieResolutionTiers.P1080
            || !await MovieEconomyRender.AllowedAsync(db, userId.Value, ct)))
            return new(new UnavailableMovieVideoProvider());
        var eligible = new Dictionary<string, IMovieVideoProvider>();
        var prices = new List<RouteOption>();
        foreach (var key in registry.Keys)
        {
            var provider = registry.Resolve(key).ForProductionProfile(plan.TargetResolution,plan.QualityTier);
            if (MovieEconomyRender.IsBatch(provider.Key) != economyRender
                || (economyRender && provider.SceneClipPricingModelKey != MovieEconomyRender.Model)) continue;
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
