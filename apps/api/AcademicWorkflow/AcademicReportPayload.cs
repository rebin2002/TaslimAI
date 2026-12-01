using System.Text.Encodings.Web;
using System.Text.Json;

namespace Taslim.Api.AcademicWorkflow;

/// <summary>Shared payload for the draft size check and durable report. The database limit
/// applies to serialized JSON, which can be larger than the visible chapter text.</summary>
public static class AcademicReportPayload
{
    public const int MaximumCharacters = 100_000;
    // This JSON is stored and decoded as data. It is never embedded verbatim into HTML.
    internal static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record SavedBlock(string type, string text, IReadOnlyList<string> citationIds,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool generatedNarration);

    public static string Title(AcademicWorkflowSnapshot snapshot) =>
        snapshot.Plan?.WorkingTitle ?? snapshot.Request.WorkingTitle ?? snapshot.Request.ResearchQuestion;

    public static string Serialize(AcademicWorkflowSnapshot snapshot, IReadOnlyList<AcademicChapterDraft> chapters, string? matchSavedFormat = null)
    {
        var legacy = false;
        var sections = chapters.Select(chapter => new
        {
            heading = chapter.Heading,
            blocks = chapter.Blocks.Select(block => new SavedBlock(
                block.Kind == AcademicBlockKind.Bullets ? "bullets" : "paragraph", block.Text,
                block.CitationSourceIds, !legacy && block.GeneratedNarration)),
        });
        // Writing-style revisions must compare to and reserialize the same payload generation.
        if (matchSavedFormat is not null)
        {
            try
            {
                using var previous = JsonDocument.Parse(matchSavedFormat);
                if (previous.RootElement.ValueKind != JsonValueKind.Object || !previous.RootElement.TryGetProperty("assessment", out _))
                {
                    legacy = true;
                    return JsonSerializer.Serialize(new { title = Title(snapshot), language = snapshot.Request.Language, sections }, Json);
                }
            }
            catch (JsonException)
            {
                return string.Empty; // Never equal a malformed nonempty stored payload.
            }
        }
        var quality = AcademicReportQuality.Assess(snapshot);
        return JsonSerializer.Serialize(new
        {
            title = Title(snapshot), language = snapshot.Request.Language,
            subtitle = AcademicReportQuality.Label(quality.Kind, snapshot.Request.Language),
            deliverable = snapshot.Request.Deliverable.ToString(),
            assessment = new
            {
                kind = quality.Kind.ToString(), isPreliminary = quality.IsPreliminary,
                reviewedSourceCount = quality.ReviewedSourceCount, reviewedPdfSourceCount = quality.ReviewedPdfSourceCount,
                hasCrossSourceComparison = quality.HasCrossSourceComparison,
            },
            sections,
        }, Json);
    }
}
