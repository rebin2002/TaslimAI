using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Assets;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

public sealed record QuickSpeaker(string Name, [property: JsonConverter(typeof(MovieVoiceIdConverter))] string Voice, string Language, string? Dialect,
    string Text, int StartMilliseconds, int EndMilliseconds);

internal static class QuickMovieSpeech
{
    // A single timing track reuses the existing shot dialogue approval ledger.
    // Quick provider jobs remain single continuous clips without a shot target.
    internal static async Task InitializeAsync(TaslimDbContext db, MovieProject movie,
        QuickSpeaker[]? speakers, DateTime now, CancellationToken ct)
    {
        if (movie.Mode != MovieProjectModes.Quick || movie.DurationSeconds is < 4 or > 30 ||
            speakers is not { Length: > 0 and <= 12 })
            throw new MovieStudioValidationException("Choose a single 4–30 second clip and add a speaker.");
        var policy = await SpeechPolicy.ReadAsync(db, ct);
        var scene = new MovieScene { Id = Guid.NewGuid(), MovieProjectId = movie.Id, Sequence = 1,
            Title = "Quick Movie", Summary = "Dialogue timing", DurationSeconds = movie.DurationSeconds,
            CreatedAt = now, UpdatedAt = now };
        var shot = new MovieShot { Id = Guid.NewGuid(), MovieSceneId = scene.Id, Sequence = 1,
            Description = "Continuous take", DurationSeconds = movie.DurationSeconds, CreatedAt = now, UpdatedAt = now };
        movie.Scenes.Add(scene);
        scene.Shots.Add(shot);
        var index = 0;
        var cast = new Dictionary<string, MovieCharacter>(StringComparer.OrdinalIgnoreCase);
        var previousEnd = 0;
        foreach (var line in speakers)
        {
            if (line == null || string.IsNullOrWhiteSpace(line.Name) || line.Name.Length > 120 ||
                string.IsNullOrWhiteSpace(line.Text) || line.Text.Length > 2000 ||
                line.StartMilliseconds < previousEnd || line.EndMilliseconds <= line.StartMilliseconds ||
                line.EndMilliseconds > movie.DurationSeconds * 1000 ||
                !policy.ElevenEnabled || !policy.Allows(line.Language, line.Dialect) ||
                policy.DisabledVoices.Contains(line.Voice) || MovieCastVoices.Find(line.Voice)?.Provider != "elevenlabs" ||
                ElevenMovieVoice.Spoken(line.Text.Trim(), line.Dialect, line.Voice).Length > 2000)
                throw new MovieStudioValidationException("Check each character, voice, language, script and time range.");
            previousEnd = line.EndMilliseconds;
            var name = line.Name.Trim();
            var dialect = MovieStudioHelpers.Clean(line.Dialect);
            if (!cast.TryGetValue(name, out var actor))
            {
                actor = new MovieCharacter { Id = Guid.NewGuid(), Name = name, MovieProjectId = movie.Id,
                    Description = "Quick Movie speaker", SpeechLanguage = line.Language, SpeechDialect = dialect,
                    CastVoiceId = line.Voice, CreatedAt = now, UpdatedAt = now };
                cast.Add(name, actor);
                movie.Characters.Add(actor);
            }
            else if (actor.CastVoiceId != line.Voice || actor.SpeechLanguage != line.Language || actor.SpeechDialect != dialect)
                throw new MovieStudioValidationException("Use the same voice, language and dialect for every line by this character.");
            db.MovieDialogueLines.Add(new MovieDialogueLine { Id = Guid.NewGuid(), MovieShotId = shot.Id,
                MovieCharacterId = actor.Id, Sequence = ++index, SpeakerName = actor.Name, Language = line.Language,
                Text = line.Text.Trim(), StartMilliseconds = line.StartMilliseconds, EndMilliseconds = line.EndMilliseconds,
                CreatedByUserId = movie.CreatedByUserId, CreatedAt = now, UpdatedAt = now });
        }
    }

    internal static async Task<SpeechReview> ReviewAsync(TaslimDbContext db, Guid movieId, int seconds, CancellationToken ct)
    {
        var shots = await db.MovieShots.AsNoTracking().Include(s => s.Scene).ThenInclude(s => s.MovieProject)
            .Where(s => s.Scene.MovieProjectId == movieId && s.Scene.ArchivedAt == null && s.ArchivedAt == null)
            .Take(2).ToListAsync(ct);
        if (shots.Count != 1 || shots[0].DurationSeconds != seconds)
            return new(Error: "Review the timing of the single clip.");
        var review = await MovieSpeech.ReviewAsync(db, shots[0], ct);
        if (review.Error != null) return review;
        if (!review.Recorded || review.Cues is not { Length: > 0 and <= 24 })
            return new(Error: "Select an approved voice take for every line before rendering.");
        return review;
    }

    internal static async Task<MovieVideoProviderOutput> MixAsync(MovieVideoProviderOutput video,
        MovieAssemblyDialogueCue[] cues, MovieProject movie, IAssetService assets, IFileStorageService storage,
        MovieFinalAssemblyOptions options, long maxBytes, CancellationToken ct,
        MovieLayerMix? layers = null, int? shotSeconds = null, Guid? actor = null)
    {
        var directory = Directory.CreateTempSubdirectory("taslim-quick-");
        try
        {
            var picture = Path.Combine(directory.FullName, "picture.mp4");
            var output = Path.Combine(directory.FullName, "movie.mp4");
            await using (var input = await video.OpenReadAsync(ct))
                await CopyExactAsync(input, picture, video.SizeBytes, ct);
            var paths = new Dictionary<Guid, string>();
            foreach (var cue in cues)
            {
                if (paths.ContainsKey(cue.AssetId)) continue;
                var file = await assets.GetDownloadAsync(actor ?? movie.CreatedByUserId, cue.AssetId, cancellationToken: ct);
                if (file == null || file.Asset.WorkspaceId != movie.WorkspaceId || file.Asset.ProjectId != movie.ProjectId ||
                    file.Asset.AssetType != AssetTypes.Audio || file.Asset.Status != AssetStatus.Active ||
                    file.StoredFile.SizeBytes is <= 0 or > 10485760)
                    throw new MovieVideoProviderOutputException();
                var path = Path.Combine(directory.FullName, $"{cue.AssetId:N}.wav");
                paths.Add(cue.AssetId, path);
                await using var input = await storage.OpenReadAsync(file.StoredFile.StorageKey, ct)
                    ?? throw new MovieVideoProviderOutputException();
                await CopyExactAsync(input, path, file.StoredFile.SizeBytes, ct);
            }
            var duration = shotSeconds ?? movie.DurationSeconds;
            var ambient = layers != null ? layers.Ambience : movie.OutputSettingsJson == null ? null
                : System.Text.Json.JsonSerializer.Deserialize<MovieOutputSettings>(movie.OutputSettingsJson)?.Ambience;
            var ffmpeg = new FfmpegMovieFinalAssemblyExecutor(Options.Create(options));
            var actions = layers?.Actions is { } plan
                ? await MovieActionAudio.RenderAsync(ffmpeg, picture, duration, plan, directory.FullName, ct) : null;
            var args = MovieDialogueDub.Build(picture, false, duration, cues, paths, output, ambient, actions);
            await ffmpeg.RunFfmpegAsync(args, ct);
            var length = new FileInfo(output).Length;
            if (length <= 0 || length > maxBytes) throw new MovieVideoProviderOutputException();
            // Retain only a read handle until the private asset publisher consumes it.
            var fileStream = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, System.IO.FileOptions.Asynchronous | System.IO.FileOptions.DeleteOnClose);
            return video with { FileName = "movie.mp4", ContentType = "video/mp4", SizeBytes = length,
                OpenReadAsync = _ => Task.FromResult<Stream>(fileStream) };
        }
        finally
        {
            try { directory.Delete(true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task CopyExactAsync(Stream source, string path, long remaining, CancellationToken ct)
    {
        await using var output = File.Create(path);
        var buffer = new byte[81920];
        while (remaining > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct);
            if (read == 0) throw new EndOfStreamException();
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), ct) != 0) throw new InvalidDataException();
    }
}
