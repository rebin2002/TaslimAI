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
    private readonly string[] fallbackWords;
    private readonly string[] recurringSecondary;
    private readonly string[][] placeNames;
    private static readonly HashSet<string> Connectives = new(StringComparer.OrdinalIgnoreCase)
        { "a", "an", "and", "as", "at", "by", "for", "from", "in", "of", "on", "or", "the", "to", "with", "what", "when", "where", "which", "why", "how", "do", "does", "did", "is", "are", "has", "have", "في", "من", "على", "و", "لە", "وە" };

    // These words frame a research question. A deliberately supplied keyword stays literal.
    private static readonly HashSet<string> QuestionFraming = new(StringComparer.OrdinalIgnoreCase)
    {
        "study", "studies", "research", "evidence", "evaluate", "evaluates", "evaluated",
        "examine", "examines", "examined", "investigate", "investigates", "investigated",
    };

    public AcademicSearchTopics(IReadOnlyList<string> keywords, string? geographicScope, params string?[] fallback)
    {
        var scope = geographicScope?.Trim() ?? "";
        geography = Words(scope).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nested = AcademicPlanSearchQueries.NestedPlace().Match(scope);
        var names = nested.Success ? new[] { nested.Groups[1].Value, nested.Groups[2].Value } : [scope];
        placeNames = names.SelectMany(name => name.Split([',', ';', '/'], StringSplitOptions.TrimEntries))
            .Select(name => Words(name).Where(word => !Connectives.Contains(word)).ToArray())
            .Where(name => name.Length > 0).ToArray();
        this.keywords = keywords.Select(k => k.Trim()).Where(k => Words(k).Any(IsSubjectWord))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        terms = this.keywords.Select(k => Words(k).Where(IsSubjectWord).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).ToArray();
        recurringSecondary = terms.Skip(1).SelectMany(term => term).Where(word => !terms[0].Contains(word))
            .GroupBy(word => word, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToArray();
        fallbackWords = terms.Length > 0 ? [] : fallback.OfType<string>()
            .Select(value => QuestionSubjectWords(value).SelectMany(FallbackParts).Distinct(StringComparer.OrdinalIgnoreCase).Take(60).ToArray())
            .FirstOrDefault(words => words.Length > 0) ?? [];

    }

    private bool IsSubjectWord(string word) => !geography.Contains(word) && !Connectives.Contains(word);

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    private static IEnumerable<string> Words(string text) =>
        WordPattern().Matches(text.Normalize(NormalizationForm.FormKC)).Select(m => m.Value.ToLowerInvariant());

    internal IReadOnlyList<string> SubjectPhrases => keywords;
    internal IEnumerable<string> SubjectWords(string text) => Words(text).Where(IsSubjectWord);

    internal IEnumerable<string> QuestionSubjectWords(string text) => SubjectWords(text).Where(word => !QuestionFraming.Contains(word));

    private IEnumerable<string> FallbackParts(string word)
    {
        if (!ContainsUnsegmentedScript(word) || word.Length < 4) return [word];
        // An unsegmented question is not usually repeated verbatim in a title. Match short
        // overlapping runs, omitting runs entirely explained by the stated location.
        return Enumerable.Range(0, word.Length - 2).Select(index => word.Substring(index, 3))
            .Where(part => !geography.Any(place => place.Contains(part, StringComparison.Ordinal)));
    }

    private static bool Matches(string word, HashSet<string> tokens, string content) => tokens.Contains(word) ||
        (ContainsUnsegmentedScript(word) && content.Contains(word, StringComparison.OrdinalIgnoreCase));

    private bool DescribesPlace(HashSet<string> words, string content) => placeNames.Any(name => name.All(word =>
        Matches(CatalogForm(word), words, content) ||
        (word.Length >= 4 && word.All(char.IsAsciiLetter) && words.Contains(word + "i"))));

    internal int GeographicFocus(CatalogRecord record)
    {
        bool Mentions(string text) => DescribesPlace(Words(text).Select(CatalogForm).ToHashSet(StringComparer.OrdinalIgnoreCase), text);
        if (placeNames.Length == 0) return 0;
        if (Mentions(record.Title)) return 2;
        return record.Abstract is { } summary && Mentions(summary) ? 1 : 0;
    }

    public int Relevance(CatalogRecord record)
    {
        var title = record.Title;
        var abstractText = record.Abstract;
        var titleWords = Words(title).Select(CatalogForm).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var text = (title + " " + abstractText).Normalize(NormalizationForm.FormKC);
        var words = Words(text).Select(CatalogForm).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Has(string word, HashSet<string> tokens, string content) => Matches(CatalogForm(word), tokens, content);
        if (terms.Length == 0)
        {
            var fallbackHits = fallbackWords.Count(word => Has(word, words, text));
            if (fallbackHits == 0 || fallbackHits < Math.Min(2, fallbackWords.Length)) return 0;
            return fallbackHits + 2 * fallbackWords.Count(word => Has(word, titleWords, title));
        }

        var lead = terms[0];
        var leadHits = lead.Count(w => Has(w, words, text));
        var leadComplete = leadHits == lead.Length;
        var leadAnchor = Has(lead[0], words, text);
        var secondary = terms.Skip(1).Where(term => term.All(w => Has(w, words, text))).ToArray();
        var local = DescribesPlace(words, text);
        // Repeated terms from different secondary concepts can bridge the primary sector to
        // local research even when the title uses a related word form ("regulations"/"regulatory").
        var anchoredLocal = leadAnchor && recurringSecondary.Any(w => Has(w, words, text) &&
            (local || (Has(lead[0], titleWords, title) && Has(w, titleWords, title))));
        // A place, one word from a compound subject, or an isolated secondary phrase
        // (e.g. "strategic decision-making" in a food market) is insufficient. The same
        // rule applies to records with an abstract and metadata-only reading leads.
        if (!leadComplete && !anchoredLocal && !(leadHits >= 2 && leadAnchor) &&
            !(leadHits > 0 && secondary.Any(term => term.Length > 1)) && secondary.Length < 2) return 0;

        var titleHits = lead.Count(w => Has(w, titleWords, title));
        var score = leadHits + 2 * titleHits + (leadComplete ? 4 : 0) +
            secondary.Sum(term => term.Length + (term.All(w => Has(w, titleWords, title)) ? 3 : 1));
        return score + (anchoredLocal ? 2 : 0) + (local ? 1 : 0);
    }

    private static string CatalogForm(string word)
    {
        if (word.Length < 7 || word.Any(c => c is < 'a' or > 'z')) return word;
        if (word.EndsWith("ies", StringComparison.Ordinal)) return word[..^3] + "y";
        if (word.EndsWith("tions", StringComparison.Ordinal)) return word[..^4];
        if (word.EndsWith("tion", StringComparison.Ordinal) || word.EndsWith("tory", StringComparison.Ordinal))
            return word[..^3];
        return word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) ? word[..^1] : word;
    }

    // This overload assesses passages already attached to reviewed sources. A single
    // passage is narrower than a whole work and need not repeat the primary title words.
    public int Relevance(string title, string? abstractText)
    {
        if (terms.Length == 0) return 1;
        var text = (title + " " + abstractText).Normalize(NormalizationForm.FormKC);
        var words = Words(text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var score = 0;
        var singletons = 0;
        foreach (var term in terms)
        {
            var hits = term.Count(word => Matches(word, words, text));
            if (hits == 1 && term.Length == 1 && terms[0].Length > 1) singletons++;
            else if (hits == term.Length) score += hits + 2;
            else if (hits >= 2) score += hits;
            else if (hits == 1 && string.IsNullOrWhiteSpace(abstractText)) score++;
        }
        if (score == 0 && singletons <= 1) return 0;
        return score + singletons + Math.Min(2, geography.Count(word => !Connectives.Contains(word) && words.Contains(word)));
    }

    private static bool ContainsUnsegmentedScript(string word) => word.Any(c =>
        c is >= '\u3400' and <= '\u9fff' or >= '\u3040' and <= '\u30ff' or >= '\u0e00' and <= '\u0e7f');
}
