using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicProjectRevisionRequest(Guid RequestKey, long? ExpectedRevision, string? Deliverable = null,
    string? PlannedMethods = null, string? ResearchRationale = null);

public sealed partial class AcademicProjectsController
{
    [HttpPost("api/academic-projects/{projectId:guid}/revision")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Generation)]
    public async Task<IActionResult> StartRevision(Guid projectId, AcademicProjectRevisionRequest request,
        CancellationToken cancellationToken)
    {
        var (original, failure) = await FencedLoadAsync(projectId, cancellationToken);
        if (failure is not null) return failure;
        if (request.RequestKey == Guid.Empty || request.ExpectedRevision is null or < 0)
            return ApiResults.Validation(this, "Supply a revision request key and the saved report's current revision.");
        if (request.ExpectedRevision != original!.Revision)
            return ApiResults.Error(this, 409, "ACADEMIC_REVISION_CONFLICT", "The report changed. Reopen it before starting a revision.");
        if (!TryReadDeliverable(request.Deliverable, out var deliverable))
            return ApiResults.Validation(this, "Choose a dissertation, research proposal, or evidence review.");
        var outcome = await service.StartRevisionAsync(original, request.RequestKey, GetUserId(), cancellationToken,
            deliverable, request.PlannedMethods, request.ResearchRationale);
        return outcome.Status switch
        {
            AcademicProjectServiceStatus.Validation => ApiResults.Error(this, 400, outcome.Code, outcome.Detail),
            AcademicProjectServiceStatus.Conflict => ApiResults.Error(this, 409, outcome.Code, outcome.Detail),
            AcademicProjectServiceStatus.NotFound => ApiResults.Error(this, 404, outcome.Code, "Project not found."),
            _ => await ProjectResultAsync(outcome, cancellationToken),
        };
    }
}
