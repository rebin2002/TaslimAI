using Microsoft.AspNetCore.Mvc;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicManuscriptSourceSummary(string EvidenceId, string SourceId, string Title, string Passage, string? Locator);

public sealed partial class AcademicProjectsController
{
    private async Task<IActionResult> CommitManuscriptSourceAsync(AcademicWorkflowSnapshot state, AcademicSourceRecord source,
        string? passage, CancellationToken cancellationToken)
    {
        var result = await service.AddManuscriptSourceAsync(state, source, passage, GetUserId(), cancellationToken);
        return result.Status switch
        {
            AcademicProjectServiceStatus.Validation => ApiResults.Error(this, 400, result.Code, result.Detail),
            AcademicProjectServiceStatus.Conflict => ApiResults.Error(this, 409, result.Code, result.Detail),
            _ => await ProjectResultAsync(result, cancellationToken),
        };
    }
}

public sealed partial class AcademicProjectsService
{
    internal async Task<AcademicProjectServiceResult> AddManuscriptSourceAsync(AcademicWorkflowSnapshot state,
        AcademicSourceRecord source, string? passage, Guid userId, CancellationToken cancellationToken)
    {
        if (AcademicWorkflowReport.OwnerUserId(state) != userId || !AcademicWorkflowReport.HasVerifiedReport(state))
            return Conflict("ACADEMIC_SOURCE_REVIEW_UNAVAILABLE", "Reopen the saved project before adding manuscript evidence.");

        if (AcademicScreenStageHandler.ExclusionReason(state, source) is { } exclusion)
            return AcademicProjectServiceResult.Invalid(exclusion);
        var text = AcademicAccessRules.NormalizeForContainment(passage);
        var locator = source.ReviewedPdf is { } pdf ? AcademicPdfEvidence.Locator(pdf) : null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > AcademicIntegrityGuard.MaxQuoteCharacters ||
            text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 25 || !AcademicPdfEvidence.Supports(source, text, locator))
            return AcademicProjectServiceResult.Invalid("Choose an exact passage of up to 25 words from the abstract or reviewed PDF page.");

        bool SameWork(AcademicSourceRecord item) => item.DedupKey == source.DedupKey
            || (item.IdentifierKind == source.IdentifierKind && !string.IsNullOrWhiteSpace(source.IdentifierValue)
                && string.Equals(item.IdentifierValue, source.IdentifierValue, StringComparison.OrdinalIgnoreCase))
            || (item.ReviewedPdf is not null && item.ReviewedPdf.FileId == source.ReviewedPdf?.FileId);
        var known = state.Sources.Concat(state.ManuscriptSources.Select(item => item.Source)).ToArray();
        var matches = known.Where(SameWork).ToArray();
        if (matches.Any(item => item.IsRetracted || item.NeedsEditorialReview))
            return AcademicProjectServiceResult.Invalid("This work requires an editorial status review.");
        var ids = matches.Select(item => item.SourceId).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length > 1 || known.Any(item => item.SourceId == source.SourceId && !SameWork(item)))
            return Conflict("ACADEMIC_SOURCE_ID_CONFLICT", "This record conflicts with a different saved source.");
        if (matches.Any(item => item.IdentifierKind == source.IdentifierKind && item.IdentifierValue is not null &&
            source.IdentifierValue is not null && !string.Equals(item.IdentifierValue, source.IdentifierValue, StringComparison.OrdinalIgnoreCase)))
            return AcademicProjectServiceResult.Invalid("The source identifier conflicts with the saved edition.");
        if (ids.Length == 1)
        {
            var identity = matches[0];
            source = source.ReviewedPdf is null ? source with { SourceId = identity.SourceId } : identity with
            {
                AccessLevel = source.AccessLevel, ReviewedPdf = source.ReviewedPdf, AccessNote = source.AccessNote,
            };
        }

        if (AcademicScreenStageHandler.ExclusionReason(state, source) is { } savedExclusion)
            return AcademicProjectServiceResult.Invalid(savedExclusion);

        var evidence = AcademicManuscripts.ReviewedPassages(state).Where(row => row.Source.SourceId == source.SourceId).ToArray();
        if (evidence.Any(row => row.Evidence.Locator == locator && row.Evidence.Content == text))
            return new() { Status = AcademicProjectServiceStatus.Ok, Snapshot = state };
        if (evidence.Length >= state.Request.MaxEvidencePerSource)
            return Conflict("ACADEMIC_MANUSCRIPT_PASSAGE_LIMIT", "This source has reached the project's limit for reviewed passages per work.");
        var extraIds = state.ManuscriptSources.Select(entry => entry.Source.SourceId).ToHashSet(StringComparer.Ordinal);
        if (!extraIds.Contains(source.SourceId) && !state.Sources.Any(item => item.SourceId == source.SourceId) &&
            extraIds.Count(id => state.FindSource(id) is null) >= state.Request.MaxDiscoverySources)
            return Conflict("ACADEMIC_SOURCE_LIMIT", "The project has reached its limit for additional manuscript sources.");

        var previous = state.Revision;
        state.RestrictToCreator |= source.ReviewedPdf is not null;
        state.ManuscriptSources.Add(new(source with { UserProvided = true }, new AcademicEvidenceItem
        {
            EvidenceId = $"M{Guid.NewGuid():N}", SourceId = source.SourceId, Content = text, Locator = locator,
            Topic = source.Title, Verbatim = true,
        }));
        state.Revision++;
        state.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
        var result = await store.TryCommitManuscriptAsync(state, previous, userId, cancellationToken);
        return result.Status == AcademicCommitStatus.Committed ? new() { Status = AcademicProjectServiceStatus.Ok, Snapshot = state }
            : Conflict("ACADEMIC_SOURCE_REVIEW_CONFLICT", "The project or your access changed. Reopen it before adding a source.");
    }
}
