using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed class ElevenMovieVoice(HttpClient client, IConfiguration config,
    IOptions<MovieDialogueVoiceOptions> settings, TaslimDbContext db) : IMovieDialogueVoiceProvider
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
        if (duration <= 0 || pcm.Length % 2 != 0 || duration > request.EndMilliseconds - request.StartMilliseconds)
            throw new MovieDialogueVoiceOutputInvalidException(new(Key, "eleven_v4", text.Length, null, pcm.Length, cost,
                null, (int)clock.ElapsedMilliseconds, "duration_invalid", false, Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Estimated));
        var wav = Wave(pcm);
        return new(wav, "audio/wav", "wav", duration, new("eleven_v4", text.Length, wav.Length, (int)clock.ElapsedMilliseconds,
            cost, null, UsageCurrencies.Usd, UsageCostBasis.Estimated));
    }

    // Stock samples only. Never forward a provider credential on a second request or follow arbitrary URLs.
    internal async Task<byte[]?> SampleAsync(string id, CancellationToken ct)
    {
        var voice = MovieCastVoices.Find(id);
        var policy = await SpeechPolicy.ReadAsync(db, ct);
        if (voice?.Provider != Key || !policy.ElevenEnabled || policy.DisabledVoices.Contains(id) || !EstimateCost(100).IsKnown)
            return null;
        using var query = new HttpRequestMessage(HttpMethod.Get, $"https://api.elevenlabs.io/v1/voices/{voice.Voice}");
        query.Headers.Add("xi-api-key", config["ELEVENLABS_API_KEY"]!.Trim());
        using var metadata = await client.SendAsync(query, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!metadata.IsSuccessStatusCode) return null;
        await metadata.Content.LoadIntoBufferAsync(256 * 1024);
        using var json = System.Text.Json.JsonDocument.Parse(await metadata.Content.ReadAsByteArrayAsync(ct));
        if (!json.RootElement.TryGetProperty("preview_url", out var url) || url.ValueKind != System.Text.Json.JsonValueKind.String ||
            !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var sample) || sample.Scheme != "https" ||
            !sample.IsDefaultPort || sample.UserInfo.Length != 0 ||
            !(sample.Host == "storage.googleapis.com" && sample.AbsolutePath.StartsWith("/eleven-public-prod/", StringComparison.Ordinal)
              || sample.Host == "cdn.elevenlabs.io")) return null;
        using var audio = await client.GetAsync(sample, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!audio.IsSuccessStatusCode || audio.Content.Headers.ContentType?.MediaType is not ("audio/mpeg" or "audio/mp3" or "application/octet-stream")) return null;
        await audio.Content.LoadIntoBufferAsync(3 * 1024 * 1024);
        return await audio.Content.ReadAsByteArrayAsync(ct);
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
