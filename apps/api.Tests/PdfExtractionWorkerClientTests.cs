using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using FileSettings = Taslim.Api.Files.FileOptions;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class PdfExtractionWorkerClientTests
{
    [Fact]
    public void Worker_is_opt_in_with_the_staged_client_budget()
    {
        var settings = new PdfExtractionWorkerOptions();
        Assert.False(settings.Enabled);
        Assert.Equal(20_000, settings.TimeoutMilliseconds);
    }

    [Fact]
    public async Task Configured_worker_receives_bounded_benign_pdf_larger_than_256_kib_and_preserves_contract()
    {
        var pdf = CreateSyntheticPdf(1_394_606);
        var handler = new RecordingWorkerHandler((_, _) => Task.FromResult(WorkerResponse("Worker extracted text.")));
        using var services = CreateServices(enabled: true, handler);
        var extractor = services.GetRequiredService<IFileContentExtractor>();
        await using var source = new MemoryStream(pdf, writable: false);

        var result = await extractor.ExtractAsync(".pdf", source);

        Assert.Equal(FileExtractionStatus.Ready, result.Status);
        Assert.Equal("Worker extracted text.", result.ExtractedText);
        Assert.False(result.TrustedPdfPageLabels);
        Assert.Equal(result.ExtractedText!.Length, result.ExtractedTextLength);
        Assert.Equal("{\"kind\":\"pdf\",\"bounded\":false }", result.MetadataJson);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(new Uri("http://pdf-worker.test/v1/extract"), handler.RequestUri);
        Assert.Equal("application/pdf", handler.ContentType);
        Assert.Equal(pdf.Length, handler.RequestBody!.Length);
        Assert.Equal(pdf, handler.RequestBody);
        Assert.True(source.CanRead, "The client must not dispose the caller-owned PDF stream.");
        Assert.False(handler.HasAuthorizationHeader);
        Assert.False(handler.HasCookieHeader);
        Assert.DoesNotContain("X-User-Id", handler.RequestHeaderNames);
        Assert.DoesNotContain("X-Workspace-Id", handler.RequestHeaderNames);
        Assert.DoesNotContain("X-Presigned-Url", handler.RequestHeaderNames);
    }

    [Theory]
    [InlineData("escaped-v1", true)]
    [InlineData("old", false)]
    public async Task Page_evidence_requires_explicit_worker_format(string format, bool trusted)
    {
        var handler = new RecordingWorkerHandler((_, _) =>
        {
            var response = WorkerResponse("[Page 1]\nResearch methods.");
            response.Headers.Add("X-Taslim-Pdf-Page-Format", format);
            return Task.FromResult(response);
        });
        using var services = CreateServices(enabled: true, handler);
        var extractor = services.GetRequiredService<IFileContentExtractor>();
        await using var source = new MemoryStream(CreateSyntheticPdf(4096), writable: false);
        var result = await extractor.ExtractAsync(".pdf", source);
        Assert.Equal(FileExtractionStatus.Ready, result.Status);
        Assert.Equal(trusted, result.TrustedPdfPageLabels);
    }

    [Fact]
    public async Task Worker_transport_failure_is_terminal_and_never_falls_back_to_in_process_parser()
    {
        var handler = new RecordingWorkerHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var services = CreateServices(enabled: true, handler);
        var extractor = services.GetRequiredService<IFileContentExtractor>();
        await using var source = new MemoryStream(CreateSyntheticPdf(4096), writable: false);

        var result = await extractor.ExtractAsync(".pdf", source);

        Assert.Equal(FileExtractionStatus.Failed, result.Status);
        Assert.Equal("EXTRACTION_FAILED", result.FailureCode);
        Assert.Null(result.ExtractedText);
        Assert.Equal(1, handler.RequestCount);
        // The synthetic PDF is valid. A successful local extraction here would mean a worker error
        // silently returned to PdfPig, which is expressly not an allowed fallback.
    }

    [Fact]
    public async Task Worker_remains_opt_in_and_non_pdf_files_keep_the_existing_extractor_path()
    {
        var disabledHandler = new RecordingWorkerHandler((_, _) => throw new InvalidOperationException("Disabled worker should not be called."));
        using (var disabledServices = CreateServices(enabled: false, disabledHandler))
        {
            var extractor = disabledServices.GetRequiredService<IFileContentExtractor>();
            await using var pdf = new MemoryStream(CreateSyntheticPdf(4096), writable: false);
            var legacyResult = await extractor.ExtractAsync(".pdf", pdf);
            Assert.Equal(FileExtractionStatus.Ready, legacyResult.Status);
            Assert.Contains("Synthetic PDF text", legacyResult.ExtractedText);
            Assert.Equal(0, disabledHandler.RequestCount);
        }

        var enabledHandler = new RecordingWorkerHandler((_, _) => throw new InvalidOperationException("Non-PDF content must not call the worker."));
        using var enabledServices = CreateServices(enabled: true, enabledHandler);
        var enabledExtractor = enabledServices.GetRequiredService<IFileContentExtractor>();
        await using var text = new MemoryStream(Encoding.UTF8.GetBytes("legacy text\r\nkept"), writable: false);
        var textResult = await enabledExtractor.ExtractAsync(".txt", text);
        Assert.Equal(FileExtractionStatus.Ready, textResult.Status);
        Assert.Equal("legacy text\nkept", textResult.ExtractedText);
        Assert.Equal(0, enabledHandler.RequestCount);
    }

    [Fact]
    public async Task Configured_upload_and_output_bounds_are_preserved()
    {
        var noCallHandler = new RecordingWorkerHandler((_, _) => throw new InvalidOperationException("Over-limit bytes must not be sent."));
        using (var services = CreateServices(enabled: true, noCallHandler, maxFileBytes: 128))
        {
            var extractor = services.GetRequiredService<IFileContentExtractor>();
            await using var tooLarge = new MemoryStream(new byte[129], writable: false);
            var failed = await extractor.ExtractAsync(".pdf", tooLarge);
            Assert.Equal(FileExtractionStatus.Failed, failed.Status);
            Assert.Equal("EXTRACTION_FAILED", failed.FailureCode);
            Assert.Equal(0, noCallHandler.RequestCount);
        }

        var longText = new string('x', 2_000);
        var responseHandler = new RecordingWorkerHandler((_, _) => Task.FromResult(WorkerResponse(longText)));
        using var boundedServices = CreateServices(enabled: true, responseHandler, maxExtractedCharacters: 1_000);
        var boundedExtractor = boundedServices.GetRequiredService<IFileContentExtractor>();
        await using var pdf = new MemoryStream(CreateSyntheticPdf(8192), writable: false);
        var boundedResult = await boundedExtractor.ExtractAsync(".pdf", pdf);
        Assert.Equal(FileExtractionStatus.Ready, boundedResult.Status);
        Assert.True(boundedResult.ExtractedTextLength <= 1_000);
        Assert.Contains("[Document content truncated for context safety.]", boundedResult.ExtractedText);
        Assert.Contains("\"bounded\":true", boundedResult.MetadataJson);

        var alreadyBoundedHandler = new RecordingWorkerHandler((_, _) => Task.FromResult(WorkerResponse("Worker-side bounded text.", bounded: true)));
        using var alreadyBoundedServices = CreateServices(enabled: true, alreadyBoundedHandler, maxExtractedCharacters: 10_000);
        var alreadyBoundedExtractor = alreadyBoundedServices.GetRequiredService<IFileContentExtractor>();
        await using var alreadyBoundedPdf = new MemoryStream(CreateSyntheticPdf(8192), writable: false);
        var alreadyBoundedResult = await alreadyBoundedExtractor.ExtractAsync(".pdf", alreadyBoundedPdf);
        Assert.Equal(FileExtractionStatus.Ready, alreadyBoundedResult.Status);
        Assert.Contains("\"bounded\":true", alreadyBoundedResult.MetadataJson);
    }

    [Fact]
    public async Task Malformed_worker_schema_and_redirect_status_fail_closed()
    {
        var malformed = new RecordingWorkerHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":\"Ready\",\"extractedText\":\"unvalidated\"}", Encoding.UTF8, "application/json"),
        }));
        using (var services = CreateServices(enabled: true, malformed))
        {
            var extractor = services.GetRequiredService<IFileContentExtractor>();
            await using var pdf = new MemoryStream(CreateSyntheticPdf(4096), writable: false);
            var result = await extractor.ExtractAsync(".pdf", pdf);
            Assert.Equal(FileExtractionStatus.Failed, result.Status);
            Assert.Equal("EXTRACTION_FAILED", result.FailureCode);
            Assert.Equal(1, malformed.RequestCount);
        }

        var redirect = new RecordingWorkerHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://unexpected.example/v1/extract");
            return Task.FromResult(response);
        });
        using var redirectServices = CreateServices(enabled: true, redirect);
        var redirectExtractor = redirectServices.GetRequiredService<IFileContentExtractor>();
        await using var redirectPdf = new MemoryStream(CreateSyntheticPdf(4096), writable: false);
        var redirectResult = await redirectExtractor.ExtractAsync(".pdf", redirectPdf);
        Assert.Equal(FileExtractionStatus.Failed, redirectResult.Status);
        Assert.Equal(1, redirect.RequestCount);
    }

    [Fact]
    public async Task Missing_trusted_service_address_and_oversized_worker_response_fail_closed()
    {
        var noAddressHandler = new RecordingWorkerHandler((_, _) => throw new InvalidOperationException("No destination is configured."));
        using (var noAddressServices = CreateServices(enabled: true, noAddressHandler, baseAddress: null))
        {
            var extractor = noAddressServices.GetRequiredService<IFileContentExtractor>();
            await using var pdf = new MemoryStream(CreateSyntheticPdf(4096), writable: false);
            var result = await extractor.ExtractAsync(".pdf", pdf);
            Assert.Equal(FileExtractionStatus.Failed, result.Status);
            Assert.Equal("EXTRACTION_FAILED", result.FailureCode);
            Assert.Equal(0, noAddressHandler.RequestCount);
        }

        var oversizedResponseHandler = new RecordingWorkerHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[8 * 1024 * 1024 + 1]),
        }));
        using var oversizedServices = CreateServices(enabled: true, oversizedResponseHandler);
        var oversizedExtractor = oversizedServices.GetRequiredService<IFileContentExtractor>();
        await using var oversizedPdf = new MemoryStream(CreateSyntheticPdf(4096), writable: false);
        var oversizedResult = await oversizedExtractor.ExtractAsync(".pdf", oversizedPdf);
        Assert.Equal(FileExtractionStatus.Failed, oversizedResult.Status);
        Assert.Equal("EXTRACTION_FAILED", oversizedResult.FailureCode);
        Assert.Equal(1, oversizedResponseHandler.RequestCount);
    }

    [Fact]
    public async Task Nonseekable_pdf_readback_obeys_worker_deadline_before_first_byte()
    {
        var handler = new RecordingWorkerHandler((_, _) => Task.FromResult(WorkerResponse("Hello")));
        using var services = CreateServices(enabled: true, handler, timeoutMilliseconds: 100);
        var extractor = services.GetRequiredService<IFileContentExtractor>();
        var input = new System.IO.Pipelines.Pipe();
        await using var source = input.Reader.AsStream();
        try
        {
            var result = await extractor.ExtractAsync(".pdf", source).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(FileExtractionStatus.Failed, result.Status);
            Assert.Equal("EXTRACTION_FAILED", result.FailureCode);
            Assert.Equal(0, handler.RequestCount);
        }
        finally
        {
            await input.Writer.CompleteAsync();
        }
    }

    [PdfWorkerContainerFact]
    public async Task Configured_api_extracts_supported_pdf_sizes_through_private_worker_container()
    {
        var endpoint = Environment.GetEnvironmentVariable("TASLIM_TEST_PDF_WORKER_ENDPOINT")!;
        using var services = CreateServices(enabled: true, handler: null, baseAddress: endpoint);
        var extractor = services.GetRequiredService<IFileContentExtractor>();
        foreach (var size in new[] { 1_394_606, 25 * 1024 * 1024 - 1024 })
        {
            await using var input = new MemoryStream(CreateSyntheticPdf(size), writable: false);
            var result = await extractor.ExtractAsync(".pdf", input);
            Assert.Equal(FileExtractionStatus.Ready, result.Status);
            Assert.Contains("[Page 1]", result.ExtractedText);
            Assert.Equal(result.ExtractedText!.Length, result.ExtractedTextLength);
        }
    }

    private sealed class PdfWorkerContainerFactAttribute : FactAttribute
    {
        public PdfWorkerContainerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASLIM_TEST_PDF_WORKER_ENDPOINT")))
                Skip = "Requires the disposable PDF worker container supplied by CI.";
        }
    }

    [Fact]
    public async Task Worker_timeout_fails_closed_and_caller_cancellation_is_preserved()
    {
        var handler = new RecordingWorkerHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return WorkerResponse("unreachable");
        });
        using var services = CreateServices(enabled: true, handler, timeoutMilliseconds: 100);
        var extractor = services.GetRequiredService<IFileContentExtractor>();
        await using var pdf = new MemoryStream(CreateSyntheticPdf(4096), writable: false);

        var timedOut = await extractor.ExtractAsync(".pdf", pdf);
        Assert.Equal(FileExtractionStatus.Failed, timedOut.Status);
        Assert.Equal("EXTRACTION_FAILED", timedOut.FailureCode);
        Assert.Equal(1, handler.RequestCount);

        using var callerCancellation = new CancellationTokenSource();
        callerCancellation.Cancel();
        await using var cancelledPdf = new MemoryStream(CreateSyntheticPdf(4096), writable: false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => extractor.ExtractAsync(".pdf", cancelledPdf, callerCancellation.Token));
    }

    [Fact]
    public void Production_primary_handler_disables_redirects_cookies_proxy_and_credentials()
    {
        using var handler = PdfExtractionWorkerClient.CreateSafeHttpMessageHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Credentials);
        Assert.False(handler.PreAuthenticate);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Equal(8, handler.MaxConnectionsPerServer);
    }

    [Fact]
    public async Task Empty_worker_result_preserves_the_existing_extraction_empty_contract()
    {
        var handler = new RecordingWorkerHandler((_, _) => Task.FromResult(WorkerResponse(string.Empty)));
        using var services = CreateServices(enabled: true, handler);
        var extractor = services.GetRequiredService<IFileContentExtractor>();
        await using var pdf = new MemoryStream(CreateSyntheticPdf(4096), writable: false);

        var result = await extractor.ExtractAsync(".pdf", pdf);

        Assert.Equal(FileExtractionStatus.Failed, result.Status);
        Assert.Equal("EXTRACTION_EMPTY", result.FailureCode);
        Assert.Equal("{\"kind\":\"pdf\"}", result.MetadataJson);
        Assert.Equal(1, handler.RequestCount);
    }

    private static ServiceProvider CreateServices(
        bool enabled,
        RecordingWorkerHandler? handler,
        long maxFileBytes = FileSettings.MaxUserUploadFileSizeBytes,
        int maxExtractedCharacters = 80_000,
        int timeoutMilliseconds = PdfExtractionWorkerOptions.DefaultTimeoutMilliseconds,
        string? baseAddress = "http://pdf-worker.test")
    {
        var configurationValues = new Dictionary<string, string?>
        {
            [$"{PdfExtractionWorkerOptions.SectionName}:Enabled"] = enabled.ToString(),
            [$"{PdfExtractionWorkerOptions.SectionName}:TimeoutMilliseconds"] = timeoutMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (baseAddress is not null)
            configurationValues[$"{PdfExtractionWorkerOptions.SectionName}:BaseAddress"] = baseAddress;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(configurationValues).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<FileSettings>(options =>
        {
            options.MaxFileSizeBytes = maxFileBytes;
            options.MaxExtractedTextCharacters = maxExtractedCharacters;
        });
        services.AddPdfExtractionWorker(configuration);
        if (handler is not null)
            services.Configure<HttpClientFactoryOptions>(PdfExtractionWorkerClient.HttpClientName, options =>
                options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = handler));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static HttpResponseMessage WorkerResponse(string extractedText, bool bounded = false)
    {
        var response = new
        {
            status = "Ready",
            extractedText,
            extractedTextLength = extractedText.Length,
            metadataJson = $"{{\"kind\":\"pdf\",\"bounded\":{bounded.ToString().ToLowerInvariant()}}}",
            failureCode = (string?)null,
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json"),
        };
    }

    private static byte[] CreateSyntheticPdf(int targetSizeBytes)
    {
        const string content = "BT /F1 12 Tf 20 250 Td (Synthetic PDF text) Tj ET\n";
        var objects = new[]
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>\nendobj\n",
            $"4 0 obj\n<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}endstream\nendobj\n",
            "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n",
        };

        using var prefixStream = new MemoryStream();
        WriteAscii(prefixStream, "%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        foreach (var pdfObject in objects)
        {
            offsets.Add(prefixStream.Position);
            WriteAscii(prefixStream, pdfObject);
        }

        var prefix = prefixStream.ToArray();
        long padding = targetSizeBytes - prefix.Length;
        byte[] suffix = [];
        for (var attempt = 0; attempt < 8; attempt++)
        {
            suffix = BuildXrefAndTrailer(prefix.Length + padding, offsets);
            var nextPadding = targetSizeBytes - prefix.Length - suffix.Length;
            if (nextPadding == padding) break;
            padding = nextPadding;
        }
        if (padding < 0) throw new ArgumentOutOfRangeException(nameof(targetSizeBytes));
        suffix = BuildXrefAndTrailer(prefix.Length + padding, offsets);
        if (prefix.Length + padding + suffix.Length != targetSizeBytes)
            throw new InvalidOperationException("Could not size the synthetic PDF exactly.");

        using var output = new MemoryStream(targetSizeBytes);
        output.Write(prefix);
        var padBuffer = Enumerable.Repeat((byte)' ', 64 * 1024).ToArray();
        while (padding > 0)
        {
            var write = (int)Math.Min(padBuffer.Length, padding);
            output.Write(padBuffer, 0, write);
            padding -= write;
        }
        output.Write(suffix);
        return output.ToArray();
    }

    private static byte[] BuildXrefAndTrailer(long xrefOffset, IReadOnlyList<long> offsets)
    {
        var builder = new StringBuilder();
        builder.Append("xref\n0 6\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1))
            builder.Append(offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        builder.Append("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n")
            .Append(xrefOffset.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }

    private static void WriteAscii(Stream stream, string value) => stream.Write(Encoding.ASCII.GetBytes(value));

    private sealed class RecordingWorkerHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responseFactory) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string? ContentType { get; private set; }
        public byte[]? RequestBody { get; private set; }
        public bool HasAuthorizationHeader { get; private set; }
        public bool HasCookieHeader { get; private set; }
        public string[] RequestHeaderNames { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Method = request.Method;
            RequestUri = request.RequestUri;
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            HasAuthorizationHeader = request.Headers.Authorization is not null;
            HasCookieHeader = request.Headers.Contains("Cookie");
            RequestHeaderNames = request.Headers.Select(header => header.Key)
                .Concat(request.Content?.Headers.Select(header => header.Key) ?? [])
                .ToArray();
            RequestBody = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return await responseFactory(request, cancellationToken);
        }
    }
}
