using Microsoft.EntityFrameworkCore;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Images;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

internal static class MovieSourcePhoto
{
    private const int MaxReferenceBytes = 50_000_000;

    public static IQueryable<StoredFile> EligibleFiles(TaslimDbContext db, Guid workspaceId, Guid? projectId) =>
        db.StoredFiles.Where(file => projectId != null && file.ProjectId == projectId
            && file.WorkspaceId == workspaceId && file.Project != null && file.Project.WorkspaceId == workspaceId
            && file.ConversationId == null && file.DeletedAt == null && file.Status == StoredFileStatus.Ready
            && (file.ContentType.ToLower() == "image/jpeg" || file.ContentType.ToLower() == "image/png" || file.ContentType.ToLower() == "image/webp")
            && !file.GenerationJobOutputs.Any(output => output.GenerationJob.JobType == GenerationJobTypes.ResearchGenerate)
            && (!file.Assets.Any() || file.Assets.Any(asset => asset.ProjectId == file.ProjectId
                && asset.WorkspaceId == file.WorkspaceId && asset.AssetType == AssetTypes.Image && asset.Status == AssetStatus.Active)));

    public static Task<StoredFile?> FindAsync(TaslimDbContext db, Guid workspaceId, Guid? projectId, Guid shotId,
        Guid storyboardId, Guid frameId, CancellationToken cancellationToken)
    {
        var query = from frame in db.MovieProductionVersions.AsNoTracking()
                    join asset in db.Assets on frame.AssetId equals asset.Id
                    join file in EligibleFiles(db, workspaceId, projectId).AsNoTracking() on asset.StoredFileId equals file.Id
                    where frame.Id == frameId && frame.MovieShotId == shotId && frame.SourceVersionId == storyboardId
                        && frame.Stage == MovieProductionStages.ApprovedKeyframe && frame.Status == MovieProductionVersionStatuses.Approved
                        && frame.GenerationJobId == null && asset.WorkspaceId == workspaceId && asset.ProjectId == projectId
                        && asset.AssetType == AssetTypes.Image && asset.Status == AssetStatus.Active
                        && file.SizeBytes > 0 && file.SizeBytes < MaxReferenceBytes
                    select file;
        return query.SingleOrDefaultAsync(cancellationToken);
    }

    public static async Task<ImageReferenceContent> ReadForJobAsync(IServiceProvider services, GenerationJob job,
        ImageGenerationInput input, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<TaslimDbContext>();
        var version = await db.MovieProductionVersions.AsNoTracking()
            .Where(v => v.Id == input.ProductionVersionId && v.GenerationJobId == job.Id
                && v.CreatedByUserId == job.CreatedByUserId && v.MovieShot.Scene.MovieProject.WorkspaceId == job.WorkspaceId
                && v.MovieShot.Scene.MovieProject.ProjectId == job.ProjectId && v.Stage == MovieProductionStages.ProductionKeyframe)
            .Select(v => new { v.MovieShotId, v.SourceVersionId, v.MovieShot.Scene.MovieProjectId })
            .SingleOrDefaultAsync(cancellationToken);
        if (version?.SourceVersionId is not Guid storyboard || job.ProjectId == null || input.ProjectId != job.ProjectId
            || input.MovieReferenceFrameVersionId is not Guid frameId
            || !await services.GetRequiredService<MovieCollaborationAccess>().HasPermissionAsync(
                job.CreatedByUserId, version.MovieProjectId, MoviePermissions.Generate, cancellationToken))
            throw Unavailable();
        var file = await FindAsync(db, job.WorkspaceId, job.ProjectId, version.MovieShotId, storyboard, frameId, cancellationToken);
        if (file == null || file.Id != input.ReferenceFileId) throw Unavailable();
        var storage = services.GetRequiredService<IFileStorageService>();
        await using var stream = await storage.OpenReadAsync(file.StorageKey, cancellationToken) ?? throw Unavailable();
        var bytes = new byte[(int)file.SizeBytes];
        try { await stream.ReadExactlyAsync(bytes, cancellationToken); }
        catch (EndOfStreamException) { throw Unavailable(); }
        if (await stream.ReadAsync(new byte[1], cancellationToken) != 0) throw Unavailable();
        var info = ImageBinaryInspector.Read(bytes);
        if (info?.Width is not > 0 || info.Height is not > 0 || !string.Equals(info.ContentType, file.ContentType, StringComparison.OrdinalIgnoreCase))
            throw Unavailable();
        return new(bytes, info.ContentType, info.Format);
    }

    private static ImageRequestValidationException Unavailable() =>
        new(GenerationJobErrorCodes.ImageRequestInvalid, "The approved project photo is unavailable. Choose a ready project photo and try again.");
}
