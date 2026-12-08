using Taslim.Api.Domain;

namespace Taslim.Api.Usage;

internal sealed record GenerationJobUsageFeatureMapping(string JobType, UsageFeature Feature);

/// <summary>
/// The canonical mapping between generation job types and their durable usage-ledger feature.
/// Unlisted job types retain the historical generic Generation feature.
/// </summary>
internal static class GenerationJobUsageFeatureMapper
{
    private static readonly IReadOnlyList<GenerationJobUsageFeatureMapping> mappings = Array.AsReadOnly(
        new[]
        {
            new GenerationJobUsageFeatureMapping(GenerationJobTypes.ImageGenerate, UsageFeature.Image),
            new GenerationJobUsageFeatureMapping(GenerationJobTypes.DocumentGenerate, UsageFeature.Document),
            new GenerationJobUsageFeatureMapping(GenerationJobTypes.PresentationGenerate, UsageFeature.Presentation),
            new GenerationJobUsageFeatureMapping(GenerationJobTypes.ResearchGenerate, UsageFeature.Research),
            new GenerationJobUsageFeatureMapping(GenerationJobTypes.MovieVoiceEnroll, UsageFeature.Voice),
            new GenerationJobUsageFeatureMapping(GenerationJobTypes.VoiceGenerate, UsageFeature.Voice),
            new GenerationJobUsageFeatureMapping(GenerationJobTypes.MusicGenerate, UsageFeature.Music),
            new GenerationJobUsageFeatureMapping(GenerationJobTypes.SocialGenerate, UsageFeature.Social),
        }
        .Concat(GenerationJobTypes.MovieDialogueVoiceTypes.Select(jobType =>
            new GenerationJobUsageFeatureMapping(jobType, UsageFeature.Voice)))
        .Concat(GenerationJobTypes.MovieSoundTypes.Select(jobType =>
            new GenerationJobUsageFeatureMapping(jobType, UsageFeature.Movie)))
        .Concat(GenerationJobTypes.MovieTypes.Select(jobType =>
            new GenerationJobUsageFeatureMapping(jobType, UsageFeature.Movie)))
        .ToArray());

    private static readonly HashSet<string> explicitJobTypes = new(
        mappings.Select(mapping => mapping.JobType), StringComparer.OrdinalIgnoreCase);

    private static readonly string[] normalizedExplicitJobTypes = explicitJobTypes
        .Select(jobType => jobType.ToLowerInvariant())
        .ToArray();

    internal static IReadOnlyList<GenerationJobUsageFeatureMapping> ExplicitMappings => mappings;

    // Captured as a local array in LINQ queries so EF can translate Contains into IN/NOT IN.
    internal static string[] NormalizedExplicitJobTypes => normalizedExplicitJobTypes;

    internal static UsageFeature ForJobType(string? jobType)
    {
        if (!string.IsNullOrWhiteSpace(jobType))
        {
            foreach (var mapping in mappings)
            {
                if (string.Equals(mapping.JobType, jobType, StringComparison.OrdinalIgnoreCase))
                    return mapping.Feature;
            }
        }

        return UsageFeature.Generation;
    }
}
