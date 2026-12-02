using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Taslim.Api.Infrastructure;

/// <summary>
/// Temporary, read-only qualification surface for a disposable Railway staging service.
/// It is not mapped outside Staging and requires two independently generated secrets.
/// </summary>
public static class RegistrationPartitionQualificationEndpoint
{
    public const string Route = "/_qualification/registration-partition-tag";
    public const string EnabledVariable = "TASLIM_REGISTRATION_PARTITION_QUALIFICATION_ENABLED";
    public const string AccessTokenVariable = "TASLIM_REGISTRATION_PARTITION_QUALIFICATION_TOKEN";
    public const string TagKeyVariable = "TASLIM_REGISTRATION_PARTITION_TAG_KEY";

    private const int SecretBytes = 32;

    public static void MapIfEnabled(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // A separate ASPNETCORE_ENVIRONMENT=Staging fence prevents these temporary
        // controls from activating on production even if variables are copied by mistake.
        if (!app.Environment.IsStaging()
            || !string.Equals(app.Configuration[EnabledVariable], "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var accessToken = DecodeSecret(app.Configuration[AccessTokenVariable], AccessTokenVariable);
        var tagKey = DecodeSecret(app.Configuration[TagKeyVariable], TagKeyVariable);
        if (CryptographicOperations.FixedTimeEquals(accessToken, tagKey))
            throw new InvalidOperationException("The temporary access token and equality-tag key must be distinct secrets.");

        var expectedTokenHash = SHA256.HashData(accessToken);
        CryptographicOperations.ZeroMemory(accessToken);
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            CryptographicOperations.ZeroMemory(tagKey);
            CryptographicOperations.ZeroMemory(expectedTokenHash);
        });

        app.MapGet(Route, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";

            if (!HasValidBearerToken(context, expectedTokenHash))
            {
                // Do not disclose whether the optional route is mapped.
                return Results.NotFound();
            }

            var tag = RateLimiting.RegistrationPartitionEqualityTag(context, tagKey);
            return Results.Text(tag, "text/plain", Encoding.ASCII);
        }).AllowAnonymous();
    }

    private static byte[] DecodeSecret(string? hexValue, string variableName)
    {
        if (hexValue is null || hexValue.Length != SecretBytes * 2)
            throw new InvalidOperationException($"{variableName} must be a 32-byte hexadecimal secret.");

        try
        {
            var value = Convert.FromHexString(hexValue);
            if (value.Length != SecretBytes)
                throw new InvalidOperationException($"{variableName} must be a 32-byte hexadecimal secret.");
            return value;
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException($"{variableName} must be a 32-byte hexadecimal secret.", exception);
        }
    }

    private static bool HasValidBearerToken(HttpContext context, byte[] expectedTokenHash)
    {
        if (context.Request.Headers.Authorization.Count != 1
            || !AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(), out var credentials)
            || !string.Equals(credentials.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || credentials.Parameter is null
            || credentials.Parameter.Length != SecretBytes * 2)
        {
            return false;
        }

        byte[] suppliedToken;
        try
        {
            suppliedToken = Convert.FromHexString(credentials.Parameter);
        }
        catch (FormatException)
        {
            return false;
        }

        var suppliedHash = SHA256.HashData(suppliedToken);
        return CryptographicOperations.FixedTimeEquals(suppliedHash, expectedTokenHash);
    }
}
