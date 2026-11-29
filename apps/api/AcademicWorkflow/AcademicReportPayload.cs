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

    public static string Title(AcademicWorkflowSnapshot snapshot) =>
        snapshot.Plan?.WorkingTitle ?? snapshot.Request.WorkingTitle ?? snapshot.Request.ResearchQuestion;

    public static string Serialize(AcademicWorkflowSnapshot snapshot, IReadOnlyList<AcademicChapterDraft> chapters)
    {
        var sections = chapters.Select(chapter => new
        {
            heading = chapter.Heading,
            blocks = chapter.Blocks.Select(block => new
            {
                type = block.Kind == AcademicBlockKind.Bullets ? "bullets" : "paragraph",
                text = block.Text,
                citationIds = block.CitationSourceIds,
            }),
        });
        return JsonSerializer.Serialize(new { title = Title(snapshot), language = snapshot.Request.Language, sections }, Json);
    }
}
