using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieCompletedClipRecoveryTests
{
    [Theory]
    [InlineData(GenerationJobErrorCodes.MovieOutputInvalid)]
    [InlineData(GenerationJobErrorCodes.MovieGenerationFailed)]
    public async Task Recovering_the_original_job_creates_one_private_playable_take_without_another_submission(string errorCode)
    {
        using var factory = new MovieOperationalNoWorkerFactory();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieVideoProviderRegistry>();
            services.AddSingleton<IMovieVideoProviderRegistry>(s => new MovieVideoProviderRegistry([s.GetRequiredService<IMovieVideoProvider>()]));
        }));
        using var setup = host.Services.CreateScope();
        var db = setup.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.EnsureCreatedAsync();
        using var client = host.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(client);
        var project = await db.MovieProjects.SingleAsync(p => p.Id == movie.Project.Project.Id);
        var provider = Assert.IsType<FakeMovieVideoProvider>(setup.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        var clip = new MovieClip { Id = Guid.NewGuid(), MovieProjectId = project.Id, MovieShotId = movie.Shot.Id,
            MovieSceneId = movie.Scene.Id, Status = MovieClipStatuses.Failed, DurationSeconds = 4 };
        var input = new MovieGenerationInput(MovieStudioOperations.SceneClip, project.Id, clip.Id, movie.Scene.Id, movie.Shot.Id,
            "Opening shot", 4, "16:9", "natural", "en", null, null, null, null,
            SelectedProviderKey: provider.Key, SelectedProviderModelKey: provider.SceneClipPricingModelKey);
        var job = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = project.WorkspaceId, ProjectId = project.ProjectId,
            CreatedByUserId = movie.Owner.User.Id, JobType = GenerationJobTypes.MovieClipGenerate, Status = GenerationJobStatus.Failed,
            ErrorCode = errorCode, InputJson = JsonSerializer.Serialize(input) };
        clip.GenerationJobId = job.Id;
        var version = new MovieProductionVersion { Id = Guid.NewGuid(), MovieShotId = movie.Shot.Id, Stage = MovieProductionStages.ProductionRender,
            CreatedByUserId = movie.Owner.User.Id, GenerationJobId = job.Id, VersionNumber = 1, Status = MovieProductionVersionStatuses.PendingApproval };
        db.AddRange(job, clip, version, new MovieVideoProviderExecution { Id = Guid.NewGuid(), GenerationJobId = job.Id,
            MovieClipId = clip.Id, ProviderKey = provider.Key, ProviderJobId = "existing-paid-task" });
        await db.SaveChangesAsync();
        var route = $"/api/movie-studio/production/versions/{version.Id}/recover-output";
        using var stranger = host.CreateClient();
        await MovieOperationalFixtures.RegisterAsync(stranger, "Unrelated movie owner");
        using var denied = await MovieOperationalFixtures.SendWithCsrfAsync(stranger, HttpMethod.Post, route, new { });
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var usageCount = await db.UsageTransactions.CountAsync();
        var first = await MovieOperationalFixtures.PostAsync<JsonElement>(client, route, new { });
        var second = await MovieOperationalFixtures.PostAsync<JsonElement>(client, route, new { });
        Assert.Equal(first.GetProperty("takeId").GetGuid(), second.GetProperty("takeId").GetGuid());
        var take = await db.MovieTakes.SingleAsync(t => t.GenerationJobId == job.Id && t.MovieShotId == movie.Shot.Id);
        Assert.Equal(MovieTakeStatuses.Ready, take.Status);
        Assert.NotNull(take.AssetId);
        var reopened = await client.GetFromJsonAsync<MovieStudioProjectDto>($"/api/movie-studio/projects/{project.Id}");
        var shot = Assert.Single(reopened!.Scenes.SelectMany(scene => scene.Shots), candidate => candidate.Id == movie.Shot.Id);
        var visible = Assert.Single(shot.Takes, candidate => candidate.Id == take.Id);
        Assert.Equal(take.AssetId, visible.AssetId);
        Assert.Null(take.SelectedAt);
        Assert.Empty(provider.CapturedRequests);
        Assert.Equal(usageCount, await db.UsageTransactions.CountAsync());
    }
}
