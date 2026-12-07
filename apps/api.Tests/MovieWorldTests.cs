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

public sealed class MovieWorldTests : IClassFixture<MovieOperationalApiFactory>
{
    private readonly MovieOperationalApiFactory factory;

    public MovieWorldTests(MovieOperationalApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<Taslim.Api.Persistence.TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task World_records_are_reusable_across_scene_and_shot_and_return_in_project_contract()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "World Owner");
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id, "World Contract Movie");
        var location = await SendJson<MovieLocationDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/locations", new { name = "Old Harbor", description = "A repeatable waterfront location.", visualContinuityNotes = "Rust-red cranes stay visible on the east horizon." });
        var set = await SendJson<MovieSetDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/sets", new { name = "Harbor Warehouse", description = "Interior practical warehouse set.", environmentType = "practical", movieLocationId = location.Id, timeOfDay = "blue hour", weather = "light rain" });
        var variation = await SendJson<MovieSetVariationDto>(client, HttpMethod.Post, $"/api/movie-studio/sets/{set.Id}/variations", new { name = "Storm night", timeOfDay = "night", weather = "heavy rain", lighting = "cold moonlight and sodium spill", isDefault = true });
        var prop = await SendJson<MoviePropDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/props", new { name = "Brass Compass", description = "A worn brass compass with a cracked glass face.", category = "hero prop" });
        var reference = await SendJson<MovieWorldReferenceDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/world-references", new { name = "Harbor palette", kind = "moodboard", description = "Muted teal, rust, and sodium amber.", tagsJson = "[\"harbor\",\"palette\"]" });
        var scene = await SendJson<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "The Arrival", summary = "The courier enters the warehouse.", durationSeconds = 8 });
        var shot = await SendJson<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A slow push toward the compass on a crate." });
        var sceneUsage = await SendJson<MovieWorldUsageDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/world-usage", new { entityType = "set", entityId = set.Id, role = "primary environment" });
        var shotUsage = await SendJson<MovieWorldUsageDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/world-usage", new { entityType = "prop", entityId = prop.Id, movieShotId = shot.Id, role = "hero prop" });
        var fact = await SendJson<MovieContinuityFactDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/continuity-facts", new { scopeType = "scene", scopeId = scene.Id, factKey = "compass_bearing", factValue = "north-east", notes = "Must match the warehouse window direction." });
        var lockRecord = await SendJson<MovieContinuityLockDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/continuity-locks", new { entityType = "prop", entityId = prop.Id, fieldName = "glass_damage", lockedValue = "single crack across upper-left glass", strength = "hard" });
        var generation = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(
            factory,
            client,
            $"/api/movie-studio/projects/{movie.Project.Id}/scenes/{scene.Id}/generate",
            new { title = "World-aware scene clip" });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == generation.Job.Id);
            using var input = JsonDocument.Parse(job.InputJson);
            var worldContext = input.RootElement.GetProperty("WorldContextJson").GetString();
            Assert.Contains(location.Id.ToString(), worldContext);
            Assert.Contains(set.Id.ToString(), worldContext);
            Assert.Contains(prop.Id.ToString(), worldContext);
        }

        var loaded = await client.GetFromJsonAsync<MovieStudioProjectDto>($"/api/movie-studio/projects/{movie.Project.Id}");
        Assert.NotNull(loaded);
        Assert.Contains(loaded!.World.Locations, item => item.Id == location.Id);
        Assert.Contains(loaded.World.Sets, item => item.Id == set.Id && item.MovieLocationId == location.Id && item.Variations.Any(state => state.Id == variation.Id && state.IsDefault));
        Assert.Contains(loaded.World.Props, item => item.Id == prop.Id);
        Assert.Contains(loaded.World.References, item => item.Id == reference.Id);
        Assert.Contains(loaded.World.Usages, item => item.Id == sceneUsage.Id && item.MovieShotId is null);
        Assert.Contains(loaded.World.Usages, item => item.Id == shotUsage.Id && item.MovieShotId == shot.Id);
        Assert.Contains(loaded.World.Facts, item => item.Id == fact.Id && item.ScopeId == scene.Id);
        Assert.Contains(loaded.World.Locks, item => item.Id == lockRecord.Id && item.Strength == "hard");
        Assert.Single(loaded.World.Sets);
        Assert.Single(loaded.World.Props);
    }

    [Fact]
    public async Task Movie_world_is_workspace_isolated_and_invalid_cross_project_usage_is_rejected()
    {
        using var owner = factory.CreateClient();
        var auth = await Register(owner, "Private World Owner");
        var movie = await CreateMovie(owner, auth.PersonalWorkspace.Id, "Private World Movie");
        var location = await SendJson<MovieLocationDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/locations", new { name = "Private Street", description = "A private location." });
        var scene = await SendJson<MovieSceneDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "Private Scene", summary = "Private scene summary." });

        using var other = factory.CreateClient();
        await Register(other, "Other World User");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/movie-studio/projects/{movie.Project.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendWithCsrf(other, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/sets", new { name = "Intruder Set", description = "Should not persist.", movieLocationId = location.Id })).StatusCode);

        var invalidUsage = await SendWithCsrf(owner, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/world-usage", new { entityType = "set", entityId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, invalidUsage.StatusCode);
        var error = await invalidUsage.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MOVIE_WORLD_USAGE_INVALID", error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Workspace_member_without_movie_view_cannot_read_world_continuity()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner, "World View Owner");
        var movie = await CreateMovie(owner, ownerAuth.PersonalWorkspace.Id, "Private World View Movie");
        await SendJson<MovieLocationDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/locations", new { name = "Private Pier", description = "A private continuity location." });

        using var workspaceMember = factory.CreateClient();
        var memberAuth = await Register(workspaceMember, "Workspace-Only World Reader");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = ownerAuth.PersonalWorkspace.Id,
                UserId = memberAuth.User.Id,
                Role = WorkspaceRole.Member,
                JoinedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var world = await workspaceMember.GetAsync($"/api/movie-studio/projects/{movie.Project.Id}/world-continuity");

        Assert.Equal(HttpStatusCode.NotFound, world.StatusCode);
    }

    [Fact]
    public async Task World_continuity_denies_project_scene_and_shot_for_workspace_members_without_view()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner, "Continuity Gate Owner");
        var movie = await CreateMovie(owner, ownerAuth.PersonalWorkspace.Id, "Continuity Gate Movie");
        var scene = await SendJson<MovieSceneDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "Gated Scene", summary = "A scene behind the continuity gate.", durationSeconds = 6 });
        var shot = await SendJson<MovieShotDto>(owner, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A shot behind the continuity gate." });

        Assert.True((await owner.GetAsync($"/api/movie-studio/projects/{movie.Project.Id}/world-continuity")).IsSuccessStatusCode);
        Assert.True((await owner.GetAsync($"/api/movie-studio/scenes/{scene.Id}/world-continuity")).IsSuccessStatusCode);
        Assert.True((await owner.GetAsync($"/api/movie-studio/shots/{shot.Id}/world-continuity")).IsSuccessStatusCode);

        using var workspaceMember = factory.CreateClient();
        var memberAuth = await Register(workspaceMember, "Workspace-Only Continuity Reader");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = ownerAuth.PersonalWorkspace.Id,
                UserId = memberAuth.User.Id,
                Role = WorkspaceRole.Member,
                JoinedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.NotFound, (await workspaceMember.GetAsync($"/api/movie-studio/projects/{movie.Project.Id}/world-continuity")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await workspaceMember.GetAsync($"/api/movie-studio/scenes/{scene.Id}/world-continuity")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await workspaceMember.GetAsync($"/api/movie-studio/shots/{shot.Id}/world-continuity")).StatusCode);
    }

    [Fact]
    public async Task World_continuity_honors_explicit_view_denial_and_revocation_for_movie_team_members()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner, "Continuity Team Gate Owner");
        var movie = await CreateMovie(owner, ownerAuth.PersonalWorkspace.Id, "Continuity Team Gate Movie");
        var scene = await SendJson<MovieSceneDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/scenes", new { title = "Gated Team Scene", summary = "A team-gated scene.", durationSeconds = 6 });
        var shot = await SendJson<MovieShotDto>(owner, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A team-gated shot." });

        using var denied = factory.CreateClient();
        var deniedAuth = await Register(denied, "View-Denied Continuity Reader");
        using var allowed = factory.CreateClient();
        var allowedAuth = await Register(allowed, "View-Granted Continuity Reader");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            foreach (var userId in new[] { deniedAuth.User.Id, allowedAuth.User.Id })
            {
                db.WorkspaceMembers.Add(new WorkspaceMember
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = ownerAuth.PersonalWorkspace.Id,
                    UserId = userId,
                    Role = WorkspaceRole.Member,
                    JoinedAt = DateTime.UtcNow,
                });
            }
            await db.SaveChangesAsync();
        }

        await SendJson<MovieTeamMemberDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/collaboration/team", new
        {
            userId = deniedAuth.User.Id,
            role = MovieTeamRoles.Director,
            permissions = Array.Empty<string>(),
            permissionOverrides = new[] { new { permission = MoviePermissions.View, granted = false } },
        });
        var allowedMember = await SendJson<MovieTeamMemberDto>(owner, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/collaboration/team", new
        {
            userId = allowedAuth.User.Id,
            role = MovieTeamRoles.Writer,
            permissions = Array.Empty<string>(),
            permissionOverrides = new[] { new { permission = MoviePermissions.View, granted = true } },
        });

        Assert.Equal(HttpStatusCode.NotFound, (await denied.GetAsync($"/api/movie-studio/projects/{movie.Project.Id}/world-continuity")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await denied.GetAsync($"/api/movie-studio/scenes/{scene.Id}/world-continuity")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await denied.GetAsync($"/api/movie-studio/shots/{shot.Id}/world-continuity")).StatusCode);

        Assert.True((await allowed.GetAsync($"/api/movie-studio/projects/{movie.Project.Id}/world-continuity")).IsSuccessStatusCode);
        Assert.True((await allowed.GetAsync($"/api/movie-studio/scenes/{scene.Id}/world-continuity")).IsSuccessStatusCode);
        Assert.True((await allowed.GetAsync($"/api/movie-studio/shots/{shot.Id}/world-continuity")).IsSuccessStatusCode);

        var removed = await SendWithCsrf(owner, HttpMethod.Delete, $"/api/movie-studio/projects/{movie.Project.Id}/collaboration/team/{allowedMember.Id}", null);
        Assert.True(removed.IsSuccessStatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await allowed.GetAsync($"/api/movie-studio/projects/{movie.Project.Id}/world-continuity")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await allowed.GetAsync($"/api/movie-studio/scenes/{scene.Id}/world-continuity")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await allowed.GetAsync($"/api/movie-studio/shots/{shot.Id}/world-continuity")).StatusCode);
    }

    [Fact]
    public async Task World_read_model_is_scoped_and_locked_identity_cannot_be_overwritten()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "World Lock Owner");
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id, "World Lock Movie");
        var location = await SendJson<MovieLocationDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/locations", new { name = "Locked Pier", description = "The pier has one continuous geography.", visualContinuityNotes = "Keep the lighthouse on frame right." });

        var world = await client.GetFromJsonAsync<JsonElement>($"/api/movie-studio/projects/{movie.Project.Id}/world");
        Assert.Equal(movie.Project.Id, world.GetProperty("movieProjectId").GetGuid());
        Assert.Equal("World Lock Movie", world.GetProperty("title").GetString());
        Assert.Contains(world.GetProperty("world").GetProperty("locations").EnumerateArray(), item => item.GetProperty("id").GetGuid() == location.Id);
        Assert.False(world.GetProperty("world").TryGetProperty("scenes", out _));

        var lockRecord = await SendJson<MovieContinuityLockDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/continuity-locks", new { entityType = "location", entityId = location.Id, fieldName = "description", lockedValue = location.Description, strength = "hard" });
        Assert.Equal("hard", lockRecord.Strength);
        var rejected = await SendWithCsrf(client, HttpMethod.Patch, $"/api/movie-studio/locations/{location.Id}", new { name = location.Name, description = "A changed geography that must not replace the lock.", visualContinuityNotes = location.VisualContinuityNotes, referenceAssetId = location.ReferenceAssetId });
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        var error = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MOVIE_WORLD_CONTINUITY_LOCKED", error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Existing_project_upload_can_be_chosen_for_new_and_saved_props_and_survives_reopen()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Prop Photo Editor");
        var workspaceId = auth.PersonalWorkspace.Id;
        var movie = (await CreateMovie(client, workspaceId, "Home commercial")).Project;
        var otherMovie = (await CreateMovie(client, workspaceId, "Other campaign")).Project;
        var image = Convert.FromBase64String("UklGRh4AAABXRUJQVlA4TBEAAAAvAkAAAAdQslqUtv+BiOh/AAA=");
        var fileId = await UploadPropPhoto(client, movie, image);
        var projectPath = $"/api/movie-studio/projects/{movie.Id}";
        var candidates = await client.GetFromJsonAsync<MovieProjectPhotoDto[]>($"{projectPath}/props/project-photos");
        Assert.Contains(candidates!, item => item.Id == fileId && item.Name == "SBS01.webp");
        var otherCandidates = await client.GetFromJsonAsync<MovieProjectPhotoDto[]>($"/api/movie-studio/projects/{otherMovie.Id}/props/project-photos");
        Assert.DoesNotContain(otherCandidates!, item => item.Id == fileId);

        var input = new { name = "Side-by-side", description = "Two black doors", projectPhotoFileId = fileId };
        var created = await SendJson<MoviePropDto>(client, HttpMethod.Post, $"{projectPath}/props", input);
        var saved = await SendJson<MoviePropDto>(client, HttpMethod.Post, $"{projectPath}/props", new { name = "Second shot", description = "Front view" });
        var updated = await SendJson<MoviePropDto>(client, HttpMethod.Patch, $"/api/movie-studio/props/{saved.Id}", input);
        Assert.NotNull(created.ReferenceAssetId);
        Assert.Equal(created.ReferenceAssetId, updated.ReferenceAssetId);
        var world = await client.GetFromJsonAsync<MovieWorldWorkspaceDto>($"{projectPath}/world");
        Assert.Contains(world!.World.Props, prop => prop.Id == saved.Id && prop.ReferenceAssetId == created.ReferenceAssetId);
        Assert.Contains(world.Assets, asset => asset.Id == created.ReferenceAssetId && asset.CanPreview);
        Assert.Equal(image, await client.GetByteArrayAsync($"/api/assets/{created.ReferenceAssetId}/download?inline=true"));

        var rejected = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-studio/projects/{otherMovie.Id}/props", input);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        await SendJson<MovieContinuityLockDto>(client, HttpMethod.Post, $"{projectPath}/continuity-locks",
            new { entityType = "prop", entityId = saved.Id, fieldName = "referenceAssetId", lockedValue = created.ReferenceAssetId.ToString(), strength = "hard" });
        var clearLocked = await SendWithCsrf(client, HttpMethod.Patch, $"/api/movie-studio/props/{saved.Id}", new { name = "Side-by-side", description = "Two black doors" });
        Assert.Equal(HttpStatusCode.Conflict, clearLocked.StatusCode);
    }

    [Fact]
    public async Task Storyboard_can_attach_and_remove_a_ready_prop_photo_on_an_existing_pending_shot()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Storyboard Editor");
        var movie = (await CreateMovie(client, auth.PersonalWorkspace.Id, "Product film")).Project;
        var path = $"/api/movie-studio/projects/{movie.Id}";
        var bytes = Convert.FromBase64String("UklGRh4AAABXRUJQVlA4TBEAAAAvAkAAAAdQslqUtv+BiOh/AAA=");
        var fileId = await UploadPropPhoto(client, movie, bytes);
        var prop = await SendJson<MoviePropDto>(client, HttpMethod.Post, $"{path}/props", new { name = "Black side-by-side", description = "Closed doors", projectPhotoFileId = fileId });
        var scene = await SendJson<MovieSceneDto>(client, HttpMethod.Post, $"{path}/scenes", new { title = "Setting the table", summary = "A host prepares dinner." });
        var scenes = $"/api/movie-studio/scenes/{scene.Id}";
        var sibling = await SendJson<MovieShotDto>(client, HttpMethod.Post, $"{scenes}/shots", new { description = "The table" });
        var shot = await SendJson<MovieShotDto>(client, HttpMethod.Post, $"{scenes}/shots", new { description = "The closed refrigerator" });
        var version = await SendJson<MovieProductionVersionDto>(client, HttpMethod.Post, $"/api/movie-studio/shots/{shot.Id}/production/versions", new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{}" });

        var link = new { entityType = "prop", entityId = prop.Id, movieShotId = shot.Id, role = "storyboard-product-reference" };
        var usage = await SendJson<MovieWorldUsageDto>(client, HttpMethod.Post, $"{scenes}/world-usage", link);
        Assert.Equal(usage.Id, (await SendJson<MovieWorldUsageDto>(client, HttpMethod.Post, $"{scenes}/world-usage", link)).Id);

        var remove = $"/api/movie-studio/shots/{shot.Id}/product-references/{usage.Id}";
        using var outsider = factory.CreateClient();
        await Register(outsider, "Other Movie Owner");
        Assert.Equal(HttpStatusCode.NotFound, (await SendWithCsrf(outsider, HttpMethod.Delete, remove, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendWithCsrf(client, HttpMethod.Delete, $"/api/movie-studio/shots/{sibling.Id}/product-references/{usage.Id}", null)).StatusCode);
        var board = (await client.GetFromJsonAsync<MovieStoryboardProjectDto>($"{path}/storyboard"))!;
        var photo = Assert.Single(board.PropPhotos);
        Assert.Equal("SBS01.webp", photo.FileName);
        Assert.Equal(prop.ReferenceAssetId, photo.AssetId);
        Assert.Equal(bytes, await client.GetByteArrayAsync($"/api/assets/{photo.AssetId}/download?inline=true"));
        var shots = board.Scenes.Single(item => item.Id == scene.Id).Shots;
        var card = shots.Single(item => item.Id == shot.Id);
        Assert.Equal(usage.Id, Assert.Single(card.ProductUsages).Id);
        Assert.Empty(shots.Single(item => item.Id == sibling.Id).ProductUsages);
        var candidate = Assert.Single(card.Candidates);
        Assert.Equal(version.Id, candidate.Id);
        Assert.Equal(MovieProductionVersionStatuses.PendingApproval, candidate.Status);
        Assert.Null(candidate.AssetId);
        Assert.Equal(HttpStatusCode.NoContent, (await SendWithCsrf(client, HttpMethod.Delete, remove, null)).StatusCode);
        var reopened = (await client.GetFromJsonAsync<MovieStoryboardProjectDto>($"{path}/storyboard"))!;
        Assert.Empty(reopened.Scenes.SelectMany(item => item.Shots).Single(item => item.Id == shot.Id).ProductUsages);
        Assert.Single(reopened.PropPhotos);
    }

    [Fact]
    public async Task Approved_planning_frame_can_be_replaced_with_a_reviewed_image_from_the_linked_project()
    {
        using var images = new ImageGenerationApiFactory();
        using (var setup = images.Services.CreateScope())
            await setup.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreatedAsync();
        using var client = images.CreateClient();
        var auth = await Register(client, "Source Frame Editor");
        var movie = (await CreateMovie(client, auth.PersonalWorkspace.Id, "Source film")).Project;
        var other = (await CreateMovie(client, auth.PersonalWorkspace.Id, "Other film")).Project;
        var image = Convert.FromBase64String("UklGRh4AAABXRUJQVlA4TBEAAAAvAkAAAAdQslqUtv+BiOh/AAA=");
        var file = await UploadPropPhoto(client, movie, image);
        var foreign = await UploadPropPhoto(client, other, image);
        var scene = await SendJson<MovieSceneDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Id}/scenes", new { title = "Welcome", summary = "Close on the brand." });
        var shot = await SendJson<MovieShotDto>(client, HttpMethod.Post, $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "Brand end card" });
        var path = $"/api/movie-studio/shots/{shot.Id}/production/versions";
        var board = await SendJson<MovieProductionVersionDto>(client, HttpMethod.Post, path, new { stage = "StoryboardCandidate" });
        async Task Approve(Guid id)
        {
            await SendJson<MovieProductionVersionDto>(client, HttpMethod.Post,
                $"/api/movie-studio/production/versions/{id}/review", new { approve = true });
        }
        await Approve(board.Id);
        var original = await SendJson<MovieProductionVersionDto>(client, HttpMethod.Post, path, new { stage = "ProductionKeyframe", sourceVersionId = board.Id });
        await Approve(original.Id);
        object Photo(Guid id) => new { stage = "ProductionKeyframe", sourceVersionId = board.Id, projectPhotoFileId = id };
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrf(client, HttpMethod.Post, path, Photo(foreign))).StatusCode);
        var frame = await SendJson<MovieProductionVersionDto>(client, HttpMethod.Post, path, Photo(file));
        Assert.NotNull(frame.AssetId);
        Assert.Null(frame.GenerationJobId);
        Assert.Equal("PendingApproval", frame.Status);
        Assert.Equal(frame.Id, (await SendJson<MovieProductionVersionDto>(client, HttpMethod.Post, path, Photo(file))).Id);
        await Approve(frame.Id);
        var package = await client.GetFromJsonAsync<MovieProductionReferencePackageDto>($"/api/movie-studio/shots/{shot.Id}/production-references");
        Assert.Equal(frame.AssetId, package!.Keyframe!.AssetId);
        Assert.DoesNotContain(package.Warnings, warning => warning.Code == "approved_keyframe_blocking_asset_missing");
        var saved = await client.GetFromJsonAsync<MovieShotProductionDto>($"/api/movie-studio/shots/{shot.Id}/production");
        Assert.Contains(saved!.Versions, item => item.Id == original.Id && item.IsLocked);

        var generationPath = $"/api/movie-studio/shots/{shot.Id}/production/keyframe";
        var references = new { sourceStoryboardVersionId = board.Id, referenceFrameVersionId = frame.Id, label = "Kitchen still" };
        var invalid = new { sourceStoryboardVersionId = board.Id, referenceFrameVersionId = original.Id };
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrf(client, HttpMethod.Post, generationPath, invalid)).StatusCode);
        client.DefaultRequestHeaders.Add("Idempotency-Key", "kitchen-photo-edit");
        var edited = await SendJson<MovieKeyframeGenerationResponse>(client, HttpMethod.Post, generationPath, references);
        Assert.Equal("PendingApproval", edited.Version.Status);
        var repeated = await SendJson<MovieKeyframeGenerationResponse>(client, HttpMethod.Post, generationPath, references);
        Assert.Equal(edited.Job.Id, repeated.Job.Id);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrf(client, HttpMethod.Post, generationPath,
            new { sourceStoryboardVersionId = board.Id, label = "Kitchen still" })).StatusCode);
        Assert.Equal("Succeeded", (await MovieDurationTestHelpers.WaitForTerminalAsync(client, edited.Job.Id)).Status);
        var captured = images.Services.GetServices<Taslim.Api.Images.IImageGenerationProvider>().OfType<DeterministicImageProvider>().Single().LastReference;
        Assert.NotNull(captured);
        Assert.Equal(image, captured.Bytes);
        Assert.Equal("image/webp", captured.ContentType);
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "source-image-retry");
        var input = new { sourceStoryboardVersionId = board.Id, label = "Reviewed generated image" };
        var generated = await SendJson<MovieKeyframeGenerationResponse>(client, HttpMethod.Post, generationPath, input);
        var replay = await SendJson<MovieKeyframeGenerationResponse>(client, HttpMethod.Post, generationPath, input);
        Assert.Equal(generated.Version.Id, replay.Version.Id);
        Assert.Equal(generated.Job.Id, replay.Job.Id);
        var terminal = await MovieDurationTestHelpers.WaitForTerminalAsync(client, generated.Job.Id);
        Assert.Equal("Succeeded", terminal.Status);
        using var scope = images.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var reservation = await db.UsageTransactions.SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        Assert.NotNull(reservation.ReservedAt);
        Assert.True(reservation.EstimatedProviderCostUsd > 0m);
        var imageAssetId = await db.Assets.Where(item => item.SourceGenerationJobId == generated.Job.Id)
            .Select(item => item.Id).SingleAsync();
        await Approve(generated.Version.Id);
        var generatedPackage = await client.GetFromJsonAsync<MovieProductionReferencePackageDto>($"/api/movie-studio/shots/{shot.Id}/production-references");
        Assert.Equal(imageAssetId, generatedPackage!.Keyframe!.AssetId);
        Assert.DoesNotContain(generatedPackage.Warnings, warning => warning.Code == "approved_keyframe_blocking_asset_missing");
    }

    private static async Task<Guid> UploadPropPhoto(HttpClient client, MovieStudioProjectDto movie, byte[] image)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(movie.ProjectId!.Value.ToString()), "projectId");
        var photo = new ByteArrayContent(image);
        photo.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/webp");
        form.Add(photo, "file", "SBS01.webp");
        using var upload = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{movie.WorkspaceId}/files") { Content = form };
        upload.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        using var uploaded = await client.SendAsync(upload);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        return (await uploaded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<AuthResponse> Register(HttpClient client, string displayName)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new { displayName, email = $"movie-world-{Guid.NewGuid():N}@example.com", password = "StrongPassword!123", preferredLanguage = "en" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<MovieStudioProjectResponse> CreateMovie(HttpClient client, Guid workspaceId, string title)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/movie-studio/projects", new { workspaceId, mode = "Full", title, description = "A durable world foundation test movie.", durationSeconds = 30, aspectRatio = "16:9", style = "cinematic", language = "en" });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MovieStudioProjectResponse>())!;
    }

    private static async Task<T> SendJson<T>(HttpClient client, HttpMethod method, string path, object payload)
    {
        var response = await SendWithCsrf(client, method, path, payload);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}
