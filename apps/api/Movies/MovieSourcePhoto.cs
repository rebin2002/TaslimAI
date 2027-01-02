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

    public static IQueryable<StoredFile> EligibleFiles(TaslimDbContext db, Guid workspaceId, Guid? projectId, Guid? uploadOwner = null) =>
        db.StoredFiles.Where(file => file.ProjectId == projectId
            && file.WorkspaceId == workspaceId
            && ((projectId != null && file.Project != null && file.Project.WorkspaceId == workspaceId)
                || (projectId == null && uploadOwner != null && file.UserId == uploadOwner && !file.GenerationJobOutputs.Any()))
            && file.ConversationId == null && file.DeletedAt == null && file.Status == StoredFileStatus.Ready
            && (file.ContentType.ToLower() == "image/jpeg" || file.ContentType.ToLower() == "image/png" || file.ContentType.ToLower() == "image/webp")
            && !file.GenerationJobOutputs.Any(output => output.GenerationJob.JobType == GenerationJobTypes.ResearchGenerate)
            && (!file.Assets.Any() || file.Assets.Any(asset => asset.ProjectId == file.ProjectId
                && asset.WorkspaceId == file.WorkspaceId && asset.AssetType == AssetTypes.Image && asset.Status == AssetStatus.Active)));

    public static async Task<StoredFile?> FindAsync(TaslimDbContext db, Guid workspaceId, Guid? projectId, Guid shotId,
        Guid storyboardId, Guid frameId, CancellationToken cancellationToken)
    {
        var frameOwner = await db.MovieProductionVersions.Where(v => v.Id == frameId && v.MovieShotId == shotId)
            .Select(v => (Guid?)v.CreatedByUserId).SingleOrDefaultAsync(cancellationToken);
        var query = from frame in db.MovieProductionVersions.AsNoTracking()
                    join asset in db.Assets on frame.AssetId equals asset.Id
                    join file in EligibleFiles(db, workspaceId, projectId, frameOwner).AsNoTracking() on asset.StoredFileId equals file.Id
                    where frame.Id == frameId && frame.MovieShotId == shotId && frame.SourceVersionId == storyboardId
                        && frame.Stage == MovieProductionStages.ApprovedKeyframe && frame.Status == MovieProductionVersionStatuses.Approved
                        && frame.GenerationJobId == null && asset.WorkspaceId == workspaceId && asset.ProjectId == projectId
                        && asset.AssetType == AssetTypes.Image && asset.Status == AssetStatus.Active
                        && file.SizeBytes > 0 && file.SizeBytes < MaxReferenceBytes
                    select file;
        return await query.SingleOrDefaultAsync(cancellationToken);
    }

    internal sealed record CastPhoto(string Name, string? Wardrobe, Guid AssetId, StoredFile File);

    internal static async Task<List<CastPhoto>> ResolveCastAsync(TaslimDbContext db, MovieShot shot, CancellationToken token)
    {
        var movie = shot.Scene.MovieProject;
        var ids = MovieShotReadiness.ParseSubjectCharacterIds(shot.SubjectCharacterIdsJson).ToHashSet();
        var candidates = await db.MovieCharacters.AsNoTracking().Where(c => c.MovieProjectId == movie.Id)
            .OrderBy(c => c.Id).Select(c => new { c.Id, c.Name, c.Wardrobe,
                AssetId = (c.ProductionSheet == null ? null : c.ProductionSheet.Versions.Where(v => v.VersionNumber == c.ProductionSheet.CurrentVersionNumber)
                    .Select(v => v.CanonicalIdentityFaceAssetId).FirstOrDefault()) ?? c.ReferenceAssetId })
            .ToListAsync(token);
        var subjects = string.IsNullOrWhiteSpace(shot.Subjects) ? shot.Description : shot.Subjects;
        var photos = new List<CastPhoto>();
        foreach (var c in candidates)
        {
            if (ids.Count > 0 ? !ids.Contains(c.Id) : !MentionsCharacter(subjects, c.Name)) continue;
            var file = await (from asset in db.Assets.AsNoTracking()
                              join f in db.StoredFiles.AsNoTracking() on asset.StoredFileId equals (Guid?)f.Id
                              where asset.Id == c.AssetId && asset.WorkspaceId == movie.WorkspaceId
                                  && (asset.ProjectId == null || asset.ProjectId == movie.ProjectId)
                                  && asset.Status == AssetStatus.Active && asset.AssetType == AssetTypes.Image
                                  && f.WorkspaceId == movie.WorkspaceId && (f.ProjectId == null || f.ProjectId == movie.ProjectId)
                                  && f.ConversationId == null && f.DeletedAt == null && f.Status == StoredFileStatus.Ready
                                  && f.SizeBytes > 0 && f.SizeBytes < MaxReferenceBytes
                                  && (f.ContentType == "image/jpeg" || f.ContentType == "image/png" || f.ContentType == "image/webp")
                              select f).SingleOrDefaultAsync(token);
            if (file == null)
                throw new MovieProductionValidationException("CAST_REFERENCE_UNAVAILABLE",
                    $"Select a ready character image for {c.Name} in Cast before generating this shot.");
            photos.Add(new(c.Name, c.Wardrobe, c.AssetId!.Value, file));
        }
        return photos;
    }

    internal static bool MentionsCharacter(string? subjects, string name) =>
        !string.IsNullOrWhiteSpace(name) && System.Text.RegularExpressions.Regex.IsMatch(subjects ?? "",
            @"(?<!\w)" + System.Text.RegularExpressions.Regex.Escape(name.Trim()) + @"(?!\w)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static async Task<ImageReferenceContent[]> ReadCastForJobAsync(IServiceProvider services,
        GenerationJob job, ImageGenerationInput input, CancellationToken token)
    {
        var db = services.GetRequiredService<TaslimDbContext>();
        var shot = await db.MovieProductionVersions.AsNoTracking()
            .Where(v => v.Id == input.ProductionVersionId && v.GenerationJobId == job.Id
                && v.CreatedByUserId == job.CreatedByUserId && v.Stage == MovieProductionStages.ProductionKeyframe
                && v.MovieShot.Scene.MovieProject.WorkspaceId == job.WorkspaceId
                && v.MovieShot.Scene.MovieProject.ProjectId == job.ProjectId)
            .Select(v => v.MovieShotId).SingleOrDefaultAsync(token);
        var subject = await db.MovieShots.AsNoTracking().Include(s => s.Scene).ThenInclude(s => s.MovieProject)
            .SingleOrDefaultAsync(s => s.Id == shot, token);
        if (subject == null || input.ProjectId != job.ProjectId || !await services.GetRequiredService<MovieCollaborationAccess>()
                .HasPermissionAsync(job.CreatedByUserId, subject.Scene.MovieProjectId, MoviePermissions.Generate, token))
            throw Unavailable();
        var photos = await ResolveCastAsync(db, subject, token);
        if (!photos.Select(p => p.AssetId).SequenceEqual(input.MovieCastAssetIds!))
            throw new ImageRequestValidationException(GenerationJobErrorCodes.ImageRequestInvalid,
                "The cast references changed. Generate a new source image with the current cast.");
        var images = new List<ImageReferenceContent>();
        foreach (var photo in photos)
            images.Add(await ReadFileAsync(services, photo.File, token));
        return images.ToArray();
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
        if (version?.SourceVersionId is not Guid storyboard || input.ProjectId != job.ProjectId
            || input.MovieReferenceFrameVersionId is not Guid frameId
            || !await services.GetRequiredService<MovieCollaborationAccess>().HasPermissionAsync(
                job.CreatedByUserId, version.MovieProjectId, MoviePermissions.Generate, cancellationToken))
            throw Unavailable();
        var file = await FindAsync(db, job.WorkspaceId, job.ProjectId, version.MovieShotId, storyboard, frameId, cancellationToken);
        if (file == null || file.Id != input.ReferenceFileId) throw Unavailable();
        return await ReadFileAsync(services, file, cancellationToken);
    }

    private static async Task<ImageReferenceContent> ReadFileAsync(IServiceProvider services, StoredFile file, CancellationToken cancellationToken)
    {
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
