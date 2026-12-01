namespace Taslim.Api.AcademicWorkflow;

public enum AcademicReportKind { PreliminaryEvidenceBrief, EvidenceReview, ResearchProposal }

public sealed record AcademicReportAssessment(AcademicReportKind Kind, bool IsPreliminary, int ReviewedSourceCount,
    int ReviewedPdfSourceCount, bool HasCrossSourceComparison)
{
    internal IReadOnlySet<string> TopicalComparisonIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
}

/// <summary>Describes the reviewed evidence available for this document. A project-specific
/// source target can limit the review. Meeting a count alone cannot establish analytical support.</summary>
public static class AcademicReportQuality
{
    public static AcademicReportAssessment Assess(AcademicWorkflowSnapshot snapshot)
    {
        var included = snapshot.IncludedSourceIds;
        var sources = snapshot.Sources.Where(source => included.Contains(source.SourceId))
            .GroupBy(source => source.SourceId, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.First()).Where(source => !source.IsRetracted && !source.NeedsEditorialReview)
            .ToDictionary(source => source.SourceId, StringComparer.Ordinal);
        var eligible = snapshot.Evidence.Where(item => item.Verbatim && sources.TryGetValue(item.SourceId, out var source) &&
            AcademicPdfEvidence.Supports(source, item.Content, item.Locator)).ToLookup(item => item.EvidenceId, StringComparer.Ordinal);
        var sourcesWithEvidence = eligible.SelectMany(group => group).Select(item => sources[item.SourceId]).DistinctBy(WorkIdentity).ToArray();
        var plan = snapshot.Plan;
        var terms = plan?.Keywords is { Count: > 0 } keywords ? keywords : new[] { plan?.ResearchQuestion ?? snapshot.Request.ResearchQuestion };
        var subject = new AcademicSearchTopics(terms, plan?.GeographicScope);
        var comparisons = snapshot.Themes.Where(theme =>
        {
            if (!theme.ThemeId.StartsWith("outcome-comparison-", StringComparison.Ordinal) &&
                !theme.ThemeId.StartsWith("qualitative-comparison-", StringComparison.Ordinal)) return false;
            var supporting = theme.SupportingEvidenceIds.Concat(theme.ContradictingEvidenceIds).SelectMany(id => eligible[id]).ToArray();
            return supporting.Where(item => subject.Relevance("", item.Content) > 0)
                .Select(item => WorkIdentity(sources[item.SourceId])).Distinct(StringComparer.Ordinal).Skip(1).Any();
        }).Select(theme => theme.ThemeId).ToHashSet(StringComparer.Ordinal);
        // Catalog metadata and a reviewed PDF passage do not verify editorial peer-review status.
        var peerTargetUnverified = (plan?.MinimumPeerReviewed ?? snapshot.Request.MinimumPeerReviewed) is > 0;
        var thin = comparisons.Count == 0 || peerTargetUnverified ||
            sourcesWithEvidence.Length < (plan?.MinimumSources ?? snapshot.Request.MinimumSources ?? 0);
        var kind = snapshot.Request.Deliverable == AcademicDeliverable.ResearchProposal ? AcademicReportKind.ResearchProposal :
            thin ? AcademicReportKind.PreliminaryEvidenceBrief : AcademicReportKind.EvidenceReview;
        return new(kind, thin, sourcesWithEvidence.Length, sourcesWithEvidence.Count(AcademicPdfEvidence.HasReviewedPassage), comparisons.Count > 0)
            { TopicalComparisonIds = comparisons };
    }

    internal static string WorkIdentity(AcademicSourceRecord source) =>
        source.IdentifierKind is AcademicIdentifierKind.Doi or AcademicIdentifierKind.Isbn && source.IdentifierValue is { Length: > 0 } id
            ? $"{source.IdentifierKind}:{id.Trim().ToLowerInvariant()}" : source.DedupKey;

    public static string Label(AcademicReportKind kind, string language)
    {
        var text = AcademicReportLanguage.For(language);
        return kind switch
        {
            AcademicReportKind.ResearchProposal => text.Proposal,
            AcademicReportKind.EvidenceReview => text.Review,
            _ => text.Brief,
        };
    }

    internal static string ProposalAim(AcademicResearchPlan plan, string language)
    {
        var methods = plan.Methodologies.Append(plan.Method).ToHashSet();
        var method = methods.Contains(AcademicMethod.MixedMethods) ||
            methods.Contains(AcademicMethod.Qualitative) && methods.Contains(AcademicMethod.Quantitative)
            ? AcademicMethod.MixedMethods : plan.Method;
        var aims = method switch
        {
            AcademicMethod.Qualitative or AcademicMethod.CaseStudy => (
                "The aim is to explain where accounts of the same process converge or diverge and which circumstances could account for those differences.",
                "الهدف تفسير مواضع الاتفاق والاختلاف بين روايات العملية نفسها وتحديد الظروف التي قد تفسر الاختلاف.",
                "ئامانج ڕوونکردنەوەی خاڵە هاوبەش و جیاوازەکانی باسەکانە سەبارەت بە هەمان پرۆسە و دیاریکردنی هۆکاری جیاوازییەکان.",
                "研究旨在解释对同一过程的描述在哪些方面一致或分歧，以及哪些情境因素可能解释差异。"),
            AcademicMethod.Quantitative => (
                "The aim is to estimate the outcome or association in the question and determine how measurement choices and uncertainty affect its interpretation.",
                "الهدف تقدير النتيجة أو الارتباط موضوع السؤال وبيان أثر خيارات القياس وعدم اليقين في تفسير التقدير.",
                "ئامانج هەڵسەنگاندنی ئەنجام یان پەیوەندیی ناو پرسیارەکە و کاریگەریی پێوانەکردن و نادڵنیاییە لەسەر لێکدانەوەکەی.",
                "研究旨在估计问题所涉及的结果或关联，并说明测量选择与不确定性如何影响解释。"),
            AcademicMethod.MixedMethods => (
                "The aim is to examine whether measurements and case accounts support the same explanation for the variation under study and where they diverge.",
                "الهدف فحص مدى اتفاق القياسات وروايات الحالات على تفسير التباين وتحديد مواضع الاختلاف.",
                "ئامانج پشکنینی ئەوەیە پێوانەکان و باسەکانی حاڵەتەکان تا کوێ پشتگیری لە هەمان لێکدانەوەی جیاوازییەکان دەکەن.",
                "研究旨在考察测量结果与个案叙述对所研究差异的解释在哪些方面一致或分歧。"),
            AcademicMethod.DoctrinalLegal => (
                "The aim is to identify the authorities that govern the question and determine where competing readings would change the conclusion.",
                "الهدف تحديد المراجع القانونية الحاكمة للمسألة ومواضع تغير النتيجة باختلاف التفسير.",
                "ئامانج دیاریکردنی سەرچاوە یاساییە حاکمەکانە بۆ بابەتەکە و ئەو خاڵانەی جیاوازیی تەفسیر دەرئەنجام دەگۆڕێت.",
                "研究旨在确定适用于该问题的法律依据，并说明不同解释在哪些情形下会改变结论。"),
            AcademicMethod.Comparative => (
                "The aim is to distinguish differences between the cases from differences in how each case defines and records the phenomenon.",
                "الهدف تمييز الفروق بين الحالات من الفروق الناشئة عن تعريف الظاهرة وتوثيقها في كل حالة.",
                "ئامانج جیاکردنەوەی جیاوازیی نێوان حاڵەتەکانە لە جیاوازیی شێوازی پێناسەکردن و تۆمارکردنی دیاردەکە.",
                "研究旨在区分个案本身的差异与界定、记录该现象的方式所造成的差异。"),
            _ => (
                "The aim is to establish which claims in the literature speak to the question, what evidence supports each, and how far those claims apply across settings.",
                "الهدف تحديد ادعاءات الأدبيات ذات الصلة بالسؤال، وأدلة كل ادعاء ومدى انطباقه في سياقات مختلفة.",
                "ئامانج دیاریکردنی بانگەشە پەیوەندیدارەکانی ئەدەبیات، بەڵگەی پشتگیر بۆ هەریەک و سنووری گونجاویان لە بارودۆخە جیاوازەکاندا.",
                "研究旨在确定哪些文献论点与问题相关、每一论点有何证据支持，以及适用于哪些情境。"),
        };
        return language.Split('-', '_')[0].ToLowerInvariant() switch
        {
            "ar" => aims.Item2, "ku" or "ckb" => aims.Item3, "zh" => aims.Item4, _ => aims.Item1,
        };
    }

    public static IReadOnlyList<string> ReviewOutline(string language)
    {
        var text = AcademicReportLanguage.For(language);
        return [text.ReviewQuestion, text.Literature, text.Interpretation];
    }

    public static IReadOnlyList<string> ProposalOutline(string language)
    {
        var text = AcademicReportLanguage.For(language);
        return [text.Aims, text.Literature, .. AcademicProposalDesign.Headings(language)];
    }
}

internal sealed record AcademicReportLanguage(
    string Brief, string Review, string Proposal, string ReviewQuestion, string Aims, string Literature, string Interpretation,
    string BriefBasis, string ReviewBasis, string ProposalBasis, string StudentRationale, string Population,
    string ProposedQuestions, string ReviewQuestions, string OneAbstract, string ThinEvidence, string ReviewedRange,
    string Fieldwork, string NextEvidence, string ProposalGap, string FurtherReading)
{
    internal static AcademicReportLanguage For(string language) => language.Split('-', '_')[0].ToLowerInvariant() switch
    {
        "ar" => new("موجز أولي للأدلة", "مراجعة الأدلة", "مقترح بحثي", "سؤال المراجعة ونطاقها", "سؤال البحث وأهدافه",
            "ما تقوله الأدبيات", "التفسير وحدود الأدلة",
            "يتناول هذا الموجز السؤال الآتي على ضوء المواد التي جرت مراجعتها. {0}", "تبحث هذه المراجعة في السؤال الآتي. {0}", "ينطلق البحث المقترح من السؤال الآتي. {0}",
            "مبررات البحث والمساهمة المتوقعة — من موجز الطالب", "مجتمع الدراسة وسياقها — {0}", "ستوجّه الأسئلة التالية اختيار الأدلة وتحليلها.", "تحدد الأسئلة التالية ما تسعى المراجعة إلى تفسيره.",
            "تقتصر المادة على مقاطع من ملخص عمل واحد. تبيّن هذه المقاطع ما أورده مؤلفوه، ولا تكفي لتقييم تصميم الدراسة أو المقارنة مع نتائج مستقلة.",
            "تمنح المقاطع المختارة أساساً أولياً للمناقشة. يلزم الرجوع إلى دراسات مستقلة تتناول السؤال نفسه والتحقق من مناهجها قبل تعميم النتائج.",
            "تنحصر المقارنة في النتائج التي تصفها المقاطع ضمن شروط متقاربة. ينبغي مراعاة اختلاف السياقات والعينات قبل نقل الاستنتاج إلى نطاق آخر.",
            "تقتصر المادة المحللة هنا على المصادر التي روجعت. ويتطلب عرض نتائج الدراسة الميدانية بياناتها الأصلية وتحليلها الموثق.",
            "للتحقق من انطباق الأدلة على «{0}»، يلزم توثيق السياق والفئة ووحدة التحليل لكل دراسة ومقارنتها بما تحدده الخطة.",
            "ستستعين الدراسة بالأدبيات في تحديد ما ينبغي بحثه. ستُختبر ملاءمة المفاهيم للنطاق المقترح عند جمع المواد وتحليلها.",
            "ينبغي فحص تعريفات المفاهيم واختيار العينة وطريقة التحليل في النصوص الكاملة قبل استخلاص استنتاج أوسع."),
        "ku" or "ckb" => new("پوختەی سەرەتایی بەڵگەکان", "پێداچوونەوەی بەڵگەکان", "پێشنیاری توێژینەوە", "پرسیار و سنووری پێداچوونەوە", "پرسیار و ئامانجەکانی توێژینەوە",
            "بەڵگەکانی ئەدەبیاتی توێژینەوە", "لێکدانەوە و سنووری بەڵگەکان",
            "ئەم پوختەیە لە ڕووناکی سەرچاوە پێداچوونەوەکراوەکاندا ئەم پرسیارە دەخاتە ڕوو. {0}", "ئەم پێداچوونەوەیە لەم پرسیارە دەکۆڵێتەوە. {0}", "توێژینەوە پێشنیارکراوەکە لەم پرسیارەوە دەست پێ دەکات. {0}",
            "هۆکاری توێژینەوە و بەشداریی چاوەڕوانکراو — لە پوختەی خوێندکارەوە", "کۆمەڵگە و چوارچێوەی توێژینەوە — {0}", "ئەم پرسیارانە ڕێنمایی هەڵبژاردن و شیکردنەوەی بەڵگەکان دەکەن.", "ئەم پرسیارانە ئامانجی پێداچوونەوەکە دیاری دەکەن.",
            "پارچەکان تەنها لە پوختەی یەک سەرچاوەوە وەرگیراون. ئەوەی نووسەران گوتوویانە دەردەخەن، بەڵام بۆ هەڵسەنگاندنی دیزاین و بەراورد لەگەڵ بەڵگەی سەربەخۆ بەس نین.",
            "پارچە هەڵبژێردراوەکان بنەمایەکی سەرەتایی دابین دەکەن. پێش گشتاندن پێویستە توێژینەوە سەربەخۆکان لەسەر هەمان پرسیار و ڕێبازیان بپشکنرێن.",
            "بەراوردەکە ئەو ئەنجامانە دەگرێتەوە کە بە مەرجی هاوشێوە باس کراون. پێش گواستنەوەی دەرئەنجام، جیاوازیی بارودۆخ و نموونەکان بپشکنە.",
            "بەڵگەکانی ئەم ڕاپۆرتە لە سەرچاوە پێداچوونەوەکراوەکانەوە هاتوون. ڕاگەیاندنی ئەنجامی توێژینەوەی مەیدانی پێویستی بە داتا ڕەسەنەکان و شیکردنەوەی تۆمارکراویان هەیە.",
            "بۆ پشکنینی گونجاوی بەڵگەکان لە «{0}»، بارودۆخ و کۆمەڵگە و یەکەی شیکردنەوەی هەر توێژینەوەیەک لەگەڵ سنووری پلانەکە بەراورد بکە.",
            "توێژینەوەکە ئەدەبیات بۆ دیاریکردنی پرسەکانی پشکنین بەکار دەهێنێت. گونجاوی چەمکەکان لە کاتی کۆکردنەوە و شیکردنەوەی ماددەکاندا دەپشکنرێت.",
            "پێش دەرئەنجامی فراوانتر، پێناسەی چەمکەکان و شێوازی نموونەگیری و شیکردنەوە لە دەقی تەواودا بپشکنە."),
        "zh" => new("初步证据简报", "证据综述", "研究计划书", "综述问题与范围", "研究问题与目标", "文献中的证据", "解释与证据局限",
            "本简报根据已审阅的材料探讨以下问题。{0}", "本综述探讨以下问题。{0}", "拟议研究将探讨以下问题。{0}",
            "学生研究简报中的研究理由与预期贡献", "研究对象与情境　{0}", "以下问题将指导材料的选择与分析。", "以下问题界定本综述希望解释的内容。",
            "现有摘录仅来自一项工作的摘要，可以说明作者报告了什么，尚不足以评估研究设计或将其与独立结果比较。",
            "所选摘录可作为讨论的起点。在推广结论前，仍需审阅针对同一问题的独立研究及其方法。",
            "比较限于摘录中条件相近的论述。将结论用于其他情境前，仍需考察样本与研究环境的差异。",
            "本报告分析的是已审阅的来源。报告实地研究结果还需要原始数据及有记录的分析。",
            "为判断证据能否适用于“{0}”，应记录各研究的情境、人群和分析单位，并与计划逐项比较。",
            "拟议研究将据此确定需要考察的内容，并在收集和分析材料时检验相关概念是否适用于拟定的研究范围。",
            "在形成更广泛的结论前，应查阅全文，核对概念的定义、取样方式及分析方法。"),
        _ => new("Preliminary evidence brief", "Evidence review", "Research proposal", "Review question and scope", "Research question and aims",
            "Evidence from the literature", "Interpretation and limits",
            "This preliminary evidence brief examines the material available for the following question. {0}",
            "This review examines the following question. {0}", "The proposed study will address the following question. {0}",
            "Research rationale and expected contribution — from the student’s brief", "Study population and context — {0}",
            "The following questions will guide the choice of evidence and the analysis.", "These questions define what the review seeks to explain.",
            "The reviewed material comes from one abstract. It establishes what the authors reported. Assessing the design and comparing the account with independent findings requires further sources.",
            "The selected passages provide a starting point. Independent studies addressing the same question and a review of their methods are needed before drawing a broader conclusion.",
            "The comparison applies to the statements for which the reviewed passages describe comparable conditions. Differences in setting and sample still matter when judging whether a result transfers.",
            "The material analysed here comes from reviewed sources. Reporting findings from the proposed fieldwork would require the study’s own data and a documented analysis.",
            "To judge whether the published evidence applies in {0}, compare whom each study examined, where its observations were made and which outcome it assessed.",
            "The literature helps define what the proposed study should investigate. The study will test the relevance of those concepts to its setting when collecting and analysing the material.",
            "Read the full studies to check how each defines its concepts, selects its sample and analyses its material before drawing a wider conclusion."),
    };
}
