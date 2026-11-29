using System.Globalization;
using System.Text.RegularExpressions;

namespace Taslim.Api.AcademicWorkflow;

/// <summary>Builds a cross-source comparison only for explicit, comparable statements.
/// The outcome, qualifiers, comparator and direction must be recoverable from the
/// actual passage. No statistical, causal or quality judgment is inferred.</summary>
internal static partial class AcademicOutcomeComparison
{
    private sealed record Observation(AcademicEvidenceItem Evidence, string Outcome, string ComparisonKey, int Direction);

    public static IReadOnlyList<AcademicTheme> Compare(IReadOnlyList<AcademicEvidenceItem> evidence, string language)
    {
        var comparisons = new List<AcademicTheme>();
        var observations = evidence.Where(e => e.AbstractSection is "Results" or "Interpretation" or "Abstract")
            .Select(Parse).OfType<Observation>();
        foreach (var group in observations.GroupBy(o => o.ComparisonKey, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Select(o => o.Evidence.SourceId).Distinct().Count() < 2) continue;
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
            comparisons.Add(new AcademicTheme
            {
                ThemeId = $"outcome-comparison-{comparisons.Count + 1}",
                Statement = string.Format(statement, first.Outcome),
                SupportingEvidenceIds = aligned.Select(o => o.Evidence.EvidenceId).ToArray(),
                ContradictingEvidenceIds = opposite.Select(o => o.Evidence.EvidenceId).ToArray(),
            });
        }
        AddPercentageComparisons(evidence, language, comparisons);
        return comparisons;
    }

    private sealed record Percentage(AcademicEvidenceItem Evidence, string Outcome, string Key, decimal Value, string PrintedValue);

    private static void AddPercentageComparisons(IReadOnlyList<AcademicEvidenceItem> evidence, string language, List<AcademicTheme> comparisons)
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
            comparisons.Add(new AcademicTheme
            {
                ThemeId = $"outcome-comparison-{comparisons.Count + 1}",
                Statement = string.Format(format, ordered[0].Outcome, ordered[0].PrintedValue, ordered[^1].PrintedValue),
                SupportingEvidenceIds = ordered.Select(v => v.Evidence.EvidenceId).ToArray(),
            });
        }
    }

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
        var relation = verb.Contains("associated", StringComparison.Ordinal) ? "association" : "change";
        var direction = verb is "increased" or "rose" or "improved" or "was associated with" or "were associated with" ? 1 : -1;
        // Improved/worsened are ordinal judgments. Never equate improvement with an
        // increase in a raw metric: improvement in mortality usually means a decrease.
        if (verb is "improved" or "worsened") relation = "assessment";
        return new(evidence, outcome, relation + "|" + outcome + "|" + tail, direction);
    }

    [GeneratedRegex(@"^(?:we (?:found|observed|reported) (?:that )?|the (?:authors|study) (?:found|observed|reported) (?:that )?)?(?<outcome>[\p{L}\p{N}\-]+(?: [\p{L}\p{N}\-]+){0,7}?)\s+(?<verb>increased|decreased|rose|declined|improved|worsened|was (?:not )?associated with|were (?:not )?associated with)\b(?<tail>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitOutcome();

    [GeneratedRegex(@"^(?<outcome>[\p{L}\p{N}\-]+(?: [\p{L}\p{N}\-]+){0,7}?) (?:was|were|reached) (?<value>\d{1,3}(?:\.\d+)?)\s*%(?<tail>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitPercentage();

    [GeneratedRegex(@"\b(no|not|never|may|might|can|could|if|although|however|except|unless|without|whether|suggest(?:s|ed)?|and|but|or)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Qualifier();
}
