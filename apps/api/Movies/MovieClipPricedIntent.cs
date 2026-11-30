using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

/// <summary>
/// Canonical dimensions used to price and execute a newly admitted Movie scene clip.
/// Missing historical fields resolve to the same legacy defaults used by QueueClipAsync.
/// </summary>
internal readonly record struct MovieClipPricedIntent(
    string SourceResolution,
    string TargetResolution,
    string QualityTier,
    string ProcessingPath,
    bool UpscalingRequested)
{
    internal static MovieClipPricedIntent FromRequest(
        MovieStudioGenerationRequest request,
        string defaultQualityTier) => new(
            Normalize(request.SourceResolution, "1080p"),
            Normalize(request.TargetResolution, "1080p"),
            Normalize(request.QualityTier, defaultQualityTier),
            Normalize(request.ProcessingPath, "native"),
            request.UpscalingRequested);

    internal static MovieClipPricedIntent FromInput(
        MovieGenerationInput input,
        string defaultQualityTier) => new(
            Normalize(input.SourceResolution, "1080p"),
            Normalize(input.TargetResolution, "1080p"),
            Normalize(input.QualityTier, defaultQualityTier),
            Normalize(input.ProcessingPath, "native"),
            input.UpscalingRequested);

    internal static bool HasSelectedPricingProvider(MovieGenerationInput input) =>
        HasValue(input.SelectedProviderKey) || HasValue(input.SelectedProviderModelKey);

    internal static bool HasCompleteSelectedPricingProvider(MovieGenerationInput input) =>
        HasValue(input.SelectedProviderKey) && HasValue(input.SelectedProviderModelKey);

    internal static bool HasSelectedPricingProvider(MovieVideoGenerationRequest request) =>
        HasValue(request.SelectedProviderKey) || HasValue(request.SelectedProviderModelKey);

    internal static bool HasCompleteSelectedPricingProvider(MovieVideoGenerationRequest request) =>
        HasValue(request.SelectedProviderKey) && HasValue(request.SelectedProviderModelKey);

    internal static bool HasCompletePricedProfile(MovieGenerationInput input) =>
        HasValue(input.SourceResolution)
        && HasValue(input.TargetResolution)
        && HasValue(input.QualityTier)
        && HasValue(input.ProcessingPath);

    internal static bool HasCompletePricedProfile(MovieVideoGenerationRequest request) =>
        HasValue(request.SourceResolution)
        && HasValue(request.TargetResolution)
        && HasValue(request.QualityTier)
        && HasValue(request.ProcessingPath);

    internal static bool IsNonDefaultPricedIntent(MovieGenerationInput input) =>
        !string.Equals(Normalize(input.SourceResolution, "1080p"), "1080p", StringComparison.Ordinal)
        || !string.Equals(Normalize(input.TargetResolution, "1080p"), "1080p", StringComparison.Ordinal)
        || !string.Equals(Normalize(input.QualityTier, "standard"), "standard", StringComparison.Ordinal)
        || !string.Equals(Normalize(input.ProcessingPath, "native"), "native", StringComparison.Ordinal)
        || input.UpscalingRequested
        || HasValue(input.MasterResolution);

    internal static bool IsNonDefaultPricedIntent(MovieVideoGenerationRequest request) =>
        !string.Equals(Normalize(request.SourceResolution, "1080p"), "1080p", StringComparison.Ordinal)
        || !string.Equals(Normalize(request.TargetResolution, "1080p"), "1080p", StringComparison.Ordinal)
        || !string.Equals(Normalize(request.QualityTier, "standard"), "standard", StringComparison.Ordinal)
        || !string.Equals(Normalize(request.ProcessingPath, "native"), "native", StringComparison.Ordinal)
        || request.UpscalingRequested
        || HasValue(request.MasterResolution);

    internal static bool MatchesQuoteIntent(MovieGenerationCostRequest expected, MovieGenerationCostRequest actual) =>
        expected.DurationSeconds == actual.DurationSeconds
        && string.Equals(Normalize(expected.SourceResolution, ""), Normalize(actual.SourceResolution, ""), StringComparison.Ordinal)
        && string.Equals(Normalize(expected.TargetResolution, ""), Normalize(actual.TargetResolution, ""), StringComparison.Ordinal)
        && string.Equals(Normalize(expected.QualityTier, ""), Normalize(actual.QualityTier, ""), StringComparison.Ordinal)
        && string.Equals(Normalize(expected.ProcessingPath, ""), Normalize(actual.ProcessingPath, ""), StringComparison.Ordinal)
        && expected.RetryAttempts == actual.RetryAttempts
        && expected.UpscalingRequested == actual.UpscalingRequested
        && expected.UpscalePasses == actual.UpscalePasses;

    internal static string CreateQuoteFingerprint(
        string providerKey,
        string modelKey,
        MovieGenerationCostRequest intent,
        decimal maximumAmountUsd)
    {
        var canonical = string.Join('\n',
            Normalize(providerKey, ""),
            Normalize(modelKey, ""),
            intent.DurationSeconds.ToString(CultureInfo.InvariantCulture),
            Normalize(intent.SourceResolution, ""),
            Normalize(intent.TargetResolution, ""),
            Normalize(intent.QualityTier, ""),
            Normalize(intent.ProcessingPath, ""),
            intent.RetryAttempts.ToString(CultureInfo.InvariantCulture),
            intent.UpscalingRequested ? "true" : "false",
            intent.UpscalePasses.ToString(CultureInfo.InvariantCulture),
            decimal.Round(maximumAmountUsd, 8, MidpointRounding.AwayFromZero).ToString("0.00000000", CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static string Normalize(string? value, string fallback) =>
        (string.IsNullOrWhiteSpace(value) ? fallback : value.Trim()).ToLowerInvariant();

    private static bool HasValue(string? value) => !string.IsNullOrWhiteSpace(value);
}
