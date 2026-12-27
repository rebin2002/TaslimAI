using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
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
        EmbeddedSpeech(shot.Description)
            ? Digest(new { shot.Id, shot.Dialogue, shot.Narration, shot.DurationSeconds, shot.Description })
            : Digest(new { shot.Id, shot.Dialogue, shot.Narration, shot.DurationSeconds });

    public static async Task<bool> HasCastAsync(TaslimDbContext db, Guid shotId, Guid projectId, CancellationToken ct) =>
        await db.MovieDialogueLines.AnyAsync(l => l.MovieShotId == shotId && l.Status != MovieDialogueLineStatuses.Archived, ct)
        || await db.MovieCharacters.AnyAsync(c => c.MovieProjectId == projectId && (c.SpeechLanguage != null || c.CastVoiceId != null), ct);

    // Count the spoken turns separately from the number of saved recordings.
    // One quotation may span several paragraphs or share a row with another speaker.
    private static readonly Regex QuotedTurn = new(
        """“[^”]+”|«[^»]+»|「[^」]+」|"[^"]+"|‘[^’]+’""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex SpeakerLabel = new(
        """^[\p{L}\p{M}][\p{L}\p{M}\p{N} ._’'-]{0,48}[:：]""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex VisualHeading = new(
        """^(?:camera|shot|scene|action|style|time|setting|location|lighting|background|music|sound|duration|audio|visuals?|mood|notes?|title|prompt|language|dialect|description|text|negative prompt|camera movement|المشهد|الكاميرا|النص|مدة|دیمەن|کامێرا|镜头|场景|画面)\s*[:：]""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex SpeechCue = new(
        """(?:\b(?:says?|said|asks?|replies|whispers?|shouts?|narrates?|voice[ -]?over|dialogue|narrator)\b|دەڵێت?|وەڵام دەدات|تقول|يقول|قالت?|يگول|تگول|说道|说|旁白)[^.!?\r\n]{0,60}[:：«“"「‘']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static int ScriptTurns(string? text, bool directions = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var count = 0;
        var pendingSpeaker = false;
        foreach (var row in QuotedTurn.Replace(text, "\"…\"").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var label = SpeakerLabel.Match(row);
            var visual = VisualHeading.IsMatch(row);
            if (label.Success && label.Length == row.Length)
            {
                pendingSpeaker = !visual;
                continue;
            }
            if (!directions || pendingSpeaker || (label.Success && !visual) || SpeechCue.IsMatch(row) || row.StartsWith("\"…\"", StringComparison.Ordinal))
                count += Math.Max(1, QuotedTurn.Count(row));
            pendingSpeaker = false;
        }
        return count;
    }

    internal static bool EmbeddedSpeech(string? text) => ScriptTurns(text, directions: true) > 0;

    public static async Task<SpeechReview> ReviewAsync(TaslimDbContext db, MovieShot shot, CancellationToken ct)
    {
        var movie = shot.Scene.MovieProject;
        var lines = await db.MovieDialogueLines.AsNoTracking()
            .Where(l => l.MovieShotId == shot.Id && l.Status != MovieDialogueLineStatuses.Archived)
            .Include(l => l.MovieCharacter).Include(l => l.SelectedTake!).ThenInclude(t => t.GenerationJob)
            .Include(l => l.SelectedTake!).ThenInclude(t => t.Asset!).ThenInclude(a => a.StoredFile)
            .OrderBy(l => l.StartMilliseconds).ThenBy(l => l.Sequence).ToListAsync(ct);
        if (lines.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(shot.Dialogue) && string.IsNullOrWhiteSpace(shot.Narration)
                && !EmbeddedSpeech(shot.Description)) return new();
            return new(Error: "Open Dialogue, preview each spoken line, approve the recording and select it before rendering.");
        }
        if (movie.Mode == MovieProjectModes.Full)
        {
            var scripted = ScriptTurns(shot.Dialogue) + ScriptTurns(shot.Narration);
            if (scripted == 0) scripted = ScriptTurns(shot.Description, directions: true);
            if (lines.Count < scripted)
                return new(Error: "Add and approve the remaining dialogue and narration before rendering.");
        }
        var policy = await SpeechPolicy.ReadAsync(db, ct);
        if (movie.Mode == MovieProjectModes.Quick && lines.Zip(lines.Skip(1)).Any(pair =>
            pair.First.EndMilliseconds > pair.Second.StartMilliseconds))
            return new(Error: "Spoken lines overlap. Adjust the timing before rendering.");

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
            if (take.DurationMilliseconds is not > 0 || take.DurationMilliseconds > line.EndMilliseconds - line.StartMilliseconds)
                return new(Error: $"The recording for {line.SpeakerName} does not fit. Extend its time or shorten the line and review again.");
            MovieDialogueVoiceInput? input;
            try { input = JsonSerializer.Deserialize<MovieDialogueVoiceInput>(take.GenerationJob.InputJson); }
            catch (JsonException) { input = null; }
            if (string.IsNullOrWhiteSpace(actor?.CastVoiceId) || input == null || input.MovieDialogueTakeId != take.Id || input.MovieShotId != shot.Id ||
                input.MovieDialogueLineId != line.Id || input.MovieCharacterId != line.MovieCharacterId ||
                input.ActorLanguage != actor?.SpeechLanguage || input.CastVoiceId != actor?.CastVoiceId || input.Dialect != dialect || input.Language != line.Language ||
                input.StartMilliseconds != line.StartMilliseconds || input.EndMilliseconds != line.EndMilliseconds ||
                input.Text != line.Text || input.DeliveryNotes != line.DeliveryNotes || input.ScriptRevision != script ||
                !policy.Allows(language, dialect) || (input.CastVoiceId != null && policy.DisabledVoices.Contains(input.CastVoiceId)) ||
                (shot.DurationSeconds.HasValue && line.EndMilliseconds > (long)shot.DurationSeconds * 1000))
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
