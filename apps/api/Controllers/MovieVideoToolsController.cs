using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Benchmarking;
using Taslim.Api.Files;
using Taslim.Api.Infrastructure;
using Taslim.Api.Movies;

namespace Taslim.Api.Controllers;

public sealed class VideoToolForm
{
    public required IFormFile Clip { get; init; }
    public required string Tool { get; init; }
    public required string Value { get; init; }
    public int Offset { get; init; } = 50;
    public string? Prompt { get; init; }
    public int ExtraSeconds { get; init; }
    public string? Token { get; init; }
    public bool ConfirmPaid { get; init; }
}

[ApiController, Authorize, Route("api/movie-studio/video-tools")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MovieVideoToolsController(IOptions<MovieFinalAssemblyOptions> assembly,
    FfmpegMovieFinalAssemblyExecutor executor, VideoToolLedger ledger, IFileStorageService storage) : ControllerBase
{
    private static readonly SemaphoreSlim Slots = new(1);
    private Guid Actor => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : Guid.Empty;

    [HttpGet]
    public async Task<IActionResult> Options([FromServices] IAuthorizationService auth)
    {
        var owner = (await auth.AuthorizeAsync(User, AdminPolicies.ProviderRouting)).Succeeded;
        return Ok(new
        {
            local = executor.IsAvailable,
            owner,
            generation = owner && executor.IsAvailable && ledger.Generation,
            kit = owner && executor.IsAvailable && ledger.Kit
        });
    }

    private async Task<IActionResult> WithSource(VideoToolForm form, CancellationToken ct,
        Func<MovieVideoTools, ClipFacts, CancellationToken, Task<IActionResult>> action)
    {
        if (Actor == Guid.Empty) return Unauthorized();
        if (!executor.IsAvailable) return StatusCode(503);
        if (form.Clip.Length is <= 12 or > MovieVideoTools.InputLimit || form.Prompt?.Length > 2000) return BadRequest();
        if (!await Slots.WaitAsync(0, ct)) return StatusCode(429);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(24));
        try
        {
            using var tools = new MovieVideoTools(assembly);
            var facts = await tools.Stage(form.Clip, timeout.Token);
            return await action(tools, facts, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504); }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or System.Text.Json.JsonException
            or KeyNotFoundException or OverflowException or Music.MusicReferenceVideoAudioExtractionException)
        { return UnprocessableEntity(); }
        finally { Slots.Release(); }
    }

    [HttpPost("export"), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.ExpensiveAi)]
    [RequestSizeLimit(25 * 1024 * 1024)]
    public Task<IActionResult> Export([FromForm] VideoToolForm form, CancellationToken ct) =>
        WithSource(form, ct, async (tools, facts, token) =>
        {
            var path = await tools.Transform(facts, form.Tool, form.Value, form.Offset, token);
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(await System.IO.File.ReadAllBytesAsync(path, token), form.Tool == "remove" ? "video/webm" : "video/mp4");
        });

    [HttpPost("quote"), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.OwnerModelTests)]
    [Authorize(Policy = AdminPolicies.ProviderRouting), RequestSizeLimit(25 * 1024 * 1024)]
    public Task<IActionResult> Quote([FromForm] VideoToolForm form, CancellationToken ct) =>
        WithSource(form, ct, async (tools, facts, token) =>
        {
            var order = new VideoToolOrder(form.Tool, form.Value, form.Prompt, form.ExtraSeconds);
            var charge = order.Price(facts);
            if (!await ledger.Allowed(order, charge, token)) return Conflict();
            var hash = await VideoToolLedger.Fingerprint(Actor, order, charge, tools.Source, token);
            return Ok(ledger.Quote(Actor, hash, charge));
        });

    [HttpPost("run"), ValidateAntiForgeryToken, EnableRateLimiting(RateLimiting.OwnerModelTests)]
    [Authorize(Policy = AdminPolicies.ProviderRouting), RequestSizeLimit(25 * 1024 * 1024)]
    public Task<IActionResult> Run([FromForm] VideoToolForm form, CancellationToken ct) =>
        WithSource(form, ct, async (tools, facts, token) =>
        {
            var order = new VideoToolOrder(form.Tool, form.Value, form.Prompt, form.ExtraSeconds);
            var charge = order.Price(facts);
            var hash = await VideoToolLedger.Fingerprint(Actor, order, charge, tools.Source, token);
            if (!form.ConfirmPaid || ledger.Verify(Actor, hash, form.Token) is not { } offer) return BadRequest();
            if (!await ledger.Start(offer, order, charge, tools, facts, token)) return Conflict();
            return Ok(new { offer.Id });
        });

    [HttpGet("history"), Authorize(Policy = AdminPolicies.ProviderRouting), EnableRateLimiting(RateLimiting.OwnerModelTests)]
    public async Task<IActionResult> History(CancellationToken ct)
    {
        if (Actor == Guid.Empty) return Unauthorized();
        var items = await ledger.Owned(Actor).OrderByDescending(m => m.StartedAt).Take(30).ToListAsync(ct);
        return Ok(items.Select(m => new { m.Id, tool = m.MeasurementKey, m.StartedAt, phase = ModelTestLedger.Read(m).Phase }));
    }

    [HttpGet("{id:guid}"), Authorize(Policy = AdminPolicies.ProviderRouting)]
    public async Task<IActionResult> Result(Guid id, CancellationToken ct)
    {
        if (Actor == Guid.Empty) return Unauthorized();
        var item = await ledger.Owned(Actor).SingleOrDefaultAsync(m => m.Id == id && m.Status == ProviderBenchmarkMeasurementStatus.Succeeded, ct);
        if (item == null) return NotFound();
        bool alpha = item.MeasurementKey == "remove";
        var data = await storage.OpenReadAsync(VideoToolLedger.Result(item.Id, alpha), ct);
        if (data == null) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(data, alpha ? "video/webm" : "video/mp4", enableRangeProcessing: data.CanSeek);
    }
}
