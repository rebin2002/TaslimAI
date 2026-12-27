using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class RunwayMovieVideoProviderTests
{
    [Theory]
    [InlineData(HttpStatusCode.NoContent, true)]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task Cancellation_acknowledges_only_success_or_an_absent_original_task(HttpStatusCode status, bool confirmed)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(status));
        var options = EnabledOptions();
        var provider = CreateProvider(handler, options);
        Assert.Equal(confirmed, await provider.TryCancelConfirmedAsync(TaskId.ToString(), CancellationToken.None));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.EndsWith($"/tasks/{TaskId}", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(options.ApiKey, request.Headers.Authorization?.Parameter);
        Assert.True(request.Headers.Contains("X-Runway-Version"));
    }

    [Fact]
    public async Task Cancellation_remains_unconfirmed_on_transport_failure_timeout_or_invalid_configuration()
    {
        var disconnected = new RecordingHandler(_ => throw new HttpRequestException("Synthetic transport failure"));
        var options = EnabledOptions();
        var provider = CreateProvider(disconnected, options);
        Assert.False(await provider.TryCancelConfirmedAsync(TaskId.ToString(), CancellationToken.None));
        Assert.False(await provider.TryCancelConfirmedAsync("../invalid", CancellationToken.None));
        options.Enabled = false;
        Assert.False(await provider.TryCancelConfirmedAsync(TaskId.ToString(), CancellationToken.None));
        Assert.Single(disconnected.Requests);
        var timeout = CreateProvider(new RecordingHandler(_ => throw new OperationCanceledException()), EnabledOptions());
        Assert.False(await timeout.TryCancelConfirmedAsync(TaskId.ToString(), CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timeout.TryCancelConfirmedAsync(TaskId.ToString(), cancelled.Token));
    }

    private static readonly Guid TaskId = Guid.Parse("8d2d2e6e-88c7-4c47-a6ab-7c6ce6e1a6a4");


    [Theory]
    [InlineData("source-resolution")]
    [InlineData("target-resolution")]
    [InlineData("master-resolution")]
    [InlineData("quality")]
    [InlineData("processing")]
    [InlineData("upscaling")]
    public async Task Quick_movie_rejects_unmapped_paid_execution_intent_before_provider_or_dns(string option)
    {
        // Quick Movie uses the same fixed-ratio Runway payload, not a hidden
        // quality, resolution or upscaling executor. HTTP transport stays fake.
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request allowed."));
        var urlPolicy = new CountingProviderUrlPolicy();
        var provider = CreateProvider(handler, EnabledOptions(), urlPolicy);
        var baseline = Request(sourceImageUri: "https://assets.example.test/frame.png") with
        {
            Operation = MovieStudioOperations.QuickMovie,
            SourceResolution = null,
            TargetResolution = null,
            QualityTier = null,
            ProcessingPath = null,
        };
        var request = option switch
        {
            "source-resolution" => baseline with { SourceResolution = "1080p" },
            "target-resolution" => baseline with { TargetResolution = "1080p" },
            "master-resolution" => baseline with { MasterResolution = "1080p" },
            "quality" => baseline with { QualityTier = "Cinematic" },
            "processing" => baseline with { ProcessingPath = "upscale" },
            _ => baseline with { UpscalingRequested = true },
        };

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() =>
            provider.SubmitAsync(request, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.Equal(0, urlPolicy.Calls);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("seedance2_5")]
    [InlineData("kling_4")]
    [InlineData("unverified-model")]
    public async Task Quick_movie_image_request_rejects_unadmitted_model_before_dns_or_provider_http(string modelKey)
    {
        // Quick Movie uses an image-to-video endpoint with a fixed Gen-4.5
        // contract. A newly configured model must not bypass Scene Clip's
        // provider-model admission simply because an image was provided.
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request allowed."));
        var urlPolicy = new CountingProviderUrlPolicy();
        var options = EnabledOptions();
        options.Model = modelKey;
        var provider = CreateProvider(handler, options, urlPolicy);
        var request = Request(sourceImageUri: "https://assets.example.test/frame.png") with
        {
            Operation = MovieStudioOperations.QuickMovie,
            SourceResolution = null,
            TargetResolution = null,
            QualityTier = null,
            ProcessingPath = null,
        };

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() =>
            provider.SubmitAsync(request, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.Equal(0, urlPolicy.Calls);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Unpriced_quick_movie_preserves_supported_short_video_submission()
    {
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new { id = TaskId })));
        var provider = CreateProvider(handler, EnabledOptions());
        var request = Request() with
        {
            Operation = MovieStudioOperations.QuickMovie,
            SourceResolution = null,
            TargetResolution = null,
            QualityTier = null,
            ProcessingPath = null,
        };

        var submitted = await provider.SubmitAsync(request, CancellationToken.None);

        Assert.Equal(TaskId.ToString(), submitted.ProviderJobId);
        Assert.EndsWith("/text_to_video", Assert.Single(handler.Requests).RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Disabled_configuration_never_calls_Runway_and_is_unavailable()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("should not call"));
        var provider = CreateProvider(handler, new MovieVideoOptions { Enabled = false, ProviderKey = "runway", ApiKey = "secret" });

        Assert.False(provider.IsAvailable);
        await Assert.ThrowsAsync<MovieProviderUnavailableException>(() => provider.SubmitAsync(Request(), CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("unverified-model")]
    [InlineData("seedance2_5")]
    [InlineData("kling_4")]
    public async Task Unverified_Runway_model_fails_priced_scene_clip_admission_before_network_access(string modelKey)
    {
        // The production queue does not promise a source image. The adapter
        // only supports its current text-only payload for the verified model.
        // Reject a different configured model before booking a priced job.
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is allowed."));
        var urlPolicy = new CountingProviderUrlPolicy();
        var options = EnabledOptions();
        options.Model = modelKey;
        var provider = CreateProvider(handler, options, urlPolicy);

        Assert.True(provider.IsAvailable);
        Assert.Equal(modelKey, provider.SceneClipPricingModelKey);
        Assert.False(provider.SupportsSceneClipCostIntent("720p", "720p", "Standard", "native", "16:9"));

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() =>
            provider.SubmitAsync(Request(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.Equal(0, urlPolicy.Calls);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Whitespace_padded_verified_model_preserves_priced_admission_at_text_submission()
    {
        // The declared capability trims the configured model. Submission must
        // use the same normalized model or a priced clip can fail after queueing.
        // This uses a fake HTTP handler: no paid provider request is sent.
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new { id = TaskId })));
        var options = EnabledOptions();
        options.Model = " gen4.5 ";
        var provider = CreateProvider(handler, options);

        Assert.True(provider.IsAvailable);
        Assert.True(provider.SupportsSceneClipCostIntent("720p", "720p", "Standard", "native", "16:9"));

        var submission = await provider.SubmitAsync(BoundSceneClipRequest(), CancellationToken.None);

        Assert.Equal(TaskId.ToString(), submission.ProviderJobId);
        var outbound = Assert.Single(handler.Requests);
        Assert.EndsWith("/text_to_video", outbound.RequestUri!.AbsoluteUri);
        using var payload = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal("gen4.5", payload.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task Retrieved_output_uses_the_same_normalized_model_key_as_priced_submission()
    {
        // Retrieval metadata feeds usage attribution. Keep it identical to the
        // trimmed model key used by the quote and actual outbound payload.
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is allowed."));
        var options = EnabledOptions();
        options.Model = " gen4.5 ";
        var provider = CreateProvider(handler, options);
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            "video/mp4",
            "clip.mp4",
            4,
            5,
            $"{{\"taskId\":\"{TaskId}\",\"outputUrl\":\"https://cdn.example.test/clip.mp4\",\"contentType\":\"video/mp4\",\"fileName\":\"clip.mp4\",\"sizeBytes\":4}}",
            EstimatedCostUsd: 0.01m);

        var output = await provider.RetrieveAsync(TaskId.ToString(), status, CancellationToken.None);

        Assert.Equal("gen4.5", provider.SceneClipPricingModelKey);
        Assert.Equal("gen4.5", output.ProviderModelKey);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(1, "720p", "720p", "Standard", "native", "16:9", "MOVIE_CLIP_DURATION_UNSUPPORTED")]
    [InlineData(11, "720p", "720p", "Standard", "native", "16:9", "MOVIE_CLIP_DURATION_UNSUPPORTED")]
    [InlineData(7200, "720p", "720p", "Standard", "native", "16:9", "MOVIE_CLIP_DURATION_UNSUPPORTED")]
    [InlineData(5, "1080p", "720p", "Standard", "native", "16:9", "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED")]
    [InlineData(5, "720p", "1080p", "Standard", "native", "16:9", "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED")]
    [InlineData(5, "720p", "720p", "Cinematic", "native", "16:9", "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED")]
    [InlineData(5, "720p", "720p", "Standard", "upscale", "16:9", "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED")]
    [InlineData(5, "720p", "720p", "Standard", "native", "4:5", "MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED")]
    public void Approved_production_admission_rejects_unexecutable_Runway_clips_before_provider_access(
        int durationSeconds, string sourceResolution, string targetResolution,
        string qualityTier, string processingPath, string aspectRatio, string rejectionCode)
    {
        // Check the actual adapter, not a permissive fake capability flag.
        // This shared decision is suitable for both read-only production preflight
        // and queue admission, with no network or usage side effects.
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is permitted."));
        var provider = CreateProvider(handler, EnabledOptions());

        var rejection = MovieProductionGenerationOrchestrator.EvaluateProductionClipAdmission(
            provider, durationSeconds, sourceResolution, targetResolution,
            qualityTier, processingPath, aspectRatio);

        Assert.NotNull(rejection);
        Assert.Equal(rejectionCode, rejection.Code);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(2, "16:9", "1280:720")]
    [InlineData(5, "16:9", "1280:720")]
    [InlineData(10, "9:16", "720:1280")]
    public async Task Approved_production_admission_matches_verified_Runway_payload_at_supported_boundaries(
        int durationSeconds, string aspectRatio, string expectedRatio)
    {
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new { id = TaskId })));
        var provider = CreateProvider(handler, EnabledOptions());

        var rejection = MovieProductionGenerationOrchestrator.EvaluateProductionClipAdmission(
            provider, durationSeconds, "720p", "720p", "Standard", "native", aspectRatio);

        Assert.Null(rejection);
        Assert.Equal("gen4.5", provider.SceneClipPricingModelKey);
        // Fake HTTP only: accepted admission must serialize the same duration,
        // aspect and fixed 720p output that was admitted and priced.
        await provider.SubmitAsync(BoundSceneClipRequest(durationSeconds: durationSeconds, aspectRatio: aspectRatio), CancellationToken.None);
        Assert.EndsWith("/text_to_video", Assert.Single(handler.Requests).RequestUri!.AbsoluteUri);
        using var payload = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal(durationSeconds, payload.RootElement.GetProperty("duration").GetInt32());
        Assert.Equal(expectedRatio, payload.RootElement.GetProperty("ratio").GetString());
        Assert.Equal("gen4.5", payload.RootElement.GetProperty("model").GetString());
        Assert.False(payload.RootElement.TryGetProperty("resolution", out _));
        Assert.False(payload.RootElement.TryGetProperty("quality", out _));
    }

    [Theory]
    [InlineData("unverified-model")]
    [InlineData("seedance2_5")]
    [InlineData("kling_4")]
    public void Approved_production_admission_rejects_unverified_Runway_model(string modelKey)
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is permitted."));
        var options = EnabledOptions();
        options.Model = modelKey;
        var provider = CreateProvider(handler, options);

        var rejection = MovieProductionGenerationOrchestrator.EvaluateProductionClipAdmission(
            provider, 5, "720p", "720p", "Standard", "native", "16:9");

        Assert.NotNull(rejection);
        Assert.Equal("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED", rejection.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Submission_maps_prompt_duration_ratio_and_reference_image_without_leaking_secrets()
    {
        var handler = new RecordingHandler(_ => JsonResponse($"{{\"id\":\"{TaskId}\",\"estimatedCost\":{{\"credits\":60}}}}"));
        var provider = CreateProvider(handler, EnabledOptions());
        var requestInput = Request(sourceImageUri: "https://assets.example.test/frame.png") with
        {
            Operation = MovieStudioOperations.QuickMovie,
            SourceResolution = null,
            TargetResolution = null,
            QualityTier = null,
            ProcessingPath = null,
        };

        var submission = await provider.SubmitAsync(requestInput, CancellationToken.None);

        Assert.Equal(TaskId.ToString(), submission.ProviderJobId);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith("/image_to_video", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("synthetic-runway-token", request.Headers.Authorization.Parameter);
        Assert.Equal("2024-11-06", request.Headers.GetValues("X-Runway-Version").Single());
        var payload = JsonDocument.Parse(handler.RequestBodies.Single());
        Assert.Equal("gen4.5", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal("1280:720", payload.RootElement.GetProperty("ratio").GetString());
        Assert.Equal(5, payload.RootElement.GetProperty("duration").GetInt32());
        Assert.Equal("https://assets.example.test/frame.png", payload.RootElement.GetProperty("promptImage").GetString());
        Assert.DoesNotContain("synthetic-runway-token", payload.RootElement.GetProperty("promptText").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quick_movie_image_to_video_payload_maps_prompt_duration_ratio_and_image_without_leaking_secrets()
    {
        var handler = new RecordingHandler(_ => JsonResponse($"{{\"id\":\"{TaskId}\",\"estimatedCost\":{{\"credits\":60}}}}"));
        var provider = CreateProvider(handler, EnabledOptions());

        var imageRequest = Request(sourceImageUri: "https://assets.example.test/frame.png") with
        {
            Operation = MovieStudioOperations.QuickMovie,
            SourceResolution = null,
            TargetResolution = null,
            QualityTier = null,
            ProcessingPath = null,
        };
        var submission = await provider.SubmitAsync(imageRequest, CancellationToken.None);

        Assert.Equal(TaskId.ToString(), submission.ProviderJobId);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith("/image_to_video", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("synthetic-runway-token", request.Headers.Authorization.Parameter);
        Assert.Equal("2024-11-06", request.Headers.GetValues("X-Runway-Version").Single());
        var payload = JsonDocument.Parse(handler.RequestBodies.Single());
        Assert.Equal("gen4.5", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal("1280:720", payload.RootElement.GetProperty("ratio").GetString());
        Assert.Equal(5, payload.RootElement.GetProperty("duration").GetInt32());
        Assert.Equal("https://assets.example.test/frame.png", payload.RootElement.GetProperty("promptImage").GetString());
        Assert.DoesNotContain("synthetic-runway-token", payload.RootElement.GetProperty("promptText").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scene_clip_source_image_rejects_before_image_host_lookup_or_provider_submission()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is allowed."));
        var urlPolicy = new CountingProviderUrlPolicy();
        var provider = CreateProvider(handler, EnabledOptions(), urlPolicy);

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(
            BoundSceneClipRequest(sourceImageUri: "https://assets.example.test/frame.png"), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.False(provider.SupportsSceneClipSourceImageCostIntent);
        Assert.Equal(0, urlPolicy.Calls);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Scene_clip_reference_package_rejects_before_provider_submission()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is allowed."));
        var urlPolicy = new CountingProviderUrlPolicy();
        var provider = CreateProvider(handler, EnabledOptions(), urlPolicy);

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(
            Request() with { ReferencePackageJson = "{\"schemaVersion\":1}" }, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.False(provider.SupportsReferencePackageCostIntent);
        Assert.Equal(0, urlPolicy.Calls);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Approved_character_continuity_is_sent_with_movie_guide_in_prompt()
    {
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new { id = TaskId })));
        var provider = CreateProvider(handler, EnabledOptions());
        var characterContext = JsonSerializer.Serialize(new
        {
            name = "Liora",
            wardrobe = "blue coat",
            lockedExpression = "calm",
        });

        await provider.SubmitAsync(Request() with
        {
            CharacterContinuityJson = characterContext,
        }, CancellationToken.None);

        using var payload = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var prompt = payload.RootElement.GetProperty("promptText").GetString();
        Assert.NotNull(prompt);
        Assert.Contains("Continuity direction: Visual language: natural light", prompt, StringComparison.Ordinal);
        Assert.Contains("Character continuity: ", prompt, StringComparison.Ordinal);
        Assert.Contains(characterContext, prompt, StringComparison.Ordinal);
        Assert.Contains("Liora", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1080p", "720p", "Standard", "native")]
    [InlineData("720p", "1080p", "Standard", "native")]
    [InlineData("720p", "720p", "Cinematic", "native")]
    [InlineData("720p", "720p", "Standard", "upscale")]
    public async Task Unsupported_scene_clip_execution_profile_never_submits_a_billable_provider_request(
        string sourceResolution, string targetResolution, string qualityTier, string processingPath)
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is allowed."));
        var urlPolicy = new CountingProviderUrlPolicy();
        var provider = CreateProvider(handler, EnabledOptions(), urlPolicy);

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(
            Request(sourceResolution: sourceResolution, targetResolution: targetResolution,
                qualityTier: qualityTier, processingPath: processingPath), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.Equal(0, urlPolicy.Calls);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("720p")]
    [InlineData("1080p")]
    public async Task Unsupported_master_resolution_is_rejected_before_Runway_network_access(string masterResolution)
    {
        // The scene-clip payload cannot enact a separate mastering step, even
        // when its fixed 720p output otherwise matches the priced clip profile.
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request allowed."));
        var urlPolicy = new CountingProviderUrlPolicy();
        var provider = CreateProvider(handler, EnabledOptions(), urlPolicy);

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(
            Request() with
            {
                MasterResolution = masterResolution,
            }, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.Equal(0, urlPolicy.Calls);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("16:9", "832:480")]
    [InlineData("9:16", "480:832")]
    public async Task Production_draft_submits_the_quoted_native_480p_model(string aspect, string ratio)
    {
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new { id = TaskId })));
        var standard = CreateProvider(handler, EnabledOptions());
        var draft = standard.ForProductionProfile("480p", "Fast");
        Assert.Equal("wan3", draft.SceneClipPricingModelKey);
        Assert.Equal("gen4.5", standard.SceneClipPricingModelKey);
        Assert.True(draft.SupportsSceneClipCostIntent("480p", "480p", "Fast", "native", 4, aspect));
        Assert.False(standard.SupportsSceneClipCostIntent("480p", "480p", "Fast", "native", 4, aspect));

        var request = BoundSceneClipRequest(durationSeconds: 4, aspectRatio: aspect) with
        {
            SourceResolution = "480p", TargetResolution = "480p", QualityTier = "Fast",
            SelectedProviderModelKey = "wan3"
        };
        await Assert.ThrowsAsync<MovieVideoProviderException>(() =>
            draft.SubmitAsync(request with { SelectedProviderModelKey = "gen4.5" }, CancellationToken.None));
        Assert.Empty(handler.Requests);
        await draft.SubmitAsync(request, CancellationToken.None);
        using var payload = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal("wan3", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal(ratio, payload.RootElement.GetProperty("ratio").GetString());
        Assert.Equal(4, payload.RootElement.GetProperty("duration").GetInt32());
        Assert.False(payload.RootElement.GetProperty("audio").GetBoolean());
        Assert.False(payload.RootElement.TryGetProperty("outputFormat", out _));
    }

    [Theory]
    [InlineData("480p", "Fast", "wan3", "16:9", "auto_480p")]
    [InlineData("480p", "Fast", "wan3", "9:16", "auto_480p")]
    [InlineData("720p", "Standard", "gen4.5", "16:9", "1280:720")]
    [InlineData("720p", "Standard", "gen4.5", "9:16", "720:1280")]
    public async Task Production_frame_is_sent_as_first_image_with_only_this_shots_directions(
        string resolution, string tier, string model, string aspect, string expectedRatio)
    {
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new { id = TaskId })));
        var provider = CreateProvider(handler, EnabledOptions()).ForProductionProfile(resolution, tier);
        const string frame = "data:image/png;base64,iVBORw0KGgo=";
        var shot = new MovieShot { Description = "A child places the fourth plate.", CameraAndFraming = "Locked overhead.", CameraMotion = "Keep the camera still.",
            Scene = new MovieScene { Summary = "Next comes a refrigerator.", MovieProject = new MovieProject { AdditionalInstructions = "Finish with the GREEN end card." } } };
        var laterCharacter = new MovieCharacterContinuityCharacterDto(Guid.NewGuid(), "Grandmother", null, "Arrives in the final scene",
            "silver hair", null, null, null, null, null, null, [], null, [], []);
        var snapshot = new MovieCharacterContinuitySnapshotDto(null, Guid.NewGuid(), null, null, null, "hash", "{}", [laterCharacter], [], DateTime.UtcNow);
        var prompt = MovieProductionPrompt.Prepare(provider, shot, "Whole film", 30, snapshot);
        var request = BoundSceneClipRequest(durationSeconds: 4, aspectRatio: aspect, sourceImageUri: frame) with
        {
            SelectedProviderModelKey = model, SourceResolution = resolution, TargetResolution = resolution, QualityTier = tier,
            ApprovedFrameAssetId = Guid.NewGuid(), ProductionShotPrompt = prompt.Text,
        };
        await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(request with { SourceImageUri = null }, CancellationToken.None));
        await provider.SubmitAsync(request, CancellationToken.None);
        Assert.EndsWith("/image_to_video", Assert.Single(handler.Requests).RequestUri!.AbsoluteUri);
        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal(frame, body.RootElement.GetProperty("promptImage").GetString());
        Assert.Equal(expectedRatio, body.RootElement.GetProperty("ratio").GetString());
        var sent = body.RootElement.GetProperty("promptText").GetString()!;
        Assert.Contains(shot.Description, sent);
        Assert.Contains("Locked overhead.", sent);
        Assert.Contains("Keep the camera still.", sent);
        shot.CameraMotion = new string('z', provider.SceneClipPromptMaxCharacters!.Value);
        Assert.False(MovieProductionPrompt.Prepare(provider, shot, "Whole film", 30, snapshot).Fits);
        Assert.DoesNotContain("Grandmother", sent);
        Assert.DoesNotContain("refrigerator", sent);
        Assert.DoesNotContain("end card", sent);
    }

    [Fact]
    public async Task Approved_production_uses_the_same_compact_prompt_in_preview_queue_and_Runway_payload()
    {
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new { id = TaskId })));
        var provider = CreateProvider(handler, EnabledOptions());
        const string action = "The painter opens a sketchbook. Hold on the blue binding.";
        var movie = new MovieProject { Title = "Studio study", AdditionalInstructions = new string('a', 1200) };
        var shot = new MovieShot
        {
            Description = action, Subjects = "رسام", CameraAndFraming = "Locked overhead.",
            Scene = new MovieScene { MovieProject = movie }, LocationSet = "Atelier."
        };
        var locked = new MovieCharacterContinuityLockFactDto(Guid.NewGuid(), null, "wardrobe", "green cuffs", DateTime.UtcNow);
        var painter = new MovieCharacterContinuityCharacterDto(Guid.NewGuid(), "Painter", null, "Painter",
            null, null, null, null, null, null, null, [], null, [locked], []);
        var continuity = new MovieCharacterContinuitySnapshotDto(null, Guid.NewGuid(), null, null,
            null, "hash", JsonSerializer.Serialize(new { characters = new[] { painter } }), [painter], [], DateTime.UtcNow);
        var raw = MovieProductionGenerationOrchestrator.BuildProductionPromptPayloads(shot, movie.Title, provider);
        var preview = MovieProductionPrompt.Prepare(provider, shot, movie.Title, raw.MinimumCharacters, continuity);
        Assert.True(preview.Fits);
        var text = Assert.IsType<string>(preview.Text);
        Assert.Contains("opens a sketchbook", text);
        Assert.Contains("blue binding", text);
        Assert.Contains("green cuffs", text);
        Assert.Contains(shot.CameraAndFraming, text);
        Assert.Contains("رسام", text);
        Assert.DoesNotContain(locked.Id.ToString(), text);
        Assert.InRange(text.Length, 1, 1000);

        var input = new MovieGenerationInput(MovieStudioOperations.SceneClip, movie.Id, Guid.NewGuid(),
            shot.Scene.Id, shot.Id, movie.Title, 4, "16:9", movie.Style, "en", movie.AdditionalInstructions,
            raw.GuideJson, raw.SceneJson, raw.ShotJson, SourceProductionVersionId: Guid.NewGuid(),
            CharacterContinuityJson: continuity.SnapshotJson, ProductionShotPrompt: text);
        var saved = JsonSerializer.Deserialize<MovieGenerationInput>(JsonSerializer.Serialize(input))!;
        Assert.Equal(input.AdditionalInstructions, saved.AdditionalInstructions);
        Assert.Equal(continuity.SnapshotJson, saved.CharacterContinuityJson);
        Assert.True(MovieProductionPrompt.FitsExecution(provider, saved));
        Assert.False(MovieProductionPrompt.FitsExecution(provider, saved with { ProductionShotPrompt = null }));
        Assert.False(MovieProductionPrompt.FitsExecution(provider, saved with { ProductionShotPrompt = new string('x', 1001) }));

        await provider.SubmitAsync(BoundSceneClipRequest(durationSeconds: 4) with
        {
            AdditionalInstructions = saved.AdditionalInstructions, CharacterContinuityJson = saved.CharacterContinuityJson,
            ProductionShotPrompt = saved.ProductionShotPrompt,
        }, CancellationToken.None);
        using var payload = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal(text, payload.RootElement.GetProperty("promptText").GetString());

        shot.SubjectCharacterIdsJson = JsonSerializer.Serialize(new[] { painter.Id });
        shot.Description = new string('x', 1000);
        Assert.False(MovieProductionPrompt.Prepare(provider, shot, movie.Title, raw.MinimumCharacters, continuity).Fits);
        var emptyContinuity = continuity with { Characters = [] };
        Assert.Equal(shot.Description, MovieProductionPrompt.Prepare(provider, shot, movie.Title, raw.MinimumCharacters, emptyContinuity).Text);
    }

    [Fact]
    public async Task Oversized_Runway_prompt_rejects_before_image_host_lookup_or_provider_submission()
    {
        // The old adapter truncated to 997 characters plus an ellipsis,
        // silently discarding paid creative/continuity instructions.
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No paid provider request is allowed."));
        var urlPolicy = new CountingProviderUrlPolicy();
        var provider = CreateProvider(handler, EnabledOptions(), urlPolicy);
        var request = Request() with
        {
            AdditionalInstructions = new string('X', 1200),
        };

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() =>
            provider.SubmitAsync(request, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.Equal(0, urlPolicy.Calls);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Runway_prompt_at_exact_1000_character_boundary_preserves_all_instructions()
    {
        var handler = new RecordingHandler(_ => JsonResponse($"{{\"id\":\"{TaskId}\"}}"));
        var provider = CreateProvider(handler, EnabledOptions());
        var baseline = Request();

        await provider.SubmitAsync(baseline, CancellationToken.None);
        using var baselinePayload = JsonDocument.Parse(handler.RequestBodies.Single());
        var baselinePrompt = baselinePayload.RootElement.GetProperty("promptText").GetString()!;
        var instructionLength = 1000 - baselinePrompt.Length + baseline.AdditionalInstructions!.Length;
        Assert.True(instructionLength > 0);
        var fullInstructions = new string('X', instructionLength);

        await provider.SubmitAsync(baseline with { AdditionalInstructions = fullInstructions }, CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        using var boundaryPayload = JsonDocument.Parse(handler.RequestBodies.Last());
        var prompt = boundaryPayload.RootElement.GetProperty("promptText").GetString()!;
        Assert.Equal(1000, prompt.Length);
        Assert.Contains(fullInstructions, prompt, StringComparison.Ordinal);
        Assert.False(prompt.EndsWith("...", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upscaling_scene_clip_never_submits_a_billable_provider_request()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is allowed."));
        var provider = CreateProvider(handler, EnabledOptions());

        await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(
            Request() with { UpscalingRequested = true }, CancellationToken.None));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("first-frame")]
    [InlineData("last-frame")]
    [InlineData("reference-images")]
    public async Task Unsupported_frame_and_reference_inputs_never_submit_a_billable_provider_request(string referenceCase)
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request is allowed."));
        var provider = CreateProvider(handler, EnabledOptions());
        var baseline = Request();
        var request = referenceCase switch
        {
            "first-frame" => baseline with { FirstFrameImageUri = "https://assets.example.test/first.png" },
            "last-frame" => baseline with { LastFrameImageUri = "https://assets.example.test/last.png" },
            _ => baseline with { ReferenceImages = [new MovieVideoReferenceImage("https://assets.example.test/character.png", "character")] },
        };

        await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(request, CancellationToken.None));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Priced_scene_clip_supports_only_the_configured_720p_native_standard_profile()
    {
        var handler = new RecordingHandler(_ => JsonResponse($"{{\"id\":\"{TaskId}\"}}"));
        var provider = CreateProvider(handler, EnabledOptions());
        Assert.True(provider.SupportsSceneClipCostIntent("720p", "720p", "Standard", "native", "16:9"));
        Assert.True(provider.SupportsSceneClipCostIntent("720p", "720p", "standard", "native", "9:16"));
        Assert.False(provider.SupportsSceneClipCostIntent("1080p", "1080p", "Standard", "native", "16:9"));
        Assert.False(provider.SupportsSceneClipCostIntent("720p", "2160p", "Studio", "native", "16:9"));
        Assert.False(provider.SupportsSceneClipCostIntent("720p", "720p", "Standard", "source-to-master", "16:9"));
        Assert.False(provider.SupportsSceneClipCostIntent("720p", "720p", "Standard", "native", "1:1"));
        Assert.True(provider.SupportsSceneClipCostIntent("720p", "720p", "Standard", "native", 10, "16:9"));
        Assert.False(provider.SupportsSceneClipCostIntent("720p", "720p", "Standard", "native", 11, "16:9"));

        var supported = Request() with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = "Standard",
            ProcessingPath = "native",
            SelectedProviderKey = "runway",
            SelectedProviderModelKey = "gen4.5",
        };
        await provider.SubmitAsync(supported, CancellationToken.None);
        var payload = JsonDocument.Parse(handler.RequestBodies.Single()).RootElement;
        Assert.Equal("gen4.5", payload.GetProperty("model").GetString());
        Assert.Equal("1280:720", payload.GetProperty("ratio").GetString());
        Assert.Equal(5, payload.GetProperty("duration").GetInt32());
    }

    [Fact]
    public async Task Bound_eleven_second_priced_profile_is_rejected_before_Runway_submission()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("unsupported duration must not call Runway"));
        var provider = CreateProvider(handler, EnabledOptions());
        var request = Request(durationSeconds: 11) with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = "Standard",
            ProcessingPath = "native",
            SelectedProviderKey = "runway",
            SelectedProviderModelKey = "gen4.5",
        };

        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => provider.SubmitAsync(request, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, exception.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Unsupported_priced_scene_clip_and_unrepresented_master_resolution_are_rejected_before_Runway_HTTP_submission()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("unsupported profile must not call Runway"));
        var provider = CreateProvider(handler, EnabledOptions());
        var request = Request() with
        {
            SourceResolution = "720p",
            TargetResolution = "2160p",
            QualityTier = "Studio",
            ProcessingPath = "native",
            SelectedProviderKey = "runway",
            SelectedProviderModelKey = "gen4.5",
        };

        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => provider.SubmitAsync(request, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, exception.Code);
        Assert.Empty(handler.Requests);

        var masterResolutionRequest = Request() with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = "Standard",
            ProcessingPath = "native",
            MasterResolution = "1080p",
            SelectedProviderKey = "runway",
            SelectedProviderModelKey = "gen4.5",
        };
        var masterResolutionException = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => provider.SubmitAsync(masterResolutionRequest, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, masterResolutionException.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Unbound_legacy_scene_clip_resolution_fields_preserve_existing_Runway_submission_behavior()
    {
        var handler = new RecordingHandler(_ => JsonResponse($"{{\"id\":\"{TaskId}\"}}"));
        var provider = CreateProvider(handler, EnabledOptions());
        var request = Request() with
        {
            SourceResolution = "1080p",
            TargetResolution = "1080p",
            QualityTier = "Standard",
            ProcessingPath = "native",
        };

        var submission = await provider.SubmitAsync(request, CancellationToken.None);

        Assert.Equal(TaskId.ToString(), submission.ProviderJobId);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Submission_rejects_reference_package_instead_of_silently_dropping_it()
    {
        var handler = new RecordingHandler(_ => JsonResponse($"{{\"id\":\"{TaskId}\"}}"));
        var provider = CreateProvider(handler, EnabledOptions());
        var request = Request() with
        {
            ReferencePackageJson = "{\"SchemaVersion\":2,\"References\":[{\"AssetId\":\"00000000-0000-0000-0000-000000000001\",\"Role\":\"composition\"}]}"
        };

        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(request, CancellationToken.None));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Polling_normalizes_queued_generating_and_completed_states_and_preserves_cost_metadata()
    {
        var calls = 0;
        var handler = new RecordingHandler(request =>
        {
            calls++;
            return JsonResponse(calls switch
            {
                1 => $"{{\"id\":\"{TaskId}\",\"status\":\"PENDING\",\"estimatedCost\":{{\"credits\":60}}}}",
                2 => $"{{\"id\":\"{TaskId}\",\"status\":\"RUNNING\",\"estimatedCost\":{{\"credits\":60}}}}",
                _ => $"{{\"id\":\"{TaskId}\",\"status\":\"SUCCEEDED\",\"output\":[\"https://cdn.example.test/clip.mp4\"],\"estimatedCost\":{{\"credits\":60}},\"outputMetadata\":{{\"contentType\":\"video/mp4\",\"fileName\":\"clip.mp4\",\"sizeBytes\":4,\"durationSeconds\":5}}}}",
            });
        });
        var provider = CreateProvider(handler, EnabledOptions());

        var queued = await provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None);
        var running = await provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None);
        var completed = await provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None);

        Assert.Equal(MovieVideoProviderJobStatus.Queued, queued.Status);
        Assert.Equal(MovieVideoProviderJobStatus.Running, running.Status);
        Assert.Equal(MovieVideoProviderJobStatus.Succeeded, completed.Status);
        Assert.Equal(0.60m, completed.EstimatedCostUsd);
        Assert.Contains("estimatedCostUsd", completed.SafeMetadataJson);
        Assert.Contains("continuation", completed.SafeMetadataJson);
    }

    [Fact]
    public async Task Completion_retrieves_https_video_and_validates_mime_size_and_duration()
    {
        var bytes = Encoding.UTF8.GetBytes("clip");
        var handler = new RecordingHandler(request => request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test"
            ? BinaryResponse(bytes, "video/mp4")
            : JsonResponse($"{{\"id\":\"{TaskId}\",\"status\":\"SUCCEEDED\",\"output\":[\"https://cdn.example.test/clip.mp4\"],\"estimatedCost\":{{\"credits\":60}},\"outputMetadata\":{{\"contentType\":\"video/mp4\",\"fileName\":\"clip.mp4\",\"sizeBytes\":4,\"durationSeconds\":5}}}}"));
        var provider = CreateProvider(handler, EnabledOptions());
        var status = await provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None);

        var output = await provider.RetrieveAsync(TaskId.ToString(), status, CancellationToken.None);
        await using var stream = await output.OpenReadAsync(CancellationToken.None);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        Assert.Equal("video/mp4", output.ContentType);
        Assert.Equal("clip.mp4", output.FileName);
        Assert.Equal(4, output.SizeBytes);
        Assert.Equal(5, output.DurationSeconds);
        Assert.Equal("clip", Encoding.UTF8.GetString(copy.ToArray()));
        Assert.Equal(0.60m, output.EstimatedCostUsd);
        Assert.Equal(0.60m, output.EstimatedCostUsd);
        Assert.Null(output.ActualCostUsd);
        Assert.Contains("USD", output.Currency);
    }

    [Fact]
    public async Task Failed_and_cancelled_tasks_are_normalized_without_provider_error_body()
    {
        var handler = new RecordingHandler(request => request.Method == HttpMethod.Delete
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : JsonResponse($"{{\"id\":\"{TaskId}\",\"status\":\"FAILED\",\"failureCode\":\"vendor-secret-body\",\"failureReason\":\"private provider details\"}}"));
        var provider = CreateProvider(handler, EnabledOptions());

        var failed = await provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None);
        Assert.Equal(MovieVideoProviderJobStatus.Failed, failed.Status);
        Assert.DoesNotContain("vendor-secret-body", failed.SafeMetadataJson, StringComparison.Ordinal);
        await provider.CancelAsync(TaskId.ToString(), CancellationToken.None);
        Assert.Contains(handler.Requests, request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Provider_http_timeout_is_normalized_without_waiting_indefinitely()
    {
        var options = EnabledOptions();
        options.ProviderTimeoutSeconds = 1;
        var provider = CreateProvider(new SlowHandler(), options);

        await Assert.ThrowsAsync<MovieVideoProviderTimeoutException>(() => provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None));
    }

    [Fact]
    public async Task Url_only_completion_measures_the_existing_video_without_submitting()
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "four-seconds.mp4"));
        var handler = new RecordingHandler(request => request.RequestUri!.Host == "cdn.example.test"
            ? BinaryResponse(bytes, "video/mp4")
            : JsonResponse($$"""{"id":"{{TaskId}}","status":"SUCCEEDED","output":["https://cdn.example.test/clip.mp4"]}"""));
        var provider = CreateProvider(handler, EnabledOptions());
        var status = await provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None);
        var output = await provider.RetrieveAsync(TaskId.ToString(), status, CancellationToken.None);

        Assert.Equal(4, output.DurationSeconds);
        Assert.DoesNotContain(handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Malformed_output_is_rejected_and_private_provider_errors_are_sanitized()
    {
        var handler = new RecordingHandler(request => request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test"
            ? BinaryResponse(Encoding.UTF8.GetBytes("clip"), "text/plain")
            : JsonResponse($"{{\"id\":\"{TaskId}\",\"status\":\"SUCCEEDED\",\"output\":[\"https://cdn.example.test/clip.mp4\"],\"outputMetadata\":{{\"contentType\":\"video/mp4\",\"fileName\":\"clip.mp4\",\"sizeBytes\":4}}}}"));
        var provider = CreateProvider(handler, EnabledOptions());
        var status = await provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None);
        await Assert.ThrowsAsync<MovieVideoProviderOutputException>(() => provider.RetrieveAsync(TaskId.ToString(), status, CancellationToken.None));

        handler.ResponseFactory = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("synthetic-runway-token provider error body"),
        };
        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.GetStatusAsync(TaskId.ToString(), CancellationToken.None));
        Assert.DoesNotContain("synthetic-runway-token", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("provider error body", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Private_output_url_is_rejected_before_head_or_get()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("private output must not be fetched"));
        var provider = CreateProvider(handler, EnabledOptions(), new ProviderUrlPolicy());
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            "video/mp4",
            "clip.mp4",
            4,
            5,
            $"{{\"taskId\":\"{TaskId}\",\"outputUrl\":\"https://127.0.0.1/clip.mp4\",\"contentType\":\"video/mp4\",\"fileName\":\"clip.mp4\",\"sizeBytes\":4}}",
            EstimatedCostUsd: 0.01m);

        await Assert.ThrowsAsync<MovieVideoProviderOutputException>(() => provider.RetrieveAsync(TaskId.ToString(), status, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Unsupported_duration_ratio_and_continuation_are_explicitly_rejected()
    {
        var provider = CreateProvider(new RecordingHandler(_ => JsonResponse($"{{\"id\":\"{TaskId}\"}}")), EnabledOptions());

        await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(BoundSceneClipRequest(durationSeconds: 30), CancellationToken.None));
        await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(BoundSceneClipRequest(aspectRatio: "4:5"), CancellationToken.None));
        await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(BoundSceneClipRequest(continuationProviderJobId: TaskId.ToString()), CancellationToken.None));
    }

    [Theory]
    // The reference image URL is resolved by the provider, so the shared
    // download-URL scope policy has to reject non-public targets before the
    // billable POST. That rejection belongs to the request-admission contract,
    // never to the generic generation-failure path.
    [InlineData("https://127.0.0.1/frame.png")]
    [InlineData("https://10.0.0.8/frame.png")]
    [InlineData("https://172.16.0.9/frame.png")]
    [InlineData("https://192.168.1.5/frame.png")]
    [InlineData("https://169.254.169.254/latest/meta-data/frame.png")]
    [InlineData("https://[::1]/frame.png")]
    [InlineData("https://[fd00::1]/frame.png")]
    public async Task Reference_url_scope_rejection_is_reported_as_an_unsupported_request(string sourceImageUri)
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("a rejected reference URL must never reach Runway"));
        var provider = CreateProvider(handler, EnabledOptions(), new ProviderUrlPolicy());

        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => provider.SubmitAsync(QuickMovieImageRequest(sourceImageUri), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, exception.Code);
        Assert.False(exception.IsTransient);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(System.Net.Sockets.SocketError.TryAgain)]
    [InlineData(System.Net.Sockets.SocketError.TimedOut)]
    public async Task Temporary_reference_url_resolution_failures_are_transient_provider_unavailable_without_post(
        System.Net.Sockets.SocketError socketError)
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("a resolver failure must never reach Runway"));
        var provider = CreateProvider(handler, EnabledOptions(), new ProviderUrlPolicy(new SocketErrorProviderHostResolver(socketError)));

        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => provider.SubmitAsync(QuickMovieImageRequest("https://assets.example.test/frame.png"), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnavailable, exception.Code);
        Assert.True(exception.IsTransient);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Private_reference_url_resolution_is_unsupported_without_post()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("a private resolver answer must never reach Runway"));
        var policy = new ProviderUrlPolicy(new FixedAddressResolver(IPAddress.Parse("10.0.0.8")));
        var provider = CreateProvider(handler, EnabledOptions(), policy);

        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => provider.SubmitAsync(QuickMovieImageRequest("https://assets.example.test/frame.png"), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, exception.Code);
        Assert.False(exception.IsTransient);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Reference_url_resolution_cancellation_is_propagated_without_post()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("a canceled resolver must never reach Runway"));
        var provider = CreateProvider(handler, EnabledOptions(), new ProviderUrlPolicy(new CancelledProviderHostResolver()));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SubmitAsync(QuickMovieImageRequest("https://assets.example.test/frame.png"), cancellation.Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Non_https_reference_url_is_reported_as_an_unsupported_request()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("a rejected reference URL must never reach Runway"));
        var provider = CreateProvider(handler, EnabledOptions(), new ProviderUrlPolicy());

        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => provider.SubmitAsync(QuickMovieImageRequest("http://assets.example.test/frame.png"), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, exception.Code);
        Assert.False(exception.IsTransient);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Public_reference_url_passes_the_scope_policy_without_being_fetched()
    {
        var handler = new RecordingHandler(_ => JsonResponse($"{{\"id\":\"{TaskId}\"}}"));
        var provider = CreateProvider(handler, EnabledOptions(), new ProviderUrlPolicy(new PublicAddressResolver()));

        var submission = await provider.SubmitAsync(QuickMovieImageRequest("https://assets.example.test/frame.png"), CancellationToken.None);

        Assert.Equal(TaskId.ToString(), submission.ProviderJobId);
        // Only the POST to the configured Runway base URL leaves the adapter;
        // the reference URL itself is fetched by the provider, never here.
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("api.dev.runwayml.com", request.RequestUri!.Host);
        Assert.Equal(
            "https://assets.example.test/frame.png",
            JsonDocument.Parse(handler.RequestBodies.Single()).RootElement.GetProperty("promptImage").GetString());
    }

    [Fact]
    public async Task Execution_store_rejects_stale_claimant_writes_and_allows_current_claimant()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Movie Test", Slug = $"movie-{Guid.NewGuid():N}", Type = WorkspaceType.Personal, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"movie-{Guid.NewGuid():N}@example.test", NormalizedUserName = "MOVIE", Email = "movie@example.test", NormalizedEmail = "MOVIE@EXAMPLE.TEST", DisplayName = "Movie", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var job = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = workspace.Id, CreatedByUserId = user.Id, JobType = GenerationJobTypes.MovieClipGenerate, Status = GenerationJobStatus.Running, InputJson = "{}", ConcurrencyToken = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
        var movie = new MovieProject { Id = Guid.NewGuid(), WorkspaceId = workspace.Id, CreatedByUserId = user.Id, Title = "Movie", Description = "Description", DurationSeconds = 5, Mode = MovieProjectModes.Full, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = DateTime.UtcNow } };
        var scene = new MovieScene { Id = Guid.NewGuid(), MovieProjectId = movie.Id, Sequence = 1, Title = "Scene", Summary = "A test scene.", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var shot = new MovieShot { Id = Guid.NewGuid(), MovieSceneId = scene.Id, Sequence = 1, Description = "A test shot.", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var clip = new MovieClip { Id = Guid.NewGuid(), MovieProjectId = movie.Id, MovieSceneId = scene.Id, MovieShotId = shot.Id, GenerationJobId = job.Id, Status = MovieClipStatuses.Queued, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var take = new MovieTake { Id = Guid.NewGuid(), MovieShotId = shot.Id, VersionNumber = 1, Label = "Take 1", Status = MovieTakeStatuses.Queued, MovieClipId = clip.Id, GenerationJobId = job.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var productionVersion = new MovieProductionVersion { Id = Guid.NewGuid(), MovieShotId = shot.Id, VersionNumber = 1, Stage = MovieProductionStages.ProductionRender, Status = MovieProductionVersionStatuses.PendingApproval, GenerationJobId = job.Id, CreatedByUserId = user.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var asset = new Asset { Id = Guid.NewGuid(), WorkspaceId = workspace.Id, CreatedByUserId = user.Id, SourceGenerationJobId = job.Id, Name = "Generated clip", AssetType = AssetTypes.Video, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.AddRange(workspace, user, new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspace.Id, UserId = user.Id, Role = WorkspaceRole.Owner, JoinedAt = DateTime.UtcNow }, job, movie, scene, shot, clip, take, productionVersion, asset);
        await db.SaveChangesAsync();
        var execution = new MovieVideoProviderExecution { Id = Guid.NewGuid(), GenerationJobId = job.Id, MovieClipId = clip.Id, ProviderKey = "runway", Status = MovieVideoExecutionStatuses.Submitted, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MovieVideoProviderExecutions.Add(execution);
        await db.SaveChangesAsync();
        var store = new MovieVideoExecutionStore(db, Options.Create(new MovieVideoOptions { ClaimLeaseMinutes = 15 }));
        var staleToken = Guid.NewGuid();

        await Assert.ThrowsAsync<MovieVideoStaleWorkerException>(() => store.PersistSubmittedAsync(execution, staleToken, TaskId.ToString(), CancellationToken.None));
        await Assert.ThrowsAsync<MovieVideoStaleWorkerException>(() => store.TouchAsync(job.Id, staleToken, CancellationToken.None));
        Assert.Null((await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync()).ProviderJobId);

        await store.BeginSubmissionAttemptAsync(execution, job.ConcurrencyToken, CancellationToken.None);
        await store.PersistSubmittedAsync(execution, job.ConcurrencyToken, TaskId.ToString(), CancellationToken.None);
        Assert.Equal(TaskId.ToString(), (await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync()).ProviderJobId);

        var recoveredToken = Guid.NewGuid();
        await db.GenerationJobs.Where(item => item.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ConcurrencyToken, recoveredToken));
        await store.MarkFailedAsync(job.Id, job.ConcurrencyToken, GenerationJobErrorCodes.MovieGenerationFailed, CancellationToken.None);
        await store.MarkCancelledAsync(job.Id, job.ConcurrencyToken, CancellationToken.None);
        await store.MarkReadyAsync(job.Id, job.ConcurrencyToken, asset.Id, null, 5, "{\"durationSeconds\":5}", CancellationToken.None);
        var afterLateFailure = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        var afterLateClip = await db.MovieClips.AsNoTracking().SingleAsync();
        var afterLateTake = await db.MovieTakes.AsNoTracking().SingleAsync();
        var afterLateProductionVersion = await db.MovieProductionVersions.AsNoTracking().SingleAsync();
        Assert.Equal(MovieVideoExecutionStatuses.Queued, afterLateFailure.Status);
        Assert.Equal(MovieClipStatuses.Generating, afterLateClip.Status);
        Assert.Equal(MovieTakeStatuses.Queued, afterLateTake.Status);
        Assert.Null(afterLateTake.AssetId);
        Assert.Null(afterLateProductionVersion.AssetId);

        await db.GenerationJobs.Where(item => item.Id == job.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.Status, GenerationJobStatus.Succeeded)
            .SetProperty(item => item.ConcurrencyToken, recoveredToken));
        await store.MarkReadyAsync(job.Id, recoveredToken, asset.Id, null, 5, "{\"durationSeconds\":5}", CancellationToken.None);
        Assert.Equal(MovieVideoExecutionStatuses.Completed, (await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(MovieClipStatuses.Ready, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(MovieTakeStatuses.Succeeded, (await db.MovieTakes.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(asset.Id, (await db.MovieTakes.AsNoTracking().SingleAsync()).AssetId);
        Assert.Equal(asset.Id, (await db.MovieProductionVersions.AsNoTracking().SingleAsync()).AssetId);
    }

    private static RunwayMovieVideoProvider CreateProvider(HttpMessageHandler handler, MovieVideoOptions options, IProviderUrlPolicy? urlPolicy = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.dev.runwayml.com/v1/") }, Options.Create(options), NullLogger<RunwayMovieVideoProvider>.Instance, urlPolicy ?? new AllowAllProviderUrlPolicy());

    private sealed class AllowAllProviderUrlPolicy : IProviderUrlPolicy
    {
        public Task EnsureSafeAsync(Uri uri, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class CountingProviderUrlPolicy : IProviderUrlPolicy
    {
        public int Calls { get; private set; }
        public Task EnsureSafeAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class PublicAddressResolver : IProviderHostResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("8.8.8.8")]);
    }

    private sealed class FixedAddressResolver(IPAddress address) : IProviderHostResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>([address]);
    }

    private sealed class SocketErrorProviderHostResolver(System.Net.Sockets.SocketError socketError) : IProviderHostResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<IPAddress>>(
                new System.Net.Sockets.SocketException((int)socketError));
    }

    private sealed class CancelledProviderHostResolver : IProviderHostResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromCanceled<IReadOnlyList<IPAddress>>(cancellationToken);
    }

    private static MovieVideoOptions EnabledOptions() => new()
    {
        Enabled = true,
        ProviderKey = "runway",
        ApiKey = "synthetic-runway-token",
        ApiBaseUrl = "https://api.dev.runwayml.com/v1/",
        Model = "gen4.5",
        CreditUsd = 0.01m,
        ProviderTimeoutSeconds = 15,
        MaxOutputBytes = 1024,
        MaxTransientRetries = 0,
    };

    private static MovieVideoGenerationRequest BoundSceneClipRequest(
        int durationSeconds = 5,
        string aspectRatio = "16:9",
        string? sourceImageUri = null,
        string? continuationProviderJobId = null) =>
        Request(durationSeconds: durationSeconds, aspectRatio: aspectRatio,
            sourceImageUri: sourceImageUri, continuationProviderJobId: continuationProviderJobId) with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = "Standard",
            ProcessingPath = "native",
            SelectedProviderKey = "runway",
            SelectedProviderModelKey = "gen4.5",
        };

    private static MovieVideoGenerationRequest QuickMovieImageRequest(string sourceImageUri) =>
        Request(sourceImageUri: sourceImageUri, sourceResolution: string.Empty, targetResolution: string.Empty,
            qualityTier: string.Empty, processingPath: string.Empty) with
        {
            Operation = MovieStudioOperations.QuickMovie,
        };

    private static MovieVideoGenerationRequest Request(
        int durationSeconds = 5,
        string aspectRatio = "16:9",
        string? sourceImageUri = null,
        string? continuationProviderJobId = null,
        string sourceResolution = "1080p",
        string targetResolution = "1080p",
        string qualityTier = "Standard",
        string processingPath = "native") => new(
            MovieStudioOperations.SceneClip,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "A camera moves slowly through a sunlit forest.",
            durationSeconds,
            aspectRatio,
            "cinematic",
            "en",
            "No text overlays.",
            "Visual language: natural light",
            "Scene: forest",
            "Shot: slow dolly",
            sourceImageUri,
            continuationProviderJobId,
            SourceResolution: sourceResolution,
            ProcessingPath: processingPath,
            TargetResolution: targetResolution,
            QualityTier: qualityTier);

    private static HttpResponseMessage JsonResponse(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage BinaryResponse(byte[] bytes, string contentType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Headers.ContentLength = bytes.Length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> RequestBodies { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> ResponseFactory { get; set; } = responseFactory;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Content is not null) RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return ResponseFactory(request);
        }
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            return JsonResponse("{}");
        }
    }
}
