using System.Text.Json;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;

namespace Taslim.Api.AcademicExport;

/// <summary>Verified bibliographic fields stored alongside the research source for a workflow report.</summary>
public sealed record AcademicScholarlyCitation(string Title, string AuthorLine, string? Doi, string? Isbn)
{
    public static AcademicScholarlyCitation FromSource(AcademicSourceRecord source)
    {
        var authorNames = source.Authors.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
        // Limit the rendered author list without splitting names. The saved project retains every author.
        var displayAuthors = new List<string>();
        var length = 0;
        foreach (var name in authorNames)
        {
            if (displayAuthors.Count == 20 || length + name.Length > 2_000) break;
            displayAuthors.Add(name);
            length += name.Length + 2;
        }
        if (displayAuthors.Count < authorNames.Count) displayAuthors.Add("et al.");
        return new(source.Title, string.Join(", ", displayAuthors),
            source.IdentifierKind == AcademicIdentifierKind.Doi && AcademicIdentifierValidator.IsValidDoi(source.IdentifierValue)
                ? source.IdentifierValue : null,
            source.IdentifierKind == AcademicIdentifierKind.Isbn && AcademicIdentifierValidator.IsValidIsbn(source.IdentifierValue)
                ? source.IdentifierValue : null);
    }

    public static AcademicScholarlyCitation? Read(GenerationJob job, ResearchSource source)
    {
        if (job.RequestId != $"academic-project:{job.Id:N}") return null;
        try
        {
            if (source.MetadataJson is not null && JsonSerializer.Deserialize<AcademicScholarlyCitation>(source.MetadataJson) is { Title.Length: > 0 } result)
                return result;
        }
        catch (JsonException) { }
        throw new AcademicSavedReportException("ACADEMIC_REPORT_UNAVAILABLE", "The saved scholarly reference could not be read.");
    }

    public static string AbstractNote(string language) => language switch
    {
        "ar" => "تمت مراجعة الملخص فقط. لم يُطّلع على النص الكامل في مساحة العمل هذه.",
        "ku" => "تەنها پوختەکە پێداچوونەوەی بۆ کراوە. دەقی تەواو لەم شوێنەی کارکردنەدا نەخوێندراوەتەوە.",
        _ => "Abstract reviewed. The full text was not accessed in this workspace.",
    };
}
