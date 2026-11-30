using System.Text.RegularExpressions;

namespace Taslim.Api.AcademicWorkflow;

/// <summary>Reads a short, attributable passage from each approved abstract. A catalogue
/// description, full-text link, or metadata-only record never supplies passage text.</summary>
public sealed partial class AcademicExtractStageHandler : IAcademicStageHandler
{
    public AcademicStage Stage => AcademicStage.Extract;
    public AcademicStageEstimate Estimate(AcademicStageContext context) => AcademicStageEstimate.None;

    public Task<AcademicStageOutcome> ExecuteAsync(AcademicStageContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = context.Snapshot;
        var plan = snapshot.Plan;
        if (plan is null)
            return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_PLAN_REQUIRED", "The saved research plan is missing.", false));
        if (plan.RequireFullText && !snapshot.Sources.Any(s =>
            snapshot.IncludedSourceIds.Contains(s.SourceId) && AcademicPdfEvidence.HasReviewedPassage(s)))
            return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_FULL_TEXT_REQUIRED",
                "This plan requires reviewed full texts. Catalogue records and abstracts cannot satisfy that criterion.", false));

        var evidence = new List<AcademicEvidenceItem>();
        var included = snapshot.IncludedSourceIds;
        var checkpoint = snapshot.Stage(AcademicStage.Screen).OutputCheckpointRevision;
        if (checkpoint is null || !snapshot.Approvals.Any(approval =>
            approval.Kind == AcademicApprovalKind.SourceLibrary && approval.Decision == AcademicApprovalDecision.Approved &&
            approval.CheckpointRevision == checkpoint && approval.IncludedSourceIds is { Count: > 0 } selection &&
            selection.Count == included.Count && included.SetEquals(selection)))
            return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_SOURCE_REVIEW_REQUIRED",
                "Review and approve the selected evidence for the current source library before extracting it.", false));
        foreach (var source in snapshot.Sources.Where(s => included.Contains(s.SourceId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.IsRetracted || source.NeedsEditorialReview || !AcademicAccessRules.MayCarryContent(source.AccessLevel)) continue;
            if (source.ReviewedPdf is { } pdf && AcademicPdfEvidence.HasReviewedPassage(source))
            {
                evidence.Add(new AcademicEvidenceItem
                {
                    EvidenceId = $"pdf-{source.SourceId}-{pdf.PageNumber}",
                    SourceId = source.SourceId,
                    Topic = plan.Keywords.FirstOrDefault(k => MatchingPhrase(pdf.Passage, k)) ?? "rq",
                    Content = pdf.Passage,
                    Locator = AcademicPdfEvidence.Locator(pdf),
                    Verbatim = true,
                });
                continue;
            }
            if (plan.RequireFullText || string.IsNullOrWhiteSpace(source.AbstractText)) continue;

            var index = 0;
            foreach (var passage in SelectPassages(source.AbstractText, plan.Keywords, snapshot.Request.MaxEvidencePerSource))
            {
                evidence.Add(new AcademicEvidenceItem
                {
                    EvidenceId = $"abstract-{source.SourceId}-{++index}",
                    SourceId = source.SourceId,
                    Topic = plan.Keywords.FirstOrDefault(k => MatchingPhrase(passage.Text, k)) ?? "rq",
                    AbstractSection = passage.Role,
                    Content = passage.Text,
                    Verbatim = true,
                });
            }
        }

        return Task.FromResult(evidence.Count == 0
            ? AcademicStageOutcome.Failure("ACADEMIC_NO_REVIEWED_EVIDENCE",
                "Select a work with an accessible abstract or a verified PDF passage to create a report.", false)
            : AcademicStageOutcome.Completed(new AcademicStageOutput { Evidence = evidence }));
    }

    internal static bool MatchingPhrase(string text, string phrase)
    {
        var start = 0;
        if (string.IsNullOrWhiteSpace(phrase)) return false;
        while (start < text.Length)
        {
            var position = text.IndexOf(phrase, start, StringComparison.OrdinalIgnoreCase);
            if (position < 0) return false;
            var end = position + phrase.Length;
            if ((position == 0 || !char.IsLetterOrDigit(text[position - 1])) &&
                (end == text.Length || !char.IsLetterOrDigit(text[end]))) return true;
            start = end;
        }
        return false;
    }

    private sealed record Passage(string Role, string Text);

    private static IReadOnlyList<Passage> SelectPassages(string abstractText, IReadOnlyList<string> keywords, int limit)
    {
        // Preserve physical line breaks until structure is identified. Whitespace is
        // normalized on each collected section for exact source containment.
        const int quoteWordLimit = 25;
        var text = abstractText.Trim();
        if (text.Length == 0) return [];
        var candidates = new List<Passage>();
        var section = "Abstract";
        var start = 0;
        void Collect(string segment)
        {
            foreach (var sentence in SentenceBreak().Split(AcademicAccessRules.NormalizeForContainment(segment)).Where(s => s.Length > 0))
            {
                var role = section;
                if (AcademicQualitativeComparison.ExplicitlyUntestedModel(sentence)) role = "Limitations";
                else if (role == "Abstract")
                {
                    if (InterpretationLanguage().IsMatch(sentence)) role = "Interpretation";
                    else if (LimitationLanguage().IsMatch(sentence)) role = "Limitations";
                    else if (FindingLanguage().IsMatch(sentence)) role = "Results";
                }
                candidates.Add(new Passage(role, sentence));
                if (role == "Methods" && sentence.Split(' ').Length > quoteWordLimit)
                {
                    var colon = sentence.IndexOf(':');
                    if (colon <= 0 || sentence.IndexOf(':', colon + 1) >= 0 ||
                        QualifiedLead().IsMatch(sentence[..colon])) continue;
                    var clause = sentence[(colon + 1)..].Trim();
                    // A finite subject and an explicitly completed research procedure can
                    // stand alone. Headings, lists, proposals and elliptical fragments cannot.
                    if (CompletedProcedure().IsMatch(clause)) candidates.Add(new Passage(role, clause));
                }
            }
        }
        foreach (Match heading in SectionLabels().Matches(text))
        {
            Collect(text[start..heading.Index]);
            var label = heading.Groups["label"].Value.ToUpperInvariant();
            section = label switch
            {
                "CONCLUSION" or "CONCLUSIONS" or "INTERPRETATION" or "الخلاصة" or "الاستنتاجات" or "دەرئەنجام" or "结论" => "Interpretation",
                "RESULT" or "RESULTS" or "FINDINGS" or "النتائج" or "ئەنجامەکان" or "结果" => "Results",
                "RESEARCH LIMITATIONS/IMPLICATIONS" or "LIMITATION" or "LIMITATIONS" or "القيود" or "سنووردارییەکان" or "局限性" => "Limitations",
                "DESIGN/METHODOLOGY/APPROACH" or "METHOD" or "METHODS" or "DESIGN" or "المنهجية" or "الطرق" or "میتۆد" or "方法" => "Methods",
                _ => "Background",
            };
            start = heading.Index + heading.Length;
        }
        Collect(text[start..]);
        if (candidates.Count == 0) return [];
        int RoleRank(Passage p) => p.Role switch { "Interpretation" => 4, "Results" => 3, "Limitations" => 2, "Methods" => 1, _ => 0 };
        var ranked = candidates.OrderByDescending(p => AcademicQualitativeComparison.ExplicitlyUntestedModel(p.Text))
            .ThenByDescending(p => keywords.Count(k => MatchingPhrase(p.Text, k)))
            .ThenByDescending(RoleRank).ToArray();
        // Keep distinct author conclusions, results and limitations when they fit. Avoid
        // reproducing a whole abstract across several claims, even when a source ranks highly.
        var selected = new List<Passage>();
        var wordsRemaining = quoteWordLimit;
        foreach (var passage in ranked)
        {
            if (selected.Count == limit) break;
            if (selected.Any(p => p.Role == passage.Role || p.Text == passage.Text)) continue;
            if (selected.Count > 0 && RoleRank(passage) == 0) continue;
            var words = passage.Text.Split(' ').Length;
            if (words > wordsRemaining || passage.Text.Length > AcademicIntegrityGuard.MaxQuoteCharacters) continue;
            selected.Add(passage);
            wordsRemaining -= words;
        }
        if (selected.Count > 0) return selected;

        // A long sentence may be shown as a partial excerpt. It cannot support an
        // interpreted relationship or disagreement until its qualifying context is reviewed.
        var sentence = ranked[0].Text;
        var excerpt = string.Join(' ', sentence.Split(' ').Take(quoteWordLimit));
        if (excerpt.Length > AcademicIntegrityGuard.MaxQuoteCharacters)
        {
            var end = excerpt.LastIndexOf(' ', AcademicIntegrityGuard.MaxQuoteCharacters - 1);
            if (end <= 0) end = char.IsHighSurrogate(excerpt[AcademicIntegrityGuard.MaxQuoteCharacters - 1])
                ? AcademicIntegrityGuard.MaxQuoteCharacters - 1 : AcademicIntegrityGuard.MaxQuoteCharacters;
            excerpt = excerpt[..end];
        }
        return [new Passage("Partial excerpt", excerpt)];
    }

    // Require a sentence or physical-line boundary. A word such as "method:" inside
    // the authors' sentence is ordinary prose, even in a structured journal abstract.
    [GeneratedRegex(@"(?:^|(?<=[.!?。！？؟\r\n]))[^\S\r\n]*(?:(?<label>research limitations/implications|design/methodology/approach|practical implications|originality/value)(?:\s*[:：]\s*|\s+(?=(?-i:[A-Z])))|(?<label>background|purpose|objectives?|design|methods?|results?|findings|conclusions?|interpretation|limitations?|الخلاصة|الاستنتاجات|النتائج|القيود|المنهجية|الطرق|دەرئەنجام|ئەنجامەکان|سنووردارییەکان|میتۆد|结论|结果|局限性|方法)\s*[:：]\s*|(?-i:(?<label>Purpose|Findings)\s+(?=[A-Z][a-z])))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SectionLabels();

    [GeneratedRegex(@"\b(?:if|whether|unless|no|not|never|without|may|might|could|would|hypothesi[sz]\w*|hypothetical|propos\w*|plan(?:ned)?|assum\w*|expect\w*|simulat\w*|unverified|example|suppos\w*|ask(?:ed)?|quot(?:e|ed|ation)|question(?:naire)?|scenario|fictional|neither|previous|prior|earlier|cited|secondary|external|according|target)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedLead();

    [GeneratedRegex(@"^(?!(?:it|they|these|this|those|that|we)\b)[\p{L}\p{N}][\p{L}\p{M}\p{N}'’-]*(?: [\p{L}\p{M}\p{N}'’-]+){0,7} (?:was|were|(?:have|has|had) been) (?:conducted|completed|interviewed|recruited|selected|sampled|surveyed|recorded|collected|extracted|examined|assessed|measured|screened|reviewed|observed|followed|enrolled|randomi[sz]ed|compared|analy[sz]ed)\b[^:;.!?]*\.$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CompletedProcedure();

    [GeneratedRegex(@"\b(we conclude|these (data|results|findings) (suggest|indicate|support)|we interpret|our findings (suggest|indicate))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InterpretationLanguage();

    [GeneratedRegex(@"\b(limitation|limited by|cannot (determine|exclude|infer)|could not (determine|exclude))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LimitationLanguage();

    [GeneratedRegex(@"(?<=[.!?؟。！？])\s+|(?<=[。！？])(?=\S)")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"\b(result(s)?|finding(s)?|conclusion(s)?|observed|found|associated|reported|estimated|increased|decreased|suggest(s|ed)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FindingLanguage();
}

/// <summary>Compare claims in attributable passages and distinguish conceptual scope from observed findings.</summary>
public sealed class AcademicSynthesizeStageHandler : IAcademicStageHandler
{
    public AcademicStage Stage => AcademicStage.Synthesize;
    public AcademicStageEstimate Estimate(AcademicStageContext context) => AcademicStageEstimate.None;

    public Task<AcademicStageOutcome> ExecuteAsync(AcademicStageContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = context.Snapshot;
        if (snapshot.Evidence.Count == 0 || snapshot.Plan is null)
            return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_NO_REVIEWED_EVIDENCE",
                "No reviewed source passages were available to synthesize.", false));

        var included = snapshot.IncludedSourceIds;
        foreach (var item in snapshot.Evidence)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = snapshot.FindSource(item.SourceId);
            if (source is null || !included.Contains(item.SourceId) || source.IsRetracted || source.NeedsEditorialReview ||
                !item.Verbatim || !AcademicAccessRules.MayCarryContent(source.AccessLevel) ||
                !AcademicPdfEvidence.Supports(source, item.Content, item.Locator))
                return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_EVIDENCE_UNANCHORED",
                    "A passage no longer matches its reviewed source. Reopen source review before comparing findings.", false));
        }

        // A second sentence labelled "Findings" in the same unvalidated model cannot be
        // treated as an observed effect solely because its verb describes a change.
        var theoreticalWorks = snapshot.Evidence.Where(item => item.AbstractSection != "Partial excerpt" &&
            AcademicQualitativeComparison.ExplicitlyUntestedModel(item.Content)).Select(item => item.SourceId).ToHashSet(StringComparer.Ordinal);
        var empirical = snapshot.Evidence.Where(item => !theoreticalWorks.Contains(item.SourceId)).ToArray();
        var themes = AcademicOutcomeComparison.Compare(empirical, snapshot.Request.Language).ToList();
        themes.AddRange(AcademicQualitativeComparison.Compare(snapshot, snapshot.Evidence, theoreticalWorks));
        var compared = themes.SelectMany(t => t.SupportingEvidenceIds.Concat(t.ContradictingEvidenceIds)).ToHashSet(StringComparer.Ordinal);
        var remaining = snapshot.Evidence.Where(e => !compared.Contains(e.EvidenceId)).ToArray();
        if (remaining.Length > 0)
            themes.Add(AcademicQualitativeComparison.EvidenceScope(remaining, snapshot.Request.Language));

        return Task.FromResult(AcademicStageOutcome.Completed(new AcademicStageOutput { Themes = themes }));
    }
}
