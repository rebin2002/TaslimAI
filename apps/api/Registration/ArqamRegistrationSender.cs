using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Taslim.Api.Registration;

// The ARQAM project controls delivery channels. Use only a dedicated TaslimAI project.
public sealed class ArqamRegistrationSender(HttpClient client, IOptions<PhoneRegistrationOptions> options) : IRegistrationSender
{
    public async Task<bool> SendAsync(string phone, string code, CancellationToken ct)
    {
        if (!options.Value.Ready) return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://otp.arqam.tech/api/sms/otp");
            request.Headers.Add("X-API-Key", options.Value.ApiKey);
            request.Content = JsonContent.Create(new { phoneNumber = phone, otpCode = code });
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK) return false;
            using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = result.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True
                && root.TryGetProperty("messageId", out var id) && id.ValueKind == JsonValueKind.String
                && Guid.TryParse(id.GetString(), out var messageId) && messageId != Guid.Empty
                && root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                && string.Equals(status.GetString(), "sent", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException
            or FormatException or IOException)
        {
            // Never log a number, code, key, raw response or provider exception.
            return false;
        }
    }
}
