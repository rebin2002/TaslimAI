using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Runner = Taslim.Api.Music.FfmpegMusicReferenceVideoAudioProcessor;

namespace Taslim.Api.Movies;

// Per-operation private staging. Do not accept paths, filter expressions, codecs or URLs from a client.
internal sealed record ClipFacts(int Width, int Height, decimal Seconds, double Fps, bool Audio, string? Transfer)
{
    public int Short => Math.Min(Width, Height);
    public bool Wide => Width >= Height;
    public bool Widescreen => Math.Max(Width, Height) * 9 == Short * 16;
}

internal sealed class MovieVideoTools(IOptions<MovieFinalAssemblyOptions> options) : IDisposable
{
    public const int InputLimit = 24 * 1024 * 1024;
    public const int OutputLimit = 64 * 1024 * 1024;
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taslim-video-");
    public string Source => Path.Combine(folder.FullName, "source.mp4");
    public string Picture => Path.Combine(folder.FullName, "picture.mp4");
    public string Output(bool alpha = false) => Path.Combine(folder.FullName, alpha ? "result.webm" : "result.mp4");
    public void Dispose() => folder.Delete(true);

    private static readonly string[] InputOptions = ["-max_alloc","134217728","-protocol_whitelist","file",
        "-f","mov","-enable_drefs","0","-use_absolute_path","0","-threads","2"];
    private static readonly string[] Avc = ["-c:v","libx264","-pix_fmt","yuv420p","-threads","2",
        "-preset","veryfast","-crf","18","-maxrate","14M","-bufsize","14M"];
    private static readonly string[] Aac = ["-c:a", "aac", "-b:a", "192k"];

    internal async Task<ClipFacts> Stage(IFormFile clip, CancellationToken ct)
    {
        if (clip.Length is <= 12 or > InputLimit) throw new InvalidDataException();
        await using (var file = File.Create(Source)) await clip.CopyToAsync(file, ct);
        return await Probe(Source, ct);
    }

    internal async Task<ClipFacts> Probe(string file, CancellationToken ct, bool result = false)
    {
        var (code, json) = await Runner.RunAsync(options.Value.FfprobePath,
            ["-v","error",..InputOptions,"-show_entries",
                "stream=codec_type,codec_name,width,height,duration,color_transfer,avg_frame_rate:stream_side_data=rotation:format=duration",
                "-of","json",file], Runner.StandardOutputMode.CaptureText, null, 65536, TimeSpan.FromSeconds(5), ct);
        if (code != 0) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(json);
        var tracks = doc.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var videos = tracks.Where(t => t.GetProperty("codec_type").GetString() == "video").ToArray();
        if (videos.Length != 1 || tracks.Length > 4) throw new InvalidDataException();
        var v = videos[0];
        if (v.GetProperty("codec_name").GetString() is not ("h264" or "hevc" or "av1" or "vp9"))
            throw new InvalidDataException();
        var w = v.GetProperty("width").GetInt32();
        var h = v.GetProperty("height").GetInt32();
        if (v.TryGetProperty("side_data_list", out var data) &&
            data.EnumerateArray().Any(x => x.TryGetProperty("rotation", out var angle) && Math.Abs(angle.GetInt32() % 180) == 90))
            (w, h) = (h, w);
        var rate = v.GetProperty("avg_frame_rate").GetString()!.Split('/');
        var seconds = decimal.Parse(v.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        var container = decimal.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        if (rate.Length != 2 || !int.TryParse(rate[0], out var n) || !int.TryParse(rate[1], out var d) ||
            d <= 0 || n / (double)d is < 1 or > 61 || seconds < .25m || seconds > (result ? 62 : 30.05m) ||
            Math.Abs(seconds - container) > .5m || w < 64 || h < 64 || w % 2 != 0 || h % 2 != 0 ||
            Math.Max(w, h) > (result ? 3840 : 1920) || Math.Min(w, h) > (result ? 2160 : 1080))
            throw new InvalidDataException();
        return new(w, h, seconds, n / (double)d, tracks.Any(t => t.GetProperty("codec_type").GetString() == "audio"),
            v.TryGetProperty("color_transfer", out var transfer) ? transfer.GetString() : null);
    }

    internal async Task ValidateMatte(string file, CancellationToken ct)
    {
        var (code, json) = await Runner.RunAsync(options.Value.FfprobePath,
            ["-v","error","-max_alloc","134217728","-protocol_whitelist","file","-f","matroska",
             "-select_streams","v:0","-show_entries","stream=codec_name,width,height:stream_tags=alpha_mode",
             "-of","json",file], Runner.StandardOutputMode.CaptureText, null, 65536, TimeSpan.FromSeconds(5), ct);
        if (code != 0) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(json);
        var streams = doc.RootElement.GetProperty("streams");
        if (streams.GetArrayLength() != 1 || streams[0].GetProperty("codec_name").GetString() is not ("vp8" or "vp9") ||
            !streams[0].TryGetProperty("tags", out var tags) ||
            !tags.EnumerateObject().Any(tag => tag.Name.Equals("alpha_mode", StringComparison.OrdinalIgnoreCase) && tag.Value.GetString() == "1"))
            throw new InvalidDataException();
    }

    private async Task Render(string[] args, string output, CancellationToken ct)
    {
        var (code, _) = await Runner.RunAsync(options.Value.FfmpegPath,
            ["-nostdin","-v","error","-xerror","-filter_threads","2","-filter_complex_threads","2",
             ..InputOptions,"-i",Source,..args,"-map_metadata","-1","-map_chapters","-1","-sn","-dn",
             "-fs",OutputLimit.ToString(CultureInfo.InvariantCulture),output],
            Runner.StandardOutputMode.Discard, null, 65536, TimeSpan.FromSeconds(90), ct);
        if (code != 0 || new FileInfo(output).Length is < 256 or >= OutputLimit) throw new InvalidDataException();
    }

    internal static string Crop(ClipFacts facts, string ratio, int offset)
    {
        var (p, q) = ratio switch
        {
            "16:9" => (16, 9),
            "9:16" => (9, 16),
            "4:5" => (4, 5),
            "1:1" => (1, 1),
            "4:3" => (4, 3),
            _ => throw new InvalidDataException()
        };
        var unit = Math.Min(facts.Width / p, facts.Height / q) / 2 * 2;
        if (unit < 2 || offset is < 0 or > 100) throw new InvalidDataException();
        int x = (facts.Width - unit * p) * offset / 200 * 2, y = (facts.Height - unit * q) * offset / 200 * 2;
        return $"crop={unit * p}:{unit * q}:{x}:{y},setsar=1";
    }

    internal async Task<string> Transform(ClipFacts facts, string tool, string value, int offset, CancellationToken ct)
    {
        if (facts.Transfer is "smpte2084" or "arib-std-b67") throw new InvalidDataException();
        string filter;
        var codec = Avc;
        var audio = Aac;
        switch (tool)
        {
            case "reframe": filter = Crop(facts, value, offset); break;
            case "upscale" when value is "1080" or "2160":
                int target = value == "2160" ? 2160 : 1080;
                if (facts.Short >= target || Math.Max(facts.Width, facts.Height) * target > facts.Short * 3840)
                    throw new InvalidDataException();
                var size = facts.Wide ? $"-2:{target}" : $"{target}:-2";
                filter = $"scale={size}:flags=lanczos,unsharp=5:5:0.4:3:3:0,setsar=1";
                break;
            case "fps" when value is "30" or "48" or "60":
                if (facts.Fps >= int.Parse(value, CultureInfo.InvariantCulture)) throw new InvalidDataException();
                // Scene-aware interpolation, with no change to playback speed.
                filter = $"framerate=fps={value}:flags=scd";
                break;
            case "hdr" when value == "hlg":
                // Inverse Rec.709 transfer, transform primaries in linear light, encode as 10-bit HLG.
                filter = "zscale=pin=709:tin=709:min=709:p=709:t=linear:m=gbr:npl=203,format=gbrpf32le," +
                    "zscale=p=2020:t=arib-std-b67:m=2020_ncl:r=limited:npl=203,format=yuv420p10le";
                codec = ["-c:v","libx265","-tag:v","hvc1","-preset","ultrafast","-x265-params",
                    "pools=2:frame-threads=2:log-level=error","-color_primaries","bt2020",
                    "-colorspace","bt2020nc","-color_trc","arib-std-b67","-crf","18"];
                break;
            case "remove" when value is "green" or "blue":
                var color = value == "green" ? "00ff00" : "0000ff";
                filter = $"format=yuva420p,chromakey=0x{color}:0.18:0.07";
                codec = ["-c:v","libvpx-vp9","-pix_fmt","yuva420p","-threads","2","-auto-alt-ref","0",
                    "-deadline","realtime","-cpu-used","6","-crf","23","-b:v","0"];
                audio = ["-c:a", "libopus"];
                break;
            default: throw new InvalidDataException();
        }
        string file = Output(tool == "remove");
        await Render(["-map", "0:v:0", "-map", "0:a:0?", "-vf", filter, .. codec, .. audio, "-t", "30.1"], file, ct);
        if (tool == "remove") await ValidateMatte(file, ct);
        else
        {
            var check = await Probe(file, ct, true);
            if (Math.Abs(check.Seconds - facts.Seconds) > .2m || check.Audio != facts.Audio ||
                tool == "hdr" && check.Transfer != "arib-std-b67" ||
                tool == "fps" && Math.Abs(check.Fps - int.Parse(value, CultureInfo.InvariantCulture)) > .2)
                throw new InvalidDataException();
        }
        return file;
    }

    // Keep the approved mix private. Only normalized, silent pictures go to a supplier.
    internal async Task SilentReference(CancellationToken ct) =>
        await Render(["-map", "0:v:0", "-an", "-vf", "setsar=1", .. Avc, "-t", "30", "-movflags", "+faststart"], Picture, ct);

    internal async Task Compose(bool extend, CancellationToken ct)
    {
        var original = await Probe(Source, ct);
        var newClip = await Probe(Picture, ct);
        if (!original.Widescreen || !newClip.Widescreen || original.Wide != newClip.Wide ||
            (!extend && Math.Abs(original.Seconds - newClip.Seconds) > .5m)) throw new InvalidDataException();
        string[] args = ["-map", "1:v:0", "-c:v", "copy"];
        if (extend)
        {
            // Match the reference to the new picture. Keep the soundtrack only on the original section.
            var fit = $"scale={newClip.Width}:{newClip.Height},setsar=1,fps=24,setpts=PTS-STARTPTS";
            args = ["-filter_complex", $"[0:v]{fit}[a];[1:v]{fit}[b];[a][b]concat=n=2:v=1:a=0[v]", "-map", "[v]", .. Avc];
        }
        else if (Math.Abs(original.Seconds - newClip.Seconds) > .04m)
        {
            // Frame rounding on edits may discard the end of a line. Fit the picture to the approved track.
            args = ["-map", "1:v:0", "-vf", "tpad=stop_mode=clone:stop_duration=0.5", .. Avc];
        }
        string[] sound = original.Audio ? ["-map", "0:a:0", "-af", "apad", .. Aac] : ["-an"];
        var end = (original.Seconds + (extend ? newClip.Seconds : 0)).ToString(CultureInfo.InvariantCulture);
        await Render([.. InputOptions, "-i", Picture, .. args, .. sound, "-t", end], Output(), ct);
        var check = await Probe(Output(), ct, true);
        if (Math.Abs(check.Seconds - original.Seconds - (extend ? newClip.Seconds : 0)) > .25m ||
            check.Audio != original.Audio) throw new InvalidDataException();
    }
}
