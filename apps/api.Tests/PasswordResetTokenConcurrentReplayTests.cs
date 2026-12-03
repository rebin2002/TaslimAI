using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Taslim.Api.Domain;
using Taslim.Api.Email;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Independent security evidence for draft #1121 release gate 2 ("reset token ... single-use").
///
/// Two separate SQLite connections arrive at the credential transaction with the same
/// pre-reset account state. SQLite serializes writers, so requiring both hash operations to
/// run concurrently would deadlock until the test times out. Synchronize before acquiring
/// the write transaction; the real controller and Identity decide which request succeeds.
/// The PostgreSQL companion retains its independent post-validation overlap assertion.
/// Uses only a synthetic account, in-process transport and an ephemeral database.
/// </summary>
public sealed class PasswordResetTokenConcurrentReplayTests
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RendezvousTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task One_reset_token_redeemed_twice_simultaneously_changes_exactly_one_password()
    {
        using var factory = new ConcurrentReplayApiFactory();
        var email = $"concurrent-replay-{Guid.NewGuid():N}@example.test";
        const string originalPassword = "StrongPassword!123";
        const string alphaPassword = "AlphaConcurrent!111";
        const string bravoPassword = "BravoConcurrent!222";
        const string thirdPassword = "ThirdConcurrent!333";

        Guid userId;
        string token;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var now = DateTime.UtcNow;
            var user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                DisplayName = "Synthetic Concurrent Replay User",
                PreferredLanguage = "en",
                TimeZone = "UTC",
                CreatedAt = now,
                UpdatedAt = now,
                IsActive = true,
            };
            var created = await userManager.CreateAsync(user, originalPassword);
            Assert.True(created.Succeeded, "Synthetic user creation failed; identity error details omitted.");
            userId = user.Id;

            // Minted in process, so this lane never queues or sends mail - the same isolation the
            // existing sequential replay boundary test uses.
            token = await userManager.GeneratePasswordResetTokenAsync(user);
        }

        var stampBeforeReset = await ReadSecurityStampAsync(factory, userId);
        Assert.False(string.IsNullOrWhiteSpace(stampBeforeReset));

        factory.Transactions.Arm(userId);
        using var alphaClient = factory.CreateClient();
        using var bravoClient = factory.CreateClient();
        HttpResponseMessage alpha;
        HttpResponseMessage bravo;
        try
        {
            var alphaTask = ResetAsync(alphaClient, email, token, alphaPassword);
            var bravoTask = ResetAsync(bravoClient, email, token, bravoPassword);
            alpha = await alphaTask.WaitAsync(RequestTimeout);
            bravo = await bravoTask.WaitAsync(RequestTimeout);
        }
        finally
        {
            factory.Transactions.Disarm();
        }

        using (alpha)
        using (bravo)
        {
            // Distinct connections reached the transaction boundary with the same tracked
            // account and stamp before either writer could commit. Check this in addition
            // to the HTTP responses so two sequential requests cannot make this test pass.
            var arrivals = factory.Transactions.ObservedStamps;
            Assert.Equal(2, arrivals.Count);
            Assert.All(arrivals, observed => Assert.Equal(stampBeforeReset, observed));

            var statuses = new[] { alpha.StatusCode, bravo.StatusCode };
            Assert.Equal(1, statuses.Count(status => status == HttpStatusCode.OK));
            Assert.Equal(1, statuses.Count(status => status == HttpStatusCode.BadRequest));

            var loser = alpha.StatusCode == HttpStatusCode.OK ? bravo : alpha;
            var winnerClient = alpha.StatusCode == HttpStatusCode.OK ? alphaClient : bravoClient;
            var winnerPassword = alpha.StatusCode == HttpStatusCode.OK ? alphaPassword : bravoPassword;
            var loserPassword = alpha.StatusCode == HttpStatusCode.OK ? bravoPassword : alphaPassword;

            // The losing racer gets the ordinary invalid-link answer, never a timeout, a 500 from an
            // unhandled concurrency failure, or a distinguishable error.
            var loserBody = await loser.Content.ReadAsStringAsync();
            Assert.Equal(
                "PASSWORD_RESET_INVALID",
                JsonDocument.Parse(loserBody).RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.False(loser.Headers.Contains("Set-Cookie"));

            // ... and it is byte-identical to what an unknown account receives with the same token, so
            // losing a race reveals nothing about whether the address exists.
            using var unknownAccountClient = factory.CreateClient();
            using var unknownAccount = await ResetAsync(
                unknownAccountClient,
                $"missing-{Guid.NewGuid():N}@example.test",
                token,
                thirdPassword);
            Assert.Equal(HttpStatusCode.BadRequest, unknownAccount.StatusCode);
            Assert.Equal(loserBody, await unknownAccount.Content.ReadAsStringAsync());

            // Redemption still does not sign anyone in, winner included.
            Assert.Equal(HttpStatusCode.Unauthorized, (await winnerClient.GetAsync("/api/auth/me")).StatusCode);

            var stampAfterReset = await ReadSecurityStampAsync(factory, userId);
            Assert.NotEqual(stampBeforeReset, stampAfterReset);

            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = await userManager.FindByIdAsync(userId.ToString());
                Assert.NotNull(user);

                // Exactly one credential change survived: no split-brain in which the account answers
                // to the loser's password while its response claimed the link was invalid, and no
                // account left stuck on the pre-reset password.
                Assert.True(await userManager.CheckPasswordAsync(user!, winnerPassword));
                Assert.False(await userManager.CheckPasswordAsync(user!, loserPassword));
                Assert.False(await userManager.CheckPasswordAsync(user!, originalPassword));

                // The token is spent, not merely rotated: it still verifies for nobody afterwards.
                Assert.False(await userManager.VerifyUserTokenAsync(
                    user!,
                    userManager.Options.Tokens.PasswordResetTokenProvider,
                    UserManager<ApplicationUser>.ResetPasswordTokenPurpose,
                    token));
            }

            using var thirdClient = factory.CreateClient();
            using var thirdAttempt = await ResetAsync(thirdClient, email, token, thirdPassword);
            Assert.Equal(HttpStatusCode.BadRequest, thirdAttempt.StatusCode);
            Assert.Equal(loserBody, await thirdAttempt.Content.ReadAsStringAsync());
        }

        // Nothing in this lane may reach a mail transport or queue a delivery.
        Assert.Equal(0, factory.Sender.SendCount);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Equal(0, await db.PasswordResetEmailOutbox.CountAsync());
        }
    }

    private static async Task<string?> ReadSecurityStampAsync(ConcurrentReplayApiFactory factory, Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByIdAsync(userId.ToString());
        Assert.NotNull(user);
        return await userManager.GetSecurityStampAsync(user!);
    }

    private static async Task<string> GetCsrfTokenAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        return csrf.GetProperty("token").GetString()!;
    }

    private static async Task<HttpResponseMessage> ResetAsync(
        HttpClient client,
        string email,
        string token,
        string newPassword)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password/reset")
        {
            Content = JsonContent.Create(new { email, token, newPassword }),
        };

        // Each attempt carries its own browser-bound antiforgery pair, exactly as two real tabs would.
        request.Headers.Add("X-CSRF-TOKEN", await GetCsrfTokenAsync(client));
        return await client.SendAsync(request).WaitAsync(RequestTimeout);
    }

    /// <summary>
    /// Throwaway, file-backed SQLite fixture so the two reset submissions use separate physical
    /// connections rather than one shared in-memory connection. Wiring mirrors the password-recovery
    /// fixtures already on this branch: recovery flag on, no migrations, in-process recording transport,
    /// delivery worker removed so nothing can send.
    /// </summary>
    private sealed class ConcurrentReplayApiFactory : WebApplicationFactory<Program>
    {
        private readonly string databasePath = Path.Combine(
            Path.GetTempPath(),
            $"taslim-concurrent-replay-{Guid.NewGuid():N}.sqlite");

        private readonly string connectionString;
        private readonly RecordingEmailTransport sender = new();
        public ResetTransactionGate Transactions { get; } = new();

        public RecordingEmailTransport Sender => sender;

        public ConcurrentReplayApiFactory()
        {
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Pooling = false,
                DefaultTimeout = 30,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var db = new TaslimDbContext(
                new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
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
                services.AddDbContext<TaslimDbContext>(options => options.UseSqlite(connectionString).AddInterceptors(Transactions));
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(sender);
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

    private sealed class ResetTransactionGate : DbTransactionInterceptor
    {
        private readonly object sync = new();
        private readonly Dictionary<Guid, string?> observed = new();
        private readonly TaskCompletionSource<bool> bothArrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Guid? account;

        public IReadOnlyList<string?> ObservedStamps
        {
            get { lock (sync) return observed.Values.ToArray(); }
        }

        public void Arm(Guid accountId)
        {
            lock (sync) account = accountId;
        }

        public void Disarm()
        {
            lock (sync)
            {
                account = null;
                bothArrived.TrySetResult(true);
            }
        }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                if (account is not Guid accountId || observed.Count == 2 || eventData.Context is null)
                    return result;

                var user = eventData.Context.ChangeTracker.Entries<ApplicationUser>()
                    .SingleOrDefault(entry => entry.Entity.Id == accountId)?.Entity;
                if (user is null) return result;

                if (!observed.TryAdd(eventData.ConnectionId, user.SecurityStamp))
                    throw new InvalidOperationException("Expected two independent SQLite connections.");
                if (observed.Count == 2) bothArrived.TrySetResult(true);
            }

            await bothArrived.Task.WaitAsync(RendezvousTimeout, cancellationToken);
            return result;
        }
    }

    private sealed class RecordingEmailTransport : IEmailSender
    {
        private int sendCount;

        public bool IsConfigured => true;

        public int SendCount => Volatile.Read(ref sendCount);

        public Task SendAsync(string recipient, string subject, string plainTextBody, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref sendCount);
            return Task.CompletedTask;
        }
    }
}
