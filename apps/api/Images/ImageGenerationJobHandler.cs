using System.Text.Json;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;

namespace Taslim.Api.Images;

public sealed class ImageGenerationJobHandler(
    IEnumerable<IImageGenerationProvider> providers,
    IImagePromptBuilder promptBuilder,
    IOptions<ImageGenerationOptions> options,
    ILogger<ImageGenerationJobHandler> logger,
    IServiceScopeFactory? scopeFactory = null, Taslim.Api.Operations.ProviderRouteCatalog? routes = null) : IGenerationJobHandler
{
    public string? ProviderKeyForAttempt(GenerationJob job) => job.ProviderRoutingRevision.HasValue ? job.Provider : options.Value.ProviderKey;
    public string? ProviderModelForAttempt(GenerationJob job) => job.ProviderRoutingRevision.HasValue ? job.ProviderModel : options.Value.Model;

    public bool CanHandle(string jobType) => string.Equals(jobType, GenerationJobTypes.ImageGenerate, StringComparison.OrdinalIgnoreCase);

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        // A job may already be queued when operators disable Image Studio. Enforce
        // the feature gate at execution time as well as at admission so every
        // provider implementation observes the same safe boundary.
        if (!options.Value.Enabled) throw new ImageProviderUnavailableException();

        ImageGenerationInput request;
        try
        {
            request = JsonSerializer.Deserialize<ImageGenerationInput>(job.InputJson)
                ?? throw new ImageRequestValidationException(GenerationJobErrorCodes.ImageRequestInvalid, "The image request is invalid.");
        }
        catch (JsonException)
        {
            throw new ImageRequestValidationException(GenerationJobErrorCodes.ImageRequestInvalid, "The image request is invalid.");
        }

        if (request.ReferenceFileId.HasValue && (scopeFactory is null || request.ProductionVersionId is null || request.MovieReferenceFrameVersionId is null))
            throw new ImageRequestValidationException(GenerationJobErrorCodes.ImageReferenceNotSupported, "Reference images are not available for this image request.");

        if (request.MovieCastAssetIds is { Length: > 0 } && (scopeFactory is null || request.ProductionVersionId is null))
            throw new ImageRequestValidationException(GenerationJobErrorCodes.ImageReferenceNotSupported, "Cast references require a movie source-frame request.");

        var settings = job.ProviderRoutingRevision.HasValue
            ? routes?.Image(request,job) ?? throw new ImageProviderUnavailableException() : options.Value;
        var provider = providers.FirstOrDefault(item => string.Equals(item.Key, settings.ProviderKey, StringComparison.OrdinalIgnoreCase));
        if (job.ProviderRoutingRevision.HasValue)
            provider = (provider as OpenAiImageGenerationProvider)?.ForProfile(settings);
        if (provider is not IImageGenerationProviderReadiness { IsAvailable: true })
            throw new ImageProviderUnavailableException();
        var capabilities = (provider as IImageGenerationProviderCapabilities)?.Capabilities;
        ImageGenerationRequestValidator.Validate(request, settings, capabilities);
        if (capabilities is not null && settings.MaxImagesPerJob > capabilities.MaxImagesPerRequest)
            throw new ImageRequestValidationException(GenerationJobErrorCodes.ImageRequestInvalid, "The selected image configuration is unavailable.");

        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(10);
        var requestWithJob = request with { GenerationJobId = job.Id };
        if (request.ReferenceFileId.HasValue)
        {
            await using var scope = scopeFactory!.CreateAsyncScope();
            var photo = await MovieSourcePhoto.ReadForJobAsync(scope.ServiceProvider, job, request, cancellationToken);
            requestWithJob = requestWithJob with { ReferenceImage = photo };
        }
        if (request.MovieCastAssetIds is { Length: > 0 })
        {
            await using var scope = scopeFactory!.CreateAsyncScope();
            var cast = await MovieSourcePhoto.ReadCastForJobAsync(scope.ServiceProvider, job, request, cancellationToken);
            requestWithJob = requestWithJob with { CastImages = cast };
        }
        var prompt = promptBuilder.Build(requestWithJob);
        progress.Report(25);

        logger.LogInformation("Image generation started. JobId={JobId}; ProviderKey={ProviderKey}", job.Id, provider.Key);
        progress.Report(35);
        var generated = await provider.GenerateAsync(requestWithJob, prompt, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(82);
        var imageInfo = ValidateOutput(generated, capabilities, settings);

        var format = imageInfo.Format;
        var contentType = imageInfo.ContentType;
        var metadata = JsonSerializer.Serialize(new
        {
            assetType = AssetTypes.Image,
            format,
            width = imageInfo.Width,
            height = imageInfo.Height,
            aspectRatio = prompt.NormalizedAspectRatio,
            quality = prompt.NormalizedQuality,
        });
        var artifact = new GeneratedFileArtifact($"image-{job.Id:N}.{format}", contentType, generated.Content, metadata);
        var title = string.IsNullOrWhiteSpace(request.Title) ? "Generated image" : request.Title.Trim();
        var asset = new GeneratedAssetDescriptor(title, "Generated with Taslim Image Studio.", AssetTypes.Image, metadata);
        var resultJson = JsonSerializer.Serialize(new
        {
            assetType = AssetTypes.Image,
            format,
            width = imageInfo.Width,
            height = imageInfo.Height,
            aspectRatio = prompt.NormalizedAspectRatio,
            quality = prompt.NormalizedQuality,
        });
        progress.Report(90);
        logger.LogInformation("Image generation output validated. JobId={JobId}; ContentType={ContentType}; SizeBytes={SizeBytes}", job.Id, contentType, generated.Content.Length);
        var usage = new AiUsageMetadata(
            settings.ProviderKey,
            settings.Model,
            generated.Usage.InputTokens,
            null,
            generated.Usage.OutputTokens,
            generated.Usage.ActualCostUsd,
            generated.Usage.ActualCostUsd,
            generated.Usage.LatencyMs,
            generated.Usage.FinishReason,
            false,
            generated.Usage.ImageInputTokens,
            generated.Usage.ImageOutputTokens,
            settings.PricingVersion,
            settings.Pricing.ToSnapshot(settings)?.ToJson(),
            settings.Currency,
            generated.Usage.CostBasis);
        return new GenerationHandlerResult(resultJson, [new GenerationHandlerOutput(GenerationJobOutputTypes.StoredFile, null, metadata, artifact, asset)], usage);
    }

    private static ImageBinaryInfo ValidateOutput(ImageProviderResult generated, ImageGenerationCapabilities? capabilities, ImageGenerationOptions settings)
    {
        var maxBytes = Math.Min(25 * 1_048_576, Math.Max(1, settings.MaxOutputBytes));
        if (generated.Content.Length == 0 || generated.Content.Length > maxBytes)
            throw new ImageOutputInvalidException();
        var imageInfo = ImageBinaryInspector.Read(generated.Content.Span);
        var supportedTypes = capabilities?.OutputContentTypes ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "image/png", "image/jpeg", "image/webp",
        };
        if (imageInfo is null || !supportedTypes.Contains(imageInfo.ContentType)
            || string.IsNullOrWhiteSpace(generated.ContentType)
            || !string.Equals(generated.ContentType, imageInfo.ContentType, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(generated.Format)
            || !string.Equals(generated.Format, imageInfo.Format, StringComparison.OrdinalIgnoreCase))
            throw new ImageOutputInvalidException();
        if (generated.Width.HasValue && generated.Width != imageInfo.Width || generated.Height.HasValue && generated.Height != imageInfo.Height)
            throw new ImageOutputInvalidException();
        if (!imageInfo.Width.HasValue || !imageInfo.Height.HasValue || imageInfo.Width.Value <= 0 || imageInfo.Height.Value <= 0)
            throw new ImageOutputInvalidException();
        var width = imageInfo.Width.Value;
        var height = imageInfo.Height.Value;
        var maxDimension = Math.Max(1, settings.MaxImageDimension);
        var maxPixels = Math.Max(1, settings.MaxImagePixels);
        if (width > maxDimension || height > maxDimension || (long)width * height > maxPixels)
            throw new ImageOutputInvalidException();
        return imageInfo;
    }
}
