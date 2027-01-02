using Microsoft.EntityFrameworkCore;
using Taslim.Api.Assets;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Images;
using Runner = Taslim.Api.Music.FfmpegMusicReferenceVideoAudioProcessor;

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
        Guid assetId, MovieProject movie, CancellationToken token,
        MovieFinalAssemblyOptions? video = null)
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
        // The video adapter requires an exact aspect ratio. Prepare a temporary
        // centered crop for generated stills and uploads of any valid dimensions;
        // the approved asset and its original stored bytes remain unchanged.
        if (video != null && ImageBinaryInspector.Read(bytes) is { } info && info.ContentType == file.ContentType)
        {
            var crop = CropForAspectRatio(movie.AspectRatio, info.Width, info.Height);
            if (crop != null)
                return await PrepareFrameAsync(bytes, info.ContentType, crop, video, token);
        }
        return $"data:{file.ContentType};base64,{Convert.ToBase64String(bytes)}";
    }

    internal static string? CropForAspectRatio(string ratio, int? width, int? height)
    {
        var (horizontal, vertical) = ratio switch
        {
            "16:9" => (16, 9),
            "9:16" => (9, 16),
            _ => (0, 0)
        };
        if (horizontal == 0 || width is not > 0 || height is not > 0) return null;
        if ((long)width.Value * vertical == (long)height.Value * horizontal) return null;
        var units = Math.Min(width.Value / horizontal, height.Value / vertical);
        if (units == 0) throw Missing();
        return $"{units * horizontal}:{units * vertical}";
    }

    private static async Task<string> PrepareFrameAsync(byte[] bytes, string contentType, string crop,
        MovieFinalAssemblyOptions video, CancellationToken token)
    {
        var decoder = contentType switch
        {
            "image/png" => "png",
            "image/jpeg" => "mjpeg",
            "image/webp" => "webp",
            _ => throw Missing()
        };
        var directory = Directory.CreateTempSubdirectory("taslim-frame-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.bin");
            var output = Path.Combine(directory.FullName, "frame.jpg");
            await File.WriteAllBytesAsync(source, bytes, token);
            var (code, _) = await Runner.RunAsync(video.FfmpegPath,
                ["-nostdin", "-v", "error", "-xerror", "-protocol_whitelist", "file",
                 "-f", "image2pipe", "-c:v", decoder, "-threads", "1", "-i", source,
                 "-vf", $"crop={crop}:exact=1,setsar=1", "-frames:v", "1", "-threads", "1",
                 "-map_metadata", "-1", "-q:v", "2", output],
                Runner.StandardOutputMode.Discard, null, 65536, TimeSpan.FromSeconds(15), token);
            if (code != 0 || !File.Exists(output) || new FileInfo(output).Length is <= 0 or > MaximumBytes)
                throw Missing();
            var frame = await File.ReadAllBytesAsync(output, token);
            return $"data:image/jpeg;base64,{Convert.ToBase64String(frame)}";
        }
        finally
        {
            directory.Delete(true);
        }
    }

    public static MovieVideoProviderException Missing() => new(GenerationJobErrorCodes.MovieProviderUnsupportedRequest,
        false, "This production pass requires the approved source image and shot directions. Review the source frame and refresh the quote.");
}
