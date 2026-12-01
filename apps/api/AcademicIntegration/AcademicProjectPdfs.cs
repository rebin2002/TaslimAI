using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Infrastructure;
using Taslim.Api.Research;
using CatalogIdentity = Taslim.Api.AcademicSources.AcademicSourceIdentity;
using CatalogRecord = Taslim.Api.AcademicSources.AcademicSourceRecord;
using CatalogRegistry = Taslim.Api.AcademicSources.AcademicRetractionRegistry;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicPdfPage(int PageNumber, string Text);
public sealed record AcademicPdfSourceInput(Guid FileId, long? ExpectedRevision, int PageNumber, string? Passage,
    string? Title, IReadOnlyList<string>? Authors = null, int? PublicationYear = null,
    string? Doi = null, string? Url = null, string? SourceType = null, bool ForManuscript = false);

public sealed partial class AcademicProjectsController
{
    // This marker is written only after an upload to the creator's private file collection.
    private static readonly JsonSerializerOptions PdfReviewJson = new(JsonSerializerDefaults.Web);
    private sealed record PdfReviewMetadata(string Kind, bool Bounded, Guid AcademicProjectId, string Sha256);

    [HttpPost("api/academic-projects/{projectId:guid}/sources/pdf/preview")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Upload)]
    [RequestSizeLimit(Taslim.Api.Files.FileOptions.MaxUserUploadFileSizeBytes + Taslim.Api.Files.FileOptions.MultipartFormOverheadBytes)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> PreviewPdfSource(Guid projectId, [FromForm] long? expectedRevision, [FromForm] IFormFile? file,
        [FromServices] FileProcessingService processing, CancellationToken cancellationToken, [FromForm] bool forManuscript = false)
    {
        var (snapshot, failure) = await LoadSourceReviewAsync(projectId, expectedRevision, cancellationToken, forManuscript);
        if (failure is not null) return failure;
        if (file is null || file.Length <= 0 || file.Length > Taslim.Api.Files.FileOptions.MaxUserUploadFileSizeBytes
            || !Path.GetExtension(file.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return ApiResults.Validation(this, "Choose a PDF within the upload size limit.");

        try
        {
            // The academic project ID is NOT a general workspace Project ID. Null scope keeps
            // this upload private to the student; submitting the citation never shares the file.
            var (stored, trustedPageLabels) = await processing.UploadWithExtractionAsync(snapshot!.WorkspaceId, GetUserId(), null, null, file, cancellationToken);
            if (stored.TextExtractionStatus == FileExtractionStatus.Ready && !trustedPageLabels)
            {
                await processing.DeleteAsync(stored, cancellationToken);
                return ApiResults.Error(this, 503, "ACADEMIC_PDF_REVIEW_UNAVAILABLE",
                    "Page-numbered PDF review is temporarily unavailable. Try again later.");
            }
            var pages = AcademicPdfPages.Read(stored.ExtractedText);
            if (stored.TextExtractionStatus != FileExtractionStatus.Ready || pages.Count == 0)
            {
                await processing.DeleteAsync(stored, cancellationToken);
                return ApiResults.Error(this, 422, "ACADEMIC_PDF_NO_TEXT",
                    "No readable page text was found. Try a text-searchable copy or add the published source by title or DOI.");
            }

            using var extraction = JsonDocument.Parse(stored.MetadataJson!);
            var bounded = extraction.RootElement.TryGetProperty("bounded", out var limit) && limit.ValueKind == JsonValueKind.True;
            await using var stream = file.OpenReadStream();
            var sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            stored.MetadataJson = JsonSerializer.Serialize(new PdfReviewMetadata("pdf", bounded, projectId, sha256),
                PdfReviewJson);
            await db.SaveChangesAsync(cancellationToken);
            return Ok(new { fileId = stored.Id, fileName = stored.OriginalFileName, pages, bounded });
        }
        catch (PdfExtractionBusyException)
        {
            Response.Headers.RetryAfter = "1";
            return ApiResults.Error(this, 503, "PDF_EXTRACTION_BUSY", "PDF processing is busy. Try the upload again shortly.");
        }
        catch (FileUploadValidationException e) { return ApiResults.Validation(this, e.Message); }
        catch (FileStorageUnavailableException)
        {
            return ApiResults.Error(this, 503, "FILE_STORAGE_UNAVAILABLE", "Private PDF storage is unavailable.");
        }
        catch (FileStorageOperationException)
        {
            return ApiResults.Error(this, 503, "FILE_STORAGE_OPERATION_FAILED", "The PDF could not be stored. Try the upload again.");
        }
    }

    [HttpPost("api/academic-projects/{projectId:guid}/sources/pdf")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Generation)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> AddPdfSource(Guid projectId, AcademicPdfSourceInput input,
        [FromServices] CatalogRegistry registry, CancellationToken cancellationToken)
    {
        var (snapshot, failure) = await LoadSourceReviewAsync(projectId, input.ExpectedRevision, cancellationToken, input.ForManuscript);
        if (failure is not null) return failure;
        var userId = GetUserId();
        var stored = await db.Set<StoredFile>().AsNoTracking().SingleOrDefaultAsync(f =>
            f.Id == input.FileId && f.WorkspaceId == snapshot!.WorkspaceId && f.UserId == userId &&
            f.ProjectId == null && f.ConversationId == null && f.Extension == ".pdf" &&
            f.Status == StoredFileStatus.Ready && f.TextExtractionStatus == FileExtractionStatus.Ready, cancellationToken);
        var metadata = ReadPdfMetadata(stored?.MetadataJson);
        if (stored is null || metadata is null || metadata.AcademicProjectId != projectId || metadata.Sha256 is not { Length: 64 })
            return ApiResults.Error(this, 404, "ACADEMIC_PDF_NOT_FOUND", "The PDF is unavailable in this research project.");

        var passage = AcademicPdfPages.SelectPassage(stored.ExtractedText, input.PageNumber, input.Passage);
        if (passage is null)
            return ApiResults.Validation(this, "Select up to 25 words (400 characters) exactly as shown on one preview page.");

        var title = input.Title?.Trim();
        var authors = input.Authors ?? [];
        var sourceType = input.SourceType ?? "other";
        var url = string.IsNullOrWhiteSpace(input.Url) ? null : input.Url.Trim();
        var doi = CatalogIdentity.NormalizeDoi(input.Doi);
        if (string.IsNullOrWhiteSpace(title) || title.Length > 300 || authors.Count > 30 ||
            authors.Any(a => string.IsNullOrWhiteSpace(a) || a.Length > 150) ||
            input.PublicationYear is < 1000 or > 2100 ||
            sourceType is not ("journal_article" or "book" or "book_chapter" or "report" or "thesis" or "other") ||
            (!string.IsNullOrWhiteSpace(input.Doi) && (doi is null || doi.Length > 512 || !AcademicIdentifierValidator.IsValidDoi(doi))) ||
            (url is not null && (url.Length > 2000 || !ResearchCitationUrlPolicy.IsSafe(url))))
            return ApiResults.Validation(this, "Check the title, authors, year, source type, DOI and source link.");
        var enteredNames = authors.Select(AcademicSources.AcademicByline.FromEnteredName).ToArray();
        var identity = new CatalogRecord
        {
            ProviderKey = "private-pdf", ProviderWorkId = metadata.Sha256, Title = title,
            Authors = enteredNames.Select(name => name.Display).ToArray(),
            AuthorByline = enteredNames.Any(name => name.Family is not null) ? enteredNames : null,
            PublicationYear = input.PublicationYear,
            SourceType = sourceType, Doi = doi, LandingUrl = url, AccessLevel = AcademicSources.AcademicAccessLevel.Metadata,
        };
        CatalogRegistry.RegistryIndex? index;
        try { index = registry.Current(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            Microsoft.VisualBasic.FileIO.MalformedLineException)
        {
            return ApiResults.Error(this, 503, "ACADEMIC_CATALOG_UNAVAILABLE", "The publication status check could not complete. Try again.");
        }
        var source = AcademicDiscoverStageHandler.ToWorkflowSource(identity, index, DateTimeOffset.UtcNow) with
        {
            AccessLevel = AcademicAccessLevel.FullText,
            ReviewedPdf = new(stored.Id, stored.OriginalFileName, input.PageNumber, passage),
            AccessNote = "The student reviewed a passage from this uploaded PDF. Citation details were supplied by the student; publication and reuse rights require independent checks.",
        };
        return input.ForManuscript
            ? await CommitManuscriptSourceAsync(snapshot!, source, passage, cancellationToken)
            : await CommitSourceReviewAsync(snapshot!, source, cancellationToken);
    }

    private static PdfReviewMetadata? ReadPdfMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<PdfReviewMetadata>(json, PdfReviewJson); }
        catch (JsonException) { return null; }
    }
}

internal static class AcademicPdfPages
{
    internal static string? SelectPassage(string? extracted, int pageNumber, string? candidate)
    {
        if (candidate is not { Length: > 0 and <= 2000 }) return null;
        var words = candidate.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > 25) return null;
        var passage = string.Join(' ', words);
        if (passage.Length > AcademicIntegrityGuard.MaxQuoteCharacters) return null;
        var page = Read(extracted).FirstOrDefault(p => p.PageNumber == pageNumber);
        if (page is null) return null;
        var pageText = string.Join(' ', page.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return pageText.Contains(passage, StringComparison.Ordinal) ? passage : null;
    }

    internal static IReadOnlyList<AcademicPdfPage> Read(string? extracted)
    {
        if (string.IsNullOrEmpty(extracted)) return [];
        var pages = new List<AcademicPdfPage>();
        var text = new StringBuilder();
        var pageNumber = 0;
        void FinishPage()
        {
            var value = text.ToString().Trim();
            if (pageNumber > 0 && value.Length > 0) pages.Add(new(pageNumber, value));
            text.Clear();
        }
        using var reader = new StringReader(extracted);
        while (reader.ReadLine() is { } line)
        {
            if (line == "[Document content truncated for context safety.]") break;
            if (line.StartsWith("[Page ", StringComparison.Ordinal) && line.EndsWith(']') &&
                int.TryParse(line.AsSpan(6, line.Length - 7), NumberStyles.None, CultureInfo.InvariantCulture, out var next))
            {
                // The extractor emits consecutive physical PDF page numbers, including empty pages.
                // A malformed or ambiguous boundary must not acquire a citation locator.
                if (next != pageNumber + 1) return [];
                FinishPage();
                pageNumber = next;
            }
            else if (pageNumber > 0) text.AppendLine(line);
        }
        FinishPage();
        return pages;
    }
}
