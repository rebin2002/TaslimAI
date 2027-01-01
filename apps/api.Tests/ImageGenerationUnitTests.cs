using System.Net.Http.Json;
using System.Net;
using System.Net.Http;
using System.Text;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Images;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ImageGenerationUnitTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public void Prompt_builder_preserves_exact_text_and_does_not_add_personal_context()
    {
        var builder = new TaslimImagePromptBuilder();
        var result = builder.Build(new ImageGenerationInput(
            "A clean product hero for a ceramic cup.",
            "product",
            "landscape",
            "high",
            "Cup hero",
            "calm",
            "soft stone background",
            "Taslim",
            null,
            null));

        Assert.Contains("A clean product hero for a ceramic cup.", result.Prompt);
        Assert.Contains("Render exactly this requested text inside the image: \"Taslim\".", result.Prompt);
        Assert.Contains("landscape", result.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("memory", result.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("provider", result.Prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Capability_validation_rejects_requests_the_selected_provider_cannot_execute()
    {
        var capabilities = new ImageGenerationCapabilities(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ImageGenerationValues.Square },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ImageGenerationValues.Standard },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "image/png" },
            false,
            1);
        var request = new ImageGenerationInput("A test image", "auto", "portrait", "standard", null, null, null, null, null, null);

        var exception = Assert.Throws<ImageRequestValidationException>(() => ImageGenerationRequestValidator.Validate(request, new ImageGenerationOptions(), capabilities));

        Assert.Equal("IMAGE_ASPECT_RATIO_UNSUPPORTED", exception.Code);
    }

    [Theory]
    [InlineData("mood", 121)]
    [InlineData("background", 241)]
    [InlineData("text in image", 501)]
    public async Task Handler_rejects_oversized_persisted_optional_fields_before_provider_call(string field, int length)
    {
        var request = new ImageGenerationInput(
            "A test image",
            "auto",
            "square",
            "standard",
            null,
            field == "mood" ? new string('m', length) : null,
            field == "background" ? new string('b', length) : null,
            field == "text in image" ? new string('t', length) : null,
            null,
            null);
        var provider = new CountingImageProvider();
        var handler = new ImageGenerationJobHandler(
            [provider],
            new TaslimImagePromptBuilder(),
            Options.Create(new ImageGenerationOptions { Enabled = true, ProviderKey = provider.Key }),
            NullLogger<ImageGenerationJobHandler>.Instance);
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            JobType = GenerationJobTypes.ImageGenerate,
            InputJson = System.Text.Json.JsonSerializer.Serialize(request),
        };

        var exception = await Assert.ThrowsAsync<ImageRequestValidationException>(() => handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.ImageRequestInvalid, exception.Code);
        Assert.Contains(field, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public void Image_binary_inspector_accepts_png_and_rejects_non_image_payloads()
    {
        var info = ImageBinaryInspector.Read(Png);
        Assert.NotNull(info);
        Assert.Equal("image/png", info.ContentType);
        Assert.Equal(1, info.Width);
        Assert.Equal(1, info.Height);
        Assert.Null(ImageBinaryInspector.Read("<html>error</html>"u8));
    }

    [Fact]
    public async Task Handler_rejects_invalid_provider_output_before_returning_success()
    {
        var handler = new ImageGenerationJobHandler(
            [new InvalidImageProvider()],
            new TaslimImagePromptBuilder(),
            Options.Create(new ImageGenerationOptions { Enabled = true }),
            NullLogger<ImageGenerationJobHandler>.Instance);
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            JobType = GenerationJobTypes.ImageGenerate,
            InputJson = System.Text.Json.JsonSerializer.Serialize(new ImageGenerationInput("A test image", "auto", "square", "standard", null, null, null, null, null, null)),
        };

        await Assert.ThrowsAsync<ImageOutputInvalidException>(() => handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None));
    }

    [Fact]
    public async Task OpenAi_provider_uses_standard_output_tokens_when_image_details_are_absent()
    {
        var png = Convert.ToBase64String(Png);
        using var httpClient = new HttpClient(new StubImageResponseHandler($"{{\"data\":[{{\"b64_json\":\"{png}\"}}],\"usage\":{{\"input_tokens\":139,\"output_tokens\":439,\"input_tokens_details\":{{\"text_tokens\":139,\"image_tokens\":0}}}}}}"))
        {
            BaseAddress = new Uri("https://example.test/"),
        };
        var aiOptions = Options.Create(new AiOptions
        {
            OpenAI = new OpenAiOptions { Enabled = true, ApiKey = "test-key", BaseUrl = "https://example.test/v1" },
        });
        var imageOptions = Options.Create(new ImageGenerationOptions
        {
            Enabled = true,
            ProviderKey = "openai",
            Model = "gpt-image-2.5-sunburst",
            Pricing = new ImagePricingOptions { TextInputUsdPerMillion = 5m, ImageOutputUsdPerMillion = 30m },
        });
        var provider = new OpenAiImageGenerationProvider(httpClient, aiOptions, imageOptions, NullLogger<OpenAiImageGenerationProvider>.Instance);
        var prompt = new TaslimImagePromptBuilder().Build(new ImageGenerationInput("A test image", "auto", "square", "standard", null, null, null, null, null, null));

        var result = await provider.GenerateAsync(new ImageGenerationInput("A test image", "auto", "square", "standard", null, null, null, null, null, null), prompt);

        Assert.Equal(139, result.Usage.InputTokens);
        Assert.Equal(439, result.Usage.OutputTokens);
        Assert.Null(result.Usage.ImageOutputTokens);
        Assert.Equal(0.013865m, result.Usage.ActualCostUsd);
        Assert.Equal(UsageCostBasis.Actual, result.Usage.CostBasis);
        Assert.True(result.Usage.LatencyMs >= 1);
    }

    [Theory]
    [InlineData("{\"data\":[{}]}")]
    [InlineData("{\"data\":[{\"b64_json\":42}]}")]
    public async Task OpenAi_provider_normalizes_malformed_success_shapes_to_safe_output_failure(string body)
    {
        using var httpClient = new HttpClient(new StubImageResponseHandler(body));
        var provider = CreateProvider(httpClient);
        var prompt = CreatePrompt();

        var exception = await Assert.ThrowsAsync<ImageOutputInvalidException>(() => provider.GenerateAsync(prompt.Request, prompt.Prompt));

        Assert.Equal("The image provider returned an invalid image.", exception.Message);
    }

    [Fact]
    public async Task OpenAi_provider_ignores_malformed_error_metadata_without_leaking_provider_exceptions()
    {
        using var httpClient = new HttpClient(new StatusImageResponseHandler(HttpStatusCode.BadGateway, "{\"error\":{\"code\":42,\"type\":[]}}"));
        var provider = CreateProvider(httpClient);
        var prompt = CreatePrompt();

        var exception = await Assert.ThrowsAsync<ImageProviderFailureException>(() => provider.GenerateAsync(prompt.Request, prompt.Prompt));

        Assert.Equal("The image provider failed.", exception.Message);
    }

    [Fact]
    public async Task OpenAi_provider_drops_negative_usage_counters_instead_of_persisting_invalid_accounting()
    {
        var png = Convert.ToBase64String(Png);
        using var httpClient = new HttpClient(new StubImageResponseHandler($"{{\"data\":[{{\"b64_json\":\"{png}\"}}],\"usage\":{{\"input_tokens\":-1,\"output_tokens\":-2}}}}"));
        var provider = CreateProvider(httpClient);
        var prompt = CreatePrompt();

        var result = await provider.GenerateAsync(prompt.Request, prompt.Prompt);

        Assert.Null(result.Usage.InputTokens);
        Assert.Null(result.Usage.OutputTokens);
        Assert.Equal(UsageCostBasis.Estimated, result.Usage.CostBasis);
    }

    [Fact]
    public async Task OpenAi_provider_sends_one_billable_submission_with_a_stable_idempotency_key()
    {
        var handler = new RecordingImageResponseHandler(Png);
        using var httpClient = new HttpClient(handler);
        var provider = CreateProvider(httpClient);
        var prompt = CreatePrompt(generationJobId: Guid.Parse("11111111-1111-1111-1111-111111111111"));

        await Assert.ThrowsAsync<ImageProviderUnavailableException>(() => provider.GenerateAsync(prompt.Request, prompt.Prompt));

        Assert.Single(handler.IdempotencyKeys);
        Assert.All(handler.IdempotencyKeys, key => Assert.Equal("taslim-image-11111111111111111111111111111111", key));
        Assert.Equal("gpt-image-2.5-sunburst", handler.Model);
    }

    [Fact]
    public async Task OpenAi_provider_maps_timeout_to_safe_timeout_exception()
    {
        using var httpClient = new HttpClient(new BlockingImageResponseHandler());
        var provider = CreateProvider(httpClient, timeoutSeconds: 1);
        var prompt = CreatePrompt();

        await Assert.ThrowsAsync<ImageProviderTimeoutException>(() => provider.GenerateAsync(prompt.Request, prompt.Prompt));
    }

    [Fact]
    public async Task OpenAi_provider_preserves_caller_cancellation()
    {
        using var httpClient = new HttpClient(new BlockingImageResponseHandler());
        var provider = CreateProvider(httpClient, timeoutSeconds: 2);
        var prompt = CreatePrompt();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GenerateAsync(prompt.Request, prompt.Prompt, cancellation.Token));
    }

    [Fact]
    public async Task OpenAi_provider_retries_transient_network_failure_then_returns_safe_unavailable_error()
    {
        using var httpClient = new HttpClient(new ThrowingImageResponseHandler());
        var provider = CreateProvider(httpClient);
        var prompt = CreatePrompt();

        await Assert.ThrowsAsync<ImageProviderUnavailableException>(() => provider.GenerateAsync(prompt.Request, prompt.Prompt));
    }

    [Fact]
    public async Task OpenAi_provider_retries_rate_limit_then_returns_safe_rate_limit_error()
    {
        using var httpClient = new HttpClient(new StatusImageResponseHandler(HttpStatusCode.TooManyRequests, "{\"error\":{\"code\":\"rate_limit_exceeded\",\"message\":\"sensitive upstream text\"}}"));
        var provider = CreateProvider(httpClient);
        var prompt = CreatePrompt();

        await Assert.ThrowsAsync<ImageProviderRateLimitException>(() => provider.GenerateAsync(prompt.Request, prompt.Prompt));
    }

    private static (ImageGenerationInput Request, ImagePromptBuildResult Prompt) CreatePrompt(Guid? generationJobId = null)
    {
        var request = new ImageGenerationInput("A test image", "auto", "square", "standard", null, null, null, null, null, null, generationJobId);
        return (request, new TaslimImagePromptBuilder().Build(request));
    }

    private static OpenAiImageGenerationProvider CreateProvider(HttpClient client, int timeoutSeconds = 10) => new(
        client,
        Options.Create(new AiOptions { OpenAI = new OpenAiOptions { Enabled = true, ApiKey = "test-key", BaseUrl = "https://example.test/v1" } }),
        Options.Create(new ImageGenerationOptions { Enabled = true, ProviderKey = "openai", Model = "gpt-image-2.5-sunburst", ProviderTimeoutSeconds = timeoutSeconds }),
        NullLogger<OpenAiImageGenerationProvider>.Instance);

    private sealed class InvalidImageProvider : IImageGenerationProvider, IImageGenerationProviderReadiness
    {
        public string Key => "openai";
        public bool IsAvailable => true;
        public Task<ImageProviderResult> GenerateAsync(ImageGenerationInput request, ImagePromptBuildResult prompt, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ImageProviderResult("not-an-image"u8.ToArray(), "text/plain", "txt", null, null, new ImageProviderUsage(null, null, null, null, 0m)));
    }

    private sealed class CountingImageProvider : IImageGenerationProvider, IImageGenerationProviderReadiness
    {
        public string Key => "counting-image";
        public bool IsAvailable => true;
        public int CallCount { get; private set; }

        public Task<ImageProviderResult> GenerateAsync(ImageGenerationInput request, ImagePromptBuildResult prompt, CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("The provider must not be called for an invalid persisted request.");
        }
    }

    [Fact]
    public async Task Approved_photo_is_posted_as_the_edit_image_with_the_shot_directions()
    {
        using var http = new HttpClient(new PhotoEditHandler());
        var provider = CreateProvider(http);
        var input = new ImageGenerationInput("Place the refrigerator beside the kitchen island.", "product", "landscape", "standard",
            null, null, null, null, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())
            { ReferenceImage = new ImageReferenceContent(Png, "image/png", "png") };
        var result = await provider.GenerateAsync(input, new TaslimImagePromptBuilder().Build(input));
        Assert.Equal(Png, result.Content.ToArray());
        Assert.DoesNotContain(Convert.ToBase64String(Png), System.Text.Json.JsonSerializer.Serialize(input));
    }

    [Fact]
    public async Task Movie_source_frame_posts_both_cast_photos_in_prompt_order()
    {
        using var http = new HttpClient(new PhotoEditHandler(expectCast: true));
        var input = new ImageGenerationInput("Image 1 is Aram. Image 2 is Shilan. Show both entering the garage.", "product", "landscape", "standard",
            null, null, null, null, Guid.NewGuid(), null, Guid.NewGuid())
        {
            MovieCastAssetIds = [Guid.NewGuid(), Guid.NewGuid()],
            CastImages = [new(Png, "image/png", "png"), new([1, 2, 3], "image/jpeg", "jpeg")],
        };
        await CreateProvider(http).GenerateAsync(input, new TaslimImagePromptBuilder().Build(input));
    }

    private sealed class PhotoEditHandler(bool expectCast = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/images/edits", request.RequestUri!.AbsolutePath);
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            if (expectCast)
            {
                var photos = form.Where(part => part.Headers.ContentDisposition!.Name!.Trim('"') == "image[]").ToArray();
                Assert.Equal(2, photos.Length);
                Assert.Equal(Png, await photos[0].ReadAsByteArrayAsync(token));
                Assert.Equal(new byte[] { 1, 2, 3 }, await photos[1].ReadAsByteArrayAsync(token));
                var directions = form.Single(part => part.Headers.ContentDisposition!.Name!.Trim('"') == "prompt");
                Assert.Contains("Image 1 is Aram. Image 2 is Shilan.", await directions.ReadAsStringAsync(token));
            }
            else
            {
                var parts = form.ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                Assert.Equal(Png, await parts["image"].ReadAsByteArrayAsync(token));
                Assert.Equal("image/png", parts["image"].Headers.ContentType!.MediaType);
                Assert.Contains("refrigerator beside the kitchen island", await parts["prompt"].ReadAsStringAsync(token));
                Assert.Equal("1536x1024", await parts["size"].ReadAsStringAsync(token));
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { data = new[] { new { b64_json = Convert.ToBase64String(Png) } } }),
            };
        }
    }

    private sealed class StubImageResponseHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class RecordingImageResponseHandler(byte[] png) : HttpMessageHandler
    {
        public List<string> IdempotencyKeys { get; } = [];
        public string? Model { get; private set; }
        private bool firstAttempt = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            IdempotencyKeys.Add(request.Headers.GetValues("Idempotency-Key").Single());
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Model = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("model").GetString();
            if (firstAttempt)
            {
                firstAttempt = false;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":{\"code\":\"temporarily_unavailable\"}}", Encoding.UTF8, "application/json"),
                };
            }
            var encoded = Convert.ToBase64String(png);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"data\":[{{\"b64_json\":\"{encoded}\"}}]}}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class BlockingImageResponseHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ThrowingImageResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("sensitive upstream error"));
    }

    private sealed class StatusImageResponseHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }
}
