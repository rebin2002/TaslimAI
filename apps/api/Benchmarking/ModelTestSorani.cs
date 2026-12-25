using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Taslim.Api.Benchmarking;

// Only a server-issued preview can be forwarded. No remote URLs, provider IDs or
// arbitrary uploads from a browser are accepted as reference material.
public sealed record SoraniPreviewInput(string Voice, string Dialogue);
public sealed record SoraniTrack(string Voice, byte[] Wav, string Proof)
{
    public const int MaxBytes = 1_200_000;
    public static bool Known(string? voice) => voice is "Zana" or "Bahar";
    public static bool ValidLine(string? line) => line is { Length: > 0 and <= 500 }
        && !string.IsNullOrWhiteSpace(line) && !line.Contains('[') && !line.Contains(']');

    public static double Duration(byte[]? bytes)
    {
        if (bytes is not { Length: >= 44 and <= MaxBytes }) return 0;
        var data = bytes.AsSpan();
        if (!data[..4].SequenceEqual("RIFF"u8) || !data[8..12].SequenceEqual("WAVE"u8)) return 0;
        int rate = 0, block = 0;
        for (var pos = 12; pos <= data.Length - 8;)
        {
            var id = data.Slice(pos, 4);
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[(pos + 4)..]);
            pos += 8;
            if (id.SequenceEqual("data"u8) && length == -1) length = data.Length - pos;
            if (length < 0 || length > data.Length - pos) return 0;
            var chunk = data.Slice(pos, length);
            if (id.SequenceEqual("fmt "u8) && length >= 16)
            {
                int codec = BinaryPrimitives.ReadUInt16LittleEndian(chunk);
                int channels = BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
                block = BinaryPrimitives.ReadUInt16LittleEndian(chunk[12..]);
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]);
                if (codec is not (1 or 3) || channels is not (1 or 2) || rate is < 8000 or > 96000 ||
                    bits is not (8 or 16 or 24 or 32) || block != channels * bits / 8) return 0;
            }
            if (id.SequenceEqual("data"u8) && block > 0 && length % block == 0)
                return (double)length / block / rate;
            pos += length + (length & 1);
        }
        return 0;
    }

    private static string Binding(Guid actor, string voice, byte[] wav) =>
        $"{actor:N}/{voice}/{Convert.ToHexString(SHA256.HashData(wav))}";

    public static SoraniTrack Issue(IDataProtectionProvider keys, Guid actor, string voice, byte[] wav)
    {
        var signer = keys.CreateProtector("Taslim.OwnerVideoTest.Sorani.v1").ToTimeLimitedDataProtector();
        return new(voice, wav, signer.Protect(Binding(actor, voice, wav), TimeSpan.FromMinutes(30)));
    }

    public bool Matches(IDataProtectionProvider keys, Guid actor)
    {
        if (Proof is not { Length: > 0 and <= 2048 } || !Known(Voice) || Wav is not { Length: > 0 and <= MaxBytes }) return false;
        try
        {
            return keys.CreateProtector("Taslim.OwnerVideoTest.Sorani.v1").ToTimeLimitedDataProtector()
                .Unprotect(Proof) == Binding(actor, Voice, Wav);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return false; }
    }
}

public sealed partial class ModelTestProvider
{
    public bool HasSorani => !string.IsNullOrWhiteSpace(config["KURDISH_TTS_KEY"]);

    public async Task<byte[]> PreviewSorani(SoraniPreviewInput input, CancellationToken ct)
    {
        if (!HasSorani || !SoraniTrack.Known(input.Voice) || !SoraniTrack.ValidLine(input.Dialogue))
            throw new InvalidOperationException();
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://www.kurdishtts.com/api/tts-proxy");
        request.Headers.Add("x-api-key", config["KURDISH_TTS_KEY"]!.Trim());
        request.Content = JsonContent.Create(new {
            text = input.Dialogue, speaker_id = input.Voice == "Zana" ? "global_1" : "global_2",
            model_version = "v6", dialect = "sorani", speed = 1.0, format = "wav"
        });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(SoraniTrack.MaxBytes).WaitAsync(ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<string?> UploadTrack(TestVideoModel model, byte[] wav, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.sand.ai/v1/assets");
        var audio = new ByteArrayContent(wav);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        request.Content = new MultipartFormDataContent { { audio, "file", "sorani.wav" } };
        var (code, body) = await CallAsync(model, request, ct);
        if (code is < 200 or >= 300) return null;
        var id = Number(body, "id")?.ToString(CultureInfo.InvariantCulture) ?? Field(body, "id");
        return ValidTicket(model, id) ? id : null;
    }
}
