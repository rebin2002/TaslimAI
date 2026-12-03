using Taslim.Api.Domain;
using Taslim.Api.Music;
using Taslim.Api.Movies;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Voice;

namespace Taslim.Api.Generation;

public sealed record GenerationStudioUnavailable(string Code, string Message);

public sealed class GenerationStudioUnavailableException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Resolves the existing per-studio configuration policy for a Generation Job.
/// This is deliberately not a beta allowlist: an enabled studio remains available.
/// Voice and Music also require the same configured provider key as their dedicated routes.
/// </summary>
public static class GenerationStudioAvailability
{
    public static GenerationStudioUnavailable? ForJobType(
        string jobType,
        ResearchGenerationOptions research,
        SocialGenerationOptions social,
        VoiceGenerationOptions voice,
        MusicGenerationOptions music)
    {
        var normalized = jobType.Trim();
        if (string.Equals(normalized, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)) return ForResearch(research);
        if (string.Equals(normalized, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)) return ForSocial(social);
        if (string.Equals(normalized, GenerationJobTypes.VoiceGenerate, StringComparison.OrdinalIgnoreCase)) return ForVoice(voice);
        if (string.Equals(normalized, GenerationJobTypes.MusicGenerate, StringComparison.OrdinalIgnoreCase)) return ForMusic(music);
        return null;
    }

    public static GenerationStudioUnavailable? ForResearch(ResearchGenerationOptions settings) =>
        settings.Enabled
            ? null
            : new(GenerationJobErrorCodes.ResearchStudioUnavailable, "Research Studio is not available right now.");

    public static GenerationStudioUnavailable? ForSocial(SocialGenerationOptions settings) =>
        settings.Enabled
            ? null
            : new(GenerationJobErrorCodes.SocialStudioUnavailable, "Social content generation is not available right now.");

    public static GenerationStudioUnavailable? ForVoice(VoiceGenerationOptions settings) =>
        settings.Enabled && HasConfiguredProviderKey(settings.ProviderKey)
            ? null
            : new(GenerationJobErrorCodes.VoiceStudioUnavailable, "Voice generation is not available right now.");

    public static GenerationStudioUnavailable? ForMusic(MusicGenerationOptions settings) =>
        settings.Enabled && HasConfiguredProviderKey(settings.ProviderKey)
            ? null
            : new(GenerationJobErrorCodes.MusicStudioUnavailable, "Music generation is not available right now.");

    public static GenerationStudioUnavailable? ForMovieVideo(IMovieVideoProvider provider) =>
        provider.IsAvailable
            ? null
            : new(GenerationJobErrorCodes.MovieProviderUnavailable, "Movie generation is not available right now.");

    public static GenerationStudioUnavailable? ForMovieDialogueVoice(MovieDialogueVoiceOptions settings) =>
        settings.Enabled && HasConfiguredProviderKey(settings.ProviderKey)
            && !string.Equals(settings.ProviderKey, "disabled", StringComparison.OrdinalIgnoreCase)
            ? null
            : new(GenerationJobErrorCodes.MovieDialogueVoiceProviderUnavailable, "Movie dialogue voice is not available right now.");

    private static bool HasConfiguredProviderKey(string? providerKey) =>
        !string.IsNullOrWhiteSpace(providerKey)
        && !string.Equals(providerKey, "unconfigured", StringComparison.OrdinalIgnoreCase);
}
