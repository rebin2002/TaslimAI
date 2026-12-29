using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Domain;
using Taslim.Api.Benchmarking;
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

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public async Task RecordApproveSelectAndReview(int seconds)
    {
        using var factory = new Fixture();
        using var client = factory.CreateClient();
        var owner=await MovieOperationalFixtures.RegisterAsync(client, "Local filmmaker");
        var response=await MovieOperationalFixtures.PostAsync<MovieStudioProjectResponse>(client,"/api/movie-studio/projects",new {
            workspaceId=owner.PersonalWorkspace.Id, mode="Quick", title="A test",description="A person stands by a sign.",cameraLanguage="Slow dolly in.",
            durationSeconds=seconds,aspectRatio="16:9",style="cinematic",language="en",
            outputSettings=new {quality="Standard",resolution="720p",audio=false,voiceover=true},
            quickSpeakers=new[]{new QuickSpeaker("Narrator","eleven:Caleb","en",null,"Welcome back.",0,4900)}
        });
        Assert.Equal("Slow dolly in.", response.Project.Guide.CameraLanguage);
        var shot=response.Project.Scenes.Single().Shots.Single();
        var line=(await client.GetFromJsonAsync<MovieDialogueLineDto[]>($"/api/movie-studio/shots/{shot.Id}/dialogue"))!.Single();
        var path=$"/api/movie-studio/dialogue/{line.Id}";
        var quote=await client.GetFromJsonAsync<JsonElement>(path+"/quote");
        Assert.Equal("eleven:Caleb",quote.GetProperty("castVoiceId").GetString());
        var queued=await MovieOperationalFixtures.SendWithCsrfAsync(client,HttpMethod.Post,path+"/takes",new {
          maximumEstimatedUsd=quote.GetProperty("estimatedUsd").GetDecimal(),expectedCastVoiceId="eleven:Caleb"
        },idempotencyKey:Guid.NewGuid().ToString());
        Assert.True(queued.IsSuccessStatusCode,await queued.Content.ReadAsStringAsync());
        using var scope=factory.Services.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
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
        var review=await QuickMovieSpeech.ReviewAsync(db,response.Project.Id,seconds,default);
        Assert.True(review.Recorded,review.Error);
        Assert.Single(review.Cues!);
        if (!File.Exists("/usr/bin/ffmpeg")) return;
        var dir = Directory.CreateTempSubdirectory("quick-voice-publish-");
        try
        {
            var picture = Path.Combine(dir.FullName, "silent.mp4");
            var config = Options.Create(new MovieFinalAssemblyOptions());
            var ff = new FfmpegMovieFinalAssemblyExecutor(config);
            await ff.RunFfmpegAsync(["-loglevel","error","-f","lavfi","-i",$"color=size=128x96:duration={seconds}","-c:v","mpeg4",picture],default);
            if (seconds == 10)
            {
                var comparison = scope.ServiceProvider.GetRequiredService<ActionComparison>();
                var actor = (await db.MovieProjects.SingleAsync(x => x.Id == response.Project.Id)).CreatedByUserId;
                Assert.Empty(await comparison.Options(Guid.NewGuid(),default));
                Assert.Single(await comparison.Options(actor,default));
                var input = new TestVideoInput("Running",10,"16:9",false,["magi-2"],Action:new(response.Project.Id,review.Revision!));
                Assert.Null(await comparison.Prepare(Guid.NewGuid(),input,true,default));
                Assert.Null(await comparison.Prepare(actor,input with { Action = new(response.Project.Id,new string('A',64)) },true,default));
                var prepared = await comparison.Prepare(actor,input,true,default);
                Assert.NotNull(prepared);
                Assert.Contains("Welcome back.",prepared.Value.Input.Prompt);
                Assert.InRange(prepared.Value.Voice!.Length,480044,480128);
                var files = scope.ServiceProvider.GetRequiredService<IFileStorageService>();
                var id = Guid.NewGuid();
                await using var wav = new MemoryStream(prepared.Value.Voice);
                await using var source = File.OpenRead(picture);
                await files.StoreAsync(ModelTestLedger.VoicePath(id),wav,default);
                await files.StoreAsync(ModelTestLedger.PathFor(id),source,default);
                Assert.Equal("original",await comparison.Mix(id,new FileInfo(picture).Length,default));
                Assert.True(await files.ExistsAsync(ActionComparison.Output(id),default));
                Assert.True(await files.ExistsAsync(ModelTestLedger.PathFor(id),default));
                Assert.Equal(1,factory.Fake.Calls);
                return;
            }
            var video = new MovieVideoProviderOutput("video/mp4", "silent.mp4", new FileInfo(picture).Length,
                _ => Task.FromResult<Stream>(File.OpenRead(picture)), 5, null, null, null, null, null, null);
            foreach (var sound in new[] { "room", "wind", "rain", "street", "action" })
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
            await using var stream = await final.OpenReadAsync(default);
            Assert.Equal(final.SizeBytes, stream.Length);
            Assert.True(stream.Length > 0);
        }
        finally { dir.Delete(true); }
    }
}
