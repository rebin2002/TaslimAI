using Microsoft.EntityFrameworkCore;
using Taslim.Api.Assets;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

internal static class MovieApprovedRenderFrame
{
    // The adapter accepts at most 5 MiB including base64 encoding and the URI prefix.
    private const int MaximumBytes = (5 * 1024 * 1024 - 32) / 4 * 3;

    public static async Task<Guid?> ResolveAsync(TaslimDbContext db, MovieProject movie, Guid shotId,
        Guid? motionId, CancellationToken token)
    {
        var frame = await (from motion in db.MovieProductionVersions.AsNoTracking()
                           join parent in db.MovieProductionVersions on motion.SourceVersionId equals parent.Id
                           where motion.Id == motionId && motion.MovieShotId == shotId && parent.MovieShotId == shotId
                               && motion.Stage == MovieProductionStages.MotionPreview && motion.Status == MovieProductionVersionStatuses.Approved
                               && parent.Stage == MovieProductionStages.ApprovedKeyframe && parent.Status == MovieProductionVersionStatuses.Approved
                           select new { parent.AssetId, parent.FirstFrameAssetId, parent.GenerationJobId }).SingleOrDefaultAsync(token);
        if (frame is null) return null;
        var assets = db.Assets.AsNoTracking().Where(a => a.WorkspaceId == movie.WorkspaceId && a.ProjectId == movie.ProjectId
            && a.Status == AssetStatus.Active && a.AssetType == AssetTypes.Image && a.StoredFile != null
            && a.StoredFile.Status == StoredFileStatus.Ready && a.StoredFile.SizeBytes > 0 && a.StoredFile.SizeBytes <= MaximumBytes
            && (a.StoredFile.ContentType == "image/jpeg" || a.StoredFile.ContentType == "image/png" || a.StoredFile.ContentType == "image/webp"));
        if ((frame.AssetId ?? frame.FirstFrameAssetId) is Guid attached)
            return await assets.Where(a => a.Id == attached).Select(a => (Guid?)a.Id).SingleOrDefaultAsync(token);
        if (frame.GenerationJobId is not Guid jobId) return null;
        return await assets.Where(a => a.SourceGenerationJobId == jobId && a.SourceGenerationJob!.Status == GenerationJobStatus.Succeeded)
            .OrderByDescending(a => a.CreatedAt).ThenBy(a => a.Id).Select(a => (Guid?)a.Id).FirstOrDefaultAsync(token);
    }

    public static async Task<string> ReadAsync(IAssetService assets, IFileStorageService storage, Guid userId,
        Guid assetId, MovieProject movie, CancellationToken token)
    {
        var file = await assets.GetDownloadAsync(userId, assetId, cancellationToken: token);
        if (file is null || file.Asset.WorkspaceId != movie.WorkspaceId || file.Asset.ProjectId != movie.ProjectId
            || file.Asset.Status != AssetStatus.Active || file.Asset.AssetType != AssetTypes.Image
            || file.ContentType is not ("image/jpeg" or "image/png" or "image/webp")
            || file.StoredFile.SizeBytes is <= 0 or > MaximumBytes) throw Missing();
        await using var stream = await storage.OpenReadAsync(file.StoredFile.StorageKey, token) ?? throw Missing();
        var bytes = new byte[(int)file.StoredFile.SizeBytes];
        await stream.ReadExactlyAsync(bytes, token);
        if (await stream.ReadAsync(new byte[1], token) != 0) throw Missing();
        return $"data:{file.ContentType};base64,{Convert.ToBase64String(bytes)}";
    }

    public static MovieVideoProviderException Missing() => new(GenerationJobErrorCodes.MovieProviderUnsupportedRequest,
        false, "This production pass requires the approved source image and shot directions. Review the source frame and refresh the quote.");
}
