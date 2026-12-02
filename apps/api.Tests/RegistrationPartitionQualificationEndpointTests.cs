using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Taslim.Api.Infrastructure;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Isolated, loopback-only Kestrel acceptance for the temporary qualification GET.
/// The clients use distinct local TCP source addresses; this never calls Railway,
/// registration, persistence, billing, or a provider.
/// </summary>
public sealed class RegistrationPartitionQualificationEndpointTests
{
    private const string AccessToken = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string TagKey = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    [Fact]
    public async Task Staging_GET_emits_only_an_opaque_tag_for_the_actual_Kestrel_peer()
    {
        await using var app = await StartKestrelAsync("Staging", enabled: true);
        var address = GetBoundAddress(app);
        using var clientA = CreateClient(address, IPAddress.Parse("127.0.0.2"));
        using var clientB = CreateClient(address, IPAddress.Parse("127.0.0.3"));

        var tagA = await ReadTagAsync(clientA, "198.51.100.11", "client-a-cookie");
        var samePeerTag = await ReadTagAsync(clientA, "203.0.113.99", "different-user-cookie");
        var tagB = await ReadTagAsync(clientB, "198.51.100.11", "client-b-cookie");

        Assert.Equal(tagA, samePeerTag);
        Assert.NotEqual(tagA, tagB);
        Assert.Matches("^[0-9a-f]{32}$", tagA);
        Assert.Matches("^[0-9a-f]{32}$", tagB);
        Assert.DoesNotContain("127.0.0.2", tagA, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.3", tagB, StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100.11", tagA, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.99", samePeerTag, StringComparison.Ordinal);
        Assert.DoesNotContain("cookie", tagA, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Invalid_bearer_is_hidden_and_only_GET_is_mapped()
    {
        await using var app = await StartKestrelAsync("Staging", enabled: true);
        var address = GetBoundAddress(app);
        using var client = CreateClient(address, IPAddress.Parse("127.0.0.2"));

        using var unauthorized = await client.GetAsync(RegistrationPartitionQualificationEndpoint.Route);
        Assert.Equal(HttpStatusCode.NotFound, unauthorized.StatusCode);
        Assert.Equal("no-store", unauthorized.Headers.CacheControl?.ToString());

        using var invalid = new HttpRequestMessage(HttpMethod.Get, RegistrationPartitionQualificationEndpoint.Route);
        invalid.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new string('0', 64));
        using var invalidResponse = await client.SendAsync(invalid);
        Assert.Equal(HttpStatusCode.NotFound, invalidResponse.StatusCode);
        Assert.Equal("no-store", invalidResponse.Headers.CacheControl?.ToString());

        using var post = new HttpRequestMessage(HttpMethod.Post, RegistrationPartitionQualificationEndpoint.Route);
        post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        using var postResponse = await client.SendAsync(post);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postResponse.StatusCode);
    }

    [Fact]
    public async Task Production_environment_does_not_map_the_temporary_endpoint_even_if_flagged()
    {
        await using var app = await StartKestrelAsync("Production", enabled: true);
        var address = GetBoundAddress(app);
        using var client = CreateClient(address, IPAddress.Parse("127.0.0.2"));
        using var request = new HttpRequestMessage(HttpMethod.Get, RegistrationPartitionQualificationEndpoint.Route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static async Task<string> ReadTagAsync(HttpClient client, string forwardedFor, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, RegistrationPartitionQualificationEndpoint.Route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        request.Headers.Add("X-Qualification-Test", "must-not-be-reflected");
        request.Headers.Add("Cookie", cookie);

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("no-cache", string.Join(",", response.Headers.Pragma));
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);

        var tag = await response.Content.ReadAsStringAsync();
        Assert.Matches(new Regex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant), tag);
        Assert.DoesNotContain(forwardedFor, tag, StringComparison.Ordinal);
        Assert.DoesNotContain(cookie, tag, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-be-reflected", tag, StringComparison.Ordinal);
        Assert.DoesNotContain(AccessToken, tag, StringComparison.Ordinal);
        return tag;
    }

    private static async Task<WebApplication> StartKestrelAsync(string environmentName, bool enabled)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environmentName,
            ApplicationName = typeof(RegistrationPartitionQualificationEndpointTests).Assembly.FullName,
        });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port: 0));
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [RegistrationPartitionQualificationEndpoint.EnabledVariable] = enabled ? "true" : "false",
            [RegistrationPartitionQualificationEndpoint.AccessTokenVariable] = AccessToken,
            [RegistrationPartitionQualificationEndpoint.TagKeyVariable] = TagKey,
        });

        var app = builder.Build();
        RegistrationPartitionQualificationEndpoint.MapIfEnabled(app);
        await app.StartAsync();
        return app;
    }

    private static Uri GetBoundAddress(WebApplication app)
    {
        var addresses = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?.Addresses;
        return new Uri(Assert.Single(addresses ?? []));
    }

    private static HttpClient CreateClient(Uri destination, IPAddress localAddress)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(localAddress, port: 0));
                    await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };

        return new HttpClient(handler)
        {
            BaseAddress = destination,
            Timeout = TimeSpan.FromSeconds(10),
        };
    }
}
