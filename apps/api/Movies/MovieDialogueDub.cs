using System.Globalization;

namespace Taslim.Api.Movies;

public static class MovieDialogueDub
{
    // The action preset has fixed, repeatable cues at 0–25%, 68–82% and 87%.
    // Only server-controlled numbers enter the graph. All models hear identical effects.
    private static string Chase(decimal duration)
    {
        var d = duration.ToString(CultureInfo.InvariantCulture);
        return $"anoisesrc=r=48000:c=pink:seed=217:a=0.16,lowpass=f=1500,highpass=f=65[road];" +
            $"aevalsrc='0.09*sin(2*PI*(57*t+35*t*t/{d}))+0.035*sin(4*PI*(57*t+35*t*t/{d}))':s=48000," +
            $"volume='if(lt(t,0.78*{d}),1,0.28)':eval=frame[engine];" +
            $"anoisesrc=r=48000:c=brown:seed=108:a=0.62,highpass=f=55,lowpass=f=550," +
            $"volume='if(lt(t,0.25*{d}),exp(-29*mod(t,0.28)),0)':eval=frame[steps];" +
            $"anoisesrc=r=48000:c=white:seed=403:a=0.44,bandpass=f=1750:w=440:t=h," +
            $"volume='max(0,1-abs(t/{d}-0.75)/0.08)':eval=frame[skid];" +
            $"anoisesrc=r=48000:c=pink:seed=713:a=0.92,highpass=f=70," +
            $"volume='if(gte(t,0.87*{d}),exp(-11*(t-0.87*{d})),0)':eval=frame[impact];" +
            "[road][engine][steps][skid][impact]amix=inputs=5:normalize=0";
    }

    public static IReadOnlyList<string> Build(string picture, bool hasAudio, decimal duration, IReadOnlyList<MovieAssemblyDialogueCue> cues,
        IReadOnlyDictionary<Guid, string> paths, string output, string? ambience = null)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", picture };
        var seconds = duration.ToString(CultureInfo.InvariantCulture);
        var bed = hasAudio ? "[0:a:0]aresample=48000,aformat=channel_layouts=stereo,asetpts=PTS-STARTPTS,apad" : "anullsrc=r=48000:cl=stereo";
        // Use a fixed, locally synthesized sound bed. Never mix unreviewed speech from the picture.
        bed = ambience switch
        {
            "action" => Chase(duration),
            "rain" => "anoisesrc=r=48000:c=white:a=0.055,highpass=f=1250,lowpass=f=8300,tremolo=f=0.35:d=0.23",
            "wind" => "anoisesrc=r=48000:c=pink:a=0.18,lowpass=f=540,highpass=f=70,tremolo=f=0.23:d=0.78",
            "room" => "anoisesrc=r=48000:c=pink:a=0.032,highpass=f=55,lowpass=f=1500",
            "street" => "anoisesrc=r=48000:c=pink:a=0.12,lowpass=f=1200,highpass=f=100,tremolo=f=0.17:d=0.65",
            null => bed,
            _ => throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DIALOGUE_INVALID")
        };
        if (ambience != null) bed += ",aformat=channel_layouts=stereo,afade=t=in:d=0.15";
        if (!hasAudio && cues.Count == 0 && ambience == null)
        {
            args.AddRange(["-map", "0:v:0", "-c:v", "copy", "-an", "-t", seconds, output]);
            return args;
        }
        var filters = new List<string> { $"{bed},atrim=duration={seconds}[bed]" };
        var labels = new List<string> { "[bed]" };
        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            if (cue.StartMilliseconds < 0 || cue.EndMilliseconds <= cue.StartMilliseconds || !paths.TryGetValue(cue.AssetId, out var path))
                throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DIALOGUE_INVALID");
            args.AddRange(["-i", path]);
            var window = ((cue.EndMilliseconds - cue.StartMilliseconds) / 1000m).ToString(CultureInfo.InvariantCulture);
            var delay = cue.StartMilliseconds.ToString(CultureInfo.InvariantCulture);
            var label = $"[line{i}]";
            filters.Add($"[{i + 1}:a:0]aresample=48000,aformat=channel_layouts=stereo,atrim=duration={window},asetpts=PTS-STARTPTS,adelay={delay}:all=1{label}");
            labels.Add(label);
        }
        if (ambience == "action")
        {
            // Drive the compressor with the approved dry dialogue. The padded sidechain
            // keeps the chase audible after the last word. Never retime the speech.
            var source = "[bed]";
            if (cues.Count > 0)
            {
                filters.Add($"{string.Concat(labels.Skip(1))}amix=inputs={cues.Count}:normalize=0,apad,atrim=duration={seconds},asplit=2[voice][key]");
                filters.Add("[bed][key]sidechaincompress=threshold=0.018:ratio=8:attack=10:release=260[ducked]");
                source = "[ducked][voice]amix=inputs=2:duration=first:normalize=0,";
            }
            filters.Add(source + "alimiter=limit=0.90:level=0:latency=1[mix]");
        }
        else filters.Add($"{string.Concat(labels)}amix=inputs={labels.Count}:duration=first:normalize=0[mix]");
        args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "0:v:0", "-map", "[mix]", "-c:v", "copy", "-c:a", "aac", "-t", seconds, output]);
        return args;
    }
}
