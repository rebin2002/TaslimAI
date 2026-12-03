using System.Net;
using System.Net.Http.Json;
using System.Text;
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
/// Exercises the ordinary authenticated HTTP review route with a grounded local
/// source. These tests use SQLite and no media/provider services.
/// </summary>
public sealed class MovieMissingInsertDecisionRequestApiTests : IClassFixture<GenerationJobsNoWorkerFactory>
{
    private readonly GenerationJobsNoWorkerFactory factory;

    public MovieMissingInsertDecisionRequestApiTests(GenerationJobsNoWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Omitted_null_empty_and_invalid_decisions_never_approve_but_explicit_decisions_are_preserved()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var project = await CreateMovieAsync(client, auth.PersonalWorkspace.Id);
        var approvedId = await SeedGroundedDecisionAsync(project.Project.Id, auth.User.Id);

        foreach (var body in new[] { "{}", "{\"decision\":null}", "{\"decision\":\"\"}", "{\"decision\":\"   \"}", "{\"decision\":\"Approve\"}" })
        {
            using var response = await SendRawWithCsrfAsync(client, $"/api/movie-studio/insert-planner/decisions/{approvedId}/review", body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("MOVIE_INSERT_REVIEW_INVALID", error.GetProperty("error").GetProperty("code").GetString());
            await AssertPendingAsync(approvedId);
        }

        using (var explicitApproval = await SendRawWithCsrfAsync(client, $"/api/movie-studio/insert-planner/decisions/{approvedId}/review", "{\"decision\":\"Approved\"}"))
        {
            Assert.Equal(HttpStatusCode.OK, explicitApproval.StatusCode);
            var result = await explicitApproval.Content.ReadFromJsonAsync<MovieMissingInsertDecisionDto>();
            Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, result!.Status);
            Assert.Equal(result.AnchorTakeId, result.SelectedTakeId);
        }

        var rejectedId = await SeedGroundedDecisionAsync(project.Project.Id, auth.User.Id);
        using var explicitRejection = await SendRawWithCsrfAsync(client, $"/api/movie-studio/insert-planner/decisions/{rejectedId}/review", "{\"decision\":\"Rejected\"}");
        Assert.Equal(HttpStatusCode.OK, explicitRejection.StatusCode);
        var rejected = await explicitRejection.Content.ReadFromJsonAsync<MovieMissingInsertDecisionDto>();
        Assert.Equal(MovieMissingInsertDecisionStatuses.Rejected, rejected!.Status);
        Assert.Null(rejected.SelectedTakeId);
    }

    [Fact]
    public async Task Approve_only_reviewer_can_approve_own_proposal_but_cannot_apply_without_edit_permission()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var project = await CreateMovieAsync(client, auth.PersonalWorkspace.Id);
        var decisionId = await SeedGroundedDecisionAsync(project.Project.Id, auth.User.Id);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var member = await db.MovieTeamMembers
                .SingleAsync(item => item.MovieProjectId == project.Project.Id && item.UserId == auth.User.Id);
            member.Role = MovieTeamRoles.Writer;
            member.IsProjectOwner = false;
            member.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();

            await db.MovieTeamMemberPermissions
                .Where(item => item.MovieTeamMemberId == member.Id)
                .ExecuteDeleteAsync();
            db.MovieTeamMemberPermissions.AddRange(new MovieTeamMemberPermission
            {
                Id = Guid.NewGuid(), MovieTeamMemberId = member.Id, Permission = MoviePermissions.Approve, Granted = true,
            }, new MovieTeamMemberPermission
            {
                Id = Guid.NewGuid(), MovieTeamMemberId = member.Id, Permission = MoviePermissions.Edit, Granted = false,
            });
            await db.SaveChangesAsync();
        }

        using var capabilitiesResponse = await client.GetAsync($"/api/movie-studio/projects/{project.Project.Id}/capabilities");
        Assert.Equal(HttpStatusCode.OK, capabilitiesResponse.StatusCode);
        var capabilities = (await capabilitiesResponse.Content.ReadFromJsonAsync<MovieCapabilityResponse>())!;
        Assert.Contains(MoviePermissions.Approve, capabilities.Permissions);
        Assert.DoesNotContain(MoviePermissions.Edit, capabilities.Permissions);

        using var approval = await SendWithCsrfAsync(client, HttpMethod.Post,
            $"/api/movie-studio/insert-planner/decisions/{decisionId}/review",
            new MovieMissingInsertReviewRequest { Decision = MovieMissingInsertDecisionStatuses.Approved });
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        var approved = (await approval.Content.ReadFromJsonAsync<MovieMissingInsertDecisionDto>())!;
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, approved.Status);
        Assert.Equal(auth.User.Id, approved.ReviewedByUserId);

        using var apply = await SendWithCsrfAsync(client, HttpMethod.Post,
            $"/api/movie-studio/insert-planner/decisions/{decisionId}/apply", new { });
        Assert.Equal(HttpStatusCode.NotFound, apply.StatusCode);
        var error = await apply.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MOVIE_INSERT_DECISION_NOT_FOUND", error.GetProperty("error").GetProperty("code").GetString());

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var persisted = await verifyDb.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == decisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, persisted.Status);
        Assert.Null(persisted.AppliedByUserId);
        Assert.Null(persisted.AppliedAt);
        Assert.Null(persisted.AppliedTimelineRevisionId);
    }

    private async Task AssertPendingAsync(Guid decisionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var persisted = await db.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == decisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.PendingReview, persisted.Status);
        Assert.Null(persisted.ReviewedByUserId);
        Assert.Null(persisted.ReviewedAt);
        Assert.Null(persisted.ReviewNote);
        Assert.Null(persisted.SelectedTakeId);
        Assert.Null(persisted.SelectedSelectId);
    }

    private async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Insert Review Owner",
            email = $"insert-review-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<MovieStudioProjectResponse> CreateMovieAsync(HttpClient client, Guid workspaceId)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId,
            mode = MovieProjectModes.Full,
            title = "Insert request regression",
            description = "Provider-free local review fixture.",
            durationSeconds = 30,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<MovieStudioProjectResponse>())!;
    }

    private async Task<Guid> SeedGroundedDecisionAsync(Guid movieProjectId, Guid ownerUserId)
    {
        var now = DateTime.UtcNow;
        var sceneId = Guid.NewGuid();
        var shotId = Guid.NewGuid();
        var takeId = Guid.NewGuid();
        var decisionId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.MovieScenes.Add(new MovieScene
        {
            Id = sceneId, MovieProjectId = movieProjectId, Sequence = 701, Title = "Grounding scene",
            Summary = "Local provider-free review test.", CreatedAt = now, UpdatedAt = now,
        });
        db.MovieShots.Add(new MovieShot
        {
            Id = shotId, MovieSceneId = sceneId, Sequence = 1, Description = "Grounding shot", CreatedAt = now, UpdatedAt = now,
        });
        // SelectedAt is the server's supported selected-source evidence; leaving
        // the reverse shot pointer empty avoids an EF insert-order cycle.
        db.MovieTakes.Add(new MovieTake
        {
            Id = takeId, MovieShotId = shotId, VersionNumber = 1, Label = "Selected test take",
            Status = MovieTakeStatuses.Selected, SelectedAt = now, CreatedAt = now, UpdatedAt = now,
        });

        // Keep both review cases grounded on the project's single canonical timeline.
        Guid revisionId;
        int revisionNumber;
        Guid trackId;
        Guid gapItemId;
        var timeline = await db.MovieTimelines.SingleOrDefaultAsync(item => item.MovieProjectId == movieProjectId);
        if (timeline is null)
        {
            var timelineId = Guid.NewGuid();
            revisionId = Guid.NewGuid();
            revisionNumber = 1;
            trackId = Guid.NewGuid();
            gapItemId = Guid.NewGuid();
            db.MovieTimelines.Add(new MovieTimeline
            {
                Id = timelineId, MovieProjectId = movieProjectId, CurrentRevisionNumber = 1, CreatedAt = now, UpdatedAt = now,
                Revisions =
                [
                    new MovieTimelineRevision
                    {
                        Id = revisionId, MovieTimelineId = timelineId, RevisionNumber = 1, Status = MovieTimelineRevisionStatuses.Draft,
                        DurationMilliseconds = 1_000, CreatedByUserId = ownerUserId, CreatedAt = now, UpdatedAt = now,
                        Tracks =
                        [
                            new MovieTimelineTrack
                            {
                                Id = trackId, MovieTimelineRevisionId = revisionId, TrackNumber = 1,
                                Kind = MovieTimelineTrackKinds.Video, CreatedAt = now, UpdatedAt = now,
                                Items =
                                [
                                    new MovieTimelineItem
                                    {
                                        Id = gapItemId, MovieTimelineTrackId = trackId, Sequence = 1, Kind = MovieTimelineItemKinds.Gap,
                                        TimelineInMilliseconds = 0, TimelineOutMilliseconds = 1_000, DurationMilliseconds = 1_000,
                                        CreatedAt = now, UpdatedAt = now,
                                    },
                                ],
                            },
                        ],
                    },
                ],
            });
            await db.SaveChangesAsync();
            timeline = await db.MovieTimelines.SingleAsync(item => item.Id == timelineId);
            timeline.CurrentRevisionId = revisionId;
            await db.SaveChangesAsync();
        }
        else
        {
            revisionId = timeline.CurrentRevisionId
                ?? throw new InvalidOperationException("The API fixture requires a canonical timeline revision.");
            revisionNumber = timeline.CurrentRevisionNumber;
            trackId = await db.MovieTimelineTracks
                .Where(item => item.MovieTimelineRevisionId == revisionId && item.Kind == MovieTimelineTrackKinds.Video)
                .Select(item => item.Id)
                .SingleAsync();
            gapItemId = await db.MovieTimelineItems
                .Where(item => item.MovieTimelineTrackId == trackId && item.Kind == MovieTimelineItemKinds.Gap
                    && item.TimelineInMilliseconds == 0 && item.TimelineOutMilliseconds == 1_000)
                .Select(item => item.Id)
                .SingleAsync();
        }

        db.MovieMissingInsertDecisions.Add(new MovieMissingInsertDecision
        {
            Id = decisionId, MovieProjectId = movieProjectId, ProposalId = Guid.NewGuid(), GapId = Guid.NewGuid(),
            TimelineRevisionId = revisionId, TimelineRevisionNumber = revisionNumber, TrackId = trackId, AfterTimelineItemId = gapItemId,
            TimelineInMilliseconds = 0, TimelineOutMilliseconds = 1_000, SceneId = sceneId,
            AnchorShotId = shotId, AnchorTakeId = takeId, ProductionKitHash = "provider-free-test-kit",
            ContractVersion = MovieMissingInsertPlanner.ContractVersion, InsertType = MovieMissingInsertProposalTypes.Detail,
            DurationMilliseconds = 1_000, Description = "Test-only grounded proposal", Purpose = "Request default regression",
            ProposalGroundingJson = "{}", ContinuityAnchorJson = "{}", ScreenDirectionAnchorJson = "{}",
            Status = MovieMissingInsertDecisionStatuses.PendingReview, CreatedByUserId = ownerUserId, CreatedAt = now,
        });
        await db.SaveChangesAsync();
        return decisionId;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, HttpMethod method, string path, object payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(payload) };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendRawWithCsrfAsync(HttpClient client, string path, string json)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        return await client.SendAsync(request);
    }
}
