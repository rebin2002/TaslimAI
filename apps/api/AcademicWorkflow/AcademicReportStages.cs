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

        var copy = AcademicReportCopy.ForReviewedSources(snapshot);
        var headings = plan.ChapterOutline;
        var sections = headings.Select(_ => new List<AcademicChapterBlock>()).ToArray();
        var sources = snapshot.Sources.ToDictionary(s => s.SourceId, StringComparer.Ordinal);
        var passages = snapshot.Evidence.ToDictionary(e => e.EvidenceId, StringComparer.Ordinal);
        int Section(int fallback, params string[] words)
        {
            for (var i = 0; i < headings.Count; i++)
                if (words.Any(w => headings[i].Contains(w, StringComparison.OrdinalIgnoreCase))) return i;
            return fallback;
        }

        void Add(int section, string text, IReadOnlyList<string>? ids = null, AcademicInlineQuote? quote = null)
        {
            foreach (var chunk in Chunks(text))
            {
                sections[section].Add(new AcademicChapterBlock
                {
                    BlockId = $"chapter-{section + 1}-block-{sections[section].Count + 1}",
                    Kind = AcademicBlockKind.Paragraph,
                    Text = chunk,
                    CitationSourceIds = ids ?? [],
                    Quotes = quote is null ? [] : [quote],
                });
            }
        }

        var intro = Section(0, "intro", "مقدمة", "پێشەکی", "引言");
        var method = Section(intro, "method", "منهج", "میتۆد", "方法");
        var literature = Section(intro, "literature", "adab", "أدبيات", "ئەدەبیات", "文献");
        var findings = Section(Math.Min(literature + 1, headings.Count - 1), "finding", "result", "نتائج", "ئەنجام", "研究结果");
        var discussion = Section(headings.Count - 1, "discussion", "limitation", "مناقشة", "گفتوگۆ", "讨论");
        var conclusion = Section(headings.Count - 1, "conclu", "خاتمة", "کۆتایی", "结论");
        Add(intro, string.Format(copy.Question, plan.ResearchQuestion));
        foreach (var subQuestion in plan.SubQuestions) Add(intro, string.Format(copy.SubQuestion, subQuestion));
        var scope = new[] { plan.GeographicScope, plan.PopulationOrContext, plan.TimePeriod }.Where(s => !string.IsNullOrWhiteSpace(s));
        if (scope.Any()) Add(intro, string.Format(copy.Scope, string.Join(" · ", scope)));

        var evidenceIds = snapshot.Evidence.Select(e => e.SourceId).Distinct(StringComparer.Ordinal).ToArray();
        var metadata = snapshot.Sources.Count(s => s.AccessLevel == AcademicAccessLevel.MetadataOnly);
        Add(method, string.Format(copy.Selection, snapshot.Sources.Count, snapshot.IncludedSourceIds.Count, evidenceIds.Length, metadata));
        var retracted = snapshot.Sources.Count(s => s.IsRetracted);
        if (retracted > 0) Add(method, string.Format(copy.Retractions, retracted));
        if (snapshot.DiscoveryPartial) Add(method, copy.Partial);
        var years = evidenceIds.Select(id => sources[id].PublicationYear).OfType<int>().ToArray();
        if (years.Length > 0) Add(literature, string.Format(copy.Years, years.Min(), years.Max(), years.Length), evidenceIds.Where(id => sources[id].PublicationYear.HasValue).ToArray());

        foreach (var theme in snapshot.Themes)
        {
            var citationIds = theme.SupportingEvidenceIds.Concat(theme.ContradictingEvidenceIds).Select(id => passages[id].SourceId).Distinct(StringComparer.Ordinal).ToArray();
            var section = theme.ThemeId.StartsWith("outcome-comparison-", StringComparison.Ordinal) ? conclusion :
                citationIds.Length == 0 ? discussion : literature;
            Add(section, theme.Statement, citationIds);
        }
        foreach (var item in snapshot.Evidence)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A custom chapter that names a topic can hold its matching passages.
            var home = headings.Select((h, i) => (h, i)).FirstOrDefault(entry =>
                plan.Keywords.Any(k => AcademicExtractStageHandler.MatchingPhrase(entry.h, k) &&
                                      AcademicExtractStageHandler.MatchingPhrase(item.Content, k)));
            var target = home.h is not null ? home.i : item.AbstractSection switch
            {
                "Methods" => method,
                "Limitations" => discussion,
                _ => findings,
            };
            var source = sources[item.SourceId];
            var text = source.ReviewedPdf is not null
                ? $"{source.Title} ({item.Locator}): “{item.Content}”"
                : string.Format(copy.AbstractExcerpt, source.Title, item.Content,
                    AcademicReportCopy.PassageRole(snapshot.Request.Language, item.AbstractSection ?? "Abstract"));
            Add(target, text, [item.SourceId],
                new AcademicInlineQuote { SourceId = item.SourceId, QuotedText = item.Content, Locator = item.Locator });
        }

        Add(discussion, copy.Limits);
        if (plan.MinimumSources is int minimum && evidenceIds.Length < minimum)
            Add(discussion, string.Format(copy.SourceTarget, minimum, evidenceIds.Length));
        if (plan.MinimumPeerReviewed is > 0)
            Add(discussion, string.Format(copy.PeerTarget, plan.MinimumPeerReviewed));
        Add(conclusion, string.Format(copy.Conclusion, evidenceIds.Length));
        for (var i = 0; i < sections.Length; i++)
            if (sections[i].Count == 0) Add(i, string.Format(copy.OutlineGap, headings[i]));

        var chapters = headings.Select((h, i) => new AcademicChapterDraft
        {
            ChapterId = $"chapter-{i + 1}",
            Heading = h,
            Blocks = sections[i],
        }).ToArray();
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
            if (source is null || !included.Contains(source.SourceId) || source.IsRetracted ||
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
