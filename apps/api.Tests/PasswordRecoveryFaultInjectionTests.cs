using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Email;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Fault-injection evidence for the recovery paths that only misbehave when a
/// dependency fails: lookup/outbox faults that could expose account existence, the
/// pending-reset supersede rule, and the scope of the recovery token lifetime. Every
/// case here runs against the real controller, worker service and Identity stack over
/// a disposable SQLite database.
/// </summary>
public sealed class PasswordRecoveryFaultInjectionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Forgot_timing_floor_covers_lookup_through_response_for_active_and_missing_accounts(bool activeAccountExists)
    {
        using var factory = new FaultInjectionApiFactory();
        var email = $"timing-{Guid.NewGuid():N}@example.test";
        if (activeAccountExists)
            await CreateActiveUserAsync(factory, email);

        using var client = factory.CreateClient();
        var csrf = await GetCsrfAsync(client);
        factory.DelayLookupForEmail(email, TimeSpan.FromMilliseconds(350));

        using var response = await SendForgotAsync(client, csrf, email);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var lookupStartedAt = factory.LastUserLookupStartedTimestamp;
        Assert.True(lookupStartedAt > 0, "The timed request did not execute an Identity lookup.");
        var lookupToResponse = Stopwatch.GetElapsedTime(lookupStartedAt);
        Assert.True(
            lookupToResponse >= TimeSpan.FromMilliseconds(200),
            $"The lookup-to-response path returned before the 200 ms floor: {lookupToResponse}.");
        Assert.True(
            lookupToResponse < TimeSpan.FromMilliseconds(500),
            $"The 200 ms floor appears to have been applied after the 350 ms Identity lookup: {lookupToResponse}.");
    }

    [Fact]
    public async Task Forgot_hides_an_outbox_storage_fault_behind_the_same_masked_acceptance()
    {
        using var factory = new FaultInjectionApiFactory(outboxStorageUnavailable: true);
        var email = await CreateActiveUserAsync(factory);
        using var knownClient = factory.CreateClient();
        using var unknownClient = factory.CreateClient();
        var knownCsrf = await GetCsrfAsync(knownClient);
        var unknownCsrf = await GetCsrfAsync(unknownClient);

        using var known = await SendForgotAsync(knownClient, knownCsrf, email);
        using var unknown = await SendForgotAsync(unknownClient, unknownCsrf, $"missing-{Guid.NewGuid():N}@example.test");

        // The fault must not become an existence oracle: identical status, identical body.
        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
        Assert.Equal(0, factory.Sender.SendCount);

        // The fault is recorded server-side rather than swallowed...
        var errors = factory.Logs.Entries
            .Where(entry => entry.Category.StartsWith("Taslim.Api.Controllers.AuthController", StringComparison.Ordinal))
            .Where(entry => entry.Level >= LogLevel.Error)
            .Select(entry => entry.Message)
            .ToList();
        Assert.Contains(errors, message => message.Contains("Password reset request processing failed", StringComparison.Ordinal));
        Assert.Contains(errors, message => message.Contains("ErrorType=", StringComparison.Ordinal));

        // ...and nothing about the account, the address or a token reaches the log.
        Assert.DoesNotContain(errors, message => message.Contains(email, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(factory.Logs.Entries, entry => entry.Message.Contains("token=", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Forgot_masks_a_user_lookup_fault_behind_the_same_generic_acceptance()
    {
        var email = $"lookup-fault-{Guid.NewGuid():N}@example.test";
        using var factory = new FaultInjectionApiFactory(failLookupForEmail: email);
        await CreateActiveUserAsync(factory, email);
        factory.ArmLookupFault();
        using var knownClient = factory.CreateClient();
        using var unknownClient = factory.CreateClient();
        var knownCsrf = await GetCsrfAsync(knownClient);
        var unknownCsrf = await GetCsrfAsync(unknownClient);

        using var known = await SendForgotAsync(knownClient, knownCsrf, email);
        using var unknown = await SendForgotAsync(unknownClient, unknownCsrf, $"missing-{Guid.NewGuid():N}@example.test");

        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
        Assert.Equal(0, factory.Sender.SendCount);

        var errors = factory.Logs.Entries
            .Where(entry => entry.Category.StartsWith("Taslim.Api.Controllers.AuthController", StringComparison.Ordinal))
            .Where(entry => entry.Level >= LogLevel.Error)
            .Select(entry => entry.Message)
            .ToList();
        Assert.Contains(errors, message => message.Contains("Password reset request processing failed", StringComparison.Ordinal));
        Assert.Contains(errors, message => message.Contains("ErrorType=InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, message => message.Contains(email, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(errors, message => message.Contains("Synthetic user lookup failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reset_masks_a_storage_fault_with_the_generic_invalid_response_and_rolls_back_atomically()
    {
        using var factory = new FaultInjectionApiFactory();
        var email = await CreateActiveUserAsync(factory);
        var unknownEmail = $"missing-{Guid.NewGuid():N}@example.test";
        const string originalPassword = "StrongPassword!123";
        const string replacementPassword = "RecoveredPassword!42";
        string token;
        string originalSecurityStamp;
        Guid userId;
        using (var scope = factory.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            userId = user!.Id;
            originalSecurityStamp = user.SecurityStamp!;
            token = await userManager.GeneratePasswordResetTokenAsync(user);
        }

        using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var requestedAt = DateTime.UtcNow;
            db.PasswordResetEmailOutbox.Add(new PasswordResetEmailOutboxEntry
            {
                UserId = userId,
                LastRequestedAt = requestedAt,
                NextAttemptAt = requestedAt.AddHours(6),
                Status = PasswordResetDeliveryStates.Pending,
            });
            await db.SaveChangesAsync();
        }

        factory.ArmOutboxWriteFault();
        using var knownClient = factory.CreateClient();
        using var unknownClient = factory.CreateClient();
        var knownCsrf = await GetCsrfAsync(knownClient);
        var unknownCsrf = await GetCsrfAsync(unknownClient);

        var knownTimer = Stopwatch.StartNew();
        using var known = await SendResetAsync(knownClient, knownCsrf, email, token, replacementPassword);
        knownTimer.Stop();
        var unknownTimer = Stopwatch.StartNew();
        using var unknown = await SendResetAsync(unknownClient, unknownCsrf, unknownEmail, token, replacementPassword);
        unknownTimer.Stop();

        Assert.Equal(HttpStatusCode.BadRequest, known.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await known.Content.ReadAsStringAsync());
        Assert.True(knownTimer.Elapsed >= TimeSpan.FromMilliseconds(200), $"Faulted reset returned before the 200 ms floor: {knownTimer.Elapsed}.");
        Assert.True(unknownTimer.Elapsed >= TimeSpan.FromMilliseconds(200), $"Unknown-account reset returned before the 200 ms floor: {unknownTimer.Elapsed}.");
        Assert.Equal(0, factory.Sender.SendCount);

        using (var scope = factory.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            Assert.True(await userManager.CheckPasswordAsync(user!, originalPassword));
            Assert.False(await userManager.CheckPasswordAsync(user!, replacementPassword));
            Assert.Equal(originalSecurityStamp, user!.SecurityStamp);
            Assert.True(await userManager.VerifyUserTokenAsync(
                user,
                userManager.Options.Tokens.PasswordResetTokenProvider,
                UserManager<ApplicationUser>.ResetPasswordTokenPurpose,
                token));

            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var entry = await db.PasswordResetEmailOutbox.SingleAsync(item => item.UserId == userId);
            Assert.Equal(PasswordResetDeliveryStates.Pending, entry.Status);
            Assert.Null(entry.LeaseExpiresAt);
        }

        var errors = factory.Logs.Entries
            .Where(entry => entry.Category.StartsWith("Taslim.Api.Controllers.AuthController", StringComparison.Ordinal))
            .Where(entry => entry.Level >= LogLevel.Error)
            .Select(entry => entry.Message)
            .ToList();
        Assert.Contains(errors, message =>
            message.Contains("Password reset processing failed", StringComparison.Ordinal)
            && message.Contains("ErrorType=", StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Logs.Entries, entry =>
            entry.Message.Contains(email, StringComparison.OrdinalIgnoreCase)
            || entry.Message.Contains(token, StringComparison.Ordinal)
            || entry.Message.Contains(replacementPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Completed_reset_retires_the_still_queued_recovery_email()
    {
        using var factory = new FaultInjectionApiFactory();
        var email = await CreateActiveUserAsync(factory);
        Guid userId;
        string token;
        using (var scope = factory.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            userId = user!.Id;
            token = await userManager.GeneratePasswordResetTokenAsync(user);
        }

        // A recovery request that was queued but not yet delivered. NextAttemptAt is
        // deliberately in the future so the outcome cannot depend on worker timing.
        using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var requestedAt = DateTime.UtcNow;
            db.PasswordResetEmailOutbox.Add(new PasswordResetEmailOutboxEntry
            {
                UserId = userId,
                LastRequestedAt = requestedAt,
                NextAttemptAt = requestedAt.AddHours(6),
                Status = PasswordResetDeliveryStates.Pending,
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var csrf = await GetCsrfAsync(client);
        using var reset = await SendResetAsync(client, csrf, email, token, "RecoveredPassword!42");
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var entry = await db.PasswordResetEmailOutbox.SingleOrDefaultAsync(item => item.UserId == userId);
            Assert.NotNull(entry);
            Assert.Equal(PasswordResetDeliveryStates.Cancelled, entry!.Status);
            Assert.Null(entry.LeaseExpiresAt);

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByIdAsync(userId.ToString());
            Assert.NotNull(user);
            Assert.True(await userManager.CheckPasswordAsync(user!, "RecoveredPassword!42"));
        }

        Assert.Equal(0, factory.Sender.SendCount);
    }

    [Fact]
    public async Task A_newer_request_or_a_completed_reset_supersedes_an_older_delivery_claim()
    {
        using var factory = new FaultInjectionApiFactory();
        var email = await CreateActiveUserAsync(factory);
        Guid userId;
        using (var scope = factory.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            userId = user!.Id;
        }

        var clock = new MutableTimeProvider(DateTime.UtcNow);
        using var context = new TaslimDbContext(
            new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(factory.ConnectionString).Options);
        var outbox = new PasswordResetOutboxService(context, clock);

        Assert.True(await outbox.TryQueueAsync(userId, TimeSpan.FromMinutes(1), CancellationToken.None));
        var firstClaim = clock.GetUtcNow().UtcDateTime;

        // The claim owns the row while nothing has changed it.
        Assert.False(await outbox.IsClaimSupersededAsync(userId, firstClaim, null, CancellationToken.None));

        // A second request after the cooldown re-opens the row: the older claim is
        // obsolete, the newer epoch is authoritative.
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await outbox.TryQueueAsync(userId, TimeSpan.FromMinutes(1), CancellationToken.None));
        Assert.True(await outbox.IsClaimSupersededAsync(userId, firstClaim, null, CancellationToken.None));
        var secondClaim = clock.GetUtcNow().UtcDateTime;
        Assert.False(await outbox.IsClaimSupersededAsync(userId, secondClaim, null, CancellationToken.None));

        // A completed reset retires the row even though the epoch still matches the
        // claim taken for it, so an in-flight delivery can no longer be mailed.
        Assert.True(await outbox.CancelForUserAsync(userId, CancellationToken.None));
        Assert.True(await outbox.IsClaimSupersededAsync(userId, secondClaim, null, CancellationToken.None));

        using var verify = new TaslimDbContext(
            new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(factory.ConnectionString).Options);
        var entry = await verify.PasswordResetEmailOutbox.SingleAsync(item => item.UserId == userId);
        Assert.Equal(PasswordResetDeliveryStates.Cancelled, entry.Status);
        Assert.Null(entry.LeaseExpiresAt);
    }

    [Fact]
    public async Task Reclaimed_lease_supersedes_stale_claim_without_changing_request_epoch_or_status()
    {
        using var factory = new FaultInjectionApiFactory();
        var email = await CreateActiveUserAsync(factory);
        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            userId = user!.Id;
        }

        var clock = new MutableTimeProvider(DateTime.UtcNow);
        using var context = new TaslimDbContext(
            new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(factory.ConnectionString).Options);
        var outbox = new PasswordResetOutboxService(context, clock);
        Assert.True(await outbox.TryQueueAsync(userId, TimeSpan.FromMinutes(1), CancellationToken.None));
        var entry = await context.PasswordResetEmailOutbox.SingleAsync(item => item.UserId == userId);
        var requestEpoch = entry.LastRequestedAt;
        entry.Status = PasswordResetDeliveryStates.Processing;
        entry.LeaseExpiresAt = clock.GetUtcNow().AddSeconds(10).UtcDateTime;
        await context.SaveChangesAsync();
        var staleLease = entry.LeaseExpiresAt;
        Assert.False(await outbox.IsClaimSupersededAsync(userId, requestEpoch, staleLease, CancellationToken.None));

        // The old worker's lease expires and another worker reclaims the same request.
        // Status and request epoch stay unchanged; only the lease generation moves.
        clock.Advance(TimeSpan.FromSeconds(11));
        entry.LeaseExpiresAt = clock.GetUtcNow().AddSeconds(60).UtcDateTime;
        entry.AttemptCount++;
        await context.SaveChangesAsync();

        Assert.True(await outbox.IsClaimSupersededAsync(userId, requestEpoch, staleLease, CancellationToken.None));
        Assert.False(await outbox.IsClaimSupersededAsync(userId, requestEpoch, entry.LeaseExpiresAt, CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_of_a_missing_or_already_terminal_row_is_a_no_op()
    {
        using var factory = new FaultInjectionApiFactory();
        var email = await CreateActiveUserAsync(factory);
        Guid userId;
        using (var scope = factory.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            userId = user!.Id;
        }

        using var context = new TaslimDbContext(
            new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(factory.ConnectionString).Options);
        var outbox = new PasswordResetOutboxService(context, new MutableTimeProvider(DateTime.UtcNow));

        // Nothing queued, and a deleted account must never block a completed reset.
        Assert.False(await outbox.CancelForUserAsync(userId, CancellationToken.None));
        Assert.True(await outbox.IsClaimSupersededAsync(userId, DateTime.UtcNow, null, CancellationToken.None));

        Assert.True(await outbox.TryQueueAsync(userId, TimeSpan.FromMinutes(1), CancellationToken.None));
        var claimed = context.PasswordResetEmailOutbox.Local.First().LastRequestedAt;
        Assert.True(await outbox.CancelForUserAsync(userId, CancellationToken.None));

        // A second completion changes nothing and reports that it retired nothing.
        Assert.False(await outbox.CancelForUserAsync(userId, CancellationToken.None));
        Assert.True(await outbox.IsClaimSupersededAsync(userId, claimed, null, CancellationToken.None));
    }

    [Fact]
    public async Task Stale_worker_state_update_cannot_overwrite_reset_cancellation_when_lease_is_unchanged()
    {
        using var factory = new FaultInjectionApiFactory();
        var email = await CreateActiveUserAsync(factory);
        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            userId = user!.Id;
        }

        var requestedAt = DateTime.UtcNow;
        var options = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseSqlite(factory.ConnectionString)
            .Options;
        await using (var seed = new TaslimDbContext(options))
        {
            seed.PasswordResetEmailOutbox.Add(new PasswordResetEmailOutboxEntry
            {
                UserId = userId,
                LastRequestedAt = requestedAt,
                NextAttemptAt = requestedAt,
                LeaseExpiresAt = null,
                Status = PasswordResetDeliveryStates.Processing,
            });
            await seed.SaveChangesAsync();
        }

        await using var staleWorkerContext = new TaslimDbContext(options);
        var staleClaim = await staleWorkerContext.PasswordResetEmailOutbox.SingleAsync(item => item.UserId == userId);
        await using (var resetContext = new TaslimDbContext(options))
        {
            var outbox = new PasswordResetOutboxService(resetContext, new MutableTimeProvider(DateTime.UtcNow));
            Assert.True(await outbox.CancelForUserAsync(userId, CancellationToken.None));
        }

        staleClaim.Status = PasswordResetDeliveryStates.Delivered;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleWorkerContext.SaveChangesAsync());

        await using var verify = new TaslimDbContext(options);
        var current = await verify.PasswordResetEmailOutbox.SingleAsync(item => item.UserId == userId);
        Assert.Equal(PasswordResetDeliveryStates.Cancelled, current.Status);
        Assert.Null(current.LeaseExpiresAt);
    }

    [Fact]
    public async Task Recovery_token_lifetime_does_not_reach_other_identity_purposes()
    {
        using var factory = new FaultInjectionApiFactory();
        var shared = factory.Services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value;
        var reset = factory.Services.GetRequiredService<IOptions<PasswordResetTokenProviderOptions>>().Value;
        var identity = factory.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;

        // Identity's own default, i.e. exactly what main carries today: recovery must
        // not shorten email confirmation, phone-change or two-factor tokens.
        Assert.Equal(TimeSpan.FromDays(1), shared.TokenLifespan);
        Assert.Equal(TimeSpan.FromMinutes(PasswordRecoveryOptions.PasswordResetTokenLifetimeMinutes), reset.TokenLifespan);
        Assert.Equal(PasswordResetTokenProviderOptions.ProviderName, identity.Tokens.PasswordResetTokenProvider);
        Assert.NotEqual(PasswordResetTokenProviderOptions.ProviderName, identity.Tokens.EmailConfirmationTokenProvider);
        Assert.NotEqual(shared.Name, reset.Name);
    }

    [Fact]
    public async Task Reset_and_email_confirmation_tokens_are_not_interchangeable()
    {
        using var factory = new FaultInjectionApiFactory();
        var email = await CreateActiveUserAsync(factory);
        using var scope = factory.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByEmailAsync(email);
        Assert.NotNull(user);

        var resetToken = await userManager.GeneratePasswordResetTokenAsync(user!);
        var confirmToken = await userManager.GenerateEmailConfirmationTokenAsync(user);

        Assert.True(await userManager.VerifyUserTokenAsync(
            user,
            userManager.Options.Tokens.PasswordResetTokenProvider,
            UserManager<ApplicationUser>.ResetPasswordTokenPurpose,
            resetToken));
        Assert.True(await userManager.VerifyUserTokenAsync(
            user,
            userManager.Options.Tokens.EmailConfirmationTokenProvider,
            UserManager<ApplicationUser>.ConfirmEmailTokenPurpose,
            confirmToken));

        // Cross-purpose replay fails in both directions, so a confirmation token can
        // never be spent as a reset token, and the scoped provider does not accept
        // tokens minted under the shared purpose chain.
        Assert.False(await userManager.VerifyUserTokenAsync(
            user,
            userManager.Options.Tokens.PasswordResetTokenProvider,
            UserManager<ApplicationUser>.ResetPasswordTokenPurpose,
            confirmToken));
        Assert.False(await userManager.VerifyUserTokenAsync(
            user,
            userManager.Options.Tokens.EmailConfirmationTokenProvider,
            UserManager<ApplicationUser>.ConfirmEmailTokenPurpose,
            resetToken));
    }

    private static async Task<string> CreateActiveUserAsync(FaultInjectionApiFactory factory, string? requestedEmail = null)
    {
        var email = requestedEmail ?? $"fault-{Guid.NewGuid():N}@example.test";
        await using var scope = factory.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var now = DateTime.UtcNow;
        var result = await userManager.CreateAsync(new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            DisplayName = "Synthetic Fault Injection User",
            PreferredLanguage = "en",
            TimeZone = "UTC",
            CreatedAt = now,
            UpdatedAt = now,
            IsActive = true,
        }, "StrongPassword!123");
        Assert.True(result.Succeeded, "Synthetic user creation failed; identity error details omitted.");
        return email;
    }

    private static async Task<string> GetCsrfAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        return csrf.GetProperty("token").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendForgotAsync(HttpClient client, string csrf, string email)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password/forgot")
        {
            Content = JsonContent.Create(new { email }),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task<HttpResponseMessage> SendResetAsync(
        HttpClient client,
        string csrf,
        string email,
        string token,
        string newPassword)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password/reset")
        {
            Content = JsonContent.Create(new { email, token, newPassword }),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class MutableTimeProvider(DateTime utcNow) : TimeProvider
    {
        private DateTime current = utcNow;

        public override DateTimeOffset GetUtcNow() => new(current, TimeSpan.Zero);

        public void Advance(TimeSpan delta) => current += delta;
    }

    private sealed class FaultRecordingEmailSender : IEmailSender
    {
        private int sendCount;
        public bool IsConfigured => true;
        public int SendCount => Volatile.Read(ref sendCount);
        public ConcurrentQueue<string> Recipients { get; } = new();

        public Task SendAsync(string recipient, string subject, string plainTextBody, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref sendCount);
            Recipients.Enqueue(recipient);
            return Task.CompletedTask;
        }
    }

    private sealed class FaultInjectionApiFactory : WebApplicationFactory<Program>
    {
        private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"taslim-recovery-fault-{Guid.NewGuid():N}.db");
        private readonly bool outboxStorageUnavailable;
        private readonly FaultingUserLookupInterceptor userLookupInterceptor;
        private readonly FaultingOutboxWriteInterceptor outboxWriteInterceptor = new();
        public string ConnectionString { get; }
        public FaultRecordingEmailSender Sender { get; } = new();
        public CapturingLoggerProvider Logs { get; } = new();

        public void ArmLookupFault() => userLookupInterceptor.Arm();
        public void DelayLookupForEmail(string email, TimeSpan delay) => userLookupInterceptor.DelayLookupForEmail(email, delay);
        public long LastUserLookupStartedTimestamp => userLookupInterceptor.LastUserLookupStartedTimestamp;
        public void ArmOutboxWriteFault() => outboxWriteInterceptor.Arm();

        public FaultInjectionApiFactory(bool outboxStorageUnavailable = false, string? failLookupForEmail = null)
        {
            this.outboxStorageUnavailable = outboxStorageUnavailable;
            userLookupInterceptor = new FaultingUserLookupInterceptor(failLookupForEmail);
            ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Pooling = false,
                DefaultTimeout = 30,
            }.ToString();
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();
            using var db = new TaslimDbContext(
                new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
            db.Database.EnsureCreated();
            if (outboxStorageUnavailable)
            {
                using var command = connection.CreateCommand();
                command.CommandText = """DROP TABLE "PasswordResetEmailOutbox";""";
                command.ExecuteNonQuery();
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ApplyMigrations"] = "false",
                ["PasswordRecovery:Enabled"] = "true",
                ["PasswordRecovery:PublicBaseUrl"] = "http://localhost:3000",
                ["PasswordRecovery:RequestCooldownMinutes"] = "1",
                ["PasswordRecovery:WorkerPollSeconds"] = "1",
                ["PasswordRecovery:MaxDeliveryAttempts"] = "5",
                ["PasswordRecovery:LeaseSeconds"] = "60",
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options.UseSqlite(ConnectionString).AddInterceptors(userLookupInterceptor, outboxWriteInterceptor));
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(Sender);
                services.AddSingleton<ILoggerProvider>(Logs);

                // The worker is driven explicitly by other suites; these tests need the
                // delivery decision to depend only on the state they set up.
                var worker = services.SingleOrDefault(descriptor =>
                    descriptor.ServiceType == typeof(IHostedService)
                    && descriptor.ImplementationType == typeof(PasswordResetEmailWorker));
                if (worker is not null) services.Remove(worker);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                try { File.Delete(databasePath + suffix); }
                catch (IOException) { }
            }
        }
    }

    private sealed class FaultingOutboxWriteInterceptor : DbCommandInterceptor
    {
        private int armed;

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void ThrowIfArmed(DbCommand command)
        {
            var isOutboxUpdate = command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("PasswordResetEmailOutbox", StringComparison.OrdinalIgnoreCase);
            if (isOutboxUpdate && Interlocked.CompareExchange(ref armed, 0, 1) == 1)
                throw new InvalidOperationException("Synthetic outbox write failure.");
        }
    }

    private sealed class FaultingUserLookupInterceptor(string? failureEmail) : DbCommandInterceptor
    {
        private int armed;
        private string? delayedEmail;
        private int lookupDelayMilliseconds;
        private long lastUserLookupStartedTimestamp;

        public long LastUserLookupStartedTimestamp => Interlocked.Read(ref lastUserLookupStartedTimestamp);

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public void DelayLookupForEmail(string email, TimeSpan delay)
        {
            Volatile.Write(ref delayedEmail, email);
            Volatile.Write(ref lookupDelayMilliseconds, (int)delay.TotalMilliseconds);
            Interlocked.Exchange(ref lastUserLookupStartedTimestamp, 0);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var isAspNetUsersQuery = command.CommandText.Contains("AspNetUsers", StringComparison.OrdinalIgnoreCase);
            var isUserLookup = isAspNetUsersQuery && HasEmailParameter(command, failureEmail);
            var isDelayedLookup = isAspNetUsersQuery && HasEmailParameter(command, Volatile.Read(ref delayedEmail));

            if (isDelayedLookup)
            {
                Interlocked.Exchange(ref lastUserLookupStartedTimestamp, Stopwatch.GetTimestamp());
                await Task.Delay(Volatile.Read(ref lookupDelayMilliseconds), cancellationToken);
            }

            if (Volatile.Read(ref armed) == 1 && !string.IsNullOrWhiteSpace(failureEmail) && isUserLookup)
                throw new InvalidOperationException("Synthetic user lookup failure.");

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private static bool HasEmailParameter(DbCommand command, string? email) =>
            !string.IsNullOrWhiteSpace(email)
            && command.Parameters.Cast<DbParameter>().Any(parameter =>
                parameter.Value is string value
                && string.Equals(value, email, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> entries = new();
        public IReadOnlyCollection<LogEntry> Entries => entries;

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, entries);
        public void Dispose()
        {
        }

        public sealed record LogEntry(string Category, LogLevel Level, string Message);

        private sealed class CapturingLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => entries.Enqueue(new LogEntry(category, logLevel, formatter(state, exception)));

            private sealed class NullScope : IDisposable
            {
                public static readonly NullScope Instance = new();
                public void Dispose()
                {
                }
            }
        }
    }
}
