using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Persistence;
using Taslim.Api.Registration;
using Xunit;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class OwnerSignupOtpTests
{
    private const string Url = "/api/admin/owner/signup-otp";

    [Fact]
    public async Task Only_confirmed_platform_owner_can_change_the_shared_limit_with_current_revision_and_csrf()
    {
        using var factory = new MusicOwnerMarginApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        await db.Database.EnsureCreatedAsync();
        using var client = factory.CreateClient();
        using var admin = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        var owner = await RegisterAsync(client, $"owner-{Guid.NewGuid():N}@example.com");
        var other = await RegisterAsync(admin, $"admin-{Guid.NewGuid():N}@example.com");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = owner.User.Id.ToString("D");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, owner.User.Email);
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, other.User.Email);

        var config = factory.Services.GetRequiredService<IOptions<PhoneRegistrationOptions>>().Value;
        config.DailySendLimit = 1000;
        config.Required = config.WhatsAppOnlyConfirmed = true;
        config.ApiKey = "fixture-secret";
        config.HashKey = new string('x', 48);
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        foreach (var age in new[] { 1, 2, 25 })
            db.SignupChallenges.Add(new SignupChallenge
            {
                Id = Guid.NewGuid(), CreatedAt = now.AddHours(-age), ExpiresAt = now.AddHours(-age).AddMinutes(5),
                PhoneHash = "redacted-phone", EmailHash = "redacted-email", CodeHash = [1], Delivered = age == 1
            });
        await db.SaveChangesAsync();

        var update = new { revision = Guid.Empty, expectedLimit = 1000, dailyLimit = 1500 };
        Task<HttpResponseMessage> Put(object change) => SendWithCsrfAsync(client, HttpMethod.Put, Url, change);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendWithCsrfAsync(admin, HttpMethod.Put, Url, update)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Url, update)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(update with { dailyLimit = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(new { expectedLimit = 1000, dailyLimit = 1400 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Put(update with { expectedLimit = 999 })).StatusCode);

        var initial = await client.GetAsync(Url);
        Assert.True(initial.Headers.CacheControl?.NoStore);
        var snapshot = await initial.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1000, snapshot.GetProperty("dailyLimit").GetInt32());
        Assert.Equal(2, snapshot.GetProperty("used").GetInt32());
        Assert.Equal(998, snapshot.GetProperty("remaining").GetInt32());
        Assert.DoesNotContain("fixture-secret", snapshot.ToString());
        Assert.DoesNotContain("redacted", snapshot.ToString());
        Assert.DoesNotContain(config.HashKey, snapshot.ToString());

        var saved = await Put(update);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var body = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1498, body.GetProperty("remaining").GetInt32());
        var revision = body.GetProperty("revision").GetGuid();
        Assert.NotEqual(Guid.Empty, revision);
        Assert.Equal(HttpStatusCode.Conflict, (await Put(update)).StatusCode);
        var change = Assert.Single(await db.AdminOperationAuditEvents.Where(x => x.Action == "update_signup_otp_limit").ToListAsync());
        Assert.Equal(owner.User.Id, change.ActorUserId);
        Assert.Equal("1000", change.BeforeState);
        Assert.Equal("1500", change.AfterState);
        var lower = new { revision, expectedLimit = 1500, dailyLimit = 1 };
        Assert.Equal(HttpStatusCode.OK, (await Put(lower)).StatusCode);
        var read = await client.GetFromJsonAsync<JsonElement>(Url);
        Assert.Equal(0, read.GetProperty("remaining").GetInt32());
        Assert.Equal(2, read.GetProperty("history").GetArrayLength());
        Assert.Equal(3, await db.SignupChallenges.CountAsync());
        config.DailySendLimit = 0;
        Assert.False((await client.GetFromJsonAsync<JsonElement>(Url)).GetProperty("enabled").GetBoolean());
    }
}
