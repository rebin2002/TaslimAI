using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicReopenSourceReviewRequest(long? ExpectedRevision, string? RemoveSourceId = null);

public sealed partial class AcademicProjectsController
{
    [HttpPost("api/academic-projects/{projectId:guid}/sources/review")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Generation)]
    public async Task<IActionResult> ReopenSourceReview(Guid projectId, AcademicReopenSourceReviewRequest request,
        CancellationToken cancellationToken)
    {
        var (snapshot, failure) = await LoadSourceReviewAsync(projectId, request.ExpectedRevision, cancellationToken);
        if (failure is not null) return failure;
        if (request.RemoveSourceId is { } id && (string.IsNullOrWhiteSpace(id) || id.Length > 200))
            return ApiResults.Validation(this, "Choose a source in this project to remove.");
        return await CommitSourceReviewAsync(snapshot!, null, cancellationToken, request.RemoveSourceId);
    }

    private async Task<(AcademicWorkflowSnapshot? Snapshot, IActionResult? Failure)> LoadSourceReviewAsync(
        Guid projectId, long? expectedRevision, CancellationToken cancellationToken, bool forManuscript = false)
    {
        var (snapshot, failure) = await FencedLoadAsync(projectId, cancellationToken);
        if (failure is not null) return (null, failure);
        if (AcademicWorkflowReport.OwnerUserId(snapshot!) != GetUserId())
            return (null, ApiResults.Error(this, 404, "PROJECT_NOT_FOUND", "Project not found."));
        if (expectedRevision is null or < 0)
            return (null, ApiResults.Validation(this, "The saved project's current revision is required."));
        if (snapshot!.Revision != expectedRevision)
            return (null, ApiResults.Error(this, 409, "ACADEMIC_SOURCE_REVIEW_CONFLICT", "This project changed. Reopen it and review the current source selection."));
        if (forManuscript && !AcademicWorkflowReport.HasVerifiedReport(snapshot))
            return (null, ApiResults.Error(this, 409, "ACADEMIC_SOURCE_REVIEW_UNAVAILABLE", "Use the active project source review until the report has been saved."));
        if (!forManuscript && !service.CanEditSources(snapshot, GetUserId()))
            return (null, ApiResults.Error(this, 409, "ACADEMIC_SOURCE_REVIEW_UNAVAILABLE", "Sources can be edited after approved discovery and before the report is saved."));
        return (snapshot, null);
    }

    private async Task<IActionResult> CommitSourceReviewAsync(AcademicWorkflowSnapshot snapshot, AcademicSourceRecord? source,
        CancellationToken cancellationToken, string? removeSourceId = null)
    {
        var outcome = await service.ReviewSourcesAsync(snapshot, source, GetUserId(), cancellationToken, removeSourceId);
        return outcome.Status switch
        {
            AcademicProjectServiceStatus.Validation => ApiResults.Error(this, 400, outcome.Code, outcome.Detail),
            AcademicProjectServiceStatus.NotFound => ApiResults.Error(this, 404, "PROJECT_NOT_FOUND", "Project not found."),
            AcademicProjectServiceStatus.Conflict => ApiResults.Error(this, 409, outcome.Code, outcome.Detail),
            _ => await ProjectResultAsync(outcome, cancellationToken),
        };
    }
}

public sealed partial class AcademicProjectsService
{
    internal bool CanEditSources(AcademicWorkflowSnapshot state, Guid userId) =>
        stageHandlers.OfType<IAcademicSourceReviewHandler>().Any() && AcademicWorkflowReport.OwnerUserId(state) == userId &&
        state.Plan is not null && state.ReportJobId is null && state.ActiveAttempt is null &&
        !state.Stages.Any(s => s.State == AcademicStageState.Running) &&
        state.Approvals.Any(a => a.Kind == AcademicApprovalKind.Plan && a.Decision == AcademicApprovalDecision.Approved &&
            a.CheckpointRevision == state.Stage(AcademicStage.Plan).OutputCheckpointRevision) &&
        ((state.State == AcademicProjectState.AwaitingApproval && state.PendingApproval is { Kind: not AcademicApprovalKind.Plan }) ||
         (state.State is AcademicProjectState.Running or AcademicProjectState.Failed && state.Stages.Any(s =>
             s.Stage >= AcademicStage.Discover && s.State == AcademicStageState.Failed)));

    internal async Task<AcademicProjectServiceResult> ReviewSourcesAsync(AcademicWorkflowSnapshot loaded, AcademicSourceRecord? source,
        Guid userId, CancellationToken cancellationToken, string? removeSourceId = null)
    {
        if (!CanEditSources(loaded, userId)) return Conflict("ACADEMIC_SOURCE_REVIEW_UNAVAILABLE", "Source editing is unavailable for this checkpoint.");
        var state = loaded.Clone();
        if (removeSourceId is not null)
        {
            if (state.PendingApproval?.Kind != AcademicApprovalKind.SourceLibrary || source is not null)
                return Conflict("ACADEMIC_SOURCE_REVIEW_UNAVAILABLE", "Reopen source selection before removing a work.");
            var removed = state.FindSource(removeSourceId);
            if (removed is null) return AcademicProjectServiceResult.Invalid("Choose a source in this project to remove.");
            state.RestrictToCreator |= removed.ReviewedPdf is not null;
            state.Sources.Remove(removed);
        }
        else if (source is not null)
        {
            var index = state.Sources.FindIndex(s => s.DedupKey == source.DedupKey ||
                (s.IdentifierValue is not null && s.IdentifierKind == source.IdentifierKind &&
                 string.Equals(s.IdentifierValue, source.IdentifierValue, StringComparison.OrdinalIgnoreCase)) ||
                (s.ReviewedPdf is not null && s.ReviewedPdf.FileId == source.ReviewedPdf?.FileId));
            if (index < 0)
            {
                if (state.FindSource(source.SourceId) is not null)
                    return Conflict("ACADEMIC_SOURCE_ID_CONFLICT", "This source conflicts with another entry in this project.");
                if (state.Sources.Count >= state.Request.MaxDiscoverySources)
                    return Conflict("ACADEMIC_SOURCE_LIMIT", "This project has reached its source limit. Remove a work from source selection to make room.");
                state.Sources.Add(source with { UserProvided = true });
            }
            else
            {
                var saved = state.Sources[index];
                // A second passage is not a replacement for an already reviewed PDF. Keep the first
                // excerpt and its file/page association unless an explicit replacement is supported.
                if (saved.ReviewedPdf is not null && source.ReviewedPdf is not null && saved.ReviewedPdf != source.ReviewedPdf)
                    return Conflict("ACADEMIC_PDF_ALREADY_REVIEWED", "This work already has a reviewed PDF passage.");
                // Trusted catalogue warnings survive an attached PDF, and new alerts override eligibility.
                // Keep the publisher byline when a PDF supplies only a partial or unstructured list.
                // An explicit, complete PDF byline can resolve an older catalog's ambiguous display strings.
                var useNewByline = source.AuthorByline is { Count: > 0 } byline &&
                    (source.ReviewedPdf is null || saved.AuthorByline is null && byline.Count >= saved.Authors.Count) &&
                    (saved.AuthorByline is null || !byline.SequenceEqual(saved.AuthorByline));
                var addsAbstract = string.IsNullOrWhiteSpace(saved.AbstractText) && !string.IsNullOrWhiteSpace(source.AbstractText);
                var addsWarning = (source.IsRetracted && !saved.IsRetracted) || (source.NeedsEditorialReview && !saved.NeedsEditorialReview);
                var additionalNotices = source.RegistryNotices.Except(saved.RegistryNotices).ToArray();
                var updateStatus = addsWarning || additionalNotices.Length > 0;
                var useIncomingNote = source.ReviewedPdf is not null ||
                    (saved.ReviewedPdf is null && (addsAbstract || updateStatus || saved.AccessNote is null));
                var revised = saved with
                {
                    UserProvided = true,
                    AuthorByline = useNewByline ? source.AuthorByline : saved.AuthorByline,
                    Authors = useNewByline || saved.Authors.Count == 0 ? source.Authors : saved.Authors,
                    ReviewedPdf = saved.ReviewedPdf ?? source.ReviewedPdf,
                    AccessLevel = saved.AccessLevel >= source.AccessLevel ? saved.AccessLevel : source.AccessLevel,
                    AbstractText = addsAbstract ? source.AbstractText : saved.AbstractText,
                    AccessNote = useIncomingNote ? source.AccessNote ?? saved.AccessNote : saved.AccessNote,
                    Url = saved.Url ?? source.Url,
                    IdentifierKind = saved.IdentifierKind ?? source.IdentifierKind,
                    IdentifierValue = saved.IdentifierValue ?? source.IdentifierValue,
                    IsRetracted = saved.IsRetracted || source.IsRetracted,
                    NeedsEditorialReview = saved.NeedsEditorialReview || source.NeedsEditorialReview,
                    RegistryNotices = additionalNotices.Length == 0 ? saved.RegistryNotices : [.. saved.RegistryNotices, .. additionalNotices],
                    RegistryCheckedAtUtc = updateStatus ? source.RegistryCheckedAtUtc ?? saved.RegistryCheckedAtUtc
                        : saved.RegistryCheckedAtUtc ?? source.RegistryCheckedAtUtc,
                };
                if (revised == saved && loaded.PendingApproval?.Kind == AcademicApprovalKind.SourceLibrary)
                    return new() { Status = AcademicProjectServiceStatus.Ok, Snapshot = loaded, Code = "ACADEMIC_SOURCE_ALREADY_PRESENT" };
                state.Sources[index] = revised;
            }
        }
        else if (state.PendingApproval?.Kind == AcademicApprovalKind.SourceLibrary)
            return new() { Status = AcademicProjectServiceStatus.Ok, Snapshot = loaded, Code = "ACADEMIC_SOURCE_REVIEW_CURRENT" };
        if (state.Sources.Count == 0 && removeSourceId is null)
            return Conflict("ACADEMIC_NO_SOURCES", "Add a source before reopening the selection.");

        // Preserve the old approvals and metered discovery attempts for audit. Rebuilding the
        // dependent artifacts requires a new source decision and fresh downstream fingerprints.
        AcademicWorkflowOrchestrator.InvalidateFromStage(state, AcademicStage.Screen, null);
        state.WritingEdits = null;
        state.LastWritingPreviewToken = null;
        state.SourceReviewRevision = state.Revision + 1;
        var now = clock.GetUtcNow().UtcDateTime;
        var discover = state.Stage(AcademicStage.Discover);
        if (discover.State == AcademicStageState.Failed)
        {
            state.DiscoveryPartial = true;
            discover.State = AcademicStageState.Completed;
            discover.CompletedAtUtc = now;
            discover.OutputCheckpointRevision = state.SourceReviewRevision;
            discover.LastErrorCode = null;
            discover.LastErrorDetail = null;
        }

        var screen = stageHandlers.OfType<IAcademicSourceReviewHandler>().Single();
        var screening = await screen.ExecuteAsync(new AcademicStageContext
        {
            Snapshot = state, Stage = AcademicStage.Screen, Attempt = 1, IdempotencyKey = $"source-review:{state.SourceReviewRevision}",
        }, cancellationToken);
        if (screening.Output?.Screening is not { } decisions)
            return Conflict("ACADEMIC_SCREEN_UNAVAILABLE", "The updated sources could not be screened.");
        state.Screening = decisions.ToList();
        state.Revision++;
        state.UpdatedAtUtc = now;
        if (state.Sources.Count > 0)
        {
            var screenRecord = state.Stage(AcademicStage.Screen);
            screenRecord.State = AcademicStageState.Completed;
            screenRecord.CompletedAtUtc = now;
            screenRecord.OutputCheckpointRevision = state.Revision;
        }
        var problem = AcademicIntegrityGuard.BlockingIssues(state).FirstOrDefault();
        if (problem is not null) return AcademicProjectServiceResult.Invalid(problem.Detail);
        state.PendingApproval = new AcademicPendingApproval
        {
            Kind = AcademicApprovalKind.SourceLibrary, Stage = AcademicStage.Screen, CheckpointRevision = state.Revision,
            ApprovalKey = AcademicWorkflowSerialization.BuildApprovalKey(state.ProjectId, AcademicApprovalKind.SourceLibrary, state.Revision),
            RequestedAtUtc = now, ReviewerPrompts = AcademicWorkflowOrchestrator.ReviewerPromptsFor(AcademicApprovalKind.SourceLibrary),
            RequiresSourceSelection = true,
        };
        state.State = AcademicProjectState.AwaitingApproval;
        state.StateCode = null;
        state.StateDetail = null;
        var committed = await store.TryCommitSourceReviewAsync(state, loaded.Revision, userId, cancellationToken, removeSourceId);
        if (committed.Status != AcademicCommitStatus.Committed)
            return Conflict("ACADEMIC_SOURCE_REVIEW_CONFLICT", "The project or your access changed. Reopen it before editing sources.");
        await ProjectEvidenceAsync(state, cancellationToken);
        return new() { Status = AcademicProjectServiceStatus.Ok, Snapshot = state, Code = "ACADEMIC_SOURCES_FOR_REVIEW" };
    }

    private static AcademicProjectServiceResult Conflict(string code, string detail) =>
        new() { Status = AcademicProjectServiceStatus.Conflict, Code = code, Detail = detail };
}
