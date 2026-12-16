using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Images;
using Taslim.Api.Generation;

namespace Taslim.Api.Movies;

// Opt-in, first-frame-only adapter. An eligible asset and price still require the
// production workflow's original approval, durable submit marker and receipt checks.
public sealed class SeedanceMovieVideoProvider(HttpClient http, IConfiguration config,
    IOptions<MovieVideoOptions> options, IProviderUrlPolicy downloads) : IMovieVideoProvider
{
    public const string Model = "dreamina-seedance-2-5-260628";
    private const string Tasks = "https://ark.ap-southeast.bytepluses.com/api/v3/contents/generations/tasks";
    private readonly string? token = config["ProviderRouting:Seedance:ApiKey"];
    private readonly bool enabled = config.GetValue<bool>("ProviderRouting:Seedance:Enabled");
    public string Key => "byteplus";
    public string SceneClipPricingModelKey => Model;
    public bool IsAvailable => options.Value.Enabled && enabled && !string.IsNullOrWhiteSpace(token);
    public IReadOnlyCollection<string> SupportedOperations => [MovieStudioOperations.SceneClip];
    public MovieClipDurationRange SceneClipDurationRange => new(4,10);
    public int? SceneClipPromptMaxCharacters => 1000;
    public bool SupportsProductionShotPrompt => true;
    public bool SupportsApprovedProductionFrame => true;
    public bool SupportsSceneClipCostIntent(string source, string target, string quality, string path, string ratio) =>
        source == "720p" && target == "720p" && string.Equals(quality, DirectorQualityLevels.Standard, StringComparison.OrdinalIgnoreCase)
        && string.Equals(path, "native", StringComparison.OrdinalIgnoreCase) && ratio is "16:9" or "9:16";
    public bool SupportsSceneClipCostIntent(string source, string target, string quality, string path, int seconds, string ratio) =>
        SceneClipDurationRange.Supports(seconds) && SupportsSceneClipCostIntent(source,target,quality,path,ratio);

    private static bool MatchesFrame(string? uri, string ratio)
    {
        if (uri == null || uri.Length > 5 * 1024 * 1024 || !uri.StartsWith("data:image/", StringComparison.Ordinal)) return false;
        var offset = uri.IndexOf(";base64,", StringComparison.Ordinal);
        if (offset is < 11 or > 16) return false;
        try
        {
            var info = ImageBinaryInspector.Read(Convert.FromBase64String(uri[(offset + 8)..]));
            if (info?.Width is not int w || info.Height is not int h || info.ContentType != uri[5..offset]) return false;
            return ratio == "16:9" ? (long)w * 9 == (long)h * 16 : (long)w * 16 == (long)h * 9;
        }
        catch (FormatException) { return false; }
    }

    public async Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken ct)
    {
        if (!IsAvailable || request.SelectedProviderKey != Key || request.SelectedProviderModelKey != Model
            || request.Operation != MovieStudioOperations.SceneClip || !request.MovieShotId.HasValue
            || !request.ApprovedFrameAssetId.HasValue || request.ExpectedPriceIntent is not { } price
            || string.IsNullOrWhiteSpace(request.QuoteFingerprint) || request.UpscalingRequested || price.UpscalingRequested
            || request.ContinuationProviderJobId != null || request.ReferenceImages?.Count > 0
            || request.FirstFrameImageUri != null || request.LastFrameImageUri != null
            || string.IsNullOrWhiteSpace(request.ProductionShotPrompt) || request.ProductionShotPrompt.Length > 1000
            || request.ProductionShotPrompt.Contains("--",StringComparison.Ordinal)
            || request.DurationSeconds != price.DurationSeconds || request.SourceResolution != price.SourceResolution
            || request.TargetResolution != price.TargetResolution || request.QualityTier != price.QualityTier
            || request.ProcessingPath != price.ProcessingPath
            || !SupportsSceneClipCostIntent(price.SourceResolution,price.TargetResolution,price.QualityTier,
                price.ProcessingPath,request.DurationSeconds,request.AspectRatio)
            || !MatchesFrame(request.SourceImageUri, request.AspectRatio))
            throw MovieApprovedRenderFrame.Missing();

        using var msg = new HttpRequestMessage(HttpMethod.Post, Tasks) { Content = JsonContent.Create(new
        {
            model = Model, duration = request.DurationSeconds, resolution = "720p", ratio = "adaptive", generate_audio = false,
            content = new object[] {
                new { type = "text", text = request.ProductionShotPrompt },
                new { type = "image_url", image_url = new { url = request.SourceImageUri }, role = "first_frame" }
            }
        }) };
        using var body = await SendAsync(msg,ct);
        var id = Field(body.RootElement, "id");
        if (!ValidId(id)) throw Failure();
        return new(id!);
    }

    private static string? Field(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name,out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 200 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static MovieVideoProviderException Failure(bool transient = false) =>
        new(GenerationJobErrorCodes.MovieGenerationFailed, transient);

    private async Task<JsonDocument> SendAsync(HttpRequestMessage msg, CancellationToken ct)
    {
        if (!IsAvailable) throw Failure();
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw Failure(msg.Method == HttpMethod.Get && (int)response.StatusCode is 429 or >= 500);
            await response.Content.LoadIntoBufferAsync(256 * 1024).WaitAsync(ct);
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Failure(msg.Method == HttpMethod.Get); }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException)
        { throw Failure(msg.Method == HttpMethod.Get); }
    }

    public async Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken ct)
    {
        if (!ValidId(providerJobId)) throw Failure();
        using var msg = new HttpRequestMessage(HttpMethod.Get, Tasks + "/" + providerJobId);
        using var body = await SendAsync(msg, ct);
        var data = body.RootElement;
        if (Field(data,"id") != providerJobId || (Field(data,"model") is { } model && model != Model)) throw Failure();
        switch (Field(data,"status"))
        {
            case "queued": return new(MovieVideoProviderJobStatus.Queued,10);
            case "running": return new(MovieVideoProviderJobStatus.Running,45);
            case "cancelled": return new(MovieVideoProviderJobStatus.Cancelled,0);
            case "failed": case "expired": return new(MovieVideoProviderJobStatus.Failed,0);
            case "succeeded":
                if (!data.TryGetProperty("content", out var content) || Field(content,"video_url") is not { } url
                    || !data.TryGetProperty("duration",out var duration) || duration.ValueKind != JsonValueKind.Number
                    || !duration.TryGetInt32(out var seconds) || !SceneClipDurationRange.Supports(seconds)
                    || Field(data,"resolution") != "720p") throw new MovieVideoProviderOutputException();
                // Transient retrieval metadata is never passed into output/usage metadata.
                return new(MovieVideoProviderJobStatus.Succeeded,95,DurationSeconds:seconds,
                    MetadataJson: JsonSerializer.Serialize(new { id = providerJobId, url }));
            default: throw Failure();
        }
    }

    public async Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken ct)
    {
        if (!IsAvailable || !ValidId(providerJobId) || status.Status != MovieVideoProviderJobStatus.Succeeded ||
            status.MetadataJson == null) throw new MovieVideoProviderOutputException();
        try
        {
            using var metadata = JsonDocument.Parse(status.MetadataJson);
            if (Field(metadata.RootElement,"id") != providerJobId ||
                !Uri.TryCreate(Field(metadata.RootElement,"url"),UriKind.Absolute,out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)) throw new MovieVideoProviderOutputException();
            await downloads.EnsureSafeAsync(uri, ct);
            // The artifact request has no credentials, no automatic redirects and a bounded body.
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            var limit = Math.Clamp(options.Value.MaxOutputBytes,1,128L * 1024 * 1024);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "video/mp4"
                || response.Content.Headers.ContentLength > limit) throw new MovieVideoProviderOutputException();
            await response.Content.LoadIntoBufferAsync(limit).WaitAsync(ct);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length < 12 || !bytes.AsSpan(4,4).SequenceEqual("ftyp"u8)) throw new MovieVideoProviderOutputException();
            return new("video/mp4","scene.mp4",bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes,false)),
                status.DurationSeconds,null,null,null,null,null,null,Model);
        }
        catch (Exception error) when (error is JsonException or HttpRequestException or IOException)
        { throw new MovieVideoProviderOutputException(); }
    }

    // Never assert that the supplier cancelled a submitted operation without evidence.
    public Task CancelAsync(string providerJobId, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> TryCancelConfirmedAsync(string providerJobId, CancellationToken ct) => Task.FromResult(false);
}
