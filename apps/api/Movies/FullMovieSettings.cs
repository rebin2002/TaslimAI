using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;

namespace Taslim.Api.Movies;

public sealed record FullMovieDraftRequest(Guid WorkspaceId, string Title);
public sealed record FullMovieSettings(Guid? ProjectId, string Description, int DurationSeconds,
    string AspectRatio, string Style, string Language, string? AdditionalInstructions, MovieOutputSettings? OutputSettings,
    string VisualLanguage, string CameraLanguage, string ColorAndLighting, string SoundAndNarration, string ContinuityRules,
    DateTime UpdatedAt, int GuideRevision, bool GuideLocked, bool CanEditRuntime, bool CanLink, bool CanEdit);

public sealed class FullMovieSettingsConflict() : Exception("Settings changed. Reopen project settings to load the latest version.");

public sealed partial class MovieStudioService
{
    // Load just the brief and its guide. A feature-length movie may have thousands of shots.
    public async Task<FullMovieSettings?> ReadFullSettingsAsync(Guid userId, Guid id, CancellationToken ct)
    {
        if (!await collaboration.HasPermissionAsync(userId, id, MoviePermissions.View, ct)) return null;
        var movie = await db.MovieProjects.AsNoTracking().Include(m => m.Guide)
            .SingleOrDefaultAsync(m => m.Id == id && m.Mode == MovieProjectModes.Full, ct);
        if (movie is null) return null;
        var guide = movie.Guide;
        var edit = await collaboration.HasPermissionAsync(userId, id, MoviePermissions.Edit, ct);
        var runtime = edit && await UnplannedAsync(movie, ct);
        return new FullMovieSettings(movie.ProjectId, movie.Description, movie.DurationSeconds, movie.AspectRatio,
            movie.Style, movie.Language, movie.AdditionalInstructions,
            movie.OutputSettingsJson is null ? null : JsonSerializer.Deserialize<MovieOutputSettings>(movie.OutputSettingsJson),
            guide.VisualLanguage, guide.CameraLanguage, guide.ColorAndLighting, guide.SoundAndNarration, guide.ContinuityRules,
            movie.UpdatedAt, guide.CurrentRevisionNumber, guide.LockedRevisionNumber.HasValue, runtime,
            runtime && await CanAttachAsync(movie, userId, ct), edit);
    }

    private async Task<bool> UnplannedAsync(MovieProject movie, CancellationToken ct) =>
        movie.Status == MovieProjectStatuses.Draft
        && !await db.MovieScenes.AnyAsync(s => s.MovieProjectId == movie.Id, ct)
        && !await db.MovieClips.AnyAsync(c => c.MovieProjectId == movie.Id, ct);

    // A parent scopes media access. Never move an existing production or re-parent another user's work.
    private async Task<bool> CanAttachAsync(MovieProject movie, Guid userId, CancellationToken ct) =>
        movie.ProjectId is null && movie.CreatedByUserId == userId
        && !await db.MovieCharacters.AnyAsync(c => c.MovieProjectId == movie.Id, ct)
        && !await db.MovieLocations.AnyAsync(l => l.MovieProjectId == movie.Id, ct)
        && !await db.MovieSets.AnyAsync(s => s.MovieProjectId == movie.Id, ct)
        && !await db.MovieProps.AnyAsync(p => p.MovieProjectId == movie.Id, ct);

    public async Task<FullMovieSettings?> SaveFullSettingsAsync(Guid userId, Guid id, FullMovieSettings request, CancellationToken ct)
    {
        if (!await collaboration.HasPermissionAsync(userId, id, MoviePermissions.Edit, ct)) return null;
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"MovieProjects\" WHERE \"Id\" = {id} FOR UPDATE", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"MovieContinuityGuides\" WHERE \"MovieProjectId\" = {id} FOR UPDATE", ct);
        }
        var movie = await db.MovieProjects.Include(m => m.Guide)
            .SingleOrDefaultAsync(m => m.Id == id && m.Mode == MovieProjectModes.Full, ct);
        if (movie is null) return null;
        var guide = movie.Guide;
        if (request.UpdatedAt != movie.UpdatedAt || request.GuideRevision != guide.CurrentRevisionNumber)
            throw new FullMovieSettingsConflict();
        var validation = MovieStudioValidation.Validate(new MovieStudioCreateRequest
        {
            Mode = MovieProjectModes.Full, Title = movie.Title, Description = request.Description,
            AspectRatio = request.AspectRatio, Style = request.Style, Language = request.Language,
            DurationSeconds = request.DurationSeconds, AdditionalInstructions = request.AdditionalInstructions,
            OutputSettings = request.OutputSettings, VisualLanguage = request.VisualLanguage, CameraLanguage = request.CameraLanguage,
            ColorAndLighting = request.ColorAndLighting, SoundAndNarration = request.SoundAndNarration, ContinuityRules = request.ContinuityRules,
        }, fullWorkspace: true);
        if (validation is not null) throw new MovieStudioValidationException(validation);
        if (string.IsNullOrWhiteSpace(request.Style) || request.OutputSettings is { Voiceover: true, IndependentSound: false })
            throw new MovieStudioValidationException("Choose a visual style and valid Full Movie output defaults.");
        if (request.DurationSeconds != movie.DurationSeconds && !await UnplannedAsync(movie, ct))
            throw new MovieStudioValidationException("Change the runtime before planning scenes or generating clips.");
        if (movie.ProjectId != request.ProjectId)
        {
            if (request.ProjectId is null || !await UnplannedAsync(movie, ct) || !await CanAttachAsync(movie, userId, ct)
                || !await db.Projects.AnyAsync(p => p.Id == request.ProjectId && p.WorkspaceId == movie.WorkspaceId
                    && p.Status == ProjectStatuses.Active, ct))
                throw new MovieStudioValidationException("Choose an active project in this workspace before adding cast, locations or scenes.");
            movie.ProjectId = request.ProjectId;
        }

        movie.DurationSeconds = request.DurationSeconds;
        movie.Description = request.Description.Trim();
        movie.Style = request.Style.Trim();
        movie.Language = request.Language.ToLowerInvariant();
        movie.AspectRatio = request.AspectRatio;
        movie.AdditionalInstructions = MovieStudioHelpers.Clean(request.AdditionalInstructions);
        movie.OutputSettingsJson = request.OutputSettings is null ? null : JsonSerializer.Serialize(request.OutputSettings);
        movie.UpdatedAt = DateTime.UtcNow;
        await ReviseDirectionAsync(guide, userId, request, movie.UpdatedAt, ct);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return await ReadFullSettingsAsync(userId, id, ct);
    }

    private async Task ReviseDirectionAsync(MovieContinuityGuide guide, Guid userId, FullMovieSettings request, DateTime now, CancellationToken ct)
    {
        // Keep unrelated bible entries, references and camera presets when editing the five brief fields.
        var fields = (request.VisualLanguage.Trim(), request.CameraLanguage.Trim(), request.ColorAndLighting.Trim(),
            request.SoundAndNarration.Trim(), request.ContinuityRules.Trim());
        if (fields == (guide.VisualLanguage, guide.CameraLanguage, guide.ColorAndLighting, guide.SoundAndNarration, guide.ContinuityRules)) return;
        if (guide.LockedRevisionNumber.HasValue) throw new MovieGuideLockedException();
        var previous = await db.MovieGuideRevisions.AsNoTracking().SingleAsync(
            r => r.MovieContinuityGuideId == guide.Id && r.RevisionNumber == guide.CurrentRevisionNumber, ct);
        static string Merge(string json, params (string Name, string Old, string Value)[] updates)
        {
            var section = JsonNode.Parse(json)!.AsObject();
            foreach (var (name, old, value) in updates)
                if (old != value) section[name] = value;
            var result = section.ToJsonString();
            if (result.Length > 50_000) throw new MovieStudioValidationException("Shorten the continuity guide section.");
            return result;
        }

        var revision = new MovieGuideRevisionRequest
        {
            StoryBibleJson = previous.StoryBibleJson,
            CharacterBibleReferencesJson = previous.CharacterBibleReferencesJson,
            WorldBibleReferencesJson = previous.WorldBibleReferencesJson,
            VisualBibleJson = Merge(previous.VisualBibleJson, ("visualLanguage", guide.VisualLanguage, fields.Item1),
                ("colorAndLighting", guide.ColorAndLighting, fields.Item3)),
            CinematographyBibleJson = Merge(previous.CinematographyBibleJson, ("cameraLanguage", guide.CameraLanguage, fields.Item2)),
            AudioBibleJson = Merge(previous.AudioBibleJson, ("soundAndNarration", guide.SoundAndNarration, fields.Item4)),
            ContinuityBibleJson = Merge(previous.ContinuityBibleJson, ("continuityRules", guide.ContinuityRules, fields.Item5)),
        };
        (guide.VisualLanguage, guide.CameraLanguage, guide.ColorAndLighting, guide.SoundAndNarration, guide.ContinuityRules) = fields;
        guide.UpdatedAt = now;
        guide.CurrentRevisionNumber++;
        db.MovieGuideRevisions.Add(MovieGuideService.BuildRevision(guide, userId, revision, guide.CurrentRevisionNumber, now));
    }
}
