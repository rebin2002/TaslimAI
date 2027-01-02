using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/assets")]
public sealed class AssetsController(
    IAssetService assets,
    IFileStorageService storage,
    ILogger<AssetsController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] Guid workspaceId,
        [FromQuery] Guid? projectId,
        [FromQuery] string? assetType,
        [FromQuery] AssetStatus? status,
        [FromQuery] string? search,
        [FromQuery] string? sort,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 24,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var result = await assets.ListAsync(userId, new AssetFilter(workspaceId, projectId, assetType, status, search, sort, page, pageSize), cancellationToken);
            return result is null ? Forbid() : Ok(result);
        }
        catch (AssetValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message);
        }
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var asset = await assets.GetAsync(userId, id, cancellationToken);
        return asset is null
            ? ApiResults.Error(this, StatusCodes.Status404NotFound, "ASSET_NOT_FOUND", "Asset not found.")
            : Ok(AssetContractMapper.ToDto(asset, userId));
    }

    [HttpPatch("{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateAssetRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var asset = await assets.UpdateAsync(userId, id, request, cancellationToken);
            return asset is null
                ? ApiResults.Error(this, StatusCodes.Status404NotFound, "ASSET_NOT_FOUND", "Asset not found.")
                : Ok(AssetContractMapper.ToDto(asset, userId));
        }
        catch (AssetValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message);
        }
    }

    [HttpPost("{id:guid}/archive")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Archive(Guid id, CancellationToken cancellationToken) => SetStatus(id, true, cancellationToken);

    [HttpPost("{id:guid}/restore")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Restore(Guid id, CancellationToken cancellationToken) => SetStatus(id, false, cancellationToken);

    [HttpGet("{id:guid}/download")]
    public async Task<IActionResult> Download(Guid id, [FromQuery] bool inline = false, CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        AssetDownload? download;
        try
        {
            download = await assets.GetDownloadAsync(userId, id, cancellationToken: cancellationToken);
        }
        catch (AssetValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status409Conflict, exception.Code, exception.Message);
        }
        if (download is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "ASSET_NOT_FOUND", "Asset not found.");

        return await StreamDownloadAsync(download, inline, cancellationToken);
    }

    [HttpGet("{id:guid}/representations/{representationId:guid}/download")]
    public async Task<IActionResult> DownloadRepresentation(Guid id, Guid representationId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        AssetDownload? download;
        try
        {
            download = await assets.GetDownloadAsync(userId, id, representationId, cancellationToken);
        }
        catch (AssetValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status409Conflict, exception.Code, exception.Message);
        }
        if (download is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "ASSET_NOT_FOUND", "Asset not found.");
        return await StreamDownloadAsync(download, false, cancellationToken);
    }

    private async Task<IActionResult> StreamDownloadAsync(AssetDownload download, bool inline, CancellationToken cancellationToken)
    {
        // Private asset bytes, and the Content-Disposition carrying the owner's original file
        // name, are served from a workspace- and user-independent URL under cookie
        // authentication. The endpoint claims its own cache fence here instead of inheriting
        // one from the authentication pipeline, so the privacy property cannot be lost by an
        // unrelated change to cookie re-issue behaviour.
        AssetDownloadResponsePolicy.ApplyPrivateNoStore(Response);
        try
        {
            if (inline && storage is S3CompatibleFileStorageService { SupportsByteRanges: true } objects
                && (download.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                    || download.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)))
            {
                var length = download.StoredFile.SizeBytes;
                Response.Headers.AcceptRanges = "bytes";
                if (!Request.Headers.ContainsKey("If-Range")
                    && System.Net.Http.Headers.RangeHeaderValue.TryParse(Request.Headers.Range.ToString(), out var range)
                    && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) && range.Ranges.Count == 1)
                {
                    var part = range.Ranges.Single();
                    long start = part.From ?? Math.Max(0, length - part.To.GetValueOrDefault());
                    long end = part.From.HasValue ? Math.Min(part.To ?? length - 1, length - 1) : length - 1;
                    if (start >= length || end < start)
                    {
                        Response.Headers.ContentRange = $"bytes */{length}";
                        return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
                    }
                    var slice = await objects.OpenRangeAsync(download.StoredFile.StorageKey, start, end, cancellationToken);
                    if (slice is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "ASSET_FILE_NOT_FOUND", "The asset file could not be found.");
                    Response.StatusCode = StatusCodes.Status206PartialContent;
                    Response.Headers.ContentRange = $"bytes {start}-{end}/{length}";
                    Response.ContentLength = end - start + 1;
                    return File(slice, download.ContentType);
                }
            }
            var stream = await storage.OpenReadAsync(download.StoredFile.StorageKey, cancellationToken);
            if (stream is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "ASSET_FILE_NOT_FOUND", "The asset file could not be found.");
            if (inline && (download.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || download.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                || download.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)))
                return File(stream, download.ContentType, enableRangeProcessing: true);
            return File(stream, download.ContentType, download.FileName, enableRangeProcessing: true);
        }
        catch (FileStorageUnavailableException)
        {
            logger.LogWarning("Asset download rejected because private storage is unavailable. AssetId={AssetId}; WorkspaceId={WorkspaceId}", download.Asset.Id, download.Asset.WorkspaceId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "FILE_STORAGE_UNAVAILABLE", "Asset storage is not available right now.");
        }
        catch (FileStorageOperationException)
        {
            logger.LogWarning("Asset download failed because the configured private storage provider rejected the operation. AssetId={AssetId}; WorkspaceId={WorkspaceId}", download.Asset.Id, download.Asset.WorkspaceId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "FILE_STORAGE_OPERATION_FAILED", "We couldn't open this asset. Please try again.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning("Asset download failed because the local private storage operation could not open the file. AssetId={AssetId}; WorkspaceId={WorkspaceId}", download.Asset.Id, download.Asset.WorkspaceId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "FILE_STORAGE_OPERATION_FAILED", "We couldn't open this asset. Please try again.");
        }
    }

    private async Task<IActionResult> SetStatus(Guid id, bool archive, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var asset = archive
            ? await assets.ArchiveAsync(userId, id, cancellationToken)
            : await assets.RestoreAsync(userId, id, cancellationToken);
        return asset is null
            ? ApiResults.Error(this, StatusCodes.Status404NotFound, "ASSET_NOT_FOUND", "Asset not found.")
            : Ok(AssetContractMapper.ToDto(asset, userId));
    }

    private bool TryGetUserId(out Guid userId) =>
        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out userId)
        && userId != Guid.Empty;
}
