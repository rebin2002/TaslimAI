using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Pins the Movie collaboration boundary on the generic Generation Jobs API.
/// All HTTP behavior under test goes through the public routes; persisted Movie/job
/// rows are seeded as synthetic fixtures so no worker, provider, or generated output
/// participates. Movie scope is represented by authoritative durable target links or
/// the supported legacy InputJson.MovieProjectId fallback, never by workspace membership
/// or GenerationJob.CreatedByUserId alone. Related Activity Center/project overview
/// projections are checked against the same Movie View boundary.
/// </summary>
public sealed class MovieGenerationJobPermissionsApiTests : IClassFixture<GenerationJobsNoWorkerFactory>
{
    private static readonly string[] MovieJobTypes =
    [
        GenerationJobTypes.MovieQuickGenerate,
        GenerationJobTypes.MovieClipGenerate,
        GenerationJobTypes.MovieAssembly,
        GenerationJobTypes.MovieDialogueVoiceGenerate,
        GenerationJobTypes.MovieSoundGenerate,
    ];

    private readonly GenerationJobsNoWorkerFactory factory;

    public MovieGenerationJobPermissionsApiTests(GenerationJobsNoWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Owner_and_view_team_member_can_read_every_linked_movie_job_but_workspace_only_member_cannot()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);
        using var viewer = factory.CreateClient();
        var viewerAuth = await RegisterAsync(viewer, "Movie Job View Member");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, viewerAuth.User.Id);
        await AddMovieTeamMemberAsync(owner, setup.Movie.Project.Id, viewerAuth.User.Id, MovieTeamRoles.Writer);

        using var workspaceOnly = factory.CreateClient();
        var workspaceOnlyAuth = await RegisterAsync(workspaceOnly, "Movie Job Workspace Only");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, workspaceOnlyAuth.User.Id);

        var unrelated = await SendWithCsrfAsync<GenerationJobDto>(owner, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = setup.Owner.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.SystemTest,
            title = "Non-Movie workspace-visible control",
            inputJson = "{}",
        });
        var movieJobs = await SeedMovieJobFamiliesAsync(setup, GenerationJobStatus.Pending, omitGenericProjectLink: true);
        var legacyMovieJob = await SeedLegacyMovieJobAsync(setup, GenerationJobStatus.Pending);
        var allMovieJobs = movieJobs.Append(legacyMovieJob).ToArray();
        Assert.Equal(MovieJobTypes.OrderBy(item => item, StringComparer.Ordinal), movieJobs.Select(item => item.JobType).OrderBy(item => item, StringComparer.Ordinal));

        var ownerList = await GetJobListAsync(owner, setup.Owner.PersonalWorkspace.Id);
        var viewerList = await GetJobListAsync(viewer, setup.Owner.PersonalWorkspace.Id);
        var workspaceOnlyList = await GetJobListAsync(workspaceOnly, setup.Owner.PersonalWorkspace.Id);
        Assert.All(allMovieJobs, job => Assert.Contains(ownerList.Items, item => item.Id == job.Id));
        Assert.All(allMovieJobs, job => Assert.Contains(viewerList.Items, item => item.Id == job.Id));
        Assert.Contains(ownerList.Items, item => item.Id == unrelated.Id);
        Assert.Contains(viewerList.Items, item => item.Id == unrelated.Id);
        Assert.Contains(workspaceOnlyList.Items, item => item.Id == unrelated.Id);
        Assert.DoesNotContain(workspaceOnlyList.Items, item => allMovieJobs.Any(movieJob => movieJob.Id == item.Id));
        Assert.Equal(1, workspaceOnlyList.TotalCount);

        foreach (var job in allMovieJobs)
        {
            using var ownerRead = await owner.GetAsync($"/api/generation/jobs/{job.Id}");
            using var viewerRead = await viewer.GetAsync($"/api/generation/jobs/{job.Id}");
            using var workspaceOnlyRead = await workspaceOnly.GetAsync($"/api/generation/jobs/{job.Id}");
            Assert.Equal(HttpStatusCode.OK, ownerRead.StatusCode);
            Assert.Equal(HttpStatusCode.OK, viewerRead.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, workspaceOnlyRead.StatusCode);
            Assert.DoesNotContain(job.Marker, await workspaceOnlyRead.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using var unrelatedRead = await workspaceOnly.GetAsync($"/api/generation/jobs/{unrelated.Id}");
        Assert.Equal(HttpStatusCode.OK, unrelatedRead.StatusCode);
        // Movie-team scoping must not silently turn the generic, non-Movie workspace
        // contract into creator-only access. A current workspace member can still cancel
        // this non-Movie system-test job through its ordinary route.
        using var unrelatedCancel = await SendWithCsrfAsync(workspaceOnly, HttpMethod.Post, $"/api/generation/jobs/{unrelated.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, unrelatedCancel.StatusCode);
        using var unrelatedAfterCancel = await workspaceOnly.GetAsync($"/api/generation/jobs/{unrelated.Id}");
        Assert.Equal(HttpStatusCode.OK, unrelatedAfterCancel.StatusCode);
        var unrelatedDto = await unrelatedAfterCancel.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.Equal(GenerationJobStatus.Cancelled.ToString(), unrelatedDto!.Status);
    }

    [Fact]
    public async Task A_stored_conflicting_regular_project_hides_both_linked_and_legacy_movie_jobs()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);
        var other = await SendWithCsrfAsync<ProjectDto>(owner, HttpMethod.Post,
            $"/api/workspaces/{setup.Owner.PersonalWorkspace.Id}/projects", new { name = "Separate synthetic project" });
        var linked = await SeedMovieClipJobAsync(setup, GenerationJobStatus.Pending, "Conflicting regular project");
        var legacy = await SeedLegacyMovieJobAsync(setup, GenerationJobStatus.Pending);
        Guid[] ids = [linked.Id, legacy.Id];
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.GenerationJobs.Where(job => ids.Contains(job.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.ProjectId, other.Id));
        }
        var list = await GetJobListAsync(owner, setup.Owner.PersonalWorkspace.Id);
        Assert.Equal(0, list.TotalCount);
        foreach (var id in ids)
        {
            using var detail = await owner.GetAsync($"/api/generation/jobs/{id}");
            Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
            using var cancel = await SendWithCsrfAsync(owner, HttpMethod.Post, $"/api/generation/jobs/{id}/cancel", null);
            Assert.Equal(HttpStatusCode.Forbidden, cancel.StatusCode);
        }
    }

    [Fact]
    public async Task Activity_center_and_project_overview_apply_the_same_movie_view_boundary()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);

        using var viewer = factory.CreateClient();
        var viewerAuth = await RegisterAsync(viewer, "Movie Metadata View Member");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, viewerAuth.User.Id);
        await AddMovieTeamMemberAsync(owner, setup.Movie.Project.Id, viewerAuth.User.Id, MovieTeamRoles.Writer);

        using var workspaceOnly = factory.CreateClient();
        var workspaceOnlyAuth = await RegisterAsync(workspaceOnly, "Movie Metadata Workspace Only");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, workspaceOnlyAuth.User.Id);

        var movieJobs = await SeedMovieJobFamiliesAsync(setup, GenerationJobStatus.Pending, omitGenericProjectLink: true);
        var movieJobIds = movieJobs.Select(item => item.Id).ToHashSet();
        movieJobIds.Add((await SeedLegacyMovieJobAsync(setup, GenerationJobStatus.Pending)).Id);
        var ownerActivity = await owner.GetFromJsonAsync<ActivityListDto>($"/api/activity?workspaceId={setup.Owner.PersonalWorkspace.Id}&pageSize=100");
        var viewerActivity = await viewer.GetFromJsonAsync<ActivityListDto>($"/api/activity?workspaceId={setup.Owner.PersonalWorkspace.Id}&pageSize=100");
        var workspaceOnlyActivity = await workspaceOnly.GetFromJsonAsync<ActivityListDto>($"/api/activity?workspaceId={setup.Owner.PersonalWorkspace.Id}&pageSize=100");

        Assert.NotNull(ownerActivity);
        Assert.NotNull(viewerActivity);
        Assert.NotNull(workspaceOnlyActivity);
        Assert.True(movieJobIds.IsSubsetOf(ownerActivity!.Items.Select(item => item.JobId).ToHashSet()));
        Assert.True(movieJobIds.IsSubsetOf(viewerActivity!.Items.Select(item => item.JobId).ToHashSet()));
        Assert.Equal(movieJobIds.Count, ownerActivity.TotalCount);
        Assert.Equal(movieJobIds.Count, viewerActivity.TotalCount);
        Assert.Empty(workspaceOnlyActivity!.Items);
        Assert.Equal(0, workspaceOnlyActivity.TotalCount);
        Assert.Equal(0, workspaceOnlyActivity.UnreadCount);

        var projectId = Assert.IsType<Guid>(setup.Movie.Project.ProjectId);
        var other = await SendWithCsrfAsync<ProjectDto>(owner, HttpMethod.Post,
            $"/api/workspaces/{setup.Owner.PersonalWorkspace.Id}/projects", new { name = "Second project" });
        _ = await SendWithCsrfAsync<GenerationJobDto>(owner, HttpMethod.Post, "/api/generation/jobs",
            new { workspaceId = setup.Owner.PersonalWorkspace.Id, jobType = GenerationJobTypes.SystemTest, inputJson = "{}" });
        var filter = $"/api/generation/jobs?workspaceId={setup.Owner.PersonalWorkspace.Id}&projectId=";
        foreach (var client in new[] { owner, viewer })
        {
            var inProject = (await client.GetFromJsonAsync<GenerationJobListDto>(filter + projectId))!;
            Assert.Equal(movieJobIds.Count, inProject.TotalCount);
            Assert.True(movieJobIds.SetEquals(inProject.Items.Select(job => job.Id)));
            var inOther = (await client.GetFromJsonAsync<GenerationJobListDto>(filter + other.Id))!;
            Assert.Equal(0, inOther.TotalCount);
            Assert.Empty(inOther.Items);
        }
        var deniedList = (await workspaceOnly.GetFromJsonAsync<GenerationJobListDto>(filter + projectId))!;
        Assert.Equal(0, deniedList.TotalCount);
        Assert.Empty(deniedList.Items);
        var ownerOverview = await owner.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/overview");
        var viewerOverview = await viewer.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/overview");
        var workspaceOnlyOverview = await workspaceOnly.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/overview");
        var ownerOverviewIds = ownerOverview.GetProperty("recentActivity").EnumerateArray()
            .Select(item => Guid.Parse(item.GetProperty("jobId").GetString()!)).ToHashSet();
        var viewerOverviewIds = viewerOverview.GetProperty("recentActivity").EnumerateArray()
            .Select(item => Guid.Parse(item.GetProperty("jobId").GetString()!)).ToHashSet();

        Assert.True(movieJobIds.IsSubsetOf(ownerOverviewIds));
        Assert.True(movieJobIds.IsSubsetOf(viewerOverviewIds));
        Assert.Empty(workspaceOnlyOverview.GetProperty("recentActivity").EnumerateArray());
        Assert.Equal(movieJobIds.Count, ownerOverview.GetProperty("counts").GetProperty("activity").GetInt32());
        Assert.Equal(movieJobIds.Count, viewerOverview.GetProperty("counts").GetProperty("activity").GetInt32());
        Assert.Equal(0, workspaceOnlyOverview.GetProperty("counts").GetProperty("activity").GetInt32());
    }

    [Fact]
    public async Task Cancellation_is_scoped_to_current_movie_permissions_for_all_durable_job_families()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);

        using var workspaceOnly = factory.CreateClient();
        var outsiderAuth = await RegisterAsync(workspaceOnly, "Movie Job Cancel Workspace Only");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, outsiderAuth.User.Id);

        using var producer = factory.CreateClient();
        var producerAuth = await RegisterAsync(producer, "Movie Job Authorized Producer");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, producerAuth.User.Id);
        await AddMovieTeamMemberAsync(owner, setup.Movie.Project.Id, producerAuth.User.Id, MovieTeamRoles.Producer);

        var movieJobs = await SeedMovieJobFamiliesAsync(setup, GenerationJobStatus.Pending, omitGenericProjectLink: true);
        foreach (var job in movieJobs)
        {
            using var denied = await SendWithCsrfAsync(workspaceOnly, HttpMethod.Post, $"/api/generation/jobs/{job.Id}/cancel", null);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            await AssertJobAndMaterialStatusAsync(job, GenerationJobStatus.Pending, "Queued");
        }

        // Producer is a current Movie team member whose established role includes both
        // Generate and FinalApproval, covering regular generation and final assembly.
        foreach (var job in movieJobs)
        {
            using var allowed = await SendWithCsrfAsync(producer, HttpMethod.Post, $"/api/generation/jobs/{job.Id}/cancel", null);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            await AssertJobAndMaterialStatusAsync(job, GenerationJobStatus.Cancelled, "Cancelled");
        }
    }

    [Fact]
    public async Task Final_approval_without_generate_controls_assembly_but_not_clip_jobs()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);

        using var approver = factory.CreateClient();
        var approverAuth = await RegisterAsync(approver, "Movie Final Approval Only");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, approverAuth.User.Id);
        var member = await AddMovieTeamMemberAsync(
            owner,
            setup.Movie.Project.Id,
            approverAuth.User.Id,
            MovieTeamRoles.Writer,
            [new MoviePermissionOverrideRequest(MoviePermissions.FinalApproval, Granted: true)]);
        Assert.Contains(MoviePermissions.View, member.Permissions);
        Assert.Contains(MoviePermissions.FinalApproval, member.Permissions);
        Assert.DoesNotContain(MoviePermissions.Generate, member.Permissions);

        var movieJobs = await SeedMovieJobFamiliesAsync(setup, GenerationJobStatus.Pending, omitGenericProjectLink: true);
        var assembly = movieJobs.Single(item => item.JobType == GenerationJobTypes.MovieAssembly);
        var clip = movieJobs.Single(item => item.JobType == GenerationJobTypes.MovieClipGenerate);

        using var assemblyCancel = await SendWithCsrfAsync(approver, HttpMethod.Post, $"/api/generation/jobs/{assembly.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, assemblyCancel.StatusCode);
        await AssertJobAndMaterialStatusAsync(assembly, GenerationJobStatus.Cancelled, "Cancelled");

        using var clipCancel = await SendWithCsrfAsync(approver, HttpMethod.Post, $"/api/generation/jobs/{clip.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Forbidden, clipCancel.StatusCode);
        await AssertJobAndMaterialStatusAsync(clip, GenerationJobStatus.Pending, MovieClipStatuses.Queued);
    }

    [Fact]
    public async Task Explicit_generate_deny_override_blocks_cancel_and_retry_without_side_effects()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);
        using var director = factory.CreateClient();
        var directorAuth = await RegisterAsync(director, "Movie Job Generate Revoked");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, directorAuth.User.Id);
        var member = await AddMovieTeamMemberAsync(
            owner,
            setup.Movie.Project.Id,
            directorAuth.User.Id,
            MovieTeamRoles.Director,
            [new MoviePermissionOverrideRequest(MoviePermissions.Generate, Granted: false)]);
        Assert.Contains(MoviePermissions.View, member.Permissions);
        Assert.DoesNotContain(MoviePermissions.Generate, member.Permissions);

        var pending = await SeedMovieClipJobAsync(setup, GenerationJobStatus.Pending, "Movie pending generate-deny job", omitGenericProjectLink: true);
        var failed = await SeedMovieClipJobAsync(setup, GenerationJobStatus.Failed, "Movie failed generate-deny job", omitGenericProjectLink: true);
        using var readable = await director.GetAsync($"/api/generation/jobs/{pending.Id}");
        Assert.Equal(HttpStatusCode.OK, readable.StatusCode);

        using var cancel = await SendWithCsrfAsync(director, HttpMethod.Post, $"/api/generation/jobs/{pending.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Forbidden, cancel.StatusCode);
        await AssertJobAndMaterialStatusAsync(pending, GenerationJobStatus.Pending, MovieClipStatuses.Queued);

        var beforeRetryCount = await CountMovieJobsAsync(setup.Owner.PersonalWorkspace.Id);
        using var retry = await SendWithCsrfAsync(
            director,
            HttpMethod.Post,
            $"/api/generation/jobs/{failed.Id}/retry",
            null,
            $"movie-permission-deny-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Forbidden, retry.StatusCode);
        await AssertJobAndMaterialStatusAsync(failed, GenerationJobStatus.Failed, MovieClipStatuses.Failed);
        Assert.Equal(beforeRetryCount, await CountMovieJobsAsync(setup.Owner.PersonalWorkspace.Id));

        // The same denied member retains View, while a properly permitted teammate can
        // still retry the failed generation through the ordinary generic-job route.
        using var producer = factory.CreateClient();
        var producerAuth = await RegisterAsync(producer, "Movie Job Retry Producer");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, producerAuth.User.Id);
        await AddMovieTeamMemberAsync(owner, setup.Movie.Project.Id, producerAuth.User.Id, MovieTeamRoles.Producer);
        using var allowedRetry = await SendWithCsrfAsync(
            producer,
            HttpMethod.Post,
            $"/api/generation/jobs/{failed.Id}/retry",
            null,
            $"movie-permission-allow-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Accepted, allowedRetry.StatusCode);
        var retried = await allowedRetry.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(retried);
        Assert.Equal(failed.Id, retried!.RetryOfJobId);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == failed.MovieClipId);
        Assert.Equal(retried.Id, clip.GenerationJobId);
        Assert.Equal(MovieClipStatuses.Queued, clip.Status);
    }

    [Fact]
    public async Task Removing_a_movie_team_member_revokes_existing_generic_job_access()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);
        using var formerMember = factory.CreateClient();
        var formerMemberAuth = await RegisterAsync(formerMember, "Movie Job Removed Team Member");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, formerMemberAuth.User.Id);
        var teamMember = await AddMovieTeamMemberAsync(owner, setup.Movie.Project.Id, formerMemberAuth.User.Id, MovieTeamRoles.Writer);
        var movieJobs = await SeedMovieJobFamiliesAsync(setup, GenerationJobStatus.Pending, omitGenericProjectLink: true);
        var target = movieJobs.Single(item => item.JobType == GenerationJobTypes.MovieClipGenerate);

        using var beforeRemoval = await formerMember.GetAsync($"/api/generation/jobs/{target.Id}");
        Assert.Equal(HttpStatusCode.OK, beforeRemoval.StatusCode);
        var beforeRemovalList = await GetJobListAsync(formerMember, setup.Owner.PersonalWorkspace.Id);
        Assert.Contains(beforeRemovalList.Items, item => item.Id == target.Id);

        using (var remove = await SendWithCsrfAsync(
            owner,
            HttpMethod.Delete,
            $"/api/movie-studio/projects/{setup.Movie.Project.Id}/collaboration/team/{teamMember.Id}",
            null))
        {
            Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        }

        using var afterRemoval = await formerMember.GetAsync($"/api/generation/jobs/{target.Id}");
        Assert.Equal(HttpStatusCode.NotFound, afterRemoval.StatusCode);
        var afterRemovalList = await GetJobListAsync(formerMember, setup.Owner.PersonalWorkspace.Id);
        Assert.DoesNotContain(afterRemovalList.Items, item => movieJobs.Any(movieJob => movieJob.Id == item.Id));
        using var deniedMutation = await SendWithCsrfAsync(formerMember, HttpMethod.Post, $"/api/generation/jobs/{target.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Forbidden, deniedMutation.StatusCode);
        await AssertJobAndMaterialStatusAsync(target, GenerationJobStatus.Pending, MovieClipStatuses.Queued);
    }

    [Fact]
    public async Task Historical_unlinked_terminal_clip_can_be_retried_once_while_a_live_clip_cannot_be_claimed()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);
        var source = await SeedMovieClipJobAsync(setup, GenerationJobStatus.Failed, "Unlinked historical clip", omitGenericProjectLink: true);
        var unsettled = await SeedMovieClipJobAsync(setup, GenerationJobStatus.Failed, "Still active clip");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.MovieClips.Where(clip => clip.Id == source.MovieClipId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(clip => clip.GenerationJobId, (Guid?)null));
            await db.MovieClips.Where(clip => clip.Id == unsettled.MovieClipId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(clip => clip.GenerationJobId, (Guid?)null)
                    .SetProperty(clip => clip.Status, MovieClipStatuses.Queued));
        }
        var before = await CountMovieJobsAsync(setup.Owner.PersonalWorkspace.Id);
        using var accepted = await SendWithCsrfAsync(owner, HttpMethod.Post,
            $"/api/generation/jobs/{source.Id}/retry", null, $"historical-retry-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var retry = (await accepted.Content.ReadFromJsonAsync<GenerationJobDto>())!;
        Assert.Equal(source.Id, retry.RetryOfJobId);
        Assert.Equal(setup.Movie.Project.ProjectId, retry.ProjectId);
        foreach (var id in new[] { source.Id, unsettled.Id })
        {
            using var rejected = await SendWithCsrfAsync(owner, HttpMethod.Post,
                $"/api/generation/jobs/{id}/retry", null, $"different-retry-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        using var check = factory.Services.CreateScope();
        var persisted = check.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(retry.Id, await persisted.MovieClips.Where(clip => clip.Id == source.MovieClipId)
            .Select(clip => clip.GenerationJobId).SingleAsync());
        Assert.Null(await persisted.MovieClips.Where(clip => clip.Id == unsettled.MovieClipId)
            .Select(clip => clip.GenerationJobId).SingleAsync());
        Assert.Equal(before + 1, await CountMovieJobsAsync(setup.Owner.PersonalWorkspace.Id));
    }

    [Fact]
    public async Task Original_project_creator_keeps_control_for_a_historical_movie_without_an_owner_team_row()
    {
        using var owner = factory.CreateClient();
        var setup = await CreateMovieSetupAsync(owner);

        using var jobCreator = factory.CreateClient();
        var jobCreatorAuth = await RegisterAsync(jobCreator, "Historical Movie Job Creator");
        await AddWorkspaceMemberAsync(setup.Owner.PersonalWorkspace.Id, jobCreatorAuth.User.Id);

        var job = await SeedMovieClipJobAsync(setup, GenerationJobStatus.Pending, "Historical owner fallback control");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var row = await db.GenerationJobs.SingleAsync(item => item.Id == job.Id);
            row.CreatedByUserId = jobCreatorAuth.User.Id;
            row.ProjectId = null;
            db.MovieTeamMembers.RemoveRange(db.MovieTeamMembers.Where(item =>
                item.MovieProjectId == setup.Movie.Project.Id && item.UserId == setup.Owner.User.Id));
            await db.SaveChangesAsync();
        }

        using var ownerRead = await owner.GetAsync($"/api/generation/jobs/{job.Id}");
        using var nonteamCreatorRead = await jobCreator.GetAsync($"/api/generation/jobs/{job.Id}");
        Assert.Equal(HttpStatusCode.OK, ownerRead.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, nonteamCreatorRead.StatusCode);

        var ownerList = await GetJobListAsync(owner, setup.Owner.PersonalWorkspace.Id);
        var creatorList = await GetJobListAsync(jobCreator, setup.Owner.PersonalWorkspace.Id);
        Assert.Contains(ownerList.Items, item => item.Id == job.Id);
        Assert.DoesNotContain(creatorList.Items, item => item.Id == job.Id);

        using var ownerCancel = await SendWithCsrfAsync(owner, HttpMethod.Post, $"/api/generation/jobs/{job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, ownerCancel.StatusCode);
        await AssertJobAndMaterialStatusAsync(job, GenerationJobStatus.Cancelled, "Cancelled");
    }

    private async Task<MovieSetup> CreateMovieSetupAsync(HttpClient ownerClient)
    {
        var owner = await RegisterAsync(ownerClient, "Movie Job Project Owner");
        var movie = await SendWithCsrfAsync<MovieStudioProjectResponse>(ownerClient, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = owner.PersonalWorkspace.Id,
            mode = MovieProjectModes.Full,
            title = $"Generic job permissions {Guid.NewGuid():N}",
            description = "Provider-free Movie generation-job authorization fixture.",
            durationSeconds = 120,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrfAsync<MovieSceneDto>(ownerClient, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new
        {
            title = "Authorization fixture scene",
            summary = "A known scene used only as a durable Movie job target.",
        });
        return new MovieSetup(owner, movie, scene);
    }

    private async Task<IReadOnlyList<SeededMovieJob>> SeedMovieJobFamiliesAsync(
        MovieSetup setup,
        GenerationJobStatus status,
        bool omitGenericProjectLink = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var movie = await db.MovieProjects.AsNoTracking().SingleAsync(item => item.Id == setup.Movie.Project.Id);
        var now = DateTime.UtcNow;
        var jobs = new List<SeededMovieJob>(MovieJobTypes.Length);
        jobs.Add(AddMovieClipJob(db, movie, setup.Scene.Id, GenerationJobTypes.MovieQuickGenerate, status, now));
        jobs.Add(AddMovieClipJob(db, movie, setup.Scene.Id, GenerationJobTypes.MovieClipGenerate, status, now));

        var assemblyId = Guid.NewGuid();
        var assemblyJob = CreateJob(movie, setup.Owner.User.Id, GenerationJobTypes.MovieAssembly, status, now);
        db.GenerationJobs.Add(assemblyJob);
        db.MovieAssemblies.Add(new MovieAssembly
        {
            Id = assemblyId,
            MovieProjectId = movie.Id,
            GenerationJobId = assemblyJob.Id,
            Status = status == GenerationJobStatus.Failed ? MovieAssemblyStatuses.Failed : MovieAssemblyStatuses.Queued,
            OutputWidth = 1920,
            OutputHeight = 1080,
            IdempotencyKey = $"fixture-{Guid.NewGuid():N}",
            RequestFingerprint = Guid.NewGuid().ToString("N"),
            RequestedByUserId = setup.Owner.User.Id,
            CreatedAt = now,
            UpdatedAt = now,
        });
        jobs.Add(ToSeeded(assemblyJob, assemblyId: assemblyId));

        var dialogueClipId = Guid.NewGuid();
        var dialogueLineId = Guid.NewGuid();
        var dialogueTakeId = Guid.NewGuid();
        var dialogueJob = CreateJob(movie, setup.Owner.User.Id, GenerationJobTypes.MovieDialogueVoiceGenerate, status, now);
        var dialogueClip = new MovieClip
        {
            Id = dialogueClipId,
            MovieProjectId = movie.Id,
            Status = MovieClipStatuses.Queued,
            DurationSeconds = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var dialogueLine = new MovieDialogueLine
        {
            Id = dialogueLineId,
            MovieClipId = dialogueClipId,
            Sequence = 1,
            SpeakerName = "Synthetic Speaker",
            Language = MovieDialogueLanguages.English,
            Text = "A provider-free test line.",
            StartMilliseconds = 0,
            EndMilliseconds = 1000,
            CreatedByUserId = setup.Owner.User.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var dialogueTake = new MovieDialogueTake
        {
            Id = dialogueTakeId,
            MovieDialogueLineId = dialogueLineId,
            MovieClipId = dialogueClipId,
            GenerationJobId = dialogueJob.Id,
            VersionNumber = 1,
            Label = "Synthetic dialogue take",
            Status = status == GenerationJobStatus.Failed ? MovieDialogueTakeStatuses.Failed : MovieDialogueTakeStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        };
        dialogueJob.InputJson = JsonSerializer.Serialize(new MovieDialogueVoiceInput(
            dialogueLineId, dialogueClipId, movie.Id, null, dialogueLine.SpeakerName,
            dialogueLine.Text, dialogueLine.Language, 0, 1000, null, dialogueTakeId));
        db.GenerationJobs.Add(dialogueJob);
        db.MovieClips.Add(dialogueClip);
        db.MovieDialogueLines.Add(dialogueLine);
        db.MovieDialogueTakes.Add(dialogueTake);
        jobs.Add(ToSeeded(dialogueJob, dialogueTakeId: dialogueTakeId));

        var soundTrackId = Guid.NewGuid();
        var soundJob = CreateJob(movie, setup.Owner.User.Id, GenerationJobTypes.MovieSoundGenerate, status, now);
        var soundTrack = new MovieSoundTrack
        {
            Id = soundTrackId,
            MovieProjectId = movie.Id,
            CreatedByUserId = setup.Owner.User.Id,
            Kind = MovieSoundKinds.SoundEffect,
            Layer = MovieSoundLayers.Foreground,
            Name = "Synthetic Movie sound",
            Description = "A provider-free sound-job target.",
            StartMilliseconds = 0,
            EndMilliseconds = 1000,
            Status = status == GenerationJobStatus.Failed ? MovieSoundStatuses.Failed : MovieSoundStatuses.Queued,
            SourceKind = MovieSoundSourceKinds.Generated,
            GenerationJobId = soundJob.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        soundJob.InputJson = JsonSerializer.Serialize(new MovieSoundGenerationInput(
            movie.Id, soundTrackId, null, null, soundTrack.Kind, soundTrack.Layer, soundTrack.Description, 1000, null));
        db.GenerationJobs.Add(soundJob);
        db.MovieSoundTracks.Add(soundTrack);
        jobs.Add(ToSeeded(soundJob, soundTrackId: soundTrackId));

        if (omitGenericProjectLink)
        {
            var jobIds = jobs.Select(item => item.Id).ToHashSet();
            foreach (var entry in db.ChangeTracker.Entries<GenerationJob>().Where(entry => jobIds.Contains(entry.Entity.Id)))
                entry.Entity.ProjectId = null;
        }

        await db.SaveChangesAsync();
        return jobs;
    }

    private async Task<SeededMovieJob> SeedMovieClipJobAsync(
        MovieSetup setup,
        GenerationJobStatus status,
        string title,
        bool omitGenericProjectLink = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var movie = await db.MovieProjects.AsNoTracking().SingleAsync(item => item.Id == setup.Movie.Project.Id);
        var seeded = AddMovieClipJob(db, movie, setup.Scene.Id, GenerationJobTypes.MovieClipGenerate, status, DateTime.UtcNow, title);
        if (omitGenericProjectLink)
            db.ChangeTracker.Entries<GenerationJob>().Single(entry => entry.Entity.Id == seeded.Id).Entity.ProjectId = null;
        await db.SaveChangesAsync();
        return seeded;
    }

    private async Task<SeededMovieJob> SeedLegacyMovieJobAsync(MovieSetup setup, GenerationJobStatus status)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var movie = await db.MovieProjects.AsNoTracking().SingleAsync(item => item.Id == setup.Movie.Project.Id);
        var job = CreateJob(movie, setup.Owner.User.Id, GenerationJobTypes.MovieClipGenerate, status, DateTime.UtcNow, "Legacy Movie job input project link");
        job.ProjectId = null;
        job.InputJson = JsonSerializer.Serialize(new { MovieProjectId = movie.Id });
        db.GenerationJobs.Add(job);
        await db.SaveChangesAsync();
        return ToSeeded(job);
    }

    private static SeededMovieJob AddMovieClipJob(
        TaslimDbContext db,
        MovieProject movie,
        Guid sceneId,
        string jobType,
        GenerationJobStatus status,
        DateTime now,
        string? requestedTitle = null)
    {
        var job = CreateJob(movie, movie.CreatedByUserId, jobType, status, now, requestedTitle);
        var clipId = Guid.NewGuid();
        var isQuick = string.Equals(jobType, GenerationJobTypes.MovieQuickGenerate, StringComparison.OrdinalIgnoreCase);
        var clip = new MovieClip
        {
            Id = clipId,
            MovieProjectId = movie.Id,
            MovieSceneId = isQuick ? null : sceneId,
            Status = status == GenerationJobStatus.Failed ? MovieClipStatuses.Failed : MovieClipStatuses.Queued,
            DurationSeconds = 1,
            GenerationJobId = job.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        job.InputJson = JsonSerializer.Serialize(new MovieGenerationInput(
            isQuick ? MovieStudioOperations.QuickMovie : MovieStudioOperations.SceneClip,
            movie.Id,
            clipId,
            isQuick ? null : sceneId,
            null,
            "Synthetic Movie generation target.",
            1,
            movie.AspectRatio,
            movie.Style,
            movie.Language,
            null,
            null,
            null,
            null));
        db.GenerationJobs.Add(job);
        db.MovieClips.Add(clip);
        return ToSeeded(job, movieClipId: clipId);
    }

    private static GenerationJob CreateJob(
        MovieProject movie,
        Guid creatorId,
        string jobType,
        GenerationJobStatus status,
        DateTime createdAt,
        string? requestedTitle = null)
    {
        var marker = requestedTitle ?? $"private-{jobType}-{Guid.NewGuid():N}";
        return new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = movie.WorkspaceId,
            ProjectId = movie.ProjectId,
            CreatedByUserId = creatorId,
            JobType = jobType,
            Status = status,
            Title = marker,
            InputJson = "{}",
            ResultJson = JsonSerializer.Serialize(new { privateMarker = marker }),
            ErrorCode = status == GenerationJobStatus.Failed ? "synthetic_movie_failure" : null,
            ErrorMessage = status == GenerationJobStatus.Failed ? "Synthetic provider-free failed job." : null,
            CreatedAt = createdAt,
            FailedAt = status == GenerationJobStatus.Failed ? createdAt : null,
            ConcurrencyToken = Guid.NewGuid(),
        };
    }

    private static SeededMovieJob ToSeeded(
        GenerationJob job,
        Guid? movieClipId = null,
        Guid? assemblyId = null,
        Guid? dialogueTakeId = null,
        Guid? soundTrackId = null) =>
        new(job.Id, job.JobType, job.Title!, movieClipId, assemblyId, dialogueTakeId, soundTrackId);

    private async Task<int> CountMovieJobsAsync(Guid workspaceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.GenerationJobs.CountAsync(item => item.WorkspaceId == workspaceId && MovieJobTypes.Contains(item.JobType));
    }

    private async Task AssertJobAndMaterialStatusAsync(SeededMovieJob seeded, GenerationJobStatus expectedJobStatus, string expectedMaterialStatus)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == seeded.Id);
        Assert.Equal(expectedJobStatus, job.Status);
        if (seeded.MovieClipId.HasValue)
        {
            var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == seeded.MovieClipId.Value);
            Assert.Equal(expectedMaterialStatus, clip.Status);
        }
        if (seeded.AssemblyId.HasValue)
        {
            var assembly = await db.MovieAssemblies.AsNoTracking().SingleAsync(item => item.Id == seeded.AssemblyId.Value);
            Assert.Equal(expectedMaterialStatus, assembly.Status);
        }
        if (seeded.DialogueTakeId.HasValue)
        {
            var take = await db.MovieDialogueTakes.AsNoTracking().SingleAsync(item => item.Id == seeded.DialogueTakeId.Value);
            Assert.Equal(expectedMaterialStatus, take.Status);
        }
        if (seeded.SoundTrackId.HasValue)
        {
            var track = await db.MovieSoundTracks.AsNoTracking().SingleAsync(item => item.Id == seeded.SoundTrackId.Value);
            Assert.Equal(expectedMaterialStatus, track.Status);
        }
    }

    private async Task<MovieTeamMemberDto> AddMovieTeamMemberAsync(
        HttpClient owner,
        Guid movieProjectId,
        Guid userId,
        string role,
        IReadOnlyList<MoviePermissionOverrideRequest>? permissionOverrides = null)
    {
        return await SendWithCsrfAsync<MovieTeamMemberDto>(owner, HttpMethod.Post,
            $"/api/movie-studio/projects/{movieProjectId}/collaboration/team", new
            {
                userId,
                role,
                permissions = Array.Empty<string>(),
                permissionOverrides = permissionOverrides ?? Array.Empty<MoviePermissionOverrideRequest>(),
            });
    }

    private async Task AddWorkspaceMemberAsync(Guid workspaceId, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UserId = userId,
            Role = WorkspaceRole.Member,
            JoinedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string displayName)
    {
        return await SendWithCsrfAsync<AuthResponse>(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"movie-job-permissions-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
    }

    private static async Task<GenerationJobListDto> GetJobListAsync(HttpClient client, Guid workspaceId)
    {
        using var response = await client.GetAsync($"/api/generation/jobs?workspaceId={workspaceId}&page=1&pageSize=100");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<GenerationJobListDto>())!;
    }

    private static async Task<T> SendWithCsrfAsync<T>(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        using var response = await SendWithCsrfAsync(client, method, path, payload, idempotencyKey);
        Assert.True(response.IsSuccessStatusCode, $"{method} {path} returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    private sealed record MovieSetup(AuthResponse Owner, MovieStudioProjectResponse Movie, MovieSceneDto Scene);

    private sealed record SeededMovieJob(
        Guid Id,
        string JobType,
        string Marker,
        Guid? MovieClipId = null,
        Guid? AssemblyId = null,
        Guid? DialogueTakeId = null,
        Guid? SoundTrackId = null);
}
