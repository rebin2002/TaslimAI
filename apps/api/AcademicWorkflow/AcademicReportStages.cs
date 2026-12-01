namespace Taslim.Api.AcademicWorkflow;

/// <summary>Builds a report from the approved outline, screened library and traceable
/// evidence. Every excerpt links back to its actual source and is printed only once.</summary>
public sealed class AcademicDraftChapterStageHandler : IAcademicStageHandler
{
    internal const int MaxDraftCharacters = 45_000;
    public AcademicStage Stage => AcademicStage.DraftChapter;
    public AcademicStageEstimate Estimate(AcademicStageContext context) => AcademicStageEstimate.None;

    public Task<AcademicStageOutcome> ExecuteAsync(AcademicStageContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = context.Snapshot;
        var plan = snapshot.Plan;
        if (plan is null || plan.ChapterOutline.Count == 0 || snapshot.Evidence.Count == 0 || snapshot.Themes.Count == 0)
            return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_REVIEW_REQUIRED",
                "A saved outline, reviewed evidence and synthesis are required before drafting.", false));

        var language = snapshot.Request.Language;
        var text = AcademicReportLanguage.For(language);
        var copy = AcademicReportCopy.ForReviewedSources(snapshot);
        var assessment = AcademicReportQuality.Assess(snapshot);
        var proposal = assessment.Kind == AcademicReportKind.ResearchProposal;
        var headings = plan.ChapterOutline;
        var sections = headings.Select(_ => new List<AcademicChapterBlock>()).ToArray();
        var sources = snapshot.Sources.ToDictionary(s => s.SourceId, StringComparer.Ordinal);
        var passages = snapshot.Evidence.ToDictionary(e => e.EvidenceId, StringComparer.Ordinal);
        int Section(string heading, int fallback, params string[] words)
        {
            for (var i = 0; i < headings.Count; i++)
                if (string.Equals(headings[i], heading, StringComparison.OrdinalIgnoreCase)) return i;
            for (var i = 0; i < headings.Count; i++)
                if (words.Any(word => headings[i].Contains(word, StringComparison.OrdinalIgnoreCase))) return i;
            return fallback;
        }

        void Add(int section, string paragraph, IReadOnlyList<string>? ids = null, AcademicInlineQuote? quote = null, bool generatedNarration = false)
        {
            foreach (var chunk in Chunks(paragraph))
            {
                sections[section].Add(new AcademicChapterBlock
                {
                    BlockId = $"chapter-{section + 1}-block-{sections[section].Count + 1}",
                    Kind = AcademicBlockKind.Paragraph, Text = chunk, CitationSourceIds = ids ?? [],
                    Quotes = quote is null ? [] : [quote], GeneratedNarration = generatedNarration,
                });
            }
        }

        var intro = Section(proposal ? text.Aims : text.ReviewQuestion, 0, "intro", "aim", "مقدمة", "پێشەکی", "引言");
        var literature = Section(text.Literature, Math.Min(1, headings.Count - 1), "literature", "review", "أدبيات", "ئەدەبیات", "文献");
        var discussion = Section(text.Interpretation, headings.Count - 1, "discussion", "limitation", "مناقشة", "گفتوگۆ", "讨论");
        var opening = proposal ? text.ProposalBasis : assessment.IsPreliminary ? text.BriefBasis : text.ReviewBasis;
        Add(intro, string.Format(opening, plan.ResearchQuestion));
        if (plan.ResearchRationale is { Length: > 0 } rationale)
        {
            Add(intro, text.StudentRationale);
            Add(intro, rationale);
        }
        if (proposal) Add(intro, AcademicReportQuality.ProposalAim(plan, language));
        var scope = new[] { plan.GeographicScope, plan.TimePeriod }.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        if (scope.Length > 0) Add(intro, string.Format(copy.Scope, string.Join(" · ", scope).TrimEnd('.', '。')));
        if (!proposal && plan.PopulationOrContext is { Length: > 0 } population) Add(intro, string.Format(text.Population, population));
        if (plan.SubQuestions.Count > 0)
        {
            Add(intro, proposal ? text.ProposedQuestions : text.ReviewQuestions);
            foreach (var question in plan.SubQuestions) Add(intro, question);
        }

        // Only reviewed, attributable analytical themes go into the narrative. A saved
        // older synthesis may still contain search-term inventories, which are discovery metadata.
        var complementary = assessment.HasCrossSourceComparison ? null : AcademicComplementaryEvidence.Discussion(snapshot);
        foreach (var theme in snapshot.Themes.Where(theme =>
            assessment.TopicalComparisonIds.Contains(theme.ThemeId) ||
            theme.ThemeId.StartsWith("theoretical-scope-", StringComparison.Ordinal)))
        {
            var evidenceIds = theme.SupportingEvidenceIds.Concat(theme.ContradictingEvidenceIds).ToArray();
            if (evidenceIds.Length == 0 || !evidenceIds.All(passages.ContainsKey)) continue;
            if (complementary.HasValue && theme.ThemeId.StartsWith("theoretical-scope-", StringComparison.Ordinal) &&
                evidenceIds.All(id => complementary.Value.SourceIds.Contains(passages[id].SourceId))) continue;
            Add(literature, theme.Statement, evidenceIds.Select(id => passages[id].SourceId).Distinct(StringComparer.Ordinal).ToArray(), generatedNarration: true);
        }
        var includedSources = snapshot.IncludedSourceIds;
        foreach (var item in snapshot.Evidence)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sources.TryGetValue(item.SourceId, out var source) || !includedSources.Contains(source.SourceId) || source.IsRetracted || source.NeedsEditorialReview ||
                !item.Verbatim || !AcademicPdfEvidence.Supports(source, item.Content, item.Locator))
                return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_EVIDENCE_UNANCHORED",
                    "A report passage is missing its approved source or verified text.", false));
            var quotation = source.ReviewedPdf is not null ? $"{source.Title} ({item.Locator}): “{item.Content}”" :
                string.Format(copy.AbstractExcerpt, source.Title, item.Content,
                    AcademicReportCopy.PassageRole(language, item.AbstractSection ?? "Abstract"));
            Add(literature, quotation, [item.SourceId],
                new AcademicInlineQuote { SourceId = item.SourceId, QuotedText = item.Content, Locator = item.Locator });
        }

        if (complementary is { } contextNote) Add(literature, contextNote.Paragraph, contextNote.SourceIds, generatedNarration: true);

        var boundarySection = proposal ? literature : discussion;
        Add(boundarySection, assessment.ReviewedSourceCount == 1 && assessment.ReviewedPdfSourceCount == 0 ? text.OneAbstract :
            assessment.IsPreliminary ? text.ThinEvidence : text.ReviewedRange);
        if (snapshot.DiscoveryPartial) Add(boundarySection, copy.Partial);
        if (plan.MinimumSources is int minimum && assessment.ReviewedSourceCount < minimum)
            Add(boundarySection, string.Format(copy.SourceTarget, minimum, assessment.ReviewedSourceCount));
        if (plan.MinimumPeerReviewed is > 0) Add(boundarySection, string.Format(copy.PeerTarget, plan.MinimumPeerReviewed));
        if (proposal)
        {
            Add(literature, text.ProposalGap);
            var design = AcademicProposalDesign.Sections(snapshot);
            var method = Section(design[0].Heading, Math.Min(literature + 1, headings.Count - 1), "method", "design", "منهج", "میتۆد", "方法");
            for (var i = 0; i < design.Count; i++)
            {
                var (heading, paragraphs) = design[i];
                var target = Section(heading, i < 4 ? method : discussion);
                // With a custom outline several design topics may share a chapter.
                // Retain each topic's heading inside that chapter.
                if (headings[target] != heading) Add(target, heading);
                foreach (var paragraph in paragraphs) Add(target, paragraph);
            }
        }
        else
        {
            if (snapshot.Request.SelectedMethods.Append(snapshot.Request.Method).Any(m =>
                m is AcademicMethod.Qualitative or AcademicMethod.Quantitative or AcademicMethod.MixedMethods or AcademicMethod.CaseStudy))
                Add(discussion, text.Fieldwork);
            Add(discussion, plan.GeographicScope is { Length: > 0 } setting ? string.Format(text.NextEvidence, setting) : text.FurtherReading);
        }

        // An approved outline can also name future empirical chapters. Leave those
        // out when no evidence has been assigned rather than exporting an empty Findings chapter.
        var chapters = headings.Select((heading, i) => new AcademicChapterDraft
        {
            ChapterId = $"chapter-{i + 1}", Heading = heading, Blocks = sections[i],
        }).Where(chapter => chapter.Blocks.Count > 0).ToArray();
        if (chapters.Sum(c => c.Heading.Length + c.Blocks.Sum(b => b.Text.Length)) > MaxDraftCharacters
            || AcademicReportPayload.Serialize(snapshot, chapters).Length > AcademicReportPayload.MaximumCharacters)
            return Task.FromResult(AcademicStageOutcome.Failure("ACADEMIC_REPORT_TOO_LARGE",
                "This evidence set exceeds the saved report size limit. Review a smaller selection of sources.", false));
        return Task.FromResult(AcademicStageOutcome.Completed(new AcademicStageOutput { Chapters = chapters }));
    }

    private static IEnumerable<string> Chunks(string text)
    {
        const int limit = AcademicIntegrityGuard.MaxBlockCharacters;
        while (text.Length > limit)
        {
            var end = text.LastIndexOf(' ', limit);
            if (end <= 0) end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
            yield return text[..end];
            text = text[end..].TrimStart();
        }
        if (text.Length > 0) yield return text;
    }
}

/// <summary>Rechecks citation links, exact text containment and inclusion in the current
/// review. A valid DOI or the absence of a retraction notice cannot verify a finding.</summary>
public sealed class AcademicVerifyStageHandler : IAcademicStageHandler
{
    public AcademicStage Stage => AcademicStage.Verify;
    public AcademicStageEstimate Estimate(AcademicStageContext context) => AcademicStageEstimate.None;

    public Task<AcademicStageOutcome> ExecuteAsync(AcademicStageContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = context.Snapshot;
        var issues = new List<AcademicIntegrityIssue>();
        void Block(string code, string detail, string? source = null) => issues.Add(new AcademicIntegrityIssue
        {
            Code = code, Detail = detail, Severity = AcademicIssueSeverity.Blocking, Stage = Stage, SourceId = source,
        });

        var included = snapshot.IncludedSourceIds;
        var credited = new HashSet<(string SourceId, string Text, string? Locator)>();
        var supported = new HashSet<(string SourceId, string Text, string? Locator)>();
        foreach (var evidence in snapshot.Evidence)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = snapshot.FindSource(evidence.SourceId);
            if (source is null || !included.Contains(source.SourceId) || source.IsRetracted || source.NeedsEditorialReview ||
                !AcademicAccessRules.MayCarryContent(source.AccessLevel) ||
                !evidence.Verbatim || !AcademicPdfEvidence.Supports(source, evidence.Content, evidence.Locator))
            {
                Block("ACADEMIC_EVIDENCE_UNANCHORED", "A reviewed passage could not be traced to its stored source and location.", evidence.SourceId);
                continue;
            }
            if (source.IdentifierKind is null && !AcademicIdentifierValidator.IsValidLandingUrl(source.Url) &&
                !AcademicPdfEvidence.HasReviewedPassage(source))
            {
                Block("ACADEMIC_SOURCE_UNRESOLVABLE", "A cited work has neither a persistent identifier nor a source link.", evidence.SourceId);
                continue;
            }
            supported.Add((source.SourceId, evidence.Content, evidence.Locator));
        }

        foreach (var block in snapshot.Chapters.SelectMany(c => c.Blocks))
        {
            foreach (var citation in block.CitationSourceIds)
                if (!snapshot.Evidence.Any(e => e.SourceId == citation))
                    Block("ACADEMIC_CITATION_NO_EVIDENCE", "A report citation has no corresponding reviewed passage.", citation);
            foreach (var quote in block.Quotes)
            {
                if (!supported.Contains((quote.SourceId, quote.QuotedText, quote.Locator)) ||
                    !block.CitationSourceIds.Contains(quote.SourceId) || !block.Text.Contains(quote.QuotedText, StringComparison.Ordinal))
                    Block("ACADEMIC_QUOTE_UNANCHORED", "A report quotation did not match its attributed source and reviewed passage.", quote.SourceId);
                else credited.Add((quote.SourceId, quote.QuotedText, quote.Locator));
            }
        }
        if (credited.Count == 0 || snapshot.Evidence.Any(e => !credited.Contains((e.SourceId, e.Content, e.Locator))))
            Block("ACADEMIC_DRAFT_EVIDENCE_INCOMPLETE", "The report must cite a traceable passage from every work used as evidence.");
        var integrityIssues = AcademicIntegrityGuard.Validate(snapshot);
        return Task.FromResult(AcademicStageOutcome.Completed(new AcademicStageOutput
        {
            Verification = new AcademicVerificationReport
            {
                Passed = issues.Count == 0 && integrityIssues.All(i => i.Severity != AcademicIssueSeverity.Blocking),
                ChecksRun = [.. AcademicIntegrityGuard.RequiredVerificationChecks, "reviewed-abstract-containment", "report-passage-attribution"],
                // The orchestrator appends the guard's findings when committing verification.
                Issues = issues,
            },
        }));
    }
}
