using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Taslim.Api.Tests;

public sealed partial class MovieClipCollisionApiFactory
{
    private IHost? runtime;

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var testServer = builder.Build();
        builder.ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0"));
        runtime = builder.Build();
        runtime.Start();
        testServer.Start();
        return testServer;
    }

    public HttpClient OpenSocket()
    {
        _ = Services;
        var addresses = runtime!.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        var address = new Uri(addresses.Addresses.Single());
        if (!address.IsLoopback) throw new InvalidOperationException("Expected a loopback Kestrel listener.");
        return new HttpClient(new SocketsHttpHandler { UseProxy = false, CookieContainer = new CookieContainer() })
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(110)
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && runtime != null)
        {
            runtime.StopAsync().GetAwaiter().GetResult();
            runtime.Dispose();
        }
        base.Dispose(disposing);
    }
}
