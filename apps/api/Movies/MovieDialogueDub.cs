using System.Globalization;

namespace Taslim.Api.Movies;

public static class MovieDialogueDub
{
    public static IReadOnlyList<string> Build(string picture, bool hasAudio, decimal duration, IReadOnlyList<MovieAssemblyDialogueCue> cues,
        IReadOnlyDictionary<Guid, string> paths, string output, string? ambience = null, string? actionPcm = null)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", picture };
        var seconds = duration.ToString(CultureInfo.InvariantCulture);
        var bed = hasAudio ? "[0:a:0]aresample=48000,aformat=channel_layouts=stereo,asetpts=PTS-STARTPTS,apad" : "anullsrc=r=48000:cl=stereo";
        // Use a fixed, locally synthesized sound bed. Never mix unreviewed speech from the picture.
        bed = ambience switch
        {
            "rain" => "anoisesrc=r=48000:c=white:a=0.055,highpass=f=1250,lowpass=f=8300,tremolo=f=0.35:d=0.23",
            "wind" => "anoisesrc=r=48000:c=pink:a=0.18,lowpass=f=540,highpass=f=70,tremolo=f=0.23:d=0.78",
            "room" => "anoisesrc=r=48000:c=pink:a=0.032,highpass=f=55,lowpass=f=1500",
            "street" => "anoisesrc=r=48000:c=pink:a=0.12,lowpass=f=1200,highpass=f=100,tremolo=f=0.17:d=0.65",
            null => bed,
            _ => throw new MovieFinalAssemblyExecutionException("ASSEMBLY_DIALOGUE_INVALID")
        };
        if (ambience != null) bed += ",aformat=channel_layouts=stereo,afade=t=in:d=0.15";
        if (!hasAudio && cues.Count == 0 && ambience == null && actionPcm == null)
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
        if (actionPcm != null)
        {
            args.AddRange(["-f","s16le","-ar","24000","-ac","1","-i",actionPcm]);
            filters.Add($"[{cues.Count+1}:a]aresample=48000,aformat=channel_layouts=stereo,atrim=duration={seconds},asetpts=PTS-STARTPTS[actions]");
            labels.Add("[actions]");
        }
        var limiter = labels.Count > 1 ? ",alimiter=limit=0.96:level=false:latency=true" : "";
        filters.Add($"{string.Concat(labels)}amix=inputs={labels.Count}:duration=first:normalize=0{limiter}[mix]");
        args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "0:v:0", "-map", "[mix]", "-c:v", "copy", "-c:a", "aac", "-t", seconds, output]);
        return args;
    }
}
