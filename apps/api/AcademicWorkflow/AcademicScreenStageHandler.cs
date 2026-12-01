namespace Taslim.Api.AcademicWorkflow;

/// <summary>Proposes eligible sources for human review. Metadata is retained in the library for follow-up.</summary>
public sealed class AcademicScreenStageHandler : IAcademicSourceReviewHandler
{
    public AcademicStage Stage => AcademicStage.Screen;
    public AcademicStageEstimate Estimate(AcademicStageContext context) => AcademicStageEstimate.None;

    public Task<AcademicStageOutcome> ExecuteAsync(AcademicStageContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = context.Snapshot;
        var decisions = snapshot.Sources.Select(source =>
        {
            var reason = ExclusionReason(snapshot, source);
            return new AcademicScreeningDecisionRecord
            {
                SourceId = source.SourceId,
                Decision = reason is null ? AcademicScreeningDecision.Included : AcademicScreeningDecision.Excluded,
                Reason = reason ?? (source.ReviewedPdf is null
                    ? "Abstract available. Review its relevance and limitations before including it."
                    : "A passage was verified on the selected PDF page. Review its relevance before including it."),
            };
        }).ToArray();
        return Task.FromResult(AcademicStageOutcome.Completed(new AcademicStageOutput { Screening = decisions }));
    }

    internal static string? ExclusionReason(AcademicWorkflowSnapshot snapshot, AcademicSourceRecord source)
    {
        if (source.NeedsEditorialReview) return "A publication status update requires editorial review before this work can support evidence.";
        if (source.IsRetracted) return "Retraction flagged. Excluded from evidence.";
        if (snapshot.Request.AllowedSourceTypes.Count > 0 && !snapshot.Request.AllowedSourceTypes.Contains(source.SourceType))
            return "Outside the source types in the approved plan.";
        if (AcademicPdfEvidence.HasReviewedPassage(source)) return null;
        if (source.ReviewedPdf is not null)
            return "This PDF does not have a verified page passage.";
        if (snapshot.Request.RequireFullText)
            return "The plan requires a reviewed full text. Only a catalog record or abstract is available.";
        if (string.IsNullOrWhiteSpace(source.AbstractText) || source.AccessLevel == AcademicAccessLevel.MetadataOnly)
            return "Bibliographic record only. This work is a reading lead and cannot support a finding.";
        var hasIdentifier = source.IdentifierKind switch
        {
            AcademicIdentifierKind.Doi => source.IdentifierValue is { Length: <= 512 } && AcademicIdentifierValidator.IsValidDoi(source.IdentifierValue),
            AcademicIdentifierKind.Isbn => AcademicIdentifierValidator.IsValidIsbn(source.IdentifierValue),
            _ => false,
        };
        if (!hasIdentifier && !(source.Url is { Length: <= 2000 } && Taslim.Api.Research.ResearchCitationUrlPolicy.IsSafe(source.Url)))
            return "A public citation link or valid DOI or ISBN is required to trace this work.";
        return null;
    }

    /// <summary>Called inside the revision-fenced SourceLibrary approval before the selected evidence becomes executable.</summary>
    public string? ApplySelection(AcademicWorkflowSnapshot snapshot, IReadOnlyList<string> selected)
    {
        var ids = selected.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return "Select at least one eligible work with reviewed evidence.";
        if (ids.Count != selected.Count || !ids.IsSubsetOf(snapshot.IncludedSourceIds))
            return "The selection contains a duplicate, unknown or ineligible source.";
        if (snapshot.Sources.Any(source => ids.Contains(source.SourceId) && ExclusionReason(snapshot, source) is not null))
            return "A selected source is ineligible under the approved plan.";
        snapshot.Screening = snapshot.Screening.Select(row => row.Decision != AcademicScreeningDecision.Included ? row :
            row with
            {
                Decision = ids.Contains(row.SourceId) ? AcademicScreeningDecision.Included : AcademicScreeningDecision.Excluded,
                Reason = ids.Contains(row.SourceId) ? "Selected by the reviewer for this report." : "Excluded by the reviewer.",
            }).ToList();
        return null;
    }
}
