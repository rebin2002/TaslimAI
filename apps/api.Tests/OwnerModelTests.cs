using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Benchmarking;
using Taslim.Api.Files;
using Taslim.Api.Persistence;
using Xunit;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class OwnerModelTests : IClassFixture<MusicOwnerMarginApiFactory>
{
    private const string Root = "/api/admin/owner/model-tests";
    private readonly MusicOwnerMarginApiFactory factory;
    public OwnerModelTests(MusicOwnerMarginApiFactory factory) => this.factory = factory;

    private sealed class Simulated : HttpMessageHandler, IProviderUrlPolicy
    {
        public int Posts;
        public int Gets;
        public bool Failure;
        public List<string> Bodies { get; } = [];
        public Task EnsureSafeAsync(Uri uri, CancellationToken ct = default)
        {
            Assert.Equal("media.example.test", uri.Host);
            return Task.CompletedTask;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "media.example.test")
            {
                Assert.Null(request.Headers.Authorization);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0,0,0,12,102,116,121,112,1,2,3,4 }) };
            }
            bool magi = uri.Host == "api.sand.ai";
            Assert.Equal(magi ? "fixture-sand" : "fixture-ark", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
                return new(HttpStatusCode.Accepted) { Content = JsonContent.Create(new { id = magi ? "987654321" : "job-123" }) };
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Gets++;
            if (Failure)
            {
                Assert.EndsWith("/job-123", uri.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                    id = "job-123", status = "failed", error = new { code = "OutputVideoSensitiveContentDetected",
                        message = "original dialogue fixture-ark https://private-url.test" }
                }) };
            }
            if (magi) return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                id = "987654321", status = "succeeded",
                output = new { duration = 5, resolution = "1080p", videoUrl = "https://media.example.test/result.mp4?temporary" }
            }) };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                id = "job-123", status = "succeeded", content = new { video_url = "https://media.example.test/result.mp4" },
                duration = 5, resolution = "720p", usage = new { completion_tokens = 108000 }
            }) };
        }
    }

    [Fact]
    public async Task Action_comparison_pins_the_script_and_uses_native_1080p_and_one_shared_voice()
    {
        using var net = new Simulated();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ProviderRouting:Seedance:ApiKey"] = "fixture-ark";
        config["SAND_API_KEY"] = "fixture-sand";
        using var http = new HttpClient(net);
        var provider = new ModelTestProvider(http, config, net);
        var selection = new ActionTrack(Guid.NewGuid(), new string('A',64));
        var input = new TestVideoInput("Chase. افتح الباب! Open the gate! دەرگاکە بکەرەوە!", 10, "16:9", false,
            ModelTestProvider.Catalog.Select(m => m.Id).ToArray(), Action: selection);
        Assert.True(ModelTestProvider.Valid(input));
        Assert.False(ModelTestProvider.Valid(input with { Audio = true }));
        Assert.False(ModelTestProvider.Valid(input with { Seconds = 5 }));
        Assert.False(ModelTestProvider.Valid(input with { Models = ["dreamina-seedance-2-0-260128"] }));
        Assert.False(ModelTestProvider.Valid(input with { Models = ["dreamina-seedance-2-5-260628"] }));
        Assert.NotEqual(ModelTestLedger.ScenarioHash(input),
            ModelTestLedger.ScenarioHash(input with { Action = selection with { Revision = new string('B',64) } }));
        Assert.Equal(9.062m, ModelTestLedger.Prices(input).Sum(c => c.Estimate));
        foreach (var model in ModelTestProvider.Catalog)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SubmitAsync(model, input, default));
            var receipt = await provider.SubmitAsync(model, input, default, new byte[480044]);
            Assert.NotNull(receipt.Ticket);
            using var body = JsonDocument.Parse(net.Bodies.Last());
            var json = body.RootElement;
            Assert.Equal("1080p",json.GetProperty("resolution").GetString());
            Assert.False(json.GetProperty(model.Sand ? "generateAudio" : "generate_audio").GetBoolean());
            var parts = json.GetProperty(model.Sand ? "parts" : "content");
            Assert.Equal(model.Sand ? 2 : 1, parts.GetArrayLength());
            Assert.Equal(input.Prompt,parts[0].GetProperty("text").GetString());
            if (model.Sand) Assert.Equal("reference_audio",parts[1].GetProperty("type").GetString());
        }
        Assert.Equal(4,net.Posts);
    }

    [Fact]
    public async Task All_three_models_have_explicit_audio_duration_price_and_provider_contracts()
    {
        using var net = new Simulated();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ProviderRouting:Seedance:ApiKey"] = "fixture-ark";
        config["SAND_API_KEY"] = "fixture-sand";
        using var http = new HttpClient(net);
        var provider = new ModelTestProvider(http, config, net);
        var input = new TestVideoInput(new string('a', 4998) + "گ🎬", 5, "16:9", true, ModelTestProvider.Catalog.Select(m => m.Id).ToArray());
        Assert.True(ModelTestProvider.Valid(input));
        Assert.False(ModelTestProvider.Valid(input with { Prompt = input.Prompt + "!" }));
        Assert.False(ModelTestProvider.Valid(input with { Prompt = new string(' ', 5000) }));
        Assert.True(ModelTestProvider.Valid(input with { Prompt = new string('ب', 1426) }));
        Assert.Equal(3, input.Models.Distinct().Count());
        var charges = ModelTestLedger.Prices(input);
        Assert.Equal(2.1712m, charges.Sum(c => c.Estimate));
        var flash = charges.Single(c => c.Id == "dreamina-seedance-2-6-flash-261215");
        Assert.Equal(.5076m, flash.Estimate);
        Assert.Equal(.56m, flash.Reserve);
        Assert.False(ModelTestProvider.Valid(input with { Models = [.. input.Models, flash.Id] }));
        Assert.False(ModelTestProvider.Valid(input with { Models = ["magi-2","magi-2"] }));
        Assert.False(ModelTestProvider.Valid(input with { Models = ["obsolete"] }));
        Assert.False(ModelTestProvider.Valid(input with { Prompt = "change --dur 30" }));
        Assert.False(ModelTestProvider.Valid(input with { Seconds = -1 }));
        foreach (var model in ModelTestProvider.Catalog)
        {
            var receipt = await provider.SubmitAsync(model, input, default);
            using var body = JsonDocument.Parse(net.Bodies.Last());
            var obj = body.RootElement;
            Assert.Equal(model.Id, obj.GetProperty("model").GetString());
            Assert.Equal(5, obj.GetProperty("duration").GetInt32());
            Assert.Equal(model.Sand ? "1080p" : "720p", obj.GetProperty("resolution").GetString());
            Assert.True(obj.GetProperty(model.Sand ? "generateAudio" : "generate_audio").GetBoolean());
            Assert.Equal(input.Prompt, obj.GetProperty(model.Sand ? "parts" : "content")[0].GetProperty("text").GetString());
            var result = await provider.PollAsync(model, receipt.Ticket!, default);
            Assert.Equal(model.Estimate(5), model.Metered(result.Tokens, result.Duration));
        }
        Assert.Equal(3, net.Posts);
    }

    [Fact]
    public async Task Original_failed_task_check_uses_only_saved_receipt_and_preserves_comparison()
    {
        using var net = new Simulated { Failure = true };
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddScoped(sp => new ModelTestProvider(new HttpClient(net, false), sp.GetRequiredService<IConfiguration>(), net))));
        using var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.EnsureCreatedAsync();
        var auth = await RegisterAsync(client, $"test-receipt-{Guid.NewGuid():N}@example.com");
        var config = host.Services.GetRequiredService<IConfiguration>();
        config["Security:PlatformOwnerSubjectId"] = auth.User.Id.ToString("D");
        config["ProviderRouting:Seedance:ApiKey"] = "fixture-ark";
        await AdminTestUsers.GrantConfirmedRoleAsync(host.Services, auth.User.Email);
        var model = ModelTestProvider.Catalog.First(m => !m.Sand);
        var input = new TestVideoInput("original dialogue", 5, "16:9", true, [model.Id]);
        var quote = await SendWithCsrfAsync(client, HttpMethod.Post, Root + "/quote", input);
        var token = (await quote.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var run = await SendWithCsrfAsync(client, HttpMethod.Post, Root + "/run", new { input, token, confirmPaid = true });
        run.EnsureSuccessStatusCode();
        var runId = (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var row = await db.ProviderBenchmarkMeasurements.SingleAsync(m => m.ProviderBenchmarkRunId == runId);
        var path = Root + "/" + row.Id;
        var check = path + "/check-status";
        Assert.Equal(HttpStatusCode.NotFound, (await SendWithCsrfAsync(client, HttpMethod.Post, check, new { })).StatusCode);
        row.RecordedAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        using var refresh = host.Services.CreateScope();
        await refresh.ServiceProvider.GetRequiredService<ModelTestLedger>().Refresh(row.Id, default);
        await db.Entry(row).ReloadAsync();
        var receipt = ModelTestLedger.Read(row);
        Assert.Equal("failed", receipt.Phase);
        Assert.Equal("OutputVideoSensitiveContentDetected", receipt.Diagnostic?.Code);
        Assert.Null(receipt.Diagnostic?.BilledUsd);
        var end = row.CompletedAt;
        var reserved = row.EstimatedCostUsd;
        // Simulate a retained result from the former, generic-error-only version.
        row.MetricsJson = JsonSerializer.Serialize(new { Phase = "failed", Ticket = "job-123", Error = "generation" });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(check, new { })).StatusCode);
        using var other = host.CreateClient();
        var otherAuth = await RegisterAsync(other, $"other-receipt-{Guid.NewGuid():N}@example.com");
        await AdminTestUsers.GrantConfirmedRoleAsync(host.Services, otherAuth.User.Email);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendWithCsrfAsync(other, HttpMethod.Post, check, new { })).StatusCode);
        Assert.Equal(1, net.Gets);
        var response = await SendWithCsrfAsync(client, HttpMethod.Post, check, new { ticket = "ignored" });
        response.EnsureSuccessStatusCode();
        Assert.Equal(2, net.Gets);
        await db.Entry(row).ReloadAsync();
        Assert.Equal(end, row.CompletedAt);
        Assert.Equal(reserved, row.EstimatedCostUsd);
        Assert.Equal("job-123", ModelTestLedger.Read(row).Ticket);
        Assert.DoesNotContain("private-url", row.MetricsJson!);
        var history = await client.GetStringAsync(Root);
        Assert.Contains("OutputVideoSensitiveContentDetected", history);
        Assert.Contains("Content review", history);
        Assert.DoesNotContain("job-123", history);
        Assert.DoesNotContain("original dialogue", history);
        Assert.DoesNotContain("fixture-ark", history);
        (await SendWithCsrfAsync(client, HttpMethod.Put, path + "/statement", new { billedUsd = 0m })).EnsureSuccessStatusCode();
        var retry = path + "/retry-quote";
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Post, retry, input with { Prompt = "edited" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Post, retry, input with { Models = [model.Id, "magi-2"] })).StatusCode);
        (await SendWithCsrfAsync(client, HttpMethod.Post, retry, input)).EnsureSuccessStatusCode();
        Assert.Equal(1, net.Posts);
    }

    [Theory]
    [InlineData("insufficient_credits", "Billing")]
    [InlineData("generation_timeout", "Time limit")]
    [InlineData("content_policy_violation", "Content review")]
    [InlineData("InternalServiceError", "Provider service")]
    [InlineData("OtherServiceCode", "Generation")]
    public void Failed_status_projects_safe_reason_and_only_explicit_billed_amount(string code, string category)
    {
        var body = JsonSerializer.SerializeToElement(new { error = new { code, message = "untrusted private data" }, billedUsd = 0m });
        var result = ModelTestDiagnostic.Read(body, "failed");
        Assert.Equal(category, result.Category);
        Assert.Equal(code, result.Code);
        Assert.Equal(0m, result.BilledUsd);
        Assert.DoesNotContain("untrusted", JsonSerializer.Serialize(result));
        Assert.False(ModelTestDiagnostic.Read(body, "running").CanRetry);
        var redacted = ModelTestDiagnostic.Read(JsonSerializer.SerializeToElement(new { code = "sk-never-return", cost = .2m }), "unknown");
        Assert.Null(redacted.Code);
        Assert.Null(redacted.BilledUsd);
        Assert.False(redacted.CanRetry);
    }

    [Fact]
    public async Task Owner_only_bound_offer_replay_recovery_private_playback_and_review()
    {
        using var net = new Simulated();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddScoped(sp => new ModelTestProvider(new HttpClient(net, false),
                sp.GetRequiredService<IConfiguration>(), net));
        }));
        using var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.EnsureCreatedAsync();
        var auth = await RegisterAsync(client, $"video-owner-{Guid.NewGuid():N}@example.com");
        var config = host.Services.GetRequiredService<IConfiguration>();
        config["Security:PlatformOwnerSubjectId"] = auth.User.Id.ToString("D");
        config["SAND_API_KEY"] = "fixture-sand";
        await AdminTestUsers.GrantConfirmedRoleAsync(host.Services, auth.User.Email);
        config["ProviderRouting:Seedance:ApiKey"] = "fixture-ark";
        var overview = await client.GetFromJsonAsync<JsonElement>(Root);
        Assert.Equal(5000, overview.GetProperty("maxPromptCharacters").GetInt32());
        Assert.All(overview.GetProperty("models").EnumerateArray(), item => Assert.Equal(5000, item.GetProperty("promptLimit").GetInt32()));
        var models = overview.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(3, models.Length);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(Root + "/action-tracks"))!);
        var stale = new TestVideoInput("Chase", 10, "16:9", false, models, Action: new(Guid.NewGuid(), new string('C', 64)));
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Post, Root + "/quote", stale)).StatusCode);
        var all = new TestVideoInput(new string('ب', 5000), 5, "16:9", true, models);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Post,
            Root + "/quote", all with { Prompt = all.Prompt + "!" })).StatusCode);
        config["OwnerModelTests:PromptLimits:magi-2"] = "4999";
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Post, Root + "/quote", all)).StatusCode);
        config["OwnerModelTests:PromptLimits:magi-2"] = "5000";
        var review = await SendWithCsrfAsync(client, HttpMethod.Post, Root + "/quote", all);
        review.EnsureSuccessStatusCode();
        var prices = (await review.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("charges");
        Assert.Equal(3, prices.GetArrayLength());
        Assert.Equal(2.1712m, prices.EnumerateArray().Sum(c => c.GetProperty("estimate").GetDecimal()));
        Assert.Equal(0, net.Posts);
        var input = new TestVideoInput("a runner vaults a car", 5, "16:9", true, ["magi-2"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Root + "/quote",input)).StatusCode);
        var quote = await SendWithCsrfAsync(client, HttpMethod.Post, Root + "/quote", input);
        quote.EnsureSuccessStatusCode();
        var token = (await quote.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        Task<HttpResponseMessage> Confirm(TestVideoInput value, bool paid) =>
            SendWithCsrfAsync(client, HttpMethod.Post, Root + "/run", new { input = value, token, confirmPaid = paid });
        Assert.Equal(HttpStatusCode.BadRequest, (await Confirm(input, false)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Confirm(input with { Audio = false }, true)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Confirm(input with { Prompt = "different" }, true)).StatusCode);
        config["OwnerModelTests:PromptLimits:magi-2"] = "10";
        Assert.Equal(HttpStatusCode.BadRequest, (await Confirm(input, true)).StatusCode);
        config["OwnerModelTests:PromptLimits:magi-2"] = "5000";
        Assert.Equal(0, net.Posts);
        (await Confirm(input, true)).EnsureSuccessStatusCode();
        (await Confirm(input, true)).EnsureSuccessStatusCode();
        Assert.Equal(1, net.Posts);
        var row = await db.ProviderBenchmarkMeasurements.SingleAsync(m => m.ModelKey == "magi-2");
        row.RecordedAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        using var refresh = host.Services.CreateScope();
        await refresh.ServiceProvider.GetRequiredService<ModelTestLedger>().Refresh(row.Id, default);
        var path = Root + "/" + row.Id;
        var history = await client.GetStringAsync(Root);
        Assert.Contains("ready", history);
        Assert.DoesNotContain("987654321", history);
        Assert.DoesNotContain("media.example.test", history);
        Assert.DoesNotContain(input.Prompt, history);
        Assert.Equal(12, (await client.GetByteArrayAsync(path + "/video")).Length);
        var timing = path + "/method-2";
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(timing)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendWithCsrfAsync(client, HttpMethod.Post, timing, new { })).StatusCode);
        // Simulate a retained reference test and previously produced private output.
        await db.Entry(row).ReloadAsync();
        var state = ModelTestLedger.Read(row);
        row.MetricsJson = JsonSerializer.Serialize(state with { Voice = "Bahar" });
        await db.SaveChangesAsync();
        var storage = scope.ServiceProvider.GetRequiredService<IFileStorageService>();
        await using var partialCopy = new MemoryStream(new byte[] { 45, 67, 89 });
        await storage.StoreAsync(SoraniTiming.PartialOutput(row.Id), partialCopy);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(timing)).StatusCode);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var preview = await SendWithCsrfAsync(client, HttpMethod.Post, timing, new { });
            preview.EnsureSuccessStatusCode();
            Assert.Equal("partial", (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("timing").GetString());
        }
        var download = await client.GetAsync(timing + "?download=true");
        Assert.Contains("method-2-partial", download.Content.Headers.ContentDisposition!.ToString());
        Assert.Equal(partialCopy.ToArray(), await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(12, (await client.GetByteArrayAsync(path + "/video")).Length);
        Assert.Equal(1, net.Posts);
        // A validated full match takes precedence over a partial preview.
        await using var copy = new MemoryStream(new byte[] { 12, 34, 56 });
        await storage.StoreAsync(SoraniTiming.Output(row.Id), copy);
        Assert.Equal(partialCopy.ToArray(), await client.GetByteArrayAsync(timing));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(timing, new { })).StatusCode);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var prepared = await SendWithCsrfAsync(client, HttpMethod.Post, timing, new { });
            prepared.EnsureSuccessStatusCode();
            Assert.Equal("ready", (await prepared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("timing").GetString());
        }
        Assert.Equal(copy.ToArray(), await client.GetByteArrayAsync(timing + "?download=true"));
        Assert.Equal(12, (await client.GetByteArrayAsync(path + "/video")).Length);
        Assert.Equal(1, net.Posts);
        var mark = new TestVideoRating(4,5,3,5,.40m);
        (await SendWithCsrfAsync(client, HttpMethod.Put, path + "/rating", mark)).EnsureSuccessStatusCode();
        Assert.Contains("realism", await client.GetStringAsync(Root));
        using var other = host.CreateClient();
        var admin = await RegisterAsync(other, $"video-admin-{Guid.NewGuid():N}@example.com");
        await AdminTestUsers.GrantConfirmedRoleAsync(host.Services, admin.User.Email);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Root)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(path + "/video")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(timing)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendWithCsrfAsync(other, HttpMethod.Post, timing, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendWithCsrfAsync(other,HttpMethod.Post,Root + "/quote",input)).StatusCode);
        Assert.Equal(1, net.Posts);
    }
}
