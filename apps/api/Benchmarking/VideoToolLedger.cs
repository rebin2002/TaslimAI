using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Settings = Taslim.Api.Files.FileOptions;
using Status = Taslim.Api.Benchmarking.ProviderBenchmarkMeasurementStatus;

namespace Taslim.Api.Benchmarking;

// Short-lived, single-object GET for the rendered silent reference only. Never sign an asset ID supplied by the browser.
public class VideoToolReferences(IOptions<Settings> options, IFileStorageService files)
{
    public virtual bool Ready => files is S3CompatibleFileStorageService && options.Value.IsS3Configured;
    internal static string Key(Guid id) => $"private/editor-staging/{id:N}-silent.mp4";
    public virtual async Task<string> Sign(Guid id)
    {
        if (!Ready || id == Guid.Empty) throw new InvalidOperationException();
        var s = options.Value;
        using var client = new AmazonS3Client(s.S3AccessKey, s.S3SecretKey, S3CompatibleFileStorageService.CreateConfig(s));
        return await client.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = s.S3Bucket,
            Key = Key(id),
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(30),
            ResponseHeaderOverrides = new() { ContentType = "video/mp4" }
        });
    }
}

public sealed class VideoToolLedger(TaslimDbContext db, ModelTestLedger budget, ModelTestProvider provider,
    IDataProtectionProvider protection, IFileStorageService storage, VideoToolReferences references,
    IConfiguration config, IOptions<MovieFinalAssemblyOptions> assembly)
{
    internal const string Definition = "owner-video-edit-v1";
    internal static string Owner(Guid actor) => $"{Definition}/{actor:N}/";
    private static string Original(Guid id) => $"private/editor-staging/{id:N}-original.mp4";
    internal static string Result(Guid id, bool alpha) => $"private/owner-video-edits/{id:N}." + (alpha ? "webm" : "mp4");
    private readonly IDataProtector signer = protection.CreateProtector("Taslim.VideoEditor.Quote.v1");
    private bool Enabled => references.Ready && config.GetValue<bool>("MovieVideoTools:OwnerPreview") &&
        config.GetValue("OwnerModelTests:Enabled", true) && !budget.Paused();
    internal bool Kit => Enabled && provider.KitReady;
    internal bool Generation => Enabled && ModelTestProvider.Catalog.Any(m => !m.Sand && budget.Ready(m));
    internal async Task<bool> Allowed(VideoToolOrder order, TestVideoCharge charge, CancellationToken ct) =>
        (order.Generation ? Generation && order.Model is { } model && budget.Ready(model) &&
            order.Prompt!.Length + 120 <= provider.PromptLimit(model) : Kit)
        && await budget.ReservedToday(ct) + charge.Reserve <= budget.Budget;

    internal static async Task<string> Fingerprint(Guid actor, VideoToolOrder order, TestVideoCharge price, string source, CancellationToken ct)
    {
        await using var file = File.OpenRead(source);
        var digest = await SHA256.HashDataAsync(file, ct);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { actor, order, price, digest })));
    }

    internal object Quote(Guid actor, string fingerprint, TestVideoCharge charge)
    {
        var offer = new TestVideoQuote(Guid.NewGuid(), actor, fingerprint, DateTime.UtcNow.AddMinutes(5));
        return new { offer.Id, offer.ExpiresUtc, charge.Estimate, charge.Reserve, token = signer.Protect(JsonSerializer.Serialize(offer)) };
    }

    internal TestVideoQuote? Verify(Guid actor, string fingerprint, string? token)
    {
        if (token is not { Length: > 0 and <= 2048 }) return null;
        try
        {
            var offer = JsonSerializer.Deserialize<TestVideoQuote>(signer.Unprotect(token));
            return offer != null && offer.Actor == actor && offer.Fingerprint == fingerprint && offer.ExpiresUtc > DateTime.UtcNow ? offer : null;
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException) { return null; }
    }

    internal IQueryable<ProviderBenchmarkMeasurement> Owned(Guid actor)
    {
        var prefix = Owner(actor);
        return db.ProviderBenchmarkMeasurements.AsNoTracking()
            .Where(m => m.Run.BenchmarkDefinition == Definition && m.Run.RunKey.StartsWith(prefix));
    }

    internal async Task<bool> Start(TestVideoQuote offer, VideoToolOrder order, TestVideoCharge charge,
        MovieVideoTools tools, ClipFacts facts, CancellationToken ct)
    {
        var id = offer.Id;
        if (await Owned(offer.Actor).AnyAsync(m => m.Id == id, ct)) return true;
        if (!await Allowed(order, charge, ct)) return false;
        await tools.SilentReference(ct);
        var silent = await tools.Probe(tools.Picture, ct);
        if (silent.Audio || Math.Abs(silent.Seconds - facts.Seconds) > .1m || silent.Short != facts.Short) return false;
        var now = DateTime.UtcNow;
        var run = new ProviderBenchmarkRun
        {
            Id = id,
            RunKey = Owner(offer.Actor) + id.ToString("N"),
            BenchmarkDefinition = Definition,
            FixtureManifestHash = offer.Fingerprint,
            StartedAt = now,
            CreatedAt = now
        };
        var scenario = new ProviderBenchmarkScenario
        {
            Id = Guid.NewGuid(),
            Run = run,
            ScenarioKey = order.Tool,
            FixtureRevision = "1",
            ShotType = order.Tool,
            CharacteristicsHash = offer.Fingerprint,
            DurationSeconds = (int)Math.Ceiling(facts.Seconds),
            CreatedAt = now,
            UpdatedAt = now
        };
        var m = new ProviderBenchmarkMeasurement
        {
            Id = id,
            Run = run,
            Scenario = scenario,
            MeasurementKey = order.Tool,
            ModelKey = order.Key,
            ProviderKey = order.Generation ? "BytePlus" : "MediaKit",
            EstimatedCostUsd = charge.Reserve,
            ProvenanceJson = JsonSerializer.Serialize(charge),
            MetricsJson = JsonSerializer.Serialize(new TestVideoState("submitting")),
            StartedAt = now,
            RecordedAt = now,
            Status = Status.Pending,
            AttemptNumber = 1
        };
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Serialize reservations with the existing comparison budget across replicas.
            if (db.Database.IsNpgsql()) await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(54021981)", ct);
            if (await Owned(offer.Actor).AnyAsync(x => x.Id == id, ct)) return true;
            if (offer.ExpiresUtc <= DateTime.UtcNow || !await Allowed(order, charge, ct)) return false;
            db.ProviderBenchmarkMeasurements.Add(m);
            db.AdminOperationAuditEvents.Add(new()
            {
                Id = Guid.NewGuid(),
                ActorUserId = offer.Actor,
                TargetId = id,
                TargetType = Definition,
                Action = "confirm_video_edit_test",
                Outcome = AdminOperationOutcomes.Succeeded,
                CreatedAt = now,
                AfterState = JsonSerializer.Serialize(new { order.Tool, charge.Estimate, charge.Reserve })
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        // A unique committed reservation owns exactly one POST. Browser cancellation cannot cause a resubmit.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        try
        {
            if (order.Generation)
            {
                await using var original = File.OpenRead(tools.Source);
                await storage.StoreAsync(Original(id), original, timeout.Token);
            }
            await using var silentFile = File.OpenRead(tools.Picture);
            await storage.StoreAsync(VideoToolReferences.Key(id), silentFile, timeout.Token);
            var signed = await references.Sign(id);
            if (!Enabled) throw new InvalidOperationException();
            var ticket = await provider.SubmitTool(order, signed, timeout.Token);
            m.MetricsJson = JsonSerializer.Serialize(new TestVideoState("queued", ticket));
        }
        catch (Exception) { ModelTestLedger.Finish(m, new("failed", Error: "submission")); }
        m.RecordedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return true;
    }

    private async Task Save(ProviderBenchmarkMeasurement m, string url, CancellationToken ct)
    {
        var id = m.Id;
        var alpha = m.MeasurementKey == "remove";
        using var tools = new MovieVideoTools(assembly);
        var compose = m.MeasurementKey is "edit" or "extend";
        var final = tools.Output(alpha);
        await provider.FetchTool(url, compose ? tools.Picture : final, alpha, ct);
        if (compose)
        {
            await using var original = await storage.OpenReadAsync(Original(id), ct) ?? throw new IOException();
            await using (var dest = File.Create(tools.Source)) await original.CopyToAsync(dest, ct);
            await tools.Compose(m.MeasurementKey == "extend", ct);
        }
        else if (alpha) await tools.ValidateMatte(final, ct);
        else if ((await tools.Probe(final, ct, true)).Audio) throw new InvalidDataException();
        await using var result = File.OpenRead(final);
        m.OutputBytes = result.Length;
        await storage.StoreAsync(Result(id, alpha), result, ct);
    }

    // A restart only repeats status retrieval, storage and local processing. Staging cleanup is retried independently.
    internal async Task Refresh(Guid id, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var due = now.AddSeconds(-11);
        var row = db.ProviderBenchmarkMeasurements.Where(x => x.Id == id && x.Status == Status.Pending &&
            x.Run.BenchmarkDefinition == Definition && x.RecordedAt <= due);
        var m = await row.SingleOrDefaultAsync(ct);
        if (m == null) return;
        var state = ModelTestLedger.Read(m);
        if (state.Ticket == null && m.StartedAt > now.AddMinutes(-2)) return;
        if (await row.ExecuteUpdateAsync(s => s.SetProperty(x => x.RecordedAt, now.AddMinutes(4)), ct) != 1) return;
        if (state.Ticket == null || m.StartedAt < now.AddHours(-12)) ModelTestLedger.Finish(m, state with { Phase = "failed", Error = "expired" });
        else
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(150));
                var result = await provider.ToolStatus(m.ModelKey, state.Ticket, timeout.Token);
                state = state with { Phase = result.State, Error = result.Error, Tokens = result.Tokens };
                if (result.State == "failed") ModelTestLedger.Finish(m, state);
                if (result.Url != null)
                {
                    await Save(m, result.Url, timeout.Token);
                    ModelTestLedger.Finish(m, state with { Phase = "ready" });
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                if (state.Phase == "saving" && ++m.RetryCount >= 3) ModelTestLedger.Finish(m, state with { Phase = "failed", Error = "transfer" });
            }
        }
        if (m.Status == Status.Pending) m.MetricsJson = JsonSerializer.Serialize(state);
        m.RecordedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    internal async Task Clean(CancellationToken ct)
    {
        var runs = await db.ProviderBenchmarkRuns.Where(r => r.BenchmarkDefinition == Definition &&
            r.Status == ProviderBenchmarkRunStatus.Running && !r.Scenarios.Any(s => s.Measurements.Any(m => m.Status == Status.Pending)))
            .Take(12).Include(x => x.Scenarios).ThenInclude(x => x.Measurements).ToListAsync(ct);
        foreach (var run in runs)
        {
            try
            {
                var m = run.Scenarios.Single().Measurements.Single();
                await storage.DeleteAsync(VideoToolReferences.Key(run.Id), ct);
                if (m.MeasurementKey is "edit" or "extend") await storage.DeleteAsync(Original(run.Id), ct);
                run.CompletedAt = DateTime.UtcNow;
                run.Status = m.Status == Status.Succeeded ? ProviderBenchmarkRunStatus.Completed : ProviderBenchmarkRunStatus.Failed;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Retry on the next tick. */ }
        }
        if (runs.Count > 0) await db.SaveChangesAsync(ct);
    }
}
