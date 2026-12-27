using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Operations;
using Taslim.Api.Domain;
using Taslim.Api.Voice;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Usage;
using Microsoft.Extensions.Options;
using Taslim.Api.Persistence;
using Xunit;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class ProviderRoutingTests : IClassFixture<MusicOwnerMarginApiFactory>
{
    private readonly MusicOwnerMarginApiFactory factory;
    public ProviderRoutingTests(MusicOwnerMarginApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    private static RoutingRule Rule(string mode) => new(mode, mode == "Manual" ? "a" : null, 1, 1, 3, 55, 20, 75,
        [new("a",true,60,20,30),new("b",true,95,100,30)]);
    private static RoutingSnapshot State(string mode) => new("chat", Guid.NewGuid(), Rule(mode), 0, 0, [], null);
    private static readonly RouteOption[] Available = [new("a",0.5m),new("b",0.8m)];

    [Theory]
    [InlineData("Economy","a")]
    [InlineData("Smart","b")]
    [InlineData("Premium","b")]
    [InlineData("Manual","a")]
    public void Selects_according_to_policy(string mode, string key)
    {
        var result = RouteRanking.Choose(State(mode), Available);
        Assert.Equal(key,result.Key);
        Assert.Equal(result.CostUsd * 1.3m, result.QuotedUsd);
    }

    [Fact]
    public void Honors_floors_caps_and_health_without_relaxing_a_pin()
    {
        var state = State("Manual");
        state.Health["a"] = new(2,3,1,null,0,0);
        Assert.Throws<RouteBlockedException>(() => RouteRanking.Choose(state,Available));
        Assert.Equal("b",RouteRanking.Choose(state with { Rule = Rule("Economy") },Available).Key);
        foreach (var blocked in new[] { State("Paused"), State("Default"), State("Smart") with { TodayUsd = .51m },
            State("Smart") with { MonthUsd = 2.51m }, State("Smart") with { Rule = Rule("Smart") with { MinMarginPercent = 24 } },
            State("Smart") with { Rule = Rule("Smart") with { MinQuality = 100 } } })
            Assert.Throws<RouteBlockedException>(() => RouteRanking.Choose(blocked,Available));
        Assert.Throws<RouteBlockedException>(() => RouteRanking.Choose(State("Smart"), [new("a",0),new("b",-1)]));
        Assert.False(RouteRanking.Valid(Rule("Smart"),["a"]));
        Assert.False(RouteRanking.Valid(Rule("Manual") with { Pinned = "other" },["a","b"]));
    }

    [Fact]
    public async Task Reservations_recheck_revision_caps_and_prevent_repeat_submissions()
    {
        var state = State("Economy") with { Department = "test-dept" };
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var row = new ProviderRoutePolicy { Department = state.Department, Revision = state.Revision,
            SettingsJson = JsonSerializer.Serialize(state.Rule), UpdatedUtc = DateTime.UtcNow };
        db.ProviderRoutePolicies.Add(row);
        await db.SaveChangesAsync();
        var router = scope.ServiceProvider.GetRequiredService<ProviderRouting>();
        var decision = RouteRanking.Choose(state,Available);
        var id = Guid.NewGuid();
        await using (var lease = await router.ReserveAsync(decision,default,id)) lease.Complete(.5m);
        await Assert.ThrowsAsync<RouteBlockedException>(() => router.ReserveAsync(decision,default,id));
        await using (await router.ReserveAsync(decision, default)) { }
        Assert.Equal(1m,router.Read(state.Department)!.TodayUsd);
        Assert.Equal(1,router.Read(state.Department)!.Health["a"].Failed);
        await Assert.ThrowsAsync<RouteBlockedException>(() => router.ReserveAsync(decision,default));
        row.Revision = Guid.NewGuid();
        row.SettingsJson = JsonSerializer.Serialize(state.Rule with { DayUsd = 2 });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<RouteBlockedException>(() => router.ReserveAsync(decision,default));
    }

    [Fact]
    public async Task Two_workers_cannot_both_spend_the_remaining_budget()
    {
        var state = State("Economy") with { Department = "contention" };
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.ProviderRoutePolicies.Add(new ProviderRoutePolicy { Department = state.Department, Revision = state.Revision,
            SettingsJson = JsonSerializer.Serialize(state.Rule), UpdatedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var router = scope.ServiceProvider.GetRequiredService<ProviderRouting>();
        var decision = RouteRanking.Choose(state,[new("a",.75m)]);
        async Task<bool> TryReserve()
        {
            try
            {
                await using var lease = await router.ReserveAsync(decision,default);
                lease.Complete(.75m);
                return true;
            }
            catch (RouteBlockedException) { return false; }
        }
        var results = await Task.WhenAll(Task.Run(TryReserve),Task.Run(TryReserve));
        Assert.Single(results.Where(success => success));
        Assert.Equal(.75m, router.Read("contention")!.MonthUsd);
    }

    [Fact]
    public async Task Voice_at_exact_limit_keeps_profile_and_stale_queued_work_is_blocked()
    {
        using var scope = factory.Services.CreateScope();
        var s = scope.ServiceProvider;
        var db = s.GetRequiredService<TaslimDbContext>();
        var voice = s.GetRequiredService<IOptions<VoiceGenerationOptions>>().Value;
        voice.Enabled = true;
        voice.ProviderKey = "openai";
        voice.Model = "fixture-voice";
        voice.PricingUsdPerMillionCharacters = 10000;
        voice.SupportedLanguages = ["en"];
        var ai = s.GetRequiredService<IOptions<AiOptions>>().Value;
        ai.OpenAI.Enabled = true;
        ai.OpenAI.ApiKey = "fixture";
        var rule = Rule("Smart") with { Choices = [new("openai/fixture-voice",true,80,50,30)] };
        var row = new ProviderRoutePolicy { Department = "voice", Revision = Guid.NewGuid(),
            SettingsJson = JsonSerializer.Serialize(rule), UpdatedUtc = DateTime.UtcNow };
        db.ProviderRoutePolicies.Add(row);
        await db.SaveChangesAsync();
        var routes = s.GetRequiredService<ProviderRouteCatalog>();
        var input = new VoiceGenerationInput(Guid.NewGuid(),null,new string('x',100),"en","neutral","conversational",null,null);
        var job = new GenerationJob { Id = Guid.NewGuid(), JobType = GenerationJobTypes.VoiceGenerate,
            EstimatedProviderCostUsd = 1, EstimatedProviderCostKnown = true, InputJson = VoiceGenerationContractMapper.SerializeInput(input) };
        routes.Pin(job);
        Assert.Equal(row.Revision,job.ProviderRoutingRevision);
        var cap = VoiceGenerationCostEstimator.Estimate(input,voice);
        await using (var lease = await routes.AdmitJobAsync(db,job,cap,default))
        {
            Assert.Equal("fixture-voice",routes.Voice(input,job).Model);
            Assert.Throws<RouteBlockedException>(() => routes.Voice(input));
            lease!.Complete(1);
        }
        row.Revision = Guid.NewGuid();
        row.SettingsJson = JsonSerializer.Serialize(rule with { DayUsd = 2 });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<RouteBlockedException>(() => routes.AdmitJobAsync(db,job,cap,default));
        Assert.Throws<RouteBlockedException>(() => routes.Voice(input,job));
    }

    [Fact]
    public async Task Text_routes_are_priced_capability_filtered_and_pinned()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        foreach (var name in new[] { "one", "two" })
        {
            var path = "Ai:Models:" + name + ":";
            config[path+"ProviderKey"] = name == "one" ? "gemini" : "openai";
            config[path+"SupportsVision"] = "true";
            config[path+"PricingVersion"] = "v1";
            config[path+"PricingSource"] = "fixture";
            config[path+"PricingEffectiveDateUtc"] = "2025-01-01T00:00:00Z";
            config[path+"InputPricePerMillion"] = name == "one" ? "1" : "2";
            config[path+"CachedInputPricePerMillion"] = "1";
            config[path+"OutputPricePerMillion"] = "3";
        }
        config["ProviderRouting:gemini:Enabled"] = "true";
        config["ProviderRouting:gemini:ApiKey"] = "fixture";
        var rule = Rule("Economy") with { Choices = [new("gemini/one",true,65,50,30),new("openai/two",true,90,80,30)] };
        var row = new ProviderRoutePolicy { Department = "documents", Revision = Guid.NewGuid(),
            SettingsJson = JsonSerializer.Serialize(rule), UpdatedUtc = DateTime.UtcNow };
        db.ProviderRoutePolicies.Add(row);
        await db.SaveChangesAsync();
        var router = new AiModelRouter(Options.Create(new AiOptions { OpenAI = new() { Enabled = true, ApiKey = "fixture" } }),
            new AiModelCatalog(config),scope.ServiceProvider.GetRequiredService<ProviderRouting>(),config);
        var request = new AiChatRequest([new("user","Hello")],"Test","Smart",MaxOutputTokens:200) { Department = "documents" };
        Assert.Equal("gemini",router.Select(request).ProviderKey);
        var attachment = new AiChatRequest(request.Messages,"Test","Smart", MaxOutputTokens:200,
            Attachments:[new("picture","image/png",null,"data:image/png;base64,AAAA")]) { Department = "documents" };
        Assert.Equal("openai",router.Select(attachment).ProviderKey);
        row.Revision = Guid.NewGuid();
        row.SettingsJson = JsonSerializer.Serialize(rule with { Mode = "Premium" });
        await db.SaveChangesAsync();
        Assert.Throws<AiProviderUnavailableException>(() => router.Select(request));
    }

    [Fact]
    public async Task Owner_only_csrf_protected_stale_edits_rejected_and_preview_free()
    {
        const string url = "/api/admin/owner/provider-routing";
        using var client = factory.CreateClient();
        var owner = await RegisterAsync(client, $"routes-{Guid.NewGuid():N}@example.com");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = owner.User.Id.ToString("D");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, owner.User.Email);
        var view = await client.GetFromJsonAsync<JsonElement>(url);
        var flash = view.GetProperty("movieModels").EnumerateArray()
            .Single(m => m.GetProperty("name").GetString() == "Seedance 2.6 Flash");
        var key = flash.GetProperty("key").GetString();
        Assert.Equal("sd26flash/dreamina-seedance-2-6-flash-261215", key);
        var movie = view.GetProperty("departments").EnumerateArray().Select(d => d.GetProperty("state"))
            .Single(d => d.GetProperty("department").GetString() == "movie-video");
        var choice = movie.GetProperty("rule").GetProperty("choices").EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == key);
        Assert.False(choice.GetProperty("enabled").GetBoolean());
        var testPath = url + "/movie-video/check";
        var draft = Rule("Smart") with { Choices = [new(key!, true, 85, 70, 30, [90, 0, 0])] };
        var probe = new { rule = draft, seconds = 5, ratio = "16:9", resolution = "720p" };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(testPath, probe)).StatusCode);
        var routes = await SendWithCsrfAsync(client, HttpMethod.Post, testPath, probe);
        Assert.True(routes.IsSuccessStatusCode, await routes.Content.ReadAsStringAsync());
        var result = await routes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(3, result.GetProperty("results").GetArrayLength());
        Assert.All(result.GetProperty("results").EnumerateArray().Skip(1), row => Assert.False(row.TryGetProperty("model", out _)));
        Assert.Equal(HttpStatusCode.BadRequest, (await SendWithCsrfAsync(client, HttpMethod.Post, testPath,
            new { rule = draft, seconds = 31, ratio = "9:16", resolution = "720p" })).StatusCode);
        var rule = Rule("Paused") with { Choices = [] };
        var input = new { revision = Guid.Empty, rule };
        var path = url + "/chat";
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PutAsJsonAsync(path,input)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SendWithCsrfAsync(client,HttpMethod.Put,path,new { revision = Guid.Empty, rule = Rule("Smart") })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await SendWithCsrfAsync(client,HttpMethod.Put,path,input)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await SendWithCsrfAsync(client,HttpMethod.Put,path,input)).StatusCode);
        var preview = await SendWithCsrfAsync(client,HttpMethod.Post,path+"/preview",new { rule, estimates = new {} });
        Assert.True((await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("blocked").GetBoolean());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(db.ProviderRouteAttempts.Any(x => x.Department == "chat"));
        Assert.Single(db.AdminOperationAuditEvents.Where(x => x.Action == "update_provider_routing"));
        Assert.Equal(HttpStatusCode.OK,(await SendWithCsrfAsync(client,HttpMethod.Put,url + "/all",input)).StatusCode);
        var service = scope.ServiceProvider.GetRequiredService<ProviderRouting>();
        Assert.Equal("Paused",service.Read("movie-video")?.Rule.Mode);
        var restore = new { revision = service.Read("all")!.Revision, rule = rule with { Mode = "Default" } };
        Assert.Equal(HttpStatusCode.OK,(await SendWithCsrfAsync(client,HttpMethod.Put,url + "/all",restore)).StatusCode);
        Assert.Null(service.Read("movie-video"));
        using var adminClient = factory.CreateClient();
        var admin = await RegisterAsync(adminClient, $"admin-{Guid.NewGuid():N}@example.com");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, admin.User.Email);
        Assert.Equal(HttpStatusCode.Forbidden,(await adminClient.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await SendWithCsrfAsync(adminClient,HttpMethod.Put,path,input)).StatusCode);
    }
}
