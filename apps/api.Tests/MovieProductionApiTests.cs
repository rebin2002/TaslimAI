using Taslim.Api.Generation;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Images;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

// Use a deterministic provider-enabled Movie host without a background worker
// so render admission can be exercised without external or asynchronous work.
public sealed class MovieProductionRenderNoWorkerFactory : MovieOperationalApiFactory
{
    protected override bool WorkerEnabled => false;
}

public sealed class MovieProductionApiTests : IClassFixture<GenerationJobsNoWorkerFactory>
{
    private readonly GenerationJobsNoWorkerFactory factory;

    public MovieProductionApiTests(GenerationJobsNoWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Saving_a_completed_pass_twice_returns_one_playable_take_in_the_reopened_project()
    {
        using var client = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var project = await db.MovieProjects.SingleAsync(row => row.Id == movie.Project.Project.Id);
        var job = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = project.WorkspaceId, ProjectId = project.ProjectId,
            CreatedByUserId = movie.Owner.User.Id, JobType = GenerationJobTypes.MovieClipGenerate, Status = GenerationJobStatus.Succeeded };
        var asset = new Asset { Id = Guid.NewGuid(), WorkspaceId = project.WorkspaceId, ProjectId = project.ProjectId,
            CreatedByUserId = movie.Owner.User.Id, SourceGenerationJobId = job.Id, Name = "Completed pass", AssetType = AssetTypes.Video };
        var version = new MovieProductionVersion { Id = Guid.NewGuid(), MovieShotId = movie.Shot.Id,
            Stage = MovieProductionStages.ProductionRender, CreatedByUserId = movie.Owner.User.Id, GenerationJobId = job.Id,
            AssetId = asset.Id, VersionNumber = 1, Status = MovieProductionVersionStatuses.PendingApproval };
        db.AddRange(job, asset, version);
        await db.SaveChangesAsync();

        var route = $"/api/movie-studio/production/versions/{version.Id}/take";
        var first = await MovieOperationalFixtures.PostAsync<MovieV2TakeDto>(client, route, new { label = "Master take" });
        var second = await MovieOperationalFixtures.PostAsync<MovieV2TakeDto>(client, route, new { label = "Master take" });
        Assert.Equal(first.Id, second.Id);
        var reopened = await client.GetFromJsonAsync<MovieStudioProjectDto>($"/api/movie-studio/projects/{project.Id}");
        var shot = Assert.Single(reopened!.Scenes.SelectMany(scene => scene.Shots), row => row.Id == movie.Shot.Id);
        var saved = Assert.Single(shot.Takes, row => row.GenerationJobId == job.Id);
        Assert.Equal(first.Id, saved.Id);
        Assert.Equal(asset.Id, saved.AssetId);
        Assert.Equal(MovieTakeStatuses.Succeeded, saved.Status);
    }

    [Fact]
    public async Task Storyboard_first_flow_persists_provenance_and_does_not_create_a_video_job()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "Storyboard first",
            description = "Approve composition before motion.",
            durationSeconds = 24,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Dawn", summary = "A quiet opening beat." });
        var shot = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "Wide shot of the empty street.", cameraAndFraming = "24mm wide" });

        using (var storyboardResponse = await client.GetAsync($"/api/movie-studio/projects/{project.Project.Id}/storyboard"))
        {
            storyboardResponse.EnsureSuccessStatusCode();
            using var storyboardJson = JsonDocument.Parse(await storyboardResponse.Content.ReadAsStringAsync());
            Assert.True(storyboardJson.RootElement.TryGetProperty("scenes", out var scenes));
            Assert.Contains(scenes.EnumerateArray(), item => item.GetProperty("title").GetString() == "Dawn");
            Assert.False(storyboardJson.RootElement.TryGetProperty("characters", out _));
            Assert.False(storyboardJson.RootElement.TryGetProperty("locations", out _));
        }

        var candidate = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new
        {
            stage = MovieProductionStages.StoryboardCandidate,
            label = "Composition A",
            compositionJson = "{\"blocking\":\"subject left\",\"lens\":\"24mm\"}",
            regenerationMetadataJson = "{\"reason\":\"initial composition\",\"preserve\":[\"subject placement\"]}",
            stageProvenanceJson = "{\"source\":\"shot-plan\",\"createdBy\":\"planner\"}",
            firstFrameNotes = "Begin before the subject enters.",
            lastFrameNotes = "Hold on the empty street.",
        });
        Assert.Equal(MovieProductionStages.StoryboardCandidate, candidate.Stage);
        Assert.Equal(MovieProductionVersionStatuses.PendingApproval, candidate.Status);
        Assert.Null(candidate.GenerationJobId);

        var approvedStoryboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{candidate.Id}/review", new { approve = true, reason = "Composition approved." });
        Assert.Equal(MovieProductionStages.ApprovedStoryboard, approvedStoryboard.Stage);
        Assert.Equal(MovieProductionVersionStatuses.Approved, approvedStoryboard.Status);

        var keyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new
        {
            stage = MovieProductionStages.ProductionKeyframe,
            sourceVersionId = candidate.Id,
            compositionJson = "{\"frame\":\"approved-keyframe\"}",
        });
        Assert.Equal(MovieProductionStages.ProductionKeyframe, keyframe.Stage);
        Assert.Equal(candidate.Id, keyframe.SourceVersionId);

        var rejected = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = false, reason = "Lighting needs another pass." });
        Assert.Equal(MovieProductionVersionStatuses.Rejected, rejected.Status);
        Assert.Equal("Lighting needs another pass.", rejected.RejectionReason);

        var production = await client.GetFromJsonAsync<MovieShotProductionDto>($"/api/movie-studio/shots/{shot.Id}/production");
        Assert.NotNull(production);
        Assert.Equal(MovieProductionStages.ApprovedStoryboard, production!.CurrentStage);
        Assert.Equal(2, production.Versions.Count);
        Assert.Contains(production.Transitions, item => item.EventType == "approved" && item.ToStage == MovieProductionStages.ApprovedStoryboard);
        Assert.Contains(production.Transitions, item => item.EventType == "rejected" && item.Reason == "Lighting needs another pass.");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(0, await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(2, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
    }

    [Fact]
    public async Task Keyframe_command_uses_fake_safe_image_job_locks_approval_selects_and_preserves_regeneration_history()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id, mode = MovieProjectModes.Quick, title = "Keyframe workflow",
            description = "Storyboard to keyframe without external providers.", durationSeconds = 24,
            aspectRatio = "16:9", style = "cinematic", language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Dawn", summary = "A controlled opening." });
        var shot = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A wide street at first light." });
        var storyboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"blocking\":\"left\"}" });
        var approvedStoryboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true });
        Assert.True(approvedStoryboard.IsLocked);

        var first = await SendWithCsrf<MovieKeyframeGenerationResponse>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/keyframe", new
        {
            sourceStoryboardVersionId = approvedStoryboard.Id, label = "Keyframe one",
        });
        Assert.Equal(MovieProductionStages.ProductionKeyframe, first.Version.Stage);
        Assert.Equal(approvedStoryboard.Id, first.Version.SourceVersionId);
        Assert.Equal(GenerationJobTypes.ImageGenerate, first.Job.JobType);
        Assert.Equal(GenerationJobStatus.Queued.ToString(), first.Job.Status);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var imageJob = await db.GenerationJobs.SingleAsync(item => item.Id == first.Job.Id);
            var input = JsonSerializer.Deserialize<ImageGenerationInput>(imageJob.InputJson)!;
            var prompt = scope.ServiceProvider.GetRequiredService<IImagePromptBuilder>().Build(input);
            var pricing = scope.ServiceProvider.GetRequiredService<IOptions<ImageGenerationOptions>>().Value.Pricing;
            var expectedCost = ImageGenerationCostEstimator.Estimate(prompt, pricing);
            var reservation = await db.UsageTransactions.SingleAsync(item => item.GenerationJobId == imageJob.Id);
            Assert.True(expectedCost > 0m);
            Assert.Equal(expectedCost, imageJob.EstimatedProviderCostUsd);
            Assert.Equal(expectedCost, reservation.EstimatedProviderCostUsd);
            Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
            Assert.NotNull(reservation.ReservedAt);
            Assert.Contains("ProductionVersionId", imageJob.InputJson);
            Assert.DoesNotContain("provider", imageJob.InputJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("model", imageJob.InputJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("prompt", imageJob.InputJson, StringComparison.OrdinalIgnoreCase);
        }

        var approvedKeyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{first.Version.Id}/review", new { approve = true, reason = "Lock this keyframe." });
        Assert.Equal(MovieProductionStages.ApprovedKeyframe, approvedKeyframe.Stage);
        Assert.True(approvedKeyframe.IsLocked);
        var selected = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{first.Version.Id}/select-keyframe", null);
        Assert.True(selected.IsSelected);

        var regenerated = await SendWithCsrf<MovieKeyframeGenerationResponse>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/keyframe", new
        {
            sourceStoryboardVersionId = approvedStoryboard.Id, label = "Keyframe two", compositionJson = "{\"blocking\":\"right\"}",
            regenerationMetadataJson = "{\"reason\":\"continuity pass\"}",
        });
        Assert.NotEqual(first.Version.Id, regenerated.Version.Id);
        Assert.Equal(first.Version.Id, selected.Id);

        var production = await client.GetFromJsonAsync<MovieShotProductionDto>($"/api/movie-studio/shots/{shot.Id}/production");
        Assert.NotNull(production);
        Assert.Equal(first.Version.Id, production!.SelectedKeyframeVersionId);
        Assert.Equal(first.Version.Id, production.Versions.Single(item => item.IsSelected).Id);
        Assert.Contains(production.Versions, item => item.Id == regenerated.Version.Id && item.Status == MovieProductionVersionStatuses.PendingApproval);
        Assert.Contains(production.Transitions, item => item.EventType == "selected" && item.MovieProductionVersionId == first.Version.Id);
        using var historyScope = factory.Services.CreateScope();
        var historyDb = historyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(3, await historyDb.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(2, await historyDb.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
    }

    [Fact]
    public async Task Production_review_requires_approve_permission_and_keeps_candidate_history()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(owner, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = ownerAuth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Full,
            title = "Approval boundary",
            description = "A storyboard approval security test.",
            durationSeconds = 20,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Opening", summary = "A controlled opening." });
        var shot = await SendWithCsrf<MovieShotDto>(owner, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A locked-off opening frame." });
        var candidate = await SendWithCsrf<MovieProductionVersionDto>(owner, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{}" });

        using var reviewer = factory.CreateClient();
        var reviewerAuth = await Register(reviewer);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = ownerAuth.PersonalWorkspace.Id, UserId = reviewerAuth.User.Id, Role = WorkspaceRole.Member, JoinedAt = DateTime.UtcNow });
            db.MovieTeamMembers.Add(new MovieTeamMember { Id = Guid.NewGuid(), MovieProjectId = project.Project.Id, UserId = reviewerAuth.User.Id, Role = MovieTeamRoles.Writer, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        using var forbidden = await SendWithCsrf(reviewer, HttpMethod.Post, $"/api/movie-studio/production/versions/{candidate.Id}/review", new { approve = true, reason = "Should be forbidden." });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var production = await owner.GetAsync($"/api/movie-studio/shots/{shot.Id}/production");
        var productionBody = await production.Content.ReadFromJsonAsync<MovieShotProductionDto>();
        Assert.NotNull(productionBody);
        Assert.Single(productionBody!.Versions);
        Assert.Equal(MovieProductionVersionStatuses.PendingApproval, productionBody.Versions[0].Status);
    }

    [Fact]
    public async Task Production_rejects_another_members_private_unassigned_asset()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(owner, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = ownerAuth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Full,
            title = "Private production asset",
            description = "Production must not cross private asset boundaries.",
            durationSeconds = 20,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Opening", summary = "A protected opening." });
        var shot = await SendWithCsrf<MovieShotDto>(owner, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A private-reference shot." });

        using var privateOwner = factory.CreateClient();
        var privateOwnerAuth = await Register(privateOwner);
        await AddWorkspaceMember(ownerAuth.PersonalWorkspace.Id, privateOwnerAuth.User.Id);
        var privateFileId = Guid.NewGuid();
        var privateAssetId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var now = DateTime.UtcNow;
            db.StoredFiles.Add(new StoredFile
            {
                Id = privateFileId,
                WorkspaceId = ownerAuth.PersonalWorkspace.Id,
                UserId = privateOwnerAuth.User.Id,
                OriginalFileName = "private-reference.png",
                StoredFileName = "private-reference.png",
                ContentType = "image/png",
                Extension = ".png",
                SizeBytes = 128,
                StorageProvider = FileStorageProviders.Local,
                StorageKey = $"test/{privateFileId:N}",
                Status = StoredFileStatus.Ready,
                CreatedAt = now,
                ProcessedAt = now,
                TextExtractionStatus = FileExtractionStatus.NotApplicable,
            });
            db.Assets.Add(new Asset
            {
                Id = privateAssetId,
                WorkspaceId = ownerAuth.PersonalWorkspace.Id,
                CreatedByUserId = privateOwnerAuth.User.Id,
                StoredFileId = privateFileId,
                Name = "Private reference",
                AssetType = AssetTypes.Image,
                MimeType = "image/png",
                Status = AssetStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var response = await SendWithCsrf(owner, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new
        {
            stage = MovieProductionStages.StoryboardCandidate,
            label = "Should reject private reference",
            compositionJson = "{}",
            assetId = privateAssetId,
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PRODUCTION_ASSET_SCOPE_INVALID", error.GetProperty("error").GetProperty("code").GetString());
        using var verification = factory.Services.CreateScope();
        Assert.False(await verification.ServiceProvider.GetRequiredService<TaslimDbContext>().MovieProductionVersions.AnyAsync(item => item.MovieShotId == shot.Id));
    }

    [Fact]
    public async Task Production_mutations_require_movie_team_edit_and_approval_permissions()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(owner, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = ownerAuth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Full,
            title = "Production authorization",
            description = "Team permission gate.",
            durationSeconds = 24,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Gate", summary = "A permission boundary." });
        var shot = await SendWithCsrf<MovieShotDto>(owner, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A protected shot." });

        using var writer = factory.CreateClient();
        var writerAuth = await Register(writer);
        await AddWorkspaceMember(ownerAuth.PersonalWorkspace.Id, writerAuth.User.Id);
        await SendWithCsrf<MovieTeamMemberDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/collaboration/team", new
        {
            userId = writerAuth.User.Id,
            role = MovieTeamRoles.Writer,
            permissions = Array.Empty<string>(),
            permissionOverrides = new[] { new { permission = MoviePermissions.Edit, granted = false } },
        });

        var forbiddenCreate = await SendWithCsrf(writer, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{}" });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCreate.StatusCode);

        var candidate = await SendWithCsrf<MovieProductionVersionDto>(owner, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{}" });
        var forbiddenReview = await SendWithCsrf(writer, HttpMethod.Post, $"/api/movie-studio/production/versions/{candidate.Id}/review", new { approve = true });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenReview.StatusCode);
    }
    [Fact]
    public async Task Production_render_is_explicit_and_does_not_collapse_into_a_movie_take()
    {
        using var renderFactory = new MovieProductionRenderNoWorkerFactory();
        using var client = renderFactory.CreateClient();
        var auth = await Register(client);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "Explicit production",
            description = "A render should require a deliberate action.",
            durationSeconds = 24,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post,
            $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Dawn", summary = "A quiet opening beat." });
        var shot = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post,
            $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A locked-off street wide shot." });
        var storyboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true });

        var referenceFileId = Guid.NewGuid();
        var keyframeAssetId = Guid.NewGuid();
        using (var seedScope = renderFactory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var now = DateTime.UtcNow;
            seedDb.StoredFiles.Add(new StoredFile
            {
                Id = referenceFileId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                UserId = auth.User.Id,
                OriginalFileName = "keyframe-reference.png",
                StoredFileName = "keyframe-reference.png",
                ContentType = "image/png",
                Extension = ".png",
                SizeBytes = 128,
                StorageProvider = FileStorageProviders.Local,
                StorageKey = $"test/{referenceFileId:N}",
                Status = StoredFileStatus.Ready,
                CreatedAt = now,
                ProcessedAt = now,
                TextExtractionStatus = FileExtractionStatus.NotApplicable,
            });
            seedDb.Assets.Add(new Asset
            {
                Id = keyframeAssetId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                StoredFileId = referenceFileId,
                Name = "Keyframe reference",
                AssetType = AssetTypes.Image,
                MimeType = "image/png",
                Status = AssetStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await seedDb.SaveChangesAsync();
        }

        var keyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"keyframe\"}", assetId = keyframeAssetId });
        var approvedKeyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true });
        var motion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/motion-preview", new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true });

        var fakeProvider = (FakeMovieVideoProvider)renderFactory.Services.GetRequiredService<IMovieVideoProvider>();
        using (var pricingScope = renderFactory.Services.CreateScope())
        {
            var pricingDb = pricingScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await MovieOperationalFixtures.AddMoviePricingRouteAsync(
                pricingDb, fakeProvider.Key, Assert.IsType<string>(fakeProvider.SceneClipPricingModelKey));
        }
        var unavailableQuote = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{shot.Id}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=2160p&qualityTier=Studio&confirmationAccepted=true");
        var unavailablePriceIntent = Assert.IsType<MovieProductionPriceIntentDto>(unavailableQuote?.PriceIntent);
        renderFactory.Scenarios[Taslim.Api.Tests.ProviderTesting.FakeProviderKind.Movie] = FakeProviderScenario.AllProvidersUnavailable;
        int jobsBeforeUnsupported;
        int clipsBeforeUnsupported;
        int usageBeforeUnsupported;
        int ledgerBeforeUnsupported;
        int versionsBeforeUnsupported;
        int transitionsBeforeUnsupported;
        using (var beforeScope = renderFactory.Services.CreateScope())
        {
            var beforeDb = beforeScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            jobsBeforeUnsupported = await beforeDb.GenerationJobs.AsNoTracking().CountAsync();
            clipsBeforeUnsupported = await beforeDb.MovieClips.AsNoTracking().CountAsync();
            usageBeforeUnsupported = await beforeDb.UsageTransactions.AsNoTracking().CountAsync();
            ledgerBeforeUnsupported = await beforeDb.CreditLedgerEntries.AsNoTracking().CountAsync();
            versionsBeforeUnsupported = await beforeDb.MovieProductionVersions.AsNoTracking().CountAsync(item => item.MovieShotId == shot.Id);
            transitionsBeforeUnsupported = await beforeDb.MovieProductionStageTransitions.AsNoTracking().CountAsync(item => item.MovieShotId == shot.Id);
        }
        using (var unsupportedResponse = await SendWithCsrf(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/render",
            new
            {
                sourceVersionId = approvedMotion.Id,
                targetResolution = "2160p",
                qualityTier = "Studio",
                confirmationAccepted = true,
                expectedMaximumAmountUsd = unavailablePriceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = unavailablePriceIntent.QuoteFingerprint,
            }, idempotencyKey: "production-provider-disabled"))
        {
            var body = await unsupportedResponse.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, unsupportedResponse.StatusCode);
            Assert.Contains("MOVIE_PROVIDER_UNAVAILABLE", body, StringComparison.Ordinal);
        }
        Assert.Equal(0, fakeProvider.SubmitCalls);
        using (var afterScope = renderFactory.Services.CreateScope())
        {
            var afterDb = afterScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Equal(jobsBeforeUnsupported, await afterDb.GenerationJobs.AsNoTracking().CountAsync());
            Assert.Equal(clipsBeforeUnsupported, await afterDb.MovieClips.AsNoTracking().CountAsync());
            Assert.Equal(usageBeforeUnsupported, await afterDb.UsageTransactions.AsNoTracking().CountAsync());
            Assert.Equal(ledgerBeforeUnsupported, await afterDb.CreditLedgerEntries.AsNoTracking().CountAsync());
            Assert.Equal(versionsBeforeUnsupported, await afterDb.MovieProductionVersions.AsNoTracking().CountAsync(item => item.MovieShotId == shot.Id));
            Assert.Equal(transitionsBeforeUnsupported, await afterDb.MovieProductionStageTransitions.AsNoTracking().CountAsync(item => item.MovieShotId == shot.Id));
        }
        renderFactory.Scenarios[Taslim.Api.Tests.ProviderTesting.FakeProviderKind.Movie] = FakeProviderScenario.ImmediateSuccess;
        var renderPreflight = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{shot.Id}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=1080p&qualityTier=Standard");
        var renderPriceIntent = Assert.IsType<MovieProductionPriceIntentDto>(renderPreflight?.PriceIntent);
        Assert.False(string.IsNullOrWhiteSpace(renderPriceIntent.QuoteFingerprint));

        var render = await SendWithCsrf<MovieProductionRenderResponse>(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/render", new
            {
                sourceVersionId = approvedMotion.Id,
                label = "Explicit render",
                confirmationAccepted = true,
                expectedMaximumAmountUsd = renderPriceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = renderPriceIntent.QuoteFingerprint,
            }, idempotencyKey: "production-render-first-admission");
        Assert.Equal(render.Job.Id, render.Version.GenerationJobId);
        Assert.NotEqual(Guid.Empty, render.ClipId);
        var production = await client.GetFromJsonAsync<MovieShotProductionDto>($"/api/movie-studio/shots/{shot.Id}/production");
        Assert.NotNull(production);
        Assert.Contains(production!.Versions, item => item.Stage == MovieProductionStages.ProductionRender && item.GenerationJobId == render.Job.Id);
        Assert.Empty(production.Takes);
        using var scope = renderFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var queuedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == render.Job.Id);
        var queuedInput = JsonSerializer.Deserialize<MovieGenerationInput>(queuedJob.InputJson)!;
        Assert.Equal("fake-movie", queuedInput.SelectedProviderKey);
        Assert.Equal("fake-model", queuedInput.SelectedProviderModelKey);
        Assert.Equal(0, await db.MovieTakes.CountAsync(item => item.MovieShotId == shot.Id));

        // A generic retry cannot recreate the production version and stage transition
        // that authorize a production render to publish. Its source retains the clip.
        await db.GenerationJobs.Where(item => item.Id == render.Job.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, GenerationJobStatus.Failed));
        await db.MovieClips.Where(item => item.Id == render.ClipId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, MovieClipStatuses.Failed));
        var jobsBefore = await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
        var usageBefore = await db.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
        var versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id);
        var transitionsBefore = await db.MovieProductionStageTransitions.CountAsync(item => item.MovieShotId == shot.Id);
        var jobs = scope.ServiceProvider.GetRequiredService<IGenerationJobService>();
        var error = await Assert.ThrowsAsync<GenerationJobValidationException>(() =>
            jobs.RetryAsync(auth.User.Id, render.Job.Id, idempotencyKey: $"render-retry-{Guid.NewGuid():N}"));
        Assert.Equal("MOVIE_JOB_TARGET_INVALID", error.Code);
        Assert.Equal(render.Job.Id, (await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == render.ClipId)).GenerationJobId);
        Assert.Equal(jobsBefore, await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(usageBefore, await db.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(transitionsBefore, await db.MovieProductionStageTransitions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(0, await db.MovieTakes.CountAsync(item => item.MovieShotId == shot.Id));
    }

    [Fact]
    public async Task Production_render_without_keyframe_asset_fails_closed_and_does_not_create_a_movie_take()
    {
        using var renderFactory = new MovieProductionRenderNoWorkerFactory();
        using var client = renderFactory.CreateClient();
        var auth = await Register(client);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "Explicit production",
            description = "A render should require a deliberate action.",
            durationSeconds = 24,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Dawn", summary = "A quiet opening beat." });
        var shot = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A locked-off street wide shot." });
        var candidate = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{candidate.Id}/review", new { approve = true });
        var keyframeAssetId = await SeedKeyframeAssetAsync(renderFactory, auth.PersonalWorkspace.Id, auth.User.Id);
        var keyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"keyframe\"}", assetId = keyframeAssetId });
        var approvedKeyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true });
        var motion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/motion-preview", new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true });

        using var scope = renderFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var provider = scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>();
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(
            db, provider.Key, Assert.IsType<string>(provider.SceneClipPricingModelKey));
        var quote = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{shot.Id}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=1080p&qualityTier=Standard");
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(quote?.PriceIntent);

        const string replayKey = "approved-production-creative-intent";
        var renderPath = $"/api/movie-studio/shots/{shot.Id}/production/render";
        var renderPayload = new
        {
            sourceVersionId = approvedMotion.Id,
            label = "Explicit render",
            targetResolution = "1080p",
            qualityTier = DirectorQualityLevels.Standard,
            confirmationAccepted = true,
            expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
            expectedQuoteFingerprint = priceIntent.QuoteFingerprint,
        };
        using var firstResponse = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.True(firstResponse.IsSuccessStatusCode, await firstResponse.Content.ReadAsStringAsync());
        var render = await firstResponse.Content.ReadFromJsonAsync<MovieProductionRenderResponse>();
        Assert.NotNull(render);
        Assert.Equal(render!.Job.Id, render.Version.GenerationJobId);
        Assert.NotEqual(Guid.Empty, render.ClipId);
        var approvedKeyframeRow = await db.MovieProductionVersions.SingleAsync(item => item.Id == approvedKeyframe.Id);
        approvedKeyframeRow.AssetId = null;
        await db.SaveChangesAsync();
        using var renderResponse = await SendWithCsrf(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/render",
            new { sourceVersionId = approvedMotion.Id, label = "Explicit render",
                targetResolution = "1080p", qualityTier = DirectorQualityLevels.Standard,
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint },
            idempotencyKey: "production-render-missing-keyframe-asset");
        Assert.Equal(HttpStatusCode.BadRequest, renderResponse.StatusCode);
        using var renderError = JsonDocument.Parse(await renderResponse.Content.ReadAsStringAsync());
        Assert.Equal("PRODUCTION_PREFLIGHT_REQUIRED", renderError.RootElement.GetProperty("error").GetProperty("code").GetString());

        var production = await client.GetFromJsonAsync<MovieShotProductionDto>($"/api/movie-studio/shots/{shot.Id}/production");
        Assert.NotNull(production);
        var retainedRender = Assert.Single(production!.Versions,
            item => item.Stage == MovieProductionStages.ProductionRender);
        Assert.Equal(render.Version.Id, retainedRender.Id);
        Assert.Empty(production.Takes);
        Assert.Equal(0, await db.MovieTakes.CountAsync(item => item.MovieShotId == shot.Id));

        // An approved production render must durably bind its queued job to
        // the provider selected at admission. If runtime routing changes
        // before the worker starts, that job must not be sent elsewhere.
        var queuedJob = await db.GenerationJobs.AsNoTracking()
            .SingleAsync(item => item.Id == render.Job.Id);
        var queuedInput = JsonSerializer.Deserialize<MovieGenerationInput>(queuedJob.InputJson);
        Assert.NotNull(queuedInput);
        Assert.Equal(scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>().Key,
            queuedInput.SelectedProviderKey);
        Assert.Equal(scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>().SceneClipPricingModelKey,
            queuedInput.SelectedProviderModelKey);
        Assert.Equal(priceIntent.QuoteFingerprint, queuedInput.SelectedProviderQuoteFingerprint);
        Assert.Equal(priceIntent.ExpectedMaximumAmountUsd, queuedInput.ConfirmedCustomerMaximumUsd);
        Assert.Equal(queuedJob.EstimatedProviderCostUsd!.Value * 1.30m, priceIntent.ExpectedMaximumAmountUsd);
        // The previously captured character bible must travel with the job,
        // not merely live on the clip record where the provider cannot see it.
        var queuedClip = await db.MovieClips.AsNoTracking()
            .SingleAsync(item => item.Id == render.ClipId);
        Assert.False(string.IsNullOrWhiteSpace(queuedInput.CharacterContinuityJson));
        Assert.Equal(queuedClip.ContinuitySnapshotJson, queuedInput.CharacterContinuityJson);

        // Regression for structured prompt-budget refactors: validating the
        // combined creative text must never drop the exact guide, scene and shot
        // payloads subsequently handed to the video execution worker.
        using var guidePayload = JsonDocument.Parse(Assert.IsType<string>(queuedInput.ContinuityGuideJson));
        Assert.True(guidePayload.RootElement.TryGetProperty("VisualLanguage", out _));
        using var scenePayload = JsonDocument.Parse(Assert.IsType<string>(queuedInput.SceneJson));
        Assert.Equal("Dawn", scenePayload.RootElement.GetProperty("Title").GetString());
        Assert.Equal("A quiet opening beat.", scenePayload.RootElement.GetProperty("Summary").GetString());
        using var shotPayload = JsonDocument.Parse(Assert.IsType<string>(queuedInput.ShotJson));
        Assert.Equal("A locked-off street wide shot.", shotPayload.RootElement.GetProperty("Description").GetString());

        var versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id);
        var clipsBefore = await db.MovieClips.CountAsync(item => item.MovieShotId == shot.Id);
        var ledgerBefore = await db.UsageTransactions.CountAsync();
        using var replayResponse = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.True(replayResponse.IsSuccessStatusCode, await replayResponse.Content.ReadAsStringAsync());
        var replay = await replayResponse.Content.ReadFromJsonAsync<MovieProductionRenderResponse>();
        Assert.NotNull(replay);
        Assert.Equal(render.Job.Id, replay!.Job.Id);
        Assert.Equal(render.ClipId, replay.ClipId);

        // The same replay key cannot silently adopt a differently priced
        // output profile or a different creative title. All these negative
        // cases run against the already queued canonical job; no provider is invoked.
        using var changedResolution = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath,
            new { sourceVersionId = approvedMotion.Id, label = "Explicit render",
                targetResolution = "720p", qualityTier = DirectorQualityLevels.Standard,
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint },
            idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedResolution.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedResolution.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var changedQuality = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath,
            new { sourceVersionId = approvedMotion.Id, label = "Explicit render",
                targetResolution = "1080p", qualityTier = DirectorQualityLevels.Cinematic,
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint },
            idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedQuality.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedQuality.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var changedCreativeTitle = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath,
            new { sourceVersionId = approvedMotion.Id, label = "Explicit render",
                title = "Different creative request", targetResolution = "1080p",
                qualityTier = DirectorQualityLevels.Standard, confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint },
            idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedCreativeTitle.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedCreativeTitle.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // A changed label, shot direction or duration cannot reuse an already
        // priced canonical job, even if the approved source and key stay equal.
        using var changedLabel = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath,
            new { sourceVersionId = approvedMotion.Id, label = "Different render",
                targetResolution = "1080p", qualityTier = DirectorQualityLevels.Standard,
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint },
            idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedLabel.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedLabel.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var shotRow = await db.MovieShots.SingleAsync(item => item.Id == shot.Id);
        var originalDescription = shotRow.Description;
        var originalDuration = shotRow.DurationSeconds;
        shotRow.Description = "Different shot direction after the canonical render was queued.";
        await db.SaveChangesAsync();
        using var changedDirection = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedDirection.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedDirection.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        shotRow.Description = originalDescription;
        shotRow.DurationSeconds = 25;
        await db.SaveChangesAsync();
        using var changedDuration = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedDuration.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedDuration.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Restore the test shot after checking duration-sensitive replay.
        shotRow.DurationSeconds = originalDuration;
        await db.SaveChangesAsync();

        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(1, await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == replayKey));
        Assert.Equal(ledgerBefore, await db.UsageTransactions.CountAsync());
    }
    [Fact]
    public async Task Approved_production_render_replay_rejects_provider_and_character_continuity_drift()
    {
        // Keep this independent of the other replay matrix so HTTP rate
        // limits cannot turn an expected idempotency 400 into a 429.
        using var fakeFactory = new MovieOperationalNoWorkerFactory();
        using (var init = fakeFactory.Services.CreateScope())
            init.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = fakeFactory.CreateClient();
        var auth = await Register(client);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "Explicit production",
            description = "A render should require a deliberate action.",
            durationSeconds = 24,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Dawn", summary = "A quiet opening beat." });
        var shot = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A locked-off street wide shot." });
        var candidate = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{candidate.Id}/review", new { approve = true });
        var keyframeAssetId = await SeedKeyframeAssetAsync(fakeFactory, auth.PersonalWorkspace.Id, auth.User.Id);
        var keyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"keyframe\"}", assetId = keyframeAssetId });
        var approvedKeyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true });
        var motion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/motion-preview", new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true });

        using var scope = fakeFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var provider = scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>();
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(
            db, provider.Key, Assert.IsType<string>(provider.SceneClipPricingModelKey));
        var quote = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{shot.Id}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=1080p&qualityTier=Standard");
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(quote?.PriceIntent);

        const string replayKey = "approved-production-provider-continuity";
        var renderPath = $"/api/movie-studio/shots/{shot.Id}/production/render";
        var renderPayload = new
        {
            sourceVersionId = approvedMotion.Id,
            label = "Explicit render",
            targetResolution = "1080p",
            qualityTier = DirectorQualityLevels.Standard,
            confirmationAccepted = true,
            expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
            expectedQuoteFingerprint = priceIntent.QuoteFingerprint,
        };
        using var firstResponse = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.True(firstResponse.IsSuccessStatusCode, await firstResponse.Content.ReadAsStringAsync());
        var render = await firstResponse.Content.ReadFromJsonAsync<MovieProductionRenderResponse>();
        Assert.NotNull(render);
        var queuedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == render!.Job.Id);
        var queuedInput = JsonSerializer.Deserialize<MovieGenerationInput>(queuedJob.InputJson);
        Assert.NotNull(queuedInput);
        Assert.Equal(priceIntent.QuoteFingerprint, queuedInput!.SelectedProviderQuoteFingerprint);
        var versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id);
        var clipsBefore = await db.MovieClips.CountAsync(item => item.MovieShotId == shot.Id);
        var ledgerBefore = await db.UsageTransactions.CountAsync();

        // A restored/reconfigured provider or model route cannot silently replay
        // a canonical production job priced for another execution identity.
        // Exercise both identity mismatches without outbound video requests.
        var providerBoundJob = await db.GenerationJobs.SingleAsync(item => item.Id == render.Job.Id);
        var originalInputJson = providerBoundJob.InputJson;
        providerBoundJob.InputJson = JsonSerializer.Serialize(queuedInput with
        {
            SelectedProviderModelKey = "other-video-model",
        });
        await db.SaveChangesAsync();
        using var changedModel = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedModel.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedModel.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(ledgerBefore, await db.UsageTransactions.CountAsync());

        providerBoundJob.InputJson = JsonSerializer.Serialize(queuedInput with
        {
            SelectedProviderKey = "other-video-adapter",
        });
        await db.SaveChangesAsync();
        using var changedProvider = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedProvider.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedProvider.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(ledgerBefore, await db.UsageTransactions.CountAsync());

        // Older jobs without adapter identity continue to replay their
        // original canonical clip/job; this is a compatibility-only exception.
        providerBoundJob.InputJson = JsonSerializer.Serialize(queuedInput with
        {
            SelectedProviderKey = null,
            SelectedProviderModelKey = null,
        });
        await db.SaveChangesAsync();
        using var legacyReplay = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.True(legacyReplay.IsSuccessStatusCode,
            await legacyReplay.Content.ReadAsStringAsync());
        var legacyResult = await legacyReplay.Content.ReadFromJsonAsync<MovieProductionRenderResponse>();
        Assert.NotNull(legacyResult);
        Assert.Equal(render.Job.Id, legacyResult!.Job.Id);
        Assert.Equal(render.ClipId, legacyResult.ClipId);
        providerBoundJob.InputJson = originalInputJson;
        await db.SaveChangesAsync();

        var continuity = scope.ServiceProvider.GetRequiredService<IMovieCharacterContinuityService>();
        var originalContinuity = await continuity.BuildSnapshotForTargetAsync(
            project.Project.Id, scene.Id, shot.Id, persist: false);
        Assert.Equal(queuedInput.CharacterContinuityJson, originalContinuity.SnapshotJson);

        // The name is present in the scene's original shot direction, so the
        // new character card becomes relevant to the immutable render prompt.
        db.MovieCharacters.Add(new MovieCharacter
        {
            Id = Guid.NewGuid(),
            MovieProjectId = project.Project.Id,
            Name = "Street",
            Description = "A new character's persistent wardrobe and features.",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var revisedContinuity = await continuity.BuildSnapshotForTargetAsync(
            project.Project.Id, scene.Id, shot.Id, persist: false);
        Assert.NotEqual(queuedInput.CharacterContinuityJson, revisedContinuity.SnapshotJson);

        using var changedCharacter = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, renderPath, renderPayload, idempotencyKey: replayKey);
        Assert.Equal(HttpStatusCode.BadRequest, changedCharacter.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REUSED",
            await changedCharacter.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(clipsBefore, await db.MovieClips.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(1, await db.GenerationJobs.CountAsync(item => item.IdempotencyKey == replayKey));
        Assert.Equal(ledgerBefore, await db.UsageTransactions.CountAsync());
    }

    [Fact]
    public async Task Approved_production_render_rejects_unsupported_clip_duration_without_creating_billable_work()
    {
        // Run the real HTTP queue path against a bounded in-memory provider.
        // This must be rejected before continuity snapshots, clips, jobs, or usage reservations.
        using var boundedFactory = new MovieClipDurationApiFactory();
        using (var setup = boundedFactory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = boundedFactory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Approved production duration admission", sceneDurationSeconds: 11);
        var shotId = fixture.Shot.Id;

        var storyboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true });
        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe,
                sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"approved\"}" });
        var approvedKeyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true });
        var motion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/motion-preview",
            new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true });

        using var scope = boundedFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var provider = scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>();
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(
            db, provider.Key, Assert.IsType<string>(provider.SceneClipPricingModelKey));
        var sceneRow = await db.MovieScenes.SingleAsync(item => item.Id == fixture.Scene.Id);
        var shotRow = await db.MovieShots.SingleAsync(item => item.Id == shotId);
        var originalShotDuration = shotRow.DurationSeconds;
        sceneRow.DurationSeconds = 10;
        shotRow.DurationSeconds = 10;
        await db.SaveChangesAsync();
        var quote = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=1080p&qualityTier=Standard&confirmationAccepted=true");
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(quote?.PriceIntent);
        sceneRow.DurationSeconds = 11;
        shotRow.DurationSeconds = originalShotDuration;
        await db.SaveChangesAsync();
        var versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId);
        var transactionsBefore = await db.UsageTransactions.CountAsync();
        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, label = "Unsupported production clip",
                targetResolution = "1080p", qualityTier = DirectorQualityLevels.Standard,
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint }, idempotencyKey: "production-duration-11");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("MOVIE_CLIP_DURATION_UNSUPPORTED",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.False(await db.MovieClips.AnyAsync(item => item.MovieProjectId == fixture.Project.Project.Id));
        Assert.False(await db.GenerationJobs.AnyAsync(item => item.IdempotencyKey == "production-duration-11"));
        Assert.Equal(transactionsBefore, await db.UsageTransactions.CountAsync());
    }

    [Fact]
    public async Task Approved_production_render_rejects_unexecutable_priced_profile_without_billable_work()
    {
        // Use the real approved-render HTTP flow with an adapter that explicitly
        // refuses the requested priced execution profile. No provider is invoked.
        using var denyingFactory = new MovieClipIntentDeniedApiFactory();
        using (var setup = denyingFactory.Services.CreateScope())
            setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = denyingFactory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Approved render priced profile admission", sceneDurationSeconds: 5);
        var shotId = fixture.Shot.Id;

        var storyboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true });
        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe,
                sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"approved\"}" });
        var approvedKeyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true });
        var motion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/shots/{shotId}/production/motion-preview",
            new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(
            client, $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true });

        using var scope = denyingFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var provider = Assert.IsType<FakeMovieVideoProvider>(scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        await MovieOperationalFixtures.AddMoviePricingRouteAsync(
            db, provider.Key, Assert.IsType<string>(provider.SceneClipPricingModelKey));
        provider.SceneClipCostIntentSupported = true;
        var quote = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{shotId}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=1080p&qualityTier=Cinematic&confirmationAccepted=true");
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(quote?.PriceIntent);
        provider.SceneClipCostIntentSupported = false;
        var versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId);
        var transactionsBefore = await db.UsageTransactions.CountAsync();

        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client, HttpMethod.Post, $"/api/movie-studio/shots/{shotId}/production/render",
            new { sourceVersionId = approvedMotion.Id, targetResolution = "1080p",
                qualityTier = DirectorQualityLevels.Cinematic, confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint },
            idempotencyKey: "production-priced-intent-rejected");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(versionsBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.False(await db.MovieClips.AnyAsync(item => item.MovieProjectId == fixture.Project.Project.Id));
        Assert.False(await db.GenerationJobs.AnyAsync(item => item.IdempotencyKey == "production-priced-intent-rejected"));
        Assert.Equal(transactionsBefore, await db.UsageTransactions.CountAsync());
    }

    [Fact]
    public async Task Approved_production_render_rejects_missing_idempotency_key_without_generation_writes()
    {
        using var fakeFactory = new MovieOperationalNoWorkerFactory();
        using (var init = fakeFactory.Services.CreateScope())
            init.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = fakeFactory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Approved production missing idempotency key");

        using var scope = fakeFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var projectId = fixture.Project.Project.Id;
        var shotId = fixture.Shot.Id;
        var snapshotCountBefore = await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == projectId);
        var clipCountBefore = await db.MovieClips.CountAsync(item => item.MovieProjectId == projectId);
        var versionCountBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId);
        var transitionCountBefore = await db.Set<MovieProductionStageTransition>().CountAsync();
        var jobCountBefore = await db.GenerationJobs.CountAsync();
        var usageCountBefore = await db.UsageTransactions.CountAsync();
        var providerCallsBefore = fakeFactory.Calls.Calls(Taslim.Api.Tests.ProviderTesting.FakeProviderKind.Movie);

        using var rejected = await MovieOperationalFixtures.SendWithCsrfAsync(
            client,
            HttpMethod.Post,
            $"/api/movie-studio/shots/{shotId}/production/render",
            new
            {
                sourceVersionId = Guid.NewGuid(),
                label = "Missing key",
                targetResolution = "1080p",
                qualityTier = DirectorQualityLevels.Standard,
                confirmationAccepted = true,
                expectedMaximumAmountUsd = 0m,
                expectedQuoteFingerprint = "unused-without-key",
            });

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var response = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        var error = response.RootElement.GetProperty("error");
        Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString();
        Assert.Contains("Update your client", message, StringComparison.Ordinal);
        Assert.Contains("reuse it when retrying the same render", message, StringComparison.Ordinal);
        Assert.Equal(snapshotCountBefore, await db.MovieCharacterContinuitySnapshots.CountAsync(item => item.MovieProjectId == projectId));
        Assert.Equal(clipCountBefore, await db.MovieClips.CountAsync(item => item.MovieProjectId == projectId));
        Assert.Equal(versionCountBefore, await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shotId));
        Assert.Equal(transitionCountBefore, await db.Set<MovieProductionStageTransition>().CountAsync());
        Assert.Equal(jobCountBefore, await db.GenerationJobs.CountAsync());
        Assert.Equal(usageCountBefore, await db.UsageTransactions.CountAsync());
        Assert.Equal(providerCallsBefore, fakeFactory.Calls.Calls(Taslim.Api.Tests.ProviderTesting.FakeProviderKind.Movie));
    }

    [Fact]
    public async Task Production_render_without_enabled_video_route_creates_no_job_clip_or_usage()
    {
        // Obtain a current quote from the deterministic adapter, then disable its route
        // before admission so the HTTP path reaches the intended unavailable-route decision.
        using var renderFactory = new MovieOperationalNoWorkerFactory();
        using (var init = renderFactory.Services.CreateScope())
            init.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = renderFactory.CreateClient();
        var auth = await Register(client);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "No provider production",
            description = "Unconfigured production video must not queue.",
            durationSeconds = 24,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post,
            $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Opening", summary = "A protected opening." });
        var shot = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post,
            $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A locked-off street wide shot." });
        var storyboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{}" });
        var approvedStoryboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true });
        // The approved keyframe must carry renderable asset evidence, otherwise the
        // keyframe-integrity guard rejects the render before the provider-route gate is reached.
        var referenceFileId = Guid.NewGuid();
        var keyframeAssetId = Guid.NewGuid();
        using (var seedScope = renderFactory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var now = DateTime.UtcNow;
            seedDb.StoredFiles.Add(new StoredFile
            {
                Id = referenceFileId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                UserId = auth.User.Id,
                OriginalFileName = "keyframe-reference.png",
                StoredFileName = "keyframe-reference.png",
                ContentType = "image/png",
                Extension = ".png",
                SizeBytes = 128,
                StorageProvider = FileStorageProviders.Local,
                StorageKey = $"test/{referenceFileId:N}",
                Status = StoredFileStatus.Ready,
                CreatedAt = now,
                ProcessedAt = now,
                TextExtractionStatus = FileExtractionStatus.NotApplicable,
            });
            seedDb.Assets.Add(new Asset
            {
                Id = keyframeAssetId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                StoredFileId = referenceFileId,
                Name = "Keyframe reference",
                AssetType = AssetTypes.Image,
                MimeType = "image/png",
                Status = AssetStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await seedDb.SaveChangesAsync();
        }
        var keyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = approvedStoryboard.Id, compositionJson = "{}", assetId = keyframeAssetId });
        var approvedKeyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true });
        var motion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/motion-preview", new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post,
            $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true });

        using (var pricingScope = renderFactory.Services.CreateScope())
        {
            var pricingDb = pricingScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var provider = pricingScope.ServiceProvider.GetRequiredService<IMovieVideoProvider>();
            await MovieOperationalFixtures.AddMoviePricingRouteAsync(
                pricingDb, provider.Key, Assert.IsType<string>(provider.SceneClipPricingModelKey));
        }
        var quote = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{shot.Id}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=1080p&qualityTier=Standard&confirmationAccepted=true");
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(quote?.PriceIntent);
        renderFactory.Scenarios[FakeProviderKind.Movie] = FakeProviderScenario.AllProvidersUnavailable;

        int clipsBefore, jobsBefore, usageBefore, versionsBefore;
        using (var beforeScope = renderFactory.Services.CreateScope())
        {
            var db = beforeScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            clipsBefore = await db.MovieClips.CountAsync(item => item.MovieProjectId == project.Project.Id);
            jobsBefore = await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
            usageBefore = await db.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
            versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id);
        }

        using var rejected = await SendWithCsrf(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/render",
            new { sourceVersionId = approvedMotion.Id, label = "Must not queue",
                targetResolution = "1080p", qualityTier = DirectorQualityLevels.Standard,
                confirmationAccepted = true,
                expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd,
                expectedQuoteFingerprint = priceIntent.QuoteFingerprint },
            idempotencyKey: "production-no-enabled-video-route");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("MOVIE_PROVIDER_UNAVAILABLE",
            error.RootElement.GetProperty("error").GetProperty("code").GetString());

        using var verifyScope = renderFactory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(clipsBefore, await verifyDb.MovieClips.CountAsync(item => item.MovieProjectId == project.Project.Id));
        Assert.Equal(jobsBefore, await verifyDb.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(usageBefore, await verifyDb.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(versionsBefore, await verifyDb.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.False(await verifyDb.MovieProductionVersions.AnyAsync(item =>
            item.MovieShotId == shot.Id && item.Stage == MovieProductionStages.ProductionRender));
    }

    [Fact]
    public async Task Selective_regeneration_requires_confirmation_preserves_history_and_invalidates_downstream()
    {
        // The positive execution path needs an explicitly capable synthetic adapter.
        // Real Runway/Manus are not asserted to honor 1080p regeneration intent.
        using var fakeFactory = new MovieOperationalNoWorkerFactory();
        using (var init = fakeFactory.Services.CreateScope())
            init.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        using var client = fakeFactory.CreateClient();
        var auth = await Register(client);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id, mode = MovieProjectModes.Quick, title = "Selective wave", description = "Regenerate one shot only.", durationSeconds = 24, aspectRatio = "16:9", style = "cinematic", language = "en",
        });
        var scene = await SendWithCsrf<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Dawn", summary = "A quiet opening beat." });
        var shot = await SendWithCsrf<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "Wide shot of the empty street." });
        var storyboard = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"layout\":\"left\"}" });
        await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true, reason = "Approved composition." });
        var downstream = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = storyboard.Id, compositionJson = "{\"frame\":\"approved\"}" });
        downstream = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{downstream.Id}/review", new { approve = true, reason = "Approved keyframe." });

        using (var beforeConfirmation = fakeFactory.Services.CreateScope())
        {
            var db = beforeConfirmation.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Equal(0, await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        }
        var previewPath = $"/api/movie-studio/shots/{shot.Id}/regeneration-requests";
        var payload = new
        {
            actionType = MovieRegenerationActionTypes.ProductionKeyframeCandidate,
            requestedStage = MovieProductionStages.ProductionKeyframe,
            reason = "The character silhouette needs the approved continuity update.",
            sourceVersionId = storyboard.Id,
            changedInputsJson = "{\"characterContinuity\":\"updated\"}",
            compositionJson = "{\"frame\":\"updated\"}",
            estimatedProviderCostUsd = 0.25m,
        };
        var previewKey = $"regen-create-{Guid.NewGuid()}";
        var preview = await SendWithCsrf<MovieSelectiveRegenerationResponse>(client, HttpMethod.Post, previewPath, payload, previewKey);
        var replay = await SendWithCsrf<MovieSelectiveRegenerationResponse>(client, HttpMethod.Post, previewPath, payload, previewKey);
        Assert.Equal(preview.Request.Id, replay.Request.Id);
        using var mismatch = await SendWithCsrf(client, HttpMethod.Post, previewPath, payload with { reason = "Different intent" }, previewKey);
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        using (var afterPreview = fakeFactory.Services.CreateScope())
        {
            var db = afterPreview.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Equal(1, await db.MovieRegenerationRequests.CountAsync(item => item.MovieShotId == shot.Id));
            Assert.Equal(0, await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        }

        Assert.Equal(MovieRegenerationStatuses.PendingConfirmation, preview.Request.Status);
        Assert.True(preview.Request.CostPreview.ConfirmationRequired);
        Assert.Null(preview.Job);

        var notConfirmed = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-studio/regeneration-requests/{preview.Request.Id}/confirm", new { confirm = false });
        Assert.Equal(HttpStatusCode.BadRequest, notConfirmed.StatusCode);

        var confirmed = await SendWithCsrf<MovieSelectiveRegenerationResponse>(client, HttpMethod.Post, $"/api/movie-studio/regeneration-requests/{preview.Request.Id}/confirm", new { confirm = true }, $"regen-confirm-{Guid.NewGuid()}");
        Assert.Equal(MovieRegenerationStatuses.Confirmed, confirmed.Request.Status);
        Assert.NotNull(confirmed.Job);
        Assert.NotNull(confirmed.ProductionVersion);
        Assert.NotNull(confirmed.Take);
        Assert.False(confirmed.Request.CostPreview.ConfirmationRequired);
        var completedReplay = await SendWithCsrf<MovieSelectiveRegenerationResponse>(client, HttpMethod.Post, previewPath, payload, previewKey);
        Assert.Equal(preview.Request.Id, completedReplay.Request.Id);
        Assert.Equal(MovieRegenerationStatuses.Confirmed, completedReplay.Request.Status);
        Assert.False(completedReplay.Request.CostPreview.ConfirmationRequired);
        Assert.Equal(confirmed.Job!.Id, completedReplay.Job!.Id);
        Assert.Equal(confirmed.ProductionVersion!.Id, completedReplay.ProductionVersion!.Id);
        Assert.Equal(confirmed.Take!.Id, completedReplay.Take!.Id);
        Assert.Equal(GenerationJobStatus.Queued.ToString(), confirmed.Job!.Status);
        Assert.Equal(MovieTakeStatuses.Generating, confirmed.Take!.Status);

        using var scope = fakeFactory.Services.CreateScope();
        var dbAfter = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await dbAfter.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(3, await dbAfter.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(MovieProductionVersionStatuses.ReviewRequired, await dbAfter.MovieProductionVersions.Where(item => item.Id == downstream.Id).Select(item => item.Status).SingleAsync());
        Assert.Contains(await dbAfter.MovieProductionStageTransitions.Where(item => item.MovieShotId == shot.Id).ToListAsync(), item => item.EventType == "invalidated" && item.MovieProductionVersionId == downstream.Id);
        var job = await dbAfter.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == confirmed.Job.Id);
        using var input = JsonDocument.Parse(job.InputJson);
        Assert.Equal(preview.Request.Id.ToString(), input.RootElement.GetProperty("SelectiveRegenerationId").GetString());
        Assert.Contains("characterContinuity", input.RootElement.GetProperty("ChangedInputsJson").GetString());
        Assert.Equal("1080p", input.RootElement.GetProperty("SourceResolution").GetString());
        Assert.Equal("1080p", input.RootElement.GetProperty("TargetResolution").GetString());
        Assert.Equal("native", input.RootElement.GetProperty("ProcessingPath").GetString());
        Assert.False(string.IsNullOrWhiteSpace(input.RootElement.GetProperty("QualityTier").GetString()));
        Assert.Equal(0, await dbAfter.MovieVideoProviderExecutions.CountAsync(item => item.GenerationJobId == confirmed.Job.Id));
    }
    [Fact]
    public async Task Selective_regeneration_is_target_and_workspace_isolated()
    {
        using var owner = factory.CreateClient();
        var auth = await Register(owner);
        var project = await SendWithCsrf<MovieStudioProjectResponse>(owner, HttpMethod.Post, "/api/movie-studio/projects", new { workspaceId = auth.PersonalWorkspace.Id, mode = MovieProjectModes.Quick, title = "Private selective", description = "Target isolation.", durationSeconds = 12, aspectRatio = "16:9", style = "cinematic", language = "en" });
        var scene = await SendWithCsrf<MovieSceneDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "One", summary = "One shot." });
        var shot = await SendWithCsrf<MovieShotDto>(owner, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "The target shot." });

        using var outsider = factory.CreateClient();
        await Register(outsider);
        var response = await SendWithCsrf(outsider, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/regeneration-requests", new
        {
            actionType = MovieRegenerationActionTypes.Cinematography, requestedStage = MovieProductionStages.StoryboardCandidate,
            reason = "Unauthorized direction change.", changedInputsJson = "{\"lens\":\"50mm\"}", compositionJson = "{}",
        });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<TaslimDbContext>().MovieRegenerationRequests.AnyAsync(item => item.MovieShotId == shot.Id));
    }

    private static async Task<Guid> SeedKeyframeAssetAsync(GenerationJobsApiFactory factory, Guid workspaceId, Guid userId)
    {
        var fileId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var now = DateTime.UtcNow;
        db.StoredFiles.Add(new StoredFile
        {
            Id = fileId,
            WorkspaceId = workspaceId,
            UserId = userId,
            OriginalFileName = "keyframe-reference.png",
            StoredFileName = "keyframe-reference.png",
            ContentType = "image/png",
            Extension = ".png",
            SizeBytes = 128,
            StorageProvider = FileStorageProviders.Local,
            StorageKey = $"test/{fileId:N}",
            Status = StoredFileStatus.Ready,
            CreatedAt = now,
            ProcessedAt = now,
            TextExtractionStatus = FileExtractionStatus.NotApplicable,
        });
        db.Assets.Add(new Asset
        {
            Id = assetId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            StoredFileId = fileId,
            Name = "Keyframe reference",
            AssetType = AssetTypes.Image,
            MimeType = "image/png",
            Status = AssetStatus.Active,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return assetId;
    }

    private static async Task<AuthResponse> Register(HttpClient client)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Production Tester",
            email = $"production-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private async Task AddWorkspaceMember(Guid workspaceId, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Member, JoinedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private static async Task<T> SendWithCsrf<T>(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        var response = await SendWithCsrf(client, method, path, payload, idempotencyKey);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}
