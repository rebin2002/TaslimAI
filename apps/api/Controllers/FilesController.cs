using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api")]
public sealed class FilesController(
    TaslimDbContext db,
    WorkspaceAccessService access,
    FileProcessingService processing,
    ILogger<FilesController> logger) : ControllerBase
{
    [HttpPost("workspaces/{workspaceId:guid}/files")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Upload)]
    public async Task<IActionResult> Upload(Guid workspaceId, [FromForm] IFormFile? file, [FromForm] Guid? projectId, [FromForm] Guid? conversationId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (file is null) return ApiResults.Validation(this, "Choose a file to upload.");
        if (!await access.IsMemberAsync(userId, workspaceId, cancellationToken)) return Forbid();
        if (!await ValidateScopeAsync(workspaceId, userId, projectId, conversationId, cancellationToken)) return ApiResults.Error(this, StatusCodes.Status404NotFound, "FILE_SCOPE_NOT_FOUND", "The selected project or conversation was not found.");

        try
        {
            var stored = await processing.UploadAsync(workspaceId, userId, projectId, conversationId, file, cancellationToken);
            return CreatedAtAction(nameof(Get), new { fileId = stored.Id }, FileDtoMapper.ToStoredFileDto(stored));
        }
        catch (PdfExtractionBusyException)
        {
            Response.Headers.RetryAfter = "1";
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "PDF_EXTRACTION_BUSY",
                "PDF processing is busy. Please try uploading this file again shortly.");
        }
        catch (FileUploadValidationException exception)
        {
            return ApiResults.Validation(this, exception.Message);
        }
        catch (FileStorageUnavailableException)
        {
            logger.LogWarning("File upload rejected because persistent storage is not configured. WorkspaceId={WorkspaceId}", workspaceId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "FILE_STORAGE_UNAVAILABLE", "File storage is not configured yet.");
        }
        catch (FileStorageOperationException)
        {
            logger.LogWarning("File upload failed because the configured storage provider rejected the operation. WorkspaceId={WorkspaceId}", workspaceId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "FILE_STORAGE_OPERATION_FAILED", "We couldn't store this file. Please try again.");
        }
    }

    [HttpGet("workspaces/{workspaceId:guid}/files")]
    public async Task<IActionResult> List(
        Guid workspaceId,
        [FromQuery] Guid? projectId,
        [FromQuery] Guid? conversationId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = ApiPagination.MaxPageSize,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (!await access.IsMemberAsync(userId, workspaceId, cancellationToken)) return Forbid();
        page = ApiPagination.NormalizePage(page);
        pageSize = ApiPagination.NormalizePageSize(pageSize);
        var fileQuery = db.StoredFiles.AsNoTracking()
            .Where(file => file.WorkspaceId == workspaceId && file.Status != StoredFileStatus.Deleted && (!conversationId.HasValue || file.ConversationId == conversationId))
            .Where(StoredFileVisibility.ForWorkspaceMember(userId))
            .Where(StoredFileVisibility.IsNotResearchReportOwnedByAnotherMember(userId));
        if (projectId.HasValue)
            fileQuery = fileQuery.Where(StoredFileVisibility.InProjectView(projectId.Value, userId));
        var files = await fileQuery
            .OrderByDescending(file => file.CreatedAt)
            .ThenByDescending(file => file.Id)
            .Skip(ApiPagination.GetOffset(page, pageSize))
            .Take(pageSize)
            .Select(file => FileDtoMapper.ToStoredFileDto(file))
            .ToListAsync(cancellationToken);
        return Ok(files);
    }

    [HttpGet("files/{fileId:guid}")]
    public async Task<IActionResult> Get(Guid fileId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var file = await db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(item => item.Id == fileId && item.Status != StoredFileStatus.Deleted, cancellationToken);
        if (file is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "FILE_NOT_FOUND", "File not found.");
        if (!await CanAccessAsync(file, userId, cancellationToken)) return Forbid();
        return Ok(FileDtoMapper.ToStoredFileDto(file));
    }

    [HttpDelete("files/{fileId:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid fileId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var file = await db.StoredFiles.FirstOrDefaultAsync(item => item.Id == fileId && item.Status != StoredFileStatus.Deleted, cancellationToken);
        if (file is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "FILE_NOT_FOUND", "File not found.");
        if (!await CanAccessAsync(file, userId, cancellationToken)) return Forbid();
        try
        {
            await processing.DeleteAsync(file, cancellationToken);
            return NoContent();
        }
        catch (FileStorageUnavailableException)
        {
            logger.LogWarning("File deletion rejected because persistent storage is unavailable. FileId={FileId}; WorkspaceId={WorkspaceId}", file.Id, file.WorkspaceId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "FILE_STORAGE_UNAVAILABLE", "The file could not be deleted because storage is unavailable.");
        }
        catch (FileStorageOperationException)
        {
            logger.LogWarning("File deletion failed because the configured storage provider rejected the operation. FileId={FileId}; WorkspaceId={WorkspaceId}", file.Id, file.WorkspaceId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "FILE_STORAGE_OPERATION_FAILED", "We couldn't delete this file. Please try again.");
        }
    }

    private async Task<bool> ValidateScopeAsync(Guid workspaceId, Guid userId, Guid? projectId, Guid? conversationId, CancellationToken cancellationToken)
    {
        if (projectId is not null && !await db.Projects.AnyAsync(project => project.Id == projectId && project.WorkspaceId == workspaceId, cancellationToken)) return false;
        if (conversationId is not null && !await db.Conversations.AnyAsync(conversation => conversation.Id == conversationId && conversation.WorkspaceId == workspaceId && conversation.UserId == userId, cancellationToken)) return false;
        if (projectId is not null && conversationId is not null && !await db.Conversations.AnyAsync(conversation => conversation.Id == conversationId && conversation.ProjectId == projectId, cancellationToken)) return false;
        return true;
    }

    private async Task<bool> CanAccessAsync(StoredFile file, Guid userId, CancellationToken cancellationToken)
    {
        if (!await access.IsMemberAsync(userId, file.WorkspaceId, cancellationToken)) return false;
        return await db.StoredFiles.AsNoTracking()
            .Where(item => item.Id == file.Id)
            .Where(StoredFileVisibility.ForWorkspaceMember(userId))
            .Where(StoredFileVisibility.IsNotResearchReportOwnedByAnotherMember(userId))
            .AnyAsync(cancellationToken);
    }

    private bool TryGetUserId(out Guid userId) =>
        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out userId)
        && userId != Guid.Empty;
}
