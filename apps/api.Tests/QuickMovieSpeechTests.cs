using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class QuickMovieSpeechTests
{
    [Fact]
    public async Task Saving_quick_dialogue_persists_one_track_and_requires_recordings_without_rendering()
    {
        using var factory = new MovieOperationalApiFactory();
        using var client = factory.CreateClient();
        var owner = await MovieOperationalFixtures.RegisterAsync(client, "Quick producer");
        var response = await MovieOperationalFixtures.PostAsync<MovieStudioProjectResponse>(client, "/api/movie-studio/projects", new
        {
            workspaceId = owner.PersonalWorkspace.Id, mode = "Quick", title = "A night out",
            description = "Two friends meet by a bridge.", durationSeconds = 10, aspectRatio = "16:9",
            style = "cinematic", language = "en",
            outputSettings = new { quality = "Standard", resolution = "720p", audio = false, voiceover = true },
            quickSpeakers = new[] {
                new QuickSpeaker("First", "eleven:Talia", "en", null, "Hello!", 0, 4000),
                new QuickSpeaker("Second", "eleven:Caleb", "ar", null, "مرحبا", 4500, 9500) }
        });
        Assert.Null(response.Job);
        Assert.True(response.Project.OutputSettings?.Voiceover);
        var shot = Assert.Single(Assert.Single(response.Project.Scenes).Shots);
        Assert.Equal(10, shot.DurationSeconds);
        Assert.Equal(2, response.Project.Characters.Count);
        var lines = await client.GetFromJsonAsync<MovieDialogueLineDto[]>($"/api/movie-studio/shots/{shot.Id}/dialogue");
        Assert.Equal(2, lines!.Length);
        Assert.Equal("مرحبا", lines[1].Text);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var review = await QuickMovieSpeech.ReviewAsync(db, response.Project.Id, 10, default);
        Assert.False(review.Recorded);
        Assert.NotNull(review.Error);
        Assert.Empty(db.MovieDialogueTakes);
        Assert.Empty(db.MovieClips);
        var project = db.MovieProjects.Single(x => x.Id == response.Project.Id);
        await Assert.ThrowsAsync<MovieStudioValidationException>(() => QuickMovieSpeech.InitializeAsync(db, project,
            [new("Person","eleven:Talia","en",null,"Too late",0,10001)], DateTime.UtcNow, default));
        await Assert.ThrowsAsync<MovieStudioValidationException>(() => QuickMovieSpeech.InitializeAsync(db, project,
            [new("Person","unknown","en",null,"No voice",0,3000)], DateTime.UtcNow, default));
    }

    [Fact]
    public async Task Dubbing_preserves_frames_and_places_audio_at_approved_time()
    {
        if (!File.Exists("/usr/bin/ffmpeg")) return;
        var dir = Directory.CreateTempSubdirectory("quick-speech-test-");
        try
        {
            var picture = Path.Combine(dir.FullName, "silent.mp4");
            var sound = Path.Combine(dir.FullName, "test.wav");
            var output = Path.Combine(dir.FullName, "mix.mp4");
            var ff = new FfmpegMovieFinalAssemblyExecutor(Options.Create(new MovieFinalAssemblyOptions()));
            await ff.RunFfmpegAsync(["-loglevel","error","-f","lavfi","-i","color=size=128x96:duration=4","-c:v","mpeg4",picture],default);
            await ff.RunFfmpegAsync(["-loglevel","error","-f","lavfi","-i","sine=frequency=600:duration=1",sound],default);
            var asset = Guid.NewGuid();
            var args = MovieDialogueDub.Build(picture, false, 4, [new(Guid.NewGuid(),asset,1000,2000)],
                new Dictionary<Guid,string>{{asset,sound}}, output);
            await ff.RunFfmpegAsync(args, default);
            var pcm = Path.Combine(dir.FullName, "audio.raw");
            await ff.RunFfmpegAsync(["-loglevel","error","-i",output,"-map","0:a:0","-ar","8000","-ac","1","-f","s16le",pcm],default);
            var bytes = await File.ReadAllBytesAsync(pcm);
            Assert.InRange(bytes.Length, 63800, 65000);
            Assert.DoesNotContain(bytes[0..14000], b => b != 0);
            Assert.Contains(bytes[18000..30000], b => b != 0);
            Assert.DoesNotContain(bytes[36000..60000], b => b != 0);
            var chase = Path.Combine(dir.FullName, "chase.mp4");
            await ff.RunFfmpegAsync(MovieDialogueDub.Build(picture, true, 4, [new(Guid.NewGuid(),asset,1000,2000)],
                new Dictionary<Guid,string>{{asset,sound}}, chase, "action"), default);
            await ff.RunFfmpegAsync(["-y","-loglevel","error","-i",chase,"-map","0:a:0","-ar","8000","-ac","1","-f","s16le",pcm],default);
            bytes = await File.ReadAllBytesAsync(pcm);
            Assert.InRange(bytes.Length, 63800, 65000);
            // Verify the approved 600 Hz signal stays inside the cue, above the ducked bed.
            double Level(int start) => Math.Abs(Enumerable.Range(start,4000).Average(i =>
                BitConverter.ToInt16(bytes, i * 2) * Math.Sin(2 * Math.PI * 600 * i / 8000)));
            Assert.True(Level(9000) > 500);
            Assert.True(Level(9000) > 10 * Level(2000));
            Assert.True(Level(9000) > 10 * Level(22000));
            Assert.Contains(bytes[2000..14000], b => b != 0);
            Assert.Contains(bytes[46000..60000], b => b != 0);
        }
        finally { dir.Delete(true); }
    }
}
