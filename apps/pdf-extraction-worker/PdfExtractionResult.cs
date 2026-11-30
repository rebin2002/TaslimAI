using System.Text.Json;
using System.Text.Json.Serialization;

namespace Taslim.PdfExtractionWorker;

public enum PdfExtractionStatus
{
    Ready,
    Failed,
    Busy,
}

/// <summary>
/// PDF-only equivalent of the current API extraction result. Failures intentionally omit parser
/// diagnostics and retain the existing EXTRACTION_FAILED / EXTRACTION_EMPTY codes.
/// </summary>
public sealed record PdfExtractionResult(
    PdfExtractionStatus Status,
    string? ExtractedText,
    int? ExtractedTextLength,
    string? MetadataJson,
    string? FailureCode = null)
{
    public static PdfExtractionResult Busy() => new(PdfExtractionStatus.Busy, null, null, null);

    public static PdfExtractionResult Failed(string failureCode = "EXTRACTION_FAILED", string? metadataJson = null) =>
        new(PdfExtractionStatus.Failed, null, null, metadataJson, failureCode);
}

internal static class PdfWorkerJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
}
