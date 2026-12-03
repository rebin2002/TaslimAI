using System.Net;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Taslim.Api.Infrastructure;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class RegistrationPartitionDigestTests
{
    private const string RegistrationPartitionPrefix = "registration:peer:";

    private static string RegistrationKey(HttpContext context)
    {
        var method = typeof(RateLimiting).GetMethod(
            "RegistrationPartition",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (string?)method!.Invoke(null, [context])
            ?? throw new InvalidOperationException("RegistrationPartition returned no key.");
    }

    private static HttpContext CreateContext(
        IPAddress? peer,
        string? connectionId = null,
        string? userId = null,
        string? forwardedFor = null)
    {
        var context = new DefaultHttpContext
        {
            User = userId is null
                ? new ClaimsPrincipal(new ClaimsIdentity(authenticationType: null))
                : new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, userId)], "test")),
        };
        context.Connection.RemoteIpAddress = peer;
        context.Connection.Id = connectionId ?? string.Empty;
        if (forwardedFor is not null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        return context;
    }

    [Fact]
    public void Registration_key_is_keyed_from_immediate_peer_and_survives_signup_authentication()
    {
        var peer = IPAddress.Parse("203.0.113.91");
        var anonymous = CreateContext(
            peer,
            connectionId: "request-before-signup",
            forwardedFor: "198.51.100.1");
        var authenticated = CreateContext(
            peer,
            connectionId: "request-after-signup",
            userId: "newly-registered-user",
            forwardedFor: "192.0.2.200");

        var key = RegistrationKey(anonymous);
        Assert.Equal(key, RegistrationKey(authenticated));
        Assert.StartsWith(RegistrationPartitionPrefix, key, StringComparison.Ordinal);
        Assert.DoesNotContain(peer.ToString(), key, StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100.1", key, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.200", key, StringComparison.Ordinal);

        var digest = key[RegistrationPartitionPrefix.Length..];
        Assert.Equal(32, digest.Length);
        Assert.Matches("^[0-9a-f]{32}$", digest);
    }

    [Fact]
    public void Registration_key_normalizes_ipv4_mapped_transport_peers()
    {
        var plain = RegistrationKey(CreateContext(IPAddress.Parse("203.0.113.92")));
        var mapped = RegistrationKey(CreateContext(IPAddress.Parse("::ffff:203.0.113.92")));

        Assert.Equal(plain, mapped);
        Assert.DoesNotContain("203.0.113.92", mapped, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_peer_registration_requests_share_one_key_across_connections_and_users()
    {
        var first = RegistrationKey(CreateContext(
            peer: null,
            connectionId: "server-connection-one",
            forwardedFor: "203.0.113.1"));
        var second = RegistrationKey(CreateContext(
            peer: null,
            connectionId: "server-connection-two",
            userId: "registered-user",
            forwardedFor: "198.51.100.2"));

        Assert.Equal("registration:peerless", first);
        Assert.Equal(first, second);
    }
}
