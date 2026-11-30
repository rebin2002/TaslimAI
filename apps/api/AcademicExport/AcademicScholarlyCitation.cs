using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Taslim.Api.AcademicEvidence.Domain;
using Taslim.Api.AcademicEvidence.Normalization;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;

namespace Taslim.Api.AcademicExport;

/// <summary>Verified bibliographic fields stored alongside the research source for a workflow report.</summary>
public sealed record AcademicScholarlyCitation(string Title, string ReferenceText, string? Doi, string? Isbn, string? SourceAccessNote)
{
    // Older reports omit this field and retain their original export fingerprints.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReviewedPdfPage { get; init; }

    public static AcademicScholarlyCitation FromSource(AcademicSourceRecord source, AcademicCitationStyle style)
    {
        // Keep catalogue names intact when their components cannot be determined. No invented
        // author, date, page number, journal, or edition may enter the reference.
        var names = source.Authors.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
        var displayAuthors = new List<string>();
        var length = 0;
        var limit = style == AcademicCitationStyle.Vancouver ? 6 : 20;
        foreach (var raw in names)
        {
            if (displayAuthors.Count == limit || length + raw.Length > 2_000) break;
            displayAuthors.Add(FormatName(raw, style));
            length += raw.Length + 2;
        }
        if (displayAuthors.Count < names.Count) displayAuthors.Add("et al.");
        var authors = string.Join(", ", displayAuthors);
        if (style == AcademicCitationStyle.Apa7 && displayAuthors.Count > 1 && displayAuthors.Count == names.Count)
            authors = string.Join(", ", displayAuthors.Take(displayAuthors.Count - 1)) + ", & " + displayAuthors[^1];

        var year = source.PublicationYear?.ToString(CultureInfo.InvariantCulture) ?? "n.d.";
        var isBook = source.SourceType is "book" or "edited_volume";
        var publication = isBook ? source.Publisher : source.ContainerTitle;
        var volumeIssue = source.Volume + (string.IsNullOrWhiteSpace(source.Issue) ? "" : $"({source.Issue})");
        var serial = Join(", ", publication, volumeIssue, source.PageRange);
        var title = source.Title;
        var reference = style switch
        {
            AcademicCitationStyle.Harvard => Join(" ", authors, $"({year})", End(title), End(serial)),
            AcademicCitationStyle.Chicago => Join(" ", End(authors), isBook ? End(title) : $"“{End(title)}”",
                End(Join(", ", publication, volumeIssue, source.PageRange, year))),
            AcademicCitationStyle.Ieee => End(Join(", ", authors, isBook ? title : $"“{title}”", publication,
                Prefix("vol. ", source.Volume), Prefix("no. ", source.Issue), Prefix("pp. ", source.PageRange), year)),
            AcademicCitationStyle.Mla9 => Join(" ", End(authors), isBook ? End(title) : $"“{End(title)}”",
                End(Join(", ", publication, Prefix("vol. ", source.Volume), Prefix("no. ", source.Issue), year, Prefix("pp. ", source.PageRange)))),
            AcademicCitationStyle.Vancouver => Join(" ", End(authors), End(title), End(publication),
                End(year + (volumeIssue.Length == 0 ? "" : ";" + volumeIssue) +
                    (string.IsNullOrWhiteSpace(source.PageRange) ? "" : ":" + source.PageRange))),
            _ => Join(" ", End(authors), $"({year}).", End(title), End(serial)),
        };
        return new(title, reference,
            source.IdentifierKind == AcademicIdentifierKind.Doi && AcademicIdentifierValidator.IsValidDoi(source.IdentifierValue)
                ? source.IdentifierValue : null,
            source.IdentifierKind == AcademicIdentifierKind.Isbn && AcademicIdentifierValidator.IsValidIsbn(source.IdentifierValue)
                ? source.IdentifierValue : null,
            // An older record may describe broader holdings, but this workflow reviewed only its abstract.
            source.AccessLevel == AcademicAccessLevel.Abstract ? source.AccessNote : null)
            { ReviewedPdfPage = source.ReviewedPdf?.PageNumber };
    }

    private static string FormatName(string raw, AcademicCitationStyle style)
    {
        if (style is AcademicCitationStyle.Chicago or AcademicCitationStyle.Mla9) return raw.Trim();
        var author = AuthorNameNormalizer.Parse(raw, AuthorRole.Author);
        if (author?.GivenNames is null) return raw.Trim();
        var index = author.DisplayName.LastIndexOf(author.FamilyName, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return author.DisplayName;
        var family = author.DisplayName.Substring(index, author.FamilyName.Length);
        var initials = author.GivenNames.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => StringInfo.GetNextTextElement(part)).ToArray();
        if (style == AcademicCitationStyle.Vancouver) return family + " " + string.Concat(initials);
        var punctuated = string.Join(" ", initials.Select(initial => initial + "."));
        return style == AcademicCitationStyle.Ieee ? punctuated + " " + family : family + ", " + punctuated;
    }

    private static string Join(string separator, params string?[] parts) =>
        string.Join(separator, parts.Where(part => !string.IsNullOrWhiteSpace(part)));

    private static string? End(string? text) => string.IsNullOrWhiteSpace(text) || ".!?".Contains(text[^1]) ? text : text + ".";
    private static string? Prefix(string prefix, string? value) => string.IsNullOrWhiteSpace(value) ? null : prefix + value;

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

    public static string PdfNote(string language, int page) => language switch
    {
        "ar" => $"تم التحقق من المقطع المختار في ملف PDF المرفوع، الصفحة {page}.",
        "ku" => $"پارچە دەقە هەڵبژێردراوەکە لە لاپەڕەی {page}ی PDFە بارکراوەکە پشکنرا.",
        "zh" => $"所选摘录已在上传的 PDF 第 {page} 页核对。",
        _ => $"Selected passage verified in the uploaded PDF, p. {page}.",
    };

    public static string AbstractNote(string language) => language switch
    {
        "ar" => "تمت مراجعة الملخص فقط. لم يُطّلع على النص الكامل في مساحة العمل هذه.",
        "ku" => "تەنها پوختەکە پێداچوونەوەی بۆ کراوە. دەقی تەواو لەم شوێنەی کارکردنەدا نەخوێندراوەتەوە.",
        _ => "Abstract reviewed. The full text was not accessed in this workspace.",
    };
}
