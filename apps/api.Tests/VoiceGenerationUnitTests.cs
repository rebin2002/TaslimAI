using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Voice;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class VoiceGenerationUnitTests
{
    public static TheoryData<decimal?> MissingOrNonpositiveVoiceRates => new()
    {
        null,
        0m,
        -1m,
    };

    [Fact]
    public void Validator_accepts_supported_languages_and_rejects_unsupported_values()
    {
        var valid = Input(language: "ku");
        VoiceGenerationRequestValidator.Validate(valid, new VoiceGenerationOptions());

        var invalid = Input(language: "fr");
        var exception = Assert.Throws<VoiceRequestValidationException>(() => VoiceGenerationRequestValidator.Validate(invalid, new VoiceGenerationOptions()));
        Assert.Equal(GenerationJobErrorCodes.VoiceRequestInvalid, exception.Code);
    }

    [Fact]
    public void Voice_quote_rounds_up_to_the_eight_decimal_reservation_precision()
    {
        var quote = VoiceGenerationCostEstimator.Estimate(
            1,
            new VoiceGenerationOptions { PricingUsdPerMillionCharacters = 0.0000001m });

        Assert.True(quote.IsKnown);
        Assert.Equal(0.00000001m, quote.AmountUsd);
        Assert.Equal("USD", quote.Currency);
        Assert.Equal("VoiceGeneration:PricingUsdPerMillionCharacters", quote.PricingSource);
    }

    [Theory]
    [MemberData(nameof(MissingOrNonpositiveVoiceRates))]
    public void Missing_or_nonpositive_voice_price_is_not_a_known_quote(decimal? rate)
    {
        var quote = VoiceGenerationCostEstimator.Estimate(
            10,
            new VoiceGenerationOptions { PricingUsdPerMillionCharacters = rate });

        Assert.False(quote.IsKnown);
        Assert.Null(quote.AmountUsd);
    }

    [Fact]
    public void Non_usd_voice_price_is_not_a_known_quote()
    {
        var quote = VoiceGenerationCostEstimator.Estimate(
            10,
            new VoiceGenerationOptions { Currency = "EUR", PricingUsdPerMillionCharacters = 1000m });

        Assert.False(quote.IsKnown);
        Assert.Equal("EUR", quote.Currency);
        Assert.Equal("voice_currency_not_usd", quote.UnknownReason);
    }

    [Fact]
    public void Overflowing_voice_price_is_not_a_known_quote()
    {
        var quote = VoiceGenerationCostEstimator.Estimate(
            2,
            new VoiceGenerationOptions { PricingUsdPerMillionCharacters = decimal.MaxValue });

        Assert.False(quote.IsKnown);
        Assert.Equal("voice_cost_overflow", quote.UnknownReason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8001)]
    public void Empty_or_provider_oversized_voice_input_has_no_quote(int inputCharacters)
    {
        var quote = VoiceGenerationCostEstimator.Estimate(
            inputCharacters,
            new VoiceGenerationOptions { PricingUsdPerMillionCharacters = 1000m });

        Assert.False(quote.IsKnown);
        Assert.Null(quote.AmountUsd);
    }

    [Fact]
    public void Malformed_persisted_input_is_rejected_before_nullable_validation()
    {
        var json = JsonSerializer.Serialize(new { workspaceId = Guid.NewGuid() });

        Assert.False(VoiceGenerationContractMapper.TryDeserializeInput(json, out var input));
        Assert.Null(input);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"workspaceId\":\"00000000-0000-0000-0000-000000000000\"}")]
    [InlineData("not-json")]
    [InlineData("[]")]
    public void Persisted_input_that_is_incomplete_or_not_the_contract_shape_is_rejected(string json)
    {
        Assert.False(VoiceGenerationContractMapper.TryDeserializeInput(json, out var input));
        Assert.Null(input);
    }

    [Fact]
    public void Well_formed_persisted_input_still_round_trips()
    {
        var original = Input();

        var accepted = VoiceGenerationContractMapper.TryDeserializeInput(
            VoiceGenerationContractMapper.SerializeInput(original), out var restored);

        Assert.True(accepted);
        Assert.Equal(original, restored);
    }

    [Fact]
    public async Task Handler_fails_closed_on_malformed_persisted_input_without_calling_a_provider()
    {
        var provider = new CountingVoiceProvider();
        var handler = new VoiceGenerationJobHandler(
            [provider],
            Options.Create(new VoiceGenerationOptions { Enabled = true, ProviderKey = "fake" }),
            NullLogger<VoiceGenerationJobHandler>.Instance);
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            JobType = GenerationJobTypes.VoiceGenerate,
            InputJson = JsonSerializer.Serialize(new { workspaceId = Guid.NewGuid() }),
        };

        var exception = await Assert.ThrowsAsync<VoiceRequestValidationException>(
            () => handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.VoiceRequestInvalid, exception.Code);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task Disabled_voice_generation_fails_with_safe_unavailable_exception_without_fabricating_audio()
    {
        var handler = new VoiceGenerationJobHandler(
            [new FakeVoiceProvider()],
            Options.Create(new VoiceGenerationOptions { Enabled = false }),
            NullLogger<VoiceGenerationJobHandler>.Instance);
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            JobType = GenerationJobTypes.VoiceGenerate,
            InputJson = VoiceGenerationContractMapper.SerializeInput(Input()),
        };

        await Assert.ThrowsAsync<VoiceProviderUnavailableException>(() => handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None));
    }

    [Fact]
    public async Task Handler_returns_private_audio_artifact_and_user_safe_result_metadata()
    {
        var settings = new VoiceGenerationOptions
        {
            Enabled = true,
            ProviderKey = "fake",
            PricingUsdPerMillionCharacters = 1000m,
        };
        var request = Input();
        var quote = VoiceGenerationCostEstimator.Estimate(request, settings);
        var handler = new VoiceGenerationJobHandler(
            [new FakeVoiceProvider()],
            Options.Create(settings),
            NullLogger<VoiceGenerationJobHandler>.Instance);
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            JobType = GenerationJobTypes.VoiceGenerate,
            InputJson = VoiceGenerationContractMapper.SerializeInput(request),
            EstimatedProviderCostUsd = quote.AmountUsd,
            EstimatedProviderCostKnown = quote.IsKnown,
        };

        var result = await handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None);

        Assert.Single(result.Outputs);
        Assert.Equal(GenerationJobOutputTypes.StoredFile, result.Outputs[0].OutputType);
        Assert.NotNull(result.Outputs[0].FileArtifact);
        Assert.Equal("audio/mpeg", result.Outputs[0].FileArtifact!.ContentType);
        Assert.EndsWith(".mp3", result.Outputs[0].FileArtifact!.FileName);
        Assert.NotNull(result.Outputs[0].Asset);
        Assert.Equal(AssetTypes.Audio, result.Outputs[0].Asset!.AssetType);
        Assert.DoesNotContain("provider", result.ResultJson, StringComparison.OrdinalIgnoreCase);
        var metadata = JsonSerializer.Deserialize<VoiceOutputMetadata>(result.ResultJson);
        Assert.NotNull(metadata);
        Assert.Equal("ar", metadata!.Language);
        Assert.Equal(320L, metadata.SizeBytes);
    }

    [Fact]
    public async Task Handler_refuses_dispatch_when_the_current_voice_rate_exceeds_the_persisted_quote()
    {
        var request = Input();
        var staleQuote = VoiceGenerationCostEstimator.Estimate(
            request.Text.Length,
            new VoiceGenerationOptions { PricingUsdPerMillionCharacters = 1000m });
        var provider = new CountingVoiceProvider();
        var handler = new VoiceGenerationJobHandler(
            [provider],
            Options.Create(new VoiceGenerationOptions
            {
                Enabled = true,
                ProviderKey = "fake",
                PricingUsdPerMillionCharacters = 2000m,
            }),
            NullLogger<VoiceGenerationJobHandler>.Instance);
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            JobType = GenerationJobTypes.VoiceGenerate,
            InputJson = VoiceGenerationContractMapper.SerializeInput(request),
            EstimatedProviderCostUsd = staleQuote.AmountUsd,
            EstimatedProviderCostKnown = true,
        };

        await Assert.ThrowsAsync<VoiceProviderConfigurationException>(
            () => handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(0, provider.Calls);
    }

    private static VoiceGenerationInput Input(string language = "ar") => new(
        Guid.NewGuid(),
        null,
        "مرحبا بكم في تسليم",
        language,
        VoiceGenerationValues.Warm,
        VoiceGenerationValues.Clear,
        "Speak clearly.",
        null);

    private sealed class FakeVoiceProvider : IVoiceGenerationProvider
    {
        public string Key => "fake";

        public Task<VoiceProviderResult> GenerateAsync(VoiceGenerationInput request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new VoiceProviderResult(
                new byte[320],
                "audio/mpeg",
                "mp3",
                1800,
                44100,
                new VoiceProviderUsage("fake-voice-model", request.Text.Length, 320, 0m, 12)));
    }

    private sealed class CountingVoiceProvider : IVoiceGenerationProvider
    {
        public int Calls { get; private set; }
        public string Key => "fake";

        public Task<VoiceProviderResult> GenerateAsync(VoiceGenerationInput request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new VoiceProviderResult(
                new byte[320],
                "audio/mpeg",
                "mp3",
                1800,
                44100,
                new VoiceProviderUsage("fake-voice-model", request.Text.Length, 320, 0m, 12)));
        }
    }
}
