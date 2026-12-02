using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;

namespace Taslim.Api.Tests;

/// <summary>
/// Creates only database-backed synthetic evidence required by production-reference
/// preflight. It does not create a physical file or invoke a provider.
/// </summary>
internal static class MovieProductionReferenceFixture
{
    public static async Task<Guid> AddRenderableApprovedKeyframeAsync(
        TaslimDbContext db,
        Guid shotId,
        Guid userId,
        CancellationToken cancellationToken = default)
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
            SizeBytes = 1,
            StorageProvider = FileStorageProviders.Local,
            StorageKey = $"movie-test/{storedFileId:N}.png",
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
