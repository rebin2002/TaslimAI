using System.Text.RegularExpressions;

namespace Taslim.Api.Movies;

// Keep the original shot, guide, and continuity snapshot on the job for replay.
// Only the provider's text field needs a bounded, human-readable description.
internal static class MovieProductionPrompt
{
    public static (bool Fits, string? Text) Prepare(IMovieVideoProvider provider, MovieShot shot,
        string renderTitle, long structuredLength, MovieCharacterContinuitySnapshotDto snapshot)
    {
        if (provider.SceneClipPromptMaxCharacters is not { } limit
            || structuredLength + snapshot.SnapshotJson.Trim().Length <= limit)
            return (true, null);
        if (!provider.SupportsProductionShotPrompt)
            return (false, null);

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
        foreach (var sentence in Sentences(string.IsNullOrWhiteSpace(shot.Description) ? renderTitle : shot.Description))
            if (!Add(sentence)) return (false, null);

        foreach (var character in snapshot.Characters)
        {
            foreach (var fact in character.Locks.Where(fact => fact.CharacterStateId is null
                || fact.CharacterStateId == character.RelevantState?.Id))
                if (!Add($"{character.Name} — {fact.FieldKey}: {fact.LockedValue}.")) return (false, null);
        }

        void AddDetails(string? direction)
        {
            foreach (var sentence in Sentences(direction))
                Add(sentence);
        }

        var movie = shot.Scene.MovieProject;
        AddDetails(shot.Subjects);
        AddDetails(shot.CameraAndFraming);
        AddDetails(shot.CameraMotion);
        AddDetails(shot.LocationSet);
        AddDetails(shot.VisualContinuityNotes);
        foreach (var character in snapshot.Characters)
        {
            var state = character.RelevantState;
            var look = string.Join(", ", new[] { state?.Appearance ?? character.Appearance,
                state?.Wardrobe ?? character.Wardrobe, state?.AgeOrTimeState }.Where(v => !string.IsNullOrWhiteSpace(v)));
            Add(string.IsNullOrWhiteSpace(look) ? character.Name : $"{character.Name}: {look}");
        }
        AddDetails(movie.AdditionalInstructions);
        AddDetails(movie.Guide?.ContinuityRules);
        AddDetails(shot.Purpose);
        AddDetails(movie.Style);
        AddDetails(movie.Guide?.VisualLanguage);
        AddDetails(movie.Guide?.ColorAndLighting);
        AddDetails(movie.Guide?.CameraLanguage);
        AddDetails(shot.Scene.Summary);
        AddDetails(renderTitle);
        return (parts.Count > 0, string.Join("\n", parts));
    }

    private static string[] Sentences(string? text) => string.IsNullOrWhiteSpace(text)
        ? []
        : Regex.Split(text.Trim(), @"(?<=[.!?؟])\s+|(?<=[。！？])\s*|[\r\n]+");

    public static bool FitsExecution(IMovieVideoProvider provider, MovieGenerationInput input)
    {
        if (input.ProductionShotPrompt is { } prompt)
            return provider.SupportsProductionShotPrompt && input.SourceProductionVersionId.HasValue
                && !string.IsNullOrWhiteSpace(prompt) && provider.SceneClipPromptMaxCharacters is { } maximum
                && prompt.Length <= maximum;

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
