using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieDialogueVoiceTests
{
    [Fact]
    public void Kurdish_is_listed_under_K_and_Sorani_remains_a_dialect()
    {
        var languages = MovieSpeech.Languages.Values.ToList();
        Assert.Equal("Kurdish", MovieSpeech.Languages[MovieSpeech.Code("ku")]);
        Assert.Single(languages, name => name.Contains("Kurdish", StringComparison.OrdinalIgnoreCase));
        Assert.True(languages.IndexOf("Korean") < languages.IndexOf("Kurdish"));
        Assert.True(languages.IndexOf("Kurdish") < languages.IndexOf("Kyrgyz"));
        Assert.Contains("Sorani", MovieSpeech.Dialects["ckb"]);
    }

    [Fact]
    public async Task Default_adapter_is_disabled_and_makes_no_external_call()
    {
        var provider = new UnavailableMovieDialogueVoiceProvider();
        var request = new MovieDialogueVoiceProviderRequest(Guid.NewGuid(), Guid.NewGuid(), null, "Narrator", "Hello", MovieDialogueLanguages.English, 0, 1_000, null);

        await Assert.ThrowsAsync<MovieDialogueVoiceProviderUnavailableException>(() => provider.GenerateAsync(request));
    }

    [Fact]
    public async Task Deterministic_adapter_returns_zero_cost_audio_for_execution_tests()
    {
        var provider = new DeterministicMovieDialogueVoiceProvider();
        var request = new MovieDialogueVoiceProviderRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Mara", "Hello", MovieDialogueLanguages.Arabic, 250, 1_250, "Calm");

        var result = await provider.GenerateAsync(request);

        Assert.Equal("audio/mpeg", result.ContentType);
        Assert.Equal("mp3", result.Format);
        Assert.Equal(1_000, result.DurationMilliseconds);
        Assert.Equal(0m, result.Usage.ActualCostUsd);
        Assert.Equal(request.Text.Length, result.Usage.InputCharacters);
    }

    [Fact]
    public async Task Handler_keeps_voice_execution_disabled_by_default()
    {
        var handler = new MovieDialogueVoiceGenerationJobHandler(
            [new UnavailableMovieDialogueVoiceProvider()],
            Options.Create(new MovieDialogueVoiceOptions()),
            NullLogger<MovieDialogueVoiceGenerationJobHandler>.Instance);
        var input = new MovieDialogueVoiceInput(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, "Mara", "Hello", MovieDialogueLanguages.English, 0, 1_000, null, Guid.NewGuid());
        var job = new GenerationJob { Id = Guid.NewGuid(), JobType = GenerationJobTypes.MovieDialogueVoiceGenerate, InputJson = System.Text.Json.JsonSerializer.Serialize(input) };

        await Assert.ThrowsAsync<MovieDialogueVoiceProviderUnavailableException>(() => handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None));
    }

    [Fact]
    public void Take_selection_requires_approval_and_published_assets_are_explicit()
    {
        Assert.False(MovieDialogueTakeLifecycle.CanSelect(MovieDialogueTakeStatuses.Succeeded));
        Assert.True(MovieDialogueTakeLifecycle.CanSelect(MovieDialogueTakeStatuses.Approved));
        Assert.False(MovieDialogueTakeLifecycle.HasPublishedAsset(Guid.NewGuid(), null));
        Assert.True(MovieDialogueTakeLifecycle.HasPublishedAsset(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public async Task Approval_and_selection_require_a_scoped_ready_audio_output()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var (userId, takeId, storedFileId) = await SeedReadyTakeAsync(db);
        var service = new MovieDialogueProductionService(
            db,
            new MovieAuthorizationService(new MovieCollaborationAccess(db, new WorkspaceAccessService(db))),
            null!, Options.Create(new MovieDialogueVoiceOptions()), [], new CountingUsageCostControl());

        var storedFile = await db.StoredFiles.SingleAsync(item => item.Id == storedFileId);
        storedFile.Status = StoredFileStatus.Failed;
        await db.SaveChangesAsync();
        var approvalException = await Assert.ThrowsAsync<MovieDialogueValidationException>(() => service.ApproveTakeAsync(userId, takeId, new MovieDialogueTakeApprovalRequest(), CancellationToken.None));
        Assert.Equal("MOVIE_DIALOGUE_TAKE_OUTPUT_NOT_READY", approvalException.Code);

        storedFile.Status = StoredFileStatus.Ready;
        await db.SaveChangesAsync();
        var approved = await service.ApproveTakeAsync(userId, takeId, new MovieDialogueTakeApprovalRequest(), CancellationToken.None);
        Assert.NotNull(approved);
        Assert.Equal(MovieDialogueTakeStatuses.Approved, approved!.Takes.Single(item => item.Id == takeId).Status);

        storedFile.Status = StoredFileStatus.Failed;
        await db.SaveChangesAsync();
        var selectionException = await Assert.ThrowsAsync<MovieDialogueValidationException>(() => service.SelectTakeAsync(userId, takeId, CancellationToken.None));
        Assert.Equal("MOVIE_DIALOGUE_TAKE_OUTPUT_NOT_READY", selectionException.Code);

        storedFile.Status = StoredFileStatus.Ready;
        await db.SaveChangesAsync();
        var selected = await service.SelectTakeAsync(userId, takeId, CancellationToken.None);
        Assert.Equal(MovieDialogueTakeStatuses.Selected, selected!.Takes.Single(item => item.Id == takeId).Status);
    }

    [Fact]
    public async Task Speech_profiles_bind_approval_to_the_selected_recording_script_and_cast()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var (user, _, _) = await SeedReadyTakeAsync(db);
        var movie = await db.MovieProjects.SingleAsync();
        var scene = new MovieScene { Id = Guid.NewGuid(), MovieProject = movie, Title = "Door", Sequence = 1 };
        var actor = new MovieCharacter { Id = Guid.NewGuid(), MovieProjectId = movie.Id, Name = "Mara" };
        var shot = new MovieShot { Id = Guid.NewGuid(), Scene = scene, Sequence = 1, DurationSeconds = 5, Description = "Arrival" };
        db.AddRange(actor, shot);
        await db.SaveChangesAsync();
        Task<SpeechReview> Read() => MovieSpeech.ReviewAsync(db, shot, default);
        Assert.Null((await Read()).Error);
        shot.Dialogue = "Mara: Back so soon?";
        Assert.NotNull((await Read()).Error);
        Assert.Null((await Read()).NativeOffer);
        db.Add(new MovieSpeechSettings
        {
            SettingsJson = System.Text.Json.JsonSerializer.Serialize(SpeechPolicy.Default with { NativeLanguages = ["en"] })
        });
        await db.SaveChangesAsync();
        shot.NativeSpeechApproval = (await Read()).NativeOffer;
        Assert.False((await Read()).NativeApproved);
        Assert.Null((await Read()).NativeOffer);
        Assert.NotNull((await Read()).Error);
        shot.Dialogue = "Mara: Already?";
        Assert.False((await Read()).NativeApproved);
        shot.Dialogue = "Mara: Back so soon?";
        actor.CastVoiceId = "eleven:Talia";
        await db.SaveChangesAsync();
        Assert.False((await Read()).NativeApproved);
        Assert.Null((await Read()).NativeOffer);
        shot.Dialogue = "Back so soon?";
        Assert.Null((await Read()).NativeOffer);
        await MovieSpeech.ApplyAsync(db, actor, "ckb", "Sorani", default);
        await Assert.ThrowsAsync<MovieStudioValidationException>(() => MovieSpeech.ApplyAsync(db, actor, "ckb", "Iraqi", default));
        var line = await db.MovieDialogueLines.SingleAsync();
        var take = await db.MovieDialogueTakes.SingleAsync();
        shot.Dialogue = line.Text = "بەڕاستی؟";
        line.MovieClipId = take.MovieClipId = null;
        line.MovieShotId = shot.Id;
        line.MovieCharacterId = actor.Id;
        line.Language = "ckb";
        take.GenerationJob = new GenerationJob
        {
            Id = Guid.NewGuid(), CreatedByUserId = user, WorkspaceId = movie.WorkspaceId, JobType = GenerationJobTypes.MovieDialogueVoiceGenerate,
            Status = GenerationJobStatus.Succeeded,
            InputJson = System.Text.Json.JsonSerializer.Serialize(new MovieDialogueVoiceInput(line.Id, null, movie.Id, actor.Id,
                actor.Name, line.Text, line.Language, 0, 1000, null, take.Id, actor.CastVoiceId, shot.Id, actor.SpeechDialect, MovieSpeech.Script(shot), actor.SpeechLanguage))
        };
        db.GenerationJobs.Add(take.GenerationJob);
        await db.SaveChangesAsync();
        Assert.NotNull((await Read()).Error);
        Assert.Null((await Read()).NativeOffer);
        take.ApprovedAt = take.SelectedAt = DateTime.UtcNow;
        take.Status = MovieDialogueTakeStatuses.Selected;
        line.SelectedTakeId = take.Id;
        await db.SaveChangesAsync();
        var approved = await Read();
        Assert.True(approved.Recorded, approved.Error);
        Assert.NotNull(approved.Revision);
        Assert.Contains(line.Text, approved.Direction);
        movie.Mode = MovieProjectModes.Full;
        shot.Dialogue = "Mara: “بەڕاستی؟” Aram: “بەڵێ.”";
        Assert.Contains("remaining dialogue", (await Read()).Error);
        shot.Dialogue = line.Text;
        take.DurationMilliseconds = 1001;
        await db.SaveChangesAsync();
        Assert.Contains("does not fit", (await Read()).Error);
        take.DurationMilliseconds = 1000;
        actor.SpeechDialect = "Erbil Sorani";
        await db.SaveChangesAsync();
        Assert.NotNull((await Read()).Error);
        actor.SpeechDialect = "Sorani";
        actor.CastVoiceId = "eleven:Jade";
        await db.SaveChangesAsync();
        Assert.NotNull((await Read()).Error);
        actor.CastVoiceId = "eleven:Talia";
        await db.SaveChangesAsync();
        shot.Dialogue += "!";
        Assert.NotNull((await Read()).Error);
    }

    private sealed class SampleHandler(string stock = "eleven:Talia") : HttpMessageHandler
    {
        private int calls;
        public int Calls => calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            if (uri.Host == "api.elevenlabs.io")
            {
                Assert.True(request.Headers.Contains("xi-api-key"));
                Assert.Equal("/v1/shared-voices", uri.AbsolutePath);
                if (uri.Query.Contains("include_custom_rates=false", StringComparison.Ordinal) &&
                    !uri.Query.Contains(MovieCastVoices.Find(stock)!.Voice, StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
                Assert.Contains("search=" + MovieCastVoices.Find(stock)!.Voice, uri.Query);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = System.Net.Http.Json.JsonContent.Create(new { voices = new[] {
                        new { voice_id = "another-talia", preview_url = "https://cdn.elevenlabs.io/wrong.mp3" },
                        new { voice_id = MovieCastVoices.Find(stock)!.Voice, preview_url = "https://storage.googleapis.com/eleven-public-prod/sample.mp3" }
                    } })
                });
            }
            Assert.False(request.Headers.Contains("xi-api-key"));
            Assert.Equal("https://storage.googleapis.com/eleven-public-prod/sample.mp3", uri.AbsoluteUri);
            var content = new ByteArrayContent("ID3sample"u8.ToArray());
            content.Headers.ContentType = new("audio/mpeg");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task Stock_sample_uses_exact_library_id_without_synthesis_or_sending_the_key_to_storage()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        using var handler = new SampleHandler();
        using var client = new HttpClient(handler);
        var config = new Microsoft.Extensions.Configuration.ConfigurationManager { ["ELEVENLABS_API_KEY"] = "offline-fixture" };
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var provider = new ElevenMovieVoice(client, config, Options.Create(new MovieDialogueVoiceOptions { Enabled = true }), db, cache);
        Assert.Null(await provider.SampleAsync("eleven:unknown", default));
        var sample = await provider.SampleAsync("eleven:Talia", default);
        Assert.Equal("ID3sample"u8.ToArray(), sample);
        Assert.Same(sample, await provider.SampleAsync("eleven:Talia", default));
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("https://storage.googleapis.com/unrelated/clip.mp3")]
    [InlineData("http://cdn.elevenlabs.io/sample.mp3")]
    [InlineData("https://cdn.elevenlabs.io.other.example/sample.mp3")]
    [InlineData("https://cdn.elevenlabs.io:444/sample.mp3")]
    public void Stock_sample_rejects_untrusted_urls(string url)
    {
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(new { voice_id = "v", preview_url = url });
        Assert.Empty(ElevenMovieVoice.PreviewUrls(payload, "v"));
    }

    [Fact]
    public async Task Catalog_offers_only_confirmed_optional_samples_and_retains_saved_ids()
    {
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite("Data Source=:memory:").Options);
        using var handler = new SampleHandler("eleven:Bella");
        using var client = new HttpClient(handler);
        var config = new Microsoft.Extensions.Configuration.ConfigurationManager { ["ELEVENLABS_API_KEY"] = "offline-fixture" };
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var provider = new ElevenMovieVoice(client, config, Options.Create(new MovieDialogueVoiceOptions { Enabled = true }), db, cache);
        var options = new[] { MovieCastVoices.Find("eleven:Talia")!, MovieCastVoices.Find("eleven:Bella")!, MovieCastVoices.Find("eleven:Eddie")! };
        var available = await provider.CheckListingsAsync(options, default);
        Assert.Equal("eleven:Bella", Assert.Single(available));
        Assert.NotNull(MovieCastVoices.Find("eleven:Eddie"));
        var calls = handler.Calls;
        Assert.Equal("eleven:Bella", Assert.Single(await provider.CheckListingsAsync(options, default)));
        Assert.Equal(calls, handler.Calls);
    }

    [Fact]
    public void Stock_samples_detect_the_media_and_ignore_non_audio_payloads()
    {
        Assert.Equal("audio/wav", ElevenMovieVoice.SampleType("RIFF1234WAVEfmt "u8));
        Assert.Equal("audio/mpeg", ElevenMovieVoice.SampleType("ID3sample"u8));
        Assert.Equal("audio/mpeg", ElevenMovieVoice.SampleType(new byte[] { 255, 251, 96, 4 }));
        Assert.Null(ElevenMovieVoice.SampleType("RIFF1234WEBP"u8));
        Assert.Null(ElevenMovieVoice.SampleType("<html>invalid</html>"u8));
        Assert.Null(ElevenMovieVoice.SampleType(Array.Empty<byte>()));
    }

    [Fact]
    public void Only_the_selected_voice_can_supply_alternate_library_samples()
    {
        var data = System.Text.Json.JsonSerializer.SerializeToElement(new { voices = new[] {
            new { voice_id = "a", preview_url = "https://cdn.elevenlabs.io/a.mp3", verified_languages = new[] {
                new { preview_url = "https://cdn.elevenlabs.io/wrong.mp3" } } },
            new { voice_id = "b", preview_url = "https://cdn.elevenlabs.io/b.mp3", verified_languages = new[] {
                new { preview_url = "https://untrusted.example/b.wav" },
                new { preview_url = "https://cdn.elevenlabs.io/second.wav" } } }
        } });
        var previews = ElevenMovieVoice.PreviewUrls(data, "b").Select(url => url.AbsolutePath).ToArray();
        Assert.Equal(new[] { "/b.mp3", "/second.wav" }, previews);
    }

    [Fact]
    public void Recurring_cast_choices_have_distinct_voices_and_gender_labels()
    {
        var voices = MovieCastVoices.All.Where(v => v.Provider == "elevenlabs").ToList();
        Assert.True(voices.Count >= 19);
        Assert.Equal(voices.Count, voices.Select(v => v.Voice).Distinct().Count());
        Assert.Equal(voices.Count, voices.Select(v => v.Id).Distinct().Count());
        Assert.All(voices, v => Assert.True(v.Gender is "male" or "female"));
        Assert.Equal("female", MovieCastVoices.Find("eleven:Talia")!.Gender);
        Assert.Equal("male", MovieCastVoices.Find("eleven:Warren")!.Gender);
    }

    private sealed class MockSpeechEndpoint : HttpMessageHandler
    {
        public int Posts { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal("https://api.elevenlabs.io/v1/text-to-dialogue?output_format=pcm_24000", message.RequestUri!.ToString());
            using var json = System.Text.Json.JsonDocument.Parse(await message.Content!.ReadAsStringAsync(ct));
            Assert.Equal("eleven_v4", json.RootElement.GetProperty("model_id").GetString());
            Assert.False(json.RootElement.TryGetProperty("language_code", out _));
            var input = json.RootElement.GetProperty("inputs")[0];
            Assert.Equal("بەڕاستی؟", input.GetProperty("text").GetString());
            Assert.Equal(MovieCastVoices.Find("eleven:Talia")!.Voice, input.GetProperty("voice_id").GetString());
            Posts++;
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[48000]) };
            response.Content.Headers.ContentType = new("audio/pcm");
            return response;
        }
    }

    [Fact]
    public async Task Voice_take_sends_auto_once_and_preserves_original_speed()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var (user, takeId, _) = await SeedReadyTakeAsync(db);
        var line = await db.MovieDialogueLines.SingleAsync();
        var actor = new MovieCharacter { Id = Guid.NewGuid(), Name = "Mara", MovieProjectId = (await db.MovieProjects.SingleAsync()).Id,
            CastVoiceId = "eleven:Talia", SpeechLanguage = "ckb", SpeechDialect = "Sorani" };
        db.Add(actor);
        line.MovieCharacterId = actor.Id;
        line.Language = "ckb";
        line.Text = "بەڕاستی؟";
        await db.SaveChangesAsync();
        using var handler = new MockSpeechEndpoint();
        using var client = new HttpClient(handler);
        var config = new Microsoft.Extensions.Configuration.ConfigurationManager { ["ELEVENLABS_API_KEY"] = "offline-fixture" };
        var provider = new ElevenMovieVoice(client, config, Options.Create(new MovieDialogueVoiceOptions { Enabled = true }), db);
        Assert.Equal(.08m, provider.EstimateCost(1000).AmountUsd);
        var request = new MovieDialogueVoiceProviderRequest(line.Id, line.MovieClipId, actor.Id, actor.Name, line.Text, line.Language,
            0, 1500, null, actor.MovieProjectId, actor.CastVoiceId, null, takeId, user, "Sorani");
        var generated = await provider.GenerateAsync(request);
        Assert.Equal(1000, generated.DurationMilliseconds);
        Assert.Equal(48044, generated.Content.Length);
        await Assert.ThrowsAsync<MovieDialogueVoiceProviderUnavailableException>(() => provider.GenerateAsync(request));
        Assert.Equal(1, handler.Posts);
    }

    [Fact]
    public void Only_catalog_choices_are_available_and_auto_preserves_sorani()
    {
        var policy = SpeechPolicy.Default;
        Assert.True(policy.Valid());
        Assert.True(MovieSpeech.Languages.Count >= 100);
        Assert.True(policy.Allows("ckb","Sorani"));
        Assert.True(policy.Allows("ar","Iraqi"));
        Assert.False(policy.Allows("ja","Iraqi"));
        Assert.False((policy with { DisabledDialects = ["ar:Iraqi"] }).Allows("ar","Iraqi"));
        Assert.False((policy with { NativeLanguages = ["made-up"] }).Valid());
        Assert.Equal("بەڕاستی؟", ElevenMovieVoice.Spoken("بەڕاستی؟","Sorani","eleven:Talia"));
        Assert.Equal("[strong Iraqi accent] باچر؟", ElevenMovieVoice.Spoken("باچر؟","Iraqi","eleven:Talia"));
        Assert.Equal(48044, ElevenMovieVoice.Wave(new byte[48000]).Length);
    }

    private static async Task<(Guid UserId, Guid TakeId, Guid StoredFileId)> SeedReadyTakeAsync(TaslimDbContext db)
    {
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var clipId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var takeId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var storedFileId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = userId, UserName = "dialogue-owner", NormalizedUserName = "DIALOGUE-OWNER", DisplayName = "Dialogue Owner", CreatedAt = now, UpdatedAt = now });
        db.Workspaces.Add(new Workspace { Id = workspaceId, Name = "Dialogue Workspace", Slug = $"dialogue-{Guid.NewGuid():N}", Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Owner });
        db.MovieProjects.Add(new MovieProject
        {
            Id = movieId, WorkspaceId = workspaceId, CreatedByUserId = userId, Title = "Dialogue Movie", Description = "A dialogue test.",
            DurationSeconds = 30, CreatedAt = now, UpdatedAt = now, Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now },
        });
        db.MovieTeamMembers.Add(new MovieTeamMember
        {
            Id = Guid.NewGuid(), MovieProjectId = movieId, UserId = userId, Role = MovieTeamRoles.Producer, IsProjectOwner = true,
            PermissionOverrides =
            [
                new MovieTeamMemberPermission { Id = Guid.NewGuid(), Permission = MoviePermissions.Approve, Granted = true },
                new MovieTeamMemberPermission { Id = Guid.NewGuid(), Permission = MoviePermissions.Edit, Granted = true },
            ],
            CreatedAt = now, UpdatedAt = now,
        });
        db.MovieClips.Add(new MovieClip { Id = clipId, MovieProjectId = movieId, Status = MovieClipStatuses.Ready, CreatedAt = now, UpdatedAt = now });
        db.MovieDialogueLines.Add(new MovieDialogueLine
        {
            Id = lineId, MovieClipId = clipId, Sequence = 1, SpeakerName = "Mara", Language = MovieDialogueLanguages.English,
            Text = "The handoff is ready.", StartMilliseconds = 0, EndMilliseconds = 1_000, Status = MovieDialogueLineStatuses.Ready,
            CreatedByUserId = userId, CreatedAt = now, UpdatedAt = now,
        });
        db.MovieDialogueTakes.Add(new MovieDialogueTake
        {
            Id = takeId, MovieDialogueLineId = lineId, MovieClipId = clipId, AssetId = assetId, StoredFileId = storedFileId,
            VersionNumber = 1, Label = "Take 1", Status = MovieDialogueTakeStatuses.Succeeded, DurationMilliseconds = 1_000, CreatedAt = now, UpdatedAt = now,
        });
        db.StoredFiles.Add(new StoredFile
        {
            Id = storedFileId, WorkspaceId = workspaceId, UserId = userId, OriginalFileName = "dialogue.mp3", StoredFileName = "dialogue.mp3",
            ContentType = "audio/mpeg", Extension = ".mp3", SizeBytes = 14, StorageKey = "dialogue-test", Status = StoredFileStatus.Ready, CreatedAt = now,
        });
        db.Assets.Add(new Asset
        {
            Id = assetId, WorkspaceId = workspaceId, CreatedByUserId = userId, StoredFileId = storedFileId, Name = "Mara dialogue",
            AssetType = AssetTypes.Audio, MimeType = "audio/mpeg", Status = AssetStatus.Active, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return (userId, takeId, storedFileId);
    }
}
