using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Persistence;
using Taslim.Api.Registration;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class PhoneRegistrationTests
{
    private const string Phone = "+1 202 555 0142";
    private const string Other = "+12025550141";
    private const string Mail = "person@example.test";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeSender : IRegistrationSender
    {
        public bool Accept = true;
        public List<(string Phone, string Code)> Sent { get; } = [];
        public Task<bool> SendAsync(string phone, string code, CancellationToken ct)
        {
            Sent.Add((phone, code));
            return Task.FromResult(Accept);
        }
    }

    private sealed class Factory(int max = 30) : TaslimApiFactory
    {
        public Clock Clock { get; } = new();
        public FakeSender Sender { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<IRegistrationSender>(Sender);
                services.PostConfigure<PhoneRegistrationOptions>(o =>
                {
                    o.Required = true;
                    o.WhatsAppOnlyConfirmed = true;
                    o.HashKey = new string('x', 40);
                    o.ApiKey = "fake";
                    o.DailySendLimit = max;
                });
            });
        }

        public async Task<HttpClient> Start()
        {
            var client = CreateClient();
            using var scope = Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreatedAsync();
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
            return client;
        }
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, string phone = Phone, string email = Mail) =>
        client.PostAsJsonAsync("/api/auth/register/code", new { phone, email });

    private static async Task<Guid> RequestCode(HttpClient client, string phone = Phone, string email = Mail)
    {
        using var response = await Send(client, phone, email);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(body.EnumerateObject());
        return body.GetProperty("challengeId").GetGuid();
    }

    private static Task<HttpResponseMessage> Register(HttpClient client, Guid? challengeId, string? verificationCode,
        string phone = Phone, string email = Mail, string password = "A_Strong_Test!42") =>
        client.PostAsJsonAsync("/api/auth/register",
            new { displayName = "Phone Test", email, password, phone, challengeId, verificationCode });

    [Theory]
    [InlineData("+964 750 123 4567", "+9647501234567")]
    [InlineData("+971 50 123 4567", "+971501234567")]
    [InlineData("+1 (202) 555-0142", "+12025550142")]
    [InlineData("07501234567", null)]
    [InlineData("+12345", null)]
    [InlineData("+1-202-555-0142 ext 9", null)]
    public void International_numbers_are_canonical(string input, string? expected) =>
        Assert.Equal(expected, PhoneRegistration.Normalize(input));

    [Fact]
    public async Task No_user_or_credit_before_proof_and_only_one_grant_after_replay_or_different_email()
    {
        using var app = new Factory();
        using var client = await app.Start();
        var policy = await client.GetFromJsonAsync<JsonElement>("/api/auth/password-policy");
        Assert.True(policy.GetProperty("phoneRequired").GetBoolean());
        using var bypass = await client.PostAsJsonAsync("/api/auth/register",
            new { displayName = "Person", email = Mail, password = "A_Strong_Test!42" });
        Assert.Equal(HttpStatusCode.BadRequest, bypass.StatusCode);
        var id = await RequestCode(client);
        var (phone, code) = Assert.Single(app.Sender.Sent);
        Assert.Equal("+12025550142", phone);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(client, id, code, Other)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(client, id, code, email: "other@example.test")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(client, id, code, password: "weak")).StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Empty(await db.Users.ToListAsync());
        Assert.Empty(await db.SignupPhoneClaims.ToListAsync());
        Assert.Empty(await db.CreditLedgerEntries.ToListAsync());
        Assert.Equal(HttpStatusCode.OK, (await Register(client, id, code, phone)).StatusCode);
        using var another = await app.Start();
        app.Clock.Now = app.Clock.Now.AddMinutes(2);
        var second = await RequestCode(another, phone, "other@example.test");
        Assert.Single(app.Sender.Sent);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(another, second, code, phone, "other@example.test")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(another, id, code)).StatusCode);
        Assert.Single(await db.Users.ToListAsync());
        Assert.Single(await db.Workspaces.ToListAsync());
        Assert.Single(await db.SignupPhoneClaims.ToListAsync());
        Assert.Single(await db.CreditLedgerEntries.ToListAsync());
    }

    [Fact]
    public async Task Cooldown_resend_attempt_limit_expiry_and_global_cap()
    {
        using var app = new Factory(3);
        using var client = await app.Start();
        var id = await RequestCode(client);
        var code = app.Sender.Sent.Last().Code;
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client, "+12025550142", "new@example.test")).StatusCode);
        app.Clock.Now = app.Clock.Now.AddMinutes(1);
        var second = await RequestCode(client);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(client, id, code)).StatusCode);
        var current = app.Sender.Sent.Last().Code;
        for (int i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await Register(client, second, current == "123456" ? "234567" : "123456")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(client, second, current)).StatusCode);
        app.Clock.Now = app.Clock.Now.AddMinutes(1);
        var last = await RequestCode(client);
        app.Clock.Now = app.Clock.Now.AddMinutes(5);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(client, last, app.Sender.Sent.Last().Code)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client, Other, "new@example.test")).StatusCode);
        Assert.Equal(3, app.Sender.Sent.Count);
    }

    [Fact]
    public async Task Missing_configuration_or_failed_send_cannot_issue_a_session()
    {
        using var closed = new Factory(0);
        using var blocked = await closed.Start();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(blocked)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Register(blocked, null, null)).StatusCode);
        Assert.Empty(closed.Sender.Sent);
        using var app = new Factory(1);
        using var client = await app.Start();
        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(anonymous)).StatusCode);
        Assert.Empty(app.Sender.Sent);
        app.Sender.Accept = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(client)).StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var challenge = await db.SignupChallenges.SingleAsync();
        Assert.False(challenge.Delivered);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register(client, challenge.Id, app.Sender.Sent.Single().Code)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client, Other, "other@example.test")).StatusCode);
        Assert.Empty(await db.Users.ToListAsync());
        Assert.Empty(await db.CreditLedgerEntries.ToListAsync());
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://otp.arqam.tech/api/sms/otp", request.RequestUri?.AbsoluteUri);
            Assert.Equal("fake", request.Headers.GetValues("X-API-Key").Single());
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("+12025550142", payload.GetProperty("phoneNumber").GetString());
            Assert.Equal("000001", payload.GetProperty("otpCode").GetString());
            Assert.Equal(2, payload.EnumerateObject().Count());
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { success = true, messageId = Guid.NewGuid(), status = Calls == 1 ? "sent" : "rejected" })
            };
        }
    }

    [Fact]
    public async Task Sender_requires_channel_confirmation_and_exact_ack_without_fallback()
    {
        var settings = new PhoneRegistrationOptions { DailySendLimit = 1, Required = true, ApiKey = "fake", HashKey = new string('x', 40) };
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var sender = new ArqamRegistrationSender(client, Options.Create(settings));
        Assert.False(await sender.SendAsync("+12025550142", "000001", default));
        Assert.Equal(0, handler.Calls);
        settings.WhatsAppOnlyConfirmed = true;
        Assert.True(await sender.SendAsync("+12025550142", "000001", default));
        Assert.False(await sender.SendAsync("+12025550142", "000001", default));
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("true", "true", "fake", true, true, 3, true)]
    [InlineData("true", "true", "fake", false, true, 3, false)]
    [InlineData("true", "true", "fake", true, false, 3, false)]
    [InlineData("true", "true", "fake", true, true, 0, false)]
    [InlineData("false", "true", "fake", true, true, 3, false)]
    [InlineData(null, "true", "fake", true, true, 3, false)]
    [InlineData("unknown", "true", "fake", true, true, 3, false)]
    [InlineData("true", "false", "fake", true, true, 3, false)]
    [InlineData("true", null, "fake", true, true, 3, false)]
    [InlineData("true", "true", null, true, true, 3, false)]
    public async Task Arqam_project_uses_its_own_key_and_cannot_activate_registration_or_bypass_limits(
        string? enabled, string? confirmed, string? key, bool required, bool hasHashKey, int limit, bool ready)
    {
        using var factory = new TaslimApiFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ArqamOtp:Enabled"] = enabled,
                ["ArqamOtp:ApiKey"] = key,
                ["ArqamOtp:WhatsAppOnlyConfirmed"] = confirmed,
                ["PhoneRegistration:Required"] = required.ToString(),
                ["PhoneRegistration:DailySendLimit"] = limit.ToString(),
                ["PhoneRegistration:HashKey"] = hasHashKey ? new string('x', 40) : null,
                // A partial project must never pick up a stale key or channel confirmation.
                ["PhoneRegistration:ApiKey"] = "wrong-project",
                ["PhoneRegistration:WhatsAppOnlyConfirmed"] = "true"
            })));
        var options = app.Services.GetRequiredService<IOptions<PhoneRegistrationOptions>>();
        Assert.Equal(required, options.Value.Required);
        Assert.Equal(ready, options.Value.Ready);

        var handler = new Handler();
        using var http = new HttpClient(handler);
        var sender = new ArqamRegistrationSender(http, options);
        Assert.Equal(ready, await sender.SendAsync("+12025550142", "000001", default));
        Assert.Equal(ready ? 1 : 0, handler.Calls);
    }

    [Fact]
    public async Task Provider_settings_alone_keep_registration_and_delivery_off()
    {
        using var factory = new TaslimApiFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ArqamOtp:Enabled"] = "true",
                ["ArqamOtp:ApiKey"] = "fake",
                ["ArqamOtp:WhatsAppOnlyConfirmed"] = "true"
            })));
        var options = app.Services.GetRequiredService<IOptions<PhoneRegistrationOptions>>();
        Assert.False(options.Value.Required);
        Assert.False(options.Value.Ready);
        using var client = app.CreateClient();
        var policy = await client.GetFromJsonAsync<JsonElement>("/api/auth/password-policy");
        Assert.False(policy.GetProperty("phoneRequired").GetBoolean());
        Assert.False(policy.GetProperty("phoneAvailable").GetBoolean());
    }

    [Fact]
    public async Task Owner_limit_takes_effect_on_the_next_send_without_resetting_usage_or_bypassing_server_stop()
    {
        using var app = new Factory(max: 1);
        using var client = await app.Start();
        await RequestCode(client);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client, Other, "two@example.test")).StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var limit = new SignupOtpLimit { DailyLimit = 2, Revision = Guid.NewGuid() };
        db.SignupOtpLimits.Add(limit);
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client)).StatusCode);
        await RequestCode(client, Other, "two@example.test");
        app.Clock.Now = app.Clock.Now.AddMinutes(2);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client)).StatusCode);
        limit.DailyLimit = 1;
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client)).StatusCode);
        app.Clock.Now = app.Clock.Now.AddDays(1);
        await RequestCode(client);
        app.Services.GetRequiredService<IOptions<PhoneRegistrationOptions>>().Value.DailySendLimit = 0;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(client, Other, "two@example.test")).StatusCode);
        Assert.Equal(3, app.Sender.Sent.Count);
    }

    [DisposablePostgresFact]
    public async Task Separate_postgres_connections_cannot_send_twice_or_redeem_the_same_phone_twice()
    {
        var root = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"otp_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(root);
        await admin.OpenAsync();
        await new NpgsqlCommand($"CREATE SCHEMA {schema}", admin).ExecuteNonQueryAsync();
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(root) { SearchPath = schema, Pooling = false };
            var cfg = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped.ConnectionString).Options;
            await using var setup = new TaslimDbContext(cfg);
            await setup.Database.EnsureCreatedAsync();
            var settings = Options.Create(new PhoneRegistrationOptions { Required = true, WhatsAppOnlyConfirmed = true,
                ApiKey = "fake", HashKey = new string('x', 40), DailySendLimit = 3 });
            var sender = new FakeSender();
            var clock = new Clock();
            async Task<(SendResult Status, Guid Id)> SendOnce()
            {
                await using var db = new TaslimDbContext(cfg);
                return await new PhoneRegistration(db, settings, clock, sender).SendAsync(Phone, Mail, default);
            }
            var requests = await Task.WhenAll(SendOnce(), SendOnce());
            var challenge = Assert.Single(requests, r => r.Status == SendResult.Submitted);
            Assert.Single(requests, r => r.Status == SendResult.Limited);
            var code = Assert.Single(sender.Sent).Code;
            async Task<bool> Redeem()
            {
                await using var db = new TaslimDbContext(cfg);
                await using var tx = await db.Database.BeginTransactionAsync();
                var ok = await new PhoneRegistration(db, settings, clock, sender)
                    .ClaimAsync(Phone, Mail, challenge.Id, code, Guid.NewGuid(), default);
                await tx.CommitAsync();
                return ok;
            }
            var results = await Task.WhenAll(Redeem(), Redeem());
            Assert.Single(results, accepted => accepted);
            Assert.Single(await setup.SignupPhoneClaims.ToListAsync());
        }
        finally
        {
            await new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin).ExecuteNonQueryAsync();
        }
    }
}
