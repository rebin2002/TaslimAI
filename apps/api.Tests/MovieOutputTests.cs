using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Taslim.Api.Operations;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieOutputTests
{
    private sealed class Recorder : HttpMessageHandler, IProviderUrlPolicy
    {
        public readonly List<JsonElement> Posts = [];
        public Task EnsureSafeAsync(Uri uri, CancellationToken ct = default) => throw new InvalidOperationException();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post,message.Method);
            Assert.Equal(message.RequestUri!.Host == "api.sand.ai" ? "sand-test" : "seed-test",message.Headers.Authorization?.Parameter);
            Posts.Add(await message.Content!.ReadFromJsonAsync<JsonElement>(ct));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id="123" }) };
        }
    }

    [Fact]
    public async Task One_exact_request_per_model_and_never_a_shorter_fallback()
    {
        var recorder = new Recorder();
        using var client = new HttpClient(recorder);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["ProviderRouting:Seedance:ApiKey"]="seed-test",["SAND_API_KEY"]="sand-test" }).Build();
        var adapter = new SeedanceMovieVideoProvider(client,config,Options.Create(new MovieVideoOptions { Enabled=true }),recorder);
        Assert.Equal(8, MovieOutputProfile.All.Length);
        foreach (var profile in MovieOutputProfile.All)
        {
            var provider = adapter.ForModel(profile);
            var seconds = profile.MaximumSeconds;
            var res = profile.Sand ? "1080p" : "720p";
            var price = new MovieGenerationCostRequest(seconds,res,res,"Standard","native");
            var req = new MovieVideoGenerationRequest(MovieStudioOperations.QuickMovie,Guid.NewGuid(),Guid.NewGuid(),
                Guid.NewGuid(),null,null,"A single tracking shot.",seconds,"16:9","commercial","en",null,null,null,null,
                SourceResolution:res,TargetResolution:res,QualityTier:"Standard",ProcessingPath:"native",
                SelectedProviderKey:profile.Key,SelectedProviderModelKey:profile.Model,ExpectedPriceIntent:price,
                QuoteFingerprint:"approved",GenerateAudio:true);
            await provider.SubmitAsync(req,default);
            var sent = recorder.Posts.Last();
            Assert.Equal(profile.Model,sent.GetProperty("model").GetString());
            Assert.Equal(seconds,sent.GetProperty("duration").GetInt32());
            Assert.Equal(res,sent.GetProperty("resolution").GetString());
            Assert.True(sent.GetProperty("generate_audio").GetBoolean());
            Assert.Single(sent.GetProperty("content").EnumerateArray());
            await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(req with {
                DurationSeconds=seconds+1, ExpectedPriceIntent=price with { DurationSeconds=seconds+1 } },default));
            await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(req with {
                Operation=MovieStudioOperations.SceneClip },default));
        }
        Assert.Equal(8,recorder.Posts.Count);
    }

    [Fact]
    public void Flash_26_quotes_regular_native_rates_before_owner_markup()
    {
        var flash = MovieOutputProfile.Find("sd26flash")!;
        Assert.Equal("dreamina-seedance-2-6-flash-261215", flash.Model);
        Assert.True(flash.Supports(4, "9:16", "480p"));
        Assert.True(flash.Supports(30, "16:9", "1080p"));
        Assert.False(flash.Supports(31, "16:9", "720p"));
        Assert.False(flash.Supports(5, "16:9", "2160p"));
        Assert.Equal(.249808m, flash.Price(new(5,"480p","480p","Fast","native"),2m).MaximumAmountUsd);
        Assert.Equal(.5076m, flash.Price(new(5,"720p","720p","Standard","native"),2m).MaximumAmountUsd);
        Assert.Equal(1.0206m, flash.Price(new(5,"1080p","1080p","Cinematic","native"),2m).MaximumAmountUsd);
        Assert.False(flash.Price(new(5,"720p","720p","Fast","native"),.45m).IsEstimated);
    }

    [Fact]
    public void Owner_rank_is_per_quality_and_cannot_bypass_compatibility_or_pause()
    {
        using var client = new HttpClient(new Recorder());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["ProviderRouting:Seedance:ApiKey"]="seed-test" }).Build();
        var adapter = new SeedanceMovieVideoProvider(client,config,Options.Create(new MovieVideoOptions { Enabled=true }),new Recorder());
        var registry = new MovieVideoProviderRegistry(MovieOutputProfile.All.Select(adapter.ForModel));
        var selector = new MovieRouteSelector(null!,registry,null!);
        var fast = MovieOutputProfile.Find("sd20mini")!;
        var standard = MovieOutputProfile.Find("sd25flash")!;
        var state = new RoutingSnapshot("movie-video", Guid.NewGuid(),
            new RoutingRule("Economy",null,10,25,100,60,0,70,[
                new RouteChoice(fast.Route,true,90,50,30,[100,20,0]),
                new RouteChoice(standard.Route,true,90,50,30,[40,100,0])
            ]),0,0,[],null);
        Assert.Equal(fast.Key, selector.Pick(state,5,"16:9","720p","Fast")?.Provider.Key);
        Assert.Equal(standard.Key, selector.Pick(state,5,"16:9","720p","Standard")?.Provider.Key);
        Assert.Equal(standard.Key, selector.Pick(state,30,"9:16","720p","Fast")?.Provider.Key);
        Assert.Null(selector.Pick(state,5,"16:9","720p","Cinematic"));
        Assert.Null(selector.Pick(state,5,"16:9","1080p","Standard"));
        Assert.Null(selector.Pick(state with { TodayUsd=25 },5,"16:9","720p","Standard"));
        Assert.Null(selector.Pick(state with { Rule=state.Rule with {Mode="Paused"} },5,"16:9","720p","Standard"));
    }

    [Fact]
    public void Tier_and_cost_checks_do_not_substitute_a_different_resolution()
    {
        var p = MovieOutputProfile.Find("sd25flash")!;
        Assert.True(p.Supports(30,"9:16","720p"));
        Assert.False(p.Supports(30,"9:16","1080p"));
        Assert.False(MovieOutputProfile.Find("sd20")!.Supports(30,"16:9","720p"));
        Assert.Equal(4.536m,p.Price(new(30,"720p","720p","Standard","native"),5m).MaximumAmountUsd);
        Assert.False(p.Price(new(30,"720p","720p","Standard","native"),4m).IsEstimated);
        var choice = new RouteChoice(p.Route,true,90,50,30,[0,80,0]);
        Assert.Equal(0,MovieOutputProfile.Priority(choice,"Fast"));
        Assert.Equal(80,MovieOutputProfile.Priority(choice,"Standard"));
        Assert.Equal(0,MovieOutputProfile.Priority(choice with { Enabled=false },"Standard"));
    }
}
