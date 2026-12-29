using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Persistence;
using Taslim.Api.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.Contracts;
using Taslim.Api.Infrastructure;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Usage;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/movie-studio")]
public sealed class MovieDialogueController(IMovieDialogueProductionService dialogue) : ControllerBase
{
    [HttpGet("dialogue/voices")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Voices([FromServices] Microsoft.Extensions.Options.IOptions<MovieDialogueVoiceOptions> movieOptions,
        [FromServices] Microsoft.Extensions.Options.IOptions<Taslim.Api.Voice.VoiceGenerationOptions> voiceOptions,
        [FromServices] IEnumerable<IMovieDialogueVoiceProvider> providers, [FromServices] TaslimDbContext db, CancellationToken token)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var settings = movieOptions.Value;
        var provider = providers.FirstOrDefault(item => item.Key.Equals(settings.ProviderKey, StringComparison.OrdinalIgnoreCase));
        var available = settings.Enabled && provider?.EstimateCost(100) is { IsKnown: true, AmountUsd: > 0m };
        var catalogProvider = settings.Enabled ? settings.ProviderKey : voiceOptions.Value.ProviderKey;
        var policy = await SpeechPolicy.ReadAsync(db, token);
        var eleven = policy.ElevenEnabled && providers.Any(p => p.Key == "elevenlabs" && p.EstimateCost(100).IsKnown);
        var candidates = MovieCastVoices.All.Where(v => !policy.DisabledVoices.Contains(v.Id)
            && (v.Provider == "elevenlabs" ? eleven : v.Provider.Equals(catalogProvider, StringComparison.OrdinalIgnoreCase))).ToArray();
        var live = eleven && providers.OfType<ElevenMovieVoice>().FirstOrDefault() is { } stockProvider
            ? await stockProvider.CheckListingsAsync(candidates, token) : null;
        var voices = candidates.Where(v => !v.CheckPreview || live?.Contains(v.Id) == true)
            .OrderByDescending(v => v.Provider == "elevenlabs")
            .Select(v => new { id = v.PublicId, v.Label, v.Locale, v.Gender });
        var personal = await db.Set<MovieAccountVoice>().AsNoTracking().Where(v => v.UserId == userId)
            .OrderBy(v => v.Name).Select(v => new { v.Id, v.Name, v.Ready, Status = v.Job == null ? (GenerationJobStatus?)null : v.Job.Status }).ToListAsync(token);
        var library = personal.Select(v => new { id = MoviePrivateVoices.Prefix + v.Id, label = v.Name,
            status = v.Status == GenerationJobStatus.Succeeded && v.Ready ? "ready"
                : v.Status is GenerationJobStatus.Pending or GenerationJobStatus.Queued or GenerationJobStatus.Running ? "processing" : "failed" });
        var enabled = MovieSpeech.Languages.Keys.Where(code => policy.Allows(code)).ToArray();
        return Ok(new { available = available || eleven, voices, privateVoices = library,
            canCreatePrivateVoice = available && catalogProvider == "runway", languages = enabled,
            languageNames = MovieSpeech.Languages, dialects = MovieSpeech.Dialects.ToDictionary(
                x => x.Key, x => x.Value.Where(d => policy.Allows(x.Key, d)).ToArray()),
            nativeLanguages = policy.NativeLanguages.Intersect(enabled), scripted = eleven, legacyLanguages =
                catalogProvider == "runway" ? RunwayMovieDialogueProvider.Languages : voiceOptions.Value.SupportedLanguages });
    }

    [HttpGet("dialogue/samples/{id}")]
    [EnableRateLimiting(RateLimiting.Search)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Sample(string id, [FromServices] ElevenMovieVoice provider, CancellationToken ct)
    {
        if (!TryGetUserId(out _)) return Unauthorized();
        var bytes = await provider.SampleAsync(MovieCastVoices.ToStoredId(id), ct);
        return bytes is not null && ElevenMovieVoice.SampleType(bytes) is { } contentType
            ? File(bytes, contentType, enableRangeProcessing: true) : NotFound();
    }

    [HttpGet("dialogue/{lineId:guid}/quote")]
    public async Task<IActionResult> Quote(Guid lineId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var quote = await dialogue.QuoteAsync(userId, lineId, cancellationToken);
            return quote is null ? NotFound() : Ok(quote);
        }
        catch (UsageGuardrailRejectedException e)
        {
            return ApiResults.Error(this, StatusCodes.Status429TooManyRequests, e.Code, e.Message);
        }
    }

    [HttpGet("shots/{shotId:guid}/dialogue")]
    public async Task<IActionResult> ShotLines(Guid shotId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var lines = await dialogue.GetShotAsync(userId, shotId, cancellationToken);
        return lines is null ? NotFound() : Ok(lines);
    }

    [HttpPost("shots/{shotId:guid}/dialogue")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddShotLine(Guid shotId, MovieDialogueLineRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var line = await dialogue.AddShotLineAsync(userId, shotId, request, cancellationToken);
            return line is null ? NotFound() : Ok(line);
        }
        catch (MovieDialogueValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message);
        }
    }

    [HttpGet("clips/{clipId:guid}/dialogue")]
    public async Task<IActionResult> Get(Guid clipId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await dialogue.GetClipAsync(userId, clipId, cancellationToken);
        return result is null ? ApiResults.Error(this, StatusCodes.Status404NotFound, "MOVIE_CLIP_NOT_FOUND", "Movie clip not found.") : Ok(result);
    }

    [HttpPost("clips/{clipId:guid}/dialogue")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddLine(Guid clipId, MovieDialogueLineRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var result = await dialogue.AddLineAsync(userId, clipId, request, cancellationToken);
            return result is null ? ApiResults.Error(this, StatusCodes.Status404NotFound, "MOVIE_CLIP_NOT_FOUND", "Movie clip not found.") : Ok(result);
        }
        catch (MovieDialogueValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message);
        }
    }

    [HttpPost("dialogue/{lineId:guid}/takes")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.ExpensiveAi)]
    public async Task<IActionResult> QueueTake(Guid lineId, MovieDialogueTakeRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var result = await dialogue.QueueTakeAsync(userId, lineId, request, Request.Headers["Idempotency-Key"].FirstOrDefault(), cancellationToken);
            return result is null ? ApiResults.Error(this, StatusCodes.Status404NotFound, "MOVIE_DIALOGUE_LINE_NOT_FOUND", "Dialogue line not found.") : Accepted(result);
        }
        catch (MovieDialogueValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message);
        }
        catch (GenerationJobValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message);
        }
        catch (UsageGuardrailRejectedException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status429TooManyRequests, exception.Code, exception.Message);
        }
        catch (GenerationJobForbiddenException)
        {
            return Forbid();
        }
    }

    [HttpPost("dialogue/takes/{takeId:guid}/approval")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(Guid takeId, MovieDialogueTakeApprovalRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var result = await dialogue.ApproveTakeAsync(userId, takeId, request, cancellationToken);
            return result is null ? ApiResults.Error(this, StatusCodes.Status404NotFound, "MOVIE_DIALOGUE_TAKE_NOT_FOUND", "Dialogue take not found.") : Ok(result);
        }
        catch (MovieDialogueValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status409Conflict, exception.Code, exception.Message);
        }
    }

    [HttpPost("dialogue/takes/{takeId:guid}/select")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Select(Guid takeId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var result = await dialogue.SelectTakeAsync(userId, takeId, cancellationToken);
            return result is null ? ApiResults.Error(this, StatusCodes.Status404NotFound, "MOVIE_DIALOGUE_TAKE_NOT_FOUND", "Dialogue take not found.") : Ok(result);
        }
        catch (MovieDialogueValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status409Conflict, exception.Code, exception.Message);
        }
    }

    private bool TryGetUserId(out Guid userId)
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(value, out userId) && userId != Guid.Empty;
    }
}
