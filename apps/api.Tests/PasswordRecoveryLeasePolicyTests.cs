using Taslim.Api.Email;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class PasswordRecoveryLeasePolicyTests
{
    [Theory]
    [InlineData(15)]
    [InlineData(59)]
    public void Recovery_readiness_fails_closed_below_smtp_timeout_plus_processing_margin(int leaseSeconds)
    {
        var options = CreateReadyOptions();
        options.LeaseSeconds = leaseSeconds;

        Assert.False(options.IsReady(isProduction: false, new ConfiguredEmailSender()));
    }

    [Fact]
    public void Recovery_readiness_accepts_the_minimum_configured_lease()
    {
        var options = CreateReadyOptions();
        options.LeaseSeconds = PasswordRecoveryOptions.MinimumLeaseSeconds;

        Assert.Equal(15, PasswordRecoveryOptions.SmtpSendTimeoutSeconds);
        Assert.Equal(45, PasswordRecoveryOptions.LeaseProcessingMarginSeconds);
        Assert.Equal(60, PasswordRecoveryOptions.MinimumLeaseSeconds);
        Assert.True(options.IsReady(isProduction: false, new ConfiguredEmailSender()));
    }

    [Fact]
    public void Default_lease_meets_the_timeout_plus_margin_floor()
    {
        var options = CreateReadyOptions();

        Assert.Equal(PasswordRecoveryOptions.MinimumLeaseSeconds, options.LeaseSeconds);
        Assert.True(options.IsReady(isProduction: false, new ConfiguredEmailSender()));
    }

    [Fact]
    public void Configured_staging_origin_is_accepted_only_outside_production()
    {
        var options = CreateReadyOptions();
        options.PublicBaseUrl = "https://stage.example.test";
        options.AllowedNonProductionOrigins = ["https://stage.example.test"];

        Assert.True(options.IsReady(isProduction: false, new ConfiguredEmailSender()));
        Assert.False(options.IsReady(isProduction: true, new ConfiguredEmailSender()));
        Assert.StartsWith("https://stage.example.test/reset-password#",
            PasswordResetLinkBuilder.Build(options.PublicBaseUrl, "owner@example.test", "token", "en"));
    }

    [Theory]
    [InlineData("https://other.example.test")]
    [InlineData("https://stage.example.test.attacker.test")]
    [InlineData("https://stage.example.test:444")]
    [InlineData("http://stage.example.test")]
    [InlineData("https://user@stage.example.test")]
    [InlineData("https://stage.example.test/path")]
    [InlineData("https://stage.example.test/?x=1")]
    [InlineData("https://stage.example.test/#fragment")]
    public void Staging_origin_requires_an_exact_configured_https_origin(string origin)
    {
        Assert.False(PasswordResetLinkBuilder.IsAllowedBaseUrl(
            origin, isProduction: false, ["https://stage.example.test"]));
    }

    [Theory]
    [InlineData("https://stage.example.test/path")]
    [InlineData("https://user@stage.example.test")]
    [InlineData("http://stage.example.test")]
    [InlineData("https://*.example.test")]
    public void A_malformed_allowlist_entry_never_authorizes_the_staging_origin(string allowedOrigin)
    {
        Assert.False(PasswordResetLinkBuilder.IsAllowedBaseUrl(
            "https://stage.example.test", isProduction: false, [allowedOrigin]));
    }

    [Fact]
    public void Staging_origin_requires_explicit_configuration_and_production_stays_pinned()
    {
        Assert.False(PasswordResetLinkBuilder.IsAllowedBaseUrl("https://stage.example.test", false));
        Assert.True(PasswordResetLinkBuilder.IsAllowedBaseUrl("https://taslim.ai", true));
        Assert.False(PasswordResetLinkBuilder.IsAllowedBaseUrl("http://taslim.ai", true));
        Assert.False(PasswordResetLinkBuilder.IsAllowedBaseUrl("https://taslim.ai:444", true));
        Assert.False(PasswordResetLinkBuilder.IsAllowedBaseUrl("https://stage.example.test", true, ["https://stage.example.test"]));
    }

    [Theory]
    [InlineData("http://taslim.ai")]
    [InlineData("https://taslim.ai")]
    [InlineData("https://TASLIM.AI")]
    [InlineData("https://taslim.ai.")]
    public void Production_hostname_is_rejected_by_nonproduction_defaults(string origin)
    {
        Assert.False(PasswordResetLinkBuilder.IsAllowedBaseUrl(origin, isProduction: false));
    }

    [Theory]
    [InlineData("https://taslim.ai", "https://taslim.ai")]
    [InlineData("https://TASLIM.AI", "https://taslim.ai")]
    [InlineData("https://taslim.ai.", "https://taslim.ai.")]
    [InlineData("http://taslim.ai", "https://taslim.ai")]
    public void Production_hostname_cannot_be_admitted_by_nonproduction_allowlist(string origin, string allowedOrigin)
    {
        Assert.False(PasswordResetLinkBuilder.IsAllowedBaseUrl(origin, isProduction: false, [allowedOrigin]));
    }

    [Theory]
    [InlineData("http://localhost:3000")]
    [InlineData("https://localhost:3000")]
    [InlineData("http://127.0.0.1:3000")]
    [InlineData("https://127.0.0.1:3000")]
    public void Loopback_origins_remain_allowed_in_nonproduction(string origin)
    {
        Assert.True(PasswordResetLinkBuilder.IsAllowedBaseUrl(origin, isProduction: false));
    }

    private static PasswordRecoveryOptions CreateReadyOptions() => new()
    {
        Enabled = true,
        PublicBaseUrl = "http://localhost:3000",
    };

    private sealed class ConfiguredEmailSender : IEmailSender
    {
        public bool IsConfigured => true;

        public Task SendAsync(string recipient, string subject, string plainTextBody, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
