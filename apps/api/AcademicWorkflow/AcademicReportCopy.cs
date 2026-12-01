namespace Taslim.Api.AcademicWorkflow;

// The reviewed passages stay in the original language. Only the report's own
// headings, counts and methodological descriptions use the requested language.
internal sealed record AcademicReportCopy(
    string MatchedTerm, string MissingTerm, string AbstractGroup, string OtherGroup,
    string Question, string SubQuestion, string Scope, string Selection, string Partial, string Years,
    string AbstractExcerpt, string Retractions, string Limits, string SourceTarget, string PeerTarget, string Conclusion, string OutlineGap)
{
    public static AcademicReportCopy ForReviewedSources(AcademicWorkflowSnapshot snapshot)
    {
        var language = snapshot.Request.Language;
        var copy = For(language);
        if (!snapshot.Sources.Any(s => snapshot.IncludedSourceIds.Contains(s.SourceId) && AcademicPdfEvidence.HasReviewedPassage(s))) return copy;
        // Evidence can come from a catalogue abstract or the page of an uploaded PDF.
        var (selection, limits, target, conclusion, group, additional) = language.Split('-', '_')[0].ToLowerInvariant() switch
        {
            "ar" => ("تضم المكتبة {0} سجلاً، منها {3} ببيانات ببليوغرافية فقط. اختار الباحث {1} سجلاً وأسهمت {2} من المصادر بمقاطع روجعت.",
                "اقتصر التحليل على المقاطع المختارة. تشير أرقام صفحات ملفات PDF إلى موضع المقطع الذي روجع. وتقتضي الاستنتاجات الأوسع مراجعة سياق الدراسات وطرقها.",
                "تستهدف الخطة {0} من المصادر. قدمت {1} منها مقاطع روجعت.", "يستند التقرير إلى المقاطع التي روجعت من {0} من المصادر. وتبقى الأسئلة التي لا تجيب عنها المقاطع مفتوحة.",
                "تستند المقارنة إلى مقاطع من {0} من المصادر.", "قدّمت {0} مصادر أخرى مقاطع لا تتضمن عبارات البحث نفسها."),
            "ku" or "ckb" => ("کتێبخانەکە {0} تۆماری تێدایە. {3} تۆمار تەنها زانیاریی کتێبناسییان هەیە. {1} تۆمار هەڵبژێردران و {2} سەرچاوە پارچە دەقیان دابین کرد.",
                "شیکارییەکە تەنها پارچە هەڵبژێردراوەکان دەگرێتەوە. ژمارەی لاپەڕەی PDF شوێنی پارچەی پێداچوونەوەکراو دیاری دەکات. بۆ دەرئەنجامی فراوانتر دەبێت چوارچێوە و ڕێبازی توێژینەوەکان بپشکنرێن.",
                "ئامانجی پلانەکە {0} سەرچاوەیە. پارچەی {1} سەرچاوە پێداچوونەوەیان بۆ کرا.", "ڕاپۆرتەکە پشت بە پارچەکانی {0} سەرچاوە دەبەستێت. پرسیارە بێوەڵامەکان هێشتا کراوەن.",
                "بەراوردەکە پشت بە پارچەکانی {0} سەرچاوە دەبەستێت.", "{0} سەرچاوەی تر پارچەیان دابین کرد کە هەمان دەستەواژەکانی پلانەکەیان تێدا نییە."),
            "zh" => ("文献库共有 {0} 条记录，其中 {3} 条只有书目信息。研究者选入 {1} 条记录，报告引用了其中 {2} 项来源的摘录。",
                "本次分析仅涉及选定的摘录。PDF 页码表示实际核对摘录的位置。更广泛的结论仍需查阅研究背景与方法。",
                "计划目标为 {0} 项来源，实际审阅的摘录取自 {1} 项来源。", "报告依据 {0} 项来源中已审阅的摘录。摘录未能回答的问题仍待研究。",
                "比较依据是选自 {0} 项来源的摘录。", "另有 {0} 项来源提供了未使用计划中确切关键词的摘录。"),
            _ => ("The library contained {0} records, including {3} with bibliographic information only. The reviewer selected {1} records. Passages from {2} sources contributed to this report.",
                "The analysis covers the selected passages. PDF references identify the pages checked. Broader conclusions require a review of each study’s context and methods.",
                "The plan targets {0} sources. Reviewed passages came from {1}.", "This report draws on reviewed passages from {0} sources. Questions the passages do not address remain open.",
                "The comparison draws on selected passages from {0} sources.", "Passages from {0} additional sources used different wording from the plan’s keywords."),
        };
        return copy with { Selection = selection, Limits = limits, SourceTarget = target, Conclusion = conclusion, AbstractGroup = group, OtherGroup = additional };
    }

    public static string PassageRole(string language, string role)
    {
        var locale = language.Split('-', '_')[0].ToLowerInvariant();
        if (locale == "ar")
            return role switch { "Interpretation" => "استنتاج المؤلفين", "Results" => "نتيجة مبلّغ عنها", "Limitations" => "قيد ذكره المؤلفون", "Methods" => "طريقة البحث", "Partial excerpt" => "مقتطف جزئي", _ => "مقتطف" };
        if (locale is "ku" or "ckb")
            return role switch { "Interpretation" => "دەرئەنجامی نووسەران", "Results" => "ئەنجامی ڕاگەیەندراو", "Limitations" => "سنوورداریی باسکراو", "Methods" => "شێوازی توێژینەوە", "Partial excerpt" => "بەشێک لە دەق", _ => "پارچە دەق" };
        if (locale == "zh")
            return role switch { "Interpretation" => "作者结论", "Results" => "报告结果", "Limitations" => "作者所述局限", "Methods" => "研究方法", "Partial excerpt" => "部分摘录", _ => "摘录" };
        return role switch { "Interpretation" => "Authors’ interpretation", "Results" => "Reported result", "Limitations" => "Stated limitation", "Methods" => "Method", "Partial excerpt" => "Partial excerpt", _ => "Excerpt" };
    }

    public static AcademicReportCopy For(string language) => language.Split('-', '_')[0].ToLowerInvariant() switch
    {
        "ar" => new(
            "ورد المصطلح «{0}» في المقاطع المختارة من {1} من المصادر. يصف هذا العدد تغطية المصطلح، ولا يثبت اتفاق الدراسات.",
            "لم يرد المصطلح «{0}» حرفياً في المقاطع المختارة. تبقى صلته بسؤال البحث بحاجة إلى مراجعة.",
            "تستند المقارنة إلى مقاطع مختارة من ملخصات {0} من المصادر.",
            "تضيف ملخصات {0} من المصادر مقاطع أخرى إلى المراجعة لم تتضمن عبارات البحث المحددة حرفياً.",
            "سؤال البحث: {0}", "سؤال فرعي: {0}", "النطاق المحدد في الخطة: {0}.",
            "أسفر البحث المحدود عن {0} من السجلات. شمل اختيار المراجع {1} منها، وقدمت ملخصات {2} منها مقاطع للتقرير. احتوى {3} من السجلات المكتشفة على بيانات ببليوغرافية فقط.",
            "لم يكتمل البحث في جميع الصفحات أو الفهارس المطلوبة. يعكس التقرير السجلات التي تم استرجاعها فقط.",
            "تتراوح سنوات النشر المسجلة بين {0} و{1} ضمن {2} من المصادر المستشهد بها التي يتوفر تاريخ نشرها.",
            "{2} من ملخص «{0}»: «{1}»",
            "استُبعدت من الأدلة {0} من السجلات التي تحمل تنبيهاً بسحب العمل.",
            "اقتصر الفحص على المقاطع المتاحة من الملخصات. يتطلب تقييم التصميم والتحيز والتعارض بين النتائج مراجعة النصوص الكاملة والتحقق المستقل من حالة النشر وحقوق إعادة الاستخدام.",
            "تستهدف الخطة {0} من المصادر. قدمت الملخصات المختارة أدلة من {1} منها.",
            "تستهدف الخطة {0} من المصادر المحكمة. لا تثبت بيانات الفهرسة وحدها أن العمل خضع للتحكيم.",
            "تتيح المقاطع الموثقة من {0} من المصادر مقارنة ما أوردته الملخصات. تبقى المسائل التي لا تعالجها مفتوحة إلى حين مراجعة النصوص والدراسات ذات الصلة.",
            "لم يُسند إلى فصل «{0}» مقطع يتناول موضوعه مباشرة في هذا الاختيار."),
        "ku" or "ckb" => new(
            "زاراوەی «{0}» لە پارچە دەقە هەڵبژێردراوەکانی {1} سەرچاوەدا هاتووە. ئەم ژمارەیە ڕووبەری باسەکە دەردەخات و بەڵگەی هاوڕایی توێژینەوەکان نییە.",
            "زاراوەی «{0}» بە هەمان وشە لە پارچە هەڵبژێردراوەکاندا نەهاتووە. پەیوەندییەکەی بە پرسیاری توێژینەوە پێویستی بە پێداچوونەوەی زیاتر هەیە.",
            "بەراوردەکە پشت بە پارچەی پوختەی {0} سەرچاوە دەبەستێت.",
            "پارچەی پوختەی {0} سەرچاوەی تر هەڵبژێردراون کە زاراوەکانی پلانەکەیان بە هەمان وشە تێدا نەهاتووە.",
            "پرسیاری توێژینەوە: {0}", "پرسیاری لاوەکی: {0}", "سنووری دیاریکراوی پلان: {0}.",
            "گەڕانە سنووردارەکە {0} تۆماری دۆزییەوە. پێداچوونەوەکە {1} تۆماری لەخۆگرت و پوختەی {2} سەرچاوە پارچە دەقی بۆ ڕاپۆرتەکە دابین کرد. {3} تۆمار تەنها زانیاریی کتێبناسییان هەبوو.",
            "هەموو لاپەڕە و پێڕستە داواکراوەکان نەگەڕدران. ڕاپۆرتەکە تەنها تۆمارە بەدەستهاتووەکان دەگرێتەوە.",
            "ساڵی بڵاوکردنەوەی تۆمارکراو بۆ {2} سەرچاوە لە نێوان {0} و {1} دایە.",
            "{2} لە پوختەی «{0}»: «{1}»",
            "{0} تۆمار بەهۆی ئاگادارکردنەوەی کشانەوە لە بەڵگەکان دورخرانەوە.",
            "پێداچوونەوەکە تەنها پارچە پوختە بەردەستەکانی گرتووەتەوە. هەڵسەنگاندنی دیزاین، لایەنگری و ناكۆكییەكان پێویستی بە خوێندنەوەی دەقە تەواوەکان و پشکنینی سەربەخۆی بارودۆخی بڵاوکردنەوە و مافەکانی بەکارهێنانەوە هەیە.",
            "ئامانجی پلانەکە {0} سەرچاوەیە. پارچەی پوختەی {1} سەرچاوە بەکارهاتووە.",
            "ئامانجی پلانەکە {0} سەرچاوەی پێداچوونەوەکراوە لەلایەن هاوتاکان. تۆمارەکانی پێڕست بە تەنها ئەمە ناسەلمێنن.",
            "پارچە دەقە بەڵگەدارەکانی {0} سەرچاوە ڕێگە بە بەراوردی ئەوە دەدەن کە پوختەکان باسی دەکەن. ئەو پرسیارانەی وەڵامیان لە دەقەکاندا نییە پێویستیان بە پێداچوونەوەی زیاتر هەیە.",
            "بۆ بەشی «{0}» پارچەیەکی ڕاستەوخۆ پەیوەندیدار لەم هەڵبژاردنەدا دیاری نەکرا."),
        "zh" => new(
            "在 {1} 项文献的选定摘录中出现了“{0}”。这表明主题覆盖范围，不能据此判断研究结论是否一致。",
            "选定摘录未出现“{0}”这一确切表述。仍需核查该主题与研究问题的关系。",
            "比较依据是 {0} 项文献的摘要摘录。", "另有 {0} 项文献的摘要摘录未使用计划中的确切关键词。",
            "研究问题：{0}", "子问题：{0}", "计划范围：{0}。",
            "限定检索共得到 {0} 条记录，审阅后纳入 {1} 条，其中 {2} 项提供了用于报告的摘要摘录。共 {3} 条检索记录仅有书目信息。",
            "部分请求的目录或页面未能检索到。报告仅覆盖实际取得的记录。",
            "有出版日期的 {2} 项引用文献发表于 {0} 至 {1} 年。", "《{0}》摘要中的{2}：“{1}”",
            "有 {0} 条记录标有撤稿通知，已排除在证据之外。",
            "本次审阅仅涵盖取得的摘要摘录。评价研究设计、偏倚和结果差异需要核查全文，并独立确认出版状态和再利用权。",
            "计划要求至少 {0} 项来源，所选摘要中有 {1} 项提供了证据。",
            "计划要求至少 {0} 项经过同行评审的来源。仅凭目录记录无法验证同行评审。",
            "{0} 项来源的有据摘录可用于比较摘要中的陈述。对于摘录未回答的问题，仍需进一步核查相关全文和研究。",
            "当前选择中没有直接分配给“{0}”一章的相关摘录。"),
        _ => new(
            "The phrase “{0}” occurs in the selected passages from {1} works. This count describes topic coverage. It does not establish agreement between findings.",
            "None of the selected passages uses the exact phrase “{0}”. Its relationship to the research question remains open.",
            "The comparison draws on selected abstract passages from {0} works.",
            "A further {0} works contributed passages that do not use an exact keyword phrase from the plan.",
            "Research question: {0}", "Subquestion: {0}", "Scope specified in the plan: {0}.",
            "The bounded search returned {0} records. Screening included {1} records, and {2} works supplied abstract passages for the report. Of the records discovered, {3} contained bibliographic metadata only.",
            "Some requested pages or collections could not be searched in full. This report covers only the records retrieved.",
            "Recorded publication years range from {0} to {1} across the {2} cited works with a known year.",
            "{2} from the abstract of “{0}”: “{1}”",
            "Screening excluded {0} records with a retraction flag from the evidence.",
            "This review examined abstract passages. Assessing study design, risk of bias and disagreements between findings requires review of the full works. Publication status and reuse rights also require independent checks.",
            "The plan targets {0} sources. The selected abstracts supplied evidence from {1}.",
            "The plan targets {0} peer-reviewed sources. Catalogue records alone do not verify peer review.",
            "Traceable excerpts from {0} works allow a comparison of what their abstracts report. Questions that those passages do not address remain open pending review of the relevant studies and full texts.",
            "The selected passages did not provide evidence assigned directly to the approved chapter “{0}”."),
    };
}
