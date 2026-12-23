using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Benchmarking;
using Taslim.Api.Files;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

public sealed record TestStatement(decimal? BilledUsd);
public sealed record ConfirmVideoTest(TestVideoInput Input, string Token, bool ConfirmPaid);

[ApiController]
[Route("api/admin/owner/model-tests")]
[Authorize(Policy = AdminPolicies.ProviderRouting)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[EnableRateLimiting(RateLimiting.OwnerModelTests)]
public sealed class OwnerModelTestsController(TaslimDbContext db, ModelTestLedger ledger, IFileStorageService files) : ControllerBase
{
    private Guid Actor => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private IQueryable<ProviderBenchmarkRun> Owned()
    {
        var prefix = ModelTestLedger.OwnerKey(Actor);
        return db.ProviderBenchmarkRuns.Where(x => x.BenchmarkDefinition == ModelTestLedger.Definition &&
            x.RunKey.StartsWith(prefix));
    }

    private IQueryable<ProviderBenchmarkMeasurement> Results(Guid id)
    {
        var owned = Owned();
        return db.ProviderBenchmarkMeasurements.Where(m => m.Id == id &&
            m.Status == ProviderBenchmarkMeasurementStatus.Succeeded &&
            owned.Any(r => r.Id == m.ProviderBenchmarkRunId));
    }

    private const string StatementKey = "owner-statement";
    private IQueryable<ProviderBenchmarkMeasurement> Closed(Guid id)
    {
        var owned = Owned();
        return db.ProviderBenchmarkMeasurements.Where(m => m.Id == id &&
            (m.Status == ProviderBenchmarkMeasurementStatus.Failed || m.Status == ProviderBenchmarkMeasurementStatus.Succeeded)
            && owned.Any(r => r.Id == m.ProviderBenchmarkRunId));
    }

    private static bool RetryAllowed(TestVideoState state) => state.Phase == "failed" &&
        (state.Diagnostic?.CanRetry ?? state.Error is "generation" or "paused" or "rejected" or "access" or "balance" or "limited");

    private static object ResultFor(ProviderBenchmarkMeasurement m)
    {
        var data = ModelTestLedger.Read(m);
        var review = m.Evidence.SingleOrDefault(x => x.EvidenceKey == ModelTestLedger.RatingKey);
        var statement = m.Evidence.SingleOrDefault(x => x.EvidenceKey == StatementKey)?.PayloadJson;
        return new {
            m.Id, m.ModelKey, data.Phase, data.Error, data.Tokens, data.UsageUsd, data.Diagnostic,
            canCheck = data.Ticket != null && (data.Phase is "failed" or "ready"), canRetry = RetryAllowed(data),
            statementUsd = statement == null ? null : JsonSerializer.Deserialize<TestStatement>(statement)?.BilledUsd,
            charge = JsonSerializer.Deserialize<TestVideoCharge>(m.ProvenanceJson!),
            seconds = m.OutputDurationMs / 1000, elapsedMs = m.GenerationLatencyMs ?? m.TotalLatencyMs,
            rating = review?.PayloadJson == null ? null : JsonSerializer.Deserialize<TestVideoRating>(review.PayloadJson)
        };
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var runs = await Owned().AsNoTracking().OrderByDescending(r => r.StartedAt).Take(30)
            .Include(x => x.Scenarios).ThenInclude(x => x.Measurements).ThenInclude(x => x.Evidence)
            .AsSplitQuery().ToListAsync(ct);
        return Ok(new {
            paused = ledger.Paused(), budget = ledger.Budget, reserved = await ledger.ReservedToday(ct),
            maxPromptCharacters = ModelTestProvider.MaxPromptCharacters,
            models = ModelTestProvider.Catalog.Select(m => new {
                m.Id, m.Name, m.Provider, m.Resolution, configured = ledger.Ready(m), perSecond = m.Estimate(1),
                promptLimit = provider.PromptLimit(m)
            }),
            runs = runs.Select(r => {
                var scenario = r.Scenarios.Single();
                return new {
                    r.Id, r.StartedAt, seconds = scenario.DurationSeconds, ratio = scenario.AspectRatio,
                    audio = scenario.HasNativeAudio, promptId = scenario.CharacteristicsHash[..10],
                    clips = scenario.Measurements.OrderBy(m => m.Id).Select(ResultFor)
                };
            })
        });
    }

    private BadRequestObjectResult Reject(string message) => BadRequest(new { error = new { message } });

    // Only the local diagnostic projection is updated. The supplier request is
    // a GET of the stored receipt. A lookup error must never overwrite the result.
    [HttpPost("{id:guid}/check-status")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CheckStatus(Guid id, [FromServices] ModelTestProvider provider, CancellationToken ct)
    {
        var m = await Closed(id).SingleOrDefaultAsync(ct);
        if (m == null) return NotFound();
        var state = ModelTestLedger.Read(m);
        var model = ModelTestProvider.Catalog.SingleOrDefault(x => x.Id == m.ModelKey);
        if (state.Ticket == null || model == null || !provider.Configured(model))
            return Reject("The original receipt or provider connection is unavailable.");
        ModelTestDiagnostic latest;
        try { latest = await provider.InspectAsync(model, state.Ticket, ct); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Reject("The provider could not verify this task. Its record may have expired. Previous results are unchanged.");
        }
        if (latest.BilledUsd == null && state.Diagnostic?.BilledUsd is decimal billed)
            latest = latest with { BilledUsd = billed };
        m.MetricsJson = JsonSerializer.Serialize(state with { Diagnostic = latest });
        await db.SaveChangesAsync(ct);
        return Ok(latest);
    }

    [HttpPut("{id:guid}/statement")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Statement(Guid id, TestStatement input, CancellationToken ct)
    {
        if (input.BilledUsd is < 0 or > 1000) return Reject("Check the statement amount in USD.");
        var m = await Closed(id).Where(x => x.Status == ProviderBenchmarkMeasurementStatus.Failed)
            .Include(x => x.Evidence).SingleOrDefaultAsync(ct);
        if (m == null) return NotFound();
        var evidence = m.Evidence.SingleOrDefault(x => x.EvidenceKey == StatementKey);
        if (evidence == null)
        {
            evidence = new() { Id = Guid.NewGuid(), ProviderBenchmarkMeasurementId = m.Id,
                EvidenceKey = StatementKey, EvidenceType = "review", Source = "platform-owner", CreatedAt = DateTime.UtcNow };
            db.ProviderBenchmarkEvidence.Add(evidence);
        }
        evidence.PayloadJson = JsonSerializer.Serialize(input);
        evidence.CapturedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(input);
    }

    [HttpPost("{id:guid}/retry-quote")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RetryQuote(Guid id, TestVideoInput input, CancellationToken ct)
    {
        var m = await Closed(id).Include(x => x.Scenario).SingleOrDefaultAsync(ct);
        if (m == null) return NotFound();
        if (!RetryAllowed(ModelTestLedger.Read(m))) return Reject("Check the original task before paying for another attempt.");
        if (!ModelTestProvider.Valid(input) || input.Models.Length != 1 || input.Models[0] != m.ModelKey ||
            ModelTestLedger.ScenarioHash(input) != m.Scenario.CharacteristicsHash)
            return Reject("Use the exact original prompt and settings. To edit them, start a new comparison.");
        return await Quote(input, ct);
    }

    [HttpPost("quote")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Quote(TestVideoInput input, CancellationToken ct)
    {
        if (!ModelTestProvider.Valid(input)) return Reject($"Check the models and settings. Enter up to {ModelTestProvider.MaxPromptCharacters} characters without double hyphen flags.");
        if (await ledger.Blocked(input, ct) is { } reason) return Reject(reason);
        var offer = ledger.Issue(Actor, input);
        return Ok(new { offer.Quote.Id, offer.Quote.ExpiresUtc, offer.Token, charges = ModelTestLedger.Prices(input) });
    }

    [HttpPost("run")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Run(ConfirmVideoTest request, CancellationToken ct)
    {
        if (!request.ConfirmPaid || !ModelTestProvider.Valid(request.Input)
            || ledger.Verify(Actor, request.Input, request.Token) is not { } quote)
            return Reject("Review the current prompt and prices, then confirm the paid comparison.");
        if (await ledger.Start(quote, request.Input, ct) is { } reason) return Reject(reason);
        return Ok(new { quote.Id });
    }

    [HttpGet("{id:guid}/video")]
    [Produces("video/mp4")]
    public async Task<IActionResult> Video(Guid id, [FromQuery] bool download, CancellationToken ct)
    {
        if (!await Results(id).AnyAsync(ct)) return NotFound();
        var stream = await files.OpenReadAsync(ModelTestLedger.PathFor(id), ct);
        if (stream == null) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(stream, "video/mp4", download ? $"test-{id:N}.mp4" : null, enableRangeProcessing: stream.CanSeek);
    }

    [HttpPut("{id:guid}/rating")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Rate(Guid id, TestVideoRating input, CancellationToken ct)
    {
        if (input.Realism is < 1 or > 5 || input.Motion is < 1 or > 5 || input.Adherence is < 1 or > 5 ||
            input.Audio is < 1 or > 5 || input.BilledUsd is < 0 or > 1000) return Reject("Check the ratings and billed cost.");
        var m = await Results(id).Include(x => x.Scenario).Include(x => x.Evidence).SingleOrDefaultAsync(ct);
        if (m == null) return NotFound();
        if (input.Audio.HasValue && m.Scenario.HasNativeAudio != true) return Reject("Audio was disabled for this test.");
        var evidence = m.Evidence.SingleOrDefault(x => x.EvidenceKey == ModelTestLedger.RatingKey);
        if (evidence == null)
        {
            evidence = new() { Id = Guid.NewGuid(), EvidenceKey = ModelTestLedger.RatingKey,
                EvidenceType = "review", Source = "platform-owner", CreatedAt = DateTime.UtcNow };
            evidence.ProviderBenchmarkMeasurementId = m.Id;
            db.ProviderBenchmarkEvidence.Add(evidence);
        }
        evidence.CapturedAt = DateTime.UtcNow;
        evidence.PayloadJson = JsonSerializer.Serialize(input);
        await db.SaveChangesAsync(ct);
        return Ok(input);
    }
}
