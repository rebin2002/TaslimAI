using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Domain;

namespace Taslim.Api.Email;

public sealed class AdminEmailConfirmationSender(
    UserManager<ApplicationUser> users,
    AdminEmailConfirmationTokens tokens,
    IEmailSender emailSender,
    IOptions<PasswordRecoveryOptions> options,
    IHostEnvironment environment)
{
    public async Task SendAsync(string email, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!emailSender.IsConfigured || !PasswordResetLinkBuilder.IsAllowedBaseUrl(
                settings.PublicBaseUrl, environment.IsProduction(), settings.AllowedNonProductionOrigins))
            throw new InvalidOperationException("Trusted email delivery is unavailable.");

        var user = await users.FindByEmailAsync(email.Trim());
        if (user is null || !user.IsActive || user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email)
            || string.IsNullOrWhiteSpace(user.NormalizedEmail)
            || !string.Equals(users.NormalizeEmail(user.Email), user.NormalizedEmail, StringComparison.Ordinal)
            || !await users.IsInRoleAsync(user, AdminPolicies.Role))
            throw new InvalidOperationException("The account is ineligible for administrator email confirmation.");

        var identityToken = await users.GenerateEmailConfirmationTokenAsync(user);
        var token = tokens.Protect(user, identityToken);
        var page = new Uri(new Uri(settings.PublicBaseUrl), "/account/confirm-admin-email");
        var link = $"{page.AbsoluteUri}#token={Uri.EscapeDataString(token)}";
        var body = $"""
            An operator requested email verification for your Taslim administrator account.

            Sign in to Taslim with this email address, then open the link below within 30 minutes and select the confirmation button. If the page asks you to sign in, reopen this email link after signing in.

            {link}

            If you did not request administrator access, you can ignore this email. Keep this link private.
            """;

        await emailSender.SendAsync(user.Email, "Confirm your Taslim administrator email", body, cancellationToken);
    }
}
