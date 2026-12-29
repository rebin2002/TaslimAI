using Microsoft.Extensions.Options;
using Taslim.Api.Movies;
using Xunit;
using Runner = Taslim.Api.Music.FfmpegMusicReferenceVideoAudioProcessor;

namespace Taslim.Api.Tests;

public class MovieVideoToolsTests
{
    [Fact]
    public void Reframe_constrains_filter_arguments_and_keeps_even_pixel_boundaries()
    {
        var source = new ClipFacts(1280, 720, 10, 24, true, null);
        Assert.Equal("crop=720:720:560:0,setsar=1", MovieVideoTools.Crop(source, "1:1", 100));
        Assert.Equal("crop=396:704:442:8,setsar=1",
            MovieVideoTools.Crop(source, "9:16", 50));
        Assert.Throws<InvalidDataException>(() => MovieVideoTools.Crop(source, "1:1,invalid", 0));
        Assert.Throws<InvalidDataException>(() => MovieVideoTools.Crop(source, "1:1", 101));
    }

    private static async Task Fixture(MovieVideoTools tools)
    {
        var (code, _) = await Runner.RunAsync("ffmpeg", ["-v","error","-f","lavfi","-i","testsrc2=size=320x180:rate=24",
            "-f","lavfi","-i","sine=frequency=400","-t","1","-c:v","libx264","-threads","1","-c:a","aac",tools.Source],
            Runner.StandardOutputMode.Discard, null, 1024, TimeSpan.FromSeconds(10), default);
        Assert.Equal(0, code);
    }

    [Theory]
    [InlineData("reframe", "1:1")]
    [InlineData("fps", "60")]
    [InlineData("upscale", "1080")]
    [InlineData("upscale", "2160")]
    [InlineData("hdr", "hlg")]
    [InlineData("remove", "green")]
    [InlineData("edit", "")]
    [InlineData("extend", "")]
    public async Task Uses_real_media_without_overwriting_the_input(string tool, string setting)
    {
        if (!File.Exists("/usr/bin/ffmpeg") || !File.Exists("/usr/bin/ffprobe")) return;
        using var tools = new MovieVideoTools(Options.Create(new MovieFinalAssemblyOptions()));
        await Fixture(tools);
        var facts = await tools.Probe(tools.Source, default);
        var before = await File.ReadAllBytesAsync(tools.Source);
        Assert.True(facts.Audio);
        if (tool is "edit" or "extend")
        {
            await tools.SilentReference(default);
            Assert.False((await tools.Probe(tools.Picture, default)).Audio);
            await tools.Compose(tool == "extend", default);
        }
        else await tools.Transform(facts, tool, setting, 50, default);
        Assert.Equal(before, await File.ReadAllBytesAsync(tools.Source));
        if (tool == "remove")
        {
            var (code, details) = await Runner.RunAsync("ffprobe", ["-v", "error", "-show_streams", tools.Output(true)],
                Runner.StandardOutputMode.CaptureText, null, 65536, TimeSpan.FromSeconds(5), default);
            Assert.Equal(0, code);
            Assert.Contains("alpha_mode=1", details.ToLowerInvariant());
            Assert.Contains("codec_type=audio", details);
            return;
        }
        var output = await tools.Probe(tools.Output(), default, true);
        Assert.True(output.Audio);
        Assert.InRange(output.Seconds, tool == "extend" ? 1.9m : .9m, tool == "extend" ? 2.1m : 1.1m);
        if (tool == "hdr") Assert.Equal("arib-std-b67", output.Transfer);
        if (tool == "fps") Assert.Equal(60, output.Fps, 1);
        if (tool == "upscale") Assert.Equal(int.Parse(setting, System.Globalization.CultureInfo.InvariantCulture), output.Height);
        if (tool == "reframe") Assert.Equal(output.Width, output.Height);
    }
}
