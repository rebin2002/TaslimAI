using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Taslim.Api.Usage;

/// <summary>
/// Stable, non-secret provider account identities used to bind authenticated spend receipts.
/// Values are deployment-supplied opaque account identifiers, not API keys or workspace IDs.
/// The persisted key is a one-way provider-scoped digest so raw identifiers never reach the ledger.
/// </summary>
public sealed class ProviderAccountScopeOptions
{
    public Dictionary<string, string> AccountScopes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ConfiguredProviderAccountScopeResolver(
    IOptions<ProviderAccountScopeOptions> options) : IProviderAccountScopeResolver
{
    private readonly IReadOnlyDictionary<string, string> accountScopes = options.Value.AccountScopes;

    public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId)
    {
        _ = workspaceId; // The provider account is shared across workspaces; scope must not fragment receipt uniqueness.
        if (string.IsNullOrWhiteSpace(providerKey)) return null;
        var normalizedProvider = providerKey.Trim().ToLowerInvariant();
        if (normalizedProvider.Length > 80 || normalizedProvider.Any(char.IsControl)) return null;
        var configured = accountScopes.FirstOrDefault(item =>
            string.Equals(item.Key, normalizedProvider, StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrWhiteSpace(configured)
            || configured.Length > 512
            || configured.Any(char.IsControl))
            return null;

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{normalizedProvider}\0{configured.Trim()}")));
        return $"{normalizedProvider}:{digest}";
    }
}
