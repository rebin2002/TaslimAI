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
/// HTTP authorization boundary for the three persisted Movie Selects mutations.
/// Each case uses two ordinary registered test users, a benign local movie project,
/// a CSRF-protected outsider POST, and a database read-back proving denial did not
/// create, review, or apply a decision. No media, provider, purchase, or production
/// data is involved.
/// </summary>
public sealed class MovieMissingInsertDecisionAuthorizationApiTests : IClassFixture<GenerationJobsNoWorkerFactory>
{
    private readonly GenerationJobsNoWorkerFactory factory;

    public MovieMissingInsertDecisionAuthorizationApiTests(GenerationJobsNoWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Outsider_materializing_foreign_selects_is_not_found_and_creates_no_decisions()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await RegisterAsync(owner, "Selects Materialize Owner");
        var project = await CreateMovieAsync(owner, ownerAuth.PersonalWorkspace.Id, "Selects materialize outsider test");
        using var outsider = factory.CreateClient();
        await RegisterAsync(outsider, "Selects Materialize Outsider");

        using var foreign = await SendWithCsrfAsync(
            outsider,
            HttpMethod.Post,
            $"/api/movie-studio/projects/{project.Project.Id}/insert-planner/decisions",
            new MovieMissingInsertMaterializeRequest());
        using var missing = await SendWithCsrfAsync(
            outsider,
            HttpMethod.Post,
            $"/api/movie-studio/projects/{Guid.NewGuid()}/insert-planner/decisions",
            new MovieMissingInsertMaterializeRequest());

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var identity = await ErrorIdentityAsync(foreign);
        Assert.Equal(identity, await ErrorIdentityAsync(missing));
        Assert.Equal("MOVIE_PROJECT_NOT_FOUND", identity.Code);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.MovieMissingInsertDecisions.AsNoTracking().AnyAsync(item => item.MovieProjectId == project.Project.Id));
    }

    [Fact]
    public async Task Outsider_reviewing_a_foreign_select_is_not_found_and_leaves_it_pending()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await RegisterAsync(owner, "Selects Review Owner");
        var project = await CreateMovieAsync(owner, ownerAuth.PersonalWorkspace.Id, "Selects review outsider test");
        var decisionId = await SeedDecisionAsync(project.Project.Id, ownerAuth.User.Id, MovieMissingInsertDecisionStatuses.PendingReview);
        using var outsider = factory.CreateClient();
        await RegisterAsync(outsider, "Selects Review Outsider");

        using var foreign = await SendWithCsrfAsync(
            outsider,
            HttpMethod.Post,
            $"/api/movie-studio/insert-planner/decisions/{decisionId}/review",
            new MovieMissingInsertReviewRequest { Decision = MovieMissingInsertDecisionStatuses.Rejected, Comment = "benign denial fixture" });
        using var missing = await SendWithCsrfAsync(
            outsider,
            HttpMethod.Post,
            $"/api/movie-studio/insert-planner/decisions/{Guid.NewGuid()}/review",
            new MovieMissingInsertReviewRequest { Decision = MovieMissingInsertDecisionStatuses.Rejected, Comment = "benign denial fixture" });

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var identity = await ErrorIdentityAsync(foreign);
        Assert.Equal(identity, await ErrorIdentityAsync(missing));
        Assert.Equal("MOVIE_INSERT_DECISION_NOT_FOUND", identity.Code);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var persisted = await db.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == decisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.PendingReview, persisted.Status);
        Assert.Null(persisted.ReviewedByUserId);
        Assert.Null(persisted.ReviewedAt);
        Assert.Null(persisted.ReviewNote);
    }

    [Fact]
    public async Task Outsider_applying_a_foreign_select_is_not_found_and_leaves_it_approved()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await RegisterAsync(owner, "Selects Apply Owner");
        var project = await CreateMovieAsync(owner, ownerAuth.PersonalWorkspace.Id, "Selects apply outsider test");
        var decisionId = await SeedDecisionAsync(project.Project.Id, ownerAuth.User.Id, MovieMissingInsertDecisionStatuses.Approved);
        using var outsider = factory.CreateClient();
        await RegisterAsync(outsider, "Selects Apply Outsider");

        using var foreign = await SendWithCsrfAsync(
            outsider,
            HttpMethod.Post,
            $"/api/movie-studio/insert-planner/decisions/{decisionId}/apply",
            null);
        using var missing = await SendWithCsrfAsync(
            outsider,
            HttpMethod.Post,
            $"/api/movie-studio/insert-planner/decisions/{Guid.NewGuid()}/apply",
            null);

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var identity = await ErrorIdentityAsync(foreign);
        Assert.Equal(identity, await ErrorIdentityAsync(missing));
        Assert.Equal("MOVIE_INSERT_DECISION_NOT_FOUND", identity.Code);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var persisted = await db.MovieMissingInsertDecisions.AsNoTracking().SingleAsync(item => item.Id == decisionId);
        Assert.Equal(MovieMissingInsertDecisionStatuses.Approved, persisted.Status);
        Assert.Null(persisted.AppliedByUserId);
        Assert.Null(persisted.AppliedAt);
        Assert.Null(persisted.AppliedTimelineRevisionId);
    }

    private async Task<AuthResponse> RegisterAsync(HttpClient client, string displayName)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"selects-auth-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<MovieStudioProjectResponse> CreateMovieAsync(HttpClient client, Guid workspaceId, string title)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId,
            mode = MovieProjectModes.Full,
            title,
            description = "Provider-free outsider authorization fixture.",
            durationSeconds = 30,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<MovieStudioProjectResponse>())!;
    }

    private async Task<Guid> SeedDecisionAsync(Guid movieProjectId, Guid ownerUserId, string status)
    {
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.MovieMissingInsertDecisions.Add(new MovieMissingInsertDecision
        {
            Id = id,
            MovieProjectId = movieProjectId,
            ProposalId = Guid.NewGuid(),
            GapId = Guid.NewGuid(),
            TimelineRevisionId = Guid.NewGuid(),
            TimelineRevisionNumber = 1,
            TrackId = Guid.NewGuid(),
            TimelineInMilliseconds = 0,
            TimelineOutMilliseconds = 1_000,
            AnchorShotId = Guid.NewGuid(),
            AnchorTakeId = Guid.NewGuid(),
            SelectedTakeId = status == MovieMissingInsertDecisionStatuses.Approved ? Guid.NewGuid() : null,
            ProductionKitHash = "benign-test-kit-hash",
            ContractVersion = MovieMissingInsertPlanner.ContractVersion,
            InsertType = MovieMissingInsertProposalTypes.Detail,
            DurationMilliseconds = 1_000,
            Description = "Test-only bounded proposal",
            Purpose = "Authorization regression fixture",
            ProposalGroundingJson = "{}",
            ContinuityAnchorJson = "{}",
            ScreenDirectionAnchorJson = "{}",
            Status = status,
            CreatedByUserId = ownerUserId,
            CreatedAt = now,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var tokenBody = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        var token = tokenBody.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, path)
        {
            Content = payload is null ? null : JsonContent.Create(payload),
        };
        request.Headers.Add("X-CSRF-TOKEN", token);
        return await client.SendAsync(request);
    }

    private static async Task<(string? Code, string? Message)> ErrorIdentityAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var error = body.GetProperty("error");
        return (error.GetProperty("code").GetString(), error.GetProperty("message").GetString());
    }
}
