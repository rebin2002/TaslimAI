using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;

namespace Taslim.Api.Voice;

public sealed class VoiceGenerationJobHandler(
    IEnumerable<IVoiceGenerationProvider> providers,
    IOptions<VoiceGenerationOptions> options,
    ILogger<VoiceGenerationJobHandler> logger, Taslim.Api.Operations.ProviderRouteCatalog? routes = null) : IGenerationJobHandler
{
    private VoiceGenerationOptions settings = options.Value;

    public bool CanHandle(string jobType) => string.Equals(jobType, GenerationJobTypes.VoiceGenerate, StringComparison.OrdinalIgnoreCase);
    public string? ProviderKeyForAttempt(GenerationJob job) => job.ProviderRoutingRevision.HasValue ? job.Provider : settings.ProviderKey;
    public string? ProviderModelForAttempt(GenerationJob job) => job.ProviderRoutingRevision.HasValue ? job.ProviderModel : settings.Model;

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        if (!VoiceGenerationContractMapper.TryDeserializeInput(job.InputJson, out var request) || request is null)
            throw new VoiceRequestValidationException(GenerationJobErrorCodes.VoiceRequestInvalid, "The voice request is invalid.");

        if (job.ProviderRoutingRevision.HasValue)
            settings = routes?.Voice(request, job) ?? throw new VoiceProviderUnavailableException();
        VoiceGenerationRequestValidator.Validate(request, settings);
        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(10);

        if (!settings.Enabled)
            throw new VoiceProviderUnavailableException();

        // Configuration can change while a job is queued. Refuse a dispatch when the
        // current validated quote is missing or exceeds the durable job reservation.
        var currentQuote = VoiceGenerationCostEstimator.Estimate(request, settings);
        if (!currentQuote.IsKnown
            || currentQuote.AmountUsd is not { } currentAmount
            || job.EstimatedProviderCostKnown != true
            || job.EstimatedProviderCostUsd is not { } reservedAmount
            || reservedAmount < currentAmount)
            throw new VoiceProviderConfigurationException();

        var provider = providers.FirstOrDefault(item => string.Equals(item.Key, settings.ProviderKey, StringComparison.OrdinalIgnoreCase));
        if (job.ProviderRoutingRevision.HasValue) provider = provider switch
        {
            OpenAiVoiceGenerationProvider open => open.ForProfile(settings),
            AzureSpeechVoiceGenerationProvider azure => azure.ForProfile(settings),
            _ => null
        };
        if (provider is null)
            throw new VoiceProviderUnavailableException();

        logger.LogInformation("Voice generation started. JobId={JobId}; ProviderKey={ProviderKey}", job.Id, provider.Key);
        progress.Report(25);
        var stopwatch = Stopwatch.StartNew();
        var generated = await provider.GenerateAsync(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(82);

        ValidateOutput(generated);
        var format = generated.Format.Trim().ToLowerInvariant();
        // The download name this take is saved under ends in this container, and the media type beside
        // it is the one served on download, so the pair is resolved from the speech contract instead of
        // from the provider's own header. Passing the header through verbatim let a valid alias (an
        // Opus stream announced as audio/opus, for instance) clear the quality gate and then be refused
        // by the storage boundary, failing a synthesis whose provider spend was already booked.
        if (!VoiceGenerationValues.TryResolveSpeechContentType(format, generated.ContentType, out var persistedContentType))
            throw new VoiceOutputInvalidException();
        var metadata = new VoiceOutputMetadata(
            AssetTypes.Audio,
            persistedContentType,
            format,
            request.Language,
            request.VoiceStyle,
            request.SpeakingStyle,
            generated.Content.Length,
            generated.DurationMilliseconds,
            generated.SampleRateHz);
        var metadataJson = JsonSerializer.Serialize(metadata);
        var artifact = new GeneratedFileArtifact($"voice-{job.Id:N}.{format}", metadata.ContentType, generated.Content, metadataJson);
        var title = string.IsNullOrWhiteSpace(request.Title) ? BuildDefaultTitle(request.Text) : request.Title.Trim();
        var asset = new GeneratedAssetDescriptor(title, "Generated speech from Voice Studio.", AssetTypes.Audio, metadataJson);
        var resultJson = JsonSerializer.Serialize(metadata);
        progress.Report(90);

        var usage = new AiUsageMetadata(
            provider.Key,
            generated.Usage.ModelKey,
            generated.Usage.InputCharacters,
            null,
            generated.Usage.OutputBytes,
            generated.Usage.EstimatedCostUsd,
            generated.Usage.ActualCostUsd,
            Math.Max(1, generated.Usage.LatencyMs > 0 ? generated.Usage.LatencyMs : (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds)),
            generated.Usage.FinishReason,
            false,
            PricingVersion: generated.Usage.PricingVersion,
            PricingSnapshotJson: generated.Usage.PricingSnapshotJson,
            Currency: generated.Usage.Currency,
            CostBasis: generated.Usage.CostBasis,
            SafeMetadataJson: generated.Usage.SafeMetadataJson);

        logger.LogInformation("Voice generation output validated. JobId={JobId}; ContentType={ContentType}; SizeBytes={SizeBytes}", job.Id, metadata.ContentType, metadata.SizeBytes);
        return new GenerationHandlerResult(resultJson, [new GenerationHandlerOutput(GenerationJobOutputTypes.StoredFile, null, metadataJson, artifact, asset)], usage);
    }

    private void ValidateOutput(VoiceProviderResult generated)
    {
        if (generated.Content.Length <= 0 || generated.Content.Length > Math.Min(10 * 1_048_576, Math.Max(1, settings.MaxOutputBytes)))
            throw new VoiceOutputInvalidException();
        if (string.IsNullOrWhiteSpace(generated.Format))
            throw new VoiceOutputInvalidException();
        // Compared as a bare type name so the gate judges the essence the header announces rather than
        // its formatting: it used to accept a trailing space and reject a leading one, and a response
        // annotated with parameters ("audio/ogg;codecs=opus") is the audio container being asked for.
        // The value that is persisted comes from the speech contract, never from this header.
        if (!VoiceGenerationValues.NormalizeDeclaredContentType(generated.ContentType)
                .StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new VoiceOutputInvalidException();
        if (!VoiceGenerationValues.Formats.Contains(generated.Format.Trim()))
            throw new VoiceOutputInvalidException();
    }

    private static string BuildDefaultTitle(string text)
    {
        var normalized = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length <= 80) return normalized;
        return normalized[..77].TrimEnd() + "...";
    }
}
