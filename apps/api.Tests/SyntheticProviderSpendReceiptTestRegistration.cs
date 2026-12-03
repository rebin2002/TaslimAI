using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Usage;

namespace Taslim.Api.Tests;

/// <summary>
/// Enables in-process provider fakes to reach worker-path tests while keeping
/// adapter metadata unverified and every reservation held. No provider HTTP or
/// authenticated receipt is simulated by this registration.
/// </summary>
internal static class SyntheticProviderSpendReceiptTestRegistration
{
    public static void AddNullReceiptVerifierForUnknownProvider(IServiceCollection services) =>
        AddNullReceiptVerifierForProviderKeys(services, "unknown");

    public static void AddNullReceiptVerifierForProviderKeys(IServiceCollection services, params string[] providerKeys)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(providerKeys);
        var allowedKeys = providerKeys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key.Trim())
            .ToHashSet(StringComparer.Ordinal);
        if (allowedKeys.Count == 0)
            throw new ArgumentException("At least one exact synthetic provider key is required.", nameof(providerKeys));

        services.AddSingleton<IProviderAccountScopeResolver>(new SyntheticTestProviderAccountScopeResolver(allowedKeys));
        services.AddSingleton<IProviderSpendReceiptVerifier>(new NullSyntheticProviderSpendReceiptVerifier(allowedKeys));
    }

    private sealed class SyntheticTestProviderAccountScopeResolver(HashSet<string> allowedKeys) : IProviderAccountScopeResolver
    {
        public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) =>
            allowedKeys.Contains(providerKey)
                ? $"synthetic-test-account:{providerKey}:{workspaceId:N}"
                : null;
    }

    private sealed class NullSyntheticProviderSpendReceiptVerifier(HashSet<string> allowedKeys) : IProviderSpendReceiptVerifier
    {
        public bool CanVerify(string providerKey) => allowedKeys.Contains(providerKey);

        public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
            ProviderSpendReceiptVerificationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<VerifiedProviderSpendReceipt?>(null);
        }
    }
}
