using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Taslim.Api.Files;
using Taslim.Api.Movies;

namespace Taslim.Api.Benchmarking;

public sealed record TestVideoModel(string Id, string Name, decimal Rate, bool FullHd = false)
{
    public bool Sand => Id == "magi-2";
    public string Provider => Sand ? "Sand AI" : "BytePlus";
    internal TestVideoModel ForAction() => Sand ? this : this with
    {
        FullHd = true, Rate = MovieOutputProfile.All.Single(p => p.Model == Id).FullHd!.Value
    };
    public string Resolution => Sand || FullHd ? "1080p" : "720p";
    public decimal Estimate(int seconds) => Sand ? Rate * seconds : Rate * (FullHd ? 48600m : 21600m) * seconds / 1000000m;
    public decimal? Metered(long? tokens, int? duration) => Sand
        ? duration is > 0 and <= 30 ? Rate * duration : null
        : tokens is > 0 and < 100000000 ? Rate * tokens / 1000000m : null;
}

public sealed record TestVideoInput(string Prompt, int Seconds, string Ratio, bool Audio, string[] Models, SoraniTrack? Sorani = null, ActionTrack? Action = null);
public sealed record TestSubmission(string? Ticket, string? Error = null, ModelTestDiagnostic? Diagnostic = null);
public sealed record TestProgress(string State, string? Url = null, long? Tokens = null, int? Duration = null,
    string? Error = null, long? LatencyMs = null, ModelTestDiagnostic? Diagnostic = null);

// Owner experiments only. Never registered with customer routing or the approved-frame pipeline.
public sealed partial class ModelTestProvider(HttpClient client, IConfiguration config, IProviderUrlPolicy policy)
{
    // 2026-12-22. BytePlus USD per million output tokens, without video input.
    // Sand AI real-time USD per generated second. These are list prices, before discounts.
    internal static readonly TestVideoModel[] Receipts = [
        new("dreamina-seedance-2-0-mini-260615", "Seedance 2.0 Mini", 3.50m),
        new("dreamina-seedance-2-0-fast-260128", "Seedance 2.0 Fast", 5.60m),
        new("dreamina-seedance-2-0-260128", "Seedance 2.0", 7.00m),
        new("dreamina-seedance-2-5-flash-261115", "Seedance 2.5 Flash", 7.00m),
        new("dreamina-seedance-2-5-260628", "Seedance 2.5", 10.70m),
        new("dreamina-seedance-2-6-flash-261215", "Seedance 2.6 Flash", 4.70m),
        new("dreamina-seedance-2-6-261215", "Seedance 2.6", 11.70m),
        new("magi-2", "MAGI-2", .08m)
    ];

    public static readonly TestVideoModel[] Catalog = Receipts
        .Where(m => MovieOutputProfile.All.Any(p => p.Model == m.Id)).ToArray();

    private string? Key(TestVideoModel model) => config[model.Sand ? "SAND_API_KEY" : "ProviderRouting:Seedance:ApiKey"];
    public bool Configured(TestVideoModel model) => !string.IsNullOrWhiteSpace(Key(model));

    public const int MaxPromptCharacters = 5_000;
    private const int MaxPromptUnits = 2 * MaxPromptCharacters;

    // Count Unicode code points just like the editor. Preserve the original text for quotes and dispatch.
    private static int Characters(string prompt) => prompt.EnumerateRunes().Count();

    public int PromptLimit(TestVideoModel model)
    {
        // Sand v2 allows 15,000 code points. BytePlus publishes writing guidance, not a smaller hard cap.
        var ceiling = Math.Min(MaxPromptCharacters, model.Sand ? 15_000 : MaxPromptCharacters);
        var setting = config[$"OwnerModelTests:PromptLimits:{model.Id}"];
        if (setting is null) return ceiling;
        return int.TryParse(setting, out var limit) && limit > 0 ? Math.Min(limit, ceiling) : 0;
    }

    public string? PromptError(TestVideoInput input)
    {
        var count = Characters(input.Prompt);
        foreach (var model in Catalog.Where(m => input.Models.Contains(m.Id)))
        {
            var limit = PromptLimit(model);
            if (limit == 0) return $"Check the prompt limit configured for {model.Name}.";
            if (count > limit) return $"{model.Name} accepts up to {limit} characters. Shorten the prompt or deselect this model.";
        }
        return null;
    }

    public static bool Valid(TestVideoInput? input) =>
        input is { Seconds: 5 or 8 or 10, Ratio: "16:9" or "9:16", Models.Length: >= 1,
            Prompt.Length: > 0 and <= MaxPromptUnits } && !string.IsNullOrWhiteSpace(input.Prompt)
        && Characters(input.Prompt) <= MaxPromptCharacters
        && (input.Action is null || (input.Seconds == 10 && !input.Audio && input.Sorani == null
            && input.Action.MovieId != Guid.Empty && input.Action.Revision is { Length: 64 }))
        && (input.Sorani is null || (input.Audio && input.Models is ["magi-2"]
            && SoraniTrack.Known(input.Sorani.Voice) && input.Sorani.Proof is { Length: > 0 and <= 2048 }
            && SoraniTrack.Duration(input.Sorani.Wav) is >= 2 and var duration && duration <= input.Seconds))
        && input.Models.Length <= Catalog.Length
        && !input.Prompt.Contains("--", StringComparison.Ordinal)
        && input.Models.Distinct(StringComparer.Ordinal).Count() == input.Models.Length
        && input.Models.All(id => Catalog.Any(m => m.Id == id));

    private static string Endpoint(TestVideoModel model) => model.Sand
        ? "https://api.sand.ai/v2/generations"
        : "https://ark.ap-southeast.bytepluses.com/api/v3/contents/generations/tasks";

    private static string? Field(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static long? Number(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static bool ValidTicket(TestVideoModel m, string? ticket) =>
        ticket is { Length: > 0 and <= 200 } && (m.Sand
            ? long.TryParse(ticket, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 && ticket[0] != '0'
            : ticket.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    private async Task<(int Code, JsonElement Body)> CallAsync(TestVideoModel model, HttpRequestMessage request, CancellationToken ct)
    {
        if (!Configured(model)) throw new InvalidOperationException();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key(model)!.Trim());
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await response.Content.LoadIntoBufferAsync(256 * 1024).WaitAsync(ct);
        JsonElement data;
        try { data = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct)); }
        catch (JsonException) { data = default; }
        return ((int)response.StatusCode, data);
    }

    public async Task<TestSubmission> SubmitAsync(TestVideoModel model, TestVideoInput input, CancellationToken ct,
        byte[]? approvedVoice = null)
    {
        if (input.Action == null ? approvedVoice != null : approvedVoice is not { Length: > 44 and <= 1500000 })
            throw new InvalidOperationException();
        if (!Valid(input) || !input.Models.Contains(model.Id) || !Catalog.Contains(model) || !Configured(model)
            || PromptError(input) != null)
            throw new InvalidOperationException();
        if (input.Action != null) model = model.ForAction();
        var parts = new List<object> { new { type = "text", text = input.Prompt } };
        if ((input.Sorani?.Wav ?? (model.Sand ? approvedVoice : null)) is { } reference)
        {
            string? assetId;
            try { assetId = await UploadTrack(model, reference, ct); }
            catch (Exception) { return new(null, "reference"); }
            if (assetId == null) return new(null, "reference");
            parts.Add(new { type = "reference_audio", audio = new { assetId } });
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(model));
        request.Content = model.Sand
            ? JsonContent.Create(new {
                model = model.Id, parts,
                duration = input.Seconds, aspectRatio = input.Ratio, resolution = model.Resolution,
                generateAudio = input.Audio, enhancePrompt = false
            })
            : JsonContent.Create(new {
                model = model.Id, content = new[] { new { type = "text", text = input.Prompt } },
                duration = input.Seconds, ratio = input.Ratio, resolution = model.Resolution, generate_audio = input.Audio
            });
        var (code, body) = await CallAsync(model, request, ct);
        var id = Field(body, "id") ?? (model.Sand ? Number(body, "id")?.ToString(CultureInfo.InvariantCulture) : null);
        if (code is >= 200 and < 300 && id != null && ValidTicket(model, id)) return new(id);
        // Sand may have accepted a job even when the create response was an error.
        if (model.Sand && body.ValueKind == JsonValueKind.Object)
        {
            var error = body.TryGetProperty("error", out var err) ? err : body;
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("details", out var details)
                && Field(details, "generation_id") is { } existing && ValidTicket(model, existing)) return new(existing);
        }
        return new(null, code switch {
            401 or 403 => "access", 402 => "balance", 429 => "limited",
            400 or 404 or 422 => "rejected", _ => "unknown"
        }, ModelTestDiagnostic.Read(body, code is 400 or 401 or 402 or 403 or 404 or 422 or 429 ? "rejected" : "unknown", code));
    }

    // No creation, output download or fallback submission is possible here.
    private async Task<(JsonElement Body, ModelTestDiagnostic Diagnostic)> StatusAsync(
        TestVideoModel model, string ticket, CancellationToken ct)
    {
        if (!ValidTicket(model, ticket) || !Receipts.Contains(model)) throw new InvalidDataException();
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint(model) + "/" + ticket);
        var (code, body) = await CallAsync(model, request, ct);
        if (code != 200 || (Field(body, "id") ?? (model.Sand ? Number(body, "id")?.ToString(CultureInfo.InvariantCulture) : null)) != ticket ||
            (Field(body, "model") is { } actual && actual != model.Id)) throw new InvalidDataException();
        var status = Field(body, "status");
        if (status is not ("queued" or "pending" or "running" or "processing" or "failed" or "canceled" or "cancelled" or "expired" or "succeeded"))
            throw new InvalidDataException();
        return (body, ModelTestDiagnostic.Read(body, status, ticket: ticket));
    }

    public async Task<ModelTestDiagnostic> InspectAsync(TestVideoModel model, string ticket, CancellationToken ct) =>
        (await StatusAsync(model, ticket, ct)).Diagnostic;

    public async Task<TestProgress> PollAsync(TestVideoModel model, string ticket, CancellationToken ct, bool action = false)
    {
        var (body, diagnostic) = await StatusAsync(model, ticket, ct);
        switch (diagnostic.Status)
        {
            case "queued": case "pending": return new("queued");
            case "running": case "processing": return new("rendering");
            case "failed": case "canceled": case "cancelled": case "expired": return new("failed", Error: "generation", Diagnostic: diagnostic);
            case "succeeded":
                if (!body.TryGetProperty(model.Sand ? "output" : "content", out var output)) throw new InvalidDataException();
                var url = Field(output, model.Sand ? "videoUrl" : "video_url");
                var spec = model.Sand ? output : body;
                if (url == null || (Field(spec, "resolution") is { } resolution && resolution != (action ? "1080p" : model.Resolution) ||
                    (action && Number(spec, "duration") is long seconds && seconds != 10)))
                    throw new InvalidDataException();
                var tokens = body.TryGetProperty("usage", out var usage) ? Number(usage, "completion_tokens") : null;
                var latency = (Number(body, "updated_at") - Number(body, "created_at")) * 1000;
                return new("saving", url, tokens, (int?)Number(spec, "duration"),
                    LatencyMs: latency is > 0 and < 86400000 ? latency : null, Diagnostic: diagnostic);
            default: throw new InvalidDataException();
        }
    }

    // Never persist, return to the browser or log temporary supplier URLs. Bearer tokens
    // live only on the two fixed-host API requests above. The HTTP handler pins DNS.
    public async Task<long> SaveAsync(string url, IFileStorageService storage, string path, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Port != 443 || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) throw new InvalidDataException();
        await policy.EnsureSafeAsync(uri, ct);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        const int limit = 64 * 1024 * 1024;
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentLength > limit
            || response.Content.Headers.ContentType?.MediaType is not ("video/mp4" or "application/octet-stream" or null))
            throw new InvalidDataException();
        await response.Content.LoadIntoBufferAsync(limit).WaitAsync(ct);
        await using var data = await response.Content.ReadAsStreamAsync(ct);
        var header = new byte[12];
        await data.ReadExactlyAsync(header, ct);
        if (!data.CanSeek || !header.AsSpan(4, 4).SequenceEqual("ftyp"u8)) throw new InvalidDataException();
        var size = data.Length;
        data.Position = 0;
        await storage.StoreAsync(path, data, ct);
        return size;
    }
}
