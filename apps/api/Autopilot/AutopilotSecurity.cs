using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Taslim.Api.Autopilot;

public sealed record AutopilotSignatureResult(bool Valid, string? FailureReason)
{
    public static readonly AutopilotSignatureResult ValidResult = new(true, null);

    public static AutopilotSignatureResult Invalid(string reason) => new(false, reason);
}

/// <summary>
/// Verifies the HMAC signature of an intake event and rejects replays.
/// The signing secret is read from a server-side environment variable only and
/// is never persisted, logged, or exposed through any contract.
/// </summary>
public interface IAutopilotEventAuthenticator
{
    AutopilotSignatureResult Verify(
        string? signatureHeader,
        string? timestampHeader,
        string payload,
        string sourceSystem,
        string externalEventId,
        string eventType,
        DateTime nowUtc);
    string ComputePayloadHash(string payload);
}

public sealed class AutopilotEventAuthenticator(AutopilotOptions options) : IAutopilotEventAuthenticator
{
    private readonly AutopilotOptions settings = options;

    public AutopilotSignatureResult Verify(
        string? signatureHeader,
        string? timestampHeader,
        string payload,
        string sourceSystem,
        string externalEventId,
        string eventType,
        DateTime nowUtc)
    {
        if (!settings.RequireSignedEvents)
            return AutopilotSignatureResult.ValidResult;

        if (string.IsNullOrWhiteSpace(signatureHeader))
            return AutopilotSignatureResult.Invalid("signature_missing");

        if (!long.TryParse(timestampHeader, out var unixSeconds))
            return AutopilotSignatureResult.Invalid("timestamp_missing");

        DateTime signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return AutopilotSignatureResult.Invalid("timestamp_invalid");
        }

        var skew = (nowUtc - signedAt).Duration();
        if (skew > TimeSpan.FromSeconds(Math.Max(30, settings.SignatureToleranceSeconds)))
            return AutopilotSignatureResult.Invalid("timestamp_out_of_tolerance");

        var provided = NormalizeSignature(signatureHeader!);
        if (provided is null)
            return AutopilotSignatureResult.Invalid("signature_format_invalid");

        var secret = ResolveSecret();
        if (string.IsNullOrWhiteSpace(secret))
            return AutopilotSignatureResult.Invalid("signing_secret_unavailable");

        var expected = ComputeSignature(secret, timestampHeader!, sourceSystem, externalEventId, eventType, payload);
        if (provided.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected)))
            return AutopilotSignatureResult.Invalid("signature_mismatch");

        return AutopilotSignatureResult.ValidResult;
    }

    public string ComputePayloadHash(string payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload ?? string.Empty))).ToLowerInvariant();

    private static string? NormalizeSignature(string value)
    {
        var trimmed = value.Trim();
        const string prefix = "sha256-v2=";
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        var raw = trimmed[prefix.Length..].Trim();
        if (raw.Length != 64 || raw.Any(character => !Uri.IsHexDigit(character))) return null;
        return raw.ToLowerInvariant();
    }

    private static string ComputeSignature(
        string secret,
        string timestamp,
        string sourceSystem,
        string externalEventId,
        string eventType,
        string payload)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var material = BuildSignatureMaterial(timestamp, sourceSystem, externalEventId, eventType, payload);
        return Convert.ToHexString(hmac.ComputeHash(material)).ToLowerInvariant();
    }

    private static byte[] BuildSignatureMaterial(
        string timestamp,
        string sourceSystem,
        string externalEventId,
        string eventType,
        string payload)
    {
        // Length-prefixed UTF-8 fields prevent delimiter ambiguity. The leading
        // domain/version tag deliberately makes the old timestamp.payload MAC
        // format incompatible; there is no insecure legacy fallback.
        var fields = new[] { "taslim.autopilot.event-signature.v2", timestamp, sourceSystem, externalEventId, eventType, payload ?? string.Empty };
        using var material = new MemoryStream();
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (var field in fields)
        {
            var bytes = Encoding.UTF8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            material.Write(length);
            material.Write(bytes);
        }
        return material.ToArray();
    }

    private string ResolveSecret() =>
        Environment.GetEnvironmentVariable(settings.SigningSecretEnvironmentVariable) ?? string.Empty;
}
