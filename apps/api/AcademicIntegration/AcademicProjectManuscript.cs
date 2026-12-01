using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.AcademicExport;
using Taslim.Api.AcademicIntegration.Persistence;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Controllers;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicSaveChapterRequest(long? ExpectedRevision, string? Text);
public sealed record AcademicTargetRequest(long? ExpectedRevision, int TargetWords);
public sealed record AcademicManuscriptExportRequest(long? ExpectedRevision, string? Format, string? ConfigurationId, string? AiDisclosureText);

public sealed partial class AcademicProjectsController
{
    [HttpGet("api/academic-projects/{projectId:guid}/manuscript")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetManuscript(Guid projectId, CancellationToken cancellationToken)
    {
        var (state, failure) = await LoadManuscriptAsync(projectId, cancellationToken);
        return failure ?? Ok(AcademicManuscripts.Read(state!));
    }

    [HttpPut("api/academic-projects/{projectId:guid}/manuscript/chapters/{chapterId}")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Generation)]
    public async Task<IActionResult> SaveManuscriptChapter(Guid projectId, string chapterId, AcademicSaveChapterRequest request,
        [FromServices] EfAcademicWorkflowStateStore store, CancellationToken cancellationToken)
    {
        var (state, failure) = await LoadManuscriptAsync(projectId, cancellationToken);
        if (failure is not null) return failure;
        if (CheckRevision(state!, request.ExpectedRevision) is { } invalid) return invalid;
        var manuscript = AcademicManuscripts.Read(state!);
        var chapter = manuscript.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        if (chapter is null) return ApiResults.Error(this, 404, "ACADEMIC_CHAPTER_NOT_FOUND", "Chapter not found.");
        if (request.Text is null) return ApiResults.Validation(this, "The chapter text is required.");
        // A later screening round may temporarily withdraw a cited source. Keep those markers
        // editable in their saved chapter. Export still requires every source to be reviewed now.
        var allowedIds = manuscript.Sources.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        allowedIds.UnionWith(AcademicManuscripts.CitationToken().Matches(chapter.Text).Select(match => match.Groups[1].Value));
        if (AcademicManuscripts.ValidateText(request.Text, allowedIds) is { } error)
            return ApiResults.Validation(this, error);
        if (manuscript.Chapters.Sum(ch => ch.Text.Length) - chapter.Text.Length + request.Text.Length > AcademicManuscripts.MaximumManuscriptCharacters)
            return ApiResults.Validation(this, "The manuscript exceeds the character limit.");
        if (chapter.Text == request.Text) return Ok(manuscript);
        var chapters = manuscript.Chapters.Select(ch => new AcademicManuscriptChapter(ch.Id, ch.Heading,
            ch.Id == chapterId ? request.Text : ch.Text)).ToArray();
        return await SaveManuscriptAsync(state!, new(manuscript.TargetWords, chapters), store, cancellationToken);
    }

    [HttpPost("api/academic-projects/{projectId:guid}/manuscript/target")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Generation)]
    public async Task<IActionResult> SetManuscriptTarget(Guid projectId, AcademicTargetRequest request,
        [FromServices] EfAcademicWorkflowStateStore store, CancellationToken cancellationToken)
    {
        var (state, failure) = await LoadManuscriptAsync(projectId, cancellationToken);
        if (failure is not null) return failure;
        if (CheckRevision(state!, request.ExpectedRevision) is { } invalid) return invalid;
        if (request.TargetWords is < 1 or > AcademicManuscripts.MaximumTargetWords)
            return ApiResults.Validation(this, "Choose a writing target between 1 and 100,000 words.");
        var manuscript = AcademicManuscripts.Read(state!);
        if (manuscript.TargetWords == request.TargetWords) return Ok(manuscript);
        var chapters = manuscript.Chapters.Select(ch => new AcademicManuscriptChapter(ch.Id, ch.Heading, ch.Text)).ToArray();
        return await SaveManuscriptAsync(state!, new(request.TargetWords, chapters), store, cancellationToken);
    }

    [HttpPost("api/academic-projects/{projectId:guid}/manuscript/export")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.ExpensiveAi)]
    public async Task<IActionResult> ExportManuscript(Guid projectId, AcademicManuscriptExportRequest request, CancellationToken cancellationToken)
    {
        var (state, failure) = await LoadManuscriptAsync(projectId, cancellationToken);
        if (failure is not null) return failure;
        if (CheckRevision(state!, request.ExpectedRevision) is { } invalid) return invalid;
        var defaultTemplate = state!.Request.Language.Split('-', '_')[0].ToLowerInvariant() switch
        {
            "ar" => "arabic-dissertation-ar.naskh.band.indic.outside",
            "ku" or "ckb" => "kurdish-thesis-ckb.naskh.latin.150",
            _ => "classic-thesis.times.150.classic.center",
        };
        var export = new AcademicExportRequest(request.ConfigurationId ?? defaultTemplate, request.Format ?? "", null, null, request.AiDisclosureText);
        var invalidFormat = AcademicExportController.ValidateRequest(this, export, out var config, out var format);
        if (invalidFormat is not null) return invalidFormat;
        try
        {
            var report = AcademicManuscripts.Export(state, AcademicManuscripts.Read(state));
            return AcademicExportController.RenderSavedReport(this, export, config!, format, report);
        }
        catch (AcademicSavedReportException exception)
        {
            return ApiResults.Error(this, 409, exception.Code, exception.Message);
        }
    }

    private async Task<(AcademicWorkflowSnapshot? State, IActionResult? Failure)> LoadManuscriptAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var (state, failure) = await FencedLoadAsync(projectId, cancellationToken);
        if (failure is not null) return (null, failure);
        if (AcademicWorkflowReport.OwnerUserId(state!) != GetUserId())
            return (null, ApiResults.Error(this, 404, "PROJECT_NOT_FOUND", "Project not found."));
        return (state, null);
    }

    private IActionResult? CheckRevision(AcademicWorkflowSnapshot state, long? expected) =>
        expected is null or < 0 ? ApiResults.Validation(this, "The saved revision is required.") :
        state.Revision == expected ? null : ManuscriptConflict();

    private IActionResult ManuscriptConflict() => ApiResults.Error(this, 409, "ACADEMIC_MANUSCRIPT_CONFLICT",
        "The project changed. Reload the saved version before applying your edit.");

    private async Task<IActionResult> SaveManuscriptAsync(AcademicWorkflowSnapshot state, AcademicManuscriptState manuscript,
        EfAcademicWorkflowStateStore store, CancellationToken cancellationToken)
    {
        var previous = state.Revision;
        state.Manuscript = manuscript;
        state.Revision++;
        state.UpdatedAtUtc = DateTime.UtcNow;
        var result = await store.TryCommitManuscriptAsync(state, previous, GetUserId(), cancellationToken);
        return result.Status == AcademicCommitStatus.Committed ? Ok(AcademicManuscripts.Read(state)) : ManuscriptConflict();
    }
}
