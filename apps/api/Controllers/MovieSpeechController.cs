using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Infrastructure;
using Taslim.Api.Movies;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

public sealed record UpdateMovieSpeech(Guid Revision, SpeechPolicy Settings);

[ApiController, Authorize(Policy = AdminPolicies.ProviderRouting)]
[Route("api/admin/owner/movie-speech")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class OwnerMovieSpeechController(TaslimDbContext db, IEnumerable<IMovieDialogueVoiceProvider> providers) : ControllerBase
{
    private object ViewModel(MovieSpeechSettings? row) => new
    {
        revision = row?.Revision ?? Guid.Empty, settings = SpeechPolicy.Decode(row),
        languages = MovieSpeech.Languages, dialects = MovieSpeech.Dialects,
        voices = MovieCastVoices.All.Select(v => new { v.Id, label = v.OwnerLabel, v.Provider }),
        configured = providers.Any(p => p.Key == "elevenlabs" && p.EstimateCost(100).IsKnown)
    };

    [HttpGet]
    public async Task<IActionResult> Read(CancellationToken ct) =>
        Ok(ViewModel(await db.Set<MovieSpeechSettings>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct)));

    [HttpPut, ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.OwnerRoutingControl)]
    public async Task<IActionResult> Update(UpdateMovieSpeech request, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)) return Unauthorized();
        if (request.Settings?.Valid() != true) return BadRequest();
        var row = await db.Set<MovieSpeechSettings>().SingleOrDefaultAsync(x => x.Id == 1, ct);
        if ((row?.Revision ?? Guid.Empty) != request.Revision) return Conflict();
        static string Summary(SpeechPolicy policy) => JsonSerializer.Serialize(new
        {
            policy.ElevenEnabled, languages = policy.DisabledLanguages.Length, dialects = policy.DisabledDialects.Length,
            native = policy.NativeLanguages.Length, voices = policy.DisabledVoices.Length
        });
        var before = Summary(SpeechPolicy.Decode(row));
        if (row == null) { row = new(); db.Add(row); }
        row.Revision = Guid.NewGuid();
        row.SettingsJson = JsonSerializer.Serialize(request.Settings);
        db.AdminOperationAuditEvents.Add(new()
        {
            Id = Guid.NewGuid(), ActorUserId = user, TargetId = row.Revision, Action = "update_movie_speech",
            TargetType = "movie-speech", Outcome = AdminOperationOutcomes.Succeeded, BeforeState = before,
            AfterState = Summary(request.Settings), CreatedAt = DateTime.UtcNow
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Conflict(); }
        catch (DbUpdateException) when (request.Revision == Guid.Empty)
        {
            if (await db.Set<MovieSpeechSettings>().AsNoTracking().AnyAsync(ct)) return Conflict();
            throw;
        }
        return Ok(ViewModel(row));
    }
}

public sealed record NativeConsent(string? Revision, bool Approve);

[ApiController, Authorize, Route("api/movie-studio/shots/{shotId:guid}/speech")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MovieSpeechController(TaslimDbContext db, MovieAuthorizationService access) : ControllerBase
{
    private async Task<MovieShot?> Shot(Guid id, bool approve, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)) return null;
        var shot = await db.MovieShots.Include(s => s.Scene).ThenInclude(s => s.MovieProject).SingleOrDefaultAsync(s => s.Id == id,ct);
        if (shot == null) return null;
        var project = shot.Scene.MovieProjectId;
        return (approve ? await access.CanAsync(user, project, MovieOperationalActions.TakeApproval, ct)
            : await access.CanPermissionAsync(user, project, MoviePermissions.View, ct)) ? shot : null;
    }

    [HttpGet]
    public async Task<IActionResult> Get(Guid shotId, CancellationToken ct)
    {
        var shot = await Shot(shotId, false, ct);
        if (shot == null) return NotFound();
        var review = await MovieSpeech.ReviewAsync(db, shot, ct);
        return Ok(new { review.NativeOffer, review.NativeApproved, review.Recorded, review.Error,
            direction = review.NativeOffer == null ? null : review.Direction, shot.Dialogue, shot.Narration });
    }

    [HttpPut, ValidateAntiForgeryToken]
    public async Task<IActionResult> Native(Guid shotId, NativeConsent input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var shot = await Shot(shotId, true, ct);
        if (shot == null) return NotFound();
        await MovieShotPlanningWriteCoordination.LockAsync(db, [shotId], ct);
        await db.Entry(shot).ReloadAsync(ct);
        var current = await MovieSpeech.ReviewAsync(db, shot, ct);
        if (current.NativeOffer == null || current.NativeOffer != input.Revision) return Conflict();
        shot.NativeSpeechApproval = input.Approve ? current.NativeOffer : null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(new { approved = input.Approve });
    }

    [HttpPost("lines/{lineId:guid}/archive"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Archive(Guid shotId, Guid lineId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var shot = await Shot(shotId, true, ct);
        if (shot == null || !await access.CanPermissionAsync(Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!),
            shot.Scene.MovieProjectId, MoviePermissions.Edit, ct)) return NotFound();
        await MovieShotPlanningWriteCoordination.LockAsync(db, [shotId], ct);
        var lines = db.MovieDialogueLines.Where(l => l.Id == lineId && l.MovieShotId == shotId);
        if (await lines.ExecuteUpdateAsync(q => q.SetProperty(l => l.UpdatedAt, DateTime.UtcNow), ct) != 1) return NotFound();
        var line = await lines.Include(l => l.Takes).SingleAsync(ct);
        if (line.Takes.Any(t => t.Status is "Planned" or "Running" or "Queued")) return Conflict();
        foreach (var take in line.Takes.Where(t => t.Status == "Selected"))
        {
            take.Status = MovieDialogueTakeStatuses.Superseded;
            take.SelectedAt = null; take.SelectedByUserId = null;
        }
        line.SelectedTakeId = null;
        line.Status = MovieDialogueLineStatuses.Archived;
        shot.NativeSpeechApproval = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(new { archived = true });
    }
}
