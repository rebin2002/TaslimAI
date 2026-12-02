using System.Text;
using System.Text.RegularExpressions;

namespace Taslim.Api.AcademicWorkflow;

/// <summary>Compare explicitly reported relationships while retaining their attribution and qualifiers.
/// A shared location or term in the research plan cannot establish a relationship between findings.</summary>
internal static partial class AcademicQualitativeComparison
{
    private sealed record Account(AcademicEvidenceItem Evidence, string Factor, string Outcome, string Role);

    internal static bool ExplicitlyUntestedModel(string passage) =>
        ModelLanguage().IsMatch(passage) && UntestedLanguage().IsMatch(passage) && !OtherResearch().IsMatch(passage);

    public static IReadOnlyList<AcademicTheme> Compare(AcademicWorkflowSnapshot snapshot, IReadOnlyList<AcademicEvidenceItem> evidence,
        IReadOnlySet<string>? theoreticalWorks = null)
    {
        var language = snapshot.Request.Language.Split('-', '_')[0].ToLowerInvariant();
        var themes = new List<AcademicTheme>();
        foreach (var item in evidence.Where(e => e.AbstractSection != "Partial excerpt" && ExplicitlyUntestedModel(e.Content))
                     .DistinctBy(e => e.SourceId))
            themes.Add(new AcademicTheme
            {
                ThemeId = $"theoretical-scope-{themes.Count + 1}",
                Statement = language switch
                {
                    "ar" => "يقدّم المؤلفون نموذجاً مفاهيمياً أو نظرياً يتطلّب اختباراً عملياً. يفيد هذا العمل في تحديد علاقات يمكن بحثها، لكنه لا يثبت أن المشاركين اختبروها أو أن النتائج المقترحة تحققت.",
                    "ku" or "ckb" => "نووسەران مۆدێلێکی چەمکی یان تیۆری دەخەنە ڕوو کە هێشتا پێویستی بە تاقیکردنەوە هەیە. دەتوانرێت پەیوەندییە پێشنیارکراوەکان بۆ لێکۆڵینەوە دیاری بکرێن، بەڵام ئەم بەشە ئەنجامی تاقیکردنەوە یان ئەزموونی بەشداربووان نادات.",
                    "zh" => "作者提出的概念或理论模型仍有待实证检验。模型可以帮助确定待研究的关系，但这段材料不能证明参与者经历过这些关系，也不能验证模型预期的结果。",
                    _ => "The authors present a model that still requires empirical testing. It can frame a relationship to investigate. This passage provides no observation showing that participants experienced that relationship or that the proposed outcome occurred.",
                },
                SupportingEvidenceIds = [item.EvidenceId],
            });

        var accounts = evidence.Where(item => theoreticalWorks?.Contains(item.SourceId) != true).Select(Parse).OfType<Account>();
        foreach (var group in accounts.GroupBy(a => Key(a.Outcome), StringComparer.Ordinal))
        {
            var descriptions = group.ToArray();
            var left = descriptions[0];
            var right = descriptions.Where(a => a.Evidence.SourceId != left.Evidence.SourceId)
                .OrderByDescending(a => a.Role != left.Role).FirstOrDefault();
            if (right is null) continue;
            var firstWork = Attribution(snapshot, left.Evidence.SourceId);
            var secondWork = Attribution(snapshot, right.Evidence.SourceId);
            var firstRole = Describe(left.Role, language);
            var secondRole = Describe(right.Role, language);
            // Each label belongs to the source beside it. Report the two authors' accounts
            // without treating a qualitative contrast as a measured or replicated effect.
            var statement = language switch
            {
                "ar" => $"فيما يخص «{left.Outcome}»، يعرض {firstWork} «{left.Factor}» بوصفه {firstRole}، ويعرض {secondWork} «{right.Factor}» بوصفه {secondRole}. لا يبيّن هذان الوصفان وحدهما أي العاملين أكثر تأثيراً.",
                "ku" or "ckb" => $"سەبارەت بە «{left.Outcome}»، {firstWork} «{left.Factor}» بە {firstRole} باس دەکات و {secondWork} «{right.Factor}» بە {secondRole}. لەم دوو وەسفەوە ناتوانرێت بڕیار بدرێت کام هۆکار کاریگەریی زیاتر هەیە.",
                "zh" => $"就“{left.Outcome}”而言，{firstWork} 将“{left.Factor}”描述为{firstRole}，而 {secondWork} 将“{right.Factor}”描述为{secondRole}。仅凭这两项研究的表述，无法判断哪个因素的影响更大。",
                _ => $"For “{left.Outcome}”, {firstWork} identifies “{left.Factor}” as {firstRole}. {secondWork} describes “{right.Factor}” as {secondRole}. The shared wording permits a comparison of the reported conditions. It leaves open whether the studies defined the outcome in the same way or found comparable effects.",
            };
            if (descriptions.Length > 2)
            {
                int Works(string role) => descriptions.Where(a => a.Role == role).Select(a => a.Evidence.SourceId).Distinct().Count();
                var countFormat = language switch
                {
                    "ar" => " عدد الأعمال التي وصفت عوائق هو {0}، والتي وصفت عوامل ميسّرة {1}، والتي ذكرت ارتباطاً {2}. وقد يصف العمل أكثر من نوع واحد.",
                    "ku" or "ckb" => " لە سەرچاوەکاندا {0} ڕێگر، {1} ئاسانکار و {2} پەیوەندییان باس کردووە. یەک سەرچاوە دەتوانێت زیاتر لە یەک جۆر باس بکات.",
                    "zh" => "在这些研究中，{0} 项提到障碍，{1} 项提到促进因素，{2} 项提到相关性。同一研究可能涉及多种关系。",
                    _ => " Among the works addressing this outcome, {0} describe a barrier, {1} an enabling condition and {2} an association. A work can describe more than one type of relationship.",
                };
                statement += string.Format(countFormat, Works("barrier"), Works("facilitator"), Works("association"));
            }
            themes.Add(new AcademicTheme
            {
                ThemeId = $"qualitative-comparison-{themes.Count + 1}", Statement = statement,
                SupportingEvidenceIds = descriptions.Select(a => a.Evidence.EvidenceId).Distinct(StringComparer.Ordinal).ToArray(),
            });
        }
        return themes;
    }

    public static AcademicTheme EvidenceScope(IReadOnlyList<AcademicEvidenceItem> evidence, string language)
    {
        var one = evidence.Select(e => e.SourceId).Distinct().Count() == 1;
        var statement = (language.Split('-', '_')[0].ToLowerInvariant(), one) switch
        {
            ("ar", true) => "تتيح هذه المقاطع عرض ما يقوله عمل واحد. ولتقدير ما إذا كانت نتائجه تنطبق في سياق آخر، يلزم دليل مستقل يتناول العلاقة نفسها.",
            ("ar", false) => "لم تثبت المقاطع المتبقية علاقة أو نتيجة مشتركة يمكن مقارنتها مباشرة بين الدراسات. ينبغي تفسير كل وصف في سياق الدراسة التي ورد فيها.",
            ("ku" or "ckb", true) => "ئەم بەشانە باس لە یەک سەرچاوە دەکەن. بۆ زانینی ئەوەی ئەم پەیوەندییە لە بارودۆخێکی دیکەدا هەیە، بەڵگەی سەربەخۆ پێویستە.",
            ("ku" or "ckb", false) => "لە بەشە ماوەکاندا پەیوەندی یان ئەنجامێکی هاوبەش بۆ بەراوردی ڕاستەوخۆ پشتڕاست نەکراوەتەوە. هەر باسێک لە چوارچێوەی توێژینەوەکەیدا لێک بدرێتەوە.",
            ("zh", true) => "这些段落来自同一项研究。要判断其结论能否适用于另一情境，还需要针对同一关系的独立证据。",
            ("zh", false) => "其余段落尚未确立可供跨研究直接比较的共同关系或结果。各项陈述应结合其原研究情境理解。",
            (_, true) => "These passages come from a single work. Assessing whether its account holds in another setting requires independent evidence about the same relationship.",
            _ => "Comparing these accounts requires checking who experienced the reported conditions, in which settings, and how each work defines its outcome. A shared topic alone does not establish that the studies observed the same relationship.",
        };
        return new AcademicTheme { ThemeId = "evidence-scope-1", Statement = statement,
            SupportingEvidenceIds = evidence.Select(e => e.EvidenceId).ToArray() };
    }

    private static string Attribution(AcademicWorkflowSnapshot snapshot, string id)
    {
        var source = snapshot.FindSource(id)!;
        var author = source.Authors.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));
        var label = author is { Length: <= 100 } ? author : source.Title;
        if (label.Length > 110) label = label[..107] + "…";
        return source.PublicationYear.HasValue ? $"{label} ({source.PublicationYear})" : label;
    }

    private static Account? Parse(AcademicEvidenceItem evidence)
    {
        if (evidence.AbstractSection is not (null or "Abstract" or "Results" or "Interpretation")) return null;
        var text = evidence.Content.Trim().TrimEnd('.', '!', '?', '。', '！', '？', '؟').Trim();
        if (text.Length > 350 || ExcludedQualifier().IsMatch(text)) return null;
        var match = OutcomeFirst().Match(text);
        if (!match.Success) match = ReportedRelation().Match(text);
        if (!match.Success) match = OtherLanguageAccount().Match(text);
        if (!match.Success) return null;
        var factor = match.Groups["factor"].Value;
        var outcome = match.Groups["outcome"].Value;
        if (factor.Length > 90 || outcome.Length > 90) return null;
        var role = match.Groups["role"].Value.ToLowerInvariant();
        return new(evidence, factor, outcome, role switch
        {
            "barrier" or "constraint" or "obstacle" or "hindered" or "impeded" or "constrained" or
                "عائق" or "عائقاً" or "بەربەست" or "障碍" => "barrier",
            "facilitator" or "enabler" or "enabled" or "facilitated" or "عامل مساعد" or "ئاسانکار" or "促进因素" => "facilitator",
            _ => "association",
        });
    }

    private static string Key(string text) => Regex.Replace(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), @"[-‐‑\s]+", " ");

    private static string Describe(string role, string language) => (language, role) switch
    {
        ("ar", "barrier") => "عائقاً", ("ar", "facilitator") => "عاملاً ميسّراً", ("ar", _) => "عاملاً مرتبطاً بالنتيجة",
        ("ku" or "ckb", "barrier") => "ڕێگر", ("ku" or "ckb", "facilitator") => "ئاسانکار", ("ku" or "ckb", _) => "هۆکارێکی پەیوەست",
        ("zh", "barrier") => "障碍", ("zh", "facilitator") => "促进因素", ("zh", _) => "相关因素",
        (_, "barrier") => "a barrier", (_, "facilitator") => "an enabling condition", _ => "an associated factor",
    };

    private const string Phrase = @"[\p{L}\p{M}][\p{L}\p{M}'’‐‑-]*(?: [\p{L}\p{M}][\p{L}\p{M}'’‐‑-]*){0,7}?";

    [GeneratedRegex(@"^(?:(?:the )?(?:participants|interviewees|respondents|managers|regulators|firms|companies|authors|researchers|thematic analysis) (?:identified|described|reported|cited) (?<factor>" + Phrase + @") as (?:an? |the )?(?:key |major |important )?(?<role>barrier|constraint|obstacle|facilitator|enabler) (?:to|of|for) |(?<factor>" + Phrase + @") (?<role>facilitated|enabled|hindered|impeded|constrained|informed|shaped|influenced|was associated with|were associated with) )(?<outcome>" + Phrase + @")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReportedRelation();

    [GeneratedRegex(@"^(?<outcome>" + Phrase + @") (?:was|were) (?<role>facilitated|enabled|hindered|impeded|constrained|informed|shaped|influenced) by (?<factor>" + Phrase + @")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OutcomeFirst();

    [GeneratedRegex(@"^(?:(?:وصف|حدد) (?:المشاركون|المستجيبون|المديرون) (?<factor>" + Phrase + @") (?:بأنه |بوصفه |ك)(?<role>عائقاً|عائق|عامل مساعد) (?:أمام|لـ|في) (?<outcome>" + Phrase + @")|بەشداربووان (?<factor>" + Phrase + @") وەک (?<role>بەربەست|ئاسانکار) بۆ (?<outcome>" + Phrase + @") ناساند|受访者将(?<factor>[\p{IsCJKUnifiedIdeographs}]{2,18})视为(?<outcome>[\p{IsCJKUnifiedIdeographs}]{2,18})的(?<role>障碍|促进因素))$", RegexOptions.CultureInvariant)]
    private static partial Regex OtherLanguageAccount();

    [GeneratedRegex(@"\b(no|not|never|may|might|could|would|can|if|although|however|except|unless|without|whether|and|but|or|rather|it|this|that|these|those|they|their|our|we|previous|prior|suggested|suggests|proposed|proposes|assumed|hypothesized|hypothesised|potentially|possibly|لا|لم|ليس|قد|دون|ربما|بەڵام|نەک)\b|可能|并非|没有|不构成", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExcludedQualifier();

    [GeneratedRegex(@"\b(?:conceptual|theoretical) (?:model|framework)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModelLanguage();

    [GeneratedRegex(@"\b(?:remains? to be tested|yet to be tested|not (?:yet )?(?:empirically )?(?:tested|validated)|untested|unvalidated|requires? empirical (?:testing|validation))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UntestedLanguage();

    [GeneratedRegex(@"\b(previous|previously|prior|earlier|another|others|although|despite|unlike|whether|not untested)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherResearch();
}
