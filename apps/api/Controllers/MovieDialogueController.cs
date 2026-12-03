using System.Security.Claims;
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
