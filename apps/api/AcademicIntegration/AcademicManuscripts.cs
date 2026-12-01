using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Taslim.Api.AcademicExport;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.AcademicTemplates;
using Taslim.Api.Domain;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicManuscriptChapterDto(string Id, string Heading, int TargetWords, string Text, int WordCount);
public sealed record AcademicManuscriptSourceDto(string Id, string Title, string Label);
public sealed record AcademicManuscriptDto(Guid ProjectId, string Title, string Language, long Revision, int TargetWords,
    int WordCount, IReadOnlyList<AcademicManuscriptChapterDto> Chapters, IReadOnlyList<AcademicManuscriptSourceDto> Sources);

internal static partial class AcademicManuscripts
{
    internal const int MaximumChapterCharacters = 600_000;
    internal const int MaximumManuscriptCharacters = 2_000_000;
    internal const int MaximumTargetWords = 100_000;

    [GeneratedRegex(@"\[\[cite:([A-Za-z0-9_-]{1,64})\]\]", RegexOptions.CultureInvariant)]
    internal static partial Regex CitationToken();

    internal static AcademicManuscriptDto Read(AcademicWorkflowSnapshot project)
    {
        var manuscript = project.Manuscript ?? Initial(project);
        var weights = manuscript.Chapters.Count == 6 ? new[] { 4, 10, 6, 9, 8, 3 } : Enumerable.Repeat(1, manuscript.Chapters.Count).ToArray();
        var totalWeight = weights.Sum();
        var allocated = 0;
        var cumulative = 0;
        var chapters = manuscript.Chapters.Select((chapter, index) =>
        {
            cumulative += weights[index];
            var end = (int)Math.Round((double)manuscript.TargetWords * cumulative / totalWeight, MidpointRounding.AwayFromZero);
            var budget = end - allocated;
            allocated = end;
            return new AcademicManuscriptChapterDto(chapter.Id, chapter.Heading, budget, chapter.Text, CountWords(chapter.Text));
        }).ToArray();
        return new(project.ProjectId, AcademicReportPayload.Title(project), project.Request.Language, project.Revision,
            manuscript.TargetWords, chapters.Sum(ch => ch.WordCount), chapters, ReviewedSources(project)
                .Select(s => new AcademicManuscriptSourceDto(s.SourceId, s.Title, string.Join(" · ", s.Authors.Take(1)
                    .Concat(s.PublicationYear is int year ? [year.ToString(CultureInfo.InvariantCulture)] : [])))).ToArray());
    }

    private static AcademicManuscriptState Initial(AcademicWorkflowSnapshot project)
    {
        // The source-review report has its own export. Its screening notes and unperformed methods
        // are not prose the student has written in the dissertation.
        var outline = project.Request.Deliverable == AcademicDeliverable.Dissertation
            ? project.Plan?.ChapterOutline ?? project.Request.TargetChapterHeadings : [];
        if (outline.Count == 0) outline = AcademicDissertationOutline.Headings(project.Request.Level, project.Request.Language);
        var chapters = outline.Select((heading, index) => new AcademicManuscriptChapter($"chapter-{index + 1}", heading, "")).ToArray();
        return new(Math.Min(20_000, project.Request.UniversityWordLimit ?? 20_000), chapters);
    }

    internal static IEnumerable<AcademicSourceRecord> ReviewedSources(AcademicWorkflowSnapshot project) =>
        ReviewedPassages(project).Select(row => row.Source).GroupBy(source => source.SourceId, StringComparer.Ordinal)
            .Select(works => works.FirstOrDefault(s => s.ReviewedPdf is not null) ?? works.First());

    internal static IEnumerable<(AcademicSourceRecord Source, AcademicEvidenceItem Evidence)> ReviewedPassages(AcademicWorkflowSnapshot project)
    {
        var included = project.IncludedSourceIds;
        var eligible = project.Sources.Where(s => included.Contains(s.SourceId) &&
            AcademicScreenStageHandler.ExclusionReason(project, s) is null).ToDictionary(s => s.SourceId, StringComparer.Ordinal);
        foreach (var item in project.Evidence)
            if (!string.IsNullOrWhiteSpace(item.Content) && eligible.TryGetValue(item.SourceId, out var source))
                yield return (source, item);
        foreach (var entry in project.ManuscriptSources)
            if (entry.Evidence.SourceId == entry.Source.SourceId && entry.Evidence.Verbatim &&
                AcademicScreenStageHandler.ExclusionReason(project, entry.Source) is null &&
                AcademicPdfEvidence.Supports(entry.Source, entry.Evidence.Content, entry.Evidence.Locator))
                yield return (entry.Source, entry.Evidence);
    }

    internal static int CountWords(string text)
    {
        var count = 0;
        var inWord = false;
        var joined = false;
        foreach (var rune in CitationToken().Replace(text, " ").EnumerateRunes())
        {
            if (rune.Value is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF)
            {
                count++;
                inWord = joined = false;
            }
            else if (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or
                     UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber)
            {
                if (!inWord) count++;
                inWord = true;
                joined = false;
            }
            else if (inWord && !joined && rune.Value is 0x2019 or '\'' or '-') joined = true;
            else inWord = joined = false;
        }
        return count;
    }

    internal static string? ValidateText(string text, IReadOnlySet<string> allowed)
    {
        if (text.Length > MaximumChapterCharacters) return "This chapter exceeds the character limit.";
        try { XmlConvert.VerifyXmlChars(text); }
        catch (XmlException) { return "The chapter contains a control character that cannot be exported."; }
        foreach (var match in CitationToken().Matches(text).Cast<Match>())
            if (!allowed.Contains(match.Groups[1].Value)) return "One of the citations has no reviewed source in this project.";
        return CitationToken().Replace(text, "").Contains("[[cite:", StringComparison.OrdinalIgnoreCase)
            ? "One of the citation markers is incomplete." : null;
    }

    internal static AcademicSavedReport Export(AcademicWorkflowSnapshot project, AcademicManuscriptDto manuscript)
    {
        if (manuscript.WordCount == 0)
            throw new AcademicSavedReportException("ACADEMIC_MANUSCRIPT_EMPTY", "Write and save a passage before exporting.");
        var sources = ReviewedSources(project).ToDictionary(s => s.SourceId, StringComparer.Ordinal);
        var allowed = sources.Keys.ToHashSet(StringComparer.Ordinal);
        var cited = new List<string>();
        var distinctIds = new HashSet<string>(StringComparer.Ordinal);
        var sections = manuscript.Chapters.Select(chapter =>
        {
            if (ValidateText(chapter.Text, allowed) is { } error)
                throw new AcademicSavedReportException("ACADEMIC_MANUSCRIPT_CITATION", error);
            var blocks = chapter.Text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => !string.IsNullOrWhiteSpace(line)).Select(line =>
            {
                var ids = CitationToken().Matches(line).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();
                foreach (var id in ids)
                    if (distinctIds.Add(id)) cited.Add(id);
                return new AcademicReportBlockModel("paragraph", line, null, null, ids, InlineCitations: true);
            }).ToArray();
            return new AcademicReportSectionModel(chapter.Heading, blocks);
        }).ToArray();
        // This projection is ephemeral. Long manuscripts live in the revisioned project, outside the short generation-result column.
        var job = new GenerationJob
        {
            Id = project.ProjectId, WorkspaceId = project.WorkspaceId, RequestId = $"academic-project:{project.ProjectId:N}",
            CreatedAt = project.CreatedAtUtc, CompletedAt = project.UpdatedAtUtc,
            // Hash raw persisted text directly. Formatting objects neither consume the legacy result size
            // allowance nor alter manuscript identity between Word and PDF.
            ResultJson = JsonSerializer.Serialize(new { manuscript.Title, manuscript.Language,
                chapters = manuscript.Chapters.Select(ch => new { ch.Heading, ch.Text }) }, AcademicReportPayload.Json),
        };
        try
        {
            var rows = sources.Values.Where(s => distinctIds.Contains(s.SourceId))
                .Select((source, index) => AcademicWorkflowReport.Reference(project, source, job, index + 1)).ToArray();
            var language = manuscript.Language.Split('-', '_')[0].Equals("zh", StringComparison.OrdinalIgnoreCase)
                ? "zh" : AcademicRtlPolicy.NormalizeLanguage(manuscript.Language);
            var holdings = ReviewedPassages(project).ToLookup(item => item.Source.SourceId, StringComparer.Ordinal);
            var ledger = AcademicSavedReportReader.ReadSources(job, rows, language)
                .Select(row => WithHoldings(row, holdings[row.CitationId].Select(h => h.Source), language)).ToArray();
            var labels = AcademicSavedReport.LabelsFor(language);
            return new AcademicSavedReport
            {
                JobId = job.Id, Title = manuscript.Title, Language = language, ExecutiveSummary = "", Conclusion = "",
                Sections = sections, Sources = ledger, CitedCitationIds = cited, GeneratedAtUtc = project.UpdatedAtUtc,
                Labels = labels with { IntegrityNote = language switch
                {
                    "ar" => "توضح الملاحظة بجانب كل مرجع المواد التي تمت مراجعتها.",
                    "ku" => "تێبینیی تەنیشت هەر سەرچاوەیەک ئەو ماددەیە دیاری دەکات کە پێداچوونەوەی بۆ کراوە.",
                    "zh" => "每条参考文献附有已查阅材料的说明。",
                    _ => "The note beside each reference identifies the material reviewed.",
                } },
                SourceContentHash = AcademicSavedReportReader.ComputeHash(job, ledger),
            };
        }
        catch (InvalidOperationException)
        {
            throw new AcademicSavedReportException("ACADEMIC_MANUSCRIPT_CITATION", "A cited record has no verifiable source or reviewed passage.");
        }
    }
    private static AcademicReportSourceRow WithHoldings(AcademicReportSourceRow row, IEnumerable<AcademicSourceRecord> holdings, string language)
    {
        var pages = holdings.Where(s => s.ReviewedPdf is not null).Select(s => s.ReviewedPdf!.PageNumber).Distinct().Order().ToArray();
        var hasAbstract = holdings.Any(s => s.ReviewedPdf is null);
        if (pages.Length == 0 || pages.Length == 1 && !hasAbstract || row.ScholarlyCitation is not { } citation) return row;
        // The marker identifies a work, so multiple reviewed holdings cannot imply a single quoted page.
        // Keep every known page in the bibliography note and render an ordinary work-level marker.
        var notes = pages.Select(page => AcademicScholarlyCitation.PdfNote(language, page)).ToList();
        if (hasAbstract) notes.Add(AcademicScholarlyCitation.AbstractReviewedAlongsidePdf(language));
        if (citation.NeedsAuthorReview) notes.Add(AcademicScholarlyCitation.AuthorReviewNote(language));
        return row with { AccessNote = string.Join(" ", notes), ScholarlyCitation = citation with
        {
            ReviewedPdfPage = null, ReviewedPdfPages = pages, AlsoReviewedAbstract = hasAbstract,
        } };
    }

}
