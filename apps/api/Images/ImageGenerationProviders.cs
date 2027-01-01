using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;

namespace Taslim.Api.Images;

public sealed record ImageProviderUsage(
    int? InputTokens,
    int? TextInputTokens,
    int? ImageInputTokens,
    int? OutputTokens,
    decimal? ActualCostUsd,
    string FinishReason = "completed",
    int LatencyMs = 0,
    int? ImageOutputTokens = null,
    string CostBasis = UsageCostBasis.Estimated);

public sealed record ImageProviderResult(
    ReadOnlyMemory<byte> Content,
    string ContentType,
    string Format,
    int? Width,
    int? Height,
    ImageProviderUsage Usage);

public sealed record ImageGenerationCapabilities(
    IReadOnlySet<string> AspectRatios,
    IReadOnlySet<string> Qualities,
    IReadOnlySet<string> OutputContentTypes,
    bool SupportsReferenceImages,
    int MaxImagesPerRequest);

public interface IImageGenerationProviderCapabilities
{
    ImageGenerationCapabilities Capabilities { get; }
}

public interface IImageGenerationProviderReadiness
{
    bool IsAvailable { get; }
}

public interface IImageGenerationProvider
{
    string Key { get; }
    Task<ImageProviderResult> GenerateAsync(
        ImageGenerationInput request,
        ImagePromptBuildResult prompt,
        CancellationToken cancellationToken = default);
}

public static class ImageGenerationCostEstimator
{
    public static decimal? Estimate(ImagePromptBuildResult prompt, ImagePricingOptions pricing, int referenceImageTokens = 0)
    {
        var textTokens = Math.Max(1, (prompt.Prompt.Length + 3) / 4);
        var outputTokens = prompt.NormalizedAspectRatio switch
        {
            ImageGenerationValues.Portrait => prompt.NormalizedQuality == ImageGenerationValues.High ? 6240 : 1584,
            ImageGenerationValues.Landscape => prompt.NormalizedQuality == ImageGenerationValues.High ? 6208 : 1568,
            _ => prompt.NormalizedQuality == ImageGenerationValues.High ? 4160 : 1056,
        };
        if (!pricing.TextInputUsdPerMillion.HasValue || !pricing.ImageOutputUsdPerMillion.HasValue
            || referenceImageTokens < 0 || (referenceImageTokens > 0 && !pricing.ImageInputUsdPerMillion.HasValue)) return null;
        return decimal.Round(
            textTokens * pricing.TextInputUsdPerMillion.Value / 1_000_000m
            + referenceImageTokens * pricing.ImageInputUsdPerMillion.GetValueOrDefault() / 1_000_000m
            + outputTokens * pricing.ImageOutputUsdPerMillion.Value / 1_000_000m,
            8,
            MidpointRounding.AwayFromZero);
    }
}

public sealed class OpenAiImageGenerationProvider(
    HttpClient httpClient,
    IOptions<AiOptions> aiOptions,
    IOptions<ImageGenerationOptions> imageOptions,
    ILogger<OpenAiImageGenerationProvider> logger) : IImageGenerationProvider, IImageGenerationProviderCapabilities, IImageGenerationProviderReadiness
{
    private static readonly ImageGenerationCapabilities ProviderCapabilities = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ImageGenerationValues.Square,
            ImageGenerationValues.Portrait,
            ImageGenerationValues.Landscape,
        },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ImageGenerationValues.Standard,
            ImageGenerationValues.High,
        },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "image/png" },
        SupportsReferenceImages: true,
        MaxImagesPerRequest: 1);

    internal OpenAiImageGenerationProvider ForProfile(ImageGenerationOptions profile) =>
        new(httpClient, aiOptions, Options.Create(profile), logger);

    private readonly AiOptions aiSettings = aiOptions.Value;
    private readonly ImageGenerationOptions settings = imageOptions.Value;

    public string Key => "openai";
    public bool IsAvailable => settings.Enabled
        && string.Equals(settings.ProviderKey, Key, StringComparison.OrdinalIgnoreCase)
        && aiSettings.OpenAI.Enabled
        && !string.IsNullOrWhiteSpace(aiSettings.OpenAI.ApiKey);
    public ImageGenerationCapabilities Capabilities => ProviderCapabilities;

    public async Task<ImageProviderResult> GenerateAsync(
        ImageGenerationInput request,
        ImagePromptBuildResult prompt,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
            throw new ImageProviderUnavailableException();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.ProviderTimeoutSeconds, 1, 300)));
        var stopwatch = Stopwatch.StartNew();
        // Image generation is a billable POST without a provider idempotency key.
        const int maxAttempts = 1;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            timeout.Token.ThrowIfCancellationRequested();
            using var message = BuildRequest(request, prompt);
            HttpResponseMessage? response = null;
            try
            {
                response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null;
                var body = await ReadResponseBodyAsync(response.Content, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    var result = ParseSuccessfulResponse(body, prompt, stopwatch.ElapsedMilliseconds, request.CastImages.Length + (request.ReferenceImage == null ? 0 : 1));
                    logger.LogInformation("Image provider completed. ProviderKey={ProviderKey}; DurationMs={DurationMs}; RequestId={RequestId}; Attempt={Attempt}", Key, stopwatch.ElapsedMilliseconds, requestId ?? "none", attempt);
                    return result;
                }

                var error = ReadError(body);
                var retryable = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    || (int)response.StatusCode >= 500;
                logger.LogWarning("Image provider returned HTTP {StatusCode}. ErrorCode={ErrorCode}; RequestId={RequestId}; Attempt={Attempt}; Retryable={Retryable}",
                    (int)response.StatusCode, error.Code ?? "unknown", requestId ?? "none", attempt, retryable);
                if (string.Equals(error.Code, "moderation_blocked", StringComparison.OrdinalIgnoreCase))
                    throw new ImageProviderSafetyException();
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    if (attempt < maxAttempts) { await Task.Delay(250, timeout.Token); continue; }
                    throw new ImageProviderRateLimitException();
                }
                if (retryable && attempt < maxAttempts)
                {
                    await Task.Delay(250, timeout.Token);
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable)
                    throw new ImageProviderUnavailableException();
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
                    throw new ImageProviderUnsupportedRequestException();
                throw new ImageProviderFailureException();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                logger.LogWarning("Image provider timed out. ProviderKey={ProviderKey}; Attempt={Attempt}", Key, attempt);
                throw new ImageProviderTimeoutException();
            }
            catch (HttpRequestException exception) when (attempt < maxAttempts)
            {
                logger.LogWarning(exception, "Image provider request failed transiently. ProviderKey={ProviderKey}; Attempt={Attempt}", Key, attempt);
                await Task.Delay(250, timeout.Token);
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Image provider request failed. ProviderKey={ProviderKey}", Key);
                throw new ImageProviderUnavailableException();
            }
            // The response was already accepted with ResponseHeadersRead, so a transport
            // failure that happens while the bounded body is still streaming surfaces as
            // IOException rather than HttpRequestException. Map it to the same safe,
            // retryable provider outcome instead of letting an unclassified exception
            // escape and be recorded as a non-retryable internal generation failure.
            // HttpRequestException derives from IOException, so it stays matched above.
            catch (IOException exception)
            {
                logger.LogWarning(exception, "Image provider response download failed. ProviderKey={ProviderKey}; Attempt={Attempt}", Key, attempt);
                throw new ImageProviderUnavailableException();
            }
            finally
            {
                response?.Dispose();
            }
        }

        throw new ImageProviderUnavailableException();
    }

    private HttpRequestMessage BuildRequest(ImageGenerationInput request, ImagePromptBuildResult prompt)
    {
        if (request.ReferenceFileId.HasValue && request.ReferenceImage is null)
            throw new ImageProviderUnsupportedRequestException();
        if ((request.MovieCastAssetIds?.Length ?? 0) != request.CastImages.Length)
            throw new ImageProviderUnsupportedRequestException();
        var images = new List<ImageReferenceContent>();
        if (request.ReferenceImage is { } prop) images.Add(prop);
        images.AddRange(request.CastImages);
        var operation = images.Count == 0 ? "generations" : "edits";
        var message = new HttpRequestMessage(HttpMethod.Post, BuildImagesUrl(aiSettings.OpenAI.BaseUrl, operation));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", aiSettings.OpenAI.ApiKey);
        if (request.GenerationJobId.HasValue)
            message.Headers.TryAddWithoutValidation("Idempotency-Key", $"taslim-image-{request.GenerationJobId.Value:N}");
        if (images.Count > 0)
        {
            var form = new MultipartFormDataContent
            {
                { new StringContent(settings.Model), "model" },
                { new StringContent(prompt.Prompt), "prompt" },
                { new StringContent(ToProviderSize(prompt.NormalizedAspectRatio)), "size" },
                { new StringContent(ToProviderQuality(prompt.NormalizedQuality)), "quality" },
                { new StringContent("png"), "output_format" },
            };
            for (var i = 0; i < images.Count; i++)
            {
                var image = images[i];
                var photo = new ByteArrayContent(image.Bytes);
                photo.Headers.ContentType = new MediaTypeHeaderValue(image.ContentType);
                form.Add(photo, images.Count == 1 ? "image" : "image[]", $"reference-{i+1}.{image.Extension}");
            }
            message.Content = form;
            return message;
        }
        message.Content = JsonContent.Create(new
        {
            model = settings.Model,
            prompt = prompt.Prompt,
            n = 1,
            size = ToProviderSize(prompt.NormalizedAspectRatio),
            quality = ToProviderQuality(prompt.NormalizedQuality),
            output_format = "png",
            background = "opaque",
            moderation = "auto",
        });
        return message;
    }

    private async Task<string> ReadResponseBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var maxBytes = Math.Min(32L * 1_048_576, (long)Math.Max(1, settings.MaxOutputBytes) * 4 / 3 + 128 * 1024);
        if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
            throw new ImageOutputInvalidException();
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        await using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0L;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) throw new ImageOutputInvalidException();
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }

    private ImageProviderResult ParseSuccessfulResponse(string body, ImagePromptBuildResult prompt, long latencyMs, int referenceCount)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var data = root.GetProperty("data");
            if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1)
                throw new ImageOutputInvalidException();
            var encoded = data[0].GetProperty("b64_json").GetString();
            var maxEncodedLength = (long)Math.Ceiling(Math.Max(1, settings.MaxOutputBytes) * 4d / 3d) + 4;
            if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > maxEncodedLength)
                throw new ImageOutputInvalidException();
            var bytes = Convert.FromBase64String(encoded);
            var info = ImageBinaryInspector.Read(bytes);
            if (info is null || !ProviderCapabilities.OutputContentTypes.Contains(info.ContentType)
                || info.Width is <= 0 || info.Height is <= 0)
                throw new ImageOutputInvalidException();
            var usage = ReadUsage(root, prompt, latencyMs, referenceCount);
            return new ImageProviderResult(bytes, info.ContentType, info.Format, info.Width, info.Height, usage);
        }
        catch (FormatException) { throw new ImageOutputInvalidException(); }
        catch (JsonException exception)
        {
            logger.LogWarning(exception, "Image provider returned an unreadable response without logging response contents.");
            throw new ImageOutputInvalidException();
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            logger.LogWarning(exception, "Image provider returned an invalid response shape without logging response contents.");
            throw new ImageOutputInvalidException();
        }
    }

    private ImageProviderUsage ReadUsage(JsonElement root, ImagePromptBuildResult prompt, long latencyMs, int referenceCount)
    {
        var usageElement = root.TryGetProperty("usage", out var value) ? value : default;
        var input = ReadInt(usageElement, "input_tokens");
        var output = ReadInt(usageElement, "output_tokens");
        var details = usageElement.ValueKind == JsonValueKind.Object && usageElement.TryGetProperty("input_tokens_details", out var inputDetails) ? inputDetails : default;
        var outputDetails = usageElement.ValueKind == JsonValueKind.Object && usageElement.TryGetProperty("output_tokens_details", out var outputTokenDetails) ? outputTokenDetails : default;
        var textInput = ReadInt(details, "text_tokens");
        var imageInput = ReadInt(details, "image_tokens");
        var imageOutput = ReadInt(outputDetails, "image_tokens");
        var actualCost = CalculateCost(referenceCount > 0 ? null : input, textInput,
            imageInput ?? (referenceCount * Math.Max(1, settings.EstimatedReferenceImageTokens)), output, imageOutput, prompt);
        var hasReceipt = input.HasValue && output.HasValue && (referenceCount == 0 || (textInput.HasValue && imageInput.HasValue));
        var costBasis = hasReceipt ? UsageCostBasis.Actual : UsageCostBasis.Estimated;
        return new ImageProviderUsage(input, textInput, imageInput, output, actualCost, "completed", Math.Max(1, (int)Math.Min(int.MaxValue, latencyMs)), imageOutput, costBasis);
    }

    private decimal? CalculateCost(int? input, int? textInput, int? imageInput, int? output, int? imageOutput, ImagePromptBuildResult prompt)
    {
        var textTokens = Math.Max(0, textInput ?? input ?? EstimateTextTokens(prompt.Prompt));
        var imageTokens = Math.Max(0, imageInput ?? 0);
        var outputTokens = Math.Max(0, imageOutput ?? output ?? EstimateOutputTokens(prompt.NormalizedAspectRatio, prompt.NormalizedQuality));
        if (textTokens > 0 && !settings.Pricing.TextInputUsdPerMillion.HasValue
            || imageTokens > 0 && !settings.Pricing.ImageInputUsdPerMillion.HasValue
            || outputTokens > 0 && !settings.Pricing.ImageOutputUsdPerMillion.HasValue)
            return null;
        return decimal.Round(
            textTokens * settings.Pricing.TextInputUsdPerMillion.GetValueOrDefault() / 1_000_000m
            + imageTokens * settings.Pricing.ImageInputUsdPerMillion.GetValueOrDefault() / 1_000_000m
            + outputTokens * settings.Pricing.ImageOutputUsdPerMillion.GetValueOrDefault() / 1_000_000m,
            8,
            MidpointRounding.AwayFromZero);
    }

    private static int EstimateTextTokens(string prompt) => Math.Max(1, (prompt.Length + 3) / 4);

    private static int EstimateOutputTokens(string aspect, string quality)
    {
        var high = string.Equals(quality, ImageGenerationValues.High, StringComparison.OrdinalIgnoreCase);
        return aspect switch
        {
            ImageGenerationValues.Portrait => high ? 6240 : 1584,
            ImageGenerationValues.Landscape => high ? 6208 : 1568,
            _ => high ? 4160 : 1056,
        };
    }

    private static int? ReadInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) && result >= 0 ? result : null;

    private static (string? Code, string? Type) ReadError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var error = document.RootElement.TryGetProperty("error", out var element) ? element : default;
            var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var codeElement) ? ReadJsonString(codeElement) : null;
            var type = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("type", out var typeElement) ? ReadJsonString(typeElement) : null;
            return (code, type);
        }
        catch (JsonException) { return (null, null); }
    }

    private static string? ReadJsonString(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static Uri BuildImagesUrl(string baseUrl, string operation)
    {
        var normalized = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com/v1" : baseUrl.TrimEnd('/');
        return new Uri($"{normalized}/images/{operation}", UriKind.Absolute);
    }

    private static string ToProviderSize(string aspect) => aspect switch
    {
        ImageGenerationValues.Portrait => "1024x1536",
        ImageGenerationValues.Landscape => "1536x1024",
        _ => "1024x1024",
    };

    private static string ToProviderQuality(string quality) => quality.Equals(ImageGenerationValues.High, StringComparison.OrdinalIgnoreCase) ? "high" : "medium";
}

public sealed record ImageBinaryInfo(string ContentType, string Format, int? Width, int? Height);

public static class ImageBinaryInspector
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static ImageBinaryInfo? Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 33 && bytes[..8].SequenceEqual(PngSignature) && bytes[12..16].SequenceEqual("IHDR"u8))
        {
            var width = ReadBigEndianInt(bytes[16..20]);
            var height = ReadBigEndianInt(bytes[20..24]);
            return width > 0 && height > 0 ? new ImageBinaryInfo("image/png", "png", width, height) : null;
        }
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return ReadWebp(bytes);
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ReadJpeg(bytes);
        return null;
    }

    private static ImageBinaryInfo? ReadWebp(ReadOnlySpan<byte> bytes)
    {
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..8]);
        if (riffSize < 4 || (ulong)riffSize + 8 > (ulong)bytes.Length)
            return null;
        var riffEnd = (ulong)riffSize + 8;
        var index = 12;
        while ((ulong)index + 8 <= riffEnd)
        {
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(index + 4)..(index + 8)]);
            var dataStart = index + 8;
            var dataEnd = (ulong)dataStart + chunkSize;
            if (dataEnd > riffEnd || dataEnd > (ulong)bytes.Length)
                return null;
            if (bytes[index..(index + 4)].SequenceEqual("VP8X"u8) && chunkSize >= 10)
            {
                var width = 1 + bytes[dataStart + 4] + (bytes[dataStart + 5] << 8) + (bytes[dataStart + 6] << 16);
                var height = 1 + bytes[dataStart + 7] + (bytes[dataStart + 8] << 8) + (bytes[dataStart + 9] << 16);
                return width > 0 && height > 0 ? new ImageBinaryInfo("image/webp", "webp", width, height) : null;
            }
            if (bytes[index..(index + 4)].SequenceEqual("VP8L"u8) && chunkSize >= 5 && bytes[dataStart] == 0x2F)
            {
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(dataStart + 1)..(dataStart + 5)]);
                var width = 1 + (int)(bits & 0x3FFF);
                var height = 1 + (int)((bits >> 14) & 0x3FFF);
                return width > 0 && height > 0 ? new ImageBinaryInfo("image/webp", "webp", width, height) : null;
            }
            if (bytes[index..(index + 4)].SequenceEqual("VP8 "u8) && chunkSize >= 10
                && bytes[(dataStart + 3)..(dataStart + 6)].SequenceEqual(new byte[] { 0x9D, 0x01, 0x2A }))
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(dataStart + 6)..(dataStart + 8)]) & 0x3FFF;
                var height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(dataStart + 8)..(dataStart + 10)]) & 0x3FFF;
                return width > 0 && height > 0 ? new ImageBinaryInfo("image/webp", "webp", width, height) : null;
            }
            var next = dataEnd + (chunkSize & 1);
            if (next > riffEnd || next > (ulong)bytes.Length)
                return null;
            index = (int)next;
        }
        return null;
    }

    private static ImageBinaryInfo? ReadJpeg(ReadOnlySpan<byte> bytes)
    {
        var index = 2;
        while (index + 9 < bytes.Length)
        {
            if (bytes[index] != 0xFF) { index++; continue; }
            var marker = bytes[index + 1];
            index += 2;
            if (marker is 0xD8 or 0xD9 or >= 0xD0 and <= 0xD7) continue;
            if (index + 2 > bytes.Length) break;
            var length = (bytes[index] << 8) + bytes[index + 1];
            if (length < 2 || index + length > bytes.Length) break;
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (index + 7 > bytes.Length) return null;
                return new ImageBinaryInfo("image/jpeg", "jpeg", (bytes[index + 5] << 8) + bytes[index + 6], (bytes[index + 3] << 8) + bytes[index + 4]);
            }
            index += length;
        }
        return null;
    }

    private static int ReadBigEndianInt(ReadOnlySpan<byte> value) => (value[0] << 24) | (value[1] << 16) | (value[2] << 8) | value[3];
}
