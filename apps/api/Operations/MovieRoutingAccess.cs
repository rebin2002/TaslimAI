using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Movies;

namespace Taslim.Api.Operations;

// Only the configured platform owner with current administrator access can
// exceed the movie routing budget. This is never a client or saved-rule flag.
public sealed class MovieRoutingAccess(IOptions<ConfiguredPlatformOwnerOptions> owner, UserManager<ApplicationUser> users)
{
    internal const string Department = "movie-video";
    // Keep test spend distinguishable after a role change or deletion of a job.
    internal const string OwnerLedger = "movie-video-owner";

    // Keep historical adapters registered for polling. Apply the production
    // model restriction to quotes and fresh reservations, including owner tests.
    internal static bool AllowedModel(string route) =>
        MovieOutputProfile.ByRoute(route)?.Key is "sd26" or "sd26flash" or "sand"
        || route == MovieEconomyRender.ProviderKey + "/" + MovieEconomyRender.Model;

    internal async Task<RoutingSnapshot?> ForActorAsync(RoutingSnapshot? state, Guid? actor)
    {
        if (state is not { Department: Department, Managed: true } || state.Rule.Mode == "Paused") return state;

        var choices = state.Rule.Choices.Select(choice => AllowedModel(choice.Key)
            ? choice : choice with { Enabled = false }).ToArray();
        state = state with { Rule = state.Rule with { Choices = choices } };
        if (actor is not Guid id || !owner.Value.Matches(id)) return state;
        var user = await users.FindByIdAsync(id.ToString());
        return user != null && await AdminPolicies.IsAdministratorAsync(user, users)
            ? state with { OwnerMovieTest = true } : state;
    }

    // Called under the policy lock in a fresh scope. Only a persisted video
    // job can receive the exception, even if admission was based on stale data.
    internal async Task<RoutingSnapshot> ForReservationAsync(TaslimDbContext db, RoutingSnapshot state,
        Guid jobId, CancellationToken ct)
    {
        var actor = await db.GenerationJobs.AsNoTracking()
            .Where(j => j.Id == jobId && j.ProviderRoutingRevision == state.Revision &&
                (j.JobType == GenerationJobTypes.MovieQuickGenerate || j.JobType == GenerationJobTypes.MovieClipGenerate))
            .Select(j => (Guid?)j.CreatedByUserId).SingleOrDefaultAsync(ct);
        return (await ForActorAsync(state, actor))!;
    }
}
