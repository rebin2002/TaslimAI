using System.Globalization;

namespace Taslim.Api.AcademicWorkflow;

public sealed record AcademicWritingChange(string ChapterId, string Heading, string BlockId,
    string OriginalText, string HumanizedText, IReadOnlyList<string> CitationIds);

/// <summary>Edits the review's own narration using the same source counts and scope as the
/// approved report. Unrecognised prose, source quotations and scientific findings pass through.</summary>
public static class AcademicWritingStyle
{
    private static readonly (string Plural, string Singular)[] EnglishCountNouns =
        [("works", "work"), ("records", "record"), ("sources", "source"), ("peer-reviewed sources", "peer-reviewed source")];

    public static string Mode(AcademicWorkflowSnapshot snapshot) =>
        snapshot.WritingEdits is { Count: > 0 } ? "humanized" : "original";

    public static IReadOnlyList<AcademicChapterDraft> ActiveChapters(AcademicWorkflowSnapshot snapshot) =>
        Apply(snapshot.Chapters, snapshot.WritingEdits);

    public static IReadOnlyList<AcademicChapterDraft> Apply(IReadOnlyList<AcademicChapterDraft> original,
        IReadOnlyDictionary<string, string>? edits) =>
        edits is not { Count: > 0 } ? original : original.Select(chapter => chapter with
        {
            Blocks = chapter.Blocks.Select(block => block.Quotes.Count == 0 && edits.TryGetValue(block.BlockId, out var text)
                ? block with { Text = text } : block).ToArray(),
        }).ToArray();

    public static IReadOnlyList<AcademicWritingChange> Rewrite(AcademicWorkflowSnapshot snapshot)
    {
        if (snapshot.WritingEdits is { Count: > 0 } applied)
            return Changes(snapshot, block => applied.GetValueOrDefault(block.BlockId));
        if (snapshot.Plan is not { } plan) return [];
        var locale = snapshot.Request.Language.Split('-', '_')[0].ToLowerInvariant();
        var source = AcademicReportCopy.For(snapshot.Request.Language);
        var fluent = FluentCopy(snapshot.Request.Language, source);
        var alternatives = new Dictionary<string, string>(StringComparer.Ordinal);

        void Pair(string before, string after, params object[] values)
        {
            var baseline = string.Format(CultureInfo.InvariantCulture, before, values);
            if (locale is not ("ar" or "ku" or "ckb" or "zh"))
            {
                for (var i = 0; i < values.Length; i++)
                {
                    if (values[i] is not 1) continue;
                    var count = "{" + i + "}";
                    foreach (var (plural, singular) in EnglishCountNouns)
                        after = after.Replace(count + " " + plural, count + " " + singular, StringComparison.Ordinal);
                }
            }
            var replacement = string.Format(CultureInfo.InvariantCulture, after, values);
            if (baseline != replacement && replacement.Length <= AcademicIntegrityGuard.MaxBlockCharacters)
                alternatives[baseline] = replacement;
        }

        var framing = AcademicReportLanguage.For(snapshot.Request.Language);
        var (brief, review, proposal, oneAbstract) = locale switch
        {
            "ar" => ("تتناول هذه المذكرة الأولية ما تفيده المواد التي روجعت بشأن هذا السؤال. {0}",
                "تسترشد مراجعة الأدلة بهذا السؤال. {0}", "ينطلق تصميم الدراسة المقترحة من هذا السؤال. {0}",
                "يعرض الملخص المتاح رواية مؤلفيه. ويتطلب تقييم تصميم الدراسة ومقارنة نتائجها الاطلاع على النص الكامل ودراسات مستقلة."),
            "ku" or "ckb" => ("ئەم پوختە سەرەتاییە لەو ماددانە دەکۆڵێتەوە کە بۆ ئەم پرسیارە پشکنراون. {0}",
                "ئەم پرسیارە ئاراستەی پێداچوونەوەی بەڵگەکان دیاری دەکات. {0}", "ئەم پرسیارە بنەمای دیزاینی توێژینەوە پێشنیارکراوەکەیە. {0}",
                "پوختەکە باس لەوە دەکات کە نووسەران ڕاپۆرتیان کردووە. بۆ هەڵسەنگاندنی دیزاین و بەراوردکردنی ئەنجامەکان، دەقی تەواو و توێژینەوەی سەربەخۆ پێویستن."),
            "zh" => ("本简报围绕以下问题梳理目前已经审阅的材料。{0}", "以下问题贯穿本次证据综述。{0}",
                "本研究计划的设计围绕以下问题展开。{0}", "目前只有一篇摘要可用于了解作者报告的内容。评价研究设计和比较独立研究的结果，还需要阅读全文并查阅其他研究。"),
            _ => ("What can the material reviewed so far tell us about this question? {0}",
                "This question guides the evidence review. {0}", "The research design centres on one question. {0}",
                "One abstract provides the authors’ account. Assessing the study design requires the full paper, and a comparison requires evidence from independent studies."),
        };
        Pair(framing.BriefBasis, brief, plan.ResearchQuestion);
        Pair(framing.ReviewBasis, review, plan.ResearchQuestion);
        Pair(framing.ProposalBasis, proposal, plan.ResearchQuestion);
        Pair(framing.OneAbstract, oneAbstract);

        var cited = snapshot.Evidence.Select(item => item.SourceId).ToHashSet(StringComparer.Ordinal);
        if (locale == "en" && cited.Count == 1)
            fluent = fluent with
            {
                Conclusion = "The cited passages show what the abstract of {0} work reports. Questions beyond those passages remain open until the relevant studies and their full texts can be examined.",
                AbstractGroup = "The comparison draws on passages selected from the abstract of {0} work.",
                Selection = "The search identified {0} records within its limits, and {3} contained bibliographic details only. Screening retained {1} records. Passages from the abstract of {2} work informed this review.",
            };
        var knownYears = snapshot.Sources.Where(item => cited.Contains(item.SourceId) && item.PublicationYear.HasValue)
            .Select(item => item.PublicationYear!.Value).ToArray();
        var metadata = snapshot.Sources.Count(s => s.AccessLevel == AcademicAccessLevel.MetadataOnly);
        Pair(source.Selection, fluent.Selection, snapshot.Sources.Count, snapshot.IncludedSourceIds.Count, cited.Count, metadata);
        if (locale == "en" && knownYears.Length > 0 && knownYears.Min() == knownYears.Max())
            fluent = fluent with { Years = "Publication dates are available for {2} cited works, all published in {0}." };
        if (knownYears.Length == 1 && locale == "en")
            fluent = fluent with { Years = "A publication date is available for {2} cited work, published in {0}." };
        if (knownYears.Length > 0)
            Pair(source.Years, fluent.Years, knownYears.Min(), knownYears.Max(), knownYears.Length);
        var retractions = snapshot.Sources.Count(s => s.IsRetracted);
        if (retractions > 0) Pair(source.Retractions, fluent.Retractions, retractions);
        if (snapshot.DiscoveryPartial) Pair(source.Partial, fluent.Partial);
        if (plan.MinimumSources is int minimum && minimum > cited.Count) Pair(source.SourceTarget, fluent.SourceTarget, minimum, cited.Count);
        if (plan.MinimumPeerReviewed is > 0) Pair(source.PeerTarget, fluent.PeerTarget, plan.MinimumPeerReviewed.Value);
        Pair(source.Limits, fluent.Limits);
        Pair(source.Conclusion, fluent.Conclusion, cited.Count);
        foreach (var heading in plan.ChapterOutline) Pair(source.OutlineGap, fluent.OutlineGap, heading);

        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var term in plan.Keywords.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var items = snapshot.Evidence.Where(e => AcademicExtractStageHandler.MatchingPhrase(e.Content, term)).ToArray();
            foreach (var item in items) covered.Add(item.EvidenceId);
            if (items.Length == 0) Pair(source.MissingTerm, fluent.MissingTerm, term);
            else Pair(source.MatchedTerm, fluent.MatchedTerm, term, items.Select(e => e.SourceId).Distinct().Count());
        }
        var other = snapshot.Evidence.Where(e => !covered.Contains(e.EvidenceId)).Select(e => e.SourceId).Distinct().Count();
        if (plan.Keywords.Count == 0) Pair(source.AbstractGroup, fluent.AbstractGroup, other);
        else Pair(source.OtherGroup, fluent.OtherGroup, other);
        foreach (var (before, after) in AcademicOutcomeComparison.WritingAlternatives(snapshot.Evidence, snapshot.Themes, snapshot.Request.Language))
            if (after.Length <= AcademicIntegrityGuard.MaxBlockCharacters) alternatives[before] = after;
        // A student can supply wording that also occurs in the generated narration.
        // Their approved rationale and methods remain verbatim, including split blocks.
        var studentText = new[] { plan.ResearchRationale, plan.PlannedMethods,
            snapshot.Request.ResearchRationale, snapshot.Request.PlannedMethods };
        return Changes(snapshot, block => studentText.Any(value =>
            value?.Contains(block.Text, StringComparison.Ordinal) == true) ? null : alternatives.GetValueOrDefault(block.Text));
    }

    private static IReadOnlyList<AcademicWritingChange> Changes(AcademicWorkflowSnapshot snapshot, Func<AcademicChapterBlock, string?> edit)
    {
        var result = new List<AcademicWritingChange>();
        foreach (var chapter in snapshot.Chapters)
        foreach (var block in chapter.Blocks)
        {
            if (block.Kind != AcademicBlockKind.Paragraph || block.Quotes.Count != 0) continue;
            var replacement = edit(block);
            if (replacement is null || replacement == block.Text) continue;
            result.Add(new(chapter.ChapterId, chapter.Heading, block.BlockId, block.Text, replacement, block.CitationSourceIds));
        }
        return result;
    }

    private static AcademicReportCopy FluentCopy(string language, AcademicReportCopy original) =>
        language.Split('-', '_')[0].ToLowerInvariant() switch
        {
            "ar" => original with
            {
                Selection = "أعاد البحث المحدود {0} سجلاً، تقتصر معلومات {3} منها على بيانات النشر. وبعد الفرز، شملت المراجعة {1} سجلاً واستند التقرير إلى مقاطع من ملخصات {2} عمل بحثي.",
                Partial = "اقتصرت المراجعة على السجلات المتاحة عند البحث، إذ تعذّر استكمال البحث في بعض الصفحات أو الفهارس المطلوبة.",
                Years = "من المؤلفات المستشهد بها، عُرف تاريخ نشر {2} منها. ويغطي هذا الجزء من الأدبيات الفترة بين {0} و{1}.",
                Retractions = "لم تدخل السجلات التي تحمل تنبيهاً بسحب العمل، وعددها {0}، في الأدلة المعتمدة.",
                Limits = "استندت المراجعة إلى مقاطع من الملخصات. ولتقييم تصميم الدراسات ومخاطر التحيز وأسباب اختلاف النتائج يلزم الرجوع إلى النصوص الكاملة. كما تحتاج حالة النشر وحقوق إعادة الاستخدام إلى تحقق مستقل.",
                SourceTarget = "حددت الخطة {0} مصدراً هدفاً للمراجعة، بينما قدمت الملخصات المختارة مادة من {1} مصدر.",
                PeerTarget = "تشترط الخطة استهداف {0} من المصادر المحكّمة. ويظل التحقق من التحكيم ضرورياً لأن بيانات الفهرسة لا تثبته.",
                Conclusion = "تتيح المقاطع المسندة إلى {0} من المؤلفات مقارنة ما ورد في ملخصاتها. أما الأسئلة التي لم تتناولها تلك المقاطع، فتبقى معلّقة إلى حين فحص الدراسات والنصوص ذات الصلة.",
                MatchedTerm = "وردت عبارة «{0}» في مقاطع مختارة من {1} مؤلَّفاً. ويبيّن ذلك مدى حضور الموضوع في هذه المقاطع، من دون أن يحسم ما إذا كانت النتائج متفقة.",
                MissingTerm = "لم تُستخدم عبارة «{0}» بنصها في المقاطع المختارة، ولذلك تبقى صلتها بسؤال البحث بحاجة إلى فحص.",
                AbstractGroup = "يمكن مقارنة ما أورده الباحثون بالرجوع إلى المقاطع المختارة من ملخصات {0} مؤلَّفاً.",
                OtherGroup = "وقدمت {0} مؤلفات إضافية مقاطع لم ترد فيها عبارات البحث المحددة في الخطة بنصها.",
                OutlineGap = "يظل فصل «{0}» من دون مقطع مختار يتناول موضوعه مباشرة.",
            },
            "ku" or "ckb" => original with
            {
                Selection = "لە گەڕانە سنووردارەکەدا {0} تۆمار دۆزرایەوە؛ {3} تۆمار تەنها زانیاریی کتێبناسییان تێدابوو. دوای پاڵاوتن، {1} تۆمار لە پێداچوونەوەکەدا مایەوە و پوختەی {2} سەرچاوە پارچە دەقی بۆ ڕاپۆرتەکە دابین کرد.",
                Partial = "توێژینەوەکە تەنها ئەو تۆمارانە دەگرێتەوە کە بەدەست هاتن، چونکە گەڕان بە هەندێک لە لاپەڕە و پێڕستە داواکراوەکاندا تەواو نەبوو.",
                Years = "لەو سەرچاوانەی ئاماژەیان پێ کراوە، ساڵی بڵاوکردنەوەی {2} سەرچاوە دیارە. ئەو سەرچاوانە لە نێوان {0} و {1} بڵاو کراونەتەوە.",
                Retractions = "بەهۆی ئاگادارکردنەوەی کشانەوە، {0} تۆمار لە بەڵگە هەڵبژێردراوەکان دەرهێنران.",
                Limits = "ماددەی بەردەست بۆ ئەم پێداچوونەوەیە بریتی بوو لە پارچەی پوختەکان. بۆ هەڵسەنگاندنی دیزاین، لایەنگری و جیاوازیی ئەنجامەکان، پێویستە دەقە تەواوەکان بخوێندرێنەوە. دۆخی بڵاوکردنەوە و مافەکانی بەکارهێنانەوەش پێویستیان بە پشکنینی سەربەخۆ هەیە.",
                SourceTarget = "ئامانجی پلانەکە {0} سەرچاوە بوو. لە هەڵبژاردنەکەدا پوختەی {1} سەرچاوە بەڵگەی بۆ ڕاپۆرتەکە دابین کرد.",
                PeerTarget = "پلانەکە {0} سەرچاوەی پێداچوونەوەکراو لەلایەن هاوتاکان بە ئامانج دەگرێت. تەنها بە زانیارییەکانی پێڕست ناتوانرێت ئەم پێداچوونەوەیە بسەلمێنرێت.",
                Conclusion = "پارچە دەقە بەڵگەدارەکان دەرفەتی بەراوردکردنی ئەوە دەدەن کە لە پوختەی {0} سەرچاوەدا هاتووە. وەڵامی ئەو پرسیارانەی لە پارچەکاندا نییە دەبێت لە دەقی تەواو و توێژینەوە پەیوەندیدارەکاندا بگەڕدرێت.",
                MatchedTerm = "لە پارچە هەڵبژێردراوەکانی {1} سەرچاوەدا زاراوەی «{0}» بەکارهاتووە. ئەمە دەریدەخات بابەتەکە لە کوێ باس کراوە، بەڵام هاوڕایی ئەنجامەکان ناسەلمێنێت.",
                MissingTerm = "زاراوەی «{0}» بەو وشانە لە پارچە هەڵبژێردراوەکاندا نییە. پەیوەندیی بابەتەکە بە پرسیاری توێژینەوە هێشتا ڕوون نییە.",
                AbstractGroup = "بەراوردەکە لەسەر ئەو پارچە دەقانە دامەزراوە کە لە پوختەی {0} سەرچاوە هەڵبژێردراون.",
                OtherGroup = "پوختەی {0} سەرچاوەی تریش پارچەی پەیوەندیداریان پێشکەش کردووە کە زاراوەکانی پلانەکە بە هەمان وشە تێدا نەهاتوون.",
                OutlineGap = "لە پارچە هەڵبژێردراوەکاندا هیچ دەقێک ڕاستەوخۆ بۆ بەشی «{0}» دیاری نەکراوە.",
            },
            "zh" => original with
            {
                Selection = "本次限定检索得到 {0} 条记录，其中 {3} 条只有书目信息。筛选后纳入 {1} 条记录，有 {2} 项文献的摘要提供了可供审阅的摘录。",
                Partial = "部分页面或目录未能检索完整，因此本报告的覆盖范围以实际取得的记录为限。",
                Years = "在所引文献中，有 {2} 项注明了出版年份，从 {0} 年到 {1} 年。",
                Retractions = "筛选时排除了 {0} 条带有撤稿标记的记录，这些记录未被用作证据。",
                Limits = "本次审阅以摘要摘录为依据。研究设计、偏倚风险及结果之间的分歧，需要结合全文判断。出版状态和再利用权也须另行核实。",
                SourceTarget = "计划以至少 {0} 项来源为目标，实际为本报告提供摘要证据的有 {1} 项。",
                PeerTarget = "计划希望纳入至少 {0} 项经过同行评审的来源。是否经过评审，仍需从目录记录以外的资料核实。",
                Conclusion = "通过 {0} 项文献的可追溯摘录，可以比较各摘要报告的内容。摘录中未得到回答的问题，仍有待读取相关研究和全文后讨论。",
                MatchedTerm = "有 {1} 项文献的选定摘录使用了“{0}”这一表述。这说明相关主题在摘录中的覆盖情况，研究结果是否一致仍需另行判断。",
                MissingTerm = "选定摘录中没有出现“{0}”这一确切说法。它与研究问题有何关系，仍有待查明。",
                AbstractGroup = "可供比较的材料来自 {0} 项文献中选出的摘要摘录。",
                OtherGroup = "另有 {0} 项文献提供了摘录，但其中没有使用计划列出的确切关键词。",
                OutlineGap = "目前选定的摘录中，没有直接归入“{0}”一章的证据。",
            },
            _ => original with
            {
                Selection = "The search identified {0} records within its limits. Of these, {3} contained bibliographic details only. Screening retained {1} records, and the passages used in this review came from the abstracts of {2} works.",
                Partial = "The search could not cover all the requested pages or collections. This review therefore draws only on the records retrieved.",
                Years = "Among the cited works, publication dates are available for {2}. They span the period from {0} to {1}.",
                Retractions = "Screening excluded {0} records from the evidence because of retraction flags.",
                Limits = "The evidence here comes from passages in abstracts. Evaluating study design, the risk of bias, or differences between findings requires the full studies. Publication status and permission to reuse material each need an independent check.",
                SourceTarget = "The plan set a target of {0} sources. In the selected material, abstracts from {1} works contributed evidence.",
                PeerTarget = "The plan calls for {0} peer-reviewed sources. Peer review still needs to be checked independently of the catalogue entries.",
                Conclusion = "The cited passages let us compare what the abstracts of {0} works report. Questions beyond those passages remain open until the relevant studies and their full texts can be examined.",
                MatchedTerm = "The phrase “{0}” appears in the selected material from {1} works. Its presence indicates topic coverage without establishing agreement between findings.",
                MissingTerm = "The exact wording “{0}” does not appear in the selected passages. How it relates to the research question remains open.",
                AbstractGroup = "Passages selected from the abstracts of {0} works provide the basis for comparison.",
                OtherGroup = "A further set of passages from {0} works contains none of the plan’s exact keyword phrases.",
                OutlineGap = "None of the selected passages was assigned directly to the chapter “{0}”.",
            },
        };
}
