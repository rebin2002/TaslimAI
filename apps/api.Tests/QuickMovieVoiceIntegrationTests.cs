using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Domain;
using Taslim.Api.Assets;
using Taslim.Api.Files;
using Microsoft.Extensions.Options;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class QuickMovieVoiceIntegrationTests
{
    [Fact]
    public void Catalog_keys_round_trip_without_changing_existing_cast_or_owner_settings()
    {
        var stock = MovieCastVoices.All.Where(v => v.Provider == "elevenlabs").ToArray();
        Assert.NotEmpty(stock);
        Assert.Equal(stock.Length, stock.Select(v => v.PublicId).Distinct().Count());
        var names = stock.Select(v => v.Label.Split(" · ")[0]).ToArray();
        Assert.Equal(names.Length, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var v in stock)
        {
            Assert.StartsWith("cast:", v.PublicId);
            Assert.DoesNotContain(v.Id.Split(':')[1], names);
            Assert.Contains(v.Id.Split(':')[1], v.OwnerLabel);
            var saved = new MovieStudioCharacterRequest { Name = "A", CastVoiceId = v.Id };
            var json = JsonSerializer.Serialize(saved);
            Assert.Contains(v.PublicId, json);
            Assert.DoesNotContain(v.Id, json);
            Assert.Equal(v.Id, JsonSerializer.Deserialize<MovieStudioCharacterRequest>(json)!.CastVoiceId);
            Assert.Equal(v.Id, MovieCastVoices.ToStoredId(v.Id));
        }
        Assert.Null(MovieCastVoices.Find(MovieCastVoices.ToStoredId("cast:999")));
        Assert.Equal("private:example", MovieCastVoices.ToPublicId("private:example"));
    }

    [Fact]
    public async Task Customer_catalog_and_samples_use_the_same_public_voice_key()
    {
        using var factory = new Fixture();
        using var client = factory.CreateClient();
        await MovieOperationalFixtures.RegisterAsync(client, "Local filmmaker");
        var catalog = await client.GetFromJsonAsync<JsonElement>("/api/movie-studio/dialogue/voices");
        Assert.True(catalog.GetProperty("scripted").GetBoolean());
        Assert.DoesNotContain("eleven", catalog.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var first = catalog.GetProperty("voices")[0];
        Assert.Equal("Nora · Warm and gentle", first.GetProperty("label").GetString());
        Assert.Equal("female", first.GetProperty("gender").GetString());
        var id = first.GetProperty("id").GetString()!;
        Assert.Equal("cast:01", id);
        var data = await client.GetByteArrayAsync("/api/movie-studio/dialogue/samples/" + Uri.EscapeDataString(id));
        Assert.Equal("ID3sample"u8.ToArray(), data);
        Assert.Equal(0, factory.Fake.Calls);
    }

    [Fact]
    public async Task Repeated_lines_reuse_the_same_cast_and_conflicting_voices_or_overlaps_are_rejected()
    {
        using var factory = new Fixture();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var line = new QuickSpeaker("Mara", "eleven:Talia", "ckb", "Sorani", "بەڕاستی؟", 0, 2000);
        var reply = line with { StartMilliseconds = 2000, EndMilliseconds = 4900, Name = "mara" };
        MovieProject Draft() => new() { Id = Guid.NewGuid(), Mode = MovieProjectModes.Quick, DurationSeconds = 5 };
        var movie = Draft();
        await QuickMovieSpeech.InitializeAsync(db, movie, [line, reply], DateTime.UtcNow, default);
        Assert.Single(movie.Characters);
        Assert.Equal(2, db.MovieDialogueLines.Local.Count);
        await Assert.ThrowsAsync<MovieStudioValidationException>(() => QuickMovieSpeech.InitializeAsync(db, Draft(),
            [line, reply with { Voice = "eleven:Caleb" }], DateTime.UtcNow, default));
        await Assert.ThrowsAsync<MovieStudioValidationException>(() => QuickMovieSpeech.InitializeAsync(db, Draft(),
            [line, reply with { StartMilliseconds = 1999 }], DateTime.UtcNow, default));
    }

    private sealed class Mock : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                var voice = MovieCastVoices.Find("eleven:Talia")!.Voice;
                const string sample = "https://storage.googleapis.com/eleven-public-prod/sample.mp3";
                if (request.RequestUri!.AbsoluteUri == sample)
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent("ID3sample"u8.ToArray()) };
                if (!request.RequestUri.Query.Contains(voice, StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                    voices = new[] { new { voice_id = voice, preview_url = sample } }
                }) };
            }
            Assert.Equal("api.elevenlabs.io",request.RequestUri!.Host);
            Assert.Equal("/v1/text-to-dialogue",request.RequestUri.AbsolutePath);
            var json = await request.Content!.ReadAsStringAsync(ct);
            Assert.Contains("Welcome", json);
            Calls++;
            var content = new ByteArrayContent(new byte[48000]);
            content.Headers.ContentType = new("audio/pcm");
            return new(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class Fixture : MovieOperationalApiFactory
    {
        public readonly Mock Fake = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("ELEVENLABS_API_KEY","test-only");
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MovieDialogueVoiceOptions>(o=>{o.Enabled=true; o.ProviderKey="runway";});
                services.AddHttpClient<ElevenMovieVoice>().ConfigurePrimaryHttpMessageHandler(()=>Fake);
            });
        }
    }

    [Fact]
    public async Task RecordApproveSelectAndReview()
    {
        using var factory = new Fixture();
        using var client = factory.CreateClient();
        var owner=await MovieOperationalFixtures.RegisterAsync(client, "Local filmmaker");
        var response=await MovieOperationalFixtures.PostAsync<MovieStudioProjectResponse>(client,"/api/movie-studio/projects",new {
            workspaceId=owner.PersonalWorkspace.Id, mode="Quick", title="A test",description="A person stands by a sign.",cameraLanguage="Slow dolly in.",
            durationSeconds=5,aspectRatio="16:9",style="cinematic",language="en",
            outputSettings=new {quality="Standard",resolution="720p",audio=false,voiceover=true},
            quickSpeakers=new[]{new QuickSpeaker("Narrator","eleven:Caleb","en",null,"Welcome back.",0,4900)}
        });
        Assert.Equal("Slow dolly in.", response.Project.Guide.CameraLanguage);
        var shot=response.Project.Scenes.Single().Shots.Single();
        var line=(await client.GetFromJsonAsync<MovieDialogueLineDto[]>($"/api/movie-studio/shots/{shot.Id}/dialogue"))!.Single();
        var path=$"/api/movie-studio/dialogue/{line.Id}";
        var quote=await client.GetFromJsonAsync<JsonElement>(path+"/quote");
        var reopened = await client.GetFromJsonAsync<JsonElement>($"/api/movie-studio/projects/{response.Project.Id}");
        Assert.Equal("cast:06", reopened.GetProperty("characters")[0].GetProperty("castVoiceId").GetString());
        Assert.Equal("cast:06", quote.GetProperty("castVoiceId").GetString());
        var queued=await MovieOperationalFixtures.SendWithCsrfAsync(client,HttpMethod.Post,path+"/takes",new {
          maximumEstimatedUsd=quote.GetProperty("estimatedUsd").GetDecimal(),expectedCastVoiceId=quote.GetProperty("castVoiceId").GetString()
        },idempotencyKey:Guid.NewGuid().ToString());
        Assert.True(queued.IsSuccessStatusCode,await queued.Content.ReadAsStringAsync());
        using var scope=factory.Services.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal("eleven:Caleb", (await db.MovieCharacters.AsNoTracking().SingleAsync()).CastVoiceId);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while(true) {
          var job=await db.GenerationJobs.AsNoTracking().SingleAsync(timeout.Token);
          // The worker commits job success before publishing the take. Like the editor,
          // wait for the take itself to be ready before requesting approval.
          if (job.Status == GenerationJobStatus.Succeeded)
          {
              var status = await db.MovieDialogueTakes.AsNoTracking()
                  .Where(t => t.GenerationJobId == job.Id).Select(t => t.Status).SingleAsync(timeout.Token);
              if (status == MovieDialogueTakeStatuses.Succeeded) break;
              Assert.True(status is MovieDialogueTakeStatuses.Queued or MovieDialogueTakeStatuses.Running, status);
          }
          Assert.True(job.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled),$"{job.ErrorCode} calls {factory.Fake.Calls} estimate {job.EstimatedProviderCostUsd}");
          await Task.Delay(100,timeout.Token);
        }
        Assert.Equal(1,factory.Fake.Calls);
        var take=await db.MovieDialogueTakes.AsNoTracking().SingleAsync();
        var takePath=$"/api/movie-studio/dialogue/takes/{take.Id}";
        var approved=await MovieOperationalFixtures.SendWithCsrfAsync(client,HttpMethod.Post,takePath+"/approval",new{decision="Approved"});
        Assert.True(approved.IsSuccessStatusCode,await approved.Content.ReadAsStringAsync());
        var selected=await MovieOperationalFixtures.SendWithCsrfAsync(client,HttpMethod.Post,takePath+"/select",null);
        Assert.True(selected.IsSuccessStatusCode,await selected.Content.ReadAsStringAsync());
        var review=await QuickMovieSpeech.ReviewAsync(db,response.Project.Id,5,default);
        Assert.True(review.Recorded,review.Error);
        Assert.Single(review.Cues!);
        if (!File.Exists("/usr/bin/ffmpeg")) return;
        var dir = Directory.CreateTempSubdirectory("quick-voice-publish-");
        try
        {
            var picture = Path.Combine(dir.FullName, "silent.mp4");
            var config = Options.Create(new MovieFinalAssemblyOptions());
            var ff = new FfmpegMovieFinalAssemblyExecutor(config);
            await ff.RunFfmpegAsync(["-loglevel","error","-f","lavfi","-i","color=size=128x96:duration=5","-c:v","mpeg4",picture],default);
            var video = new MovieVideoProviderOutput("video/mp4", "silent.mp4", new FileInfo(picture).Length,
                _ => Task.FromResult<Stream>(File.OpenRead(picture)), 5, null, null, null, null, null, null);
            foreach (var sound in new[] { "room", "wind", "rain", "street" })
            {
                var output = Path.Combine(dir.FullName, sound + ".mp4");
                await ff.RunFfmpegAsync(MovieDialogueDub.Build(picture, false, 5, [], new Dictionary<Guid,string>(),
                    output, sound), default);
                Assert.True(new FileInfo(output).Length > new FileInfo(picture).Length);
            }
            var movie = await db.MovieProjects.SingleAsync(x => x.Id == response.Project.Id);
            var reference = await MovieVoiceTiming.ReferenceAsync(movie.CreatedByUserId, movie, 5, review.Cues!,
                scope.ServiceProvider.GetRequiredService<IAssetService>(),
                scope.ServiceProvider.GetRequiredService<IFileStorageService>(), config.Value, default);
            Assert.True(reference.AsSpan().StartsWith("RIFF"u8));
            Assert.InRange(reference.Length, 5 * 48000 + 44, 5 * 48000 + 128);
            var final = await QuickMovieSpeech.MixAsync(video, review.Cues!, movie,
                scope.ServiceProvider.GetRequiredService<IAssetService>(),
                scope.ServiceProvider.GetRequiredService<IFileStorageService>(), config.Value, 10485760, default);
            byte[] expected;
            await using (var validation = await final.OpenReadAsync(default))
            {
                using var copy = new MemoryStream();
                await validation.CopyToAsync(copy);
                expected = copy.ToArray();
            }
            await using var upload = await final.OpenReadAsync(default);
            Assert.Equal(final.SizeBytes, expected.LongLength);
            Assert.NotEmpty(expected);
            using var uploaded = new MemoryStream();
            await upload.CopyToAsync(uploaded);
            Assert.Equal(expected, uploaded.ToArray());
        }
        finally { dir.Delete(true); }
    }
}
