using System.Globalization;

namespace Taslim.Api.Movies;

public static class MovieDialogueDub
{
    public static IReadOnlyList<string> Build(string picture, bool hasAudio, decimal duration, IReadOnlyList<MovieAssemblyDialogueCue> cues,
        IReadOnlyDictionary<Guid, string> paths, string output)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", picture };
        var seconds = duration.ToString(CultureInfo.InvariantCulture);
        var bed = hasAudio ? "[0:a:0]aresample=48000,aformat=channel_layouts=stereo,asetpts=PTS-STARTPTS,apad" : "anullsrc=r=48000:cl=stereo";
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
        filters.Add($"{string.Concat(labels)}amix=inputs={labels.Count}:duration=first:normalize=0[mix]");
        args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "0:v:0", "-map", "[mix]", "-c:v", "copy", "-c:a", "aac", "-t", seconds, output]);
        return args;
    }
}
