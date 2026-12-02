using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Usage;

namespace Taslim.Api.Tests;

/// <summary>
/// Enables existing in-process provider fakes to reach worker-path tests while keeping
/// all adapter metadata unverified and every reservation held. No provider HTTP or
/// authenticated receipt is simulated by this registration.
/// </summary>
internal static class SyntheticProviderSpendReceiptTestRegistration
{
    public static void AddNullReceiptVerifierForUnknownProvider(IServiceCollection services)
    {
        services.AddSingleton<IProviderAccountScopeResolver, SyntheticUnknownProviderAccountScopeResolver>();
        services.AddSingleton<IProviderSpendReceiptVerifier, NullUnknownProviderSpendReceiptVerifier>();
    }

    private sealed class SyntheticUnknownProviderAccountScopeResolver : IProviderAccountScopeResolver
    {
        public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) =>
            string.Equals(providerKey, "unknown", StringComparison.Ordinal)
                ? $"synthetic-test-account:{workspaceId:N}"
                : null;
    }

    private sealed class NullUnknownProviderSpendReceiptVerifier : IProviderSpendReceiptVerifier
    {
        public bool CanVerify(string providerKey) => string.Equals(providerKey, "unknown", StringComparison.Ordinal);

        public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
            ProviderSpendReceiptVerificationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<VerifiedProviderSpendReceipt?>(null);
        }
    }
}
