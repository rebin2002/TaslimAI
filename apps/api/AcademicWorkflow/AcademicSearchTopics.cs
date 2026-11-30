using System.Text;
using System.Text.RegularExpressions;
using Taslim.Api.AcademicSources;
using CatalogRecord = Taslim.Api.AcademicSources.AcademicSourceRecord;

namespace Taslim.Api.AcademicWorkflow;

/// <summary>Use the student's subject terms independently of geography. Population, methodology and time
/// remain eligibility criteria in the approved plan; they do not become free-floating catalog searches.</summary>
internal sealed partial class AcademicSearchTopics
{
    private readonly string[] keywords;
    private readonly string[][] terms;
    private readonly HashSet<string> geography;
    private static readonly HashSet<string> Connectives = new(StringComparer.OrdinalIgnoreCase)
        { "a", "an", "and", "as", "at", "by", "for", "from", "in", "of", "on", "or", "the", "to", "with", "what", "when", "where", "which", "why", "how", "do", "does", "did", "is", "are", "has", "have", "في", "من", "على", "و", "لە", "وە" };

    public AcademicSearchTopics(IReadOnlyList<string> keywords, string? geographicScope)
    {
        geography = Words(geographicScope ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        this.keywords = keywords.Select(k => k.Trim()).Where(k => Words(k).Any(IsSubjectWord))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        terms = this.keywords.Select(k => Words(k).Where(IsSubjectWord).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).ToArray();
    }

    private bool IsSubjectWord(string word) => !geography.Contains(word) && !Connectives.Contains(word);

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    private static IEnumerable<string> Words(string text) =>
        WordPattern().Matches(text.Normalize(NormalizationForm.FormKC)).Select(m => m.Value.ToLowerInvariant());

    public IReadOnlyList<string> Queries(AcademicWorkflowRequest brief)
    {
        // Keep complete terms and words. A long intake must never produce a second query that
        // begins halfway through a sentence about whom to interview or how to analyse it.
        var lead = keywords.FirstOrDefault() ?? string.Join(" ", Words(brief.ResearchQuestion)
            .Where(IsSubjectWord).Take(12));
        if (string.IsNullOrWhiteSpace(lead)) lead = brief.ResearchQuestion.Trim();
        var queries = new List<string>();
        void Add(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var bounded = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (bounded.Length > 500)
            {
                var cut = bounded.LastIndexOf(' ', 499);
                bounded = bounded[..(cut > 0 ? cut : char.IsHighSurrogate(bounded[499]) ? 499 : 500)];
            }
            if (!queries.Contains(bounded, StringComparer.OrdinalIgnoreCase)) queries.Add(bounded);
        }

        if (!string.IsNullOrWhiteSpace(brief.GeographicScope)) Add(lead + " " + brief.GeographicScope);
        Add(lead);
        if (keywords.Length > 1) Add(string.Join(" ", keywords.Skip(1).Take(2)));
        return queries;
    }

    public int Relevance(CatalogRecord record) => Relevance(record.Title, record.Abstract);

    public int Relevance(string title, string? abstractText)
    {
        // With no subject keywords in the plan, retain the catalog's own ordering.
        if (terms.Length == 0) return 1;
        var text = title + " " + abstractText;
        var words = Words(text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normalized = text.Normalize(NormalizationForm.FormKC);
        var score = 0;
        var secondarySingletons = 0;
        foreach (var term in terms)
        {
            var hits = term.Count(word => words.Contains(word) || (ContainsUnsegmentedScript(word) &&
                normalized.Contains(word, StringComparison.OrdinalIgnoreCase)));
            if (hits == 1 && term.Length == 1 && terms[0].Length > 1)
                secondarySingletons++;
            else if (hits == term.Length) score += hits + 2;
            else if (hits >= 2) score += hits;
            // Metadata-only matches stay visible as reading leads; they cannot supply evidence.
            else if (hits == 1 && string.IsNullOrWhiteSpace(abstractText)) score++;
        }
        if (score == 0 && secondarySingletons <= 1) return 0;
        // Location breaks close matches only after the subject itself has qualified.
        var locationHits = geography.Count(word => !Connectives.Contains(word) && words.Contains(word));
        return score + secondarySingletons + Math.Min(locationHits, 2);
    }

    private static bool ContainsUnsegmentedScript(string word) => word.Any(c =>
        c is >= '\u3400' and <= '\u9fff' or >= '\u3040' and <= '\u30ff' or >= '\u0e00' and <= '\u0e7f');
}
