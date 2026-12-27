using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;
using Taslim.Api.Assets;
using Taslim.Api.Domain;
using Taslim.Api.Files;

namespace Taslim.Api.Movies;

// Neither local file paths nor data URIs are persisted in jobs, usage, or provider metadata.
internal static class MovieVoiceTiming
{
    internal static async Task<byte[]> ReferenceAsync(Guid actor, MovieProject movie, int seconds,
        MovieAssemblyDialogueCue[] cues, IAssetService assets, IFileStorageService storage,
        MovieFinalAssemblyOptions options, CancellationToken ct)
    {
        if (seconds is < 4 or > 30 || cues.Length is < 1 or > 24) throw new MovieVideoProviderOutputException();
        var dir = Directory.CreateTempSubdirectory("taslim-voice-");
        try
        {
            var paths = new Dictionary<Guid,string>();
            foreach (var cue in cues)
            {
                if (cue.StartMilliseconds < 0 || cue.EndMilliseconds > seconds * 1000 ||
                    cue.EndMilliseconds <= cue.StartMilliseconds) throw new MovieVideoProviderOutputException();
                if (paths.ContainsKey(cue.AssetId)) continue;
                var file = await assets.GetDownloadAsync(actor, cue.AssetId, cancellationToken: ct);
                if (file == null || file.Asset.WorkspaceId != movie.WorkspaceId || file.Asset.ProjectId != movie.ProjectId ||
                    file.Asset.AssetType != AssetTypes.Audio || file.Asset.Status != AssetStatus.Active ||
                    file.StoredFile.SizeBytes is <= 0 or > 10485760) throw new MovieVideoProviderOutputException();
                var path = Path.Combine(dir.FullName, $"{cue.AssetId:N}.wav");
                await using var input = await storage.OpenReadAsync(file.StoredFile.StorageKey, ct)
                    ?? throw new MovieVideoProviderOutputException();
                await QuickMovieSpeech.CopyExactAsync(input, path, file.StoredFile.SizeBytes, ct);
                paths[cue.AssetId] = path;
            }
            var wav = Path.Combine(dir.FullName,"reference.wav");
            await new FfmpegMovieFinalAssemblyExecutor(Options.Create(options)).RunFfmpegAsync(
                ReferenceCommand(seconds,cues,paths,wav),ct);
            if (new FileInfo(wav).Length is <= 44 or > 1500000) throw new MovieVideoProviderOutputException();
            return await File.ReadAllBytesAsync(wav,ct);
        }
        finally { Cleanup(dir); }
    }

    internal static List<string> ReferenceCommand(int seconds, MovieAssemblyDialogueCue[] cues,
        Dictionary<Guid,string> paths, string wav)
    {
        var args = new List<string> { "-nostdin", "-loglevel", "error", "-y" };
        var filters = new List<string>();
        var inputs = new List<string>();
        for (var i=0; i<cues.Length; i++)
        {
            var cue = cues[i];
            args.AddRange(["-protocol_whitelist","file","-i",paths[cue.AssetId]]);
            var duration = ((cue.EndMilliseconds - cue.StartMilliseconds)/1000m).ToString(CultureInfo.InvariantCulture);
            filters.Add($"[{i}:a:0]aresample=24000,aformat=channel_layouts=mono,atrim=duration={duration},asetpts=PTS-STARTPTS,adelay={cue.StartMilliseconds}:all=1[line{i}]");
            inputs.Add($"[line{i}]");
        }
        filters.Add($"{string.Concat(inputs)}amix=inputs={inputs.Count}:normalize=0,apad,atrim=duration={seconds}[reference]");
        args.AddRange(["-filter_complex",string.Join(';',filters),"-map","[reference]","-c:a","pcm_s16le","-ar","24000","-ac","1",wav]);
        return args;
    }

    // Optional and local. A weak match preserves the original reference-driven performance.
    internal static async Task<MovieVideoProviderOutput?> AlignAsync(MovieVideoProviderOutput video,
        byte[] wav, int seconds, MovieFinalAssemblyOptions options, long maxBytes, CancellationToken ct)
    {
        var script = Path.Combine(AppContext.BaseDirectory,"Movies","picture_timing.py");
        if (seconds is < 4 or > 30 || !File.Exists(script) || !File.Exists("/usr/bin/python3")) return null;
        var dir = Directory.CreateTempSubdirectory("taslim-picture-");
        try
        {
            var source = Path.Combine(dir.FullName,"picture.mp4");
            await using (var input = await video.OpenReadAsync(ct))
                await QuickMovieSpeech.CopyExactAsync(input,source,video.SizeBytes,ct);
            await File.WriteAllBytesAsync(Path.Combine(dir.FullName,"voice.wav"),wav,ct);
            var info = new ProcessStartInfo("/usr/bin/python3") { UseShellExecute=false,
                WorkingDirectory=dir.FullName, CreateNoWindow=true, RedirectStandardError=true };
            info.Environment.Clear();
            info.Environment["PATH"]="/usr/bin:/bin";
            info.Environment["OPENBLAS_NUM_THREADS"]="1";
            foreach (var arg in new[]{"-I","-B",script,seconds.ToString(CultureInfo.InvariantCulture),options.FfmpegPath,
                         maxBytes.ToString(CultureInfo.InvariantCulture)}) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new IOException();
            var errors = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(100),ct);
                await errors;
                if (process.ExitCode != 0) return null;
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree:true);
            }
            var path = Path.Combine(dir.FullName,"aligned.mp4");
            var size = new FileInfo(path).Length;
            if (size <= 0 || size > maxBytes) return null;
            var data = await File.ReadAllBytesAsync(path,ct);
            return video with { SizeBytes=size, OpenReadAsync=_ => Task.FromResult<Stream>(new MemoryStream(data,false)) };
        }
        finally { Cleanup(dir); }
    }

    private static void Cleanup(DirectoryInfo dir)
    {
        try { dir.Delete(true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
