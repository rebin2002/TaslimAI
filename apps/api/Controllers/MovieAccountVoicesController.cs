using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Infrastructure;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Controllers;

[ApiController, Authorize, Route("api/movie-studio/private-voices")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MovieAccountVoicesController(TaslimDbContext db, MovieAuthorizationService auth,
    MovieVoiceEnrollmentHandler enrollment, IGenerationJobService jobs, IUsageCostControl costs) : ControllerBase
{
    private bool TryAccount(out Guid id) => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out id);

    [HttpGet("{id:guid}/sample")]
    public async Task<IActionResult> Sample(Guid id, CancellationToken token)
    {
        if (!TryAccount(out var userId)) return Unauthorized();
        var bytes = await db.Set<MovieAccountVoice>().AsNoTracking().Where(v => v.UserId == userId && v.Id == id)
            .Select(v => v.Sample).SingleOrDefaultAsync(token);
        return bytes is null ? NotFound() : File(bytes, "audio/wav", enableRangeProcessing: true);
    }

    [HttpGet("quote")]
    public async Task<IActionResult> Quote(Guid movieId, CancellationToken token)
    {
        var price = await GetQuote(movieId, token);
        return price.Result ?? Ok(new { maximumUsd = price.Value!.AmountUsd });
    }

    private async Task<ActionResult<GenerationCostEstimate>> GetQuote(Guid movieId, CancellationToken token)
    {
        if (!TryAccount(out var userId)) return Unauthorized();
        if (!await auth.CanAsync(userId, movieId, MovieOperationalActions.Generate, token)) return NotFound();
        var workspaceId = await db.MovieProjects.Where(p => p.Id == movieId).Select(p => p.WorkspaceId).SingleAsync(token);
        var estimate = enrollment.Estimate();
        if (estimate.AmountUsd is not decimal usd) return StatusCode(503, new { message = "Private voice creation is unavailable." });
        var result = await costs.CheckPreflightAsync(workspaceId, UsageFeature.Voice, usd, token);
        if (!result.Allowed) return StatusCode(429, new { message = result.RejectionMessage });
        return estimate with { AmountUsd = Math.Max(usd, result.EstimatedProviderCostUsd ?? usd) };
    }

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.ExpensiveAi)]
    [RequestSizeLimit(MoviePrivateVoices.MaxBytes + 65536)]
    public async Task<IActionResult> Create([FromForm] Guid movieId, [FromForm] Guid requestId, [FromForm] string name,
        [FromForm] bool consent, [FromForm] decimal maximumUsd, IFormFile sample, CancellationToken token)
    {
        if (!TryAccount(out var userId)) return Unauthorized();
        if (!consent || requestId == Guid.Empty || name.Trim().Length is < 1 or > 100 || sample.Length is <= 0 or > MoviePrivateVoices.MaxBytes)
            return BadRequest(new { message = "Enter a voice name and confirm permission to use the recording." });
        await using var memory = new MemoryStream((int)sample.Length);
        await sample.CopyToAsync(memory, token);
        var wav = memory.ToArray();
        if (!MoviePrivateVoices.ValidSample(wav)) return BadRequest(new { message = "Choose a clear recording between 10 and 90 seconds." });

        async Task<IActionResult?> Replay()
        {
            var existing = await db.Set<MovieAccountVoice>().AsNoTracking().SingleOrDefaultAsync(v => v.UserId == userId && v.Id == requestId, token);
            if (existing is null) return null;
            return existing.Name == name.Trim() && existing.Sample.AsSpan().SequenceEqual(wav)
                ? Accepted(new { id = MoviePrivateVoices.Prefix + existing.Id }) : Conflict(new { message = "Choose a new recording and try again." });
        }
        if (await Replay() is { } previous) return previous;
        var price = await GetQuote(movieId, token);
        if (price.Result is not null) return price.Result;
        var quote = price.Value!;
        if (maximumUsd != quote.AmountUsd) return Conflict(new { message = "The price has changed. Review the current estimate." });
        var workspace = await db.MovieProjects.Where(p => p.Id == movieId).Select(p => p.WorkspaceId).SingleAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var row = new MovieAccountVoice { Id = requestId, UserId = userId, Name = name.Trim(), Sample = wav, CreatedAt = DateTime.UtcNow };
        db.Add(row);
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(token);
            db.ChangeTracker.Clear();
            if (await Replay() is { } concurrent) return concurrent;
            throw;
        }
        try
        {
            var job = await jobs.CreateAsync(userId, new CreateGenerationJobRequest {
                WorkspaceId = workspace, JobType = GenerationJobTypes.MovieVoiceEnroll, Title = "Create private voice",
                PrivateVoiceEnrollment = true, ConfirmationAccepted = true,
                InputJson = System.Text.Json.JsonSerializer.Serialize(new { voiceId = requestId }),
                EstimatedProviderCostUsd = quote.AmountUsd, InternalCostEstimate = quote, InternalCostEstimateJson = quote.ToJson()
            }, token, "private-voice-" + requestId);
            db.Entry(job).State = EntityState.Detached;
            row.JobId = job.Id;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return Accepted(new { id = MoviePrivateVoices.Prefix + row.Id });
        }
        catch (GenerationJobForbiddenException) { return Forbid(); }
        catch (GenerationJobValidationException e) { return BadRequest(new { code = e.Code, message = e.Message }); }
        catch (UsageGuardrailRejectedException e) { return StatusCode(429, new { code = e.Code, message = e.Message }); }
    }
}
