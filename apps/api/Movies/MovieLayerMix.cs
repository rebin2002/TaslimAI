using System.Text.Json;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

// An immutable mix belongs to one approved render (or one timeline item).
// A missing plan retains pre-layer Full Movie behavior, including original audio.
public sealed record MovieLayerMix(bool Voices, string? Ambience, string? Actions)
{
    internal static MovieLayerMix From(MovieOutputSettings settings, string directions) =>
        new(settings.Voiceover, settings.Ambience, settings.ActionEffects ? MovieActionAudio.Classify(directions) : null);

    internal static MovieLayerMix? ForShot(MovieProject movie, MovieShot shot) =>
        ForDirections(movie, Directions(shot));

    internal static MovieLayerMix? ForDirections(MovieProject movie, string directions)
    {
        if (movie.Mode != MovieProjectModes.Full || movie.OutputSettingsJson == null) return null;
        var settings = JsonSerializer.Deserialize<MovieOutputSettings>(movie.OutputSettingsJson);
        return settings is { IndependentSound: true } ? From(settings, directions) : null;
    }

    // Clearing output defaults must not cause a previously mixed clip to be dubbed twice.
    internal static MovieLayerMix? Rendered(string? metadata)
    {
        if (string.IsNullOrEmpty(metadata)) return null;
        try
        {
            using var doc = JsonDocument.Parse(metadata);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("movieSoundLayers", out var layers) ? layers.Deserialize<MovieLayerMix>() : null;
        }
        catch (JsonException) { return null; }
    }

    internal static string Directions(MovieShot shot) =>
        string.Join(" ", shot.Description, shot.Purpose, shot.Subjects, shot.ProductionRequirements);

    internal static async Task<SpeechReview> PerformanceAsync(TaslimDbContext db, MovieShot shot,
        MovieLayerMix? layers, CancellationToken ct)
    {
        if (layers is { Voices: false })
            return new(Direction: "Silent performance. No talking, singing, narration or mouth movements for dialogue.");
        var review = await MovieSpeech.ReviewAsync(db, shot, ct);
        if (layers != null && review.Cues is { Length: > 24 })
            return new(Error: "Use at most 24 approved voice lines per rendered shot.");
        return review;
    }
}
