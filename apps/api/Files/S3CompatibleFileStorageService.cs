using Amazon.S3;
using Amazon.S3.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Options;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using Taslim.Api.Domain;

namespace Taslim.Api.Files;

public interface IS3CompatibleObjectClient : IDisposable
{
    Task PutAsync(string bucket, string key, Stream content, CancellationToken cancellationToken = default);
    Task<Stream?> GetAsync(string bucket, string key, CancellationToken cancellationToken = default);
    Task DeleteAsync(string bucket, string key, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(string bucket, string key, CancellationToken cancellationToken = default);
}

/// <summary>
/// Server-side object storage adapter for Cloudflare R2 and other S3-compatible providers.
/// </summary>
public sealed class S3CompatibleFileStorageService : IFileStorageService, IDisposable
{
    private readonly IS3CompatibleObjectClient client;
    private readonly FileOptions settings;
    private readonly ILogger<S3CompatibleFileStorageService> logger;

    public S3CompatibleFileStorageService(
        IOptions<FileOptions> options,
        ILogger<S3CompatibleFileStorageService> logger)
        : this(CreateClient(options.Value), options, logger)
    {
    }

    public S3CompatibleFileStorageService(
        IS3CompatibleObjectClient client,
        IOptions<FileOptions> options,
        ILogger<S3CompatibleFileStorageService> logger)
    {
        this.client = client;
        settings = options.Value;
        this.logger = logger;
    }

    public string ProviderKey => FileStorageProviders.S3Compatible;

    public async Task StoreAsync(string storageKey, Stream content, CancellationToken cancellationToken = default)
    {
        try
        {
            await client.PutAsync(settings.S3Bucket, storageKey, content, cancellationToken);
        }
        // Preserve a real caller abort; an SDK-initiated timeout with an active
        // caller token is a storage failure, not a client cancellation. The SDK
        // can also report the abort behind a client or transport wrapper with
        // the cancellation as an inner exception, so the whole chain is checked
        // and the unwrapped cancellation is what propagates.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && StorageReadbackFaults.IsCancellation(exception))
        {
            throw StorageReadbackFaults.FindCancellation(exception)!;
        }
        catch (Exception exception)
        {
            LogFailure("put", exception);
            throw new FileStorageOperationException();
        }
    }

    internal bool SupportsByteRanges => client is IS3RangeReader;

    public Task<Stream?> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
        ReadAsync(storageKey, null, cancellationToken);

    internal Task<Stream?> OpenRangeAsync(string key, long start, long end, CancellationToken token) =>
        ReadAsync(key, (start, end), token);

    private async Task<Stream?> ReadAsync(string storageKey, (long Start, long End)? range, CancellationToken cancellationToken)
    {
        try
        {
            if (range is { } bytes && client is IS3RangeReader reader)
                return await reader.GetRangeAsync(settings.S3Bucket, storageKey, bytes.Start, bytes.End, cancellationToken);
            return await client.GetAsync(settings.S3Bucket, storageKey, cancellationToken);
        }
        // Preserve a real caller abort; an SDK-initiated timeout with an active
        // caller token is a storage failure, not a client cancellation. The SDK
        // can also report the abort behind a client or transport wrapper with
        // the cancellation as an inner exception, so the whole chain is checked
        // and the unwrapped cancellation is what propagates.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && StorageReadbackFaults.IsCancellation(exception))
        {
            throw StorageReadbackFaults.FindCancellation(exception)!;
        }
        catch (Exception exception)
        {
            LogFailure("get", exception);
            throw new FileStorageOperationException();
        }
    }

    public async Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        try
        {
            await client.DeleteAsync(settings.S3Bucket, storageKey, cancellationToken);
        }
        // Preserve a real caller abort; an SDK-initiated timeout with an active
        // caller token is a storage failure, not a client cancellation. The SDK
        // can also report the abort behind a client or transport wrapper with
        // the cancellation as an inner exception, so the whole chain is checked
        // and the unwrapped cancellation is what propagates.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && StorageReadbackFaults.IsCancellation(exception))
        {
            throw StorageReadbackFaults.FindCancellation(exception)!;
        }
        catch (Exception exception)
        {
            LogFailure("delete", exception);
            throw new FileStorageOperationException();
        }
    }

    public async Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        try
        {
            return await client.ExistsAsync(settings.S3Bucket, storageKey, cancellationToken);
        }
        // Preserve a real caller abort; an SDK-initiated timeout with an active
        // caller token is a storage failure, not a client cancellation. The SDK
        // can also report the abort behind a client or transport wrapper with
        // the cancellation as an inner exception, so the whole chain is checked
        // and the unwrapped cancellation is what propagates.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && StorageReadbackFaults.IsCancellation(exception))
        {
            throw StorageReadbackFaults.FindCancellation(exception)!;
        }
        catch (Exception exception)
        {
            LogFailure("head", exception);
            throw new FileStorageOperationException();
        }
    }

    public void Dispose() => client.Dispose();

    private void LogFailure(string operation, Exception exception)
    {
        var failureClass = ClassifyFailure(exception);
        if (exception is AmazonS3Exception s3Exception)
        {
            // Provider error codes and request IDs are external strings, not
            // trusted diagnostic categories. Do not log their raw contents:
            // they may disclose tenant, endpoint or request-specific data.
            logger.LogError(
                "S3-compatible storage operation failed. Operation={Operation}; StatusCode={StatusCode}; ErrorType={ErrorType}; HasRequestId={HasRequestId}; FailureClass={FailureClass}",
                operation,
                (int)s3Exception.StatusCode,
                exception.GetType().Name,
                !string.IsNullOrWhiteSpace(s3Exception.RequestId),
                failureClass);
            return;
        }

        logger.LogError(
            "S3-compatible storage operation failed. Operation={Operation}; ErrorType={ErrorType}; FailureClass={FailureClass}",
            operation,
            exception.GetType().Name,
            failureClass);
    }

    internal static string ClassifyFailure(Exception exception)
    {
        // Prefer a recognized transport root cause, but do not lose the outer
        // S3 response classification when the inner exception is unrecognized.
        // Never log exception messages, endpoints, object keys or credentials.
        if (exception.InnerException is not null)
        {
            var innerClass = ClassifyFailure(exception.InnerException);
            if (innerClass != "unknown")
                return innerClass;
        }

        return exception switch
        {
            SocketException => "network",
            AuthenticationException => "tls",
            TaskCanceledException => "timeout",
            OperationCanceledException => "timeout",
            HttpRequestException => "transport",
            // Status 0 means that the SDK did not expose an HTTP response.
            // It is NOT proof of a particular network or signing root cause.
            AmazonS3Exception s3 when (int)s3.StatusCode == 0 => "s3_no_http_response",
            AmazonS3Exception s3 when (int)s3.StatusCode is 401 or 403 => "s3_auth_or_permission",
            AmazonS3Exception s3 when (int)s3.StatusCode == 429 => "s3_rate_limited",
            AmazonS3Exception s3 when (int)s3.StatusCode >= 500 => "s3_service_error",
            AmazonS3Exception => "s3_response",
            _ => "unknown",
        };
    }

    private static IS3CompatibleObjectClient CreateClient(FileOptions settings)
    {
        if (!settings.IsS3Configured)
            throw new InvalidOperationException("S3-compatible storage configuration is incomplete.");

        var config = CreateConfig(settings);
        var s3 = new AmazonS3Client(settings.S3AccessKey, settings.S3SecretKey, config);
        return new AwsS3CompatibleObjectClient(s3);
    }

    internal static AmazonS3Config CreateConfig(FileOptions settings) => new()
    {
        ServiceURL = settings.S3Endpoint,
        AuthenticationRegion = settings.S3Region,
        ForcePathStyle = true,
        UseHttp = false,
        // AWSSDK v4 defaults to WHEN_SUPPORTED, enabling optional CRC checksums
        // and potential trailers on S3 PUTs. R2 needs the non-streaming S3 form.
        // Keep HTTPS transport and only request checksums required by the API.
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
    };
}

internal interface IS3RangeReader
{
    Task<Stream?> GetRangeAsync(string bucket, string key, long start, long end, CancellationToken token);
}

internal sealed class AwsS3CompatibleObjectClient : IS3CompatibleObjectClient, IS3RangeReader
{
    private readonly IAmazonS3? client;
    private readonly Func<GetObjectRequest, CancellationToken, Task<GetObjectResponse>> getObject;

    internal AwsS3CompatibleObjectClient(IAmazonS3 client)
    {
        this.client = client;
        getObject = (request, cancellationToken) => client.GetObjectAsync(request, cancellationToken);
    }

    internal AwsS3CompatibleObjectClient(Func<GetObjectRequest, CancellationToken, Task<GetObjectResponse>> getObject)
    {
        this.getObject = getObject;
    }

    public async Task PutAsync(string bucket, string key, Stream content, CancellationToken cancellationToken = default)
    {
        await client!.PutObjectAsync(CreatePutObjectRequest(bucket, key, content), cancellationToken);
    }

    internal static PutObjectRequest CreatePutObjectRequest(string bucket, string key, Stream content)
    {
        var request = new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = content,
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            DisablePayloadSigning = true,
            DisableDefaultChecksumValidation = true,
            // Cloudflare R2 requires a plain, non-streaming SigV4 PUT.
            UseChunkEncoding = false,
        };

        // FileProcessingService wraps uploads in a non-seekable CountingReadStream.
        // The AWS SDK cannot infer Content-Length from that stream, even though the
        // upload has already passed size validation. A normal S3 PUT needs this
        // explicit header or the SDK may fail before sending an HTTP request.
        long? contentLength = content is CountingReadStream { ExpectedContentLength: > 0 } counted
            ? counted.ExpectedContentLength
            : content.CanSeek ? content.Length - content.Position : null;

        if (contentLength is > 0)
            request.Headers["Content-Length"] = contentLength.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return request;
    }

    public Task<Stream?> GetAsync(string bucket, string key, CancellationToken cancellationToken = default) =>
        ReadObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }, cancellationToken);

    public Task<Stream?> GetRangeAsync(string bucket, string key, long start, long end, CancellationToken token) =>
        ReadObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key, ByteRange = new ByteRange(start, end) }, token);

    private async Task<Stream?> ReadObjectAsync(GetObjectRequest request, CancellationToken cancellationToken)
    {
        GetObjectResponse? response = null;
        try
        {
            response = await getObject(request, cancellationToken);
            if (request.ByteRange != null && response.HttpStatusCode != System.Net.HttpStatusCode.PartialContent)
                throw new InvalidDataException("Object store did not honor the requested media range.");

            // A successful GET without a response body is a malformed upstream
            // response, not proof that a private object is missing. Only a
            // verified object-level 404 should be reported as absent.
            if (response.ResponseStream is null)
                throw new InvalidDataException("S3-compatible GET returned no response stream.");

            var stream = new ResponseOwnedStream(response.ResponseStream, response);
            response = null;
            return stream;
        }
        catch (AmazonS3Exception exception) when (IsNotFound(exception))
        {
            return null;
        }
        finally
        {
            response?.Dispose();
        }
    }

    public async Task DeleteAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        await client!.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = bucket,
            Key = key,
        }, cancellationToken);
    }

    public async Task<bool> ExistsAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        try
        {
            await client!.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = bucket,
                Key = key,
            }, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception exception) when (IsNotFound(exception))
        {
            return false;
        }
    }

    public void Dispose() => client?.Dispose();

    // Never turn an auth, transport, or bucket-configuration failure into an
    // apparent missing private file just because the upstream error code says
    // "NoSuchKey". Only a 404 for an object (or a generic 404 without an S3
    // error code) proves absence. Other failures must reach safe diagnostics.
    internal static bool IsNotFound(AmazonS3Exception exception) =>
        exception.StatusCode == System.Net.HttpStatusCode.NotFound
        && (string.IsNullOrWhiteSpace(exception.ErrorCode)
            || string.Equals(exception.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exception.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase));

    private sealed class ResponseOwnedStream(Stream inner, IDisposable response) : Stream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            response.Dispose();
            GC.SuppressFinalize(this);
        }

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
