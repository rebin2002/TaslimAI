using System.Text.RegularExpressions;

namespace Taslim.Api.Movies;

// Keep the original shot, guide, and continuity snapshot on the job for replay.
// Only the provider's text field needs a bounded, human-readable description.
internal static class MovieProductionPrompt
{
    public static (bool Fits, string? Text) Prepare(IMovieVideoProvider provider, MovieShot shot,
        string renderTitle, long structuredLength, MovieCharacterContinuitySnapshotDto snapshot, bool generateAudio = false, SpeechReview? speech = null)
    {
        if (!provider.SupportsProductionShotPrompt)
            return (provider.SceneClipPromptMaxCharacters is not { } maximum || structuredLength + snapshot.SnapshotJson.Trim().Length <= maximum, null);
        var limit = provider.SceneClipPromptMaxCharacters ?? int.MaxValue;

        var parts = new List<string>();
        var included = new HashSet<string>(StringComparer.Ordinal);
        int length = 0;
        bool Add(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            var value = text.Trim();
            if (included.Contains(value)) return true;
            int room = limit - length - (parts.Count == 0 ? 0 : 1);
            if (value.Length > room) return false;
            included.Add(value);
            parts.Add(value);
            length += value.Length + (parts.Count == 1 ? 0 : 1);
            return true;
        }

        // Keep the shot action and relevant character locks intact. When they
        // alone exceed capacity, fail in preview before a job can be queued.
        if (string.IsNullOrWhiteSpace(shot.Description)) return (false, null);
        foreach (var sentence in Sentences(shot.Description))
            if (!Add(sentence)) return (false, null);

        if (!Add(speech?.Direction)) return (false, null);
        if (generateAudio && speech?.Recorded != true && MovieOutputProfile.Find(provider.Key) != null)
        {
            if (!string.IsNullOrWhiteSpace(shot.Dialogue) && !Add($"Spoken dialogue, verbatim: {shot.Dialogue}")) return (false, null);
            if (!string.IsNullOrWhiteSpace(shot.Narration) && !Add($"Voice-over, verbatim: {shot.Narration}")) return (false, null);
        }

        var linkedCharacters = MovieShotReadiness.ParseSubjectCharacterIds(shot.SubjectCharacterIdsJson);
        var characters = snapshot.Characters.Where(c => linkedCharacters.Contains(c.Id) ||
            (!string.IsNullOrWhiteSpace(c.Name) && Regex.IsMatch(
                $"{shot.Subjects} {shot.Description}", $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(c.Name)}(?![\p{{L}}\p{{N}}])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))).ToArray();
        foreach (var character in characters)
        {
            foreach (var fact in character.Locks.Where(fact => fact.CharacterStateId is null
                || fact.CharacterStateId == character.RelevantState?.Id))
                if (!Add($"{character.Name} — {fact.FieldKey}: {fact.LockedValue}.")) return (false, null);
        }

        // Explicit movement is part of the shot. Fail preflight if it cannot fit
        // instead of quietly dropping all or part of the director's instruction.
        if (!Add(shot.CameraMotion)) return (false, null);

        void AddDetails(string? direction)
        {
            foreach (var sentence in Sentences(direction))
                Add(sentence);
        }

        AddDetails(shot.Subjects);
        AddDetails(shot.CameraAndFraming);
        AddDetails(shot.LocationSet);
        AddDetails(shot.VisualContinuityNotes);
        foreach (var character in characters)
        {
            var state = character.RelevantState;
            var look = string.Join(", ", new[] { state?.Appearance ?? character.Appearance,
                state?.Wardrobe ?? character.Wardrobe, state?.AgeOrTimeState }.Where(v => !string.IsNullOrWhiteSpace(v)));
            Add(string.IsNullOrWhiteSpace(look) ? character.Name : $"{character.Name}: {look}");
        }
        Add("One continuous shot. Match the approved first frame.");
        AddDetails(shot.Purpose);
        var text = string.Join("\n", parts);
        if (MovieOutputProfile.Find(provider.Key) != null && text.Contains("--",StringComparison.Ordinal)) return (false, null);
        return (parts.Count > 0, text);
    }

    private static string[] Sentences(string? text) => string.IsNullOrWhiteSpace(text)
        ? []
        : Regex.Split(text.Trim(), @"(?<=[.!?؟])\s+|(?<=[。！？])\s*|[\r\n]+");

    public static bool FitsExecution(IMovieVideoProvider provider, MovieGenerationInput input)
    {
        if (input.ProductionShotPrompt is { } prompt)
            return provider.SupportsProductionShotPrompt && input.SourceProductionVersionId.HasValue
                && !string.IsNullOrWhiteSpace(prompt) && prompt.Length <= (provider.SceneClipPromptMaxCharacters ?? int.MaxValue);

        if (provider.SceneClipPromptMaxCharacters is not { } limit) return true;
        var length = (long)(input.Description?.Trim().Length ?? 0) + (input.Style?.Trim().Length ?? 0)
            + (input.AdditionalInstructions?.Trim().Length ?? 0) + (input.ContinuityGuideJson?.Trim().Length ?? 0)
            + (input.CharacterContinuityJson?.Trim().Length ?? 0) + (input.SceneJson?.Trim().Length ?? 0)
            + (input.ShotJson?.Trim().Length ?? 0)
            + (provider.SceneClipWorldContextInPrompt ? input.WorldContextJson?.Trim().Length ?? 0 : 0)
            + Math.Max(0, provider.SceneClipPromptFormattingOverheadCharacters);
        return length <= limit;
    }
}
