using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Taslim.Api.Tests;

/// <summary>
/// Gives the shared in-memory integration fixture an explicit same-host peer.
/// This is test-only transport setup; peerless fail-closed behavior has a separate
/// test that deliberately leaves RemoteIpAddress null.
/// </summary>
public sealed class TestServerPeerStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(nextMiddleware => context =>
        {
            context.Connection.RemoteIpAddress ??= IPAddress.Loopback;
            return nextMiddleware(context);
        });
        next(app);
    };
}
