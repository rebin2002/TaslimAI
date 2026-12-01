using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.AcademicIntegration.Persistence;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicWritingPreview(Guid ProjectId, Guid ReportJobId, long Revision, string PreviewToken,
    string Mode, IReadOnlyList<AcademicWritingChange> Changes);
public sealed record AcademicWritingRequest(string? Mode, long? ExpectedRevision, string? PreviewToken);

public sealed partial class AcademicProjectsController
{
    [HttpGet("api/academic-projects/{projectId:guid}/writing")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> PreviewWriting(Guid projectId, CancellationToken cancellationToken)
    {
        var (snapshot, current, failure) = await LoadWritingAsync(projectId, cancellationToken);
        return failure ?? Ok(WritingPreview(snapshot!, current!));
    }

    [HttpPost("api/academic-projects/{projectId:guid}/writing")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Generation)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> SelectWriting(Guid projectId, AcademicWritingRequest request, CancellationToken cancellationToken)
    {
        var (snapshot, current, failure) = await LoadWritingAsync(projectId, cancellationToken);
        if (failure is not null) return failure;
        if (request.Mode is not ("original" or "humanized") || request.ExpectedRevision is null or < 0 ||
            request.PreviewToken is not { Length: 64 })
            return ApiResults.Error(this, 400, "ACADEMIC_WRITING_INVALID", "Choose a version from the current writing preview.");

        var state = snapshot!;
        var preview = WritingPreview(state, current!);
        if (request.ExpectedRevision != state.Revision || request.PreviewToken != preview.PreviewToken)
        {
            // A lost response may be retried with the exact token from the last successful write.
            if (request.ExpectedRevision == state.Revision - 1 && request.Mode == preview.Mode &&
                request.PreviewToken == state.LastWritingPreviewToken) return Ok(preview);
            return WritingConflict();
        }
        if (request.Mode == preview.Mode) return Ok(preview);
        if (request.Mode == "humanized" && preview.Changes.Count == 0)
            return ApiResults.Error(this, 409, "ACADEMIC_WRITING_NO_CHANGES", "This report has no eligible narration to revise.");

        var previousRevision = state.Revision;
        state.WritingEdits = request.Mode == "humanized"
            ? preview.Changes.ToDictionary(c => c.BlockId, c => c.HumanizedText, StringComparer.Ordinal) : null;
        var replacement = AcademicReportPayload.Serialize(state, AcademicWritingStyle.ActiveChapters(state), current);
        if (replacement.Length > AcademicReportPayload.MaximumCharacters)
            return ApiResults.Error(this, 409, "ACADEMIC_REPORT_TOO_LARGE", "This writing version exceeds the saved report size limit.");

        state.LastWritingPreviewToken = preview.PreviewToken;
        state.Revision++;
        state.UpdatedAtUtc = DateTime.UtcNow;
        var stateJson = AcademicWorkflowSerialization.Serialize(state);
        var userId = GetUserId();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var projectWrites = await db.Set<AcademicWorkflowProjectEntity>()
            .Where(p => p.ProjectId == projectId && p.WorkspaceId == state.WorkspaceId && p.Revision == previousRevision &&
                p.State == nameof(AcademicProjectState.Completed))
            .ExecuteUpdateAsync(values => values
                .SetProperty(p => p.SnapshotJson, stateJson)
                .SetProperty(p => p.UpdatedAtUtc, state.UpdatedAtUtc)
                .SetProperty(p => p.Revision, state.Revision)
                // Wording-only changes do not invalidate a current evidence projection.
                .SetProperty(p => p.EvidenceProjectedRevision, p => p.EvidenceProjectedRevision == previousRevision
                    ? state.Revision : p.EvidenceProjectedRevision), cancellationToken);
        if (projectWrites != 1) return WritingConflict();

        var concurrencyToken = Guid.NewGuid();
        var jobWrites = await OwnedWritingJob(state, userId)
            .Where(j => j.ResultJson == current)
            .ExecuteUpdateAsync(values => values.SetProperty(j => j.ResultJson, replacement)
                .SetProperty(j => j.ConcurrencyToken, concurrencyToken), cancellationToken);
        if (jobWrites != 1) return WritingConflict();

        db.Add(new AcademicWorkflowCheckpointEntity
        {
            Id = Guid.NewGuid(), ProjectId = projectId, WorkspaceId = state.WorkspaceId, Revision = state.Revision,
            CheckpointKey = $"writing:{projectId:N}:{state.Revision}", CommittedAtUtc = state.UpdatedAtUtc,
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Ok(WritingPreview(state, replacement));
    }

    private IActionResult WritingConflict() => ApiResults.Error(this, 409, "ACADEMIC_WRITING_CONFLICT",
        "The saved report has changed. Reopen the writing preview before choosing a version.");

    private async Task<(AcademicWorkflowSnapshot? Snapshot, string? Current, IActionResult? Failure)> LoadWritingAsync(
        Guid projectId, CancellationToken cancellationToken)
    {
        var (snapshot, failure) = await FencedLoadAsync(projectId, cancellationToken);
        if (failure is not null) return (null, null, failure);
        var state = snapshot!;
        var userId = GetUserId();
        if (AcademicWorkflowReport.OwnerUserId(state) != userId)
            return (null, null, ApiResults.Error(this, 404, "PROJECT_NOT_FOUND", "Project not found."));
        if (!AcademicWorkflowReport.HasVerifiedReport(state))
            return (null, null, ApiResults.Error(this, 409, "ACADEMIC_WRITING_UNAVAILABLE",
                "Writing revisions are available after the verified Academy report is saved."));
        var payload = await OwnedWritingJob(state, userId).AsNoTracking().Select(j => j.ResultJson)
            .SingleOrDefaultAsync(cancellationToken);
        if (payload is null)
            return (null, null, ApiResults.Error(this, 404, "PROJECT_NOT_FOUND", "Project not found."));
        if (payload.Length > AcademicReportPayload.MaximumCharacters ||
            !string.Equals(payload, AcademicReportPayload.Serialize(state, AcademicWritingStyle.ActiveChapters(state), payload), StringComparison.Ordinal))
            return (null, null, WritingConflict());
        return (state, payload, null);
    }

    private IQueryable<GenerationJob> OwnedWritingJob(AcademicWorkflowSnapshot state, Guid userId)
    {
        var requestId = $"academic-project:{state.ProjectId:N}";
        return db.Set<GenerationJob>().Where(j => j.Id == state.ReportJobId && j.WorkspaceId == state.WorkspaceId &&
            j.CreatedByUserId == userId && j.JobType == GenerationJobTypes.ResearchGenerate &&
            j.Status == GenerationJobStatus.Succeeded && j.RequestId == requestId &&
            db.Set<WorkspaceMember>().Any(m => m.WorkspaceId == j.WorkspaceId && m.UserId == userId && !m.Workspace.IsArchived));
    }

    private static AcademicWritingPreview WritingPreview(AcademicWorkflowSnapshot state, string payload)
    {
        var changes = AcademicWritingStyle.Rewrite(state);
        // Hash only server-held material. The client chooses a version, never the new text.
        var content = JsonSerializer.SerializeToUtf8Bytes(new { state.ProjectId, state.ReportJobId, state.Revision,
            payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))), changes });
        var token = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        return new(state.ProjectId, state.ReportJobId!.Value, state.Revision, token, AcademicWritingStyle.Mode(state), changes);
    }
}
