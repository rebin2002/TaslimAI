using System.Globalization;
using System.Text.RegularExpressions;

namespace Taslim.Api.AcademicWorkflow;

/// <summary>Builds a cross-source comparison only for explicit, comparable statements.
/// The outcome, qualifiers, comparator and direction must be recoverable from the
/// actual passage. No statistical, causal or quality judgment is inferred.</summary>
internal static partial class AcademicOutcomeComparison
{
    private sealed record Observation(AcademicEvidenceItem Evidence, string Outcome, string ComparisonKey, int Direction, string Verb, string Conditions);

    public static IReadOnlyList<AcademicTheme> Compare(IReadOnlyList<AcademicEvidenceItem> evidence, string language)
        => Compare(evidence, language, null);

    // Older reports may use different evidence or wording. Offer a revision only for
    // a comparison we can reconstruct exactly from the same reviewed passages.
    internal static IReadOnlyDictionary<string, string> WritingAlternatives(IReadOnlyList<AcademicEvidenceItem> evidence,
        IReadOnlyList<AcademicTheme> approvedThemes, string language)
    {
        var approved = approvedThemes.Where(t => t.ThemeId.StartsWith("outcome-comparison-", StringComparison.Ordinal))
            .ToLookup(t => t.ThemeId, StringComparer.Ordinal);
        var edits = new Dictionary<string, string>(StringComparer.Ordinal);
        if (approved.Count == 0) return edits;

        Compare(evidence, language, (theme, revised) =>
        {
            if (approved[theme.ThemeId].Any(saved => saved.Statement == theme.Statement
                && saved.SupportingEvidenceIds.SequenceEqual(theme.SupportingEvidenceIds)
                && saved.ContradictingEvidenceIds.SequenceEqual(theme.ContradictingEvidenceIds)))
                edits[theme.Statement] = revised;
        });
        return edits;
    }

    private static IReadOnlyList<AcademicTheme> Compare(IReadOnlyList<AcademicEvidenceItem> evidence, string language,
        Action<AcademicTheme, string>? offerRevision)
    {
        var comparisons = new List<AcademicTheme>();
        var observations = evidence.Where(e => e.AbstractSection is "Results" or "Interpretation" or "Abstract")
            .Select(Parse).OfType<Observation>();
        foreach (var group in observations.GroupBy(o => o.ComparisonKey, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Select(o => o.Evidence.SourceId).Distinct().Count() < 2) continue;
            // A study reporting a change in both directions cannot be counted on one side
            // of a cross-study comparison unless the underlying conditions are disambiguated.
            if (group.GroupBy(o => o.Evidence.SourceId).Any(work => work.Select(o => o.Direction).Distinct().Count() > 1)) continue;
            var first = group.First();
            var aligned = group.Where(o => o.Direction == first.Direction).ToArray();
            var opposite = group.Where(o => o.Direction != first.Direction &&
                aligned.All(a => a.Evidence.SourceId != o.Evidence.SourceId)).ToArray();
            if (aligned.Select(o => o.Evidence.SourceId).Distinct().Count() < 2 && opposite.Length == 0) continue;
            var statement = (language.Split('-', '_')[0].ToLowerInvariant(), opposite.Length > 0) switch
            {
                ("ar", true) => "اختلف اتجاه النتيجة المبلّغ عنها بشأن «{0}» بين الملخصات التي استخدمت الصياغة نفسها للنتيجة والمقارنة. يلزم فحص العينات وتوقيت القياس قبل الحكم على تعارض الدراستين.",
                ("ar", false) => "اتفقت الملخصات في اتجاه النتيجة المبلّغ عنها بشأن «{0}» في عبارات مقارنة متطابقة الصياغة. لا تكفي الملخصات لتقدير أثر مجمّع.",
                ("ku" or "ckb", true) => "پوختەکان بۆ «{0}» بە هەمان وەسفی ئەنجام و بەراورد، ئاراستەی جیاوازیان تۆمار کردووە. پێش دەرئەنجام لەبارەی ناکۆکییەوە دەبێت نموونە و کاتی پێوانە بپشکنرێن.",
                ("ku" or "ckb", false) => "پوختەکان بۆ «{0}» لە بەراوردی هاوشێوەدا هەمان ئاراستەیان تۆمار کردووە. قەبارەی کاریگەریی گشتی لە پوختەکانەوە دیاری ناکرێت.",
                ("zh", true) => "针对“{0}”，不同摘要在结果和比较条件的措辞相同时报告了相反方向。判断研究是否真正存在分歧仍需核查样本和测量时间。",
                ("zh", false) => "针对“{0}”，不同摘要在比较条件的措辞相同时报告了相同方向。仅凭摘要无法估计合并效应。",
                (_, true) => "The abstracts report opposing findings for “{0}” in otherwise matching outcome statements. Check samples and measurement periods in the full studies before interpreting this as a disagreement between studies.",
                _ => "The abstracts report concordant findings for “{0}” in otherwise matching outcome statements. Their estimates have not been pooled.",
            };
            var reported = opposite.Length == 0 ? $"“{first.Verb}”" : $"“{first.Verb}” / “{opposite[0].Verb}”";
            var details = (language.Split('-', '_')[0].ToLowerInvariant(), first.Conditions.Length > 0) switch
            {
                ("ar", true) => $" الاتجاه المبلّغ عنه: {reported}. سياق المقارنة: «{first.Conditions}».",
                ("ku" or "ckb", true) => $" ئاراستەی باسکراو: {reported}. مەرجی بەراورد: «{first.Conditions}».",
                ("zh", true) => $" 报告的方向为 {reported}。比较条件为“{first.Conditions}”。",
                (_, true) => $" The reported change was {reported} under the stated conditions “{first.Conditions}”.",
                ("ar", false) => $" الاتجاه المبلّغ عنه: {reported}.",
                ("ku" or "ckb", false) => $" ئاراستەی باسکراو: {reported}.",
                ("zh", false) => $" 报告的方向为 {reported}。",
                _ => $" The reported change was {reported}.",
            };
            var theme = new AcademicTheme
            {
                ThemeId = $"outcome-comparison-{comparisons.Count + 1}",
                Statement = string.Format(statement, first.Outcome) + details,
                SupportingEvidenceIds = aligned.Select(o => o.Evidence.EvidenceId).ToArray(),
                ContradictingEvidenceIds = opposite.Select(o => o.Evidence.EvidenceId).ToArray(),
            };
            comparisons.Add(theme);
            offerRevision?.Invoke(theme, string.Format(CultureInfo.InvariantCulture,
                DirectionWriting(language, opposite.Length > 0), first.Outcome) + details);
        }
        AddPercentageComparisons(evidence, language, comparisons, offerRevision);
        return comparisons;
    }

    private sealed record Percentage(AcademicEvidenceItem Evidence, string Outcome, string Key, decimal Value, string PrintedValue);

    private static void AddPercentageComparisons(IReadOnlyList<AcademicEvidenceItem> evidence, string language,
        List<AcademicTheme> comparisons, Action<AcademicTheme, string>? offerRevision)
    {
        var values = new List<Percentage>();
        foreach (var item in evidence.Where(e => e.AbstractSection is "Results" or "Interpretation" or "Abstract"))
        {
            var match = ExplicitPercentage().Match(item.Content.Trim().TrimEnd('.'));
            if (!match.Success) continue;
            var outcome = match.Groups["outcome"].Value;
            var tail = match.Groups["tail"].Value.Trim();
            if (Qualifier().IsMatch(outcome + " " + tail) || tail.IndexOfAny([';', ',', ':', '%']) >= 0) continue;
            var numeric = match.Groups["value"].Value;
            if (!decimal.TryParse(numeric, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || value > 100) continue;
            values.Add(new(item, outcome, outcome + "|" + tail, value, numeric + "%"));
        }
        foreach (var group in values.GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Select(v => v.Evidence.SourceId).Distinct().Count() < 2) continue;
            var ordered = group.OrderBy(v => v.Value).ToArray();
            if (ordered[0].Value == ordered[^1].Value) continue;
            var format = language.Split('-', '_')[0].ToLowerInvariant() switch
            {
                "ar" => "تراوحت النسب المبلّغ عنها بشأن «{0}» بين {1} و{2} في عبارات تصف النتيجة وشروط المقارنة نفسها. هذا نطاق القيم المذكورة، ولا يمثل تقديراً إحصائياً مجمّعاً.",
                "ku" or "ckb" => "ڕێژە هاتووەکان بۆ «{0}» لە هەمان وەسفی ئەنجام و مەرجی بەراورددا لە نێوان {1} و {2} بوون. ئەمە مەودای ڕێژە باسکراوەکانە و هەڵسەنگاندنی ئاماریی گشتی نییە.",
                "zh" => "在结果与比较条件措辞相同的陈述中，“{0}”的报告比例介于 {1} 和 {2} 之间。这是观测值的范围，不能作为合并估计。",
                _ => "Reported percentages for “{0}” range from {1} to {2} across passages with the same outcome and comparison wording. This is the range of reported values, without pooling or weighting the studies.",
            };
            var theme = new AcademicTheme
            {
                ThemeId = $"outcome-comparison-{comparisons.Count + 1}",
                Statement = string.Format(format, ordered[0].Outcome, ordered[0].PrintedValue, ordered[^1].PrintedValue),
                SupportingEvidenceIds = ordered.Select(v => v.Evidence.EvidenceId).ToArray(),
            };
            comparisons.Add(theme);
            offerRevision?.Invoke(theme, string.Format(CultureInfo.InvariantCulture, PercentageWriting(language),
                ordered[0].Outcome, ordered[0].PrintedValue, ordered[^1].PrintedValue));
        }
    }

    private static string DirectionWriting(string language, bool opposing) =>
        (language.Split('-', '_')[0].ToLowerInvariant(), opposing) switch
        {
            ("ar", true) => "استخدمت الملخصات الصياغة نفسها لوصف النتيجة والمقارنة، لكنها أوردت اتجاهات متعاكسة بشأن «{0}». ويتطلب الحكم على وجود خلاف بين الدراسات مراجعة عيناتها وتوقيت القياس في نصوصها الكاملة.",
            ("ar", false) => "عندما استخدمت الملخصات الصياغة نفسها للمقارنة، أوردت الاتجاه نفسه بشأن «{0}». ولا تكفي هذه الملخصات لتقدير أثر مجمّع.",
            ("ku" or "ckb", true) => "پوختەکان ئەنجام و بەراوردەکەیان بە هەمان وشە وەسف کرد، بەڵام بۆ «{0}» ئاراستەی پێچەوانەیان تۆمار کرد. بۆ ئەوەی بزانین توێژینەوەکان ناکۆکن یان نا، پێویستە نموونەکان و کاتی پێوانەکردن لە دەقە تەواوەکاندا بپشکنین.",
            ("ku" or "ckb", false) => "لەو بەراوردانەی بە هەمان وشە وەسف کران، پوختەکان بۆ «{0}» هەمان ئاراستەیان تۆمار کرد. بە پشتبەستن تەنها بە پوختەکان ناتوانرێت قەبارەی کاریگەریی گشتی دیاری بکرێت.",
            ("zh", true) => "虽然各篇摘要对结果和比较条件的表述相同，但对“{0}”报告的方向相反。要判断研究结论是否确有分歧，还需查阅全文，核对样本和测量时间。",
            ("zh", false) => "各篇摘要在比较条件表述相同时，对“{0}”报告了相同的方向。仅靠这些摘要仍无法估计合并效应。",
            (_, true) => "The abstracts describe the outcome and comparison in the same terms, yet report opposite directions for “{0}”. Whether the studies disagree depends on a closer look at their samples and measurement periods in the full texts.",
            _ => "Where the outcome and comparison are described in the same terms, the abstracts report the same direction for “{0}”. The individual estimates have not been pooled.",
        };

    private static string PercentageWriting(string language) => language.Split('-', '_')[0].ToLowerInvariant() switch
    {
        "ar" => "في المقاطع التي وصفت النتيجة وشروط المقارنة بالصياغة نفسها، كانت أدنى نسبة مذكورة بشأن «{0}» هي {1} وأعلاها {2}. ويصف هذا النطاق القيم الواردة في المقاطع، ولا يمثل تقديراً إحصائياً مجمّعاً.",
        "ku" or "ckb" => "لەو پارچانەی ئەنجام و مەرجی بەراوردەکەیان بە هەمان وشە وەسف کرد، نزمترین ڕێژەی تۆمارکراو بۆ «{0}» بریتی بوو لە {1} و بەرزترینیش {2}. ئەم دوو ژمارەیە مەودای ڕێژە هاتووەکان دەردەخەن و هەڵسەنگاندنێکی ئاماریی گشتی نین.",
        "zh" => "在结果和比较条件表述相同的摘录中，“{0}”的最低报告比例为 {1}，最高为 {2}。这两个数字给出的是报告值的范围，不能作为合并估计。",
        _ => "In passages that use the same wording for the outcome and comparison, the lowest percentage reported for “{0}” was {1} and the highest was {2}. These figures describe the reported range. The studies were neither pooled nor weighted.",
    };

    private static Observation? Parse(AcademicEvidenceItem evidence)
    {
        var statement = evidence.Content.Trim().TrimEnd('.', '!', '?');
        var match = ExplicitOutcome().Match(statement);
        if (!match.Success) return null;
        var outcome = match.Groups["outcome"].Value;
        var tail = match.Groups["tail"].Value.Trim();
        // A modal, exclusion, second clause, or changed comparator can reverse the
        // sense of an apparent finding. Keep the passage but decline the comparison.
        if (Qualifier().IsMatch(outcome + " " + tail) || statement.IndexOfAny([';', ':', ',']) >= 0) return null;
        var verb = match.Groups["verb"].Value.ToLowerInvariant();
        var relation = "change";
        var direction = verb is "increased" or "rose" or "improved" ? 1 : -1;
        // Improved/worsened are ordinal judgments. Never equate improvement with an
        // increase in a raw metric: improvement in mortality usually means a decrease.
        if (verb is "improved" or "worsened") relation = "assessment";
        return new(evidence, outcome, relation + "|" + outcome + "|" + tail, direction, verb, tail);
    }

    [GeneratedRegex(@"^(?:we (?:found|observed|reported) (?:that )?|the (?:authors|study) (?:found|observed|reported) (?:that )?)?(?<outcome>[\p{L}\p{N}\-]+(?: [\p{L}\p{N}\-]+){0,7}?)\s+(?<verb>increased|decreased|rose|declined|improved|worsened)\b(?<tail>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitOutcome();

    [GeneratedRegex(@"^(?<outcome>[\p{L}\p{N}\-]+(?: [\p{L}\p{N}\-]+){0,7}?) (?:was|were|reached) (?<value>\d{1,3}(?:\.\d+)?)\s*%(?<tail>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitPercentage();

    [GeneratedRegex(@"\b(no|not|never|may|might|can|could|if|although|however|except|unless|without|whether|suggest(?:s|ed)?|and|but|or)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Qualifier();
}
