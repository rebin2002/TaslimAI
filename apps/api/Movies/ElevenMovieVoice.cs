using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed class ElevenMovieVoice(HttpClient client, IConfiguration config,
    IOptions<MovieDialogueVoiceOptions> settings, TaslimDbContext db, IMemoryCache? samples = null,
    ILogger<ElevenMovieVoice>? logger = null) : IMovieDialogueVoiceProvider
{
    public string Key => "elevenlabs";
    internal static string Provider(string? id, string fallback) =>
        MovieCastVoices.Find(id)?.Provider == "elevenlabs" ? "elevenlabs" : fallback;

    // Auto matches the tested studio settings. Directions are optional and never replace the script.
    internal static string Spoken(string text, string? accent, string? voice) =>
        Provider(voice, "") == "elevenlabs" && accent is not (null or "" or "Sorani")
            ? $"[strong {accent.Replace(" (experimental)", "")} accent] {text}" : text;

    public GenerationCostEstimate EstimateCost(int textCharacters)
    {
        if (!settings.Value.Enabled || string.IsNullOrWhiteSpace(config["ELEVENLABS_API_KEY"]) ||
            textCharacters is <= 0 or > 2000)
            return GenerationCostEstimate.Unknown("movie_dialogue_price_unavailable");
        const decimal rate = .00008m;
        var usd = textCharacters * rate;
        return new(true, usd, UsageCurrencies.Usd, "eleven-v4-20261226", null, "elevenlabs",
            [new(GenerationCostDimension.VoiceCharacters, textCharacters, "characters", rate, usd, "eleven_v4")]);
    }

    public async Task<MovieDialogueVoiceProviderResult> GenerateAsync(MovieDialogueVoiceProviderRequest request, CancellationToken cancellationToken = default)
    {
        var voice = MovieCastVoices.Find(request.CastVoiceId);
        var policy = await SpeechPolicy.ReadAsync(db, cancellationToken);
        var text = Spoken(request.Text, request.Dialect, request.CastVoiceId);
        if (voice?.Provider != Key || !policy.ElevenEnabled || policy.DisabledVoices.Contains(voice.Id)
            || !policy.Allows(MovieSpeech.Code(request.Language), request.Dialect)
            || EstimateCost(text.Length).AmountUsd is not decimal cost || request.TakeId is not Guid id)
            throw new MovieDialogueVoiceProviderUnavailableException();

        // Claim exactly once, including when the provider accepts a POST but the response is lost.
        var claimed = await db.MovieDialogueTakes.Where(t => t.Id == id && t.ProviderTaskId == null &&
            t.MovieDialogueLineId == request.MovieDialogueLineId && t.DialogueLine.Text == request.Text &&
            t.DialogueLine.MovieCharacter!.CastVoiceId == request.CastVoiceId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ProviderTaskId, Guid.Empty), cancellationToken);
        if (claimed != 1) throw new MovieDialogueVoiceProviderUnavailableException();
        var clock = Stopwatch.StartNew();
        using var message = new HttpRequestMessage(HttpMethod.Post, "https://api.elevenlabs.io/v1/text-to-dialogue?output_format=pcm_24000")
        {
            Content = JsonContent.Create(new { model_id = "eleven_v4", inputs = new[] { new { text, voice_id = voice.Voice } } })
        };
        message.Headers.Add("xi-api-key", config["ELEVENLABS_API_KEY"]!.Trim());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode) throw new MovieDialogueVoiceProviderUnavailableException();
        var limit = Math.Min(10 * 1048576, settings.Value.MaxOutputBytes);
        var content = response.Content;
        if (content.Headers.ContentType?.MediaType is not ("audio/pcm" or "audio/x-pcm" or "application/octet-stream" or "audio/raw" or "audio/l16")
            || content.Headers.ContentLength > limit - 44) throw new MovieDialogueVoiceOutputInvalidException();
        await content.LoadIntoBufferAsync(limit - 44);
        var pcm = await content.ReadAsByteArrayAsync(timeout.Token);
        var duration = (pcm.Length + 47) / 48;
        if (duration <= 0 || pcm.Length % 2 != 0 || duration > settings.Value.MaxDurationMilliseconds)
            throw new MovieDialogueVoiceOutputInvalidException(new(Key, "eleven_v4", text.Length, null, pcm.Length, cost,
                null, (int)clock.ElapsedMilliseconds, "duration_invalid", false, Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Estimated));
        var wav = Wave(pcm);
        return new(wav, "audio/wav", "wav", duration, new("eleven_v4", text.Length, wav.Length, (int)clock.ElapsedMilliseconds,
            cost, null, UsageCurrencies.Usd, UsageCostBasis.Estimated));
    }

    // These samples are free stock recordings. Check policy before serving even a cached clip.
    internal async Task<byte[]?> SampleAsync(string id, CancellationToken ct)
    {
        var voice = MovieCastVoices.Find(id);
        var policy = await SpeechPolicy.ReadAsync(db, ct);
        if (voice?.Provider != Key || !policy.ElevenEnabled || policy.DisabledVoices.Contains(id) || !EstimateCost(100).IsKnown)
            return null;

        return await ReadRecordingAsync(voice, ct);
    }

    private static readonly SemaphoreSlim CatalogRefresh = new(1, 1);
    private static string SampleKey(MovieCastVoice voice) => "movie:sample:" + voice.Voice;

    // Keep existing cast IDs resolvable even if the library has withdrawn a sample.
    // Only offer an intermittent or new listing after validating its real audio.
    internal async Task<IReadOnlySet<string>> CheckListingsAsync(IEnumerable<MovieCastVoice> candidates, CancellationToken ct)
    {
        var optional = candidates.Where(v => v.Provider == Key && v.CheckPreview).ToArray();
        var playable = new HashSet<string>(StringComparer.Ordinal);
        if (samples is null || optional.Length == 0 || !EstimateCost(100).IsKnown) return playable;
        bool Known(MovieCastVoice v) => samples.TryGetValue(SampleKey(v), out _);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (optional.Any(v => !Known(v)))
            {
                await CatalogRefresh.WaitAsync(budget.Token);
                try
                {
                    // No scoped database access inside the parallel work. Cache a negative
                    // result briefly to avoid repeatedly looking up an unavailable ID.
                    await Parallel.ForEachAsync(optional.Where(v => !Known(v)), new ParallelOptions
                    {
                        MaxDegreeOfParallelism = 3, CancellationToken = budget.Token
                    }, async (v, token) =>
                    {
                        if (await ReadRecordingAsync(v, token) is null)
                            samples.Set<byte[]?>(SampleKey(v), null, TimeSpan.FromMinutes(5));
                    });
                }
                finally { CatalogRefresh.Release(); }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        foreach (var voice in optional)
            if (samples.TryGetValue(SampleKey(voice), out byte[]? audio) && audio is { Length: > 0 })
                playable.Add(voice.Id);
        return playable;
    }

    private async Task<byte[]?> ReadRecordingAsync(MovieCastVoice voice, CancellationToken ct)
    {
        var cacheKey = SampleKey(voice);
        if (samples is not null && samples.TryGetValue(cacheKey, out byte[]? cached)) return cached;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        // Library voices can be usable without belonging to the account's saved voices.
        // A name-only search can bury the chosen voice behind many namesakes.
        var name = Uri.EscapeDataString(voice.Id["eleven:".Length..]);
        var tried = new HashSet<Uri>();
        string[] paths = voice.CheckPreview ?
            [$"v1/shared-voices?search={voice.Voice}&include_custom_rates=false&page_size=10"] : [
            $"v1/shared-voices?search={voice.Voice}&page_size=10",
            $"v1/shared-voices?category=high_quality&search={name}&page_size=100",
            $"v1/shared-voices?search={name}&page_size=100",
            $"v2/voices?high_quality=true&search={name}&page_size=100",
            $"v1/voices/{voice.Voice}"
        ];
        foreach (var path in paths)
        {
            try
            {
                using var query = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/" + path);
                query.Headers.Add("xi-api-key", config["ELEVENLABS_API_KEY"]!.Trim());
                using var metadata = await client.SendAsync(query, HttpCompletionOption.ResponseHeadersRead, token);
                if (metadata.StatusCode == System.Net.HttpStatusCode.TooManyRequests) return null;
                if (!metadata.IsSuccessStatusCode) continue;
                await metadata.Content.LoadIntoBufferAsync(2 * 1024 * 1024);
                using var json = JsonDocument.Parse(await metadata.Content.ReadAsByteArrayAsync(token));
                foreach (var sample in PreviewUrls(json.RootElement, voice.Voice))
                {
                    if (tried.Count >= 4) break;
                    if (!tried.Add(sample)) continue;
                    // The client disallows redirects. Never send the API key to the CDN.
                    using var audio = await client.GetAsync(sample, HttpCompletionOption.ResponseHeadersRead, token);
                    if (!audio.IsSuccessStatusCode || audio.Content.Headers.ContentLength > 3 * 1024 * 1024) continue;
                    await audio.Content.LoadIntoBufferAsync(3 * 1024 * 1024);
                    var bytes = await audio.Content.ReadAsByteArrayAsync(token);
                    if (SampleType(bytes) is null)
                    {
                        logger?.LogWarning("Unrecognized stock voice sample {Voice} ({MediaType}, {Size} bytes)",
                            voice.Id, audio.Content.Headers.ContentType?.MediaType, bytes.Length);
                        continue;
                    }
                    samples?.Set(cacheKey, bytes, TimeSpan.FromMinutes(20));
                    return bytes;
                }
                if (tried.Count >= 4) break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
            catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException) { continue; }
        }
        if (!voice.CheckPreview) logger?.LogWarning("No playable stock preview for {Voice}. Tried {Count} recordings.", voice.Id, tried.Count);
        return null;
    }

    // Validate media bytes rather than trusting the CDN's file suffix or Content-Type.
    internal static string? SampleType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("ID3"u8) || (bytes.Length >= 4 && bytes[0] == 0xff && (bytes[1] & 0xe0) == 0xe0))
            return "audio/mpeg";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
            return "audio/wav";
        if (bytes.StartsWith("OggS"u8)) return "audio/ogg";
        if (bytes.StartsWith("fLaC"u8)) return "audio/flac";
        if (bytes.Length >= 12 && bytes.Slice(4, 8).SequenceEqual("ftypM4A "u8)) return "audio/mp4";
        return null;
    }

    internal static IEnumerable<Uri> PreviewUrls(JsonElement root, string voiceId)
    {
        if (root.ValueKind != JsonValueKind.Object) yield break;
        if (root.TryGetProperty("voices", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray())
                foreach (var url in Match(entry)) yield return url;
        }
        else foreach (var url in Match(root)) yield return url;

        IEnumerable<Uri> Match(JsonElement entry)
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("voice_id", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() != voiceId) yield break;
            if (TrustedUrl(entry) is { } primary) yield return primary;
            // Verified language variants are recordings of this same library voice.
            if (entry.TryGetProperty("verified_languages", out var variants) && variants.ValueKind == JsonValueKind.Array)
                foreach (var variant in variants.EnumerateArray())
                    if (TrustedUrl(variant) is { } recording) yield return recording;
        }

        static Uri? TrustedUrl(JsonElement entry)
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("preview_url", out var url) || url.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var sample) || sample.Scheme != "https" ||
                !sample.IsDefaultPort || sample.UserInfo.Length != 0) return null;
            return (sample.Host == "storage.googleapis.com" && sample.AbsolutePath.StartsWith("/eleven-public-prod/", StringComparison.Ordinal)
                || sample.Host == "cdn.elevenlabs.io") ? sample : null;
        }
    }

    internal static byte[] Wave(byte[] pcm)
    {
        using var output = new MemoryStream(44 + pcm.Length);
        using var writer = new BinaryWriter(output);
        writer.Write("RIFF"u8); writer.Write(36 + pcm.Length); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(24000); writer.Write(48000);
        writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(pcm.Length); writer.Write(pcm);
        return output.ToArray();
    }
}
