using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Infrastructure;
using Taslim.Api.Operations;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

public sealed record MovieRouteProbe(RoutingRule Rule, int Seconds, string Ratio, string Resolution, string? Scene = null);
public sealed record ChangeRouting(Guid Revision, RoutingRule Rule);
public sealed record PreviewRouting(RoutingRule Rule, Dictionary<string,decimal> Estimates);
public sealed record RoutingView(RoutingSnapshot State, RouteCandidate[] Candidates);

[ApiController]
[Authorize(Policy = AdminPolicies.ProviderRouting)]
[Route("api/admin/owner/provider-routing")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class OwnerRoutingController(TaslimDbContext db, ProviderRouteCatalog catalog) : ControllerBase
{
    private const string ActionName = "update_provider_routing";
    private RoutingView ViewFor(RoutingDepartment department, ProviderRoutePolicy? row)
    {
        var candidates = department.Candidates;
        var defaults = candidates.Select(c => new RouteChoice(c.Key, false, c.Quality, 50, 30, MovieOutputProfile.ByRoute(c.Key)?.Suggested)).ToArray();
        if (row == null) return new(new(department.Name, Guid.Empty,
            new("Default",null,1,10,100,60,0,70,defaults),0,0,[],null),candidates);
        var state = ProviderRouting.Inspect(db,row,DateTime.UtcNow);
        var choices = defaults.Select(item => state.Rule.Choices.FirstOrDefault(c => c.Key == item.Key) ?? item).ToArray();
        var rule = state.Rule with { Choices = choices };
        if (department.Name is "movie-video" or "movie-dialogue")
        {
            // A retired manual pin must never silently become automatic spending.
            if (rule.Pinned != null && !choices.Any(c => c.Key == rule.Pinned))
                rule = rule with { Pinned = null, Mode = "Paused" };
            if (rule.MovieSceneModels is { } scenes)
                rule = rule with { MovieSceneModels = scenes.Where(pair => MovieOutputProfile.ByRoute(pair.Value) != null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value) };
        }
        return new(state with { Rule = rule }, candidates);
    }

    [HttpGet]
    [EnableRateLimiting(RateLimiting.OwnerRoutingControl)]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var rows = await db.ProviderRoutePolicies.AsNoTracking().ToDictionaryAsync(x => x.Department,ct);
        var history = await db.AdminOperationAuditEvents.AsNoTracking().Where(x => x.Action == ActionName)
            .OrderByDescending(x => x.CreatedAt).Take(15).Select(x => new { x.CreatedAt,x.TargetType,x.BeforeState,x.AfterState }).ToListAsync(ct);
        return Ok(new { movieModels = MovieOutputProfile.All.Select(p => new { key = p.Route,p.Name,p.MaximumSeconds,
            resolutions = MovieOutputProfile.Resolutions.Where(r => p.PerSecond(r).HasValue), priorities = p.Suggested }),
            departments = catalog.Departments().Select(d => ViewFor(d,rows.GetValueOrDefault(d.Name))).ToList(), history });
    }

    // Run the same ranking as the customer menu against the proposed owner rule.
    // No submission, reservation, settings write or external network request.
    [HttpPost("movie-video/check")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.OwnerRoutingControl)]
    public async Task<IActionResult> CheckMovie(MovieRouteProbe request, [FromServices] MovieRouteSelector routes, CancellationToken ct)
    {
        var department = catalog.Departments().Single(d => d.Name == "movie-video");
        var rule = request.Rule;
        if ((request.Scene != null && !MovieSceneRouting.Kinds.Contains(request.Scene)) || request.Seconds is < 4 or > 30 || request.Ratio is not ("16:9" or "9:16") ||
            !MovieOutputProfile.Resolutions.Contains(request.Resolution) || rule.Mode is "Default" or "Paused" ||
            !RouteRanking.Valid(rule,department.Candidates.Select(c => c.Key).ToArray())) return BadRequest();
        var global = await db.ProviderRoutePolicies.AsNoTracking().SingleOrDefaultAsync(x => x.Department == "all",ct);
        if (global != null && ProviderRouting.Decode(global).Mode == "Paused") return Ok(new { paused = true });
        var row = await db.ProviderRoutePolicies.AsNoTracking().SingleOrDefaultAsync(x => x.Department == department.Name,ct);
        var state = ViewFor(department,row).State with { Rule = rule };
        var results = new List<object>();
        foreach (var quality in MovieOutputProfile.Levels)
        {
            var selected = routes.Pick(state,request.Seconds,request.Ratio,request.Resolution,quality,request.Scene);
            if (selected == null) { results.Add(new { quality }); continue; }
            var model = MovieOutputProfile.Find(selected.Provider.Key)!;
            var cost = model.Price(new(request.Seconds,request.Resolution,request.Resolution,quality,"native"),
                rule.MaxRequestUsd).MaximumAmountUsd!.Value;
            results.Add(new { quality, model = model.Name, cost, maximum = MovieOutputController.Sale(cost,selected.Markup) });
        }
        return Ok(new { paused = false, results });
    }

    [HttpPost("{task}/preview")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.OwnerRoutingControl)]
    public async Task<IActionResult> Preview(string task, PreviewRouting request, CancellationToken ct)
    {
        var department = catalog.Departments().FirstOrDefault(d => d.Name == task);
        if (department == null) return NotFound();
        if (!RouteRanking.Valid(request.Rule,department.Candidates.Select(c => c.Key).ToArray())
            || request.Estimates is null || request.Estimates.Count > 128 || request.Estimates.Values.Any(v => v < 0 || v > 10000000))
            return BadRequest();
        var global = await db.ProviderRoutePolicies.AsNoTracking().SingleOrDefaultAsync(x => x.Department == "all",ct);
        if (global != null && ProviderRouting.Decode(global).Mode == "Paused") return Ok(new { blocked = true });
        var row = await db.ProviderRoutePolicies.AsNoTracking().SingleOrDefaultAsync(x => x.Department == task,ct);
        var state = ViewFor(department,row).State with { Rule = request.Rule };
        try
        {
            return Ok(RouteRanking.Choose(state,department.Candidates.Where(x => x.Ready)
                .Select(x => new RouteOption(x.Key,request.Estimates.GetValueOrDefault(x.Key)))));
        }
        catch (RouteBlockedException) { return Ok(new { blocked = true }); }
    }

    [HttpPut("{task}")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.OwnerRoutingControl)]
    public async Task<IActionResult> Update(string task, ChangeRouting request, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier),out var actor)) return Unauthorized();
        var department = catalog.Departments().FirstOrDefault(d => d.Name == task);
        if (department == null) return NotFound();
        var rule = request.Rule;
        if (!RouteRanking.Valid(rule,department.Candidates.Select(c => c.Key).ToArray())
            || (task != "movie-video" && (rule.MovieVoiceSync || rule.MovieSceneModels != null))
            || rule.Choices.Any(c => c.Enabled && MovieOutputProfile.ByRoute(c.Key) != null && c.MoviePriorities?.Any(p => p > 0) != true)
            || (task == "all" && rule.Mode is not ("Default" or "Paused"))) return BadRequest();
        if (rule.Mode is not ("Default" or "Paused") &&
            (!rule.Choices.Any(c => c.Enabled && c.Quality >= rule.MinQuality
                && (rule.Pinned == null || c.Key == rule.Pinned)
                && c.MarkupPercent * 100 >= rule.MinMarginPercent * (100 + c.MarkupPercent)
                && department.Candidates.Any(x => x.Ready && x.Key == c.Key)) || rule.MaxRequestUsd <= 0))
            return BadRequest();
        var row = await db.ProviderRoutePolicies.SingleOrDefaultAsync(x => x.Department == task,ct);
        if ((row?.Revision ?? Guid.Empty) != request.Revision) return Conflict();
        var before = row == null ? "Default" : Summary(ProviderRouting.Decode(row));
        if (row == null)
        {
            row = new() { Department = task };
            db.ProviderRoutePolicies.Add(row);
        }
        row.Revision = Guid.NewGuid();
        row.SettingsJson = JsonSerializer.Serialize(rule);
        row.UpdatedUtc = DateTime.UtcNow;
        db.AdminOperationAuditEvents.Add(new()
        {
            Id = Guid.NewGuid(), ActorUserId = actor, TargetId = row.Revision, Action = ActionName,
            TargetType = task, Outcome = AdminOperationOutcomes.Succeeded, BeforeState = before, AfterState = Summary(rule),
            CreatedAt = row.UpdatedUtc
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Conflict(); }
        catch (DbUpdateException) when (request.Revision == Guid.Empty)
        {
            if (await db.ProviderRoutePolicies.AsNoTracking().AnyAsync(x => x.Department == task,ct)) return Conflict();
            throw;
        }
        return Ok(ViewFor(department,row));
    }

    private static string Summary(RoutingRule rule) =>
        FormattableString.Invariant($"{rule.Mode} · {rule.Choices.Count(c => c.Enabled)} · ${rule.MaxRequestUsd} / ${rule.DayUsd} / ${rule.MonthUsd} · {rule.Pinned}");
}
