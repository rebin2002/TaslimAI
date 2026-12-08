using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;

namespace Taslim.Api.Movies;

/// <summary>
/// Runway Dev adapter. It deliberately exposes only the provider-neutral movie contract;
/// model names, task identifiers, URLs, and provider error bodies stay server-side.
/// </summary>
public sealed class RunwayMovieVideoProvider(
    HttpClient httpClient,
    IOptions<MovieVideoOptions> options,
    ILogger<RunwayMovieVideoProvider> logger,
    IProviderUrlPolicy urlPolicy,
    IOptions<MovieFinalAssemblyOptions>? mediaTools = null) : IMovieVideoProvider
{
    private const string RunwayVersion = "2024-11-06";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };
    private static readonly IReadOnlyCollection<string> Operations =
        [MovieStudioOperations.QuickMovie, MovieStudioOperations.SceneClip];

    private readonly MovieVideoOptions settings = options.Value;

    public string Key => "runway";
    private bool Is480pDraft { get; init; }
    private string Model => Is480pDraft ? "wan3" : settings.Model.Trim();
    private string Resolution => Is480pDraft ? "480p" : "720p";
    public string? SceneClipPricingModelKey => Is480pDraft ? Model : MovieStudioHelpers.Clean(settings.Model);
    public IMovieVideoProvider ForProductionProfile(string? resolution, string? quality) =>
        string.Equals(settings.Model?.Trim(), "gen4.5", StringComparison.OrdinalIgnoreCase)
        && string.Equals(resolution?.Trim(), "480p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(quality?.Trim(), DirectorQualityLevels.Fast, StringComparison.OrdinalIgnoreCase)
            ? new RunwayMovieVideoProvider(httpClient, Options.Create(settings), logger, urlPolicy, mediaTools) { Is480pDraft = true }
            : this;
    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        string aspectRatio) =>
        string.Equals(settings.Model?.Trim(), "gen4.5", StringComparison.OrdinalIgnoreCase)
        && string.Equals(sourceResolution.Trim(), Resolution, StringComparison.OrdinalIgnoreCase)
        && string.Equals(targetResolution.Trim(), Resolution, StringComparison.OrdinalIgnoreCase)
        && string.Equals(qualityTier.Trim(), Is480pDraft ? DirectorQualityLevels.Fast : DirectorQualityLevels.Standard, StringComparison.OrdinalIgnoreCase)
        && string.Equals(processingPath.Trim(), "native", StringComparison.OrdinalIgnoreCase)
        && (string.Equals(aspectRatio.Trim(), "16:9", StringComparison.OrdinalIgnoreCase)
            || string.Equals(aspectRatio.Trim(), "9:16", StringComparison.OrdinalIgnoreCase));
    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        int durationSeconds,
        string aspectRatio) =>
        durationSeconds is >= 2 and <= 10
        && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);
    public bool IsAvailable => settings.Enabled
        && string.Equals(settings.ProviderKey, Key, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(settings.ApiKey)
        && !string.IsNullOrWhiteSpace(settings.Model)
        && TryGetBaseUri(out _);
    public IReadOnlyCollection<string> SupportedOperations => Operations;
    // Mirrors the existing BuildPayload duration gate; no new provider API claim.
    public MovieClipDurationRange? SceneClipDurationRange => new(2, 10);
    // Must remain equal to the BuildPrompt limit below.
    private const int PromptCharacterLimit = 1000;
    public int? SceneClipPromptMaxCharacters => PromptCharacterLimit;
    public bool SupportsProductionShotPrompt => true;
    // BuildPrompt adds five optional field labels (91 characters total) and
    // at most six newlines. Reserve all 97 characters during early admission
    // so a near-limit prompt is rejected before usage can be reserved.
    public int SceneClipPromptFormattingOverheadCharacters => 97;

    // Draft and Standard both generate native footage. Final assembly handles scaling.
    // Approved renders bind a private frame to the quote. Other source-image intents are priced separately.
    public bool SupportsApprovedProductionFrame => true;
    public bool SupportsSceneClipSourceImageCostIntent => false;
    public bool SupportsReferencePackageCostIntent => false;

    public async Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken)
    {
        EnsureAvailable();
        // Reject unsupported priced profiles, frame inputs and durations before
        // resolving any user-supplied image host. This is a local validation only;
        // a rejected request must not trigger DNS resolution or provider traffic.
        var payload = BuildPayload(request, out var endpoint);
        // A reference image is addressed by an object-store URL whose scope is
        // enforced by the shared download policy. A refusal there is an admission
        // decision about this request, so it has to surface as the same
        // established unsupported-request outcome for permanent policy rejection.
        // Temporary resolver failures are not request rejection: preserve their
        // transient provider-unavailable classification and never submit the POST.
        if (Uri.TryCreate(request.SourceImageUri, UriKind.Absolute, out var sourceUri) && sourceUri.Scheme == Uri.UriSchemeHttps)
        {
            try { await urlPolicy.EnsureSafeAsync(sourceUri, cancellationToken); }
            catch (InvalidDataException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (InvalidDataException exception) when (IsTransientReferenceUrlResolutionFailure(exception))
            {
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnavailable, true);
            }
            catch (InvalidDataException)
            {
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
            }
        }
        var response = await SendJsonWithRetryAsync(HttpMethod.Post, endpoint, payload, cancellationToken);
        var task = Deserialize<RunwayTaskResponse>(response) ?? throw Failure();
        if (!Guid.TryParse(task.Id, out _)) throw Failure();
        logger.LogInformation("Runway movie task submitted. Operation={Operation}; DurationSeconds={DurationSeconds}", request.Operation, request.DurationSeconds);
        return new MovieVideoSubmission(task.Id);
    }
    public async Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken)
    {
        EnsureAvailable();
        if (!Guid.TryParse(providerJobId, out _)) throw Failure();
        var response = await SendJsonWithRetryAsync(
            HttpMethod.Get,
            new Uri(GetBaseUri(), $"tasks/{Uri.EscapeDataString(providerJobId)}"),
            null,
            cancellationToken);
        var task = Deserialize<RunwayTaskResponse>(response) ?? throw Failure();
        if (!string.Equals(task.Id, providerJobId, StringComparison.OrdinalIgnoreCase)) throw Failure();

        var status = MapStatus(task);
        return status with
        {
            SafeMetadataJson = BuildSafeMetadata(task, status.Status),
        };
    }

    public async Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken)
    {
        EnsureAvailable();
        if (status.Status != MovieVideoProviderJobStatus.Succeeded) throw Failure();
        var metadata = Deserialize<RunwayOutputMetadata>(status.MetadataJson ?? string.Empty) ?? throw new MovieVideoProviderOutputException();
        if (!Guid.TryParse(providerJobId, out _) || !Guid.TryParse(metadata.TaskId, out _)
            || !string.Equals(providerJobId, metadata.TaskId, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(metadata.OutputUrl)
            || !Uri.TryCreate(metadata.OutputUrl, UriKind.Absolute, out var outputUri)
            || outputUri.Scheme != Uri.UriSchemeHttps)
            throw new MovieVideoProviderOutputException();
        try { await urlPolicy.EnsureSafeAsync(outputUri, cancellationToken); }
        catch (InvalidDataException) { throw new MovieVideoProviderOutputException(); }

        var contentType = NormalizeVideoContentType(metadata.ContentType, outputUri);
        var fileName = NormalizeFileName(metadata.FileName, outputUri);
        var sizeBytes = metadata.SizeBytes.GetValueOrDefault();
        if (sizeBytes <= 0 || !IsVideoContentType(metadata.ContentType))
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, outputUri);
            HttpResponseMessage headResponse;
            try { headResponse = await SendAsync(head, cancellationToken); }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Runway output headers could not be retrieved without exposing provider response details.");
                throw new MovieVideoProviderOutputException();
            }
            using (headResponse)
            {
                if (!headResponse.IsSuccessStatusCode) throw new MovieVideoProviderOutputException();
                sizeBytes = headResponse.Content.Headers.ContentLength.GetValueOrDefault();
                contentType = NormalizeVideoContentType(headResponse.Content.Headers.ContentType?.MediaType, outputUri);
            }
        }
        if (sizeBytes <= 0 || sizeBytes > MaxOutputBytes()) throw new MovieVideoProviderOutputException();

        async Task<Stream> OpenReadAsync(CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, outputUri);
            HttpResponseMessage response;
            try
            {
                response = await SendAsync(request, token);
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Runway output retrieval failed without exposing provider response details.");
                throw Failure();
            }

            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                throw Failure();
            }

            var responseType = response.Content.Headers.ContentType?.MediaType;
            var responseLength = response.Content.Headers.ContentLength;
            if (!IsVideoContentType(responseType) || responseLength is <= 0 || responseLength > MaxOutputBytes() || responseLength != sizeBytes)
            {
                response.Dispose();
                throw new MovieVideoProviderOutputException();
            }

            var stream = await response.Content.ReadAsStreamAsync(token);
            return new ResponseOwnedStream(stream, response);
        }

        var duration = status.DurationSeconds;
        if (duration is null)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.ProviderTimeoutSeconds, 1, 120)));
            try
            {
                await using var media = await OpenReadAsync(budget.Token);
                duration = await MeasureOutputDurationAsync(media, sizeBytes, budget.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new MovieVideoProviderTimeoutException();
            }
        }
        return new MovieVideoProviderOutput(
            contentType,
            fileName,
            sizeBytes,
            OpenReadAsync,
            duration,
            JsonSerializer.Serialize(new
            {
                assetType = AssetTypes.Video,
                contentType,
                durationSeconds = duration,
            }, JsonOptions),
            status.EstimatedCostUsd,
            status.ActualCostUsd,
            status.Currency ?? "USD",
            status.CostBasis ?? UsageCostBasis.Estimated,
            status.SafeMetadataJson,
            Model);
    }

    private async Task<int> MeasureOutputDurationAsync(Stream source, long expectedBytes, CancellationToken token)
    {
        // Runway may return only an output URL. Measure the actual clip before publishing it.
        var path = Path.Combine(Path.GetTempPath(), $"taslim-runway-{Guid.NewGuid():N}.mp4");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read | FileShare.Delete,
            Options = System.IO.FileOptions.Asynchronous | System.IO.FileOptions.DeleteOnClose,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var file = new FileStream(path, options);
        var buffer = new byte[65536];
        long remaining = expectedBytes;
        while (remaining > 0)
        {
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
            if (count == 0) throw new MovieVideoProviderOutputException();
            await file.WriteAsync(buffer.AsMemory(0, count), token);
            remaining -= count;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), token) != 0) throw new MovieVideoProviderOutputException();
        await file.FlushAsync(token);
        try
        {
            var probe = await FfmpegMovieFinalAssemblyExecutor.ProbeVideoSourceAsync(
                mediaTools?.Value.FfprobePath ?? "ffprobe", path, token, movOnly: true);
            if (probe.DurationSeconds > 3600m) throw new MovieVideoProviderOutputException();
            return (int)decimal.Ceiling(probe.DurationSeconds);
        }
        catch (Exception ex) when (ex is MovieFinalAssemblyExecutionException or System.ComponentModel.Win32Exception)
        {
            throw new MovieVideoProviderOutputException();
        }
    }

    public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) =>
        TryCancelConfirmedAsync(providerJobId, cancellationToken);

    public async Task<bool> TryCancelConfirmedAsync(string providerJobId, CancellationToken cancellationToken)
    {
        if (!IsAvailable || !Guid.TryParse(providerJobId, out _)) return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(GetBaseUri(), $"tasks/{Uri.EscapeDataString(providerJobId)}"));
            AddHeaders(request);
            using var response = await SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) return true;
            logger.LogWarning("Runway cancellation returned a non-success status. StatusCode={StatusCode}", (int)response.StatusCode);
        }
        catch (MovieVideoProviderTimeoutException)
        {
            logger.LogWarning("Runway cancellation timed out without exposing provider response details.");
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Runway cancellation failed without exposing provider response details.");
        }
        return false;
    }

    internal async Task<Guid> CreatePrivateVoiceAsync(Guid localId, byte[] audio, CancellationToken token)
    {
        EnsureAvailable();
        var input = new { name = $"Taslim-{localId:N}", from = new { type = "audio", audio = "data:audio/wav;base64," + Convert.ToBase64String(audio) } };
        var body = await SendJsonWithRetryAsync(HttpMethod.Post, new Uri(GetBaseUri(), "voices"), input, token);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("id").GetGuid();
    }

    internal async Task<string?> PrivateVoiceStatusAsync(Guid id, CancellationToken token)
    {
        EnsureAvailable();
        var body = await SendJsonWithRetryAsync(HttpMethod.Get, new Uri(GetBaseUri(), $"voices/{id:D}"), null, token);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("id").GetGuid() == id ? json.RootElement.GetProperty("status").GetString() : null;
    }

    internal async Task<Guid> SubmitSpeechAsync(object payload, CancellationToken token)
    {
        EnsureAvailable();
        var body = await SendJsonWithRetryAsync(HttpMethod.Post, new Uri(GetBaseUri(), "text_to_speech"), payload, token);
        return Guid.TryParse(Deserialize<RunwayTaskResponse>(body)?.Id, out var id) ? id : throw Failure();
    }

    internal async Task<(byte[] Content, string Format, int DurationMs)> ReadSpeechAsync(Guid taskId, MovieVideoProviderStatus status, int maxBytes, CancellationToken token)
    {
        var metadata = Deserialize<RunwayOutputMetadata>(status.MetadataJson ?? string.Empty);
        if (status.Status != MovieVideoProviderJobStatus.Succeeded || !Guid.TryParse(metadata?.TaskId, out var id) || id != taskId
            || !Uri.TryCreate(metadata.OutputUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new MovieDialogueVoiceOutputInvalidException();
        await urlPolicy.EnsureSafeAsync(uri, token);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes)
            throw new MovieDialogueVoiceOutputInvalidException();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var block = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(block, token)) > 0)
        {
            if (buffer.Length + count > maxBytes) throw new MovieDialogueVoiceOutputInvalidException();
            buffer.Write(block, 0, count);
        }
        var content = buffer.ToArray();
        var format = content.AsSpan().StartsWith("RIFF"u8) ? "wav" : "mp3";
        var path = Path.Combine(Path.GetTempPath(), $"taslim-speech-{Guid.NewGuid():N}.{format}");
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read | FileShare.Delete,
            Options = System.IO.FileOptions.Asynchronous | System.IO.FileOptions.DeleteOnClose };
        if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var file = new FileStream(path, fileOptions);
        await file.WriteAsync(content, token);
        await file.FlushAsync(token);
        var probe = await FfmpegMovieFinalAssemblyExecutor.ProbeVideoSourceAsync(mediaTools?.Value.FfprobePath ?? "ffprobe", path, token, audioFormat: format);
        return (content, format, (int)decimal.Ceiling(probe.DurationSeconds * 1000));
    }

    private object BuildPayload(MovieVideoGenerationRequest request, out Uri endpoint)
    {
        if (request.Operation is not (MovieStudioOperations.QuickMovie or MovieStudioOperations.SceneClip))
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieGenerationFailed, false);
        // Quick Movie's image path historically skipped the Scene Clip model gate.
        // Until each configured model has a verified payload/quote contract,
        // reject other models before DNS or a potentially billable POST.
        if (!string.Equals(settings.Model?.Trim(), "gen4.5", StringComparison.OrdinalIgnoreCase)
            || (Is480pDraft && (request.Operation != MovieStudioOperations.SceneClip
                || !MovieClipPricedIntent.HasCompleteSelectedPricingProvider(request))))
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        if (string.Equals(request.Operation, MovieStudioOperations.SceneClip, StringComparison.OrdinalIgnoreCase)
            && MovieClipPricedIntent.IsNonDefaultPricedIntent(request)
            && !MovieClipPricedIntent.HasCompleteSelectedPricingProvider(request))
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        if (string.Equals(request.Operation, MovieStudioOperations.SceneClip, StringComparison.OrdinalIgnoreCase)
            && MovieClipPricedIntent.HasSelectedPricingProvider(request)
            && (!MovieClipPricedIntent.HasCompleteSelectedPricingProvider(request)
                || !MovieClipPricedIntent.HasCompletePricedProfile(request)
                || !string.Equals(request.SelectedProviderKey, Key, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(request.SelectedProviderModelKey?.Trim(), SceneClipPricingModelKey, StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrWhiteSpace(request.MasterResolution)
                || request.UpscalingRequested
                || !SupportsSceneClipCostIntent(
                    request.SourceResolution ?? string.Empty,
                    request.TargetResolution ?? string.Empty,
                    request.QualityTier ?? string.Empty,
                    request.ProcessingPath ?? string.Empty,
                    request.DurationSeconds,
                    request.AspectRatio)))
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        if (!string.IsNullOrWhiteSpace(request.ContinuationProviderJobId))
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        if (!string.IsNullOrWhiteSpace(request.ReferencePackageJson)
            && !SupportsReferencePackageCostIntent)
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        // This adapter currently serializes only SourceImageUri as promptImage.
        // Reject other frame/reference inputs instead of silently discarding
        // direction that may have affected the user's generation decision.
        if (!string.IsNullOrWhiteSpace(request.FirstFrameImageUri)
            || !string.IsNullOrWhiteSpace(request.LastFrameImageUri)
            || request.ReferenceImages is { Count: > 0 })
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        if (request.DurationSeconds is < 2 or > 10)
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        // Defence in depth: other production paths may still queue a priced
        // scene request without legacy QueueClipAsync's admission check.
        // Never submit a provider task for a profile this adapter cannot enact.
        if (request.Operation == MovieStudioOperations.SceneClip
            && (request.UpscalingRequested
                // Each selected production model has one explicitly priced native output;
                // MasterResolution would otherwise be accepted then discarded.
                || !string.IsNullOrWhiteSpace(request.MasterResolution)
                || (MovieClipPricedIntent.HasSelectedPricingProvider(request)
                    && !SupportsSceneClipCostIntent(
                        request.SourceResolution ?? string.Empty,
                        request.TargetResolution ?? string.Empty,
                        request.QualityTier ?? string.Empty,
                        request.ProcessingPath ?? string.Empty,
                        request.AspectRatio))
                || (!string.IsNullOrWhiteSpace(request.SourceImageUri)
                    && !SupportsSceneClipSourceImageCostIntent && request.ApprovedFrameAssetId is null)))
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);

        // Quick Movie also uses this provider's fixed output payload. It cannot
        // honor an independently priced resolution, quality or upscale request;
        // refuse such requests rather than silently discarding their intent.
        if (request.Operation == MovieStudioOperations.QuickMovie
            && (request.UpscalingRequested
                || !string.IsNullOrWhiteSpace(request.SourceResolution)
                || !string.IsNullOrWhiteSpace(request.TargetResolution)
                || !string.IsNullOrWhiteSpace(request.MasterResolution)
                || !string.IsNullOrWhiteSpace(request.QualityTier)
                || !string.IsNullOrWhiteSpace(request.ProcessingPath)))
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);

        var ratio = request.AspectRatio.Trim() switch
        {
            // Wan keyframes inherit their shape from the approved image at the selected resolution.
            "16:9" or "9:16" when Is480pDraft && request.ApprovedFrameAssetId.HasValue => "auto_480p",
            "16:9" => Is480pDraft ? "832:480" : "1280:720",
            "9:16" => Is480pDraft ? "480:832" : "720:1280",
            _ => throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false),
        };
        if (request.ApprovedFrameAssetId.HasValue && (request.Operation != MovieStudioOperations.SceneClip
            || string.IsNullOrWhiteSpace(request.ProductionShotPrompt)
            || request.SourceImageUri?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) != true
            || !MovieClipPricedIntent.HasCompleteSelectedPricingProvider(request)))
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        var prompt = BuildPrompt(request);
        var common = new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["promptText"] = prompt,
            ["ratio"] = ratio,
            ["duration"] = request.DurationSeconds,
        };
        if (Is480pDraft)
            common["audio"] = false;
        else
            common["outputFormat"] = "mp4";

        if (!string.IsNullOrWhiteSpace(request.SourceImageUri))
        {
            if (!IsSafeMediaUri(request.SourceImageUri, "image/"))
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
            common["promptImage"] = request.SourceImageUri.Trim();
            endpoint = new Uri(GetBaseUri(), "image_to_video");
        }
        else
        {
            if (!string.Equals(settings.Model.Trim(), "gen4.5", StringComparison.OrdinalIgnoreCase))
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
            endpoint = new Uri(GetBaseUri(), "text_to_video");
        }

        return common;
    }

    private string BuildPrompt(MovieVideoGenerationRequest request)
    {
        if (request.ProductionShotPrompt is { } prepared)
        {
            if (request.Operation != MovieStudioOperations.SceneClip || string.IsNullOrWhiteSpace(prepared)
                || prepared.Length > PromptCharacterLimit)
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
            return prepared;
        }

        var visualDirection = new List<string>
        {
            request.Description,
            string.IsNullOrWhiteSpace(request.Style) ? null! : $"Visual style: {request.Style}",
            string.IsNullOrWhiteSpace(request.AdditionalInstructions) ? null! : request.AdditionalInstructions,
            string.IsNullOrWhiteSpace(request.ContinuityGuideJson) ? null! : $"Continuity direction: {request.ContinuityGuideJson}",
            string.IsNullOrWhiteSpace(request.CharacterContinuityJson) ? null! : $"Character continuity: {request.CharacterContinuityJson}",
            string.IsNullOrWhiteSpace(request.SceneJson) ? null! : $"Scene direction: {request.SceneJson}",
            string.IsNullOrWhiteSpace(request.ShotJson) ? null! : $"Shot direction: {request.ShotJson}",
        };
        var prompt = string.Join("\n", visualDirection.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()));
        if (prompt.Length < 1) throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        // Silently truncating a paid generation prompt can drop continuity and
        // creative directions while preserving their original priced/idempotent
        // identity. Reject it before resolving image hosts or posting to Runway.
        if (prompt.Length > PromptCharacterLimit)
            throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, false);
        return prompt;
    }

    private MovieVideoProviderStatus MapStatus(RunwayTaskResponse task)
    {
        var normalized = task.Status?.Trim().ToUpperInvariant();
        var providerStatus = normalized switch
        {
            "PENDING" or "THROTTLED" => MovieVideoProviderJobStatus.Queued,
            "RUNNING" => MovieVideoProviderJobStatus.Running,
            "SUCCEEDED" => MovieVideoProviderJobStatus.Succeeded,
            "FAILED" => MovieVideoProviderJobStatus.Failed,
            "CANCELED" or "CANCELLED" or "ABORTED" => MovieVideoProviderJobStatus.Cancelled,
            _ => throw Failure(),
        };
        var output = task.Output?.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var sizeBytes = task.OutputMetadata?.SizeBytes;
        var contentType = task.OutputMetadata?.ContentType;
        var fileName = task.OutputMetadata?.FileName;
        var durationSeconds = task.OutputMetadata?.DurationSeconds;
        var estimatedCostUsd = task.EstimatedCost?.Credits is { } credits
            ? (decimal?)Math.Round(Math.Max(0, credits) * Math.Max(0, settings.CreditUsd), 8, MidpointRounding.AwayFromZero)
            : null;
        var metadata = JsonSerializer.Serialize(new RunwayOutputMetadata(task.Id!, output, contentType, fileName, sizeBytes), JsonOptions);
        return new MovieVideoProviderStatus(
            providerStatus,
            providerStatus == MovieVideoProviderJobStatus.Succeeded ? 100 : providerStatus == MovieVideoProviderJobStatus.Running ? 50 : 0,
            contentType,
            fileName,
            sizeBytes,
            durationSeconds,
            metadata,
            ActualCostUsd: null,
            Currency: "USD",
            CostBasis: UsageCostBasis.Estimated,
            SafeMetadataJson: null,
            EstimatedCostUsd: estimatedCostUsd);
    }

    private string BuildSafeMetadata(RunwayTaskResponse task, MovieVideoProviderJobStatus status)
    {
        return JsonSerializer.Serialize(new
        {
            providerStatus = status.ToString().ToLowerInvariant(),
            estimatedCredits = task.EstimatedCost?.Credits,
            estimatedCostUsd = task.EstimatedCost?.Credits is { } credits ? Math.Round(Math.Max(0, credits) * Math.Max(0, settings.CreditUsd), 8, MidpointRounding.AwayFromZero) : (decimal?)null,
            outputAvailable = task.Output?.Any(value => !string.IsNullOrWhiteSpace(value)) == true,
            unsupportedFeatures = new[] { "continuation" },
        }, JsonOptions);
    }

    private async Task<string> SendJsonWithRetryAsync(HttpMethod method, Uri uri, object? payload, CancellationToken cancellationToken)
    {
        // Generation submission is a billable POST without provider idempotency;
        // only safe polling/retrieval methods may be retried in this adapter.
        var maxRetries = method == HttpMethod.Get || method == HttpMethod.Head
            ? Math.Clamp(settings.MaxTransientRetries, 0, 8)
            : 0;
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            AddHeaders(request);
            if (payload is not null) request.Content = JsonContent.Create(payload, options: JsonOptions);
            HttpResponseMessage response;
            try
            {
                response = await SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException exception) when (attempt < maxRetries)
            {
                logger.LogWarning(exception, "Runway request failed transiently; retrying. Attempt={Attempt}", attempt + 1);
                await RetryDelayAsync(attempt, cancellationToken);
                continue;
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Runway request failed after bounded retries.");
                throw new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnavailable, true);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode) return body;
                if (IsTransient(response.StatusCode) && attempt < maxRetries)
                {
                    logger.LogWarning("Runway request returned a transient status; retrying. StatusCode={StatusCode}; Attempt={Attempt}", (int)response.StatusCode, attempt + 1);
                    await RetryDelayAsync(attempt, cancellationToken);
                    continue;
                }

                logger.LogWarning("Runway request returned a non-success status. StatusCode={StatusCode}", (int)response.StatusCode);
                throw response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                    ? new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnavailable, IsTransient(response.StatusCode))
                    : new MovieVideoProviderException(GenerationJobCodes(), false);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.ProviderTimeoutSeconds, 1, 120)));
        try
        {
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MovieVideoProviderTimeoutException();
        }
    }

    private void AddHeaders(HttpRequestMessage request)
    {
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
        request.Headers.TryAddWithoutValidation("X-Runway-Version", RunwayVersion);
    }

    private async Task RetryDelayAsync(int attempt, CancellationToken cancellationToken)
    {
        var seconds = Math.Min(Math.Max(1, settings.RetryMaxDelaySeconds), Math.Max(1, settings.RetryBaseDelaySeconds) * Math.Pow(2, attempt));
        await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
    }

    private void EnsureAvailable()
    {
        if (!IsAvailable) throw new MovieProviderUnavailableException();
    }

    private Uri GetBaseUri()
    {
        if (!TryGetBaseUri(out var uri)) throw new MovieProviderUnavailableException();
        return uri;
    }

    private bool TryGetBaseUri(out Uri uri)
    {
        var configured = string.IsNullOrWhiteSpace(settings.ApiBaseUrl) ? "https://api.dev.runwayml.com/v1/" : settings.ApiBaseUrl.TrimEnd('/') + "/";
        if (Uri.TryCreate(configured, UriKind.Absolute, out uri!) && uri.Scheme == Uri.UriSchemeHttps) return true;
        uri = null!;
        return false;
    }

    private long MaxOutputBytes() => Math.Min(2L * 1024 * 1024 * 1024, Math.Max(1, settings.MaxOutputBytes));

    private static T? Deserialize<T>(string body)
    {
        try { return JsonSerializer.Deserialize<T>(body, JsonOptions); }
        catch (JsonException) { throw Failure(); }
    }

    private static bool IsTransientReferenceUrlResolutionFailure(InvalidDataException exception) =>
        exception.InnerException is SocketException socketException
        && socketException.SocketErrorCode is SocketError.TryAgain or SocketError.TimedOut;

    private static MovieVideoProviderException Failure() => new(GenerationJobErrorCodes.MovieGenerationFailed, false);
    private static string GenerationJobCodes() => GenerationJobErrorCodes.MovieGenerationFailed;
    private static bool IsTransient(HttpStatusCode statusCode) => statusCode == HttpStatusCode.RequestTimeout || statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;
    private static bool IsVideoContentType(string? value) => !string.IsNullOrWhiteSpace(value) && value.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeVideoContentType(string? contentType, Uri outputUri) =>
        IsVideoContentType(contentType) ? contentType!.Trim().ToLowerInvariant() : GuessContentType(outputUri);

    private static string GuessContentType(Uri uri) =>
        Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".mp4" => "video/mp4",
            ".mov" => "video/quicktime",
            _ => throw new MovieVideoProviderOutputException(),
        };

    private static string NormalizeFileName(string? fileName, Uri outputUri)
    {
        var value = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(outputUri.AbsolutePath) : fileName;
        value = FileValidationName(value);
        return string.IsNullOrWhiteSpace(value) ? "movie-clip.mp4" : value;
    }

    private static string FileValidationName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var name = Path.GetFileName(value.Trim());
        return name.Length > 255 ? name[..255] : name;
    }

    private static bool IsSafeMediaUri(string value, string dataPrefix)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith("data:" + dataPrefix, StringComparison.OrdinalIgnoreCase)) return trimmed.Length <= 5 * 1024 * 1024;
        if (trimmed.StartsWith("runway://", StringComparison.OrdinalIgnoreCase)) return trimmed.Length <= 5_000;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && trimmed.Length <= 2_048;
    }

    private sealed record RunwayTaskResponse(
        string? Id,
        string? Status,
        string[]? Output,
        RunwayCost? EstimatedCost,
        RunwayOutputMetadata? OutputMetadata,
        string? FailureCode,
        string? FailureReason);
    private sealed record RunwayCost(decimal Credits);
    private sealed record RunwayOutputMetadata(string? TaskId = null, string? OutputUrl = null, string? ContentType = null, string? FileName = null, long? SizeBytes = null, int? DurationSeconds = null);

    private sealed class ResponseOwnedStream(Stream inner, IDisposable response) : Stream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); response.Dispose(); }
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); response.Dispose(); GC.SuppressFinalize(this); }
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
