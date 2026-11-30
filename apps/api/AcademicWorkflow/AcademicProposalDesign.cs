namespace Taslim.Api.AcademicWorkflow;

/// <summary>Prospective design guidance for a proposal. Nothing here represents collected data or a finding.</summary>
internal static class AcademicProposalDesign
{
    internal static IReadOnlyList<string> Headings(string language) => Locale(language) switch
    {
        "ar" => ["تصميم الدراسة والاختيار", "جمع البيانات", "خطة التحليل", "الأخلاقيات وإدارة البيانات", "حدود الدراسة", "الإسهام المتوقع"],
        "ckb" => ["دیزاینی توێژینەوە و هەڵبژاردن", "کۆکردنەوەی داتا", "پلانی شیکاری", "ڕەوشتی توێژینەوە و بەڕێوەبردنی داتا", "سنووردارییەکان", "بەشداریی چاوەڕوانکراو"],
        "zh" => ["研究设计与选取", "资料收集", "分析计划", "研究伦理与数据管理", "研究局限", "预期贡献"],
        _ => ["Study design and selection", "Data collection", "Analysis plan", "Ethics and data handling", "Limitations", "Intended contribution"],
    };

    internal static IReadOnlyList<(string Heading, IReadOnlyList<string> Paragraphs)> Sections(AcademicWorkflowSnapshot snapshot)
    {
        var plan = snapshot.Plan ?? throw new ArgumentException("A proposal requires a saved plan.", nameof(snapshot));
        var locale = Locale(snapshot.Request.Language);
        var copy = General(locale);
        var selected = plan.Methodologies.Count == 0 ? new[] { plan.Method } : plan.Methodologies;
        // The mixed-methods passage covers both strands and explains how they connect.
        var methods = selected.Distinct().Where(m => !selected.Contains(AcademicMethod.MixedMethods)
            || m is not (AcademicMethod.Qualitative or AcademicMethod.Quantitative)).ToArray();
        var approaches = methods.Select(method => locale switch
        {
            "ar" => Arabic(method),
            "ckb" => Kurdish(method),
            "zh" => Chinese(method),
            _ => English(method),
        }).ToList();

        var planned = plan.PlannedMethods ?? snapshot.Request.PlannedMethods;
        var interview = !string.IsNullOrWhiteSpace(planned) && IsInterviewDesign(planned);
        var qualitative = Array.IndexOf(methods, AcademicMethod.Qualitative);
        if (qualitative >= 0 && !string.IsNullOrWhiteSpace(planned))
        {
            // The approved procedures take precedence over the suggested interview design.
            var specified = SpecifiedQualitative(locale);
            approaches[qualitative] = approaches[qualitative] with
            {
                Selection = specified.Selection, Collection = interview ? specified.Interviews : specified.OtherCollection,
            };
        }

        var design = new List<string>();
        if (!string.IsNullOrWhiteSpace(planned)) design.Add(string.Format(copy.StudentDesign, planned.Trim()));
        if (!string.IsNullOrWhiteSpace(plan.PopulationOrContext) &&
            !string.Equals(plan.PopulationOrContext.Trim(), planned?.Trim(), StringComparison.Ordinal))
            design.Add(string.Format(copy.Scope, plan.PopulationOrContext.Trim()));
        design.AddRange(approaches.Select(a => a.Selection));

        var collection = approaches.Select(a => a.Collection).ToList();
        if (interview)
            collection.AddRange(InterviewProbes(plan.SubQuestions, locale));
        var analysis = approaches.Select(a => a.Analysis).ToList();
        if (plan.SubQuestions.Count > 0) analysis.Add(copy.QuestionTrace);
        var mayInvolvePeople = !UsesOnlyDocuments(planned, interview) && methods.Any(m => m is
            AcademicMethod.Qualitative or AcademicMethod.Quantitative or AcademicMethod.MixedMethods or
            AcademicMethod.CaseStudy or AcademicMethod.Comparative);
        var headings = Headings(locale);
        return [
            (headings[0], design),
            (headings[1], collection),
            (headings[2], analysis),
            (headings[3], [mayInvolvePeople ? copy.PrimaryEthics : copy.SourceEthics]),
            (headings[4], approaches.Select(a => a.Limit).ToArray()),
            (headings[5], approaches.Select(a => a.Contribution).ToArray()),
        ];
    }

    private static string Locale(string language) => language.Split('-', '_')[0].ToLowerInvariant() switch
    {
        "ku" or "ckb" => "ckb", "ar" => "ar", "zh" => "zh", _ => "en",
    };

    private static (string Selection, string Interviews, string OtherCollection) SpecifiedQualitative(string locale) => locale switch
    {
        "ar" => ("انطلاقاً من الإجراءات المعتمدة، سيحدّد الباحث شروط الأهلية وكيفية الوصول إلى الحالات والمنظورات التي تمثلها. وستدوّن أسباب إنهاء الاختيار وما ظل خارج نطاقه.",
            "سيبدأ دليل المقابلة بأسئلة مفتوحة عن تجربة عايشها المشارك، ثم يتتبع تسلسلها. وستسجّل الملاحظات ما شاهده المشارك مباشرة وما استنتجه، مع إبقاء الأسئلة اللاحقة محايدة تجاه التفسير المحتمل.",
            "سيطبّق الباحث دليلاً موحّداً على المواد المحددة في الخطة، موثقاً السياق والتاريخ ومصدر كل مادة. وستُفصل الملاحظات الأصلية عن التفسيرات التي تنشأ أثناء التحليل."),
        "ckb" => ("بە پێی ڕێکارە پەسەندکراوەکان، توێژەر دیاری دەکات کام کەیس دەگونجێت، چۆن دەست دەکەوێت و نوێنەرایەتیی چ دیدگایەک دەکات. هۆکاری کۆتاییهێنان بە هەڵبژاردن و دیدگا ماوەکان تۆمار دەکرێن.",
            "ڕێنمایی چاوپێکەوتن بە پرسیاری کراوە دەربارەی ئەزموونێکی ڕاستەوخۆ دەست پێ دەکات و ڕیزبەندیی ڕووداوەکە دەگرێتەوە. لە تێبینییەکاندا ئەوەی بەشداربوو بینیویەتی لە لێکدانەوەکەی جیا دەکرێتەوە و پرسیاری دواتر وەڵامێکی دیاریکراو پێشنیار ناکات.",
            "ڕێنماییەکی هاوبەش بۆ ئەو ماددانە بەکاردێت کە لە پلاندا دیاری کراون. چوارچێوە، بەروار و سەرچاوەی هەر ماددەیەک تۆمار دەکرێت. تێبینیی سەرەتایی لە لێکدانەوەی کاتی شیکاری جیا دەکرێتەوە."),
        "zh" => ("将依据计划所定步骤，说明哪些个案符合条件、如何取得材料，以及选取的案例涵盖了哪些视角。将记录停止选取的理由及仍未涵盖的部分。",
            "访谈指南将从参与者亲历的事件问起，以开放式追问梳理事情的经过。访谈笔记将区分亲眼所见与个人推断，后续提问将避免暗示预期答案。",
            "将按统一指南收集计划指定的材料，记录每份材料的情境、日期和来源，并将原始记录与分析过程中产生的解释分别保存。"),
        _ => ("Using the agreed procedures, the researcher would document eligibility, the route to each case and the perspectives represented. The selection memo would explain the stopping decision and which perspectives remain outside the sample.",
            "The interview guide would open with a first-hand event and follow its sequence using open prompts. Interview notes would distinguish direct observation from inference, and follow-up wording would leave room for an account that challenges the researcher’s expectations.",
            "The researcher would use a common guide for the materials specified in the plan, recording their setting, date and origin. Original records would be kept separate from interpretations developed during analysis."),
    };

    private static bool ContainsAny(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static bool IsInterviewDesign(string procedures) =>
        ContainsAny(procedures, "interview", "مقابل", "چاوپێکەوتن", "访谈", "訪談") &&
        !ContainsAny(procedures, "no interviews", "without interviews", "not conduct interviews", "interviews will not",
            "archived interview", "published interview", "existing interview transcript",
            "دون مقابلات", "لن تجرى مقابلات", "مقابلات منشورة", "بێ چاوپێکەوتن", "چاوپێکەوتنی ئەرشیفکراو",
            "不开展访谈", "不进行访谈", "既有访谈记录", "已发表的访谈");

    private static bool UsesOnlyDocuments(string? procedures, bool interviews) =>
        !string.IsNullOrWhiteSpace(procedures) && !interviews &&
        ContainsAny(procedures, "archival", "archives", "archived", "documentary", "document analysis",
            "document review", "analysis of documents", "policy documents", "official documents", "public documents",
            "existing documents", "published documents", "desk research", "secondary data", "secondary analysis",
            "existing records", "published records", "published interviews", "existing interview transcripts", "تحليل الوثائق", "وثائق رسمية", "أرشيف", "سجلات قائمة",
            "بەڵگەنامە", "ئەرشیف", "تۆمارە هەبووەکان", "档案", "文献", "公开文件", "既有记录") &&
        !ContainsAny(procedures, "focus group", "participant observation", "field observation", "fieldwork",
            "questionnaire", "survey participants", "administer a survey", "recruit",
            "مجموعات تركيز", "استبيان", "ملاحظة ميدانية", "گرووپی گفتوگۆ", "ڕاپرسی", "تێبینیی مەیدانی",
            "焦点小组", "现场观察", "参与观察", "问卷", "招募");

    private enum Probe { Responsibilities, Exchange, Barriers, Episode }

    private static IEnumerable<string> InterviewProbes(IReadOnlyList<string> questions, string locale)
    {
        var used = new HashSet<Probe>();
        for (var i = 0; i < questions.Count; i++)
        {
            var question = questions[i];
            Probe? kind = ContainsAny(question, "barrier", "challenge", "enabler", "opportunit", "obstacle", "تحد", "عوائق", "فرص", "ئاستەنگ", "هەل", "障碍", "挑战", "机遇") ? Probe.Barriers :
                ContainsAny(question, "interact", "exchange", "coordinat", "communicat", "collaborat", "تفاعل", "تبادل", "تنسيق", "پەیوەندی", "ئاڵوگۆڕ", "互动", "交流", "协调") ? Probe.Exchange :
                ContainsAny(question, "role", "responsibilit", "involvement", "دور", "مسؤولي", "ڕۆڵ", "بەرپرسیار", "角色", "职责") ? Probe.Responsibilities : null;
            if (kind is { } dimension && used.Add(dimension))
                yield return string.Format(ProbeText(locale, dimension), i + 1);
        }
        if (used.Count == 0 && questions.Count > 0)
            yield return string.Format(ProbeText(locale, Probe.Episode), 1);
    }

    private static string ProbeText(string locale, Probe dimension) => (locale, dimension) switch
    {
        ("ar", Probe.Responsibilities) => "للسؤال الفرعي {0}، اطلب من المشارك وصف قرار محدد. من قدم المشورة، ومن كان له حق القرار، وكيف عرف المشارك ما حدث بعد ذلك؟",
        ("ar", Probe.Exchange) => "للسؤال الفرعي {0}، اسأل كل طرف على حدة عما طلبه خلال تواصل محدد، وكيف فهم الرد، وما الذي تغيّر بعده. قارن الروايات من دون كشف أقوال الطرف الآخر.",
        ("ar", Probe.Barriers) => "للسؤال الفرعي {0}، قارن واقعة تعطل فيها التقدم بأخرى تيسّر فيها. ما الذي اختلف عند نقطة التحول، وأي مثال يضعف تفسير المشارك؟",
        ("ar", _) => "للسؤال الفرعي {0}، اطلب واقعة عايشها المشارك، ثم اسأله أي التفاصيل شهدها بنفسه وأيها وصلته عن آخرين.",
        ("ckb", Probe.Responsibilities) => "بۆ پرسیاری لاوەکی {0}، داوا لە بەشداربوو بکە بڕیارێکی دیاریکراو بگێڕێتەوە. کێ ڕاوێژی دا، کێ مافی بڕیاردانی هەبوو و بەشداربوو چۆن لە ئەنجامەکە ئاگادار بوو؟",
        ("ckb", Probe.Exchange) => "بۆ پرسیاری لاوەکی {0}، لە هەر لایەنێک بە جیا بپرسە لە پەیوەندییەکی دیاریکراودا داوای چی کرا، چۆن لە وەڵامەکە تێگەیشت و دوای ئەوە چی گۆڕا. گێڕانەوەکان بەبێ ئاشکراکردنی قسەی نهێنیی ئەوی تر بەراورد بکە.",
        ("ckb", Probe.Barriers) => "بۆ پرسیاری لاوەکی {0}، نموونەیەک کە کارەکە تێیدا وەستا لەگەڵ نموونەیەک کە پێشکەوت بەراورد بکە. لە خاڵی گۆڕاندا چی جیاواز بوو و کام نموونە لێکدانەوەی بەشداربوو دەخاتە ژێر پرسیار؟",
        ("ckb", _) => "بۆ پرسیاری لاوەکی {0}، داوای گێڕانەوەی ڕووداوێکی دیاریکراو بکە. بەشداربوو خۆی چ وردەکارییەکی بینی و چی لە کەسێکی تر بیست؟",
        ("zh", Probe.Responsibilities) => "针对子问题 {0}，可请参与者回顾一次具体决策，并询问谁提供建议、谁有权决定，以及参与者如何得知后续情况。",
        ("zh", Probe.Exchange) => "针对子问题 {0}，可分别询问沟通双方当时提出了什么请求、如何理解对方的答复及之后发生了什么变化。比较叙述时将保护对方发言的保密性。",
        ("zh", Probe.Barriers) => "针对子问题 {0}，可请参与者比较一个进展受阻的案例和另一个得以推进的案例。转折点有何差异？有没有与其解释不一致的例子？",
        ("zh", _) => "针对子问题 {0}，可请参与者回顾亲历的一件事，区分哪些细节来自亲眼所见，哪些是事后听说的。",
        (_, Probe.Responsibilities) => "For sub-question {0}, ask the participant to reconstruct a particular decision. Who offered advice, who could make the decision, and how did the participant learn what happened next?",
        (_, Probe.Exchange) => "For sub-question {0}, ask each side of a contact, separately, what was requested, how the response was understood and what changed afterward. Compare the accounts without disclosing the other party’s confidential statements.",
        (_, Probe.Barriers) => "For sub-question {0}, contrast one episode where progress stalled with another where it was possible. What differed at the turning point, and what example would challenge the participant’s explanation?",
        _ => "For sub-question {0}, invite a first-hand example. Ask which details the participant observed directly and which they learned from someone else.",
    };

    private sealed record DesignText(string Selection, string Collection, string Analysis, string Limit, string Contribution);
    private sealed record GeneralText(string StudentDesign, string Scope, string QuestionTrace, string PrimaryEthics, string SourceEthics);

    private static GeneralText General(string locale) => locale switch
    {
        "ar" => new("تنص الخطة على اعتماد الإجراءات الآتية «{0}».", "تصف الخطة مجتمع الدراسة أو سياقها بعبارة «{0}». وسيوضح سجل الاختيار صلة كل حالة أو مصدر بهذا النطاق.",
            "ستخصص خانة لكل سؤال فرعي في سجل التحليل، تبيّن ما يدعم كل تفسير وما يضعفه وأين تبقى الإجابة غير محسومة.",
            "قبل التجنيد أو الاطلاع على سجلات مقيدة، ينبغي تحديد الموافقات الأخلاقية والمؤسسية المنطبقة. إذا شارك أفراد، فستكون المشاركة طوعية، وسيُشرح لهم استخدام بياناتهم وحدود الانسحاب. وستُفصل بيانات الهوية عن مواد التحليل ويُقيّد الوصول إليها. وعند الاقتباس ستُراجع تفاصيل الدور والموقع التي قد تكشف هوية شخص حتى بعد حذف اسمه.",
            "ستُوثق نسبة كل مادة وشروط الوصول إليها وإعادة استخدامها. وقبل تحليل سجلات غير علنية ستُحدَّد الأذونات اللازمة، وتُحذف المعرّفات الشخصية من ملاحظات العمل ما لم يقتضها السؤال. وسيقتصر النشر على المواد المسموح بعرضها."),
        "ckb" => new("ئەو ڕێکارانەی لە پلانەکەدا دیاری کراون بریتین لە «{0}».", "لە پلانەکەدا کۆمەڵگە یان چوارچێوەی توێژینەوەکە بە وشەکانی «{0}» دیاری کراوە. لە تۆماری هەڵبژاردندا پەیوەندیی هەر کەیس یان سەرچاوەیەک بەو چوارچێوەیە ڕوون دەکرێتەوە.",
            "لە تۆماری شیکاریدا بۆ هەر پرسیارێکی لاوەکی دیاری دەکرێت چ ماددەیەک پشتگیریی لێکدانەوەکە دەکات، چی لاوازی دەکات و چی هێشتا بێ وەڵامە.",
            "پێش بانگهێشتی بەشداربووان یان دەستگەیشتن بە تۆماری سنووردار، مۆڵەتە ڕەوشتی و دامەزراوەییە پەیوەندیدارەکان دیاری دەکرێن. ئەگەر کەسانێک بەشدار بن، بە ئازادی ڕەزامەندی دەدەن و دەزانن داتاکانیان چۆن بەکاردێت و تا کەی دەتوانن بکشێنەوە. ناسنامەکان جیا لە ماددەی شیکاری هەڵدەگیرێن. پێش بڵاوکردنەوەی وتەیەک، وردەکاریی ڕۆڵ و شوێنیش دەپشکنرێت بۆ ئەوەی خاوەنەکەی نەناسرێتەوە.",
            "سەرچاوەی هەر ماددەیەک و مەرجەکانی دەستگەیشتن و بەکارهێنانەوەی تۆمار دەکرێن. پێش شیکردنەوەی تۆماری نائاشکرا مۆڵەتی پێویست دیاری دەکرێت. زانیاریی ناسێنەری کەسی لە تێبینییەکان دادەماڵرێت مەگەر بۆ پرسیارەکە پێویست بێت. تەنها ئەو ماددانە بڵاو دەکرێنەوە کە مۆڵەتیان هەیە."),
        "zh" => new("计划中拟采用的具体步骤为“{0}”。", "计划界定的研究对象或情境为“{0}”。选取记录将说明每个案例或来源为何属于这一范围。",
            "分析记录将按子问题逐项列出支持某一解释的材料、对该解释构成挑战的材料，以及尚缺依据的问题。",
            "招募参与者或查阅受限制的记录前，将确认适用的伦理审查与机构许可。若有人参与，将说明资料用途及可撤回的条件，由其自愿同意。身份信息将与分析材料分开保存并限制访问。引用发言前还将检查职务和地点等细节是否可能暴露身份。",
            "将记录每份材料的出处、获取条件和再利用许可。查阅非公开记录前将确认权限；除非研究问题确有需要，工作笔记将删去个人标识。发表时只使用许可范围内的材料。"),
        _ => new("The plan specifies “{0}”.", "The plan defines the study population or context as “{0}”. A selection log would explain how each case or source fits that scope.",
            "For each sub-question, the analysis record would distinguish the material supporting an interpretation, any evidence that challenges it, and what remains unresolved.",
            "Before recruitment or access to restricted records, the researcher would establish which ethics review and institutional permissions apply. If people take part, they would decide voluntarily after learning how their material will be used and when they can withdraw it. Identifiers would be stored separately with restricted access. Quotations would be checked for combinations of role and location that could identify a speaker.",
            "The researcher would record the origin, access conditions and reuse permissions of each source. Before using non-public records, the researcher would establish permission and remove personal identifiers from working notes unless the research question requires them. Publication would be limited to material cleared for disclosure."),
    };

    private static DesignText English(AcademicMethod method) => method switch
    {
        AcademicMethod.Qualitative => new(
            "A qualitative design would examine how people interpret events in context. Purposive selection could seek contrasting experiences relevant to the question. The sampling memo would record why each case adds a perspective and when further cases cease to change the developing account.",
            "For semi-structured interviews, the guide would invite a participant to reconstruct one concrete episode, then probe its sequence, their own involvement and an exception. For documentary or observational material the same prompts would guide field notes, with the speaker or source and setting recorded separately.",
            "The researcher would code concrete episodes, compare interpretations within and across perspectives, and build themes from related codes. A case that does not fit an emerging theme would be used to revise its boundaries. An analytic memo would link each retained theme to excerpts and competing readings.",
            "Some experiences may be absent from the accessible material. The analysis would identify whose perspective is represented and where accounts disagree, so readers can judge transferability.",
            "The proposed output is an account of how interpretations vary by context, illustrated by traceable cases. It would identify circumstances under which an explanation fits and where another explanation deserves testing."),
        AcademicMethod.Quantitative => new(
            "The design would define an observation unit, target population, eligible sampling frame, exposures and outcomes before analysis. The planned precision and likely non-response would inform sample size or, for existing records, the precision the available sample could support.",
            "A data dictionary would specify each measure, unit, reference period and permitted value. The instrument or extraction form would be piloted, and missing observations and exclusions logged by reason.",
            "The analysis would describe distributions and missingness before estimating the prespecified comparisons with uncertainty intervals. Sensitivity checks would vary plausible assumptions about missing data or confounding.",
            "Coverage of the sampling frame and measurement error would limit interpretation. Associations from an observational design would need separate evidence before they could support causal claims.",
            "The study could provide estimates for defined populations and measures, with uncertainty and sensitivity to assumptions visible beside each comparison."),
        AcademicMethod.MixedMethods => new(
            "A mixed-methods design would specify which part of the question requires numerical estimates and which calls for accounts of experience. It would define the population for each strand and how cases in the strands relate.",
            "The quantitative strand would use a common set of measures. The qualitative strand would collect detailed accounts from cases chosen to illuminate variation. Where records need linking, the plan would specify permission and a protected linking key.",
            "Each strand would first be analysed on its own terms. A joint display would then align estimates with qualitative accounts for each sub-question, showing convergence, divergence and cases addressed by only one strand.",
            "Different sampling frames or collection periods can make apparent disagreements difficult to interpret. Integration would document these differences before proposing an explanation.",
            "The study could show which observed patterns have plausible contextual explanations and where further evidence is needed to connect the two strands."),
        AcademicMethod.CaseStudy => new(
            "The proposal would bound each case by setting, period and unit of analysis. Case selection would explain why that case can illuminate the research question and what lies outside its boundary.",
            "A case file would log the origin and date of each document, observation or account. Sources describing the same episode would be linked while disagreements in timing or interpretation remain visible.",
            "Within each case the researcher would build a chronology, examine rival explanations and link each inference to case material. Any comparison across cases would use common questions while retaining differences in context.",
            "Restricted access to a case can leave important events undocumented. The report would distinguish an unknown detail from evidence that an event did not occur.",
            "The study could develop a contextual explanation and state the conditions under which it might be investigated in another case."),
        AcademicMethod.Comparative => new(
            "The researcher would choose comparison units and explain why their similarities and differences make the contrast informative. A common observation period and explicit inclusion rules would define the comparison.",
            "The same collection guide would be applied to each unit. A comparison log would record differences in definitions, access and available records before assembling a common dataset or case table.",
            "A matrix would compare units on prespecified dimensions, then examine whether a difference persists under alternative definitions or case selection. Within-unit variation would be retained.",
            "Different institutions or record systems may describe similar events differently. Comparisons would be qualified wherever measures or source coverage cannot be aligned.",
            "The study could distinguish patterns shared across units from those associated with a particular setting and identify candidate explanations for future testing."),
        AcademicMethod.SystematicReview => new(
            "A review protocol would define eligible populations, settings, study designs and outcomes before screening. Each inclusion decision would be assessed against those criteria.",
            "The researcher would record databases, complete queries and search dates, remove duplicate records, screen titles and abstracts, then record reasons for full-text exclusion.",
            "A structured form would capture study design, population, outcomes and limitations. Appraisal would guide the synthesis. Estimates would be combined only when their underlying measures, comparators and designs support pooling.",
            "Restricted access, language coverage and selective publication can constrain the review. A search log and study-level appraisal would make these limits visible.",
            "The proposed synthesis would show which conclusions recur across comparable studies, what weakens confidence and which questions lack eligible evidence."),
        AcademicMethod.ScopingReview => new(
            "A scoping review would define the population, concept and context to be mapped. The protocol would specify eligible source types and document any justified refinements as the field is charted.",
            "Searches would cover the relevant literature and any eligible grey sources. A piloted charting form would record source type, setting, concepts and reported methods.",
            "The researcher would map concepts against populations and settings, describe how terms are used, and distinguish underrepresented areas of the retrieved literature from demonstrated gaps in practice.",
            "The map would depend on search vocabulary and accessible collections. An empty category would describe the search yield and would not establish the absence of activity.",
            "The review could provide a map of evidence and terminology from which a focused follow-up review or primary study could be designed."),
        AcademicMethod.NarrativeReview => new(
            "A narrative review would define the conceptual scope and select works that represent influential, contrasting and more recent accounts. The rationale for each selection would be documented.",
            "A reading log would connect each source to its question, context, key argument and supporting material. Citation tracing could test whether important counterarguments are missing.",
            "The synthesis would compare concepts and assumptions across texts, trace changes in interpretation and examine cases where apparently similar terms carry different meanings.",
            "Interpretive selection can favour familiar positions. The review would document its selection decisions and actively seek sources that challenge the emerging interpretation.",
            "The review could clarify competing explanations and concepts and identify what evidence would discriminate between them."),
        AcademicMethod.DoctrinalLegal => new(
            "The proposal would define the legal question, jurisdiction, material period and types of authority to examine. Selection would distinguish binding texts from persuasive commentary.",
            "For each authority, the researcher would record the official source, version, dates of effect, relevant provision and subsequent amendment or treatment where available.",
            "Provisions would be read in context and compared by authority, scope and timing. Competing interpretations would be traced to their texts and reasons, with unresolved conflicts stated explicitly.",
            "A doctrinal reading can establish what an authority provides within its scope. Understanding enforcement or lived practice would require a different source of evidence.",
            "The analysis could produce a traceable account of the applicable provisions, interpretive disagreements and questions requiring further authority."),
        AcademicMethod.SecondaryDesktop => new(
            "The study would identify existing documents or datasets whose provenance, coverage and unit of analysis fit the research question. Eligibility would be decided before extracting claims or measures.",
            "An extraction log would record the producer, version, collection purpose, definitions and missing fields for each source. Records derived from the same underlying material would be linked to avoid double counting.",
            "Evidence would be organised by sub-question, compared using compatible definitions, and checked against the purpose for which each record was originally produced.",
            "Existing records can omit variables or groups that matter to the current question. The study would state which comparisons remain possible after these omissions are considered.",
            "The study could connect dispersed records into an auditable account and identify where a specific piece of primary evidence would resolve an uncertainty."),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    private static DesignText Arabic(AcademicMethod method) => method switch
    {
        AcademicMethod.Qualitative => new(
            "ستدرس المقاربة النوعية كيف يفهم أصحاب التجارب الأحداث في سياقها. وقد يتيح الاختيار القصدي مقارنة تجارب متباينة. وستدوَّن أسباب اختيار كل حالة وما إذا كانت الحالات الجديدة تضيف تفسيراً مختلفاً.",
            "إذا استُخدمت مقابلات شبه منظّمة فسيُطلب من المشارك وصف واقعة محددة، ثم شرح تسلسلها ودوره فيها وأي مثال يخالفها. ويمكن توجيه قراءة الوثائق أو الملاحظات بالأسئلة نفسها، مع توثيق مصدر الرواية وسياقها.",
            "ستُرمَّز الوقائع ثم تقارن التفسيرات داخل كل منظور وبين المنظورات. وستُراجع حدود كل موضوع عند ظهور حالة مخالفة، وتُربط الخلاصة بالمقاطع التي تسندها وبالقراءات البديلة لها.",
            "قد تغيب عن المواد المتاحة بعض التجارب. وسيبين التحليل المنظورات الممثلة ومواضع الخلاف حتى يستطيع القارئ تقدير قابلية النقل إلى سياقات أخرى.",
            "يمكن أن تبيّن الدراسة كيف تتغير التفسيرات باختلاف السياق، وبأي شواهد تدعم كل قراءة، وفي أي ظروف يستحق تفسير آخر أن يُختبر."),
        AcademicMethod.Quantitative => new(
            "سيُحدَّد مسبقاً مجتمع الدراسة ووحدة الملاحظة وإطار العينة والمتغيرات والنتائج. وسيُربط حجم العينة بالدقة المطلوبة وعدم الاستجابة، أو ستُقدَّر الدقة الممكنة إذا كانت السجلات محدودة.",
            "سيعرّف قاموس البيانات كل مقياس ووحدته وفترته المرجعية. وستُجرَّب أداة الجمع وتُسجَّل أسباب القيم المفقودة والاستبعاد.",
            "ستُوصف توزيعات المتغيرات والبيانات الناقصة أولاً، ثم تُقدَّر المقارنات المحددة مسبقاً مع فترات عدم اليقين. وستختبر تحليلات الحساسية أثر افتراضات بديلة.",
            "ستُفحص حدود تغطية العينة ودقة القياس. وتبقى السببية سؤالاً مستقلاً عن الارتباط في الدراسات الرصدية.",
            "يمكن تقديم تقديرات محددة المجتمع والمقياس، مع توضيح مدى تأثر كل مقارنة بعدم اليقين والافتراضات."),
        AcademicMethod.MixedMethods => new(
            "سيحدَّد ما يحتاج من السؤال إلى تقدير كمي وما يحتاج إلى وصف التجربة. وسيبيَّن مجتمع كل مسار وكيف تتصل حالاته بحالات المسار الآخر.",
            "سيستخدم المسار الكمي مقاييس موحّدة، ويجمع المسار النوعي روايات مفصلة من حالات تفسّر أوجه التباين. وإذا لزم ربط الملفات فسيُحدَّد الإذن اللازم وطريقة حماية مفتاح الربط.",
            "سيُحلَّل كل مسار أولاً بأدواته. ثم يجمع جدول مشترك التقديرات والروايات لكل سؤال فرعي ليظهر أوجه الالتقاء والتعارض وما يغطيه مسار واحد فقط.",
            "قد يعكس التباين اختلاف أطر المعاينة أو فترات الجمع. لذا ستُفحص هذه الفروق قبل اقتراح أي تفسير.",
            "يمكن ربط الأنماط الكمية بتفسيرات سياقية وتحديد المواضع التي تحتاج إلى بيانات إضافية لوصل المسارين."),
        AcademicMethod.CaseStudy => new(
            "سيحدَّد نطاق كل حالة من حيث المكان والفترة ووحدة التحليل. وسيبيَّن لماذا تخدم الحالة سؤال البحث وما الذي يقع خارج حدودها.",
            "سيضم ملف الحالة مصدر كل وثيقة أو ملاحظة أو إفادة وتاريخها. وستُربط الروايات المتصلة بالواقعة نفسها مع تسجيل الاختلاف في التوقيت أو التفسير.",
            "سيُبنى تسلسل زمني لكل حالة، وتُفحص تفسيرات منافسة وتُربط الاستنتاجات بمادتها الأصلية. وإذا تعددت الحالات ستستخدم أسئلة مشتركة مع صون خصوصية السياق.",
            "قد يترك تعذر الوصول إلى بعض المواد أحداثاً بلا توثيق. وسيُميَّز المجهول عما توجد شواهد على عدم وقوعه.",
            "يمكن بناء تفسير سياقي وتحديد الظروف التي يمكن في ظلها دراسته في حالة أخرى."),
        AcademicMethod.Comparative => new(
            "ستُختار وحدات المقارنة وفق أوجه شبه واختلاف تخدم السؤال. وستُحدَّد قواعد الإدراج وفترة الملاحظة المشتركة.",
            "سيطبّق دليل جمع واحد على الوحدات، وتُسجّل فروق التعاريف وإمكان الوصول إلى السجلات قبل توحيد البيانات.",
            "سيعرض جدول الفروق على أبعاد محددة سلفاً، ثم يُفحص استمرارها عند تغيير التعريف أو اختيار الحالات. وسيُحفظ التباين داخل كل وحدة.",
            "قد تُسجّل مؤسسات مختلفة أحداثاً متشابهة بطرق متباينة. وستُقيَّد المقارنة حيث يصعب توحيد القياس أو التغطية.",
            "يمكن تمييز الأنماط المشتركة من الأنماط المرتبطة بالسياق واقتراح تفسيرات قابلة للفحص لاحقاً."),
        AcademicMethod.SystematicReview => new(
            "سيحدّد بروتوكول المراجعة المجتمعات والسياقات والتصاميم والنتائج المؤهلة قبل الفرز، ويُقاس كل قرار إدراج بهذه المعايير.",
            "ستُوثَّق قواعد البيانات واستعلامات البحث وتواريخه، وتُزال التكرارات، وتُفحص العناوين والملخصات ثم تسجَّل أسباب استبعاد النصوص الكاملة.",
            "ستُستخرج خصائص التصميم والعينة والنتائج وحدود كل دراسة. وسيوجه تقويم الجودة عملية التركيب، ولن تدمج التقديرات إلا إذا أمكنت مقارنة المقاييس والمجموعات والتصاميم.",
            "قد تحد لغات البحث وإمكان الوصول والنشر الانتقائي من التغطية. وسيبيّن سجل البحث وتقويم الدراسات حدود الثقة.",
            "يمكن بيان ما يتكرر عبر الدراسات القابلة للمقارنة، وما يضعف الثقة بنتيجة معينة، وأي أسئلة ما زالت تفتقر إلى أدلة مؤهلة."),
        AcademicMethod.ScopingReview => new(
            "ستحدَّد الفئة والمفهوم والسياق المراد رسم خريطة لها وأنواع المصادر المؤهلة. وسيُوثَّق أي تعديل مبرر على النطاق أثناء العمل.",
            "سيشمل البحث الأدبيات والمصادر الرمادية المؤهلة، وستُجرَّب استمارة لتصنيف النوع والسياق والمفاهيم والأساليب.",
            "ستُرسم خريطة للمفاهيم عبر الفئات والسياقات، مع وصف اختلاف المصطلحات والتمييز بين ضعف تمثيل موضوع في المواد المسترجعة وغيابه في الواقع.",
            "ستتأثر الخريطة بمفردات البحث والمجموعات المتاحة. والفئة الخالية تصف حصيلة البحث في هذه المصادر وحدها.",
            "يمكن أن تساعد خريطة الأدلة والمصطلحات في تصميم مراجعة أضيق أو دراسة أولية محددة."),
        AcademicMethod.NarrativeReview => new(
            "سيُحدّد النطاق المفاهيمي وتُختار أعمال تمثل تفسيرات مؤثرة ومتعارضة وحديثة، مع تدوين سبب كل اختيار.",
            "سيربط سجل القراءة كل مصدر بسؤاله وسياقه وحجته وأدلته. ويمكن تتبع الاستشهادات للبحث عن حجج مضادة غائبة.",
            "ستقارن المراجعة المفاهيم والافتراضات عبر النصوص، وتتتبع تغير التفسير وتفحص اختلاف دلالة المصطلح نفسه بين المؤلفين.",
            "قد يفضّل الاختيار التفسيري آراء مألوفة. وستُوثّق قرارات الاختيار ويُبحث عمداً عن نصوص تتحدى القراءة الناشئة.",
            "يمكن توضيح التفسيرات المتنافسة وتحديد نوع الشاهد الذي يساعد على التمييز بينها."),
        AcademicMethod.DoctrinalLegal => new(
            "سيُحدَّد السؤال القانوني والاختصاص والفترة وأنواع الحجج القانونية ذات الصلة. وسيُبيَّن ما له صفة ملزمة وما يُستأنس به في التفسير.",
            "ستُسجّل لكل وثيقة مرجعيتها الرسمية ونسختها وتواريخ سريانها والأحكام المعنية والتعديلات أو المعالجة اللاحقة المتاحة.",
            "ستُفسر النصوص في سياقها وتقارن بحسب المرتبة والنطاق والزمن. وستُرد كل قراءة إلى نصوصها وأسانيدها وتُبيّن التعارضات التي لا يمكن حسمها.",
            "يمكن أن يوضح التحليل ما ينص عليه المرجع في حدوده، أما التطبيق الفعلي وآثاره فيلزم لدراستهما دليل من نوع آخر.",
            "يمكن تقديم بيان قابل للتتبع للأحكام المعنية ونقاط الخلاف والمسائل التي تحتاج إلى سند إضافي."),
        AcademicMethod.SecondaryDesktop => new(
            "ستُحصر الوثائق أو مجموعات البيانات التي يلائم مصدرها وتغطيتها ووحدة تحليلها سؤال البحث، وتُحدّد أهليتها قبل استخراج الادعاءات أو المقاييس.",
            "سيُسجّل المنتج والنسخة والغرض الأصلي والتعاريف والحقول الناقصة. وستُربط السجلات المشتقة من مادة واحدة تفادياً للازدواج.",
            "ستُنظّم المواد بحسب السؤال الفرعي وتُقارن بتعاريف متوافقة، مع فحص أثر الغرض الذي أُنتج من أجله كل سجل.",
            "قد تُغفل السجلات متغيرات أو مجموعات مؤثرة. وسيبيّن التحليل أي المقارنات تظل ممكنة في ظل هذه النواقص.",
            "يمكن جمع السجلات المتفرقة في عرض قابل للمراجعة وتحديد أي بيانات أولية قد تحسم نقطة غامضة."),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    private static DesignText Chinese(AcademicMethod method) => method switch
    {
        AcademicMethod.Qualitative => new(
            "质性设计拟考察当事人如何在具体情境中理解事件。可通过目的抽样选取相关且经历不同的个案，记录每次纳入的理由，以及新增个案是否改变已有解释。",
            "如采用半结构式访谈，可请参与者回顾一件具体事件，追问经过、本人在场时的观察，以及与此不同的例子。对于文献或观察材料，也可围绕同一问题做现场记录，分别注明资料来源和情境。",
            "将先对具体事件编码，再比较同一视角内部和不同视角之间的解释。遇到反例时将修订主题的适用边界，分析备忘录将保留原文、竞争性解释及取舍的理由。",
            "可获得的材料可能遗漏部分经验。分析将交代材料反映了谁的视角及哪些叙述存在分歧，以便判断结论可迁移到何种情境。",
            "研究有望说明不同情境中的解释如何形成，并通过可追溯的案例界定一种解释适用的条件及值得另行验证的解释。"),
        AcademicMethod.Quantitative => new(
            "拟在分析前界定观察单位、目标人群、抽样框、自变量与结局。样本量将结合精度要求和预计无应答情况确定；若使用既有记录，则评估现有样本所能支持的精度。",
            "数据字典将注明指标定义、单位、参照期与允许值。将试用调查或提取工具，并记录缺失及排除的原因。",
            "将先描述分布和缺失情况，再估计预设比较及其不确定性区间。敏感性分析将检验对缺失数据或混杂因素采取其他合理假设时的结果。",
            "抽样覆盖和测量误差会影响解释。观察性资料中的关联若要支持因果推断，还需独立依据。",
            "可提供针对明确人群和指标的估计，并逐项说明比较的不确定性及其对分析假设的依赖。"),
        AcademicMethod.MixedMethods => new(
            "拟区分哪些问题需要数值估计、哪些需要经验叙述，并说明两个部分的取样范围及个案如何对应。",
            "定量部分将使用统一指标，定性部分将选择能阐释差异的个案收集详细叙述。若须关联记录，将事先明确授权并单独保护关联键。",
            "两部分将先分别分析，再以联合展示表按子问题并列估计和叙述，说明一致、分歧以及仅由一类材料回答的内容。",
            "取样范围和资料收集时间不同，可能造成表面分歧。整合时将先核对这些差异再提出解释。",
            "可说明哪些观察到的模式获得了情境性解释，以及哪些联系仍需补充资料。"),
        AcademicMethod.CaseStudy => new(
            "将按地点、时段与分析单位界定每个案例，说明选择该案例的理由和研究边界之外的事项。",
            "案例档案将记录每份文件、观察或叙述的来源和日期。同一事件的材料将关联保存，保留时间和解释上的差异。",
            "将先重建各案例的事件顺序，检验竞争性解释，并将推断追溯到材料。跨案例比较将使用共同问题，同时保留情境差异。",
            "接触材料的限制可能留下记录空白。报告将区分情况未知与有证据表明事件未发生。",
            "可形成情境化解释，并明确在其他案例中检验该解释所需的条件。"),
        AcademicMethod.Comparative => new(
            "将选定比较单位，解释其相似和差异为何有助于回答问题，并界定共同观察时段与纳入规则。",
            "各单位将使用同一收集指南，在合并资料前记录定义、获取途径和记录覆盖的差异。",
            "将按预设维度列表比较，检查更换定义或案例后差异是否持续，同时保留单位内部的变化。",
            "不同机构或记录系统对类似事件的描述可能不同。指标或覆盖范围无法对齐时将限制比较范围。",
            "可区分跨单位共有的模式和特定情境中的模式，并形成有待后续检验的解释。"),
        AcademicMethod.SystematicReview => new(
            "拟在筛选前通过方案明确合格人群、情境、研究设计与结局，逐项记录纳入决定及依据。",
            "将保存数据库、完整检索式与检索日期，去重后筛选题名和摘要，并记录全文排除理由。",
            "将提取设计、人群、结局和局限，以质量评价指导综合。只有测量、对照条件和研究设计可比时才考虑合并估计。",
            "语种、获取条件和选择性发表可能限制覆盖。检索日志与逐项评价将说明这些边界。",
            "可识别可比研究中反复出现的结论，说明影响可信度的因素及缺少合格证据的问题。"),
        AcademicMethod.ScopingReview => new(
            "拟界定待绘制证据图谱的人群、概念、情境和来源类型。制图过程中如需调整范围，将说明理由。",
            "将检索相关文献及合格的灰色资料，试用资料制图表以记录来源类型、场景、概念和方法。",
            "将按人群和情境绘制概念分布并说明术语用法，区分检得文献中鲜有涉及的主题与实践中确已证实的缺口。",
            "词汇和可访问的资料库会限定图谱。空白类别只反映本次检索的结果。",
            "形成的证据与术语图谱可为范围更窄的综述或一项原始研究提供设计依据。"),
        AcademicMethod.NarrativeReview => new(
            "将界定概念范围，选择有影响、互有分歧及较近期的论述，并记录选择理由。",
            "阅读记录将把每篇文献的问题、背景、核心论点与材料联系起来，并可追踪引文以补充相反观点。",
            "将比较文本中的概念和假设，追溯解释变化，并辨别同一术语在不同材料中的含义。",
            "解释性选材可能偏重熟悉的立场。将记录取舍，并主动寻找对初步解释构成挑战的文本。",
            "可澄清彼此竞争的概念和解释，并说明什么证据有助于区分这些解释。"),
        AcademicMethod.DoctrinalLegal => new(
            "将界定法律问题、法域、适用时段与法源类型，并区分有约束力的依据和具说服力的评论。",
            "将记录各项依据的官方来源、版本、生效时间、相关条款，以及可查的修订和后续适用情况。",
            "将结合上下文阅读条款，按效力层级、范围和时间比较，并追溯不同解释的文本依据与理由，明确悬而未决的冲突。",
            "规范分析可以说明某项依据在其适用范围内如何规定。实际执行和当事人经验需要其他类型的证据。",
            "可形成可追溯的条款分析，标明解释分歧以及有待进一步寻找依据的问题。"),
        AcademicMethod.SecondaryDesktop => new(
            "将选择出处、覆盖范围和分析单位符合问题的既有文件或数据集，在提取观点或指标前确定资格。",
            "提取日志将记录制作者、版本、原始用途、定义与缺失字段；源于同一底本的记录将建立关联以免重复计数。",
            "将按子问题组织资料，在定义相容的范围内比较，并核查每份记录原有用途对解释的影响。",
            "既有记录可能遗漏重要变量或群体。分析将说明在这些缺失条件下仍可进行哪些比较。",
            "可将分散记录整理为可复核的论证，并指出哪类原始资料最有助于消除特定疑问。"),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    private static DesignText Kurdish(AcademicMethod method) => method switch
    {
        AcademicMethod.Qualitative => new(
            "دیزاینی چۆنایەتی لەوە دەکۆڵێتەوە کە خەڵک چۆن لە چوارچێوەی خۆیاندا لە ڕووداوەکان تێدەگەن. هەڵبژاردنی مەبەستدار دەتوانێت ئەزموونی جیاواز بگرێتەوە. هۆکاری هەڵبژاردنی هەر کەیس و ئەوەی کە کەیسی نوێ لێکدانەوەکە دەگۆڕێت یان نا تۆمار دەکرێت.",
            "ئەگەر چاوپێکەوتنی نیمچەڕێکخراو بەکاربهێنرێت، داوا لە بەشداربوو دەکرێت نموونەیەکی دیاریکراو بگێڕێتەوە و ڕیزبەندیی ڕووداو، ڕۆڵی خۆی و نموونەیەکی پێچەوانە ڕوون بکاتەوە. بۆ بەڵگەنامە و تێبینیی مەیدانیش دەکرێت هەمان پرسیارانە بەکاربهێنرێن و سەرچاوە و بارودۆخی هەر گێڕانەوەیەک تۆمار بکرێت.",
            "نموونە ڕوونەکان کۆد دەکرێن و لێکدانەوەکان لە ناو هەر دیدگایەک و لە نێوان دیدگاکاندا بەراورد دەکرێن. کەیسێکی پێچەوانە بۆ پێداچوونەوە بە سنووری بابەتێک بەکاردێت. لە تێبینیی شیکاریدا پەیوەندیی هەر بابەت بە پارچە دەق و لێکدانەوەی جێگرەوە نیشان دەدرێت.",
            "لەوانەیە هەموو ئەزموونەکان لە ماددە بەردەستەکاندا نوێنەرایەتی نەکرێن. توێژینەوەکە دیاری دەکات چ دیدگایەک ونە و گێڕانەوەکان لە کوێ جیا دەبنەوە، تا خوێنەر بتوانێت گواستنەوە بۆ چوارچێوەیەکی تر هەڵبسەنگێنێت.",
            "توێژینەوەکە دەتوانێت نیشان بدات لێکدانەوەکان بە پێی چوارچێوە چۆن دەگۆڕێن، چ کەیسێک پشتیوانییان دەکات و لە چ بارێکدا لێکدانەوەیەکی تر شایەنی تاقیکردنەوەیە."),
        AcademicMethod.Quantitative => new(
            "پێش شیکاری، یەکەی تێبینی، کۆمەڵگەی ئامانج، چوارچێوەی نموونە، گۆڕاوەکان و ئەنجامی پێوانەکراو دیاری دەکرێن. وردیی پێویست و وەڵامنەدانەوە لە دیاریکردنی قەبارەی نموونەدا لەبەرچاو دەگیرێن. بۆ تۆماری هەبوو وردیی بەردەست هەڵدەسەنگێنرێت.",
            "لە فەرهەنگی داتادا پێناسە، یەکە، ماوە و بەهای ڕێپێدراوی هەر پێوانەیەک دەنووسرێت. ئامرازی کۆکردنەوە تاقی دەکرێتەوە و هۆکاری بەها ونەکان و لابردنی تۆمار دەنووسرێت.",
            "سەرەتا دابەشبوونی گۆڕاوەکان و داتای ون وەسف دەکرێن. پاشان بەراوردە پێشوەخت دیاریکراوەکان لەگەڵ مەودای نادڵنیایی هەڵدەسەنگێنرێن. شیکاریی هەستیاری کاریگەریی گریمانەی جێگرەوە دەپشکنێت.",
            "ڕووبەری نموونە و هەڵەی پێوانە سنوور بۆ لێکدانەوە دادەنێن. بۆ دەرئەنجامی هۆکارانە پشتبەستن بە پەیوەندیی تێبینیکراو بە تەنها بەس نییە.",
            "دەکرێت بۆ کۆمەڵگە و پێوانە دیاریکراوەکان هەڵسەنگاندن پێشکەش بکرێت و نادڵنیایی و کاریگەریی گریمانەکان لەگەڵ هەر بەراوردێک نیشان بدرێت."),
        AcademicMethod.MixedMethods => new(
            "دیاری دەکرێت کام بەشی پرسیارەکە پێویستی بە هەڵسەنگاندنی ژمارەیی و کام بەشی پێویستی بە گێڕانەوەی ئەزموون هەیە. کۆمەڵگەی هەر بەش و پەیوەندیی نێوان کەیسەکانیان ڕوون دەکرێتەوە.",
            "لە بەشی چەندایەتیدا پێوانەی هاوبەش بەکاردێت. لە بەشی چۆنایەتیدا کەیسێک هەڵدەبژێردرێت کە بتوانێت جیاوازی ڕوون بکاتەوە. ئەگەر گرێدانی تۆمار پێویست بێت، مۆڵەت و پاراستنی کلیلی پەیوەندی دیاری دەکرێن.",
            "هەر بەشێک سەرەتا بە ڕێبازی خۆی شیدەکرێتەوە. پاشان خشتەیەکی هاوبەش هەڵسەنگاندن و گێڕانەوە بۆ هەر پرسیارێک بەرامبەر یەک دادەنێت و هاوڕایی، ناکۆکی و ماددەی تایبەت بە یەک بەش نیشان دەدات.",
            "جیاوازیی چوارچێوەی نموونە یان ماوەی کۆکردنەوە لەوانەیە ناکۆکییەکی ڕووکەش دروست بکات. پێش پێشنیارکردنی هۆکار ئەو جیاوازییانە دەپشکنرێن.",
            "دەکرێت دیاری بکرێت کام نەخشی ژمارەیی لێکدانەوەیەکی گونجاوی لە چوارچێوەکەدا هەیە و لە کوێ بۆ گرێدانی هەردوو بەشەکە داتای زیاتر پێویستە."),
        AcademicMethod.CaseStudy => new(
            "سنووری هەر کەیس بە شوێن، ماوە و یەکەی شیکاری دیاری دەکرێت. هۆکاری هەڵبژاردنی کەیس و ئەوەی لە دەرەوەی سنوورەکەیە ڕوون دەکرێتەوە.",
            "لە دۆسیەی کەیسدا سەرچاوە و بەرواری هەر بەڵگەنامە، تێبینی یان گێڕانەوەیەک تۆمار دەکرێت. ماددەی پەیوەندیدار بە هەمان ڕووداو پێکەوە دەبەسترێتەوە و جیاوازییەکان دەپارێزرێن.",
            "بۆ هەر کەیس ڕووداوەکان بە ڕیزبەندیی کات دادەڕێژرێنەوە و لێکدانەوەی جێگرەوە لەبەر ڕۆشنایی ماددەکە دەپشکنرێت. بۆ بەراوردی چەند کەیسێک پرسیاری هاوبەش بەکاردێت.",
            "سنوورداریی دەستگەیشتن لەوانەیە هەندێک ڕووداو بێ بەڵگە بهێڵێتەوە. جیاوازیی نێوان زانیاریی نەزانراو و بەڵگەی ڕوونەدانی ڕووداوێک دیاری دەکرێت.",
            "دەکرێت لێکدانەوەیەکی بەستراو بە چوارچێوە پێشکەش بکرێت و مەرجەکانی پشکنینی لە کەیسێکی تردا دیاری بکرێن."),
        AcademicMethod.Comparative => new(
            "یەکەکانی بەراورد هەڵدەبژێردرێن و ڕوون دەکرێتەوە بۆچی لێکچوون و جیاوازییەکانیان بۆ پرسیارەکە گرنگن. ماوەی هاوبەش و مەرجی هەڵبژاردن دیاری دەکرێن.",
            "بۆ هەموو یەکەکان ڕێنماییەکی هاوبەش بۆ کۆکردنەوە بەکاردێت. جیاوازیی پێناسە و دەستگەیشتن بە تۆمار پێش یەکخستنی داتاکان دەنووسرێت.",
            "خشتەیەک یەکەکان بە ڕەهەندی پێشوەخت دیاریکراو بەراورد دەکات. پاشان دەپشکنرێت ئایا بە گۆڕینی پێناسە یان کەیس جیاوازییەکە بەردەوامە، لەگەڵ پاراستنی جیاوازیی ناو یەکەکان.",
            "لەوانەیە دامەزراوە جیاوازەکان هەمان ڕووداو بە شێوەی جیاواز تۆمار بکەن. لەو شوێنەی پێوانە یان ڕووبەر یەک ناگرێتەوە، سنووری بەراورد ڕوون دەکرێتەوە.",
            "توێژینەوەکە دەتوانێت نەخشە هاوبەشەکان لە تایبەتمەندیی چوارچێوەیەکی دیاریکراو جیا بکاتەوە و لێکدانەوە بۆ تاقیکردنەوەی دواتر پێشنیار بکات."),
        AcademicMethod.SystematicReview => new(
            "پێش پاڵاوتن پڕۆتۆکۆلێک کۆمەڵگە، چوارچێوە، دیزاین و ئەنجامی گونجاو دیاری دەکات. بڕیاری هەڵبژاردنی هەر کارێک بەو مەرجانە دەپێورێت.",
            "بنکەدراوە، دەقی گەڕان و بەروار تۆمار دەکرێن. دووبارەکان لادەبرێن، ناونیشان و پوختەکان دەپشکنرێن و هۆکاری دەرکردنی دەقی تەواو دەنووسرێت.",
            "دیزاین، کۆمەڵگە، ئەنجام و سنووری هەر توێژینەوەیەک دەردەهێنرێن. هەڵسەنگاندنی کوالێتی ڕێنمایی یەکخستن دەکات. تەنها ئەگەر پێوانە و دیزاین بگونجێن هەڵسەنگاندنە ژمارەییەکان پێکەوە دەخرێن.",
            "زمانی گەڕان، دەستگەیشتن و هەڵبژاردەی بڵاوکردنەوە لەوانەیە ڕووبەرەکە سنووردار بکەن. تۆماری گەڕان و هەڵسەنگاندنی هەر کارێک ئەو سنوورانە ڕوون دەکاتەوە.",
            "دەکرێت دیاری بکرێت کام دەرئەنجام لە توێژینەوەی بەراوردپێکراودا دووبارە دەبێتەوە، چی متمانە کەم دەکاتەوە و کام پرسیار هێشتا بەڵگەی گونجاوی نییە."),
        AcademicMethod.ScopingReview => new(
            "کۆمەڵگە، چەمک و چوارچێوەی نەخشەکێشان و جۆری سەرچاوەی گونجاو دیاری دەکرێن. هەر گۆڕانکارییەک لە سنووردا بە هۆکارەکەیەوە تۆمار دەکرێت.",
            "گەڕان ئەدەبیات و ماددەی خۆڵەمێشی گونجاو دەگرێتەوە. فۆڕمێک بۆ تۆمارکردنی جۆری سەرچاوە، شوێن، چەمک و ڕێباز تاقی دەکرێتەوە.",
            "چەمکەکان بە پێی کۆمەڵگە و شوێن لە نەخشە دادەنرێن و بەکارهێنانی زاراوەکان بەراورد دەکرێت. کەمبوونی نوێنەرایەتی لە ئەدەبیاتی دۆزراوە جیا دەکرێتەوە لە کەلێنی سەلمێنراو لە کرداردا.",
            "نەخشەکە بە وشەکانی گەڕان و کۆمەڵە سەرچاوەی بەردەست بەستراوە. خانەیەکی بەتاڵ تەنها بەرهەمی ئەم گەڕانە پیشان دەدات.",
            "نەخشەی بەڵگە و زاراوەکان دەتوانێت بنەمای دیزاینی پێداچوونەوەیەکی دیاریکراوتر یان توێژینەوەیەکی سەرەتایی بێت."),
        AcademicMethod.NarrativeReview => new(
            "سنووری چەمکی دیاری دەکرێت و کارە کاریگەر، نوێ و ناکۆکەکان هەڵدەبژێردرێن. هۆکاری هەر هەڵبژاردنێک تۆمار دەکرێت.",
            "تۆماری خوێندنەوە هەر سەرچاوەیەک بە پرسیار، چوارچێوە، بەڵگەهێنانەوە و ماددەکەی دەبەستێتەوە. بەدواداچوونی ئاماژەکان دەتوانێت بۆ دۆزینەوەی بۆچوونی پێچەوانە بەکاربێت.",
            "چەمک و گریمانەکانی دەقەکان بەراورد دەکرێن و گۆڕانی لێکدانەوە بەدوادا دەچێت، بە تایبەتی کاتێک هەمان زاراوە مانای جیاواز دەگەیەنێت.",
            "هەڵبژاردنی لێکدانەوەیی لەوانەیە بۆچوونە ناسراوەکان بخاتە پێشەوە. بڕیارەکان تۆمار دەکرێن و بە ئەنقەست بۆ دەقی دژ بە لێکدانەوەی سەرەتایی دەگەڕێت.",
            "دەکرێت چەمک و لێکدانەوە ڕکابەرەکان ڕوون بکرێنەوە و دیاری بکرێت چ بەڵگەیەک بۆ جیاکردنەوەیان پێویستە."),
        AcademicMethod.DoctrinalLegal => new(
            "پرسیاری یاسایی، بازنەی دەسەڵات، ماوە و جۆری سەرچاوەی یاسایی دیاری دەکرێن. دەقی پابەندکەر لە بۆچوونی ڕاڤەکار جیا دەکرێتەوە.",
            "بۆ هەر سەرچاوەیەک، شوێنی فەرمی، وەشان، بەرواری چوونە بواری جێبەجێکردن، ماددەی پەیوەندیدار و هەر هەموارکردنەوەیەکی بەردەست تۆمار دەکرێت.",
            "ماددەکان لە چوارچێوەی خۆیاندا دەخوێندرێنەوە و بە پێی پلەی دەسەڵات، سنوور و کات بەراورد دەکرێن. هەر ڕاڤەیەک بە دەق و هۆکارەکەی دەبەسترێتەوە و ناکۆکیی چارەسەرنەکراو دیاری دەکرێت.",
            "شیکاریی دەقی یاسایی دەتوانێت مەودای حوکمێک نیشان بدات. بۆ پشکنینی جێبەجێکردن و ئەزموونی ڕاستەقینە پێویست بە جۆرێکی تری بەڵگە هەیە.",
            "دەکرێت ڕوونکردنەوەیەکی بەدواداچوونپذیر لە حوکمەکان و ناکۆکیی ڕاڤەکان پێشکەش بکرێت و پرسیاری پێویست بە سەرچاوەی زیاتر دیاری بکرێت."),
        AcademicMethod.SecondaryDesktop => new(
            "بەڵگەنامە یان کۆمەڵەداتای هەبوو هەڵدەبژێردرێن کە سەرچاوە، ڕووبەر و یەکەی شیکارییان لەگەڵ پرسیارەکە دەگونجێت. پێش دەرهێنانی زانیاری مەرجی هەڵبژاردن دیاری دەکرێت.",
            "بەرهەمهێنەر، وەشان، ئامانجی سەرەتایی، پێناسە و خانە ونەکان تۆمار دەکرێن. تۆماری وەرگیراو لە هەمان بنەما پێکەوە دەبەسترێتەوە بۆ ئەوەی دووجار نەژمێردرێت.",
            "ماددەکان بە پێی پرسیاری لاوەکی ڕێک دەخرێن و بە پێناسەی گونجاو بەراورد دەکرێن. ئامانجی سەرەتایی دروستکردنی هەر تۆمارێک لە لێکدانەوەدا لەبەرچاو دەگیرێت.",
            "لەوانەیە هەندێک گۆڕاو یان گرووپی گرنگ لە تۆمارە هەبووەکاندا نەبن. دیاری دەکرێت لەگەڵ ئەم کەموکوڕییانە کام بەراورد هەر دەکرێت ئەنجام بدرێت.",
            "دەکرێت تۆمارە پەرتەکان لە ڕوونکردنەوەیەکی پشکنینپەذیردا پێکەوە بخرێن و دیاری بکرێت چ داتایەکی سەرەتایی دەتوانێت نادڵنیاییەکی دیاریکراو کەم بکاتەوە."),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };
}
