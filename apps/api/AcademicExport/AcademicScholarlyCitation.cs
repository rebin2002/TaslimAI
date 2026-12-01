using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Taslim.Api.AcademicEvidence.Domain;
using Taslim.Api.AcademicEvidence.Normalization;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;
using AcademicByline = Taslim.Api.AcademicSources.AcademicByline;

namespace Taslim.Api.AcademicExport;

/// <summary>Verified bibliographic fields stored alongside the research source for a workflow report.</summary>
public sealed record AcademicScholarlyCitation(string Title, string ReferenceText, string? Doi, string? Isbn, string? SourceAccessNote)
{
    // Older reports omit this field and retain their original export fingerprints.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReviewedPdfPage { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? ReviewedPdfPages { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AlsoReviewedAbstract { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicCitationStyle? Style { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InTextAuthor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthorIdentity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReferenceYearOffset { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItalicTitleAndVolume { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? AuthorFamilies { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LeadInitials { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NeedsAuthorReview { get; init; }

    public static AcademicScholarlyCitation FromSource(AcademicSourceRecord source, AcademicCitationStyle style)
    {
        // Keep catalogue names intact when their components cannot be determined. No invented
        // author, date, page number, journal, or edition may enter the reference.
        var names = source.AuthorByline is { Count: > 0 } byline
            ? byline.Where(name => !string.IsNullOrWhiteSpace(name.Display)).ToList()
            : source.Authors.Where(name => !string.IsNullOrWhiteSpace(name)).Select(ReadLegacyName).ToList();
        var displayAuthors = new List<string>();
        var length = 0;
        var limit = style == AcademicCitationStyle.Vancouver ? 6 : 20;
        foreach (var raw in names)
        {
            if (displayAuthors.Count == limit || length + raw.Display.Length > 2_000) break;
            displayAuthors.Add(FormatName(raw, style));
            length += raw.Display.Length + 2;
        }
        if (style == AcademicCitationStyle.Apa7 && names.Count > 20 && displayAuthors.Count == 20)
        {
            displayAuthors[^1] = "… " + FormatName(names[^1], style);
        }
        else if (displayAuthors.Count < names.Count) displayAuthors.Add("et al.");
        var authors = string.Join(", ", displayAuthors);
        if (style == AcademicCitationStyle.Apa7 && displayAuthors.Count > 1 && displayAuthors.Count == names.Count)
            authors = string.Join(", ", displayAuthors.Take(displayAuthors.Count - 1)) + ", & " + displayAuthors[^1];

        var year = source.PublicationYear?.ToString(CultureInfo.InvariantCulture) ?? "n.d.";
        var isBook = source.SourceType is "book" or "edited_volume";
        var publication = isBook ? source.Publisher : source.ContainerTitle;
        var volumeIssue = source.Volume + (string.IsNullOrWhiteSpace(source.Issue) ? "" : $"({source.Issue})");
        var pages = AcademicSources.AcademicSourceIdentity.NormalizePageRange(source.PageRange);
        var serial = Join(", ", publication, volumeIssue, pages);
        var title = source.Title;
        var reference = style switch
        {
            AcademicCitationStyle.Harvard => Join(" ", authors, $"({year})", End(title), End(serial)),
            AcademicCitationStyle.Chicago => Join(" ", End(authors), isBook ? End(title) : $"“{End(title)}”",
                End(Join(", ", publication, volumeIssue, pages, year))),
            AcademicCitationStyle.Ieee => End(Join(", ", authors, isBook ? title : $"“{title}”", publication,
                Prefix("vol. ", source.Volume), Prefix("no. ", source.Issue), Prefix("pp. ", pages), year)),
            AcademicCitationStyle.Mla9 => Join(" ", End(authors), isBook ? End(title) : $"“{End(title)}”",
                End(Join(", ", publication, Prefix("vol. ", source.Volume), Prefix("no. ", source.Issue), year, Prefix("pp. ", pages)))),
            AcademicCitationStyle.Vancouver => Join(" ", End(authors), End(title), End(publication),
                End(year + (volumeIssue.Length == 0 ? "" : ";" + volumeIssue) +
                    (string.IsNullOrWhiteSpace(pages) ? "" : ":" + pages))),
            _ => Join(" ", End(authors), $"({year}).", End(title), End(serial)),
        };
        var families = names.Select(name => name.Family ?? name.Display).ToArray();
        var inText = families.Length switch
        {
            0 => isBook ? title : $"“{title}”",
            1 => families[0],
            2 => string.Join(style == AcademicCitationStyle.Apa7 ? " & " : " and ", families),
            _ => families[0] + " et al.",
        };
        if (names.Count == 0 && style == AcademicCitationStyle.Apa7)
            reference = Join(" ", End(title), $"({year}).", End(serial));
        var dateToken = style == AcademicCitationStyle.Chicago ? year + "." : "(" + year + ")";
        var dateIndex = style == AcademicCitationStyle.Chicago ? reference.LastIndexOf(dateToken, StringComparison.Ordinal)
            : reference.IndexOf(dateToken, StringComparison.Ordinal);
        return new(title, reference,
            source.IdentifierKind == AcademicIdentifierKind.Doi && AcademicIdentifierValidator.IsValidDoi(source.IdentifierValue)
                ? source.IdentifierValue : null,
            source.IdentifierKind == AcademicIdentifierKind.Isbn && AcademicIdentifierValidator.IsValidIsbn(source.IdentifierValue)
                ? source.IdentifierValue : null,
            // An older record may describe broader holdings, but this workflow reviewed only its abstract.
            source.AccessLevel == AcademicAccessLevel.Abstract ? source.AccessNote : null)
        {
            ReviewedPdfPage = source.ReviewedPdf?.PageNumber, Style = style, InTextAuthor = inText,
            NeedsAuthorReview = style == AcademicCitationStyle.Apa7 && source.AuthorByline is not { Count: > 0 }
                && names.Any(author => author.Family is null && !IsGroup(author.Display)
                    && author.Display.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3),
            AuthorFamilies = style == AcademicCitationStyle.Apa7 && families.Length > 0 ? families.Take(21).ToArray() : null,
            LeadInitials = style == AcademicCitationStyle.Apa7 && names.FirstOrDefault()?.Given is { Length: > 0 } given
                ? Initials(given) : null,
            AuthorIdentity = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(names.Count == 0 ? title : string.Join("\u001f", names.Select(name => name.Display))))),
            ItalicTitleAndVolume = style != AcademicCitationStyle.Apa7 ? null : isBook ? title :
                string.IsNullOrEmpty(publication) ? source.Volume : Join(", ", publication, source.Volume),
            ReferenceYearOffset = dateIndex < 0 ? null : dateIndex + (style == AcademicCitationStyle.Chicago ? 0 : 1),
        };
    }

    private static bool IsGroup(string raw) => raw.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
        .Any(word => word.ToLowerInvariant() is "university" or "organisation" or "organization" or "authority" or "ministry" or "agency" or "association" or "committee" or "bank" or "institute" or "consortium");

    private static AcademicByline ReadLegacyName(string raw)
    {
        var text = raw.Trim();
        if (IsGroup(text)) return new(text);
        var explicitName = AcademicByline.FromEnteredName(text);
        if (explicitName.Family is not null || text.Contains(',')) return explicitName;
        var parsed = AuthorNameNormalizer.Parse(text, AuthorRole.Author);
        if (parsed?.GivenNames is not { Length: > 0 } givenNames) return new(text);
        var given = givenNames.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = parsed.DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // In a three-or-more-token byline, a second unabbreviated name might be a family name.
        // Retain the written name intact unless the given span is unambiguous (initials or one name).
        if (words.Length > 2 && given.Skip(1).Any(word => word.TrimEnd('.').Length > 1)) return new(text);
        var family = string.Join(' ', words.Skip(given.Length));
        return family.Length == 0 ? new(text) : new(text, family, givenNames);
    }

    private static string Initials(string given) => string.Join(" ",
        given.Split([' ', '.'], StringSplitOptions.RemoveEmptyEntries).Select(word => string.Join("-",
            word.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(part => StringInfo.GetNextTextElement(part) + "."))));

    private static string FormatName(AcademicByline author, AcademicCitationStyle style)
    {
        if (author.Family is null || style is AcademicCitationStyle.Chicago or AcademicCitationStyle.Mla9) return author.Display;
        if (string.IsNullOrWhiteSpace(author.Given)) return author.Family;
        var initials = Initials(author.Given);
        if (style == AcademicCitationStyle.Vancouver) return author.Family + " " + string.Concat(initials.Where(char.IsLetter));
        return style == AcademicCitationStyle.Ieee ? initials + " " + author.Family : author.Family + ", " + initials;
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

    internal static string AbstractReviewedAlongsidePdf(string language) => language switch
    {
        "ar" => "تمت مراجعة مقطع من الملخص أيضًا.",
        "ku" => "هەروەها پێداچوونەوە بە پارچەیەک لە پوختەکە کراوە.",
        "zh" => "另已核对一段摘要。",
        _ => "A passage from the abstract was also reviewed.",
    };

    public static string AuthorReviewNote(string language) => language switch
    {
        "ar" => "أُبقيت الأسماء ذات أسماء العائلة غير المؤكدة كما وردت. تحقّق من قائمة المؤلفين في المنشور لاستكمال مرجع APA.",
        "ku" => "ناوەکان بەو شێوەیەی تۆمار کراون پارێزراون. بۆ تەواوکردنی سەرچاوەی APA، ناوی خێزانی لە بڵاوکراوەکە بپشکنە.",
        "zh" => "无法确定姓氏的作者保留原署名。请对照出版物核实姓氏，以完善 APA 引用。",
        _ => "Some family names could not be confirmed. Check the recorded byline against the publication to complete the APA reference.",
    };

    public static string AbstractNote(string language) => language switch
    {
        "zh" => "仅审阅了摘要，未在本工作区查阅全文。",
        "ar" => "تمت مراجعة الملخص فقط. لم يُطّلع على النص الكامل في مساحة العمل هذه.",
        "ku" => "تەنها پوختەکە پێداچوونەوەی بۆ کراوە. دەقی تەواو لەم شوێنەی کارکردنەدا نەخوێندراوەتەوە.",
        _ => "Abstract reviewed. The full text was not accessed in this workspace.",
    };
}
