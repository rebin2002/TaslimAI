using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Taslim.Api.Domain;

namespace Taslim.Api.Email;

public sealed class AdminEmailConfirmationTokens(IDataProtectionProvider dataProtection)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    public string Protect(ApplicationUser user, string identityToken) =>
        ForAccount(user).Protect(identityToken, Lifetime);

    public string? Unprotect(ApplicationUser user, string? envelope)
    {
        if (string.IsNullOrWhiteSpace(user.NormalizedEmail) || string.IsNullOrWhiteSpace(envelope) || envelope.Length > 4096)
            return null;

        try
        {
            return ForAccount(user).Unprotect(envelope);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // Identity's confirmation token binds the user and security stamp. Also bind the
    // mailbox receiving this link and enforce a shorter lifetime for this operation.
    private ITimeLimitedDataProtector ForAccount(ApplicationUser user) =>
        dataProtection.CreateProtector("Taslim.AdminEmailConfirmation.v1", user.Id.ToString("D"), user.NormalizedEmail!)
            .ToTimeLimitedDataProtector();
}
