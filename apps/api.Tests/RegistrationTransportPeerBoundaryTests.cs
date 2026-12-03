using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Taslim.Api.Infrastructure;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Registration transport-boundary checks. The null-peer case is a fail-closed
/// in-memory control. The socket case is an isolated, loopback-only proxy-to-API
/// rehearsal using synthetic source addresses; it does not call the production
/// endpoint, create accounts, or establish Railway's deployed peer topology.
/// </summary>
public sealed class RegistrationTransportPeerBoundaryTests
{
    private const string RegistrationPolicy = "registration";

    [Fact]
    public async Task Missing_transport_peer_uses_one_shared_strict_budget_and_returns_429()
    {
        var executed = new ConcurrentQueue<bool>();
        using var host = await CreatePeerlessProbeHostAsync(executed);
        using var firstClient = host.GetTestClient();
        using var secondClient = host.GetTestClient();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var response = await firstClient.PostAsync("/probe/register", content: null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var firstRejected = await firstClient.PostAsync("/probe/register", content: null);
        Assert.Equal(HttpStatusCode.TooManyRequests, firstRejected.StatusCode);
        Assert.Contains("RATE_LIMITED", await firstRejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("60", string.Join(",", firstRejected.Headers.GetValues("Retry-After")));

        // A second client with the same absent transport identity must not receive
        // another generous same-host window or a private per-client unknown bucket.
        using var secondRejected = await secondClient.PostAsync("/probe/register", content: null);
        Assert.Equal(HttpStatusCode.TooManyRequests, secondRejected.StatusCode);
        Assert.Equal(10, executed.Count);
    }

    [Fact]
    public async Task Private_proxy_forwards_two_synthetic_client_sockets_as_its_real_api_peer()
    {
        var apiPeers = new ConcurrentQueue<string?>();
        var proxyPeers = new ConcurrentQueue<string?>();
        var accepted = 0;

        using var api = CreateLoopbackApp(services => services.AddRateLimiter(RateLimiting.Configure));
        api.UseRouting();
        api.UseRateLimiter();
        api.MapPost("/api/auth/register", (HttpContext context) =>
        {
            var peer = context.Connection.RemoteIpAddress;
            apiPeers.Enqueue(peer?.ToString());
            Interlocked.Increment(ref accepted);
            // Test-only stand-in: this handler records no user or workspace and
            // deliberately performs no provisioning or persistence.
            return Results.Json(new TransportProbeResult(
                peer?.ToString(),
                peer is not null && IPAddress.IsLoopback(peer),
                Provisioned: false));
        }).RequireRateLimiting(RegistrationPolicy);
        await api.StartAsync();
        var apiAddress = GetBoundAddress(api);

        using var proxyToApi = CreateBoundHttpClient(apiAddress, IPAddress.Loopback);
        using var proxy = CreateLoopbackApp();
        proxy.MapPost("/api/auth/register", async (HttpContext context) =>
        {
            proxyPeers.Enqueue(context.Connection.RemoteIpAddress?.ToString());

            using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(apiAddress, "/api/auth/register"))
            {
                Content = new StreamContent(context.Request.Body),
            };
            if (MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType))
                upstreamRequest.Content.Headers.ContentType = contentType;

            // No forwarding identity header is copied or generated. The API's
            // rate-limit key is therefore its actual immediate TCP socket peer.
            using var upstreamResponse = await proxyToApi.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                context.RequestAborted);
            context.Response.StatusCode = (int)upstreamResponse.StatusCode;
            if (upstreamResponse.Content.Headers.ContentType is not null)
                context.Response.ContentType = upstreamResponse.Content.Headers.ContentType.ToString();
            await upstreamResponse.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        });
        await proxy.StartAsync();
        var proxyAddress = GetBoundAddress(proxy);

        using var syntheticClientA = CreateBoundHttpClient(proxyAddress, IPAddress.Parse("127.0.0.2"));
        using var syntheticClientB = CreateBoundHttpClient(proxyAddress, IPAddress.Parse("127.0.0.3"));

        using var responseA = await syntheticClientA.PostAsJsonAsync(
            "/api/auth/register",
            new { displayName = "Synthetic QA A", email = "synthetic-a@example.invalid" });
        using var responseB = await syntheticClientB.PostAsJsonAsync(
            "/api/auth/register",
            new { displayName = "Synthetic QA B", email = "synthetic-b@example.invalid" });

        Assert.Equal(HttpStatusCode.OK, responseA.StatusCode);
        Assert.Equal(HttpStatusCode.OK, responseB.StatusCode);

        var resultA = await responseA.Content.ReadFromJsonAsync<TransportProbeResult>();
        var resultB = await responseB.Content.ReadFromJsonAsync<TransportProbeResult>();
        Assert.NotNull(resultA);
        Assert.NotNull(resultB);
        Assert.False(resultA!.Provisioned);
        Assert.False(resultB!.Provisioned);
        Assert.True(resultA.ApiPeerLoopback);
        Assert.True(resultB.ApiPeerLoopback);
        Assert.Equal(resultA.ApiPeer, resultB.ApiPeer);
        Assert.Equal(2, Volatile.Read(ref accepted));

        var observedProxyPeers = proxyPeers.ToArray();
        Assert.Equal(2, observedProxyPeers.Length);
        Assert.Contains("127.0.0.2", observedProxyPeers);
        Assert.Contains("127.0.0.3", observedProxyPeers);

        var observedApiPeers = apiPeers.ToArray();
        Assert.Equal(2, observedApiPeers.Length);
        Assert.All(observedApiPeers, peer => Assert.Equal("127.0.0.1", peer));
    }

    private static async Task<IWebHost> CreatePeerlessProbeHostAsync(ConcurrentQueue<bool> executed)
    {
        var host = new WebHostBuilder()
            .UseEnvironment(Environments.Development)
            .UseTestServer()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddRateLimiter(RateLimiting.Configure);
            })
            .Configure(app =>
            {
                // Explicitly model a connection for which the host exposes no
                // RemoteIpAddress. No request header can fill in this value.
                app.Use(next => context =>
                {
                    context.Connection.RemoteIpAddress = null;
                    return next(context);
                });

                app.UseRouting();
                app.UseRateLimiter();
                app.UseEndpoints(endpoints =>
                    endpoints.MapPost("/probe/register", () =>
                    {
                        executed.Enqueue(true);
                        return Results.Ok(new { probe = true });
                    }).RequireRateLimiting(RegistrationPolicy));
            })
            .Build();

        await host.StartAsync();
        return host;
    }

    private static WebApplication CreateLoopbackApp(Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ApplicationName = typeof(RegistrationTransportPeerBoundaryTests).Assembly.FullName,
        });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port: 0));
        builder.Logging.ClearProviders();
        configureServices?.Invoke(builder.Services);
        return builder.Build();
    }

    private static Uri GetBoundAddress(WebApplication app)
    {
        var addresses = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = Assert.Single(addresses ?? []);
        return new Uri(address);
    }

    private static HttpClient CreateBoundHttpClient(Uri destination, IPAddress localAddress)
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
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    private sealed record TransportProbeResult(string? ApiPeer, bool ApiPeerLoopback, bool Provisioned);
}
