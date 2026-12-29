using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Taslim.Api.Persistence;

namespace Taslim.Api.Operations;

public sealed record RouteChoice(string Key, bool Enabled, int Quality, int Priority, decimal MarkupPercent, int[]? MoviePriorities = null);
public sealed record RoutingRule(string Mode, string? Pinned, decimal MaxRequestUsd, decimal DayUsd, decimal MonthUsd,
    int MinQuality, decimal MinMarginPercent, int MinSuccessPercent, RouteChoice[] Choices,
    Dictionary<string,string>? MovieSceneModels = null, bool MovieVoiceSync = false);
public sealed record RouteOption(string Key, decimal CostUsd);
public sealed record RouteHealth(int Completed, int Failed, int Pending, double? AverageMs, decimal ExposureUsd, decimal VerifiedUsd)
{
    public int Samples => Completed + Failed;
    public decimal? SuccessPercent => Samples == 0 ? null : Math.Round(100m * Completed / Samples, 2);
}
public sealed record RouteDecision(string Department, Guid Revision, string Key, decimal CostUsd, decimal QuotedUsd);
public sealed record RoutingSnapshot(string Department, Guid Revision, RoutingRule Rule, decimal TodayUsd,
    decimal MonthUsd, Dictionary<string, RouteHealth> Health, DateTime? UpdatedUtc)
{
    public bool Managed => Rule.Mode != "Default";
    public decimal OwnerTodayUsd { get; init; }
    public decimal OwnerMonthUsd { get; init; }
    internal bool OwnerMovieTest { get; init; }
    internal bool ExemptFromMovieLimits => Department == MovieRoutingAccess.Department && OwnerMovieTest;
    internal decimal? RequestLimit => ExemptFromMovieLimits ? null : Rule.MaxRequestUsd;
    internal bool WithinBudget(decimal cost) => ExemptFromMovieLimits ||
        (cost <= Rule.MaxRequestUsd && TodayUsd - OwnerTodayUsd + cost <= Rule.DayUsd
            && MonthUsd - OwnerMonthUsd + cost <= Rule.MonthUsd);
}
public sealed class RouteBlockedException() : Exception("No approved provider is available within the current limits.");

public static class RouteRanking
{
    public static readonly string[] Modes = ["Default", "Economy", "Smart", "Premium", "Manual", "Paused"];

    public static bool Valid(RoutingRule rule, IReadOnlyCollection<string> known)
    {
        if (rule == null || !Taslim.Api.Movies.MovieSceneRouting.Valid(rule.MovieSceneModels) || !Modes.Contains(rule.Mode) || rule.DayUsd is < 0 or > 10000000 || rule.MonthUsd < rule.DayUsd
            || rule.MonthUsd > 100000000 || rule.MaxRequestUsd < 0 || rule.MaxRequestUsd > rule.DayUsd
            || rule.MinQuality is < 0 or > 100 || rule.MinMarginPercent is < 0 or >= 100
            || rule.MinSuccessPercent is < 0 or > 100 || rule.Choices is null || rule.Choices.Length > 128
            || rule.Choices.Any(c => c is null || string.IsNullOrWhiteSpace(c.Key) || c.Key.Length > 200 || !known.Contains(c.Key) || c.Quality is < 0 or > 100
                || (c.MoviePriorities != null && (c.MoviePriorities.Length != 3 || c.MoviePriorities.Any(p => p is < 0 or > 100)))
                || c.Priority is < 0 or > 100 || c.MarkupPercent is < 0 or > 1000)
            || rule.Choices.Select(c => c.Key).Distinct().Count() != rule.Choices.Length) return false;
        return rule.Mode == "Manual" ? rule.Choices.Any(c => c.Enabled && c.Key == rule.Pinned) : rule.Pinned is null;
    }

    public static RouteDecision Choose(RoutingSnapshot state, IEnumerable<RouteOption> eligible)
    {
        var rule = state.Rule;
        if (!state.Managed || rule.Mode == "Paused" || !Modes.Contains(rule.Mode)) throw new RouteBlockedException();
        var choices = new List<(RouteDecision Decision, int Quality, decimal Reliability, int Priority)>();
        foreach (var option in eligible)
        {
            var choice = rule.Choices.SingleOrDefault(c => c.Key == option.Key);
            if (choice is not { Enabled: true } || choice.Quality < rule.MinQuality
                || (rule.Mode == "Manual" && option.Key != rule.Pinned)) continue;
            var cost = option.CostUsd;
            if (cost <= 0 || !state.WithinBudget(cost)) continue;
            var history = state.Health.GetValueOrDefault(option.Key);
            if (history is { Samples: >= 5 } && history.SuccessPercent < rule.MinSuccessPercent) continue;
            var price = decimal.Round(cost * (1m + choice.MarkupPercent / 100m), 8, MidpointRounding.AwayFromZero);
            if (price <= 0 || (price - cost) * 100m < price * rule.MinMarginPercent) continue;
            choices.Add((new(state.Department, state.Revision, option.Key, cost, price),
                choice.Quality, history?.SuccessPercent ?? 90m, choice.Priority));
        }
        if (choices.Count == 0) throw new RouteBlockedException();
        var min = choices.Min(c => c.Decision.CostUsd);
        return (rule.Mode switch
        {
            "Economy" => choices.OrderBy(c => c.Decision.CostUsd).ThenByDescending(c => c.Quality),
            "Premium" => choices.OrderByDescending(c => c.Quality).ThenByDescending(c => c.Reliability),
            _ => choices.OrderByDescending(c => 0.4m * c.Quality + 0.25m * c.Reliability
                + 25m * min / c.Decision.CostUsd + 0.10m * c.Priority)
        }).ThenByDescending(c => c.Priority).ThenBy(c => c.Decision.CostUsd)
            .ThenBy(c => c.Decision.Key, StringComparer.Ordinal).First().Decision;
    }
}

// One row per department serializes policy edits and all spend checks across worker processes.
// Hold estimates for unknown outcomes. Never treat a timeout or cancelled stream as free.
public sealed class ProviderRouting(IServiceScopeFactory scopes, ILogger<ProviderRouting> log)
{
    internal static RoutingRule Decode(ProviderRoutePolicy row) =>
        JsonSerializer.Deserialize<RoutingRule>(row.SettingsJson) ?? throw new RouteBlockedException();

    public RoutingSnapshot? Read(string department)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return Read(db, department);
    }

    // Admission may already own the only connection through a transaction or
    // session lock. Read on that same context instead of opening a second one.
    internal static RoutingSnapshot? Read(TaslimDbContext db, string department)
    {
        var policies = db.ProviderRoutePolicies.AsNoTracking().Where(x => x.Department == department || x.Department == "all").ToList();
        var global = policies.SingleOrDefault(x => x.Department == "all");
        if (global != null && Decode(global).Mode == "Paused")
            return new(department,global.Revision,Decode(global),0,0,[],global.UpdatedUtc);
        var row = policies.SingleOrDefault(x => x.Department == department);
        if (row is null || Decode(row).Mode == "Default") return null;
        return Inspect(db, row, DateTime.UtcNow);
    }

    public static RoutingSnapshot Inspect(TaslimDbContext db, ProviderRoutePolicy row, DateTime now)
    {
        var first = now.Date.AddDays(1 - now.Day);
        // Include owner tests in the reported totals and provider health, but
        // keep their reservations and actual costs out of the customer allowance.
        var movie = row.Department == MovieRoutingAccess.Department;
        var attempts = db.ProviderRouteAttempts.AsNoTracking().Where(x => x.StartedUtc >= first &&
            (x.Department == row.Department || (movie && x.Department == MovieRoutingAccess.OwnerLedger)));
        if (db.Database.IsNpgsql())
        {
            var day = now.Date;
            var summaries = attempts.GroupBy(x => x.Route).Select(g => new
            {
                Key = g.Key, Completed = g.Count(x => x.Succeeded == true), Failed = g.Count(x => x.Succeeded == false),
                Pending = g.Count(x => x.Succeeded == null), Total = g.Sum(x => x.ActualUsd ?? x.ReservedUsd),
                Actual = g.Sum(x => x.ActualUsd ?? 0m), Today = g.Sum(x => x.StartedUtc >= day ? x.ActualUsd ?? x.ReservedUsd : 0m),
                OwnerTotal = g.Sum(x => x.Department == MovieRoutingAccess.OwnerLedger ? x.ActualUsd ?? x.ReservedUsd : 0m),
                OwnerToday = g.Sum(x => x.Department == MovieRoutingAccess.OwnerLedger && x.StartedUtc >= day ? x.ActualUsd ?? x.ReservedUsd : 0m),
                Ms = g.Average(x => x.FinishedUtc.HasValue ? (double?)(x.FinishedUtc.Value - x.StartedUtc).TotalMilliseconds : null)
            }).ToList();
            return new(row.Department, row.Revision, Decode(row), summaries.Sum(x => x.Today), summaries.Sum(x => x.Total),
                summaries.ToDictionary(x => x.Key, x => new RouteHealth(x.Completed,x.Failed,x.Pending,x.Ms,x.Total,x.Actual)),row.UpdatedUtc)
            {
                OwnerTodayUsd = summaries.Sum(x => x.OwnerToday),
                OwnerMonthUsd = summaries.Sum(x => x.OwnerTotal)
            };
        }
        // SQLite fixtures cannot aggregate decimal money fields in SQL.
        var records = attempts.ToArray();
        static decimal Exposure(ProviderRouteAttempt x) => x.ActualUsd ?? x.ReservedUsd;
        var health = records.GroupBy(x => x.Route).ToDictionary(g => g.Key, g => new RouteHealth(
            g.Count(x => x.Succeeded == true), g.Count(x => x.Succeeded == false), g.Count(x => x.Succeeded == null),
            g.Where(x => x.FinishedUtc != null).Select(x => (x.FinishedUtc - x.StartedUtc)?.TotalMilliseconds).Average(),
            g.Sum(Exposure), g.Sum(x => x.ActualUsd ?? 0)));
        return new(row.Department, row.Revision, Decode(row), records.Where(x => x.StartedUtc >= now.Date).Sum(Exposure),
            records.Sum(Exposure), health, row.UpdatedUtc)
        {
            OwnerTodayUsd = records.Where(x => x.Department == MovieRoutingAccess.OwnerLedger && x.StartedUtc >= now.Date).Sum(Exposure),
            OwnerMonthUsd = records.Where(x => x.Department == MovieRoutingAccess.OwnerLedger).Sum(Exposure)
        };
    }

    public async Task<DispatchLease> ReserveAsync(RouteDecision decision, CancellationToken ct, Guid? operationId = null)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.ProviderRoutePolicies.Where(x => x.Department == decision.Department && x.Revision == decision.Revision)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.LockVersion, x => x.LockVersion + 1), ct);
        if (changed != 1) throw new RouteBlockedException();
        var current = await db.ProviderRoutePolicies.AsNoTracking().SingleAsync(x => x.Department == decision.Department, ct);
        var global = await db.ProviderRoutePolicies.AsNoTracking().SingleOrDefaultAsync(x => x.Department == "all",ct);
        if (global != null && Decode(global).Mode == "Paused") throw new RouteBlockedException();
        var now = DateTime.UtcNow;
        var state = Inspect(db, current, now);
        if (current.Department == MovieRoutingAccess.Department && operationId is Guid jobId)
            state = await scope.ServiceProvider.GetRequiredService<MovieRoutingAccess>().ForReservationAsync(db, state, jobId, ct);
        var refreshed = RouteRanking.Choose(state, [new(decision.Key, decision.CostUsd)]);
        if (decision != refreshed) throw new RouteBlockedException();
        var id = operationId ?? Guid.NewGuid();
        if (await db.ProviderRouteAttempts.AnyAsync(x => x.Id == id, ct)) throw new RouteBlockedException();
        db.ProviderRouteAttempts.Add(new ProviderRouteAttempt { Id = id,
            Department = state.ExemptFromMovieLimits ? MovieRoutingAccess.OwnerLedger : decision.Department,
            Revision = decision.Revision, Route = decision.Key, StartedUtc = now,
            ReservedUsd = decision.CostUsd, QuotedUsd = decision.QuotedUsd });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new DispatchLease(id, scopes, log);
    }
}

public sealed class DispatchLease(Guid id, IServiceScopeFactory scopes, ILogger log) : IAsyncDisposable
{
    private bool success;
    private decimal? actual;
    public void Complete(decimal? actualUsd)
    {
        success = true;
        if (actualUsd is > 0 and < 10000000000m) actual = actualUsd;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.ProviderRouteAttempts.Where(x => x.Id == id && x.FinishedUtc == null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.FinishedUtc, DateTime.UtcNow)
                    .SetProperty(x => x.Succeeded, success).SetProperty(x => x.ActualUsd, actual));
        }
        catch (Exception ex)
        {
            // A bookkeeping failure must never cause another submission or release the hold.
            log.LogError(ex, "Routing outcome pending for {AttemptId}", id);
        }
    }
}
