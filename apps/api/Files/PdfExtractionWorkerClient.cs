using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;

namespace Taslim.Api.Files;

/// <summary>
/// The isolated PDF extraction service is opt-in. The API uses its in-process parser by default.
/// Deployment configuration supplies the private service address. The API deadline includes
/// transferring the document and reading the response after the worker's 10-second deadline.
/// </summary>
public sealed class PdfExtractionWorkerOptions
{
    public const string SectionName = "PdfExtractionWorker";
    public const int DefaultTimeoutMilliseconds = 20_000;

    public bool Enabled { get; set; }
    public string? BaseAddress { get; set; }
    public int TimeoutMilliseconds { get; set; } = DefaultTimeoutMilliseconds;
}

public sealed class PdfExtractionBusyException() : Exception("PDF processing is busy.");

public interface IPdfExtractionWorkerClient
{
    Task<FileExtractionResult> ExtractAsync(Stream pdfContent, long maximumInputBytes, CancellationToken cancellationToken = default);
}

/// <summary>
/// Private, bounded client for the isolated PDF worker. It sends only raw PDF bytes to the
/// configured service's fixed /v1/extract route and never propagates request identity or headers.
/// </summary>
public sealed class PdfExtractionWorkerClient(
    IHttpClientFactory httpClientFactory,
    IOptions<PdfExtractionWorkerOptions> options) : IPdfExtractionWorkerClient
{
    public const string HttpClientName = "Taslim.PdfExtractionWorker";
    public const int MinimumTimeoutMilliseconds = 100;
    public const int MaximumTimeoutMilliseconds = 600_000;
    private const int MaximumConcurrentRequests = 8;
    private const int BufferSize = 64 * 1024;
    private const int MaximumWorkerResponseBytes = 8 * 1024 * 1024;
    private const int MaximumWorkerTextCharacters = 1_000_000;
    private readonly SemaphoreSlim requestSlots = new(MaximumConcurrentRequests, MaximumConcurrentRequests);
    private static readonly HashSet<string> ResponsePropertyNames = new(StringComparer.Ordinal)
    {
        "status", "extractedText", "extractedTextLength", "metadataJson", "failureCode",
    };

    public async Task<FileExtractionResult> ExtractAsync(
        Stream pdfContent,
        long maximumInputBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdfContent);
        cancellationToken.ThrowIfCancellationRequested();

        var settings = options.Value;
        var boundedInputBytes = Math.Min(maximumInputBytes, FileOptions.MaxUserUploadFileSizeBytes);
        if (!settings.Enabled
            || settings.TimeoutMilliseconds is < MinimumTimeoutMilliseconds or > MaximumTimeoutMilliseconds
            || boundedInputBytes <= 0
            || !TryGetEndpoint(settings.BaseAddress, out var endpoint))
            return Failed();

        if (!requestSlots.Wait(0)) throw new PdfExtractionBusyException();
        using var requestSlot = new SemaphoreLease(requestSlots);
        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(settings.TimeoutMilliseconds));
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

        try
        {
            using var prepared = await PrepareBoundedContentAsync(pdfContent, boundedInputBytes, linkedSource.Token);
            if (prepared is null) return Failed();

            using var client = httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Clear();

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StreamContent(prepared.Stream, BufferSize);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            request.Content.Headers.ContentLength = prepared.Length;

            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                linkedSource.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new PdfExtractionBusyException();
            if (response.StatusCode != HttpStatusCode.OK)
                return Failed();

            if (response.Content.Headers.ContentLength is long responseLength
                && responseLength > MaximumWorkerResponseBytes)
                return Failed();

            await using var responseStream = await response.Content.ReadAsStreamAsync(linkedSource.Token);
            var responseBytes = await ReadBoundedResponseAsync(responseStream, linkedSource.Token);
            if (responseBytes is null) return Failed();
            var result = ParseWorkerResponse(responseBytes);
            // Older workers use the same text envelope without escaping document-supplied page labels.
            var trustedPageLabels = result.Status == FileExtractionStatus.Ready
                && response.Headers.TryGetValues("X-Taslim-Pdf-Page-Format", out var formats)
                && formats.SequenceEqual(["escaped-v1"], StringComparer.Ordinal);
            return result with { TrustedPdfPageLabels = trustedPageLabels };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Failed();
        }
        // Transport, malformed configuration, and unexpected worker/client failures are all
        // extraction failures. They are never retried through the in-process parser.
        catch (Exception exception) when (exception is not PdfExtractionBusyException
            and not OutOfMemoryException
            and not StackOverflowException
            and not AccessViolationException)
        {
            return Failed();
        }
    }

    /// <summary>
    /// Constructs the only production primary handler used by this client. Redirects, cookies,
    /// proxy use, credential lookup, and decompression are disabled to keep the outbound boundary
    /// private and deterministic.
    /// </summary>
    public static SocketsHttpHandler CreateSafeHttpMessageHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxConnectionsPerServer = MaximumConcurrentRequests,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    private static bool TryGetEndpoint(string? baseAddress, out Uri endpoint)
    {
        endpoint = null!;
        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(address.Host)
            || !string.IsNullOrEmpty(address.UserInfo)
            || address.AbsolutePath != "/"
            || !string.IsNullOrEmpty(address.Query)
            || !string.IsNullOrEmpty(address.Fragment))
            return false;

        endpoint = new Uri(address, "/v1/extract");
        return true;
    }

    private static async Task<PreparedContent?> PrepareBoundedContentAsync(
        Stream source,
        long maximumInputBytes,
        CancellationToken cancellationToken)
    {
        if (source.CanSeek)
        {
            var remaining = source.Length - source.Position;
            if (remaining <= 0 || remaining > maximumInputBytes)
                return null;

            // StreamContent disposes its source. This wrapper preserves ownership of the inbound
            // request/readback stream while still exposing its seekable length for Content-Length.
            return new PreparedContent(new NonDisposingReadStream(source), remaining);
        }

        var staged = new MemoryStream();
        try
        {
            var buffer = new byte[BufferSize];
            long total = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0) break;
                if (total > maximumInputBytes - read)
                {
                    staged.Dispose();
                    return null;
                }
                total += read;
                await staged.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            if (total <= 0)
            {
                staged.Dispose();
                return null;
            }

            staged.Position = 0;
            return new PreparedContent(staged, total);
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }

    private static async Task<byte[]?> ReadBoundedResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[BufferSize];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) return output.ToArray();
            if (output.Length > MaximumWorkerResponseBytes - read)
                return null;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static FileExtractionResult ParseWorkerResponse(byte[] response)
    {
        try
        {
            using var document = JsonDocument.Parse(response, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Failed();

            var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!ResponsePropertyNames.Contains(property.Name) || !properties.TryAdd(property.Name, property.Value))
                    return Failed();
            }
            if (properties.Count != ResponsePropertyNames.Count)
                return Failed();

            if (!TryReadNullableString(properties["status"], out var status)
                || !TryReadNullableString(properties["extractedText"], out var text)
                || !TryReadNullableInt(properties["extractedTextLength"], out var textLength)
                || !TryReadNullableString(properties["metadataJson"], out var metadata)
                || !TryReadNullableString(properties["failureCode"], out var failureCode))
                return Failed();

            if (string.Equals(status, "Ready", StringComparison.Ordinal))
            {
                if (text is null
                    || text.Length > MaximumWorkerTextCharacters
                    || textLength != text.Length
                    || failureCode is not null
                    || !IsSafePdfMetadata(metadata, requireBounded: true))
                    return Failed();

                if (string.IsNullOrWhiteSpace(text))
                    return new FileExtractionResult(FileExtractionStatus.Failed, null, null, "{\"kind\":\"pdf\"}", "EXTRACTION_EMPTY");

                return new FileExtractionResult(FileExtractionStatus.Ready, text, textLength, metadata);
            }

            if (string.Equals(status, "Failed", StringComparison.Ordinal)
                && text is null
                && textLength is null
                && failureCode is "EXTRACTION_FAILED" or "EXTRACTION_EMPTY"
                && IsSafePdfMetadata(metadata, requireBounded: false))
                return new FileExtractionResult(FileExtractionStatus.Failed, null, null, metadata, failureCode);

            return Failed();
        }
        catch (JsonException)
        {
            return Failed();
        }
    }

    private static bool TryReadNullableString(JsonElement value, out string? result)
    {
        result = null;
        if (value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.String) return false;
        result = value.GetString();
        return result is not null;
    }

    private static bool TryReadNullableInt(JsonElement value, out int? result)
    {
        result = null;
        if (value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed) || parsed < 0)
            return false;
        result = parsed;
        return true;
    }

    private static bool IsSafePdfMetadata(string? metadata, bool requireBounded)
    {
        if (metadata is null) return !requireBounded;
        if (metadata.Length > 256) return false;

        try
        {
            using var document = JsonDocument.Parse(metadata, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var sawKind = false;
            var sawBounded = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("kind") && !sawKind
                    && property.Value.ValueKind == JsonValueKind.String
                    && string.Equals(property.Value.GetString(), "pdf", StringComparison.Ordinal))
                {
                    sawKind = true;
                }
                else if (property.NameEquals("bounded") && !sawBounded
                    && property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    sawBounded = true;
                }
                else
                {
                    return false;
                }
            }

            return sawKind && (!requireBounded || sawBounded);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static FileExtractionResult Failed() =>
        new(FileExtractionStatus.Failed, null, null, null, "EXTRACTION_FAILED");

    private sealed class PreparedContent(Stream stream, long length) : IDisposable
    {
        public Stream Stream { get; } = stream;
        public long Length { get; } = length;
        public void Dispose() => Stream.Dispose();
    }

    private sealed class SemaphoreLease(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }

    private sealed class NonDisposingReadStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { }
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public static class PdfExtractionWorkerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the opt-in PDF worker transport and the existing extractor entry point. This
    /// registration adds no worker endpoint or activation setting; both must be supplied explicitly
    /// by trusted deployment configuration after an isolated worker is separately staged.
    /// </summary>
    public static IServiceCollection AddPdfExtractionWorker(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<PdfExtractionWorkerOptions>(configuration.GetSection(PdfExtractionWorkerOptions.SectionName));
        services.AddHttpClient(PdfExtractionWorkerClient.HttpClientName, client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.Clear();
            })
            .ConfigurePrimaryHttpMessageHandler(PdfExtractionWorkerClient.CreateSafeHttpMessageHandler);
        services.TryAddSingleton<IPdfExtractionWorkerClient, PdfExtractionWorkerClient>();
        services.TryAddSingleton<IFileContentExtractor>(provider => new FileContentExtractor(
            provider.GetRequiredService<IOptions<FileOptions>>(),
            provider.GetRequiredService<IOptions<PdfExtractionWorkerOptions>>(),
            provider.GetRequiredService<IPdfExtractionWorkerClient>()));
        return services;
    }
}
