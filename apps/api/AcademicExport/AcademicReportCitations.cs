using System.Globalization;
using Taslim.Api.AcademicWorkflow;

namespace Taslim.Api.AcademicExport;

/// <summary>One mapping from the immutable source ledger to the citations printed in both formats.</summary>
public sealed class AcademicReportCitations
{
    private readonly Dictionary<string, AcademicReportSourceRow> byId;
    private readonly Dictionary<string, int> numbers;
    private readonly Dictionary<string, string> authors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> yearSuffix = new(StringComparer.Ordinal);
    private readonly AcademicCitationStyle? style;
    public bool Scholarly => style.HasValue;
    public IReadOnlyList<AcademicReportSourceRow> References { get; }

    public AcademicReportCitations(AcademicSavedReport report)
    {
        byId = report.Sources.ToDictionary(row => row.CitationId, StringComparer.Ordinal);
        var styles = report.Sources.Select(row => row.ScholarlyCitation?.Style).Distinct().ToArray();
        style = styles.Length == 1 ? styles[0] : null;
        var order = report.CitedCitationIds.Concat(report.Sources.Select(row => row.CitationId)).Distinct(StringComparer.Ordinal).ToArray();
        numbers = order.Select((id, i) => (id, number: i + 1)).ToDictionary(pair => pair.id, pair => pair.number, StringComparer.Ordinal);
        References = !Scholarly ? report.Sources : IsNumbered
            ? report.Sources.OrderBy(row => numbers[row.CitationId]).ToArray()
            : report.Sources.OrderBy(row => row.ScholarlyCitation!.ReferenceText, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Title, StringComparer.Ordinal).ToArray();
        if (style is AcademicCitationStyle.Apa7 or AcademicCitationStyle.Harvard or AcademicCitationStyle.Chicago)
        {
            foreach (var row in References) authors[row.CitationId] = row.ScholarlyCitation!.InTextAuthor!;
            if (style == AcademicCitationStyle.Apa7) DistinguishApaAuthors();
            // Resolve the final *visible* label. This also handles repeated works, authors with
            // identical initials, and previously saved style-aware records without name components.
            foreach (var group in References.GroupBy(row => (authors[row.CitationId].ToUpperInvariant(), row.PublishedYear))
                .Where(group => group.Count() > 1))
            {
                var index = 0;
                foreach (var row in group.OrderBy(row => row.Title, StringComparer.OrdinalIgnoreCase))
                    yearSuffix[row.CitationId] = AlphabeticalSuffix(index++);
            }
        }
    }

    private void DistinguishApaAuthors()
    {
        var named = References.Where(row => row.ScholarlyCitation!.AuthorFamilies is { Length: > 0 }).ToArray();
        var names = named.ToDictionary(row => row.CitationId, row => row.ScholarlyCitation!.AuthorFamilies!.ToArray());
        // APA distinguishes first authors sharing a surname with their supplied initials, even
        // when their works have different dates. Group authors never acquire personal initials.
        foreach (var group in named.GroupBy(row => names[row.CitationId][0], StringComparer.OrdinalIgnoreCase))
        {
            if (group.Select(row => row.ScholarlyCitation!.LeadInitials).Where(initials => initials is not null)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2) continue;
            foreach (var row in group)
            {
                if (row.ScholarlyCitation!.LeadInitials is not { } initials) continue;
                names[row.CitationId][0] = initials + " " + names[row.CitationId][0];
                authors[row.CitationId] = ApaAuthors(names[row.CitationId], 1);
            }
        }
        foreach (var group in named.GroupBy(row => (authors[row.CitationId].ToUpperInvariant(), row.PublishedYear)))
        {
            var works = group.ToArray();
            if (works.Length < 2) continue;
            foreach (var row in works)
            {
                var own = names[row.CitationId];
                if (own.Length < 3) continue;
                var others = works.Select(work => names[work.CitationId]).Where(list =>
                    !list.SequenceEqual(own, StringComparer.OrdinalIgnoreCase)).ToArray();
                if (others.Length == 0) continue;
                var count = 1;
                while (count < own.Length && others.Any(list =>
                    list.Take(count).SequenceEqual(own.Take(count), StringComparer.OrdinalIgnoreCase))) count++;
                authors[row.CitationId] = ApaAuthors(own, count);
            }
        }
    }

    private static string ApaAuthors(string[] names, int count)
    {
        if (names.Length == 1) return names[0];
        if (names.Length == 2) return string.Join(" & ", names);
        // “et al.” represents more than one other author. If only one name remains, print it.
        if (count >= names.Length - 1) return string.Join(", ", names[..^1]) + ", & " + names[^1];
        return string.Join(", ", names.Take(count)) + (count == 1 ? " et al." : ", et al.");
    }

    private static string AlphabeticalSuffix(int index) =>
        (index >= 26 ? AlphabeticalSuffix(index / 26 - 1) : "") + (char)('a' + index % 26);

    private bool IsNumbered => style is AcademicCitationStyle.Ieee or AcademicCitationStyle.Vancouver;

    public string? PublicLink(AcademicReportSourceRow row)
    {
        if (!Scholarly) return null;
        var url = row.ScholarlyCitation?.Doi is { } doi ? $"https://doi.org/{doi}" : row.Url;
        return Taslim.Api.Research.ResearchCitationUrlPolicy.IsSafe(url) ? url : null;
    }

    public string BibliographyLine(AcademicReportSourceRow row)
    {
        if (!Scholarly) return AcademicReportDocxRenderer.BibliographyLine(row);
        var citation = row.ScholarlyCitation!;
        var reference = citation.ReferenceText;
        if (yearSuffix.TryGetValue(row.CitationId, out var suffix) && citation.ReferenceYearOffset is int offset)
        {
            var year = row.PublishedYear ?? "n.d.";
            if (offset >= 0 && offset <= reference.Length && reference.AsSpan(offset).StartsWith(year, StringComparison.Ordinal))
                reference = reference.Insert(offset + year.Length, suffix);
        }
        var prefix = style switch
        {
            AcademicCitationStyle.Ieee => $"[{numbers[row.CitationId]}] ",
            AcademicCitationStyle.Vancouver => $"{numbers[row.CitationId]}. ",
            _ => "",
        };
        var locator = citation.Doi is not null ? $"https://doi.org/{citation.Doi}" :
            citation.Isbn is not null ? $"ISBN {citation.Isbn}" : row.Url;
        return (prefix + reference + " " + locator).TrimEnd();
    }

    public IEnumerable<(string Text, bool Italic)> BibliographyRuns(AcademicReportSourceRow row)
    {
        var line = BibliographyLine(row);
        var italic = row.ScholarlyCitation?.ItalicTitleAndVolume;
        var reference = row.ScholarlyCitation?.ReferenceText;
        // Find the title in the reference proper, never in its DOI/URL.
        var offset = string.IsNullOrEmpty(italic) || reference is null ? -1 : reference.LastIndexOf(italic, StringComparison.Ordinal);
        if (offset >= 0 && yearSuffix.TryGetValue(row.CitationId, out var suffix) && row.ScholarlyCitation?.ReferenceYearOffset < offset)
            offset += suffix.Length;
        if (offset < 0 || italic is null || line.IndexOf(italic, offset, StringComparison.Ordinal) != offset)
        {
            yield return (line, false);
            yield break;
        }
        if (offset > 0) yield return (line[..offset], false);
        yield return (italic!, true);
        if (offset + italic!.Length < line.Length) yield return (line[(offset + italic.Length)..], false);
    }

    public string Markers(IReadOnlyList<string> ids)
    {
        if (!Scholarly) return AcademicReportDocxRenderer.CitationMarkers(ids);
        if (ids.Count == 0) return "";
        var sources = ids.Distinct(StringComparer.Ordinal).Select(id => byId[id]);
        if (IsNumbered)
        {
            var numbered = sources.OrderBy(row => numbers[row.CitationId]).Select(row =>
            {
                var n = numbers[row.CitationId].ToString(CultureInfo.InvariantCulture);
                var page = row.ScholarlyCitation!.ReviewedPdfPage;
                return page is null ? n : style == AcademicCitationStyle.Ieee ? $"{n}, p. {page}" : $"{n} p. {page}";
            });
            return style == AcademicCitationStyle.Ieee ? "[" + string.Join("], [", numbered) + "]"
                : "(" + string.Join(", ", numbered) + ")";
        }
        var entries = sources.Select(row =>
        {
            var citation = row.ScholarlyCitation!;
            var author = authors.GetValueOrDefault(row.CitationId, citation.InTextAuthor!);
            var page = citation.ReviewedPdfPage;
            var year = (row.PublishedYear ?? "n.d.") + yearSuffix.GetValueOrDefault(row.CitationId, "");
            return style switch
            {
                AcademicCitationStyle.Chicago => $"{author} {year}" + (page is null ? "" : $", {page}"),
                AcademicCitationStyle.Mla9 => author + (page is null ? "" : $" {page}"),
                _ => $"{author}, {year}" + (page is null ? "" : $", p. {page}"),
            };
        }).Order(StringComparer.OrdinalIgnoreCase);
        return "(" + string.Join("; ", entries) + ")";
    }

    public string WithCitations(string? text, IReadOnlyList<string> ids)
    {
        if (!Scholarly) return AcademicReportDocxRenderer.WithCitations(text, ids);
        if (string.IsNullOrWhiteSpace(text) || ids.Count == 0) return text ?? "";
        var prose = text.TrimEnd();
        var marker = Markers(ids);
        if (prose.EndsWith('.')) return prose[..^1] + " " + marker + ".";
        return prose + " " + marker + ".";
    }

    public IEnumerable<string> CitedPassages(AcademicReportBlockModel block)
    {
        if (block.CitationIds.Count == 0) yield break;
        if (block.Type.ToLowerInvariant() is "bullets" or "numbered_list" && block.Items is { Count: > 0 })
        {
            foreach (var item in block.Items) yield return WithCitations(item, block.CitationIds);
        }
        else if (!string.IsNullOrWhiteSpace(block.Text)) yield return WithCitations(block.Text, block.CitationIds);
        else yield return Markers(block.CitationIds);
    }
}
