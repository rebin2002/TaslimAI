using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Taslim.Api.Movies;
using Xunit;

namespace Taslim.Api.Tests;

public class MovieLayerMixTests
{
    [Theory]
    [InlineData("Woman runs and slams the door.", "step,door")]
    [InlineData("يمشي ثم يغلق الباب", "step,door")]
    [InlineData("هەنگاو دەنێت و دەرگاکە دادەخات", "step,door")]
    [InlineData("脚步和金属", "step,metal")]
    [InlineData("A man says “The bottle dropped.”", "motion")]
    public void Reads_action_material_from_directions_only(string text, string expected) =>
        Assert.Equal(expected, MovieActionAudio.Classify(text));

    // Two brief displacements. The second is in the lower frame and can
    // trigger steps. The first is high enough that it cannot be a footfall.
    static byte[] Frames(int delay = 0)
    {
        var raw = new byte[100*128*80];
        for (int i = 0; i < 100; i++)
        {
            var top = i >= 25+delay ? 60 : 15;
            var left = i >= 25+delay ? 77 : 20;
            if (i < 12+delay) continue;
            for (int y=top; y<top+12; y++) Array.Fill(raw,(byte)230,i*128*80+y*128+left,14);
        }
        return raw;
    }

    [Fact]
    public void Hits_move_with_the_picture_and_ignore_cuts_pans_and_still_frames()
    {
        foreach (var delay in new[] { 0, 8, 32 })
        {
            var hits = MovieActionAudio.Detect(new MemoryStream(Frames(delay)), "step", default);
            Assert.InRange(Assert.Single(hits).Frame,25+delay,26+delay);
        }
        var cut = new byte[30*128*80];
        Array.Fill(cut,(byte)220,15*128*80,15*128*80);
        Assert.Empty(MovieActionAudio.Detect(new MemoryStream(cut),"door",default));
        var pan = new byte[30*128*80];
        for (int i=0;i<30;i++)
            for (int j=0;j<128*80;j++) pan[i*128*80+j]=(byte)(((j%128 + i)/10)%2*220);
        Assert.Empty(MovieActionAudio.Detect(new MemoryStream(pan),"step",default));
    }

    [Fact]
    public void Full_project_layers_and_render_provenance_keep_legacy_defaults_separate()
    {
        var movie = new MovieProject { Mode = MovieProjectModes.Full };
        var shot = new MovieShot { Description = "Woman runs." };
        Assert.Null(MovieLayerMix.ForShot(movie,shot));
        movie.OutputSettingsJson = JsonSerializer.Serialize(new MovieOutputSettings("720p","Standard",false));
        Assert.Null(MovieLayerMix.ForShot(movie,shot));
        movie.OutputSettingsJson = JsonSerializer.Serialize(new MovieOutputSettings("720p","Standard",false,true,"street",true,true));
        var mix = MovieLayerMix.ForShot(movie, shot);
        Assert.Equal(new MovieLayerMix(true,"street","step"),mix);
        Assert.Equal(mix,MovieLayerMix.Rendered(JsonSerializer.Serialize(new { movieSoundLayers = mix })));
    }

    [Fact]
    public async Task All_eight_combinations_survive_mux_and_reassembly_without_original_audio_or_doubled_voice()
    {
        if (!File.Exists("/usr/bin/ffmpeg")) return;
        var ff = new FfmpegMovieFinalAssemblyExecutor(Options.Create(new MovieFinalAssemblyOptions { Enabled=true }));
        var folder = Directory.CreateTempSubdirectory("movie-layers-");
        string PathFor(string name) => Path.Combine(folder.FullName,name);
        Task Run(params string[] arguments) => ff.RunFfmpegAsync(arguments,default);
        async Task<short[]> Read(string file)
        {
            var raw = PathFor("track.pcm");
            await Run("-v","error","-y","-i",file,"-vn","-ar","24000","-ac","1","-f","s16le",raw);
            return MemoryMarshal.Cast<byte,short>(await File.ReadAllBytesAsync(raw)).ToArray();
        }
        static double Rms(short[] samples, int startMs, int lengthMs) =>
            Math.Sqrt(samples.Skip(startMs*24).Take(lengthMs*24).Average(x => (double)x*x));
        try
        {
            var picture = PathFor("input.mp4");
            await File.WriteAllBytesAsync(PathFor("frames"),Frames());
            await Run("-v","error","-f","rawvideo","-video_size","128x80","-pixel_format","gray","-framerate","25",
                "-i",PathFor("frames"),"-f","lavfi","-i","sine=f=350:d=4","-c:v","mpeg4","-c:a","aac",picture);
            var wav = PathFor("spoken.wav");
            await Run("-v","error","-f","lavfi","-i","sine=f=811:d=0.65:r=24000",wav);
            var action = await MovieActionAudio.RenderAsync(ff,picture,4,"step",folder.FullName,default);
            var audio = Guid.NewGuid();
            var asset = Guid.NewGuid();
            var cue = new MovieAssemblyDialogueCue(Guid.NewGuid(),audio,2000,2900);
            var paths = new Dictionary<Guid,string> { [audio]=wav, [asset]=picture };
            for (int mask = 0; mask < 8; mask++)
            {
                var voice = (mask&1)>0;
                var effects = (mask&2)>0;
                var room = (mask&4)>0;
                var path = PathFor($"quick{mask}.mp4");
                await ff.RunFfmpegAsync(MovieDialogueDub.Build(picture,false,4,voice?[cue]:[],paths,path,
                    room?"room":null,effects?action:null),default);
                if (mask==0)
                {
                    await Run("-v","error","-i",path,"-map","0:a?","-c","copy","-map","0:v","-f","null","-");
                    Assert.Contains("-an", MovieDialogueDub.Build(picture,false,4,[],paths,path));
                    continue;
                }
                var pcm = await Read(path);
                Assert.Equal(voice,Rms(pcm,2110,400)>1200);
                Assert.Equal(effects,Rms(pcm,1030,55)>160);
                Assert.Equal(room,Rms(pcm,3250,500)>10);
            }
            // Assemble a trimmed all-on take, a muted take and an effects-only take.
            // All three source pictures already include audio.
            paths[asset] = PathFor("quick7.mp4");
            MovieAssemblyTimelineItem Item(int index,MovieLayerMix mix) => new(Guid.NewGuid(),asset,index,.25m,3.25m,null)
                { Sound=mix,Dialogue=mix.Voices?[cue]:null };
            var input = new MovieFinalAssemblyInput("test",Guid.NewGuid(),Guid.NewGuid(),"test",new("test",128,80),
                [Item(0,new(true,"room","step")),Item(1,new(false,null,null)),Item(2,new(false,null,"step"))],
                [],new("none",null,null),"test","test",9);
            var result = await ff.ExecuteAsync(new(input, paths),new Progress<int>(),default);
            var master = PathFor("master.mp4");
            await using (var from = await result.OpenReadAsync(default))
            await using (var to = File.Create(master)) await from.CopyToAsync(to);
            var final = await Read(master);
            Assert.InRange(Rms(final,1890,360),1600,3700);
            Assert.True(Rms(final,780,64)>140);
            Assert.True(Rms(final,2680,200)>10);
            Assert.True(Rms(final,3110,2700)<3);
            Assert.True(Rms(final,6770,97)>140);
            Assert.True(Rms(final,7800,600)<3);
        }
        finally { folder.Delete(true); }
    }
}
