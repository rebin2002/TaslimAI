using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Taslim.Api.Domain;
using Taslim.Api.Email;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class PasswordRecoveryRateLimitHttpAcceptanceTests
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task Fixed_window_is_per_resolved_account_when_clients_share_a_peer_and_forge_forwarding_headers()
    {
        using var factory = new RateLimitApiFactory();
        var accountA = $"shared-peer-a-{Guid.NewGuid():N}@example.test";
        var accountB = $"shared-peer-b-{Guid.NewGuid():N}@example.test";
        await CreateSyntheticUserAsync(factory, accountA);
        await CreateSyntheticUserAsync(factory, accountB);

        using var firstClient = factory.CreateClient();
        using var secondClient = factory.CreateClient();
        var firstCsrf = await GetCsrfAsync(firstClient);
        var secondCsrf = await GetCsrfAsync(secondClient);
        var sharedPeer = IPAddress.Parse("203.0.113.40");
        string? genericBody = null;

        for (var index = 0; index < PasswordRecoveryAccountLimiter.RequestsPerWindow; index++)
        {
            using var response = await SendForgotAsync(
                firstClient,
                firstCsrf,
                accountA,
                sharedPeer,
                IPAddress.Parse($"198.51.100.{index + 1}").ToString());
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            genericBody ??= body;
            Assert.Equal(genericBody, body);
        }

        // Account A's per-account fixed window is exhausted. A second client
        // through the same synthetic proxy peer cannot spend A's quota again,
        // and changing an untrusted forwarding header cannot select another key.
        using var throttledA = await SendForgotAsync(firstClient, firstCsrf, accountA, sharedPeer, "192.0.2.250");
        Assert.Equal(HttpStatusCode.Accepted, throttledA.StatusCode);
        Assert.Equal(genericBody, await throttledA.Content.ReadAsStringAsync());

        // A separate Identity account remains independently available on that
        // same peer after A's per-account window is exhausted.
        using var independentB = await SendForgotAsync(secondClient, secondCsrf, accountB, sharedPeer, "192.0.2.251");
        Assert.Equal(HttpStatusCode.Accepted, independentB.StatusCode);
        Assert.Equal(genericBody, await independentB.Content.ReadAsStringAsync());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(2, await db.PasswordResetEmailOutbox.CountAsync());
        Assert.Equal(0, factory.Sender.SendCount);
    }

    [Fact]
    public async Task Unknown_addresses_share_one_bounded_bucket_and_known_unknown_responses_remain_generic()
    {
        using var factory = new RateLimitApiFactory();
        var knownEmail = $"known-after-unknowns-{Guid.NewGuid():N}@example.test";
        await CreateSyntheticUserAsync(factory, knownEmail);

        using var client = factory.CreateClient();
        var csrf = await GetCsrfAsync(client);
        var sharedPeer = IPAddress.Parse("203.0.113.60");
        string? genericBody = null;

        for (var index = 0; index <= PasswordRecoveryAccountLimiter.RequestsPerWindow; index++)
        {
            using var unknown = await SendForgotAsync(
                client,
                csrf,
                $"missing-{index}@example.test",
                sharedPeer,
                IPAddress.Parse($"198.51.100.{(index % 250) + 1}").ToString());
            Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
            var body = await unknown.Content.ReadAsStringAsync();
            genericBody ??= body;
            Assert.Equal(genericBody, body);
        }

        // Unknown input strings do not become partitions. Exhausting the single
        // unknown bucket cannot block an independently resolved account.
        using var known = await SendForgotAsync(client, csrf, knownEmail, sharedPeer, "192.0.2.252");
        using var throttledUnknown = await SendForgotAsync(client, csrf, "another-missing@example.test", sharedPeer, "192.0.2.253");
        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, throttledUnknown.StatusCode);
        Assert.Equal(genericBody, await known.Content.ReadAsStringAsync());
        Assert.Equal(genericBody, await throttledUnknown.Content.ReadAsStringAsync());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await db.PasswordResetEmailOutbox.CountAsync());
        Assert.Equal(0, factory.Sender.SendCount);
    }

    [Fact]
    public async Task Invalid_csrf_does_not_reach_or_consume_recovery_account_limits()
    {
        using var factory = new RateLimitApiFactory();
        var email = $"csrf-account-{Guid.NewGuid():N}@example.test";
        await CreateSyntheticUserAsync(factory, email);
        using var client = factory.CreateClient();
        var csrf = await GetCsrfAsync(client);
        var sharedPeer = IPAddress.Parse("203.0.113.70");

        using (var invalid = await SendForgotAsync(client, "not-a-valid-token", email, sharedPeer, "198.51.100.70"))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        for (var index = 0; index < PasswordRecoveryAccountLimiter.RequestsPerWindow; index++)
        {
            using var accepted = await SendForgotAsync(
                client,
                csrf,
                email,
                sharedPeer,
                IPAddress.Parse($"198.51.100.{index + 1}").ToString());
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }
    }

    [Fact]
    public async Task Forgot_and_reset_bodies_are_bounded_before_model_binding()
    {
        using var factory = new RateLimitApiFactory();
        using var client = factory.CreateClient();
        var csrf = await GetCsrfAsync(client);
        var largeUnrecognizedField = new string('x', 20_000);

        using var oversizedForgot = await SendRecoveryJsonAsync(
            client,
            csrf,
            "/api/auth/password/forgot",
            new { email = "bounded@example.test", extra = largeUnrecognizedField });
        using var oversizedReset = await SendRecoveryJsonAsync(
            client,
            csrf,
            "/api/auth/password/reset",
            new { email = "bounded@example.test", token = "invalid", newPassword = "EvenStronger!123", extra = largeUnrecognizedField });

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedForgot.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedReset.StatusCode);
    }

    private static async Task<string> GetCsrfAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        return csrf.GetProperty("token").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendForgotAsync(
        HttpClient client,
        string csrf,
        string email,
        IPAddress sourceIp,
        string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password/forgot")
        {
            Content = JsonContent.Create(new { email }),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        request.Headers.Add("X-Test-Remote-IP", sourceIp.ToString());
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        return await client.SendAsync(request).WaitAsync(RequestTimeout);
    }

    private static async Task<HttpResponseMessage> SendRecoveryJsonAsync(
        HttpClient client,
        string csrf,
        string path,
        object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request).WaitAsync(RequestTimeout);
    }

    private static async Task CreateSyntheticUserAsync(RateLimitApiFactory factory, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var now = DateTime.UtcNow;
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            DisplayName = "Synthetic Rate Limit User",
            PreferredLanguage = "en",
            TimeZone = "UTC",
            CreatedAt = now,
            UpdatedAt = now,
            IsActive = true,
        };
        var result = await userManager.CreateAsync(user, "StrongPassword!123");
        Assert.True(result.Succeeded, "Synthetic user creation failed; Identity error details omitted.");
    }

    private sealed class RateLimitApiFactory : WebApplicationFactory<Program>
    {
        private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"taslim-rate-limit-{Guid.NewGuid():N}.sqlite");
        private readonly string connectionString;
        private readonly NoOpEmailSender sender = new();

        public NoOpEmailSender Sender => sender;

        public RateLimitApiFactory()
        {
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Pooling = false,
                DefaultTimeout = 15,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
            db.Database.EnsureCreated();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:ApplyMigrations"] = "false",
                    ["PasswordRecovery:Enabled"] = "true",
                    ["PasswordRecovery:PublicBaseUrl"] = "http://localhost:3000",
                    ["PasswordRecovery:RequestCooldownMinutes"] = "5",
                    ["PasswordRecovery:WorkerPollSeconds"] = "1",
                    ["PasswordRecovery:MaxDeliveryAttempts"] = "5",
                    ["PasswordRecovery:LeaseSeconds"] = "60",
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options.UseSqlite(connectionString));
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(sender);
                services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, TestConnectionAddressStartupFilter>();

                var worker = services.SingleOrDefault(descriptor =>
                    descriptor.ServiceType == typeof(IHostedService)
                    && descriptor.ImplementationType == typeof(PasswordResetEmailWorker));
                if (worker is not null) services.Remove(worker);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && File.Exists(databasePath)) File.Delete(databasePath);
        }
    }

    private sealed class NoOpEmailSender : IEmailSender
    {
        private int sendCount;
        public bool IsConfigured => true;
        public int SendCount => Volatile.Read(ref sendCount);

        public Task SendAsync(string recipient, string subject, string plainTextBody, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref sendCount);
            return Task.CompletedTask;
        }
    }

    private sealed class TestConnectionAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue("X-Test-Remote-IP", out var values)
                    && IPAddress.TryParse(values.ToString(), out var address))
                    context.Connection.RemoteIpAddress = address;

                await nextMiddleware();
            });
            next(app);
        };
    }
}
