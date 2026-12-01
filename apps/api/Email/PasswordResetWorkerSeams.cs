using Microsoft.AspNetCore.Identity;
using Taslim.Api.Domain;

namespace Taslim.Api.Email;

/// <summary>
/// Owns reset-token creation so the worker's claim fences can be tested against a
/// deterministic pause without replacing Identity's token implementation.
/// </summary>
public interface IPasswordResetTokenIssuer
{
    Task<string> GenerateAsync(UserManager<ApplicationUser> userManager, ApplicationUser user);
}

public sealed class IdentityPasswordResetTokenIssuer : IPasswordResetTokenIssuer
{
    public Task<string> GenerateAsync(UserManager<ApplicationUser> userManager, ApplicationUser user) =>
        userManager.GeneratePasswordResetTokenAsync(user);
}

/// <summary>
/// A no-op checkpoint after the first successful outbox claim check. Tests can
/// rendezvous here to force a reset to commit before the worker loads the account.
/// </summary>
public interface IPasswordResetWorkerInterlock
{
    Task AfterClaimValidatedAsync(Guid userId, CancellationToken cancellationToken);
}

public sealed class NoOpPasswordResetWorkerInterlock : IPasswordResetWorkerInterlock
{
    public Task AfterClaimValidatedAsync(Guid userId, CancellationToken cancellationToken) => Task.CompletedTask;
}
