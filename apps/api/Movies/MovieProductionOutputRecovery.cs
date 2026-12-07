using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Assets;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed class MovieProductionOutputRecovery(TaslimDbContext db, MovieCollaborationAccess access,
    IMovieVideoProviderRegistry registry, IGeneratedAssetPublisher publisher, IGenerationBudgetService budget)
{
    public async Task<Guid?> RecoverAsync(Guid userId, Guid versionId, CancellationToken token)
    {
        var version = await db.MovieProductionVersions.Include(v => v.MovieShot.Scene.MovieProject)
            .Include(v => v.GenerationJob).SingleOrDefaultAsync(v => v.Id == versionId, token);
        if (version is null || !await access.HasPermissionAsync(userId, version.MovieShot.Scene.MovieProjectId, MoviePermissions.Edit, token))
            return null;
        var movie = version.MovieShot.Scene.MovieProject;
        var job = version.GenerationJob;
        if (version.Stage != MovieProductionStages.ProductionRender || job is null
            || job.WorkspaceId != movie.WorkspaceId || job.ProjectId != movie.ProjectId || job.JobType != GenerationJobTypes.MovieClipGenerate
            || job.Status != GenerationJobStatus.Failed || job.ErrorCode != GenerationJobErrorCodes.MovieOutputInvalid)
            throw Unavailable();

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await MovieShotPlanningWriteCoordination.LockAsync(db, [version.MovieShotId], token);
        var existing = await db.MovieTakes.AsNoTracking().SingleOrDefaultAsync(t => t.MovieProductionVersionId == versionId, token);
        if (existing is not null)
        {
            if (existing.GenerationJobId != job.Id || existing.MovieShotId != version.MovieShotId || existing.AssetId is null)
                throw Unavailable();
            return existing.Id;
        }

        var execution = await db.MovieVideoProviderExecutions.Include(e => e.MovieClip)
            .SingleOrDefaultAsync(e => e.GenerationJobId == job.Id, token);
        var input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson);
        if (execution?.ProviderJobId is not { Length: > 0 } task || input is null || input.MovieProjectId != movie.Id
            || input.MovieShotId != version.MovieShotId || input.MovieClipId != execution.MovieClipId
            || execution.MovieClip.GenerationJobId != job.Id || execution.MovieClip.MovieProjectId != movie.Id
            || execution.MovieClip.MovieShotId != version.MovieShotId || input.SelectedProviderKey != execution.ProviderKey)
            throw Unavailable();
        if (budget.RequiresVerifiedProviderCostForPublication)
        {
            var attempts = await db.GenerationProviderAttempts.AsNoTracking().Where(a => a.GenerationJobId == job.Id
                && a.Provider == execution.ProviderKey && a.ProviderExecutionId == task).ToListAsync(token);
            if (!attempts.Any(ProviderSpendReceiptValidation.IsPersistedAndValid))
                throw new MovieProductionValidationException("MOVIE_RECOVERY_RECEIPT_PENDING", "The provider receipt is still pending. Try recovering the same clip later.");
        }

        var provider = registry.Resolve(execution.ProviderKey).ForProductionProfile(input.TargetResolution, input.QualityTier);
        if (!provider.IsAvailable || !string.Equals(provider.SceneClipPricingModelKey?.Trim(), input.SelectedProviderModelKey?.Trim(), StringComparison.OrdinalIgnoreCase)) throw Unavailable();
        // Recovery only reads the original provider task. Never submit or requeue a job here.
        var status = await provider.GetStatusAsync(task, token);
        if (status.Status != MovieVideoProviderJobStatus.Succeeded) throw Unavailable();
        var video = await provider.RetrieveAsync(task, status, token);
        if (video.DurationSeconds is null or <= 0 or > 3600 || video.SizeBytes <= 0 || video.ContentType != "video/mp4")
            throw Unavailable();
        var metadata = JsonSerializer.Serialize(new { assetType = AssetTypes.Video, contentType = video.ContentType, durationSeconds = video.DurationSeconds });
        var output = new GenerationHandlerOutput(GenerationJobOutputTypes.StoredFile, null, metadata,
            Asset: new GeneratedAssetDescriptor("Recovered master pass", null, AssetTypes.Video, metadata),
            StreamArtifact: new GeneratedStreamFileArtifact(video.FileName, video.ContentType, video.SizeBytes, video.OpenReadAsync, metadata));
        var publication = await publisher.PrepareAsync(job, output, token);
        try
        {
            var now = DateTime.UtcNow;
            var asset = publication.Asset ?? throw Unavailable();
            var take = new MovieTake
            {
                Id = Guid.NewGuid(), MovieShotId = version.MovieShotId, MovieProductionVersionId = versionId,
                VersionNumber = 1 + (await db.MovieTakes.Where(t => t.MovieShotId == version.MovieShotId).MaxAsync(t => (int?)t.VersionNumber, token) ?? 0),
                Label = "Recovered master pass", Status = MovieTakeStatuses.Ready, MovieClipId = execution.MovieClipId,
                GenerationJobId = job.Id, AssetId = asset.Id, CreatedAt = now, UpdatedAt = now,
            };
            execution.MovieClip.AssetId = asset.Id;
            execution.MovieClip.StoredFileId = publication.Output.StoredFileId;
            execution.MovieClip.Status = MovieClipStatuses.Ready;
            execution.MovieClip.DurationSeconds = video.DurationSeconds.Value;
            execution.MovieClip.UpdatedAt = now;
            version.AssetId = asset.Id;
            db.Assets.Add(asset);
            db.GenerationJobOutputs.Add(publication.Output);
            db.MovieTakes.Add(take);
            if (publication.Provenance is { } provenance)
            {
                provenance.MovieTakeId = take.Id;
                db.GeneratedMediaProvenance.Add(provenance);
            }
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return take.Id;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            // Commit acknowledgement can be lost after a successful commit.
            if (!await db.GenerationJobOutputs.AnyAsync(o => o.Id == publication.Output.Id, CancellationToken.None))
                await publisher.DiscardAsync(publication, CancellationToken.None);
            throw;
        }
    }

    private static MovieProductionValidationException Unavailable() =>
        new("MOVIE_OUTPUT_RECOVERY_UNAVAILABLE", "This pass has no completed video available to recover.");
}
