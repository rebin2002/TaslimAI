using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;
using static Taslim.Api.Tests.MovieOperationalFixtures;

namespace Taslim.Api.Tests;

public sealed class FullMovieSettingsTests(MovieOperationalNoWorkerFactory factory) : IClassFixture<MovieOperationalNoWorkerFactory>
{
    private const string Projects = "/api/movie-studio/projects";

    [Fact]
    public async Task TitleAloneCreatesAnEmptyMovieAndSettingsPersistWithoutCreatingJobs()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "Full movie owner");
        var workspaceId = auth.PersonalWorkspace.Id;
        var created = await PostAsync<MovieStudioProjectResponse>(client, Projects + "/full-draft",
            new { workspaceId, title = "  First film  ", description = "ignored", durationSeconds = 700, mode = "Quick" });
        Assert.Null(created.Job);
        var film = created.Project;
        Assert.Equal("Full", film.Mode);
        Assert.Equal("First film", film.Title);
        Assert.Equal("", film.Description);
        Assert.Equal(30, film.DurationSeconds);
        Assert.Null(film.ProjectId);
        Assert.Null(film.OutputSettings);
        Assert.Empty(film.Scenes);
        var path = $"{Projects}/{film.Id}/settings";
        var draft = await GetAsync<FullMovieSettings>(client, path);
        Assert.True(draft.CanEdit && draft.CanEditRuntime && draft.CanLink);
        var proposal = draft with
        {
            Description = new string('x', 3000), DurationSeconds = 7200, AspectRatio = "9:16", Language = "ku",
            Style = "documentary", AdditionalInstructions = "Morning", OutputSettings = new("1080p", "Standard", true),
            CameraLanguage = "Slow", VisualLanguage = "Natural", SoundAndNarration = "Wind",
            ColorAndLighting = "Dawn", ContinuityRules = "Red coat",
        };
        using var save = await SendWithCsrfAsync(client, HttpMethod.Put, path, proposal);
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        var reopened = await GetAsync<FullMovieSettings>(client, path);
        Assert.Equal(proposal with { UpdatedAt = reopened.UpdatedAt, GuideRevision = 2 }, reopened);
        Assert.Equal(HttpStatusCode.Conflict, (await SendWithCsrfAsync(client, HttpMethod.Put, path, draft)).StatusCode);
        var persisted = await GetAsync<MovieStudioProjectDto>(client, $"{Projects}/{film.Id}");
        Assert.Equal(proposal.Description, persisted.Description);
        Assert.Equal(proposal.OutputSettings, persisted.OutputSettings);
        Assert.Equal("Red coat", persisted.Guide.ContinuityRules);
        Assert.Empty(persisted.Clips);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AnyAsync(j => j.WorkspaceId == workspaceId));
    }

    [Fact]
    public async Task EachSoundCombinationRoundTripsWithoutRequiringQuickSpeakersOrCreatingJobs()
    {
        using var client = factory.CreateClient();
        var workspaceId = (await RegisterAsync(client, "Mix editor")).PersonalWorkspace.Id;
        var film = await PostAsync<MovieStudioProjectResponse>(client, Projects + "/full-draft", new { workspaceId, title = "Layers" });
        var path = $"{Projects}/{film.Project.Id}/settings";
        var draft = await GetAsync<FullMovieSettings>(client, path);
        for (var mask=0; mask<8; mask++)
        {
            var output = new MovieOutputSettings("1080p","Standard",false,(mask&1)>0,
                (mask&4)>0 ? "wind" : null,(mask&2)>0,true);
            using var saved = await SendWithCsrfAsync(client,HttpMethod.Put,path,draft with { OutputSettings = output });
            Assert.True(saved.IsSuccessStatusCode,await saved.Content.ReadAsStringAsync());
            draft = await GetAsync<FullMovieSettings>(client,path);
            Assert.Equal(output,draft.OutputSettings);
        }
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AnyAsync(j=>j.WorkspaceId==workspaceId));
    }

    [Fact]
    public async Task SavingHonorsAccessGuideLocksRuntimeLocksAndWorkspaceBoundaries()
    {
        using var client = factory.CreateClient();
        using var other = factory.CreateClient();
        var workspaceId = (await RegisterAsync(client, "Film one")).PersonalWorkspace.Id;
        var otherId = (await RegisterAsync(other, "Film two")).PersonalWorkspace.Id;
        var movie = await PostAsync<MovieStudioProjectResponse>(client, Projects + "/full-draft", new { workspaceId, title = "Film" });
        var foreign = await PostAsync<MovieStudioProjectResponse>(other, Projects, new
            { workspaceId = otherId, title = "Other", mode = "Full", description = "Other workspace", durationSeconds = 5 });
        var path = $"{Projects}/{movie.Project.Id}";
        var settings = path + "/settings";
        var draft = await GetAsync<FullMovieSettings>(client, settings);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(settings)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendWithCsrfAsync(other, HttpMethod.Put, settings, draft)).StatusCode);
        Assert.False((await client.PutAsJsonAsync(settings, draft)).IsSuccessStatusCode);
        foreach (var invalid in new[] { draft with { ProjectId = foreign.Project.ProjectId }, draft with { DurationSeconds = 7201 },
            draft with { OutputSettings = new("8K", "Standard", false) }, draft with { CameraLanguage = new string('x', 4001) } })
            Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Put, settings, invalid)).StatusCode);
        var parent = await PostAsync<MovieStudioProjectResponse>(client, Projects, new
            { workspaceId, title = "Parent", mode = "Full", description = "Original", durationSeconds = 5 });
        (await SendWithCsrfAsync(client, HttpMethod.Put, settings, draft with { ProjectId = parent.Project.ProjectId })).EnsureSuccessStatusCode();
        await PostAsync<JsonElement>(client, path + "/guide/lock", new { revisionNumber = 1 });
        await PostAsync<JsonElement>(client, path + "/scenes", new { title = "Introduction", summary = "An opening scene", durationSeconds = 5 });
        var locked = await GetAsync<FullMovieSettings>(client, settings);
        Assert.Equal(parent.Project.ProjectId, locked.ProjectId);
        Assert.True(locked.GuideLocked);
        Assert.False(locked.CanEditRuntime || locked.CanLink);
        Assert.Equal(HttpStatusCode.Conflict, (await SendWithCsrfAsync(client, HttpMethod.Put, settings,
            locked with { GuideLocked = false, VisualLanguage = "Change" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Put, settings,
            locked with { CanEditRuntime = true, DurationSeconds = 15 })).StatusCode);
        (await SendWithCsrfAsync(client, HttpMethod.Put, settings, locked with { Description = "After planning" })).EnsureSuccessStatusCode();
        Assert.Equal(1, (await GetAsync<FullMovieSettings>(client, settings)).GuideRevision);
    }

    [Fact]
    public async Task RefusesBlankTitleAndKeepsQuickValidationSeparate()
    {
        using var client = factory.CreateClient();
        var workspaceId = (await RegisterAsync(client, "Quick owner")).PersonalWorkspace.Id;
        foreach (var title in new[] { "   ", new string('x', 161) })
            Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Post, Projects + "/full-draft",
                new { workspaceId, title })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Post, Projects,
            new { workspaceId, title = "Quick", mode = "Quick", durationSeconds = 10 })).StatusCode);
        var quick = await PostAsync<MovieStudioProjectResponse>(client, Projects,
            new { workspaceId, title = "Quick", mode = "Quick", durationSeconds = 10, description = "Intro" });
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Projects}/{quick.Project.Id}/settings")).StatusCode);
    }
}
