using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Benchmarking;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;
using Runner = Taslim.Api.Music.FfmpegMusicReferenceVideoAudioProcessor;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class VideoToolTrialTests : IClassFixture<MusicOwnerMarginApiFactory>
{
    private readonly MusicOwnerMarginApiFactory factory;
    public VideoToolTrialTests(MusicOwnerMarginApiFactory factory) => this.factory = factory;
    private const string Root = "/api/movie-studio/video-tools";

    [Fact]
    public void Prices_cover_reference_duration_and_only_supported_profiles()
    {
        var facts = new ClipFacts(1280, 720, 10, 24, true, null);
        var order = new VideoToolOrder("edit", "pro", "Make the van blue", 0);
        Assert.Equal(3.024m, order.Price(facts).Estimate);
        Assert.Equal(1.2096m, (order with { Value = "standard" }).Price(facts).Estimate);
        Assert.Equal(2.268m, (order with { Tool = "extend", ExtraSeconds = 5 }).Price(facts).Estimate);
        Assert.Equal(.05m, new VideoToolOrder("remove", "person", null, 0).Price(facts).Estimate);
        Assert.Equal(.008334m, new VideoToolOrder("depth", "relative", null, 0).Price(facts).Estimate);
        Assert.Throws<InvalidDataException>(() => order.Price(facts with { Width = 720 }));
        Assert.Throws<InvalidDataException>(() => (order with { Value = "sd20" }).Price(facts));
        Assert.Throws<InvalidDataException>(() => (order with { ExtraSeconds = 5 }).Price(facts));
        Assert.Throws<InvalidDataException>(() => (order with { Prompt = "hello --foo" }).Price(facts));
    }

    private sealed class FakeLink(IOptions<Taslim.Api.Files.FileOptions> options, IFileStorageService storage)
        : VideoToolReferences(options, storage)
    {
        public override bool Ready => true;
        public override Task<string> Sign(Guid id) => Task.FromResult("https://private.example.test/temporary.mp4?signature=sensitive");
    }

    private sealed class Channel(byte[] picture) : HttpMessageHandler, IProviderUrlPolicy
    {
        public readonly List<JsonElement> Bodies = [];
        public Task EnsureSafeAsync(Uri uri, CancellationToken ct = default)
        {
            Assert.Equal("file.example.test", uri.Host);
            return Task.CompletedTask;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "file.example.test")
            {
                Assert.Null(request.Headers.Authorization);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(picture) };
            }
            bool kit = uri.Host.StartsWith("mediakit.");
            Assert.Equal(kit ? "kit-test" : "ark-test", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Post)
            {
                Bodies.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(ct));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "receipt-1", task_id = "kit-1" }) };
            }
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id = "receipt-1",
                    task_id = "kit-1",
                    status = kit ? "completed" : "succeeded",
                    resolution = "720p",
                    duration = 4,
                    result = new { video_url = "https://file.example.test/depth.mp4" },
                    content = new { video_url = "https://file.example.test/edit.mp4" }
                })
            };
        }
    }

    [Fact]
    public async Task MediaKit_and_extension_have_distinct_inputs_and_result_contracts()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ProviderRouting:Seedance:ApiKey"] = "ark-test";
        config["MovieVideoTools:MediaKitKey"] = "kit-test";
        using var net = new Channel([]);
        using var http = new HttpClient(net);
        var channel = new ModelTestProvider(http, config, net);
        const string url = "https://private.example.test/clip.mp4";
        foreach (var order in new VideoToolOrder[]{new("depth","relative",null,0),new("remove","person",null,0),
            new("extend","standard","Continue forward",5)})
        {
            var ticket = await channel.SubmitTool(order, url, default);
            var body = net.Bodies.Last();
            if (order.Generation)
            {
                Assert.Equal(5, body.GetProperty("duration").GetInt32());
                Assert.Contains("2-6-flash", body.GetProperty("model").GetString());
                Assert.Equal("adaptive", body.GetProperty("ratio").GetString());
            }
            else Assert.Equal(url, body.GetProperty("video_url").GetString());
            var result = await channel.ToolStatus(order.Key, ticket, default);
            Assert.Equal("saving", result.State);
            Assert.Contains("file.example.test", result.Url);
        }
    }

    [Fact]
    public async Task Owner_only_signature_replay_reservation_isolation_and_source_cleanup()
    {
        if (!File.Exists("/usr/bin/ffmpeg") || !File.Exists("/usr/bin/ffprobe")) return;
        using var tools = new MovieVideoTools(Options.Create(new MovieFinalAssemblyOptions()));
        var (code, _) = await Runner.RunAsync("ffmpeg", ["-v","error","-f","lavfi","-i","color=blue:size=1280x720:rate=24",
            "-t","4","-c:v","libx264","-threads","2",tools.Source], Runner.StandardOutputMode.Discard, null, 1024, TimeSpan.FromSeconds(12), default);
        Assert.Equal(0, code);
        var clip = await File.ReadAllBytesAsync(tools.Source);
        using var net = new Channel(clip);
        using var host = factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.PostConfigure<MovieFinalAssemblyOptions>(o => o.Enabled = true);
            s.AddScoped<VideoToolReferences, FakeLink>();
            s.AddScoped(sp => new ModelTestProvider(new HttpClient(net, false), sp.GetRequiredService<IConfiguration>(), net));
        }));
        using var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<TaslimDbContext>();
        await db.Database.EnsureCreatedAsync();
        var auth = await RegisterAsync(client, $"tool-owner-{Guid.NewGuid():N}@example.com");
        async Task<HttpResponseMessage> Send(string action, string? token = null, string instruction = "Add rain", bool approve = true)
        {
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(clip), "clip", "film.mp4");
            form.Add(new StringContent(action == "export" ? "reframe" : "edit"), "tool");
            form.Add(new StringContent(action == "export" ? "9:16" : "pro"), "value");
            form.Add(new StringContent(instruction), "prompt");
            if (token != null) form.Add(new StringContent(token), "token");
            if (approve) form.Add(new StringContent("true"), "confirmPaid");
            using var msg = new HttpRequestMessage(HttpMethod.Post, Root + "/" + action) { Content = form };
            msg.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
            return await client.SendAsync(msg);
        }
        var config = services.GetRequiredService<IConfiguration>();
        config["Security:PlatformOwnerSubjectId"] = auth.User.Id.ToString("D");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("quote")).StatusCode);
        var local = await Send("export");
        Assert.Equal("video/mp4", local.Content.Headers.ContentType?.MediaType);
        Assert.Empty(net.Bodies);
        config["ProviderRouting:Seedance:ApiKey"] = "ark-test";
        await AdminTestUsers.GrantConfirmedRoleAsync(host.Services, auth.User.Email);
        Assert.Equal(HttpStatusCode.Conflict, (await Send("quote")).StatusCode);
        config["MovieVideoTools:OwnerPreview"] = "true";
        var quote = (await Send("quote")).EnsureSuccessStatusCode();
        var offer = await quote.Content.ReadFromJsonAsync<JsonElement>();
        var token = offer.GetProperty("token").GetString();
        var id = offer.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("run", token, "Remove rain")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("run", token, approve: false)).StatusCode);
        config["OwnerModelTests:DailyLimitUsd"] = "0";
        Assert.Equal(HttpStatusCode.Conflict, (await Send("run", token)).StatusCode);
        config["OwnerModelTests:DailyLimitUsd"] = "30";
        Assert.Empty(net.Bodies);
        (await Send("run", token)).EnsureSuccessStatusCode();
        (await Send("run", token)).EnsureSuccessStatusCode();
        var body = Assert.Single(net.Bodies);
        Assert.Equal(-1, body.GetProperty("duration").GetInt32());
        Assert.False(body.GetProperty("generate_audio").GetBoolean());
        Assert.Equal("reference_video", body.GetProperty("content")[1].GetProperty("role").GetString());
        Assert.Equal(offer.GetProperty("reserve").GetDecimal(), await services.GetRequiredService<ModelTestLedger>().ReservedToday(default));
        var row = await db.ProviderBenchmarkMeasurements.SingleAsync(m => m.Id == id);
        Assert.DoesNotContain("sensitive", row.MetricsJson!);
        row.RecordedAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        var service = services.GetRequiredService<VideoToolLedger>();
        await service.Refresh(id, default);
        await service.Clean(default);
        Assert.False(await services.GetRequiredService<IFileStorageService>().ExistsAsync(VideoToolReferences.Key(id)));
        var history = await client.GetStringAsync(Root + "/history");
        Assert.Contains("ready", history);
        Assert.DoesNotContain("sensitive", history);
        Assert.DoesNotContain("receipt-1", history);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Root + "/" + id)).StatusCode);
        using var other = host.CreateClient();
        var otherAuth = await RegisterAsync(other, $"other-{Guid.NewGuid():N}@example.com");
        await AdminTestUsers.GrantConfirmedRoleAsync(host.Services, otherAuth.User.Email);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Root + "/" + id)).StatusCode);
        // Simulate a restart with a different owner. Even this new owner has no access to the previous owner’s media.
        services.GetRequiredService<IOptions<Taslim.Api.Authorization.ConfiguredPlatformOwnerOptions>>().Value.SubjectId = otherAuth.User.Id.ToString("D");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(Root + "/" + id)).StatusCode);
    }
}
