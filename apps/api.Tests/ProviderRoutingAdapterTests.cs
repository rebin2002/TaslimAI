using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderRoutingAdapterTests
{
    private sealed class Network : HttpMessageHandler, IProviderUrlPolicy
    {
        public int Posts, Calls, Downloads;
        public bool Fail;
        public Task EnsureSafeAsync(Uri uri, CancellationToken ct = default)
        {
            Assert.Equal("files.example.org",uri.Host);
            Downloads++;
            return Task.CompletedTask;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg, CancellationToken ct)
        {
            Calls++;
            if (msg.RequestUri!.Host == "files.example.org")
            {
                Assert.Equal(1, Downloads);
                Assert.Null(msg.Headers.Authorization);
                var content = new ByteArrayContent([0,0,0,12,102,116,121,112,105,115,111,109]);
                content.Headers.ContentType = new("video/mp4");
                return new(HttpStatusCode.OK) { Content = content };
            }
            Assert.Equal("fixture",msg.Headers.Authorization?.Parameter);
            if (msg.Method == HttpMethod.Post)
            {
                Posts++;
                var body = await msg.Content!.ReadFromJsonAsync<JsonElement>(ct);
                if (msg.RequestUri.Host == "api.deepseek.com")
                {
                    Assert.Equal(99,body.GetProperty("max_tokens").GetInt32());
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                        choices = new [] { new { message = new { content = "Done" }, finish_reason = "stop" } },
                        usage = new { prompt_tokens = 10, completion_tokens = 7 } }) };
                }
                Assert.Equal("ark.ap-southeast.bytepluses.com",msg.RequestUri.Host);
                Assert.Equal("first_frame",body.GetProperty("content")[1].GetProperty("role").GetString());
                Assert.Equal("Use only this shot",body.GetProperty("content")[0].GetProperty("text").GetString());
                Assert.False(body.GetProperty("generate_audio").GetBoolean());
                if (Fail) return new(HttpStatusCode.ServiceUnavailable);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "task_1" }) };
            }
            Assert.EndsWith("/tasks/task_1",msg.RequestUri.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "task_1", status = "succeeded",
                resolution = "720p", duration = 5, content = new { video_url = "https://files.example.org/movie.mp4?token=private" } }) };
        }
    }
    private static IConfiguration Config(string key) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string,string?> { [$"ProviderRouting:{key}:Enabled"] = "true", [$"ProviderRouting:{key}:ApiKey"] = "fixture" }).Build();

    [Fact]
    public async Task First_frame_only_pinned_approved_video_and_no_retry_on_ambiguous_submission()
    {
        var net = new Network();
        using var http = new HttpClient(net);
        var adapter = new SeedanceMovieVideoProvider(http,Config("Seedance"),Options.Create(new MovieVideoOptions { Enabled = true }),net);
        byte[] png = [137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,5,0,0,0,2,208,8,2,0,0,0,0,0,0,0];
        var price = new MovieGenerationCostRequest(5,"720p","720p","Standard","native");
        var req = new MovieVideoGenerationRequest(MovieStudioOperations.SceneClip,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            Guid.NewGuid(),Guid.NewGuid(),"Not the prompt",5,"16:9","", "en",null,null,null,null,
            SourceImageUri: "data:image/png;base64," + Convert.ToBase64String(png), SourceResolution: "720p",
            ProcessingPath: "native", TargetResolution: "720p", QualityTier: "Standard",
            SelectedProviderKey: adapter.Key,SelectedProviderModelKey: adapter.SceneClipPricingModelKey,
            ExpectedPriceIntent: price, QuoteFingerprint: "price", ProductionShotPrompt: "Use only this shot",
            ApprovedFrameAssetId: Guid.NewGuid());
        foreach (var invalid in new[] { req with { ApprovedFrameAssetId = null }, req with { AspectRatio = "9:16" },
            req with { SelectedProviderKey = "runway" }, req with { ProductionShotPrompt = "--duration 10" },
            req with { DurationSeconds = 8 }, req with { SourceImageUri = "https://example.org" } })
            await Assert.ThrowsAsync<MovieVideoProviderException>(() => adapter.SubmitAsync(invalid,default));
        Assert.Equal(0,net.Calls);
        var submission = await adapter.SubmitAsync(req,default);
        var status = await adapter.GetStatusAsync(submission.ProviderJobId,default);
        var output = await adapter.RetrieveAsync(submission.ProviderJobId,status,default);
        Assert.Null(output.MetadataJson);
        Assert.Null(output.SafeMetadataJson);
        Assert.Equal(1,net.Posts);
        Assert.Equal(1,net.Downloads);
        net.Fail = true;
        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(() => adapter.SubmitAsync(req,default));
        Assert.False(failure.IsTransient);
        Assert.Equal(2,net.Posts);
    }

    [Fact]
    public void Movie_quote_binds_the_markup_model_rule_revision_frame_and_prompt()
    {
        var plan = new MovieProductionAdaptivePlan("720p","720p","native","Standard",null!);
        var estimate = new MovieGenerationCostEstimate("estimated",.2m,.2m,"USD","v1",DateTime.UtcNow,"fixture",[]);
        var shot = Guid.NewGuid();
        var frame = Guid.NewGuid();
        var revision = Guid.NewGuid();
        MovieProductionPriceIntentDto Quote(string provider, Guid version, Guid image, string directions, decimal percent = 30m) =>
            MovieProductionQuoteFingerprint.Create(shot,null,"16:9",5,provider,SeedanceMovieVideoProvider.Model,
                plan,estimate,approvedFrameId:image,shotPrompt:directions,markupPercent:percent,routingRevision:version)!;
        var approved = Quote("byteplus",revision,frame,"product");
        Assert.Equal(.26m,approved.ExpectedMaximumAmountUsd);
        Assert.Equal(.30m,Quote("byteplus",revision,frame,"product",50).ExpectedMaximumAmountUsd);
        foreach (var changed in new[] { Quote("runway",revision,frame,"product"),
            Quote("byteplus",Guid.NewGuid(),frame,"product"),Quote("byteplus",revision,Guid.NewGuid(),"product"),
            Quote("byteplus",revision,frame,"new directions"), Quote("byteplus",revision,frame,"product",31) })
            Assert.False(MovieProductionQuoteFingerprint.Matches(changed,approved.ExpectedMaximumAmountUsd,approved.QuoteFingerprint));
    }

    [Fact]
    public async Task Text_only_provider_honors_cap_and_does_not_forward_files()
    {
        var net = new Network();
        using var http = new HttpClient(net);
        var adapter = new RoutedTextProvider("deepseek",http,Config("deepseek"));
        var target = new AiProviderSelection("deepseek","example","Example","Smart",false);
        var req = new AiChatRequest([new("user","Hello")],"Test","Smart",MaxOutputTokens:99);
        var events = new List<AiStreamEvent>();
        await foreach (var item in adapter.StreamAsync(req,target)) events.Add(item);
        Assert.Equal("Done",Assert.IsType<AiMessageDelta>(events[0]).Delta);
        Assert.IsType<AiMessageCompleted>(events[1]);
        await Assert.ThrowsAsync<AiProviderUnavailableException>(async () =>
        {
            await foreach (var _ in adapter.StreamAsync(req with { Attachments = [new("file","image/png",null,"private")] },target)) { }
        });
        Assert.Equal(1,net.Posts);
    }
}
