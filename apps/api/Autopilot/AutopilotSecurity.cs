using System.Security.Cryptography;
using System.Text;
using System.Globalization;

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
    AutopilotSignatureResult Verify(string? signatureHeader, string? timestampHeader, string payload, DateTime nowUtc);
    AutopilotSignatureResult VerifyMethodPathV2(
        string? signatureHeader,
        string? timestampHeader,
        ReadOnlyMemory<byte> rawBody,
        string? method,
        string? path,
        string? source,
        string? externalEventId,
        string? eventType,
        DateTime nowUtc);
    string ComputePayloadHash(string payload);
}

public sealed class AutopilotEventAuthenticator(AutopilotOptions options) : IAutopilotEventAuthenticator
{
    private readonly AutopilotOptions settings = options;

    public AutopilotSignatureResult Verify(string? signatureHeader, string? timestampHeader, string payload, DateTime nowUtc)
    {
        if (settings.RequireMethodPathV2Signatures)
            return AutopilotSignatureResult.Invalid("signature_v2_required");

        if (!settings.RequireSignedEvents)
            return AutopilotSignatureResult.ValidResult;

        if (signatureHeader?.TrimStart().StartsWith("v2=", StringComparison.Ordinal) == true)
            return AutopilotSignatureResult.Invalid("signature_version_missing");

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

        var secret = ResolveSecret();
        if (string.IsNullOrWhiteSpace(secret))
            return AutopilotSignatureResult.Invalid("signing_secret_unavailable");

        var expected = ComputeSignature(secret, timestampHeader!, payload);
        var provided = NormalizeSignature(signatureHeader!);
        if (provided.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected)))
            return AutopilotSignatureResult.Invalid("signature_mismatch");

        return AutopilotSignatureResult.ValidResult;
    }

    public AutopilotSignatureResult VerifyMethodPathV2(
        string? signatureHeader,
        string? timestampHeader,
        ReadOnlyMemory<byte> rawBody,
        string? method,
        string? path,
        string? source,
        string? externalEventId,
        string? eventType,
        DateTime nowUtc)
    {
        if (!settings.RequireSignedEvents && !settings.RequireMethodPathV2Signatures)
            return AutopilotSignatureResult.ValidResult;

        if (!settings.EnableMethodPathV2Signatures)
            return AutopilotSignatureResult.Invalid("signature_v2_disabled");

        if (!TryParseCanonicalUnixTimestamp(timestampHeader, out var unixSeconds, out var timestampFailure))
            return AutopilotSignatureResult.Invalid(timestampFailure);

        DateTime signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return AutopilotSignatureResult.Invalid("timestamp_invalid");
        }

        if ((nowUtc - signedAt).Duration() > TimeSpan.FromSeconds(Math.Max(30, settings.SignatureToleranceSeconds)))
            return AutopilotSignatureResult.Invalid("timestamp_out_of_tolerance");

        if (!string.Equals(method, "POST", StringComparison.Ordinal)
            || !string.Equals(path, "/api/autopilot/events", StringComparison.Ordinal)
            || !IsCanonicalLineValue(timestampHeader)
            || !IsCanonicalLineValue(source)
            || !IsCanonicalLineValue(externalEventId)
            || !IsCanonicalLineValue(eventType)
            || !string.Equals(source, source!.Trim(), StringComparison.Ordinal)
            || !string.Equals(externalEventId, externalEventId!.Trim(), StringComparison.Ordinal)
            || !string.Equals(eventType, eventType!.Trim(), StringComparison.Ordinal))
            return AutopilotSignatureResult.Invalid("signature_v2_metadata_invalid");

        if (string.IsNullOrEmpty(signatureHeader)
            || signatureHeader.Length != 67
            || !signatureHeader.StartsWith("v2=", StringComparison.Ordinal)
            || !IsLowerHex(signatureHeader.AsSpan(3)))
            return AutopilotSignatureResult.Invalid("signature_v2_format_invalid");

        var secret = ResolveSecret();
        if (string.IsNullOrWhiteSpace(secret))
            return AutopilotSignatureResult.Invalid("signing_secret_unavailable");

        var bodyDigest = Convert.ToHexString(SHA256.HashData(rawBody.Span)).ToLowerInvariant();
        var canonical = BuildMethodPathV2SigningInput(
            method!, path!, timestampHeader!, source!, externalEventId!, eventType!, bodyDigest);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), canonical);
        var provided = Convert.FromHexString(signatureHeader[3..]);
        if (!CryptographicOperations.FixedTimeEquals(provided, expected))
            return AutopilotSignatureResult.Invalid("signature_mismatch");

        return AutopilotSignatureResult.ValidResult;
    }

    public string ComputePayloadHash(string payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload ?? string.Empty))).ToLowerInvariant();

    private static string NormalizeSignature(string value)
    {
        var trimmed = value.Trim();
        var separator = trimmed.IndexOf('=');
        var raw = separator >= 0 ? trimmed[(separator + 1)..] : trimmed;
        return raw.Trim().ToLowerInvariant();
    }

    private static string ComputeSignature(string secret, string timestamp, string payload)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var material = $"{timestamp}.{payload}";
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    internal static byte[] BuildMethodPathV2SigningInput(
        string method,
        string path,
        string timestamp,
        string source,
        string externalEventId,
        string eventType,
        string bodySha256) => Encoding.ASCII.GetBytes(
            $"AUTOPILOT-EVENT-V2\n{method}\n{path}\n{timestamp}\n{source}\n{externalEventId}\n{eventType}\n{bodySha256}\n");

    private static bool TryParseCanonicalUnixTimestamp(string? value, out long unixSeconds, out string failure)
    {
        unixSeconds = 0;
        failure = "timestamp_missing";
        if (string.IsNullOrEmpty(value)) return false;
        if (value.Length > 1 && value[0] == '0')
        {
            failure = "timestamp_invalid";
            return false;
        }
        foreach (var character in value)
        {
            if (character is >= '0' and <= '9') continue;
            failure = "timestamp_invalid";
            return false;
        }
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out unixSeconds)
            || !string.Equals(unixSeconds.ToString(CultureInfo.InvariantCulture), value, StringComparison.Ordinal))
        {
            failure = "timestamp_invalid";
            return false;
        }

        try
        {
            _ = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            failure = string.Empty;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            failure = "timestamp_invalid";
            return false;
        }
    }

    private static bool IsCanonicalLineValue(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.All(character => character is >= (char)0x20 and <= (char)0x7e);

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (character is >= '0' and <= '9' or >= 'a' and <= 'f') continue;
            return false;
        }
        return true;
    }

    private string ResolveSecret() =>
        Environment.GetEnvironmentVariable(settings.SigningSecretEnvironmentVariable) ?? string.Empty;
}
