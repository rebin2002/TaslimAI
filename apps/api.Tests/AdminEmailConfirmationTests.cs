using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Email;
using Xunit;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class AdminEmailConfirmationTests : IDisposable
{
    private const string Endpoint = "/api/auth/admin-email/confirm";
    private const string AdminReport = "/api/admin/usage/report?pageSize=1";
    private readonly PasswordRecoveryApiFactory factory = new();

    [Fact]
    public async Task Mailbox_confirmation_opens_the_admin_panel_only_for_the_confirming_session()
    {
        const string email = "intended-admin@example.test";
        using var client = factory.CreateClient();
        await RegisterAsync(client, email);
        await GrantUnconfirmedRoleAsync(email);
        using var earlierSession = factory.CreateClient();
        using var login = await SendWithCsrfAsync(earlierSession, HttpMethod.Post, "/api/auth/login",
            new { email, password = "StrongPassword!123" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(AdminReport)).StatusCode);

        var token = await SendAndReadTokenAsync(email);
        using var anonymous = factory.CreateClient();
        using var anonymousResponse = await ConfirmAsync(anonymous, token);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        using var noCsrf = await client.PostAsJsonAsync(Endpoint, new { token });
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        Assert.Equal("CSRF_VALIDATION_FAILED", await ErrorCodeAsync(noCsrf));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(AdminReport)).StatusCode);

        using var confirmation = await ConfirmAsync(client, token);
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        var success = await confirmation.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(success.EnumerateObject());
        Assert.True(success.GetProperty("success").GetBoolean());
        Assert.True((await client.GetFromJsonAsync<AuthResponse>("/api/auth/me"))!.User.IsAdmin);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(AdminReport)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await earlierSession.GetAsync("/api/auth/me")).StatusCode);
        await AssertInvalidAsync(client, token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(email));
        Assert.Single(factory.EmailSender.Messages.Select(message => message.Recipient));
    }

    [Fact]
    public async Task Registration_role_removal_and_deactivation_cannot_create_or_restore_an_admin_grant()
    {
        const string email = "member@example.test";
        using var client = factory.CreateClient();
        await RegisterAsync(client, email);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(email));
        Assert.Empty(factory.EmailSender.Messages.Select(message => message.Recipient));
        using (var scope = factory.Services.CreateScope())
        {
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            Assert.False(await roles.RoleExistsAsync(AdminPolicies.Role));
        }

        await GrantUnconfirmedRoleAsync(email);
        var token = await SendAndReadTokenAsync(email);
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByEmailAsync(email))!;
            Assert.True((await users.RemoveFromRoleAsync(user, AdminPolicies.Role)).Succeeded);
        }
        await AssertInvalidAsync(client, token);
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByEmailAsync(email))!;
            Assert.False(user.EmailConfirmed);
            Assert.False(await users.IsInRoleAsync(user, AdminPolicies.Role));
            Assert.True((await users.AddToRoleAsync(user, AdminPolicies.Role)).Succeeded);
            user.IsActive = false;
            Assert.True((await users.UpdateAsync(user)).Succeeded);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(email));
        Assert.Single(factory.EmailSender.Messages.Select(message => message.Recipient));
    }

    [Fact]
    public async Task Link_is_specific_to_the_eligible_account_and_original_mailbox()
    {
        const string email = "first-admin@example.test";
        const string otherEmail = "second-admin@example.test";
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        await RegisterAsync(owner, email);
        await RegisterAsync(other, otherEmail);
        await GrantUnconfirmedRoleAsync(email);
        await GrantUnconfirmedRoleAsync(otherEmail);
        var token = await SendAndReadTokenAsync(email);
        await AssertInvalidAsync(other, token);

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByEmailAsync(email))!;
            // Keep the Identity stamp unchanged to independently verify the mailbox binding.
            user.Email = "replacement-mailbox@example.test";
            Assert.True((await users.UpdateAsync(user)).Succeeded);
        }
        await AssertInvalidAsync(owner, token);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync(AdminReport)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(AdminReport)).StatusCode);
    }

    [Fact]
    public async Task Real_envelope_expires_in_thirty_minutes_and_rejects_an_elapsed_expiry()
    {
        const string email = "expiring-admin@example.test";
        using var client = factory.CreateClient();
        await RegisterAsync(client, email);
        await GrantUnconfirmedRoleAsync(email);
        var beforeSend = DateTimeOffset.UtcNow;
        var token = await SendAndReadTokenAsync(email);
        var afterSend = DateTimeOffset.UtcNow;
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByEmailAsync(email))!;
        var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Taslim.AdminEmailConfirmation.v1", user.Id.ToString("D"), user.NormalizedEmail!)
            .ToTimeLimitedDataProtector();
        var identityToken = protector.Unprotect(token, out var expiry);
        Assert.InRange(expiry, beforeSend.AddMinutes(30), afterSend.AddMinutes(30));
        var expired = protector.Protect(identityToken, beforeSend.AddMinutes(-1));
        await AssertInvalidAsync(client, expired);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(AdminReport)).StatusCode);
    }

    private async Task GrantUnconfirmedRoleAsync(string email)
    {
        using var scope = factory.Services.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        if (!await roles.RoleExistsAsync(AdminPolicies.Role))
            Assert.True((await roles.CreateAsync(new IdentityRole<Guid>(AdminPolicies.Role))).Succeeded);
        var user = (await users.FindByEmailAsync(email))!;
        Assert.False(user.EmailConfirmed);
        Assert.True((await users.AddToRoleAsync(user, AdminPolicies.Role)).Succeeded);
    }

    private async Task SendAsync(string email)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AdminEmailConfirmationSender>().SendAsync(email, CancellationToken.None);
    }

    private async Task<string> SendAndReadTokenAsync(string email)
    {
        await SendAsync(email.ToUpperInvariant());
        Assert.True(factory.EmailSender.Messages.TryPeek(out var message));
        Assert.Equal(email, message!.Recipient);
        const string prefix = "http://localhost:3000/account/confirm-admin-email#token=";
        var link = message.Body.Split('\n').Select(line => line.Trim()).Single(line => line.StartsWith(prefix, StringComparison.Ordinal));
        var token = Uri.UnescapeDataString(link[prefix.Length..]);
        Assert.False(string.IsNullOrWhiteSpace(token));
        return token;
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string token) =>
        SendWithCsrfAsync(client, HttpMethod.Post, Endpoint, new { token });

    private static async Task AssertInvalidAsync(HttpClient client, string token)
    {
        using var response = await ConfirmAsync(client, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("ADMIN_EMAIL_CONFIRMATION_INVALID", await ErrorCodeAsync(response));
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString();

    public void Dispose() => factory.Dispose();
}
