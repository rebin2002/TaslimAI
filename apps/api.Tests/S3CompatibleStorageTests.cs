using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Contracts;
using Taslim.Api.Files;
using Taslim.Api.Persistence;
using Xunit;
using FileOptions = Taslim.Api.Files.FileOptions;

namespace Taslim.Api.Tests;

public sealed class S3CompatibleStorageTests
{
    [Fact]
    public async Task Inline_media_reads_only_the_two_bytes_requested_by_the_player()
    {
        var client = new AwsS3CompatibleObjectClient((request, _) =>
        {
            Assert.Equal("bytes=0-1", request.ByteRange.FormattedByteRange);
            return Task.FromResult(new GetObjectResponse
            {
                HttpStatusCode = HttpStatusCode.PartialContent,
                ResponseStream = new NonSeekableReadStream(new byte[] { 10, 11 }),
            });
        });
        using var service = CreateService(client);
        await using var result = await service.OpenRangeAsync("private/take.mp4", 0, 1, default);
        Assert.NotNull(result);
        using var received = new MemoryStream();
        await result!.CopyToAsync(received);
        Assert.Equal(new byte[] { 10, 11 }, received.ToArray());
    }

    [Fact]
    public async Task GetObject_non_seekable_response_is_streamed_without_full_buffering()
    {
        var expected = Encoding.UTF8.GetBytes("r2-non-seekable-content");
        var client = new AwsS3CompatibleObjectClient((_, _) => Task.FromResult(new GetObjectResponse
        {
            ResponseStream = new NonSeekableReadStream(expected),
        }));
        using var service = CreateService(client);

        await using var result = await service.OpenReadAsync("workspace/file.txt");

        Assert.NotNull(result);
        Assert.False(result!.CanSeek);
        using var reader = new StreamReader(result, Encoding.UTF8, leaveOpen: true);
        Assert.Equal("r2-non-seekable-content", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Verified_missing_object_get_returns_null_without_storage_error()
    {
        // Only a genuine object-level 404 may be interpreted as an absent file.
        var client = new AwsS3CompatibleObjectClient((_, _) =>
            Task.FromException<GetObjectResponse>(new AmazonS3Exception("synthetic missing object")
            {
                StatusCode = HttpStatusCode.NotFound,
                ErrorCode = "NoSuchKey",
            }));
        var logger = new RecordingLogger();
        using var service = CreateService(client, logger);

        Assert.Null(await service.OpenReadAsync("private/missing.pdf"));
        Assert.Empty(logger.Messages);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "NoSuchBucket", "s3_response")]
    [InlineData(HttpStatusCode.Forbidden, "NoSuchKey", "s3_auth_or_permission")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "NoSuchKey", "s3_service_error")]
    public async Task Non_object_s3_get_failures_cannot_be_reported_as_missing_private_files(
        HttpStatusCode upstreamStatus, string upstreamErrorCode, string expectedFailureClass)
    {
        // A missing bucket, permission denial or provider outage must not be
        // transformed into "file not found" even when the upstream code is misleading.
        const string privateMarker = "synthetic-private-file-name-DO-NOT-LOG";
        var client = new AwsS3CompatibleObjectClient((_, _) =>
            Task.FromException<GetObjectResponse>(new AmazonS3Exception($"synthetic {privateMarker}")
            {
                StatusCode = upstreamStatus,
                ErrorCode = upstreamErrorCode,
            }));
        var logger = new RecordingLogger();
        using var service = CreateService(client, logger);

        await Assert.ThrowsAsync<FileStorageOperationException>(
            () => service.OpenReadAsync($"private/{privateMarker}.pdf"));

        Assert.Contains(logger.Messages, message =>
            message.Contains("Operation=get", StringComparison.Ordinal) &&
            message.Contains($"FailureClass={expectedFailureClass}", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages,
            message => message.Contains(privateMarker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Successful_get_with_null_response_stream_fails_closed_instead_of_hiding_private_file()
    {
        // A malformed successful response is not equivalent to the S3 object
        // returning a verified 404. This test uses an entirely fake GET.
        var client = new AwsS3CompatibleObjectClient(
            (_, _) => Task.FromResult(new GetObjectResponse { ResponseStream = null! }));
        var logger = new RecordingLogger();
        using var service = CreateService(client, logger);

        await Assert.ThrowsAsync<FileStorageOperationException>(
            () => service.OpenReadAsync("private/sensitive-filename.pdf"));

        Assert.Contains(logger.Messages, message =>
            message.Contains("Operation=get", StringComparison.Ordinal) &&
            message.Contains("ErrorType=InvalidDataException", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains("sensitive-filename.pdf", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pdf_extraction_succeeds_from_a_non_seekable_s3_response_after_buffering()
    {
        var client = new AwsS3CompatibleObjectClient((_, _) => Task.FromResult(new GetObjectResponse
        {
            ResponseStream = new NonSeekableReadStream(CreatePdf("R2_PDF_EXTRACTION_MARKER")),
        }));
        using var service = CreateService(client);
        await using var seekable = await service.OpenReadAsync("workspace/research.pdf");
        var extractor = new FileContentExtractor(Options.Create(new FileOptions()));

        var result = await extractor.ExtractAsync(".pdf", seekable!);

        Assert.False(seekable!.CanSeek);
        Assert.Equal(FileExtractionStatus.Ready, result.Status);
        Assert.True(result.ExtractedTextLength > 0);
        Assert.Contains("R2_PDF_EXTRACTION_MARKER", result.ExtractedText, StringComparison.Ordinal);
    }

    [Fact]
    public void S3_client_uses_required_only_checksums_for_R2()
    {
        var config = S3CompatibleFileStorageService.CreateConfig(new FileOptions
        {
            S3Endpoint = "https://example.r2.cloudflarestorage.com",
            S3Region = "auto",
        });

        Assert.Equal(Amazon.Runtime.RequestChecksumCalculation.WHEN_REQUIRED, config.RequestChecksumCalculation);
        Assert.True(config.ForcePathStyle);
        Assert.False(config.UseHttp);
        Assert.Equal("auto", config.AuthenticationRegion);
    }

    [Fact]
    public void PutObject_request_disables_r2_incompatible_signing_and_checksum_validation()
    {
        using var content = new MemoryStream([1, 2, 3]);
        var request = AwsS3CompatibleObjectClient.CreatePutObjectRequest("taslim-private", "workspace/file.txt", content);

        Assert.Equal("taslim-private", request.BucketName);
        Assert.Equal("workspace/file.txt", request.Key);
        Assert.Same(content, request.InputStream);
        Assert.False(request.AutoCloseStream);
        Assert.False(request.AutoResetStreamPosition);
        Assert.True(request.DisablePayloadSigning);
        Assert.True(request.DisableDefaultChecksumValidation);
        Assert.False(request.UseChunkEncoding);
    }

    [Fact]
    public void PutObject_request_sets_content_length_for_validated_nonseekable_upload()
    {
        using var source = new MemoryStream([1, 2, 3, 4]);
        using var counted = new CountingReadStream(source, maxBytes: 25, expectedContentLength: 4);

        Assert.False(counted.CanSeek);
        Assert.Throws<NotSupportedException>(() => _ = counted.Length);

        var request = AwsS3CompatibleObjectClient.CreatePutObjectRequest(
            "taslim-private", "workspace/private.pdf", counted);

        Assert.Equal("4", request.Headers["Content-Length"]);
        Assert.Same(counted, request.InputStream);
        Assert.False(request.UseChunkEncoding);
        Assert.False(request.AutoResetStreamPosition);
    }

    [Fact]
    public void PutObject_request_sets_remaining_content_length_for_seekable_stream()
    {
        using var source = new MemoryStream([1, 2, 3, 4]);
        source.Position = 1;

        var request = AwsS3CompatibleObjectClient.CreatePutObjectRequest(
            "taslim-private", "workspace/private.png", source);

        Assert.Equal("3", request.Headers["Content-Length"]);
        Assert.Same(source, request.InputStream);
    }

    [Fact]
    public async Task Store_open_exists_and_delete_use_configured_bucket_and_guid_key()
    {
        var client = new FakeObjectClient();
        var service = CreateService(client);
        const string key = "workspace-id/file-id/file-id.txt";
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes("r2-content"));

        await service.StoreAsync(key, input);
        Assert.Equal(("taslim-private", key), client.LastPut);
        Assert.True(await service.ExistsAsync(key));

        await using (var output = await service.OpenReadAsync(key))
        using (var reader = new StreamReader(output!))
        {
            Assert.Equal("r2-content", await reader.ReadToEndAsync());
        }

        await service.DeleteAsync(key);
        Assert.Equal(("taslim-private", key), client.LastDelete);
        Assert.False(await service.ExistsAsync(key));
    }

    [Fact]
    public async Task Provider_failures_become_safe_storage_errors_without_secret_text()
    {
        var client = new FakeObjectClient
        {
            Failure = new AmazonS3Exception("provider failure contains r2-secret-value")
            {
                StatusCode = HttpStatusCode.Forbidden,
                ErrorCode = "AccessDenied",
                RequestId = "r2-request-123",
            },
        };
        var logger = new RecordingLogger();
        var service = CreateService(client, logger);

        var exception = await Assert.ThrowsAsync<FileStorageOperationException>(() => service.StoreAsync("workspace/file", new MemoryStream([1, 2, 3])));

        Assert.DoesNotContain("r2-secret-value", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("taslim-secret", exception.Message, StringComparison.Ordinal);
        Assert.Contains(logger.Messages, message => message.Contains("Operation=put", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("StatusCode=403", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("FailureClass=s3_auth_or_permission", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("ErrorType=AmazonS3Exception", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("HasRequestId=True", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("ErrorCode=", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("RequestId=r2-request-123", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("r2-secret-value", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("taslim-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pdf_upload_retries_after_s3_put_failure_without_exposing_a_failed_object()
    {
        // Synthetic, in-memory S3 transport only: proves API failure/retry and
        // private readback behavior, not live R2 connectivity or credentials.
        const string marker = "S3_PDF_RETRY_EXTRACTION_MARKER";
        var objectClient = new FakeObjectClient { FailNextPuts = 1 };
        using var storage = CreateService(objectClient);
        using var factory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "S3Compatible",
        }, storage);
        EnsureDatabase(factory);
        using var http = factory.CreateClient();
        var auth = await Register(http, "Synthetic PDF PUT recovery");
        var pdf = CreatePdf(marker);

        using var rejected = await UploadPdf(http, auth.PersonalWorkspace.Id, "private-report.pdf", pdf);
        var error = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.Equal("FILE_STORAGE_OPERATION_FAILED", error.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(marker, await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var accepted = await UploadPdf(http, auth.PersonalWorkspace.Id, "private-report.pdf", pdf);
        Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var records = await db.StoredFiles.AsNoTracking().ToListAsync();
        var failed = Assert.Single(records.Where(f => f.Status == StoredFileStatus.Failed));
        var ready = Assert.Single(records.Where(f => f.Status == StoredFileStatus.Ready));
        Assert.Equal(auth.PersonalWorkspace.Id, failed.WorkspaceId);
        Assert.Equal(auth.PersonalWorkspace.Id, ready.WorkspaceId);
        Assert.Equal(FileStorageProviders.S3Compatible, ready.StorageProvider);
        Assert.Equal(pdf.Length, ready.SizeBytes);
        Assert.Contains(marker, ready.ExtractedText ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(failed.StorageKey, objectClient.LastDelete?.Key);
        Assert.False(await storage.ExistsAsync(failed.StorageKey));

        await using var readback = await storage.OpenReadAsync(ready.StorageKey);
        Assert.NotNull(readback);
        using var copied = new MemoryStream();
        await readback!.CopyToAsync(copied);
        Assert.Equal(pdf, copied.ToArray());
        Assert.Equal(("taslim-private", ready.StorageKey), objectClient.LastPut);
        Assert.Empty(await db.GenerationJobs.AsNoTracking().ToListAsync());
        Assert.Empty(await db.UsageTransactions.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Configured_provider_operation_failure_returns_safe_operation_error_code()
    {
        using var factory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "S3Compatible",
            ["Files:S3Endpoint"] = "https://account.r2.cloudflarestorage.com",
            ["Files:S3Region"] = "auto",
            ["Files:S3Bucket"] = "taslim-private",
            ["Files:S3AccessKey"] = "access-key-for-test",
            ["Files:S3SecretKey"] = "secret-key-for-test",
        }, new FailingStorageService(FileStorageProviders.S3Compatible, new FileStorageOperationException()));
        EnsureDatabase(factory);
        using var client = factory.CreateClient();
        var auth = await Register(client, "Configured provider failure");
        var response = await Upload(client, auth.PersonalWorkspace.Id, "brief.txt", "content");
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("FILE_STORAGE_OPERATION_FAILED", error.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("We couldn't store this file. Please try again.", error.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Timed_out_storage_operation_fails_closed_with_safe_error_and_failed_lifecycle()
    {
        var storage = new TimeoutStorageService();
        using var factory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "S3Compatible",
            ["Files:StorageOperationTimeoutSeconds"] = "1",
        }, storage);
        EnsureDatabase(factory);
        using var client = factory.CreateClient();
        var auth = await Register(client, "Storage timeout");

        var response = await Upload(client, auth.PersonalWorkspace.Id, "brief.txt", "content");
        var responseBody = await response.Content.ReadAsStringAsync();
        var error = JsonSerializer.Deserialize<JsonElement>(responseBody);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("FILE_STORAGE_OPERATION_FAILED", error.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("timed out", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.True(storage.StoreWasCancelled);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var stored = Assert.Single(await db.StoredFiles.AsNoTracking().ToListAsync());
        Assert.Equal(StoredFileStatus.Failed, stored.Status);
        Assert.Equal(FileExtractionStatus.Failed, stored.TextExtractionStatus);
        Assert.NotNull(stored.ProcessedAt);
    }

    [Fact]
    public async Task Unexpected_upload_processing_failure_does_not_return_created_failed_file()
    {
        using var factory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "Local",
        }, new FailingStorageService(FileStorageProviders.Local, new InvalidOperationException("storage implementation failure")));
        EnsureDatabase(factory);
        using var client = factory.CreateClient();
        var auth = await Register(client, "Unexpected upload failure");

        var response = await Upload(client, auth.PersonalWorkspace.Id, "brief.txt", "content");
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("FILE_STORAGE_OPERATION_FAILED", error.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("storage implementation failure", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var stored = Assert.Single(await db.StoredFiles.AsNoTracking().ToListAsync());
        Assert.Equal(StoredFileStatus.Failed, stored.Status);
        Assert.Equal(FileExtractionStatus.Failed, stored.TextExtractionStatus);
        Assert.NotNull(stored.ProcessedAt);
    }

    [Fact]
    public async Task Unconfigured_provider_retains_unavailable_error_code()
    {
        using var factory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "UnknownProvider",
        });
        EnsureDatabase(factory);
        using var client = factory.CreateClient();
        var auth = await Register(client, "Unconfigured provider");
        var response = await Upload(client, auth.PersonalWorkspace.Id, "brief.txt", "content");
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("FILE_STORAGE_UNAVAILABLE", error.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("File storage is not configured yet.", error.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void Local_provider_remains_selected_for_development_factory()
    {
        using var factory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "Local",
            ["Files:LocalRootPath"] = "App_Data/test-files",
        });

        var service = factory.Services.GetRequiredService<IFileStorageService>();
        Assert.IsType<LocalFileStorageService>(service);
    }

    [Fact]
    public void Storage_operation_timeout_is_bound_and_clamped_to_safe_limits()
    {
        using var factory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageOperationTimeoutSeconds"] = "0",
        });

        var options = factory.Services.GetRequiredService<IOptions<FileOptions>>().Value;

        Assert.Equal(0, options.StorageOperationTimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(1), options.StorageOperationTimeout);
    }

    [Fact]
    public void Complete_s3_provider_selects_real_adapter_without_falling_back_to_local()
    {
        using var factory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "S3Compatible",
            ["Files:S3Endpoint"] = "https://account.r2.cloudflarestorage.com",
            ["Files:S3Region"] = "auto",
            ["Files:S3Bucket"] = "taslim-private",
            ["Files:S3AccessKey"] = "access-key-for-test",
            ["Files:S3SecretKey"] = "secret-key-for-test",
        });

        var service = factory.Services.GetRequiredService<IFileStorageService>();
        Assert.IsType<S3CompatibleFileStorageService>(service);
        Assert.False(service is LocalFileStorageService);
        ((IDisposable)service).Dispose();
    }

    [Fact]
    public void Unknown_or_incomplete_provider_selects_unavailable_service()
    {
        using var unknownFactory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "UnknownProvider",
        });
        var unknown = unknownFactory.Services.GetRequiredService<IFileStorageService>();
        Assert.IsType<UnconfiguredFileStorageService>(unknown);
        Assert.False(unknown is LocalFileStorageService);

        using var incompleteFactory = new StorageProviderFactory(new Dictionary<string, string?>
        {
            ["Files:StorageProvider"] = "S3Compatible",
            ["Files:S3Endpoint"] = "https://account.r2.cloudflarestorage.com",
            ["Files:S3Region"] = "auto",
            ["Files:S3Bucket"] = "taslim-private",
        });
        var incomplete = incompleteFactory.Services.GetRequiredService<IFileStorageService>();
        Assert.IsType<UnconfiguredFileStorageService>(incomplete);
        Assert.False(incomplete is LocalFileStorageService);
    }

    private static S3CompatibleFileStorageService CreateService(IS3CompatibleObjectClient client, ILogger<S3CompatibleFileStorageService>? logger = null) =>
        new(client, Options.Create(new FileOptions
        {
            StorageProvider = FileStorageProviders.S3Compatible,
            S3Endpoint = "https://account.r2.cloudflarestorage.com",
            S3Region = "auto",
            S3Bucket = "taslim-private",
            S3AccessKey = "access-key-for-test",
            S3SecretKey = "secret-key-for-test",
        }), logger ?? NullLogger<S3CompatibleFileStorageService>.Instance);

    private static async Task<AuthResponse> Register(HttpClient client, string displayName)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"storage-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, Guid workspaceId, string fileName, string content)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{workspaceId}/files") { Content = form };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> UploadPdf(HttpClient client, Guid workspaceId, string fileName, byte[] pdf)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var form = new MultipartFormDataContent();
        var body = new ByteArrayContent(pdf);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(body, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{workspaceId}/files") { Content = form };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return await client.SendAsync(request);
    }

    private static void EnsureDatabase(StorageProviderFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    private sealed class RecordingLogger : ILogger<S3CompatibleFileStorageService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullLogger<S3CompatibleFileStorageService>.Instance.BeginScope(state)!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class FakeObjectClient : IS3CompatibleObjectClient
    {
        private readonly ConcurrentDictionary<(string Bucket, string Key), byte[]> objects = new();
        public (string Bucket, string Key)? LastPut { get; private set; }
        public (string Bucket, string Key)? LastDelete { get; private set; }
        public Exception? Failure { get; init; }
        public int FailNextPuts { get; set; }

        public async Task PutAsync(string bucket, string key, Stream content, CancellationToken cancellationToken = default)
        {
            if (FailNextPuts > 0)
            {
                FailNextPuts--;
                throw new AmazonS3Exception("synthetic transient storage failure")
                {
                    StatusCode = HttpStatusCode.ServiceUnavailable,
                };
            }
            ThrowIfConfigured();
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            objects[(bucket, key)] = buffer.ToArray();
            LastPut = (bucket, key);
        }

        public Task<Stream?> GetAsync(string bucket, string key, CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            return Task.FromResult<Stream?>(objects.TryGetValue((bucket, key), out var content) ? new MemoryStream(content, writable: false) : null);
        }

        public Task DeleteAsync(string bucket, string key, CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            objects.TryRemove((bucket, key), out _);
            LastDelete = (bucket, key);
            return Task.CompletedTask;
        }

        public Task<bool> ExistsAsync(string bucket, string key, CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            return Task.FromResult(objects.ContainsKey((bucket, key)));
        }

        public void Dispose() { }

        private void ThrowIfConfigured()
        {
            if (Failure is not null) throw Failure;
        }
    }

    private sealed class FailingStorageService(string providerKey, Exception failure) : IFileStorageService
    {
        public string ProviderKey => providerKey;
        public Task StoreAsync(string storageKey, Stream content, CancellationToken cancellationToken = default) => throw failure;
        public Task<Stream?> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default) => throw failure;
        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default) => throw failure;
        public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken = default) => throw failure;
    }

    private sealed class TimeoutStorageService : IFileStorageService
    {
        public string ProviderKey => FileStorageProviders.S3Compatible;
        public bool StoreWasCancelled { get; private set; }

        public async Task StoreAsync(string storageKey, Stream content, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                StoreWasCancelled = true;
                throw;
            }
        }

        public Task<Stream?> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class StorageProviderFactory(IReadOnlyDictionary<string, string?> values, IFileStorageService? storageOverride = null) : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection connection = new("DataSource=:memory:");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            connection.Open();
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(values));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddSingleton(connection);
                services.AddDbContext<TaslimDbContext>(options => options.UseSqlite(connection));
                if (storageOverride is not null)
                {
                    services.RemoveAll<IFileStorageService>();
                    services.AddSingleton(storageOverride);
                }
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) connection.Dispose();
        }
    }

    private sealed class NonSeekableReadStream(byte[] content) : MemoryStream(content, writable: false)
    {
        public override bool CanSeek => false;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }

    private static byte[] CreatePdf(string text)
    {
        var escaped = text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal);
        var streamContent = $"BT /F1 12 Tf 72 720 Td ({escaped}) Tj ET";
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {streamContent.Length} >>\nstream\n{streamContent}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        using var output = new MemoryStream();
        WriteAscii(output, "%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        foreach (var (value, index) in objects.Select((value, index) => (value, index)))
        {
            offsets.Add(output.Position);
            WriteAscii(output, $"{index + 1} 0 obj\n{value}\nendobj\n");
        }
        var xrefOffset = output.Position;
        WriteAscii(output, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) WriteAscii(output, $"{offset:0000000000} 00000 n \n");
        WriteAscii(output, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return output.ToArray();
    }

    private static void WriteAscii(Stream output, string value) => output.Write(Encoding.ASCII.GetBytes(value));
}
