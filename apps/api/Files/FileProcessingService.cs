using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Files;

public sealed class FileProcessingService(
    TaslimDbContext db,
    FileValidationService validation,
    IFileStorageService storage,
    IFileContentExtractor extractor,
    IOptions<FileOptions> options,
    ILogger<FileProcessingService> logger)
{
    private readonly FileOptions settings = options.Value;

    public async Task<StoredFile> StoreGeneratedAsync(
        Guid workspaceId,
        Guid userId,
        Guid? projectId,
        string fileName,
        string contentType,
        ReadOnlyMemory<byte> content,
        string? metadataJson,
        CancellationToken cancellationToken) =>
        (await StoreGeneratedWithResultAsync(workspaceId, userId, projectId, fileName, contentType, content, metadataJson, cancellationToken)).File;

    public async Task<GeneratedFileStorageResult> StoreGeneratedWithResultAsync(
        Guid workspaceId,
        Guid userId,
        Guid? projectId,
        string fileName,
        string contentType,
        ReadOnlyMemory<byte> content,
        string? metadataJson,
        CancellationToken cancellationToken)
        {
        if (content.Length <= 0 || content.Length > Math.Min(settings.MaxFileSizeBytes, 25 * 1_048_576))
            throw new FileUploadValidationException("Generated files must be between 1 byte and 25 MB.");
        var descriptor = GeneratedMediaSecurity.ValidateDescriptor(fileName, contentType);
        GeneratedMediaSecurity.ValidateContent(descriptor, content.Span, settings);
        var metadata = GeneratedMediaSecurity.NormalizeMetadataJson(metadataJson);
        var hash = Convert.ToHexString(SHA256.HashData(content.Span));
        var inspection = GeneratedMediaInspector.Inspect(descriptor, content.Span, metadata, hash);
        var storedMetadata = GeneratedMediaInspector.MergeMetadata(metadata, inspection);

        var id = Guid.NewGuid();
        var storedName = $"{id:N}{descriptor.Extension}";
        var storageKey = $"{workspaceId:N}/{id:N}/{storedName}";
        var now = DateTime.UtcNow;
        var file = new StoredFile
        {
            Id = id,
            WorkspaceId = workspaceId,
            UserId = userId,
            ProjectId = projectId,
            OriginalFileName = descriptor.SafeFileName,
            StoredFileName = storedName,
            ContentType = descriptor.ContentType,
            Extension = descriptor.Extension,
            SizeBytes = content.Length,
            StorageProvider = storage.ProviderKey,
            StorageKey = storageKey,
            Status = StoredFileStatus.Uploading,
            CreatedAt = now,
            TextExtractionStatus = FileExtractionStatus.NotApplicable,
            MetadataJson = metadata,
        };
        db.StoredFiles.Add(file);
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            logger.LogInformation("Generated file storage started. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}; SizeBytes={SizeBytes}", file.Id, workspaceId, storage.ProviderKey, content.Length);
            await using var input = new MemoryStream(content.ToArray(), writable: false);
            await RunStorageOperationAsync("store", token => storage.StoreAsync(storageKey, input, token), cancellationToken);
            file.ContentHashSha256 = hash;
            file.ContainerFormat = inspection.ContainerFormat;
            file.Width = inspection.Width;
            file.Height = inspection.Height;
            file.DurationSeconds = inspection.DurationSeconds;
            file.MetadataJson = storedMetadata;
            file.Status = StoredFileStatus.Ready;
            file.ProcessedAt = DateTime.UtcNow;
            return await FinalizeGeneratedFileAsync(file, storageKey, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Generated file storage cancelled. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}", file.Id, workspaceId, storage.ProviderKey);
            file.Status = StoredFileStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError("Generated file storage failed. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}; FailureCategory={FailureCategory}", file.Id, workspaceId, storage.ProviderKey, exception is FileStorageUnavailableException ? "unavailable" : "operation_failed");
            file.Status = StoredFileStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            throw;
        }
    }

    private async Task TryDeleteGeneratedObjectAsync(string storageKey, Guid fileId, Guid workspaceId)
    {
        try { await RunStorageOperationAsync("delete", token => storage.DeleteAsync(storageKey, token), CancellationToken.None); }
        catch (Exception exception) { logger.LogWarning("Generated file cleanup failed. FileId={FileId}; WorkspaceId={WorkspaceId}; FailureCategory={FailureCategory}", fileId, workspaceId, exception is FileStorageUnavailableException ? "unavailable" : "operation_failed"); }
    }

    private async Task<GeneratedFileStorageResult> FinalizeGeneratedFileAsync(StoredFile file, string storageKey, CancellationToken cancellationToken)
    {
        var duplicate = await db.StoredFiles.AsNoTracking().Include(item => item.Project).FirstOrDefaultAsync(item => item.Id != file.Id
            && item.WorkspaceId == file.WorkspaceId
            && item.Status == StoredFileStatus.Ready
            && item.ContentHashSha256 == file.ContentHashSha256, cancellationToken);
        if (duplicate is null)
        {
            await db.SaveChangesAsync(cancellationToken);
            return new GeneratedFileStorageResult(file, true);
        }

        // Reuse is forced by the workspace-scoped unique index on ContentHashSha256: a second live
        // row for the same bytes cannot exist, so an identical generation inside a workspace adopts
        // whichever row already holds the key. When that row is private to someone else (personal or
        // conversation-backed), the adopting member ends up with an asset they cannot open, because
        // every consumer asks StoredFileVisibility. The reuse itself stays - it is the only outcome
        // the schema permits - but the shape is recorded so the population can be sized before the
        // scope model decision is taken (see GeneratedOutputCrossScopeAdoptionTests).
        if (!new[] { duplicate }.AsQueryable().Any(StoredFileVisibility.ForWorkspaceMember(file.UserId)))
        {
            logger.LogWarning("Generated media duplicate reused outside the requester's file visibility. ExistingFileId={ExistingFileId}; DiscardedFileId={DiscardedFileId}; WorkspaceId={WorkspaceId}; RequesterId={RequesterId}; ExistingOwnerId={ExistingOwnerId}; ExistingProjectId={ExistingProjectId}; ExistingConversationId={ExistingConversationId}", duplicate.Id, file.Id, file.WorkspaceId, file.UserId, duplicate.UserId, duplicate.ProjectId, duplicate.ConversationId);
        }

        await TryDeleteGeneratedObjectAsync(storageKey, file.Id, file.WorkspaceId);
        file.Status = StoredFileStatus.Deleted;
        file.DeletedAt = DateTime.UtcNow;
        file.ProcessedAt = DateTime.UtcNow;
        file.ContentHashSha256 = null;
        file.MetadataJson = null;
        await db.SaveChangesAsync(CancellationToken.None);
        logger.LogInformation("Generated media duplicate reused. ExistingFileId={ExistingFileId}; DiscardedFileId={DiscardedFileId}; WorkspaceId={WorkspaceId}", duplicate.Id, file.Id, file.WorkspaceId);
        return new GeneratedFileStorageResult(duplicate, false);
    }

    public async Task<StoredFile> StoreGeneratedStreamAsync(
        Guid workspaceId,
        Guid userId,
        Guid? projectId,
        string fileName,
        string contentType,
        long sizeBytes,
        Func<CancellationToken, Task<Stream>> openReadAsync,
        string? metadataJson,
        CancellationToken cancellationToken) =>
        (await StoreGeneratedStreamWithResultAsync(workspaceId, userId, projectId, fileName, contentType, sizeBytes, openReadAsync, metadataJson, cancellationToken)).File;

    public async Task<GeneratedFileStorageResult> StoreGeneratedStreamWithResultAsync(
        Guid workspaceId,
        Guid userId,
        Guid? projectId,
        string fileName,
        string contentType,
        long sizeBytes,
        Func<CancellationToken, Task<Stream>> openReadAsync,
        string? metadataJson,
        CancellationToken cancellationToken)
    {
        if (sizeBytes <= 0 || sizeBytes > Math.Max(1, settings.MaxGeneratedVideoBytes))
            throw new FileUploadValidationException("Generated video output is outside the configured size limit.");
        var descriptor = GeneratedMediaSecurity.ValidateDescriptor(fileName, contentType);
        if (!descriptor.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            throw new FileUploadValidationException("Generated stream content type is invalid.");
        var streamMetadata = GeneratedMediaSecurity.NormalizeMetadataJson(metadataJson);

        var id = Guid.NewGuid();
        var storedName = $"{id:N}{descriptor.Extension}";
        var storageKey = $"{workspaceId:N}/{id:N}/{storedName}";
        var now = DateTime.UtcNow;
        var file = new StoredFile
        {
            Id = id,
            WorkspaceId = workspaceId,
            UserId = userId,
            ProjectId = projectId,
            OriginalFileName = descriptor.SafeFileName,
            StoredFileName = storedName,
            ContentType = descriptor.ContentType,
            Extension = descriptor.Extension,
            SizeBytes = sizeBytes,
            StorageProvider = storage.ProviderKey,
            StorageKey = storageKey,
            Status = StoredFileStatus.Uploading,
            CreatedAt = now,
            TextExtractionStatus = FileExtractionStatus.NotApplicable,
            MetadataJson = streamMetadata,
        };
        db.StoredFiles.Add(file);
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            logger.LogInformation("Generated stream storage started. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}; SizeBytes={SizeBytes}", file.Id, workspaceId, storage.ProviderKey, sizeBytes);
            await using var input = await openReadAsync(cancellationToken);
            // Propagate the known generated-stream length to non-seekable S3 PUTs.
            // Post-upload verification must also probe EOF: the SDK may stop
            // reading at Content-Length and otherwise hide trailing bytes.
            await using var bounded = new CountingReadStream(input, Math.Max(1, settings.MaxGeneratedVideoBytes), sizeBytes);
            await RunStorageOperationAsync("store", token => storage.StoreAsync(storageKey, bounded, token), cancellationToken);
            await bounded.VerifyExactLengthAsync(sizeBytes, cancellationToken);
            var inspection = GeneratedMediaInspector.Inspect(descriptor, bounded.Prefix.Span, streamMetadata, bounded.Sha256Hex);
            file.ContentHashSha256 = bounded.Sha256Hex;
            file.ContainerFormat = inspection.ContainerFormat;
            file.Width = inspection.Width;
            file.Height = inspection.Height;
            file.DurationSeconds = inspection.DurationSeconds;
            file.MetadataJson = GeneratedMediaInspector.MergeMetadata(streamMetadata, inspection);
            file.Status = StoredFileStatus.Ready;
            file.ProcessedAt = DateTime.UtcNow;
            return await FinalizeGeneratedFileAsync(file, storageKey, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Generated stream storage cancelled. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}", file.Id, workspaceId, storage.ProviderKey);
            file.Status = StoredFileStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            throw;
        }
        catch (Exception exception)
        {
            // Do not pass an arbitrary source/provider exception to structured logging:
            // exception messages may contain signed URLs, object paths, or provider secrets.
            logger.LogError("Generated stream storage failed. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}; FailureCategory={FailureCategory}", file.Id, workspaceId, storage.ProviderKey, exception is FileStorageUnavailableException ? "unavailable" : "operation_failed");
            file.Status = StoredFileStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            throw;
        }
    }

    public async Task<StoredFile> UploadAsync(Guid workspaceId, Guid userId, Guid? projectId, Guid? conversationId, IFormFile upload, CancellationToken cancellationToken) =>
        (await UploadWithExtractionAsync(workspaceId, userId, projectId, conversationId, upload, cancellationToken)).File;

    internal async Task<(StoredFile File, bool TrustedPdfPageLabels)> UploadWithExtractionAsync(
        Guid workspaceId, Guid userId, Guid? projectId, Guid? conversationId, IFormFile upload, CancellationToken cancellationToken)
    {
        var validated = await validation.ValidateAsync(upload, cancellationToken);
        var id = Guid.NewGuid();
        var storedName = $"{id:N}{validated.Extension}";
        var storageKey = $"{workspaceId:N}/{id:N}/{storedName}";
        var now = DateTime.UtcNow;
        var file = new StoredFile
        {
            Id = id,
            WorkspaceId = workspaceId,
            UserId = userId,
            ProjectId = projectId,
            ConversationId = conversationId,
            OriginalFileName = validated.SafeFileName,
            StoredFileName = storedName,
            ContentType = validated.ContentType,
            Extension = validated.Extension,
            SizeBytes = validated.SizeBytes,
            StorageProvider = storage.ProviderKey,
            StorageKey = storageKey,
            Status = StoredFileStatus.Uploading,
            CreatedAt = now,
            TextExtractionStatus = FileContentTypes.IsImage(validated.Extension)
                ? FileExtractionStatus.NotApplicable
                : FileExtractionStatus.NotStarted,
        };
        db.StoredFiles.Add(file);
        await db.SaveChangesAsync(cancellationToken);

        var extractionStarted = false;
        var trustedPdfPageLabels = false;
        try
        {
            logger.LogInformation("File upload started. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}; Extension={Extension}; SizeBytes={SizeBytes}", file.Id, workspaceId, storage.ProviderKey, file.Extension, file.SizeBytes);
            await using (var input = new CountingReadStream(upload.OpenReadStream(), settings.MaxFileSizeBytes, validated.SizeBytes))
            {
                await RunStorageOperationAsync("store", token => storage.StoreAsync(storageKey, input, token), cancellationToken);
                // S3 clients can stop reading at Content-Length. Counting the
                // accepted bytes alone cannot detect a source that grew since
                // validation, so probe EOF before publishing the file.
                await input.VerifyExactLengthAsync(
                    validated.SizeBytes, cancellationToken,
                    "The uploaded file changed while it was being stored.");
            }

            file.Status = StoredFileStatus.Processing;
            file.TextExtractionStatus = FileContentTypes.IsImage(file.Extension)
                ? FileExtractionStatus.NotApplicable
                : FileExtractionStatus.Processing;
            await db.SaveChangesAsync(cancellationToken);

            if (extractor.CanHandle(file.Extension))
            {
                await using var input = await RunStorageOperationAsync("read", token => storage.OpenReadAsync(storageKey, token), cancellationToken) ?? throw new FileStorageUnavailableException();
                extractionStarted = true;
                var result = await extractor.ExtractAsync(file.Extension, input, cancellationToken);
                trustedPdfPageLabels = result.TrustedPdfPageLabels;
                file.TextExtractionStatus = result.Status;
                file.ExtractedText = result.ExtractedText;
                file.ExtractedTextLength = result.ExtractedTextLength;
                file.MetadataJson = result.MetadataJson;
                file.ProcessedAt = DateTime.UtcNow;
                file.Status = result.Status == FileExtractionStatus.Failed ? StoredFileStatus.Failed : StoredFileStatus.Ready;
                if (result.Status == FileExtractionStatus.Failed)
                    logger.LogWarning("File extraction failed. FileId={FileId}; WorkspaceId={WorkspaceId}; Extension={Extension}; FailureCode={FailureCode}", file.Id, workspaceId, file.Extension, result.FailureCode);
            }
            else
            {
                file.ProcessedAt = DateTime.UtcNow;
                file.Status = StoredFileStatus.Ready;
            }
            await db.SaveChangesAsync(cancellationToken);
            return (file, trustedPdfPageLabels);
        }
        catch (PdfExtractionBusyException)
        {
            // This attempt never reached a parser. Hide its temporary upload record
            // before deleting the object so a retry only exposes the accepted file.
            file.Status = StoredFileStatus.Deleted;
            file.DeletedAt = DateTime.UtcNow;
            file.TextExtractionStatus = FileExtractionStatus.NotStarted;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            throw;
        }
        catch (OperationCanceledException)
        {
            file.Status = StoredFileStatus.Failed;
            file.TextExtractionStatus = FileExtractionStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            throw;
        }
        catch (FileStorageUnavailableException)
        {
            logger.LogWarning("File storage is unavailable. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}", file.Id, workspaceId, storage.ProviderKey);
            file.Status = StoredFileStatus.Failed;
            file.TextExtractionStatus = FileExtractionStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            throw;
        }
        catch (FileStorageOperationException)
        {
            logger.LogWarning("File storage operation failed. FileId={FileId}; WorkspaceId={WorkspaceId}; StorageProvider={StorageProvider}", file.Id, workspaceId, storage.ProviderKey);
            file.Status = StoredFileStatus.Failed;
            file.TextExtractionStatus = FileExtractionStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            throw;
        }
        catch (FileUploadValidationException)
        {
            file.Status = StoredFileStatus.Failed;
            file.TextExtractionStatus = FileExtractionStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            logger.LogWarning("File upload validation failed after storage began. FileId={FileId}; WorkspaceId={WorkspaceId}", file.Id, workspaceId);
            throw;
        }
        catch (Exception)
        {
            file.Status = StoredFileStatus.Failed;
            file.TextExtractionStatus = FileExtractionStatus.Failed;
            file.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await TryDeleteGeneratedObjectAsync(storageKey, file.Id, workspaceId);
            logger.LogWarning("File processing failed without logging file contents. FileId={FileId}; WorkspaceId={WorkspaceId}", file.Id, workspaceId);
            if (extractionStarted) return (file, false);
            throw new FileStorageOperationException();
        }
    }

    public async Task<bool> DeleteAsync(StoredFile file, CancellationToken cancellationToken)
    {
        await RunStorageOperationAsync("delete", token => storage.DeleteAsync(file.StorageKey, token), cancellationToken);
        file.Status = StoredFileStatus.Deleted;
        file.DeletedAt = DateTime.UtcNow;
        file.ExtractedText = null;
        file.ExtractedTextLength = null;
        file.ContentHashSha256 = null;
        file.ContainerFormat = null;
        file.Width = null;
        file.Height = null;
        file.DurationSeconds = null;
        file.ProcessedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task RunStorageOperationAsync(string operation, Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        await RunStorageOperationAsync<object?>(operation, async token =>
        {
            await action(token);
            return null;
        }, cancellationToken);
    }

    private async Task<T> RunStorageOperationAsync<T>(string operation, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.StorageOperationTimeout);
        try
        {
            return await action(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            logger.LogWarning("File storage operation timed out. Operation={Operation}; StorageProvider={StorageProvider}; TimeoutSeconds={TimeoutSeconds}", operation, storage.ProviderKey, settings.StorageOperationTimeout.TotalSeconds);
            throw new FileStorageOperationException();
        }
    }
}

internal sealed class CountingReadStream(Stream inner, long maxBytes, long? expectedContentLength = null) : Stream
{
    // Uploaded file sizes are validated before storage; expose the declared length
    // to S3 without making this hash/counting stream seekable.
    internal long? ExpectedContentLength => expectedContentLength;
    internal async Task VerifyExactLengthAsync(
        long expectedBytes, CancellationToken cancellationToken = default, string? errorMessage = null)
    {
        var error = errorMessage ?? "Generated video output size did not match its declared size.";
        if (BytesRead != expectedBytes)
            throw new FileUploadValidationException(error);

        // Content-Length may make a destination stop before reading EOF.
        // Probe the source once to reject extra bytes and finalize its hash,
        // while keeping the payload streamed rather than buffered.
        var trailing = new byte[1];
        if (await ReadAsync(trailing.AsMemory(), cancellationToken) != 0)
            throw new FileUploadValidationException(error);
    }
    private readonly byte[] prefix = new byte[64];
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool hashFinalized;
    public long BytesRead { get; private set; }
    public ReadOnlyMemory<byte> Prefix => prefix[..(int)Math.Min(BytesRead, prefix.Length)];
    public string? Sha256Hex { get; private set; }
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        // A zero-length read is not EOF. In particular, it must not finalize
        // the streaming hash before the SDK has read the payload.
        if (count == 0)
        {
            _ = buffer.AsSpan(offset, count); // Retain range validation.
            return 0;
        }
        var read = inner.Read(buffer, offset, Math.Min(count, RemainingBufferSize(count)));
        Record(read, buffer.AsSpan(offset, read));
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        var read = inner.Read(buffer[..Math.Min(buffer.Length, RemainingBufferSize(buffer.Length))]);
        Record(read, buffer);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // AWS SDK callers may issue an empty read even at Content-Length.
        // Never consume a trailing source byte (or finalize SHA-256) for it.
        if (buffer.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }
        if (BytesRead >= maxBytes)
        {
            var probe = new byte[1];
            var extra = await inner.ReadAsync(probe.AsMemory(), cancellationToken);
            if (extra > 0) throw new InvalidDataException("Generated stream exceeded the configured size limit.");
            Record(0, ReadOnlySpan<byte>.Empty);
            return 0;
        }
        var read = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, RemainingBufferSize(buffer.Length))], cancellationToken);
        Record(read, buffer.Span);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int RemainingBufferSize(int requested) => (int)Math.Min(requested, maxBytes - BytesRead);
    private void Record(int read, ReadOnlySpan<byte> buffer)
    {
        if (read > 0 && BytesRead < prefix.Length)
            buffer[..Math.Min(read, prefix.Length - (int)BytesRead)].CopyTo(prefix.AsSpan((int)BytesRead));
        if (read > 0) hash.AppendData(buffer[..read]);
        BytesRead += read;
        if (read == 0 && !hashFinalized)
        {
            Sha256Hex = Convert.ToHexString(hash.GetHashAndReset());
            hashFinalized = true;
        }
    }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
