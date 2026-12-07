using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;

namespace Taslim.Api.Tests;

/// <summary>
/// Adds an approved frame for preflight, with an optional real file for worker tests.
/// </summary>
internal static class MovieProductionReferenceFixture
{
    public static async Task<Guid> AddRenderableApprovedKeyframeAsync(
        TaslimDbContext db,
        Guid shotId,
        Guid userId,
        CancellationToken cancellationToken = default, IFileStorageService? storage = null)
    {
        var shot = await db.MovieShots
            .Include(item => item.Scene)
            .ThenInclude(item => item.MovieProject)
            .SingleAsync(item => item.Id == shotId, cancellationToken);
        var project = shot.Scene.MovieProject;
        var keyframe = await db.MovieProductionVersions.SingleAsync(
            item => item.MovieShotId == shotId
                && item.Stage == MovieProductionStages.ApprovedKeyframe
                && item.Status == MovieProductionVersionStatuses.Approved,
            cancellationToken);

        var now = DateTime.UtcNow;
        var storedFileId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var storageKey = $"movie-test/{storedFileId:N}.png";
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j6okAAAAASUVORK5CYII=");
        if (storage is not null)
        {
            using var stream = new MemoryStream(image);
            await storage.StoreAsync(storageKey, stream, cancellationToken);
        }
        db.StoredFiles.Add(new StoredFile
        {
            Id = storedFileId,
            WorkspaceId = project.WorkspaceId,
            UserId = userId,
            ProjectId = project.ProjectId,
            OriginalFileName = "synthetic-approved-keyframe.png",
            StoredFileName = $"{storedFileId:N}.png",
            ContentType = "image/png",
            Extension = ".png",
            SizeBytes = image.Length,
            StorageProvider = FileStorageProviders.Local,
            StorageKey = storageKey,
            Status = StoredFileStatus.Ready,
            CreatedAt = now,
            ProcessedAt = now,
        });
        db.Assets.Add(new Asset
        {
            Id = assetId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = project.ProjectId,
            CreatedByUserId = userId,
            StoredFileId = storedFileId,
            Name = "Synthetic approved keyframe evidence",
            AssetType = AssetTypes.Image,
            MimeType = "image/png",
            Status = AssetStatus.Active,
            CreatedAt = now,
            UpdatedAt = now,
        });
        keyframe.AssetId = assetId;
        await db.SaveChangesAsync(cancellationToken);
        return assetId;
    }
}
