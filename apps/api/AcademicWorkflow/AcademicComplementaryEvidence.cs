using System.Text.RegularExpressions;

namespace Taslim.Api.AcademicWorkflow;

/// <summary>Identify what two independently attributable passages can contribute to a review when
/// they address a topic through different kinds of evidence. This cannot establish a shared finding.</summary>
internal static partial class AcademicComplementaryEvidence
{
    private enum Approach { Theory, Interviews, Survey, Documents, CaseAccount, Practitioner, Participants, Stakeholders, WorkingPractice, Interpretation }
    private sealed record Contribution(AcademicSourceRecord Source, Approach Approach, string? Setting, string Passage);

    internal static (string Paragraph, IReadOnlyList<string> SourceIds)? Discussion(AcademicWorkflowSnapshot snapshot)
    {
        if (snapshot.Plan is not { } plan) return null;
        var terms = plan.Keywords.Count > 0 ? plan.Keywords : new[] { plan.ResearchQuestion };
        var topics = new AcademicSearchTopics(terms, plan.GeographicScope);
        var included = snapshot.IncludedSourceIds;
        var candidates = new List<Contribution>();
        foreach (var item in snapshot.Evidence)
        {
            var source = snapshot.FindSource(item.SourceId);
            if (source is null || !included.Contains(source.SourceId) || source.IsRetracted || source.NeedsEditorialReview ||
                !item.Verbatim || item.AbstractSection == "Partial excerpt" || !AcademicAccessRules.MayCarryContent(source.AccessLevel) ||
                !AcademicPdfEvidence.Supports(source, item.Content, item.Locator) ||
                topics.Relevance("", source.Title + " " + item.Content) <= 0) continue;
            var role = Identify(item.Content);
            if (role is null) continue;
            var setting = StudyLocation().Match(item.Content);
            candidates.Add(new(source, role.Value, setting.Success ? setting.Groups["place"].Value.Trim() : null, item.Content));
        }

        var locale = snapshot.Request.Language.Split('-', '_')[0].ToLowerInvariant();
        foreach (var first in candidates)
        foreach (var second in candidates)
        {
            if (first.Source.SourceId == second.Source.SourceId ||
                AcademicReportQuality.WorkIdentity(first.Source) == AcademicReportQuality.WorkIdentity(second.Source)) continue;
            if (first.Approach == second.Approach && (first.Setting is null || second.Setting is null ||
                string.Equals(first.Setting, second.Setting, StringComparison.OrdinalIgnoreCase))) continue;
            var boundary = locale switch
            {
                "ar" => "توضح هذه المساهمات جوانب مختلفة من السؤال. ولا يثبت الجمع بينها أن المشاركين أو السياق متماثلان أو أن الأعمال توصلت إلى النتيجة نفسها.",
                "ckb" or "ku" => "ئەم بەشدارانە ڕووی جیاوازی پرسیارەکە ڕوون دەکەنەوە. لە تەنیشت یەک دانانیان بەڵگە نییە بۆ یەکسانیی دانیشتووان و بارودۆخ یان بۆ دووبارەبوونەوەی هەمان ئەنجام.",
                "zh" => "这些材料从不同角度回应研究问题。将其并列，仍不足以断定研究对象或情境相同，也无法据此判定结果得到重复验证。",
                _ => "Read together, these contributions illuminate different aspects of the question. Their juxtaposition cannot establish that the works address the same population or setting, or that either replicates the other’s findings.",
            };
            if ((first.Approach == Approach.WorkingPractice && IsPerspective(second.Approach)) ||
                (second.Approach == Approach.WorkingPractice && IsPerspective(first.Approach)))
            {
                var setting = plan.GeographicScope;
                var location = string.IsNullOrWhiteSpace(setting) ? "" : locale switch
                {
                    "ar" => $" في {setting}", "ckb" or "ku" => $" لە {setting}", "zh" => $"在{setting}", _ => $" in {setting}",
                };
                boundary = locale switch
                {
                    "ar" => $"لفحص الصلة بين هذا المنظور والممارسة المذكورة{location}، ينبغي تتبع الواقعة نفسها والسؤال عما إذا كان ذلك المنظور قد أثّر في الإجراء وكيف.",
                    "ckb" or "ku" => $"بۆ پشکنینی پەیوەندیی ئەو دیدگایە بە کرداری باسکراو{location}، پێویستە هەمان ڕووداو بەدوادا بچرێت و بپرسین ئایا و چۆن دیدگاکە کاریگەری لە کردارەکە کردووە.",
                    "zh" => $"若要{location}探讨上述看法与做法的关系，需要跟踪同一事件，查明该看法是否以及如何影响了行动。",
                    _ => $"To examine the link between that perspective and the reported practice{location}, the study would need to trace the same episode and establish whether and how the perspective informed the action.",
                };
            }
            return ($"{Describe(first, locale)} {Describe(second, locale)} {boundary}", [first.Source.SourceId, second.Source.SourceId]);
        }
        return null;
    }

    private static bool IsPerspective(Approach approach) =>
        approach is Approach.Practitioner or Approach.Participants or Approach.Stakeholders;

    private static Approach? Identify(string passage)
    {
        if (AcademicQualitativeComparison.ExplicitlyUntestedModel(passage)) return Approach.Theory;
        if (UncertainOrOtherStudy().IsMatch(passage)) return null;
        if (Interview().IsMatch(passage)) return Approach.Interviews;
        if (Survey().IsMatch(passage)) return Approach.Survey;
        if (Documents().IsMatch(passage)) return Approach.Documents;
        if (CaseAccount().IsMatch(passage)) return Approach.CaseAccount;
        if (Practitioner().IsMatch(passage)) return Approach.Practitioner;
        if (Participants().IsMatch(passage)) return Approach.Participants;
        if (StakeholderAttribution().IsMatch(passage)) return Approach.Stakeholders;
        if (OrganizationalPractice().IsMatch(passage)) return Approach.WorkingPractice;
        if (AuthorsInterpretation().IsMatch(passage)) return Approach.Interpretation;
        return null;
    }

    private static string Describe(Contribution work, string locale)
    {
        var names = work.Source.Authors.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        var author = names is { Length: <= 90 } ? names : work.Source.Title;
        if (author.Length > 110) author = author[..107] + "…";
        var text = work.Approach switch
        {
            Approach.Theory => ("{0} presents an untested model that supplies a relationship to investigate.", "يطرح عمل {0} نموذجاً لم يختبر بعد ويحدد علاقة قابلة للبحث.", "لە کاری {0} مۆدێلێکی تاقینەکراوە پەیوەندییەک پێشنیار دەکات بۆ پشکنین.", "{0} 提出尚未检验的模型，可据此确定待研究的关系。"),
            Approach.Interviews => ("{0} reports interviews, which can show how the people asked make sense of their experiences.", "يذكر عمل {0} إجراء مقابلات يمكن أن تبيّن كيف يفسر المشاركون تجاربهم.", "کاری {0} باس لە چاوپێکەوتن دەکات کە دەکرێت تێگەیشتنی بەشداربووان لە ئەزموونیان ڕوون بکاتەوە.", "{0} 报告了访谈，可用于了解受访者如何解释自身经历。"),
            Approach.Survey => ("{0} uses a survey, which can compare responses to the questions included in the instrument.", "يورد عمل {0} استخدام استبيان يتيح مقارنة الإجابات عن الأسئلة الواردة فيه.", "کاری {0} ڕاپرسی بەکاردێنێت کە دەکرێت وەڵامی پرسیارەکانی بەراورد بکرێت.", "{0} 使用调查问卷，可比较受访者对所设问题的回答。"),
            Approach.Documents => ("{0} analyses documents, allowing the review to examine what was recorded in those materials.", "يحلل عمل {0} وثائق تتيح للمراجعة فحص ما دوّن رسمياً.", "کاری {0} بەڵگەنامە شیدەکاتەوە و دەرفەتی پشکنینی تۆمارکراوەکان دەدات.", "{0} 分析了文件，可据此考察留存的记录。"),
            Approach.CaseAccount => ("{0} describes a particular case, offering a sequence or practice to examine in context.", "يصف عمل {0} حالة بعينها ويتيح دراسة ممارساتها في سياقها.", "کاری {0} کەیسێکی دیاریکراو باس دەکات کە دەکرێت کردارەکانی لە چوارچێوەکەیدا بپشکنرێن.", "{0} 描述了具体个案，可用于考察情境中的做法。"),
            Approach.Practitioner => ("{0} attributes an account to practitioners, providing a professional perspective on the question.", "ينسب عمل {0} وصفاً إلى الممارسين فيقدّم منظوراً مهنياً للسؤال.", "کاری {0} باسەکە دەگەڕێنێتەوە بۆ پسپۆڕان و دیدگایەکی پیشەیی خستووەتە ڕوو.", "{0} 将相关陈述归于从业者，为研究问题提供了专业人员的视角。"),
            Approach.Participants => ("{0} attributes an account to study participants, giving access to what they reported.", "ينسب عمل {0} وصفاً إلى المشاركين ممّا يتيح دراسة ما أفادوا به.", "کاری {0} باسەکە دەگەڕێنێتەوە بۆ بەشداربووان و ئەوەی گێڕاویانەتەوە دەخاتە ڕوو.", "{0} 明确引述研究参与者的陈述，可用于考察他们报告的经历。"),
            Approach.Stakeholders => ("{0} explicitly attributes a perspective to the group named in the passage, identifying whose view the review can discuss.", "ينسب عمل {0} وجهة النظر صراحة إلى أصحاب الشأن الذين يذكرهم، موضحاً من ينقل عنهم.", "کاری {0} بۆچوونەکە بە ڕوونی دەگەڕێنێتەوە بۆ لایەنە باسکراوەکان و دیاری دەکات دیدگاکە هی کێیە.", "{0} 明确指出相关看法来自哪些利益相关者，可据此讨论其视角。"),
            Approach.WorkingPractice => ("{0} describes a working practice performed by an organizational unit, identifying an activity that could be traced in a case study.", "يصف عمل {0} ممارسة تقوم بها وحدة تنظيمية ويحدّد نشاطاً يمكن تتبّعه في دراسة الحالة.", "کاری {0} کردارێکی یەکەیەکی ڕێکخراوەیی باس دەکات و چالاکییەک دیاری دەکات بۆ بەدواداچوون لە توێژینەوەی کەیسدا.", "{0} 描述了某个组织单元开展的具体活动，可在个案研究中追踪该做法。"),
            _ => ("{0} offers an author interpretation that can guide questions about how the reported evidence was explained.", "يعرض عمل {0} تفسيراً يتيح مساءلة طريقة شرح الأدلة الواردة.", "کاری {0} لێکدانەوەی نووسەران دەخاتە ڕوو کە دەکرێت شێوازی ڕوونکردنەوەی بەڵگەکان بپشکنرێت.", "{0} 提出了作者本人的解释，可据此追问证据是如何得到解释的。"),
        };
        string Local((string, string, string, string) value) => locale switch
        {
            "ar" => value.Item2, "ku" or "ckb" => value.Item3, "zh" => value.Item4, _ => value.Item1,
        };
        var body = string.Format(Local(text), author);
        // Carry short, complete source phrases forward only when the grammatical attribution is explicit.
        // Other constructions retain the verified extracts immediately above the interpretation.
        if (work.Approach == Approach.Stakeholders && PerspectiveDetail().Match(work.Passage) is { Success: true } attitude)
        {
            var sourceText = Local(("{0} reports the perspective of {1} on {2}.",
                "ينقل عمل {0} منظور {1} بشأن {2}.", "کاری {0} بۆچوونی {1} لەبارەی {2} دەگوازێتەوە.", "{0} 报告了 {1} 对 {2} 的看法。"));
            body = string.Format(sourceText, author, attitude.Groups["actor"].Value, attitude.Groups["focus"].Value);
        }
        if (work.Approach == Approach.WorkingPractice && PracticeDetail().Match(work.Passage) is { Success: true } practice)
        {
            var sourceText = Local(("{0} describes {2} as a working practice of {1}.",
                "يحدّد عمل {0} إجراءً تمارسه {1} وهو {2}.", "کاری {0} کردارێکی {1} دیاری دەکات کە بریتییە لە {2}.", "{0} 描述了 {1} 的一项工作实践，即 {2}。"));
            body = string.Format(sourceText, author, practice.Groups["actor"].Value, practice.Groups["activity"].Value);
        }
        if (work.Setting is null) return body;
        var place = locale switch { "ar" => "السياق المذكور هو {0}.", "ku" or "ckb" => "شوێنی باسکراو {0}ە.", "zh" => "所述地点为{0}。", _ => "The reported setting is {0}." };
        return body + " " + string.Format(place, work.Setting);
    }

    // Exclude third-party references, recommendations and negation; method words in isolation
    // cannot establish that the authors actually collected those data.
    [GeneratedRegex(@"\b(?:not|no|without|never|if|whether|can|may|might|could|should|would|will|planned|intend|recommend\w*|propos\w*|prior|previous|future|other studies|another study|earlier research)\b|لم\s|يمكن|پێشنیار|未采用|拟开展", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UncertainOrOtherStudy();

    [GeneratedRegex(@"\b(?:(?:we|the authors|the researchers|this study|the study)\s+(?:interviewed|(?:used|conducted|undertook)\s+(?:(?:individual|qualitative|semi[- ]structured|in[- ]depth|structured|group|telephone|online|\d+)\s+){0,3}interviews?)|interviews? (?:were|was) conducted|responded to a (?:semi[- ]structured )?interview (?:guide|script))\b|أجرينا مقابلات|چاوپێکەوتنمان کرد|我们(?:访谈了|进行了访谈)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Interview();

    [GeneratedRegex(@"\b(?:(?:we|the authors|the researchers|this study|the study)\s+(?:surveyed|(?:used|conducted|administered)\s+(?:an? |the )?(?:(?:online|cross[- ]sectional|national|postal|electronic)\s+){0,2}(?:survey|questionnaire))|(?:survey|questionnaire) was administered)\b|أجرينا استبياناً|ڕاپرسیمان کرد|我们(?:进行了问卷调查|发放了问卷)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Survey();

    [GeneratedRegex(@"\b(?:we|the authors|the researchers|this study|the study)\s+(?:analy[sz]ed|reviewed|examined)\s+(?:(?:the|policy|archival|official|published|historical|\d+)\s+){0,4}(?:documents|records|files)\b|حلّلنا الوثائق|بەڵگەنامەکانمان شیکردەوە|我们分析了(?:档案|文件)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Documents();

    [GeneratedRegex(@"\b(?:this (?:article|paper|study|report)|we)\s+(?:describes?|documents?|presents?)\s+(?:(?:the|a|an|comparative|single|organizational)\s+){0,3}(?:case (?:study|of)|transformation of|experience of|implementation of)\b|تصف هذه الدراسة حالة|ئەم توێژینەوەیە کەیسێک|本文描述了.{0,10}案例", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CaseAccount();

    [GeneratedRegex(@"\b(?:practitioners|professionals)\s+(?:reported|described|recounted)\b|أفاد الممارسون|پسپۆڕان باسیان کرد|从业者报告", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Practitioner();

    [GeneratedRegex(@"\b(?:participants|interviewees|respondents)\s+(?:reported|described|recounted)\b|أفاد المشاركون|بەشداربووان باسیان کرد|受访者报告", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Participants();

    [GeneratedRegex(@"\b(?:we (?:argue|interpret|conclude)|the authors (?:argue|interpret|conclude))\b|نستنتج|بۆچوونی ئێمە|我们(?:认为|解释为)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorsInterpretation();

    [GeneratedRegex(@"(?:^|[.;]\s+)(?:according to (?:the |these |those |interviewed |surveyed )?(?:stakeholders|respondents|participants|interviewees|practitioners)\s*,|وفقاً لآراء المشاركين|بەپێی بۆچوونی بەشداربووان|据(?:利益相关者|受访者)所述)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StakeholderAttribution();

    [GeneratedRegex(@"\b(?:teams|departments|committees|operating units) (?:conduct|perform|coordinate|operate|carry out|maintain) [\p{L}]+|تقوم (?:فرق|لجان) العمل ب|تیمەکان ئەنجام دەدەن|(?:团队|委员会)开展", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationalPractice();

    [GeneratedRegex(@"^According to (?:the |these |those )?(?<actor>(?:interviewed |surveyed )?(?:stakeholders|respondents|participants|interviewees|practitioners)),\s+(?:the (?:(?:key|main|primary|differentiating) ){0,3}(?:factor|concern|priority|barrier) (?:is|was) (?<focus>[\p{L}’'-]+(?: [\p{L}’'-]+){0,10})(?=[.;!?]|$)|(?<focus>[\p{L}’'-]+(?: [\p{L}’'-]+){0,5}) (?:depends on|was influenced by|varies with) )", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PerspectiveDetail();

    [GeneratedRegex(@"^(?<actor>(?:[\p{L}’'-]+ ){0,2}(?:teams|departments|committees|operating units)) (?:conduct|perform|coordinate|operate|carry out|maintain) (?<activity>[\p{L}’'-]+(?: [\p{L}’'-]+){0,7})(?=,|[.;!?]?$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PracticeDetail();

    [GeneratedRegex(@"\b(?i:conducted in|based in|recruited in|respondents in|participants from|participants in|countries in) (?<place>[A-Z][a-z]+(?: (?:of )?[A-Z][a-z]+){0,2})(?=[.,;:]|\s+(?:who|where|and|were|was|to|for|about)\b)", RegexOptions.CultureInvariant)]
    private static partial Regex StudyLocation();
}
