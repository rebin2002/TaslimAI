using Taslim.Api.Generation;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Contracts;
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
        fakeProvider.SceneClipCostIntentSupported = false;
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
            }))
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
        fakeProvider.SceneClipCostIntentSupported = true;

        using (var pricingScope = renderFactory.Services.CreateScope())
        {
            var pricingDb = pricingScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await MovieOperationalFixtures.AddMoviePricingRouteAsync(
                pricingDb, "fake-movie", "fake-model", 0.01m, 0.02m, 0.01m, 0.02m);
        }
        var renderPreflight = await client.GetFromJsonAsync<JsonElement>(
            $"/api/movie-studio/shots/{shot.Id}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=1080p&qualityTier=Standard");
        var renderQuoteFingerprint = renderPreflight.GetProperty("quoteFingerprint").GetString();
        Assert.False(string.IsNullOrWhiteSpace(renderQuoteFingerprint), renderPreflight.GetRawText());

        var render = await SendWithCsrf<MovieProductionRenderResponse>(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/render", new
            {
                sourceVersionId = approvedMotion.Id,
                label = "Explicit render",
                confirmationAccepted = true,
                expectedQuoteFingerprint = renderQuoteFingerprint,
            });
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
        var keyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"keyframe\"}" });
        var approvedKeyframe = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true });
        var motion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/motion-preview", new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await SendWithCsrf<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true });

        using var renderResponse = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/render", new { sourceVersionId = approvedMotion.Id, label = "Explicit render" });
        Assert.Equal(HttpStatusCode.BadRequest, renderResponse.StatusCode);
        using var renderError = JsonDocument.Parse(await renderResponse.Content.ReadAsStringAsync());
        Assert.Equal("PRODUCTION_PREFLIGHT_REQUIRED", renderError.RootElement.GetProperty("error").GetProperty("code").GetString());

        var production = await client.GetFromJsonAsync<MovieShotProductionDto>($"/api/movie-studio/shots/{shot.Id}/production");
        Assert.NotNull(production);
        Assert.DoesNotContain(production!.Versions, item => item.Stage == MovieProductionStages.ProductionRender);
        Assert.Empty(production.Takes);
        using var scope = renderFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(0, await db.MovieTakes.CountAsync(item => item.MovieShotId == shot.Id));
    }
    [Fact]
    public async Task Production_render_without_enabled_video_route_creates_no_job_clip_or_usage()
    {
        // This host has no configured video adapter: preflight must fail closed
        // without ever creating billable work, even with all reference approvals.
        using var client = factory.CreateClient();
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
        using (var seedScope = factory.Services.CreateScope())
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

        int clipsBefore, jobsBefore, usageBefore, versionsBefore;
        using (var beforeScope = factory.Services.CreateScope())
        {
            var db = beforeScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            clipsBefore = await db.MovieClips.CountAsync(item => item.MovieProjectId == project.Project.Id);
            jobsBefore = await db.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
            usageBefore = await db.UsageTransactions.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
            versionsBefore = await db.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id);
        }

        using var rejected = await SendWithCsrf(client, HttpMethod.Post,
            $"/api/movie-studio/shots/{shot.Id}/production/render",
            new { sourceVersionId = approvedMotion.Id, label = "Must not queue" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("MOVIE_PROVIDER_UNAVAILABLE",
            error.RootElement.GetProperty("error").GetProperty("code").GetString());

        using var verifyScope = factory.Services.CreateScope();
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
        using var client = factory.CreateClient();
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

        using (var beforeConfirmation = factory.Services.CreateScope())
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
        using (var afterPreview = factory.Services.CreateScope())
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

        using var scope = factory.Services.CreateScope();
        var dbAfter = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await dbAfter.GenerationJobs.CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(3, await dbAfter.MovieProductionVersions.CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(MovieProductionVersionStatuses.ReviewRequired, await dbAfter.MovieProductionVersions.Where(item => item.Id == downstream.Id).Select(item => item.Status).SingleAsync());
        Assert.Contains(await dbAfter.MovieProductionStageTransitions.Where(item => item.MovieShotId == shot.Id).ToListAsync(), item => item.EventType == "invalidated" && item.MovieProductionVersionId == downstream.Id);
        var job = await dbAfter.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == confirmed.Job.Id);
        using var input = JsonDocument.Parse(job.InputJson);
        Assert.Equal(preview.Request.Id.ToString(), input.RootElement.GetProperty("SelectiveRegenerationId").GetString());
        Assert.Contains("characterContinuity", input.RootElement.GetProperty("ChangedInputsJson").GetString());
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
