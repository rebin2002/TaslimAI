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
    [Fact]
    public void Director_extracts_only_real_lines_in_order_including_repeated_words()
    {
        var line = new Controllers.DialogueExcerpt("Mara", "بەڕاستی؟", "ckb", "Sorani");
        Assert.Empty(Controllers.MovieOutputController.ExactExcerpts("No dialogue", [line]));
        Assert.Empty(Controllers.MovieOutputController.ExactExcerpts("بەڕاستی؟", [line, line]));
        Assert.Equal(2, Controllers.MovieOutputController.ExactExcerpts("بەڕاستی؟ بەڕاستی؟", [line, line]).Length);
        Assert.True(MovieSpeech.EmbeddedSpeech("She whispers “بەڕاستی؟”"));
        Assert.False(MovieSpeech.EmbeddedSpeech("She reads a street sign."));
        Assert.False(MovieSpeech.EmbeddedSpeech("Camera: slow pan\nTitle: “Doorstep”"));
        Assert.True(MovieSpeech.EmbeddedSpeech("هێمن:\nدەرگاکە بکەرەوە."));
        Assert.Equal(2, MovieSpeech.ScriptTurns("Sara: “بەڕاستی؟” Aram: “بەڵێ.”", directions: true));
        Assert.Equal(1, MovieSpeech.ScriptTurns("Sara:\n“دایە، ئەمڕۆ هەواڵێکی زۆر خۆشم بیست.\n\nدایە... منیش دەبمە دایک.”"));
    }

    [Fact]
    public void Scene_confirmation_shows_the_scene_and_only_discloses_recording_use_for_sync()
    {
        Assert.Equal("Detected dialogue.", MovieProductionPreflightService.SceneDirection("dialogue", false));
        var synced = MovieProductionPreflightService.SceneDirection("dialogue", true);
        Assert.StartsWith("Detected dialogue.", synced);
        Assert.Contains("sent to the video service", synced);
        Assert.Contains("first frame", synced);
        Assert.Contains("Check timing", synced);
        Assert.DoesNotContain("MAGI", synced, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Quick_movement_is_separate_from_the_brief_and_voice_and_can_be_cleared()
    {
        var movie = new MovieProject { Description = "Evening street.", AdditionalInstructions = "Warm light.",
            Guide = new() { CameraLanguage = "Pan left. Keep the tripod fixed." } };
        var speech = new SpeechReview(Direction:"Spoken line.");
        var text = Controllers.MovieOutputController.QuickPrompt(movie, speech);
        Assert.Contains("Evening street.\nWarm light.\nCamera movement: Pan left. Keep the tripod fixed.\nSpoken line.", text);
        movie.Guide.CameraLanguage = "";
        Assert.DoesNotContain("Camera movement", Controllers.MovieOutputController.QuickPrompt(movie, speech));
    }

    [Theory]
    [InlineData("Aerial view of Erbil", "landscape")]
    [InlineData("A man driving through the city", "action")]
    [InlineData("A close-up of a luxury product", "product")]
    [InlineData("Emotional reunion", "performance")]
    [InlineData("دەڵێت", "dialogue")]
    [InlineData("تقول بصوت منخفض", "dialogue")]
    [InlineData("Silent portrait, no dialogue", "performance")]
    [InlineData("An ordinary building", "general")]
    public void Recognizes_scene_without_a_paid_classifier(string prompt, string scene)
    {
        Assert.Equal(scene, MovieSceneRouting.Classify(prompt));
        Assert.Equal("dialogue", MovieSceneRouting.Classify(prompt, dialogue:true));
    }

    [Fact]
    public void Scene_preferences_respect_all_admission_gates()
    {
        using var http = new HttpClient(new Recorder());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["ProviderRouting:Seedance:ApiKey"]="seed-test",["SAND_API_KEY"]="sand-test" }).Build();
        var adapter = new SeedanceMovieVideoProvider(http,config,Options.Create(new MovieVideoOptions {Enabled=true}),new Recorder());
        var selector = new MovieRouteSelector(null!,new MovieVideoProviderRegistry(MovieOutputProfile.All.Select(adapter.ForModel)),null!);
        var sand = MovieOutputProfile.Find("sand")!.Route;
        var seed = MovieOutputProfile.Find("sd26")!.Route;
        var rule = new RoutingRule("Smart",null,10,25,100,60,0,70,[
            new(sand,true,90,50,30,[0,60,75]), new(seed,true,90,50,30,[90,90,90])],
            new() { ["dialogue"]=sand, ["action"]=seed },true);
        var state = new RoutingSnapshot("movie-video",Guid.NewGuid(),rule,0,0,[],null);
        Assert.True(RouteRanking.Valid(rule,[sand,seed]));
        Assert.False(RouteRanking.Valid(rule with {MovieSceneModels=new(){ ["dialogue"]="bad" }},[sand,seed]));
        Assert.False(RouteRanking.Valid(rule with {MovieSceneModels=new(){ ["unknown"]=sand }},[sand,seed]));
        Assert.True(selector.Pick(state,5,"16:9","1080p","Standard","dialogue")?.VoiceSync);
        Assert.Equal("sand",selector.Pick(state,5,"9:16","1080p","Cinematic","dialogue")?.Provider.Key);
        Assert.Equal("sd26",selector.Pick(state,5,"16:9","1080p","Standard","action")?.Provider.Key);
        Assert.Equal("sd26",selector.Pick(state,5,"16:9","720p","Standard","dialogue")?.Provider.Key);
        Assert.Equal("sd26",selector.Pick(state,5,"16:9","1080p","Fast","dialogue")?.Provider.Key);
        Assert.Null(selector.Pick(state with {TodayUsd=25},5,"16:9","1080p","Standard","dialogue"));
        Assert.Equal("sd26",selector.Pick(state with {Rule=rule with {Mode="Manual",Pinned=seed}},5,"16:9","1080p","Standard","dialogue")?.Provider.Key);
        var history = new Dictionary<string,RouteHealth> { [sand] = new(0,6,0,null,0,0) };
        Assert.Equal("sd26",selector.Pick(state with {Health=history},5,"16:9","1080p","Standard","dialogue")?.Provider.Key);
        Assert.Equal("sd26",selector.Pick(state with {Rule=rule with {Choices=[rule.Choices[0] with {Enabled=false},rule.Choices[1]]}},5,"16:9","1080p","Standard","dialogue")?.Provider.Key);
    }

    [Fact]
    public async Task Reference_audio_is_sent_only_to_sand_with_image_reference_and_silent_output()
    {
        var recorder = new Recorder();
        using var client = new HttpClient(recorder);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["ProviderRouting:Seedance:ApiKey"]="seed-test",["SAND_API_KEY"]="sand-test" }).Build();
        var adapter = new SeedanceMovieVideoProvider(client,config,Options.Create(new MovieVideoOptions {Enabled=true}),recorder);
        var price = new MovieGenerationCostRequest(5,"1080p","1080p","Standard","native");
        var req = new MovieVideoGenerationRequest(MovieStudioOperations.QuickMovie,Guid.NewGuid(),Guid.NewGuid(),
            Guid.NewGuid(),null,null,"Follow the approved voice.",5,"16:9","film","en",null,null,null,null,
            SourceResolution:"1080p",TargetResolution:"1080p",QualityTier:"Standard",ProcessingPath:"native",
            SelectedProviderKey:"sand",SelectedProviderModelKey:"magi-2",ExpectedPriceIntent:price,
            QuoteFingerprint:"approved",VoiceReferenceData:"data:audio/wav;base64,UklGRg==");
        var sand=adapter.ForModel(MovieOutputProfile.Find("sand")!);
        Assert.DoesNotContain("UklGR",JsonSerializer.Serialize(req));
        await sand.SubmitAsync(req,default);
        await sand.SubmitAsync(req with {Operation=MovieStudioOperations.SceneClip,MovieShotId=Guid.NewGuid(),
            ApprovedFrameAssetId=Guid.NewGuid(),ProductionShotPrompt="A speaking actor.",
            SourceImageUri="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAKAAAABaCAIAAACwpMoFAAAAQElEQVR4nO3BAQ0AAADCoPdPbQ8HFAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA8GOpGgABimw4TgAAAABJRU5ErkJggg=="},default);
        Assert.Equal("reference_audio",recorder.Posts[0].GetProperty("content")[1].GetProperty("role").GetString());
        Assert.Equal("reference_image",recorder.Posts[1].GetProperty("content")[1].GetProperty("role").GetString());
        Assert.Equal("reference_audio",recorder.Posts[1].GetProperty("content")[2].GetProperty("role").GetString());
        Assert.False(recorder.Posts[1].GetProperty("generate_audio").GetBoolean());
        var seed=MovieOutputProfile.Find("sd26")!;
        await Assert.ThrowsAsync<MovieVideoProviderException>(() => adapter.ForModel(seed).SubmitAsync(
            req with {SelectedProviderKey=seed.Key,SelectedProviderModelKey=seed.Model}, default));
        Assert.Equal(2,recorder.Posts.Count);
    }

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
        Assert.Equal(3, MovieOutputProfile.All.Length);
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
        Assert.Equal(3,recorder.Posts.Count);
    }

    [Fact]
    public void Recommended_trio_keeps_retired_receipts_read_only_and_never_splits_long_clips()
    {
        using var client = new HttpClient(new Recorder());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["ProviderRouting:Seedance:ApiKey"]="fixture", ["SAND_API_KEY"]="fixture" }).Build();
        var adapter = new SeedanceMovieVideoProvider(client, config, Options.Create(new MovieVideoOptions { Enabled=true }), new Recorder());
        var profiles = MovieOutputProfile.ReceiptProfiles;
        var registry = new MovieVideoProviderRegistry(profiles.Select(adapter.ForModel));
        var selector = new MovieRouteSelector(null!,registry,null!);
        var choices = profiles.Select(p => new RouteChoice(p.Route,true,90,50,30,p.Suggested)).ToArray();
        var rule = new RoutingRule("Smart",null,100,200,300,60,0,70,choices,
            new(){["dialogue"]="sand/magi-2", ["action"]=MovieOutputProfile.Find("sd26")!.Route},true);
        var state = new RoutingSnapshot("movie-video", Guid.NewGuid(),rule,0,0,[],null);
        foreach (var old in profiles.Except(MovieOutputProfile.All))
        {
            Assert.True(registry.Resolve(old.Key).IsAvailable);
            Assert.False(MovieOutputProfile.CanSubmit(registry.Resolve(old.Key)));
            Assert.Null(selector.Pick(state with { Rule = rule with { Mode = "Manual", Pinned = old.Route } },
                5,"16:9","720p","Standard"));
        }
        foreach (var duration in new[]{5,10,15,20,30})
        {
            Assert.Equal("sd26flash",selector.Pick(state,duration,"16:9","480p","Fast")?.Provider.Key);
            Assert.Equal("sd26flash",selector.Pick(state,duration,"9:16","720p","Standard")?.Provider.Key);
            Assert.Equal("sand",selector.Pick(state,duration,"16:9","1080p","Standard")?.Provider.Key);
            Assert.True(selector.Pick(state,duration,"16:9","1080p","Cinematic","dialogue")?.VoiceSync);
            Assert.Equal("sd26",selector.Pick(state,duration,"16:9","1080p","Cinematic","action")?.Provider.Key);
            Assert.Equal("sd26",selector.Pick(state,duration,"16:9","2160p","Cinematic")?.Provider.Key);
        }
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
        var fast = MovieOutputProfile.Find("sd26flash")!;
        var standard = MovieOutputProfile.Find("sd26")!;
        var state = new RoutingSnapshot("movie-video", Guid.NewGuid(),
            new RoutingRule("Economy",null,10,25,100,60,0,70,[
                new RouteChoice(fast.Route,true,90,50,30,[100,20,0]),
                new RouteChoice(standard.Route,true,90,50,30,[40,100,0])
            ]),0,0,[],null);
        Assert.Equal(fast.Key, selector.Pick(state,5,"16:9","720p","Fast")?.Provider.Key);
        Assert.Equal(standard.Key, selector.Pick(state,5,"16:9","720p","Standard")?.Provider.Key);
        Assert.Equal(fast.Key, selector.Pick(state,30,"9:16","720p","Fast")?.Provider.Key);
        Assert.Null(selector.Pick(state,5,"16:9","720p","Cinematic"));
        Assert.Null(selector.Pick(state,5,"16:9","480p","Cinematic"));
        Assert.Null(selector.Pick(state with { TodayUsd=25 },5,"16:9","720p","Standard"));
        Assert.Null(selector.Pick(state with { Rule=state.Rule with {Mode="Paused"} },5,"16:9","720p","Standard"));
    }

    [Fact]
    public void Tier_and_cost_checks_do_not_substitute_a_different_resolution()
    {
        var p = MovieOutputProfile.Find("sd26")!;
        Assert.True(p.Supports(30,"9:16","720p"));
        Assert.False(p.Supports(30,"9:16","480p"));
        Assert.Null(MovieOutputProfile.Find("sd20"));
        Assert.Null(MovieOutputProfile.Find("sd25flash"));
        Assert.Equal(7.5816m,p.Price(new(30,"720p","720p","Standard","native"),8m).MaximumAmountUsd);
        Assert.False(p.Price(new(30,"720p","720p","Standard","native"),4m).IsEstimated);
        var choice = new RouteChoice(p.Route,true,90,50,30,[0,80,0]);
        Assert.Equal(0,MovieOutputProfile.Priority(choice,"Fast"));
        Assert.Equal(80,MovieOutputProfile.Priority(choice,"Standard"));
        Assert.Equal(0,MovieOutputProfile.Priority(choice with { Enabled=false },"Standard"));
    }
}
