using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ManusMovieVideoProviderTests
{
    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Undocumented_or_unsuccessful_stop_responses_leave_the_original_task_unconfirmed(HttpStatusCode status)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(status));
        var options = EnabledOptions();
        var provider = CreateProvider(handler, options);
        Assert.False(await provider.TryCancelConfirmedAsync(TaskId, CancellationToken.None));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith("/v2/task.stop", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(options.Manus.ApiKey, Assert.Single(request.Headers.GetValues("x-manus-api-key")));
        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal(TaskId, body.RootElement.GetProperty("task_id").GetString());
    }

    [Theory]
    [InlineData("{\"ok\":true,\"request_id\":\"synthetic\"}", true)]
    [InlineData("{\"ok\":false}", false)]
    [InlineData("{}", false)]
    [InlineData("null", false)]
    [InlineData("", false)]
    [InlineData("not JSON", false)]
    public async Task Task_stop_requires_a_positive_acknowledgement_in_the_200_response(string body, bool confirmed)
    {
        var provider = CreateProvider(new RecordingHandler(_ => JsonResponse(body)), EnabledOptions());
        Assert.Equal(confirmed, await provider.TryCancelConfirmedAsync(TaskId, CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_remains_unconfirmed_on_transport_failure_timeout_or_invalid_configuration()
    {
        var disconnected = new RecordingHandler(_ => throw new HttpRequestException("Synthetic transport failure"));
        var options = EnabledOptions();
        var provider = CreateProvider(disconnected, options);
        Assert.False(await provider.TryCancelConfirmedAsync(TaskId, CancellationToken.None));
        Assert.False(await provider.TryCancelConfirmedAsync("../invalid", CancellationToken.None));
        options.Enabled = false;
        Assert.False(await provider.TryCancelConfirmedAsync(TaskId, CancellationToken.None));
        Assert.Single(disconnected.Requests);
        var timeout = CreateProvider(new RecordingHandler(_ => throw new OperationCanceledException()), EnabledOptions());
        Assert.False(await timeout.TryCancelConfirmedAsync(TaskId, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timeout.TryCancelConfirmedAsync(TaskId, cancelled.Token));
    }

    private const string TaskId = "manus_task_123";


    [Theory]
    [InlineData("source-resolution")]
    [InlineData("target-resolution")]
    [InlineData("master-resolution")]
    [InlineData("quality")]
    [InlineData("processing")]
    [InlineData("upscaling")]
    [InlineData("first-frame")]
    public async Task Quick_movie_rejects_unmapped_provider_intent_before_creating_a_Manus_task(string option)
    {
        // A Quick Movie request must not bypass the priced scene-clip guard.
        // The fake transport ensures no billable Manus task is submitted.
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request allowed."));
        var provider = CreateProvider(handler, EnabledOptions());
        var baseline = Request() with { Operation = MovieStudioOperations.QuickMovie };
        var request = option switch
        {
            "source-resolution" => baseline with { SourceResolution = "720p" },
            "target-resolution" => baseline with { TargetResolution = "720p" },
            "master-resolution" => baseline with { MasterResolution = "1080p" },
            "quality" => baseline with { QualityTier = "Standard" },
            "processing" => baseline with { ProcessingPath = "native" },
            "upscaling" => baseline with { UpscalingRequested = true },
            _ => baseline with { FirstFrameImageUri = "https://assets.example.test/frame.png" },
        };

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() =>
            provider.SubmitAsync(request, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Unpriced_quick_movie_still_submits_with_fake_transport()
    {
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new { ok = true, task_id = TaskId })));
        var provider = CreateProvider(handler, EnabledOptions());

        var submitted = await provider.SubmitAsync(
            Request() with { Operation = MovieStudioOperations.QuickMovie }, CancellationToken.None);

        Assert.Equal(TaskId, submitted.ProviderJobId);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Reference_package_rejects_before_manus_task_creation()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request allowed."));
        var provider = CreateProvider(handler, EnabledOptions());

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(
            Request() with
            {
                ReferencePackageJson = "{\"schemaVersion\":1}",
            }, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.False(provider.SupportsReferencePackageCostIntent);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Scene_clip_source_image_rejects_before_manus_task_creation()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No provider request allowed."));
        var provider = CreateProvider(handler, EnabledOptions());

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(
            Request(sourceImageUri: "https://assets.example.test/frame.png"), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.False(provider.SupportsSceneClipSourceImageCostIntent);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Disabled_configuration_never_calls_Manus_and_is_unavailable()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("should not call"));
        var options = EnabledOptions();
        options.Enabled = false;
        var provider = CreateProvider(handler, options);

        Assert.False(provider.IsAvailable);
        await Assert.ThrowsAsync<MovieProviderUnavailableException>(() => provider.SubmitAsync(Request(), CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Submission_maps_private_task_request_prompt_and_reference_image_without_leaking_key()
    {
        var handler = new RecordingHandler(request => JsonResponse($"{{\"ok\":true,\"task_id\":\"{TaskId}\"}}"));
        var provider = CreateProvider(handler, EnabledOptions());

        var quickMovieRequest = Request(sourceImageUri: "https://assets.example.test/frame.png") with
        {
            Operation = MovieStudioOperations.QuickMovie,
        };
        var submission = await provider.SubmitAsync(quickMovieRequest, CancellationToken.None);

        Assert.Equal(TaskId, submission.ProviderJobId);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith("/v2/task.create", request.RequestUri!.AbsoluteUri);
        Assert.Equal("synthetic-manus-token", request.Headers.GetValues("x-manus-api-key").Single());
        var payload = JsonDocument.Parse(handler.RequestBodies.Single()).RootElement;
        Assert.False(payload.GetProperty("interactive_mode").GetBoolean());
        Assert.True(payload.GetProperty("hide_in_task_list").GetBoolean());
        Assert.Equal("private", payload.GetProperty("share_visibility").GetString());
        Assert.Equal("standard", payload.GetProperty("agent_profile").GetString());
        var content = payload.GetProperty("message").GetProperty("content");
        Assert.Contains("A camera moves slowly", content[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("https://assets.example.test/frame.png", content[1].GetProperty("file_url").GetString());
        Assert.DoesNotContain("synthetic-manus-token", handler.RequestBodies.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Character_continuity_text_is_forwarded_with_movie_guide_in_synthetic_prompt()
    {
        // The recording transport is local: this test never contacts Manus or
        // creates a potentially billable task.
        var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new
        {
            ok = true,
            task_id = TaskId,
        })));
        var provider = CreateProvider(handler, EnabledOptions());
        var characterContext = JsonSerializer.Serialize(new
        {
            name = "Liora",
            lockedWardrobe = "blue coat",
        });

        await provider.SubmitAsync(Request() with
        {
            CharacterContinuityJson = characterContext,
        }, CancellationToken.None);

        using var payload = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var prompt = payload.RootElement.GetProperty("message")
            .GetProperty("content")[0].GetProperty("text").GetString();
        Assert.NotNull(prompt);
        Assert.Contains("Continuity guide: Visual language: natural light", prompt, StringComparison.Ordinal);
        Assert.Contains("Character continuity: ", prompt, StringComparison.Ordinal);
        Assert.Contains(characterContext, prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Declared_scene_clip_prompt_overhead_covers_all_adapter_added_text()
    {
        // No Manus task is created: the recording HTTP handler returns a synthetic
        // response. Admission counts creative fields separately, so the declared
        // formatting allowance must cover mandatory instructions, labels, and
        // duration/aspect/language metadata before a usage reservation is made.
        var handler = new RecordingHandler(_ => JsonResponse($"{{\"ok\":true,\"task_id\":\"{TaskId}\"}}"));
        var provider = CreateProvider(handler, EnabledOptions());
        var request = Request() with
        {
            DurationSeconds = 30,
            Language = "zh-CN",
            CharacterContinuityJson = JsonSerializer.Serialize(new { name = "Liora" }),
            WorldContextJson = JsonSerializer.Serialize(new { location = "forest" }),
        };

        await provider.SubmitAsync(request, CancellationToken.None);

        using var payload = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var prompt = payload.RootElement.GetProperty("message")
            .GetProperty("content")[0].GetProperty("text").GetString()!;
        var countedCreativeLength = request.Description.Trim().Length
            + request.Style.Trim().Length
            + request.AdditionalInstructions!.Trim().Length
            + request.ContinuityGuideJson!.Trim().Length
            + request.CharacterContinuityJson!.Trim().Length
            + request.SceneJson!.Trim().Length
            + request.ShotJson!.Trim().Length
            + request.WorldContextJson!.Trim().Length;

        Assert.InRange(prompt.Length - countedCreativeLength, 1,
            provider.SceneClipPromptFormattingOverheadCharacters);
        Assert.True(prompt.Length <= provider.SceneClipPromptMaxCharacters);
    }

    [Fact]
    public async Task Explicit_priced_scene_clip_fails_closed_before_Manus_HTTP_submission()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("priced profile must not call Manus"));
        var provider = CreateProvider(handler, EnabledOptions());
        Assert.Null(provider.SceneClipPricingModelKey);
        Assert.False(provider.SupportsSceneClipCostIntent("720p", "720p", "Standard", "native", "16:9"));
        var request = Request() with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = "Standard",
            ProcessingPath = "native",
            SelectedProviderKey = "manus",
            SelectedProviderModelKey = "unverified-priced-model",
        };

        var exception = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => provider.SubmitAsync(request, CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, exception.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Unbound_legacy_scene_clip_resolution_fields_preserve_existing_Manus_submission_behavior()
    {
        var handler = new RecordingHandler(_ => JsonResponse("{\"ok\":true,\"task_id\":\"" + TaskId + "\"}"));
        var provider = CreateProvider(handler, EnabledOptions());
        var request = Request() with
        {
            SourceResolution = "1080p",
            TargetResolution = "1080p",
            QualityTier = "Standard",
            ProcessingPath = "native",
        };

        var submission = await provider.SubmitAsync(request, CancellationToken.None);

        Assert.Equal(TaskId, submission.ProviderJobId);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Status_normalizes_running_and_completed_attachment_with_internal_credit_estimate()
    {
        var calls = 0;
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("task.detail", StringComparison.Ordinal))
            {
                calls++;
                return JsonResponse(calls == 1
                    ? $"{{\"ok\":true,\"task\":{{\"id\":\"{TaskId}\",\"status\":\"running\",\"credit_usage\":12}}}}"
                    : $"{{\"ok\":true,\"task\":{{\"id\":\"{TaskId}\",\"status\":\"stopped\",\"credit_usage\":12}}}}");
            }

            return JsonResponse(calls == 1
                ? "{\"ok\":true,\"messages\":[]}"
                : $"{{\"ok\":true,\"task_id\":\"{TaskId}\",\"messages\":[{{\"type\":\"assistant_message\",\"assistant_message\":{{\"attachments\":[{{\"type\":\"file\",\"filename\":\"clip.mp4\",\"url\":\"https://cdn.example.test/clip.mp4\",\"content_type\":\"video/mp4\",\"duration_seconds\":5}}]}}}}]}}");
        });
        var provider = CreateProvider(handler, EnabledOptions());

        var running = await provider.GetStatusAsync(TaskId, CancellationToken.None);
        var completed = await provider.GetStatusAsync(TaskId, CancellationToken.None);

        Assert.Equal(MovieVideoProviderJobStatus.Running, running.Status);
        Assert.Equal(MovieVideoProviderJobStatus.Succeeded, completed.Status);
        Assert.Equal(0.30m, completed.EstimatedCostUsd);
        Assert.Equal(100, completed.ProgressPercent);
        Assert.Contains("outputAvailable", completed.SafeMetadataJson, StringComparison.Ordinal);
        Assert.Contains("estimatedCostUsd", completed.SafeMetadataJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retrieval_downloads_only_https_video_and_preserves_duration_and_cost()
    {
        var bytes = Encoding.UTF8.GetBytes("clip");
        var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Head)
                return BinaryResponse(bytes, "video/mp4");
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                return BinaryResponse(bytes, "video/mp4");
            if (request.RequestUri!.AbsolutePath.EndsWith("task.detail", StringComparison.Ordinal))
                return JsonResponse($"{{\"ok\":true,\"task\":{{\"id\":\"{TaskId}\",\"status\":\"stopped\",\"credit_usage\":12}}}}");
            return JsonResponse($"{{\"ok\":true,\"task_id\":\"{TaskId}\",\"messages\":[{{\"type\":\"assistant_message\",\"assistant_message\":{{\"attachments\":[{{\"type\":\"file\",\"filename\":\"clip.mp4\",\"url\":\"https://cdn.example.test/clip.mp4\",\"content_type\":\"video/mp4\",\"duration_seconds\":5}}]}}}}]}}");
        });
        var provider = CreateProvider(handler, EnabledOptions());
        var status = await provider.GetStatusAsync(TaskId, CancellationToken.None);

        var output = await provider.RetrieveAsync(TaskId, status, CancellationToken.None);
        await using var stream = await output.OpenReadAsync(CancellationToken.None);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        Assert.Equal("video/mp4", output.ContentType);
        Assert.Equal("clip.mp4", output.FileName);
        Assert.Equal(4, output.SizeBytes);
        Assert.Equal(5, output.DurationSeconds);
        Assert.Equal("clip", Encoding.UTF8.GetString(copy.ToArray()));
        Assert.Equal(0.30m, output.EstimatedCostUsd);
        Assert.Equal("USD", output.Currency);
    }

    [Fact]
    public async Task Error_status_and_cancellation_are_safe_and_use_task_stop()
    {
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("task.stop", StringComparison.Ordinal))
                return JsonResponse("{\"ok\":true}");
            if (request.RequestUri.AbsolutePath.EndsWith("task.detail", StringComparison.Ordinal))
                return JsonResponse($"{{\"ok\":true,\"task\":{{\"id\":\"{TaskId}\",\"status\":\"error\"}}}}");
            return JsonResponse("{\"ok\":true,\"messages\":[]}");
        });
        var provider = CreateProvider(handler, EnabledOptions());

        var failed = await provider.GetStatusAsync(TaskId, CancellationToken.None);
        await provider.CancelAsync(TaskId, CancellationToken.None);

        Assert.Equal(MovieVideoProviderJobStatus.Failed, failed.Status);
        Assert.DoesNotContain("private provider details", failed.SafeMetadataJson, StringComparison.Ordinal);
        Assert.Contains(handler.Requests, request => request.RequestUri!.AbsolutePath.EndsWith("task.stop", StringComparison.Ordinal));
        var stopBody = handler.RequestBodies.Last(body => body.Contains("task_id", StringComparison.Ordinal));
        Assert.Equal(TaskId, JsonDocument.Parse(stopBody).RootElement.GetProperty("task_id").GetString());
    }

    [Fact]
    public async Task Retrieval_accepts_bounded_chunked_video_response_when_metadata_size_is_known()
    {
        var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ChunkedVideoContent(Encoding.UTF8.GetBytes("clip"), "video/mp4"),
                };
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        var provider = CreateProvider(handler, EnabledOptions());
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            MetadataJson: JsonSerializer.Serialize(new
            {
                providerTaskId = TaskId,
                outputUrl = "https://cdn.example.test/clip.mp4",
                contentType = "video/mp4",
                fileName = "clip.mp4",
                sizeBytes = 4,
                durationSeconds = 5,
            }));

        var output = await provider.RetrieveAsync(TaskId, status, CancellationToken.None);
        await using var stream = await output.OpenReadAsync(CancellationToken.None);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        Assert.Equal("clip", Encoding.UTF8.GetString(copy.ToArray()));
        Assert.Equal(4, output.SizeBytes);
    }

    [Fact]
    public async Task Retrieval_rejects_chunked_video_response_that_exceeds_metadata_size()
    {
        var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ChunkedVideoContent(Encoding.UTF8.GetBytes("clips"), "video/mp4"),
                };
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        var provider = CreateProvider(handler, EnabledOptions());
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            MetadataJson: JsonSerializer.Serialize(new
            {
                providerTaskId = TaskId,
                outputUrl = "https://cdn.example.test/clip.mp4",
                contentType = "video/mp4",
                fileName = "clip.mp4",
                sizeBytes = 4,
                durationSeconds = 5,
            }));

        var output = await provider.RetrieveAsync(TaskId, status, CancellationToken.None);
        await using var stream = await output.OpenReadAsync(CancellationToken.None);
        await Assert.ThrowsAsync<MovieVideoProviderOutputException>(() => stream.CopyToAsync(Stream.Null));
    }

    [Fact]
    public async Task Unsupported_request_and_non_video_output_are_rejected()
    {
        var provider = CreateProvider(new RecordingHandler(_ => JsonResponse($"{{\"ok\":true,\"task_id\":\"{TaskId}\"}}")), EnabledOptions());

        await Assert.ThrowsAsync<MovieVideoProviderException>(() => provider.SubmitAsync(Request(aspectRatio: "4:5"), CancellationToken.None));

        var metadataStatus = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            MetadataJson: JsonSerializer.Serialize(new
            {
                providerTaskId = TaskId,
                outputUrl = "https://cdn.example.test/clip.mp4",
                contentType = "video/mp4",
                fileName = "clip.mp4",
                sizeBytes = 4,
                durationSeconds = 5,
            }));
        var badHandler = new RecordingHandler(request => BinaryResponse(Encoding.UTF8.GetBytes("clip"), "text/plain"));
        var badProvider = CreateProvider(badHandler, EnabledOptions());
        var output = await badProvider.RetrieveAsync(TaskId, metadataStatus, CancellationToken.None);

        await Assert.ThrowsAsync<MovieVideoProviderOutputException>(() => output.OpenReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Retrieval_rejects_chunked_video_response_that_stops_before_the_metadata_size()
    {
        // sizeBytes says 4 but the body only carries "cli": a truncated download must not be
        // handed to the transcode stage as a completed asset.
        var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ChunkedVideoContent(Encoding.UTF8.GetBytes("cli"), "video/mp4"),
                };
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        var provider = CreateProvider(handler, EnabledOptions());
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            MetadataJson: JsonSerializer.Serialize(new
            {
                providerTaskId = TaskId,
                outputUrl = "https://cdn.example.test/clip.mp4",
                contentType = "video/mp4",
                fileName = "clip.mp4",
                sizeBytes = 4,
                durationSeconds = 5,
            }));

        var output = await provider.RetrieveAsync(TaskId, status, CancellationToken.None);
        await using var stream = await output.OpenReadAsync(CancellationToken.None);
        await Assert.ThrowsAsync<MovieVideoProviderOutputException>(() => stream.CopyToAsync(Stream.Null));
    }

    [Fact]
    public async Task Retrieval_rejects_extra_video_bytes_observed_by_a_synchronous_read()
    {
        var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ChunkedVideoContent(Encoding.UTF8.GetBytes("clips"), "video/mp4"),
                };
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        var provider = CreateProvider(handler, EnabledOptions());
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            MetadataJson: JsonSerializer.Serialize(new
            {
                providerTaskId = TaskId,
                outputUrl = "https://cdn.example.test/clip.mp4",
                contentType = "video/mp4",
                fileName = "clip.mp4",
                sizeBytes = 4,
                durationSeconds = 5,
            }));

        var output = await provider.RetrieveAsync(TaskId, status, CancellationToken.None);
        await using var stream = await output.OpenReadAsync(CancellationToken.None);
        var buffer = new byte[64];
        Assert.Equal(4, stream.Read(buffer, 0, buffer.Length));
        Assert.Throws<MovieVideoProviderOutputException>(() => stream.Read(buffer, 0, buffer.Length));
    }

    [Fact]
    public async Task Retrieval_rejects_a_seek_past_the_declared_video_length_instead_of_reading_invalidly()
    {
        var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("clip")))
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue("video/mp4") },
                    },
                };
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        var provider = CreateProvider(handler, EnabledOptions());
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            MetadataJson: JsonSerializer.Serialize(new
            {
                providerTaskId = TaskId,
                outputUrl = "https://cdn.example.test/clip.mp4",
                contentType = "video/mp4",
                fileName = "clip.mp4",
                sizeBytes = 4,
                durationSeconds = 5,
            }));

        var output = await provider.RetrieveAsync(TaskId, status, CancellationToken.None);
        await using var stream = await output.OpenReadAsync(CancellationToken.None);
        Assert.True(stream.CanSeek, "expected the seekable response stream to expose seeking");

        // Reading back inside the window stays legal and re-arms the over-read probe.
        stream.Position = 1;
        var slice = new byte[2];
        Assert.Equal(2, await stream.ReadAsync(slice, 0, 2));
        Assert.Equal("li", Encoding.UTF8.GetString(slice));

        var pastEnd = Assert.Throws<MovieVideoProviderOutputException>(() => stream.Position = 5);
        Assert.NotNull(pastEnd);
        Assert.Throws<MovieVideoProviderOutputException>(() => stream.Seek(9, SeekOrigin.Begin));
    }

    [Fact]
    public async Task Retrieval_disposes_response_when_opening_the_response_stream_fails()
    {
        var content = new StreamOpenFailureContent();
        var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        var provider = CreateProvider(handler, EnabledOptions());
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            MetadataJson: JsonSerializer.Serialize(new
            {
                providerTaskId = TaskId,
                outputUrl = "https://cdn.example.test/clip.mp4",
                contentType = "video/mp4",
                fileName = "clip.mp4",
                sizeBytes = 4,
                durationSeconds = 5,
            }));

        var output = await provider.RetrieveAsync(TaskId, status, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => output.OpenReadAsync(CancellationToken.None));

        Assert.True(content.WasDisposed);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Retrieval_disposes_response_even_when_inner_stream_async_disposal_fails()
    {
        var content = new TrackingStreamContent(new AsyncDisposeFailureStream(Encoding.UTF8.GetBytes("clip")));
        var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "cdn.example.test")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        var provider = CreateProvider(handler, EnabledOptions());
        var status = new MovieVideoProviderStatus(
            MovieVideoProviderJobStatus.Succeeded,
            100,
            MetadataJson: JsonSerializer.Serialize(new
            {
                providerTaskId = TaskId,
                outputUrl = "https://cdn.example.test/clip.mp4",
                contentType = "video/mp4",
                fileName = "clip.mp4",
                sizeBytes = 4,
                durationSeconds = 5,
            }));

        var output = await provider.RetrieveAsync(TaskId, status, CancellationToken.None);
        var stream = await output.OpenReadAsync(CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => stream.DisposeAsync().AsTask());

        Assert.True(content.WasDisposed);
        Assert.Single(handler.Requests);
    }

    private static ManusMovieVideoProvider CreateProvider(HttpMessageHandler handler, MovieVideoOptions options) =>
        new(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.manus.ai/") },
            Options.Create(options),
            NullLogger<ManusMovieVideoProvider>.Instance,
            // The *.example.test production bypass is gone (PR #358 review): reserved names now
            // flow through the resolver exactly like real hostnames, and adapter tests carry this
            // test-only fake declaring their deterministic hosts public instead.
            new ProviderUrlPolicy(new PublicTestHostResolver()));

    // Test-only name table: every hostname the fixture uses (assets.example.test,
    // cdn.example.test) answers with one deterministic public address, so the tests stay
    // independent of live DNS without production code granting any name a free pass.
    private sealed class PublicTestHostResolver : IProviderHostResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>(new[] { IPAddress.Parse("93.184.216.34") });
    }

    private static MovieVideoOptions EnabledOptions() => new()
    {
        Enabled = true,
        ProviderKey = "manus",
        ProviderTimeoutSeconds = 15,
        MaxOutputBytes = 1024,
        MaxTransientRetries = 0,
        Manus = new ManusMovieVideoOptions
        {
            Enabled = true,
            ApiKey = "synthetic-manus-token",
            ApiBaseUrl = "https://api.manus.ai/",
            AgentProfile = "standard",
            CreditUsdPerCredit = 0.025m,
            MaxPromptCharacters = 12_000,
            MaxTaskMessages = 50,
        },
    };

    private static MovieVideoGenerationRequest Request(
        string aspectRatio = "16:9",
        string? sourceImageUri = null) => new(
            MovieStudioOperations.SceneClip,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "A camera moves slowly through a sunlit forest.",
            5,
            aspectRatio,
            "cinematic",
            "en",
            "No text overlays.",
            "Visual language: natural light",
            "Scene: forest",
            "Shot: slow dolly",
            sourceImageUri);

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

    private sealed class StreamOpenFailureContent : HttpContent
    {
        public bool WasDisposed { get; private set; }

        public StreamOpenFailureContent() => Headers.ContentType = new MediaTypeHeaderValue("video/mp4");

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromException<Stream>(new IOException("synthetic stream-open failure"));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new IOException("synthetic stream-open failure"));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(new IOException("synthetic stream-open failure"));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingStreamContent : HttpContent
    {
        private readonly Stream stream;
        public bool WasDisposed { get; private set; }

        public TrackingStreamContent(Stream stream)
        {
            this.stream = stream;
            Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(stream);

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => Task.FromResult(stream);

        protected override Task SerializeToStreamAsync(Stream destination, TransportContext? context) => stream.CopyToAsync(destination);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class AsyncDisposeFailureStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask DisposeAsync()
        {
            base.Dispose();
            return ValueTask.FromException(new IOException("synthetic stream-disposal failure"));
        }
    }

    private sealed class ChunkedVideoContent : HttpContent
    {
        private readonly byte[] bytes;

        public ChunkedVideoContent(byte[] bytes, string contentType)
        {
            this.bytes = bytes;
            Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Content is not null)
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return responseFactory(request);
        }
    }
}
