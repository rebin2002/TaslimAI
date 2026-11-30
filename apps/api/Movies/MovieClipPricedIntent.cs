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

    private static string Normalize(string? value, string fallback) =>
        (string.IsNullOrWhiteSpace(value) ? fallback : value.Trim()).ToLowerInvariant();

    private static bool HasValue(string? value) => !string.IsNullOrWhiteSpace(value);
}
