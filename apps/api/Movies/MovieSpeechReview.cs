using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

public sealed record SpeechReview(string? Revision = null, string? Error = null, string? Direction = null,
    bool Recorded = false, string? NativeOffer = null, bool NativeApproved = false,
    [property: System.Text.Json.Serialization.JsonIgnore] MovieAssemblyDialogueCue[]? Cues = null)
{
    public SpeechReview WithReference(bool hasImage) => this with
    {
        Direction = (hasImage ? "Use the supplied image for the opening composition, identity and setting. " : "")
            + "Use the supplied recording as the exact speaking rhythm. Match every syllable, pause and speaker. Keep resting lips still during silence. "
            + Direction
    };
}

public static partial class MovieSpeech
{
    private static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static string? Script(MovieShot? shot) => shot == null ? null :
        Digest(new { shot.Id, shot.Dialogue, shot.Narration, shot.DurationSeconds });

    public static async Task<bool> HasCastAsync(TaslimDbContext db, Guid shotId, Guid projectId, CancellationToken ct) =>
        await db.MovieDialogueLines.AnyAsync(l => l.MovieShotId == shotId && l.Status != MovieDialogueLineStatuses.Archived, ct)
        || await db.MovieCharacters.AnyAsync(c => c.MovieProjectId == projectId && (c.SpeechLanguage != null || c.CastVoiceId != null), ct);

    public static async Task<SpeechReview> ReviewAsync(TaslimDbContext db, MovieShot shot, CancellationToken ct)
    {
        var movie = shot.Scene.MovieProject;
        var lines = await db.MovieDialogueLines.AsNoTracking()
            .Where(l => l.MovieShotId == shot.Id && l.Status != MovieDialogueLineStatuses.Archived)
            .Include(l => l.MovieCharacter).Include(l => l.SelectedTake!).ThenInclude(t => t.GenerationJob)
            .Include(l => l.SelectedTake!).ThenInclude(t => t.Asset!).ThenInclude(a => a.StoredFile)
            .OrderBy(l => l.StartMilliseconds).ThenBy(l => l.Sequence).ToListAsync(ct);
        if (lines.Count == 0 && string.IsNullOrWhiteSpace(shot.Dialogue) && string.IsNullOrWhiteSpace(shot.Narration))
            return new();
        var policy = await SpeechPolicy.ReadAsync(db, ct);
        if (lines.Count == 0)
        {
            var ids = MovieShotReadiness.ParseSubjectCharacterIds(shot.SubjectCharacterIdsJson);
            var cast = await db.MovieCharacters.AsNoTracking().Where(c => c.MovieProjectId == movie.Id)
                .OrderBy(c => c.Id).Select(c => new { c.Id, c.Name, c.SpeechLanguage, c.SpeechDialect, c.CastVoiceId }).ToListAsync(ct);
            // A free-text script can contain unnamed or off-camera speakers. Never let a native
            // render invent their voices once the director has assigned a voice in this movie.
            if (cast.Any(c => !string.IsNullOrWhiteSpace(c.CastVoiceId)))
                return new(Error: "This movie has saved character voices. Add and approve the spoken lines in Dialogue before rendering.");
            var actors = cast.Where(c => ids.Contains(c.Id) || shot.Dialogue?.Contains(c.Name, StringComparison.OrdinalIgnoreCase) == true).ToList();
            var fallback = movie.Language.ToLowerInvariant().Split('-')[0] switch
            {
                "english" => "en", "arabic" => "ar", "kurdish" or "ku" => "ckb", "chinese" => "zh", var other => other
            };
            var languages = actors.Select(c => c.SpeechLanguage ?? fallback).DefaultIfEmpty(fallback).Distinct().ToArray();
            const string needed = "Open Dialogue, preview each line, approve the take and select it before rendering.";
            if (languages.Any(code => !policy.Allows(code) || !policy.NativeLanguages.Contains(code))
                || actors.Any(c => !policy.Allows(c.SpeechLanguage ?? fallback, c.SpeechDialect))) return new(Error: needed);
            var offer = Digest(new { script = Script(shot), actors, languages });
            var directions = actors.Select(c => $"{c.Name}: {Languages[c.SpeechLanguage ?? fallback]} {c.SpeechDialect}".Trim());
            var direction = "Speak in " + (actors.Count == 0 ? Languages[fallback] : string.Join(". ", directions)) + ".";
            return shot.NativeSpeechApproval == offer
                ? new(offer, Direction: direction, NativeOffer: offer, NativeApproved: true)
                : new(Error: needed, Direction: direction, NativeOffer: offer);
        }

        var script = Script(shot);
        var instructions = new List<string>();
        foreach (var line in lines)
        {
            var take = line.SelectedTake;
            var actor = line.MovieCharacter;
            var language = Code(line.Language);
            var dialect = actor?.SpeechLanguage == language ? actor?.SpeechDialect : null;
            if (movie.Mode == MovieProjectModes.Quick && (!policy.ElevenEnabled ||
                MovieCastVoices.Find(actor?.CastVoiceId)?.Provider != "elevenlabs" ||
                actor?.MovieProjectId != movie.Id || actor.SpeechLanguage != language ||
                take?.DurationMilliseconds is not > 0))
                return new(Error: "Choose an available character voice and approve a timed take for each line.");
            if (take is not { Status: MovieDialogueTakeStatuses.Selected, ApprovedAt: not null, SelectedAt: not null,
                    Asset: { Status: AssetStatus.Active, AssetType: AssetTypes.Audio, StoredFile.Status: StoredFileStatus.Ready } asset }
                || take.MovieDialogueLineId != line.Id || take.StoredFileId != asset.StoredFileId
                || asset.ProjectId != movie.ProjectId || asset.WorkspaceId != movie.WorkspaceId || take.GenerationJob == null)
                return new(Error: $"Preview, approve and select a take for {line.SpeakerName} in Dialogue.");
            MovieDialogueVoiceInput? input;
            try { input = JsonSerializer.Deserialize<MovieDialogueVoiceInput>(take.GenerationJob.InputJson); }
            catch (JsonException) { input = null; }
            if (string.IsNullOrWhiteSpace(actor?.CastVoiceId) || input == null || input.MovieDialogueTakeId != take.Id || input.MovieShotId != shot.Id ||
                input.MovieDialogueLineId != line.Id || input.MovieCharacterId != line.MovieCharacterId ||
                input.ActorLanguage != actor?.SpeechLanguage || input.CastVoiceId != actor?.CastVoiceId || input.Dialect != dialect || input.Language != line.Language ||
                input.StartMilliseconds != line.StartMilliseconds || input.EndMilliseconds != line.EndMilliseconds ||
                input.Text != line.Text || input.DeliveryNotes != line.DeliveryNotes || input.ScriptRevision != script ||
                !policy.Allows(language, dialect) || (input.CastVoiceId != null && policy.DisabledVoices.Contains(input.CastVoiceId)) ||
                (shot.DurationSeconds.HasValue && line.EndMilliseconds > (long)shot.DurationSeconds * 1000) ||
                take.DurationMilliseconds > line.EndMilliseconds - line.StartMilliseconds)
                return new(Error: $"The script, timing or voice for {line.SpeakerName} changed. Review a new take in Dialogue.");
            var end = Math.Min(line.EndMilliseconds, line.StartMilliseconds + (take.DurationMilliseconds ?? (line.EndMilliseconds - line.StartMilliseconds)));
            instructions.Add($"{line.StartMilliseconds}-{end} ms, {line.SpeakerName}, {Languages[language]} {dialect}: “{line.Text}”");
        }
        var revision = Digest(new { script, takes = lines.Select(l => new { l.Id, l.SelectedTakeId, l.SelectedTake!.AssetId, Language = l.MovieCharacter?.SpeechLanguage, Dialect = l.MovieCharacter?.SpeechDialect }) });
        return new(revision, Direction: "Silent performance. Match mouth movement to this dialogue timing. No captions.\n" + string.Join("\n", instructions), Recorded: true,
            Cues: lines.Select(l => new MovieAssemblyDialogueCue(l.SelectedTake!.Id, l.SelectedTake.AssetId!.Value,
                l.StartMilliseconds, l.EndMilliseconds)).ToArray());
    }
}
