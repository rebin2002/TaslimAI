using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

// Generic job endpoints also serve Movie collaborators. A workspace ProjectId alone cannot
// identify a Movie project: multiple movies can share a workspace or the same regular project.
internal static class MovieJobAccess
{
    internal static bool IsMovie(string jobType) => jobType.StartsWith("movie.", StringComparison.OrdinalIgnoreCase);

    internal static string ControlPermission(string jobType) =>
        jobType.Equals(GenerationJobTypes.MovieAssembly, StringComparison.OrdinalIgnoreCase)
            ? MoviePermissions.FinalApproval : MoviePermissions.Generate;

    internal static async Task<IQueryable<GenerationJob>> WithPermissionAsync(
        TaslimDbContext db, IQueryable<GenerationJob> jobs, Guid userId, string permission, CancellationToken cancellationToken,
        GenerationJob? singleJob = null, Guid? projectScope = null)
    {
        if (projectScope.HasValue)
            jobs = jobs.Where(job => job.ProjectId == projectScope || !job.ProjectId.HasValue);
        var movies = db.Database.IsNpgsql()
            ? jobs.Where(job => EF.Functions.Collate(job.JobType, "C").ToLower().StartsWith("movie."))
            : jobs.Where(job => job.JobType.ToLower().StartsWith("movie."));
        var movieJobIds = movies.Select(job => job.Id);
        var defaultRoles = MovieTeamRoles.Supported.Where(role => MoviePermissions.ForRole(role).Contains(permission))
            .Select(role => role.ToLowerInvariant()).ToArray();
        var normalizedPermission = permission.ToLowerInvariant();
        var permittedMemberProjects = db.MovieTeamMembers.Where(member => member.UserId == userId
            && (member.IsProjectOwner
                || !member.PermissionOverrides.Any(rule => rule.Permission.ToLower() == normalizedPermission && !rule.Granted)
                    && (member.PermissionOverrides.Any(rule => rule.Permission.ToLower() == normalizedPermission && rule.Granted)
                        || defaultRoles.Contains(member.Role.ToLower()))))
            .Select(member => member.MovieProjectId);
        // Movie creation/admission also recognizes its actual project creator, including
        // historical projects without an owner team row. A former collaborator is not the project creator.
        var permittedMovies = db.MovieProjects.Where(movie => movie.CreatedByUserId == userId || permittedMemberProjects.Contains(movie.Id));
        if (projectScope.HasValue)
            permittedMovies = permittedMovies.Where(movie => movie.ProjectId == projectScope);

        // Use producer-owned links. Editable MovieTake and production-version references
        // are not authoritative evidence of which movie produced a job.
        var targets = db.MovieClips.Where(clip => clip.GenerationJobId.HasValue)
            .Select(clip => new { JobId = clip.GenerationJobId!.Value, MovieId = clip.MovieProjectId })
            .Concat(db.MovieAssemblies.Where(item => item.GenerationJobId.HasValue)
                .Select(item => new { JobId = item.GenerationJobId!.Value, MovieId = item.MovieProjectId }))
            .Concat(db.MovieDialogueTakes.Where(take => take.GenerationJobId.HasValue)
                .Select(take => new { JobId = take.GenerationJobId!.Value, MovieId = take.DialogueLine.MovieShotId.HasValue ? take.DialogueLine.MovieShot!.Scene.MovieProjectId : take.MovieClip!.MovieProjectId }))
            .Concat(db.MovieSoundTracks.Where(track => track.GenerationJobId.HasValue)
                .Select(track => new { JobId = track.GenerationJobId!.Value, MovieId = track.MovieProjectId }))
            .Concat(db.MovieVideoProviderExecutions
                .Select(item => new { JobId = item.GenerationJobId, MovieId = item.MovieClip.MovieProjectId }));

        // A retry may move a clip to a new job; old jobs may also predate durable links.
        // Only that unlinked subset needs its original MovieProjectId resolved from input.
        IQueryable<Guid> allowedLegacyJobIds;
        if (singleJob is not null)
        {
            // Keep the permission predicate in the actual mutation when a legacy job has
            // only an immutable input reference and membership changes concurrently.
            var movieId = ReadMovieId(singleJob.InputJson);
            allowedLegacyJobIds = jobs.Where(job => movieId.HasValue
                ? permittedMovies.Any(movie => movie.Id == movieId && movie.WorkspaceId == job.WorkspaceId
                    && (!job.ProjectId.HasValue || movie.ProjectId == job.ProjectId))
                : job.CreatedByUserId == userId && (!projectScope.HasValue || job.ProjectId == projectScope)).Select(job => job.Id);
        }
        else
        {
            var unlinked = movies.Where(job => !targets.Any(target => target.JobId == job.Id))
                .Select(job => new { job.Id, job.WorkspaceId, job.ProjectId, job.CreatedByUserId, job.InputJson })
                .AsAsyncEnumerable();
            var allowedLegacyJobs = new List<Guid>();
            var referenced = new List<(Guid JobId, Guid WorkspaceId, Guid? ProjectId, Guid MovieId)>();
            // InputJson may hold a full generation prompt. Stream it once and retain only IDs.
            await foreach (var job in unlinked.WithCancellation(cancellationToken))
            {
                if (ReadMovieId(job.InputJson) is Guid movieId)
                    referenced.Add((job.Id, job.WorkspaceId, job.ProjectId, movieId));
                else if (job.CreatedByUserId == userId && (!projectScope.HasValue || job.ProjectId == projectScope))
                    allowedLegacyJobs.Add(job.Id);
            }
            if (referenced.Count != 0)
            {
                var movieIds = referenced.Select(row => row.MovieId).Distinct().ToArray();
                var allowedLegacyMovies = await permittedMovies.Where(movie => movieIds.Contains(movie.Id))
                    .Select(movie => new { movie.Id, movie.WorkspaceId, movie.ProjectId }).ToDictionaryAsync(movie => movie.Id, cancellationToken);
                allowedLegacyJobs.AddRange(referenced.Where(row => allowedLegacyMovies.TryGetValue(row.MovieId, out var movie)
                    && movie.WorkspaceId == row.WorkspaceId && (!row.ProjectId.HasValue || movie.ProjectId == row.ProjectId)).Select(row => row.JobId));
            }
            allowedLegacyJobIds = jobs.Where(job => allowedLegacyJobs.Contains(job.Id)).Select(job => job.Id);
        }

        // Restrict before count and pagination; linked records retain a live permission check
        // even when this query is used by the conditional cancellation update.
        return jobs.Where(job => movieJobIds.Contains(job.Id)
            ? (targets.Any(target => target.JobId == job.Id) || allowedLegacyJobIds.Contains(job.Id))
                && !targets.Any(target => target.JobId == job.Id && !permittedMovies.Any(movie =>
                    movie.Id == target.MovieId && movie.WorkspaceId == job.WorkspaceId
                        && (!job.ProjectId.HasValue || movie.ProjectId == job.ProjectId)))
            : !projectScope.HasValue || job.ProjectId == projectScope);
    }

    internal static Guid? ReadMovieId(string inputJson)
    {
        try
        {
            using var input = JsonDocument.Parse(inputJson);
            if (input.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in input.RootElement.EnumerateObject())
                if (property.Name.Equals("MovieProjectId", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String && property.Value.TryGetGuid(out var movieId))
                    return movieId;
        }
        catch (JsonException) { }
        return null;
    }
}
