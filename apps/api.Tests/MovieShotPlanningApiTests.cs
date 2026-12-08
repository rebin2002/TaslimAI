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

public sealed class MovieShotPlanningApiTests : IClassFixture<GenerationJobsNoWorkerFactory>
{
    private readonly GenerationJobsNoWorkerFactory factory;

    public MovieShotPlanningApiTests(GenerationJobsNoWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Shot_plan_is_explainable_orderable_archivable_and_never_queues_generation()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Shot Planner");
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id);
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "Dawn", summary = "A quiet opening beat.", durationSeconds = 20 });
        var incomplete = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "The street waits." });
        Assert.False(incomplete.Readiness.Ready);
        Assert.Contains("Shot purpose", incomplete.Readiness.Missing);
        Assert.Contains("Expected duration", incomplete.Readiness.Missing);
        var blockedGeneration = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-studio/shots/{incomplete.Id}/generate", new { });
        Assert.Equal(HttpStatusCode.BadRequest, blockedGeneration.StatusCode);

        var ready = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new
        {
            description = "The lead crosses into the pool of morning light.",
            purpose = "Introduce the lead and establish the morning mood.",
            subjects = "Mara, carrying a canvas bag",
            locationSet = "Old city street set",
            durationSeconds = 8,
            productionRequirements = "Canvas bag; restrained crossing performance.",
            continuityReferences = "Guide: cool dawn palette; follows the empty street.",
            cameraAndFraming = "Medium-wide, eye level",
        });
        Assert.True(ready.Readiness.Ready);
        Assert.Equal("ReadyForStoryboard", ready.PlanState);

        var reordered = await SendWithCsrf<MovieSceneShotPlanDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{ready.Id}/reorder", new { sequence = 1 });
        Assert.Equal(ready.Id, reordered.Shots[0].Id);
        Assert.Equal(2, reordered.ShotCount);
        Assert.Equal(1, reordered.ReadyShotCount);

        var archived = await SendWithCsrf<MovieSceneShotPlanDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{incomplete.Id}/archive", null);
        Assert.Equal(1, archived.ActiveShotCount);
        Assert.Equal("Archived", archived.Shots.Single(item => item.Id == incomplete.Id).Status);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(0, await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
    }

    [Fact]
    public async Task Shot_production_contract_is_persisted_and_returned_without_provider_fields()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Shot Contract Planner");
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id);
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "Contract", summary = "A contract test scene." });

        var shot = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new
        {
            title = "  عند الباب  ",
            description = "The lead holds on the doorway.",
            durationSeconds = 12,
            narrativeImportance = "critical",
            cinematography = new { intent = "Intimate", presetId = "intimate-naturalism" },
            screenDirection = new { axis = "hallway-a", orientation = "side_a", exitDirection = "screen_right", spatialAnchor = "door" },
            productionComplexity = new { level = "high", drivers = new[] { "continuity", "performance" }, notes = "Protect the blocking." },
            qualityRequirements = new { minimumLevel = MovieQualityLevels.Cinematic, acceptanceCriteria = new[] { "Readable expression" } },
            continuitySensitivity = "locked",
            upscaleSuitability = "preferred",
            targetOutputRequirements = new { aspectRatio = "16:9", resolutionIntent = "uhd", frameRateIntent = "24 fps" },
        });

        var revised = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Patch, $"/api/movie-studio/shots/{shot.Id}", new
        {
            description = "The lead pauses at the second knock.",
            durationSeconds = 12,
            preserveAdvancedPlan = true,
        });
        Assert.Equal("عند الباب", shot.Title);
        Assert.Equal(shot.Title, revised.Title);
        var renamed = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Patch, $"/api/movie-studio/shots/{shot.Id}", new
        {
            title = "The second knock", description = revised.Description, durationSeconds = 12, preserveAdvancedPlan = true,
        });
        var persisted = await client.GetFromJsonAsync<MovieShotDto>($"/api/movie-studio/shots/{shot.Id}");
        Assert.Equal("The second knock", persisted!.Title);
        Assert.Equal(revised.Description, renamed.Description);
        var board = await client.GetFromJsonAsync<MovieStoryboardProjectDto>($"/api/movie-studio/projects/{movie.Project.Id}/storyboard");
        Assert.Equal(renamed.Title, board!.Scenes.SelectMany(scene => scene.Shots).Single(s => s.Id == shot.Id).Title);
        var invalid = await SendWithCsrf(client, HttpMethod.Patch, $"/api/movie-studio/shots/{shot.Id}", new
        {
            title = new string('x', MovieShot.MaxTitleLength + 1), description = revised.Description, preserveAdvancedPlan = true,
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("The lead pauses at the second knock.", revised.Description);
        Assert.Equal(shot.CinematographyJson, revised.CinematographyJson);
        Assert.Equal(shot.ScreenDirection, revised.ScreenDirection);
        Assert.Equal(shot.ProductionContract!.NarrativeImportance, revised.ProductionContract!.NarrativeImportance);
        Assert.Equal(JsonSerializer.Serialize(shot.ProductionContract.ProductionComplexity), JsonSerializer.Serialize(revised.ProductionContract.ProductionComplexity));
        Assert.Equal(JsonSerializer.Serialize(shot.ProductionContract.QualityRequirements), JsonSerializer.Serialize(revised.ProductionContract.QualityRequirements));
        Assert.Equal(shot.ProductionContract.TargetOutputRequirements, revised.ProductionContract.TargetOutputRequirements);
        Assert.Equal(shot.ProductionContract.ContinuitySensitivity, revised.ProductionContract.ContinuitySensitivity);
        Assert.Equal(shot.ProductionContract.UpscaleSuitability, revised.ProductionContract.UpscaleSuitability);
        Assert.NotNull(shot.ProductionContract);
        Assert.Equal(12, shot.ProductionContract!.DurationSeconds);
        Assert.Equal(MovieShotNarrativeImportance.Critical, shot.ProductionContract.NarrativeImportance);
        Assert.Equal(MovieShotComplexityLevels.High, shot.ProductionContract.ProductionComplexity!.Level);
        Assert.Equal(MovieQualityLevels.Cinematic, shot.ProductionContract.QualityRequirements!.MinimumLevel);
        Assert.Equal(MovieShotContinuitySensitivities.Locked, shot.ProductionContract.ContinuitySensitivity);
        Assert.Equal(MovieShotUpscaleSuitabilities.Preferred, shot.ProductionContract.UpscaleSuitability);
        Assert.Equal("uhd", shot.ProductionContract.TargetOutputRequirements!.ResolutionIntent);
        Assert.DoesNotContain("provider", (await client.GetStringAsync($"/api/movie-studio/shots/{shot.Id}")), StringComparison.OrdinalIgnoreCase);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var stored = await db.MovieShots.SingleAsync(item => item.Id == shot.Id);
        Assert.Equal(MovieShotNarrativeImportance.Critical, stored.NarrativeImportance);
        Assert.Contains("continuity", stored.ProductionComplexityJson, StringComparison.Ordinal);
        Assert.Contains("resolutionIntent", stored.TargetOutputRequirementsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shot_edit_and_generation_respect_collaboration_boundaries()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner, "Planning Owner");
        var movie = await CreateMovie(owner, ownerAuth.PersonalWorkspace.Id);
        var scene = await SendWithCsrf<MovieSceneDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "Interior", summary = "A tense exchange." });
        var shot = await SendWithCsrf<MovieShotDto>(owner, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "Two figures face each other." });

        using var writer = factory.CreateClient();
        var writerAuth = await Register(writer, "Planning Viewer");
        await AddWorkspaceMember(movie.Project.WorkspaceId, writerAuth.User.Id);
        await SendWithCsrf<MovieTeamMemberDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/collaboration/team", new
        {
            userId = writerAuth.User.Id,
            role = MovieTeamRoles.Writer,
            permissions = Array.Empty<string>(),
            permissionOverrides = new[] { new { permission = MoviePermissions.Edit, granted = false } },
        });

        var edit = await SendWithCsrf(writer, HttpMethod.Patch, $"/api/movie-studio/shots/{shot.Id}", new { description = "Attempted edit." });
        Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
        var generation = await SendWithCsrf(writer, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/generate", new { });
        Assert.Equal(HttpStatusCode.NotFound, generation.StatusCode);
    }

    [Fact]
    public async Task Duration_budget_endpoint_reports_nested_30_second_runtime_without_generation()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Duration Planner");
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id, 30);
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "Short scene", summary = "A bounded scene.", durationSeconds = 30 });
        await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "First beat.", durationSeconds = 10 });
        await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "Second beat.", durationSeconds = 20 });
        var invalidScene = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "Invalid", summary = "Zero is not a duration.", durationSeconds = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, invalidScene.StatusCode);
        Assert.Contains("greater than zero", await invalidScene.Content.ReadAsStringAsync());

        var budget = await client.GetFromJsonAsync<MovieDurationBudgetResult>($"/api/movie-studio/projects/{movie.Project.Id}/duration-budget");

        Assert.NotNull(budget);
        Assert.Equal(MovieDurationBudgetStatuses.Valid, budget!.Status);
        Assert.Equal(30, budget.TargetDurationSeconds);
        Assert.Equal(30, budget.TotalSceneDurationSeconds);
        Assert.Equal(30, budget.TotalShotDurationSeconds);
        Assert.Empty(budget.Diagnostics);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(0, await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
    }

    private async Task<AuthResponse> Register(HttpClient client, string displayName)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"movie-shot-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<MovieStudioProjectResponse> CreateMovie(HttpClient client, Guid workspaceId, int durationSeconds = 60)
    {
        return await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId,
            mode = MovieProjectModes.Full,
            title = "Shot planning test",
            description = "A durable shot planning test movie.",
            durationSeconds,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
    }

    private async Task AddWorkspaceMember(Guid workspaceId, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Member, JoinedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private static async Task<T> SendWithCsrf<T>(HttpClient client, HttpMethod method, string path, object? payload)
    {
        using var response = await SendWithCsrf(client, method, path, payload);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}
