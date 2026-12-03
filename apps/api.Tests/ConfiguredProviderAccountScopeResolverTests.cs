using Microsoft.Extensions.Options;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ConfiguredProviderAccountScopeResolverTests
{
    [Fact]
    public void Account_scope_is_stable_across_workspaces_and_does_not_expose_configured_identity()
    {
        const string opaqueAccountIdentity = "prod-openai-account-8dfd2ce7b6f6493ba108";
        var resolver = new ConfiguredProviderAccountScopeResolver(Options.Create(new ProviderAccountScopeOptions
        {
            AccountScopes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["OpenAI"] = opaqueAccountIdentity,
            },
        }));

        var first = resolver.ResolveAccountScopeKey("openai", Guid.NewGuid());
        var second = resolver.ResolveAccountScopeKey("OPENAI", Guid.NewGuid());

        Assert.NotNull(first);
        Assert.Equal(first, second);
        Assert.StartsWith("openai:", first, StringComparison.Ordinal);
        Assert.DoesNotContain(opaqueAccountIdentity, first, StringComparison.Ordinal);
        Assert.NotEqual(first, resolver.ResolveAccountScopeKey("other-provider", Guid.NewGuid()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\tbad-scope")]
    public void Missing_or_unsafe_account_scope_fails_closed(string? configuredScope)
    {
        var resolver = new ConfiguredProviderAccountScopeResolver(Options.Create(new ProviderAccountScopeOptions
        {
            AccountScopes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["openai"] = configuredScope!,
            },
        }));

        Assert.Null(resolver.ResolveAccountScopeKey("openai", Guid.NewGuid()));
    }
}
