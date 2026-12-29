using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Files;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Status = Taslim.Api.Benchmarking.ProviderBenchmarkMeasurementStatus;

namespace Taslim.Api.Benchmarking;

public sealed record TestVideoRating(int Realism, int Motion, int Adherence, int? Audio, decimal? BilledUsd);
public sealed record TestVideoCharge(string Id, decimal Estimate, decimal Reserve);
public sealed record TestVideoQuote(Guid Id, Guid Actor, string Fingerprint, DateTime ExpiresUtc);
public sealed record TestVideoState(string Phase, string? Ticket = null, string? Error = null,
    long? Tokens = null, decimal? UsageUsd = null, ModelTestDiagnostic? Diagnostic = null, string? Voice = null, string? Timing = null, bool Action = false);

public sealed class ModelTestLedger(TaslimDbContext db, IConfiguration config, IDataProtectionProvider protection,
    ModelTestProvider provider, IFileStorageService storage, IServiceScopeFactory scopes, ActionComparison action)
{
    public const string Definition = "owner-video-test-v1";
    public const string RatingKey = "owner-review";
    private readonly IDataProtector signer = protection.CreateProtector("Taslim.OwnerVideoTest.Quote.v1");
    public decimal Budget => Math.Clamp(config.GetValue("OwnerModelTests:DailyLimitUsd", 30m), 0m, 10000m);
    public static string PathFor(Guid id) => $"private/owner-model-tests/{id:N}.mp4";
    public static string VoicePath(Guid id) => $"private/owner-model-tests/{id:N}.wav";
    public bool SoraniReady => provider.HasSorani && Ready(ModelTestProvider.Catalog.Single(m => m.Sand));
    public bool ValidTrack(Guid actor, TestVideoInput input) => input.Sorani == null ||
        (SoraniReady && input.Sorani.Matches(protection, actor));

    public static string OwnerKey(Guid actor) => $"{Definition}/{actor:N}/";

    public static TestVideoState Read(ProviderBenchmarkMeasurement m) =>
        JsonSerializer.Deserialize<TestVideoState>(m.MetricsJson!)!;

    public static TestVideoCharge Charge(TestVideoModel model, int seconds)
    {
        var cost = model.Estimate(seconds);
        return new(model.Id, cost, model.Sand ? cost : decimal.Ceiling(cost * 110m) / 100m);
    }

    public static TestVideoCharge[] Prices(TestVideoInput input) => ModelTestProvider.Catalog
        .Where(m => input.Models.Contains(m.Id)).Select(m => Charge(input.Action == null ? m : m.ForAction(), input.Seconds)).ToArray();

    // The protected offer contains no prompt. Its fingerprint binds the exact request,
    // prices and reservation. A consumed comparison ID cannot cause another supplier POST.
    private static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    public static string ScenarioHash(TestVideoInput input) =>
        input.Action != null ? Digest(new { input.Prompt, input.Seconds, input.Ratio, input.Action }) :
        input.Sorani is { } track
            ? Digest(new { input.Prompt, input.Seconds, input.Ratio, input.Audio, track.Voice, track.Wav })
            : Digest(new { input.Prompt, input.Seconds, input.Ratio, input.Audio });
    private static string Fingerprint(TestVideoInput input) => Digest(new { input, prices = Prices(input) });

    public (TestVideoQuote Quote, string Token) Issue(Guid actor, TestVideoInput input)
    {
        var quote = new TestVideoQuote(Guid.NewGuid(), actor, Fingerprint(input), DateTime.UtcNow.AddMinutes(5));
        return (quote, signer.Protect(JsonSerializer.Serialize(quote)));
    }

    public TestVideoQuote? Verify(Guid actor, TestVideoInput input, string? token)
    {
        if (token is not { Length: > 0 and <= 2048 }) return null;
        try
        {
            var quote = JsonSerializer.Deserialize<TestVideoQuote>(signer.Unprotect(token));
            return quote != null && quote.Actor == actor && quote.ExpiresUtc > DateTime.UtcNow &&
                quote.Fingerprint == Fingerprint(input) ? quote : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException) { return null; }
    }

    public int PromptLimit(TestVideoModel model) => provider.PromptLimit(model);

    public bool Ready(TestVideoModel model) => provider.Configured(model) && storage is not UnconfiguredFileStorageService
        && config.GetValue("OwnerModelTests:Enabled", true);
    public bool Paused() => Paused(db);
    private static bool Paused(TaslimDbContext context) => context.ProviderRoutePolicies.AsNoTracking()
        .Where(p => p.Department == "all" || p.Department == "movie-video")
        .AsEnumerable().Any(p => ProviderRouting.Decode(p).Mode == "Paused");

    public async Task<decimal> ReservedToday(CancellationToken ct)
    {
        var day = DateTime.UtcNow.Date;
        var holds = await db.ProviderBenchmarkMeasurements.AsNoTracking()
            .Where(m => m.Run.BenchmarkDefinition == Definition && m.StartedAt >= day)
            .Select(m => m.EstimatedCostUsd).ToListAsync(ct);
        // Keep uncertain and failed submissions reserved for this UTC day.
        return holds.Sum(v => v ?? 0m);
    }

    public async Task<string?> Blocked(TestVideoInput input, CancellationToken ct)
    {
        if (provider.PromptError(input) is { } error) return error;
        if (Paused()) return "Video generation is paused in Provider selection.";
        if (ModelTestProvider.Catalog.Any(m => input.Models.Contains(m.Id) && !Ready(m)))
            return "A selected provider or private clip storage is unavailable.";
        if (await ReservedToday(ct) + Prices(input).Sum(x => x.Reserve) > Budget)
            return "This comparison would exceed the testing budget for today (UTC).";
        return null;
    }

    public async Task<string?> Start(TestVideoQuote quote, TestVideoInput input, CancellationToken ct)
    {
        if (!ValidTrack(quote.Actor, input)) return "Preview the Sorani voice again before confirming.";
        var runKey = OwnerKey(quote.Actor) + quote.Id.ToString("N");
        if (await db.ProviderBenchmarkRuns.AnyAsync(x => x.RunKey == runKey, ct)) return null;
        if (await action.Prepare(quote.Actor, input, true, ct) is not { } prepared) return ActionComparison.ReviewError;
        var now = DateTime.UtcNow;
        var scenario = new ProviderBenchmarkScenario {
            Id = Guid.NewGuid(), ScenarioKey = input.Action != null ? ActionComparison.Scenario : input.Sorani == null ? "text-to-video" : "sorani-audio-reference", FixtureRevision = "1",
            CharacteristicsHash = ScenarioHash(input),
            ShotType = "text-to-video", DurationSeconds = input.Seconds, AspectRatio = input.Ratio,
            ReferenceFrameCount = 0, HasNativeAudio = input.Audio, CreatedAt = now, UpdatedAt = now
        };
        var run = new ProviderBenchmarkRun {
            Id = quote.Id, RunKey = runKey, BenchmarkDefinition = Definition, HarnessVersion = "2026-12-21",
            FixtureManifestHash = quote.Fingerprint, StartedAt = now, CreatedAt = now, Scenarios = [scenario]
        };
        var models = ModelTestProvider.Catalog.Where(m => input.Models.Contains(m.Id)).ToArray();
        foreach (var model in models)
        {
            var price = Charge(input.Action == null ? model : model.ForAction(), input.Seconds);
            scenario.Measurements.Add(new ProviderBenchmarkMeasurement {
                Id = Guid.NewGuid(), Run = run, Scenario = scenario, MeasurementKey = model.Id,
                ModelKey = model.Id, ProviderKey = model.Provider, StartedAt = now, RecordedAt = now,
                AttemptNumber = 1, Status = Status.Pending, EstimatedCostUsd = price.Reserve,
                ProvenanceJson = JsonSerializer.Serialize(price),
                MetricsJson = JsonSerializer.Serialize(new TestVideoState("submitting", Voice: input.Sorani?.Voice, Action: input.Action != null))
            });
        }

        // Single installation-wide admission lock. Never hold a DB transaction over HTTP.
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            if (db.Database.IsNpgsql())
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(54021981)", ct);
            if (await db.ProviderBenchmarkRuns.AnyAsync(x => x.RunKey == runKey, ct)) return null;
            if (quote.ExpiresUtc <= DateTime.UtcNow) return "Quote expired. Review the test again.";
            if (await Blocked(prepared.Input, ct) is { } reason) return reason;
            db.ProviderBenchmarkRuns.Add(run);
            db.AdminOperationAuditEvents.Add(new() {
                Id = Guid.NewGuid(), ActorUserId = quote.Actor, TargetId = run.Id, TargetType = Definition,
                Action = "confirm_owner_video_test", Outcome = AdminOperationOutcomes.Succeeded, CreatedAt = now,
                AfterState = JsonSerializer.Serialize(new { Models = input.Models, ReserveUsd = Prices(input).Sum(c => c.Reserve) })
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        // Only the request that inserted the unique run reaches this point. A browser
        // disconnect must not discard a supplier receipt or cause an automatic retry.
        await Task.WhenAll(scenario.Measurements.Select(m => Dispatch(m.Id, models.Single(x => x.Id == m.ModelKey), prepared.Input, prepared.Voice)));
        return null;
    }

    private async Task Dispatch(Guid id, TestVideoModel model, TestVideoInput input, byte[]? voice)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = services.GetRequiredService<TaslimDbContext>();
        var channel = services.GetRequiredService<ModelTestProvider>();
        var m = await context.ProviderBenchmarkMeasurements.SingleAsync(x => x.Id == id);
        TestSubmission receipt;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(input.Sorani == null && voice == null ? 25 : 55));
            if ((voice ?? input.Sorani?.Wav) is { } wav)
            {
                await using var audio = new MemoryStream(wav, writable: false);
                await services.GetRequiredService<IFileStorageService>().StoreAsync(VoicePath(id), audio, timeout.Token);
            }
            receipt = Paused(context)
                ? new(null, "paused") : await channel.SubmitAsync(model, input, timeout.Token, voice);
        }
        catch (Exception) { receipt = new(null, "unknown"); }
        var data = new TestVideoState(receipt.Ticket == null ? "failed" : "queued", receipt.Ticket, receipt.Error, Diagnostic: receipt.Diagnostic, Voice: input.Sorani?.Voice, Action: input.Action != null);
        m.MetricsJson = JsonSerializer.Serialize(data);
        m.RecordedAt = DateTime.UtcNow;
        if (receipt.Ticket == null) Finish(m, data);
        await context.SaveChangesAsync();
    }

    public static void Finish(ProviderBenchmarkMeasurement m, TestVideoState state)
    {
        m.CompletedAt = DateTime.UtcNow;
        m.TotalLatencyMs = (long)(m.CompletedAt.Value - m.StartedAt).TotalMilliseconds;
        m.Status = state.Phase == "ready" ? Status.Succeeded : Status.Failed;
        m.ErrorCode = state.Error;
        m.MetricsJson = JsonSerializer.Serialize(state);
    }

    public async Task Refresh(Guid id, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var due = now.AddSeconds(-11);
        var row = db.ProviderBenchmarkMeasurements.Where(x => x.Id == id && x.Status == Status.Pending &&
            x.Run.BenchmarkDefinition == Definition && x.RecordedAt <= due);
        var m = await row.SingleOrDefaultAsync(ct);
        if (m == null) return;
        var state = Read(m);
        if (state.Ticket == null && m.StartedAt > now.AddMinutes(-2)) return;
        // Lease the read across replicas. A process restart can only repeat a status GET.
        var leaseUntil = now.AddMinutes(state.Action ? 4 : 2);
        if (await row.ExecuteUpdateAsync(s => s.SetProperty(x => x.RecordedAt, leaseUntil), ct) != 1) return;
        var model = ModelTestProvider.Receipts.Single(x => x.Id == m.ModelKey);
        if (state.Ticket == null || m.StartedAt < now.AddHours(-24))
            Finish(m, state with { Phase = "failed", Error = "unknown" });
        else
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(90));
                var progress = await provider.PollAsync(model, state.Ticket, timeout.Token, state.Action);
                state = state with { Phase = progress.State, Error = progress.Error, Diagnostic = progress.Diagnostic };
                if (progress.State == "failed") Finish(m, state);
                if (progress.Url != null)
                {
                    m.GenerationLatencyMs ??= progress.LatencyMs ?? (long)(DateTime.UtcNow - m.StartedAt).TotalMilliseconds;
                    m.OutputDurationMs = progress.Duration * 1000;
                    state = state with { Tokens = progress.Tokens, UsageUsd = (state.Action ? model.ForAction() : model).Metered(progress.Tokens, progress.Duration) };
                    m.OutputBytes = await provider.SaveAsync(progress.Url, storage, PathFor(m.Id), timeout.Token);
                    // A timing failure must never turn a successful provider render into a failed job.
                    if (state.Action)
                        state = state with { Timing = await action.Mix(id, m.OutputBytes.Value, ct) };
                    if (model.Sand && state.Voice is "Zana" or "Bahar")
                        state = state with { Timing = await SoraniTiming.PrepareAsync(storage, id, ct) };
                    Finish(m, state with { Phase = "ready" });
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                state = state with { Error = state.Phase == "saving" ? "transfer" : "poll" };
            }
            if (m.Status == Status.Pending) m.MetricsJson = JsonSerializer.Serialize(state);
        }
        m.RecordedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}

// No generation is ever initiated in this worker. Reopening a result or restarting
// the service can only recover a receipt, download an output or update local status.
public sealed class ModelTestMonitor(IServiceScopeFactory scopes, ILogger<ModelTestMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(6));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await Tick(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { log.LogWarning("Video test status check postponed. No new submissions."); }
        }
    }

    public async Task Tick(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var due = DateTime.UtcNow.AddSeconds(-11);
        var runs = db.ProviderBenchmarkRuns.Where(r => r.BenchmarkDefinition == ModelTestLedger.Definition &&
            r.Status == ProviderBenchmarkRunStatus.Running);
        var ids = await db.ProviderBenchmarkMeasurements.Where(m => m.Status == Status.Pending &&
            m.RecordedAt <= due && runs.Any(r => r.Id == m.ProviderBenchmarkRunId))
            .OrderBy(m => m.RecordedAt).Select(m => m.Id).Take(16).ToListAsync(ct);
        await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
            async (id, token) => {
                await using var child = scopes.CreateAsyncScope();
                await child.ServiceProvider.GetRequiredService<ModelTestLedger>().Refresh(id, token);
            });
        var finished = await runs.Where(r => !r.Scenarios.Any(s => s.Measurements.Any(m => m.Status == Status.Pending)))
            .Include(r => r.Scenarios).ThenInclude(s => s.Measurements).Take(20).ToListAsync(ct);
        foreach (var run in finished)
        {
            run.CompletedAt = DateTime.UtcNow;
            run.Status = run.Scenarios.Any(s => s.Measurements.Any(m => m.Status == Status.Succeeded))
                ? ProviderBenchmarkRunStatus.Completed : ProviderBenchmarkRunStatus.Failed;
        }
        if (finished.Count > 0) await db.SaveChangesAsync(ct);
    }
}
