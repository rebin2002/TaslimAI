using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieCleanupQuarantineApiFactory : MovieOperationalApiFactory
{
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting(MovieVideoMakeoverSourceFeatureGate.EnabledConfigKey, "true");
    }
}

/// <summary>
/// Exercises the cleanup quarantine boundary through the opted-in source catalog,
/// Movie v2 AddTake, and the ordinary project-read reconciliation path. The worker
/// is disabled and the fake provider remains unused: this flow must create neither a
/// render nor a usage reservation.
/// </summary>
public sealed class MovieCleanupQuarantineApiTests : IClassFixture<MovieCleanupQuarantineApiFactory>
{
    private readonly MovieCleanupQuarantineApiFactory factory;

    public MovieCleanupQuarantineApiTests(MovieCleanupQuarantineApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Cleanup_pending_clip_is_hidden_rejected_by_add_take_and_not_restored_by_a_legacy_plan()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie cleanup quarantine AddTake regression");
        var movieProjectId = fixture.Project.Project.Id;
        var cleanupClipId = await SeedClipAsync(
            movieProjectId, fixture.Scene.Id, fixture.Shot.Id,
            MovieStudioService.SpeculativeCleanupPendingStatus);
        var queuedClipId = await SeedClipAsync(
            movieProjectId, fixture.Scene.Id, fixture.Shot.Id,
            MovieClipStatuses.Queued);

        int jobsBefore;
        int usageBefore;
        int takesBefore;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            jobsBefore = await db.GenerationJobs.CountAsync();
            usageBefore = await db.UsageTransactions.CountAsync();
            takesBefore = await db.MovieTakes.CountAsync(item => item.MovieShotId == fixture.Shot.Id);
        }

        var catalogPath = $"/api/movie-studio/projects/{movieProjectId}/video-makeover-sources";
        using (var catalogResponse = await client.GetAsync(catalogPath))
        {
            Assert.Equal(HttpStatusCode.OK, catalogResponse.StatusCode);
            var catalog = await catalogResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, catalog.GetProperty("totalClipCount").GetInt32());
            var source = Assert.Single(catalog.GetProperty("sources").EnumerateArray());
            Assert.Equal(queuedClipId, source.GetProperty("clipId").GetGuid());
            Assert.False(source.GetProperty("attachPermitted").GetBoolean());
            Assert.Contains(MovieVideoMakeoverSourceCodes.ClipNotReady,
                source.GetProperty("blockers").EnumerateArray().Select(item => item.GetString()));
        }

        using (var cleanupLookup = await client.GetAsync($"{catalogPath}/{cleanupClipId}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, cleanupLookup.StatusCode);
            Assert.DoesNotContain(cleanupClipId.ToString("D"),
                await cleanupLookup.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        var takePath = $"/api/movie-studio/shots/{fixture.Shot.Id}/takes";
        foreach (var clipId in new[] { cleanupClipId, queuedClipId })
        {
            using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
                client, HttpMethod.Post, takePath, new { movieClipId = clipId });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
            Assert.Equal("MOVIE_V2_REQUEST_INVALID",
                body.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        using (var verifyRejectedScope = factory.Services.CreateScope())
        {
            var db = verifyRejectedScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Equal(takesBefore, await db.MovieTakes.CountAsync(item => item.MovieShotId == fixture.Shot.Id));
            Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
            Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        }

        // Model the persisted Planned take an older AddTake implementation could
        // have created before this guard existed. Reconciliation must preserve the
        // user's plan without treating it as ownership of the quarantined output.
        var plannedTakeId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        using (var seedLegacyTake = factory.Services.CreateScope())
        {
            var db = seedLegacyTake.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.MovieTakes.Add(new MovieTake
            {
                Id = plannedTakeId,
                MovieShotId = fixture.Shot.Id,
                VersionNumber = (await db.MovieTakes.Where(item => item.MovieShotId == fixture.Shot.Id)
                    .MaxAsync(item => (int?)item.VersionNumber) ?? 0) + 1,
                Label = "Legacy plan against quarantined clip",
                Status = MovieTakeStatuses.Planned,
                QualityLevel = MovieQualityLevels.Standard,
                MovieClipId = cleanupClipId,
                StatusChangedByUserId = fixture.Owner.User.Id,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        using (var projectRead = await client.GetAsync($"/api/movie-studio/projects/{movieProjectId}"))
            Assert.Equal(HttpStatusCode.OK, projectRead.StatusCode);

        using (var verifyRecoveryScope = factory.Services.CreateScope())
        {
            var db = verifyRecoveryScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.False(await db.MovieClips.AnyAsync(item => item.Id == cleanupClipId));
            var survivingPlan = await db.MovieTakes.AsNoTracking().SingleAsync(item => item.Id == plannedTakeId);
            Assert.Equal(MovieTakeStatuses.Planned, survivingPlan.Status);
            Assert.Null(survivingPlan.MovieClipId);
            Assert.True(await db.MovieClips.AnyAsync(item => item.Id == queuedClipId));
            Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync());
            Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync());
        }

        using (var finalLookup = await client.GetAsync($"{catalogPath}/{cleanupClipId}"))
            Assert.Equal(HttpStatusCode.NotFound, finalLookup.StatusCode);
        Assert.Equal(0, factory.Calls.Calls(FakeProviderKind.Movie));
    }

    private async Task<Guid> SeedClipAsync(
        Guid movieProjectId, Guid movieSceneId, Guid movieShotId, string status)
    {
        var id = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var now = DateTime.UtcNow;
        db.MovieClips.Add(new MovieClip
        {
            Id = id,
            MovieProjectId = movieProjectId,
            MovieSceneId = movieSceneId,
            MovieShotId = movieShotId,
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return id;
    }
}
