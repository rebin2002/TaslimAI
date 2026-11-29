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
        if (plan.RequireFullText)
            return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_FULL_TEXT_REQUIRED",
                "This plan requires reviewed full texts. Catalogue records and abstracts cannot satisfy that criterion.", false));

        var evidence = new List<AcademicEvidenceItem>();
        var included = snapshot.IncludedSourceIds;
        foreach (var source in snapshot.Sources.Where(s => included.Contains(s.SourceId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.IsRetracted || !AcademicAccessRules.MayCarryContent(source.AccessLevel) ||
                string.IsNullOrWhiteSpace(source.AbstractText)) continue;

            var excerpt = SelectPassage(source.AbstractText, plan.Keywords);
            if (excerpt.Length == 0) continue;
            var topic = plan.Keywords.FirstOrDefault(keyword => MatchingPhrase(excerpt, keyword));
            evidence.Add(new AcademicEvidenceItem
            {
                EvidenceId = "abstract-" + source.SourceId,
                SourceId = source.SourceId,
                Topic = topic ?? "Abstract",
                Content = excerpt,
                Verbatim = true,
            });
        }

        return Task.FromResult(evidence.Count == 0
            ? AcademicStageOutcome.Failure("ACADEMIC_NO_REVIEWED_EVIDENCE",
                "Select at least one non-retracted work with an accessible abstract to create a report.", false)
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

    private static string SelectPassage(string abstractText, IReadOnlyList<string> keywords)
    {
        var text = AcademicAccessRules.NormalizeForContainment(abstractText);
        if (text.Length == 0) return string.Empty;
        var sentences = SentenceBreak().Split(text).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        var ranked = sentences.OrderByDescending(s => keywords.Count(k => MatchingPhrase(s, k)))
            .ThenByDescending(s => FindingLanguage().IsMatch(s));
        // Prefer a complete sentence, keeping every qualification in the original wording.
        var complete = ranked.FirstOrDefault(s => s.Length <= AcademicIntegrityGuard.MaxQuoteCharacters && s.Split(' ').Length <= 25);
        if (complete is not null) return complete;

        // The display explicitly labels this as an excerpt, including when a sentence is long.
        var sentence = ranked.First();
        var excerpt = string.Join(' ', sentence.Split(' ').Take(25));
        if (excerpt.Length <= AcademicIntegrityGuard.MaxQuoteCharacters) return excerpt;
        var end = excerpt.LastIndexOf(' ', AcademicIntegrityGuard.MaxQuoteCharacters - 1);
        if (end <= 0)
        {
            end = AcademicIntegrityGuard.MaxQuoteCharacters;
            if (char.IsHighSurrogate(excerpt[end - 1])) end--;
        }
        return excerpt[..end];
    }

    [GeneratedRegex(@"(?<=[.!?؟。！？])\s+")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"\b(result(s)?|finding(s)?|conclusion(s)?|observed|found|associated|reported|estimated|increased|decreased|suggest(s|ed)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FindingLanguage();
}

/// <summary>Groups the reviewed passages by the plan's literal search terms. Term
/// co-occurrence describes coverage; it never establishes agreement or causation.</summary>
public sealed class AcademicSynthesizeStageHandler : IAcademicStageHandler
{
    public AcademicStage Stage => AcademicStage.Synthesize;
    public AcademicStageEstimate Estimate(AcademicStageContext context) => AcademicStageEstimate.None;

    public Task<AcademicStageOutcome> ExecuteAsync(AcademicStageContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = context.Snapshot;
        var copy = AcademicReportCopy.For(snapshot.Request.Language);
        if (snapshot.Evidence.Count == 0 || snapshot.Plan is null)
            return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_NO_REVIEWED_EVIDENCE",
                "No reviewed source passages were available to synthesize.", false));

        var themes = new List<AcademicTheme>();
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var keywords = snapshot.Plan.Keywords.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var keyword in keywords)
        {
            var matches = snapshot.Evidence.Where(e => AcademicExtractStageHandler.MatchingPhrase(e.Content, keyword)).ToArray();
            foreach (var item in matches) covered.Add(item.EvidenceId);
            var statement = matches.Length == 0
                ? string.Format(copy.MissingTerm, keyword)
                : string.Format(copy.MatchedTerm, keyword, matches.Select(item => item.SourceId).Distinct().Count());
            themes.Add(new AcademicTheme
            {
                ThemeId = $"topic-{themes.Count + 1}",
                Statement = statement,
                SupportingEvidenceIds = matches.Select(e => e.EvidenceId).ToArray(),
                ResearchGaps = matches.Length == 0 ? [statement] : [],
            });
        }

        var remaining = snapshot.Evidence.Where(e => !covered.Contains(e.EvidenceId)).ToArray();
        if (remaining.Length > 0)
        {
            themes.Add(new AcademicTheme
            {
                ThemeId = "reviewed-abstracts",
                Statement = string.Format(keywords.Length == 0 ? copy.AbstractGroup : copy.OtherGroup,
                    remaining.Select(e => e.SourceId).Distinct().Count()),
                SupportingEvidenceIds = remaining.Select(e => e.EvidenceId).ToArray(),
            });
        }
        return Task.FromResult(AcademicStageOutcome.Completed(new AcademicStageOutput { Themes = themes }));
    }
}
