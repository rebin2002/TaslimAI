using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;

namespace Taslim.PdfExtractionWorker;

internal static class PdfParser
{
    public static PdfExtractionResult ExtractFile(string path, int maximumCharacters)
    {
        try
        {
            string text;
            using (var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
            {
                using var document = OpenPdfDocument(content);
                text = RenderPdfPageText(document);
            }

            var normalized = NormalizeAndBound(text, maximumCharacters);
            if (string.IsNullOrWhiteSpace(normalized))
                return PdfExtractionResult.Failed("EXTRACTION_EMPTY", "{\"kind\":\"pdf\"}");

            var bounded = text.Length > normalized.Length;
            return new PdfExtractionResult(
                PdfExtractionStatus.Ready,
                normalized,
                normalized.Length,
                $"{{\"kind\":\"pdf\",\"bounded\":{(bounded ? "true" : "false")} }}");
        }
        // Keep the current extraction boundary's generic error contract; never return parser
        // messages because they can quote source tokens from the uploaded document.
        catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException or InvalidOperationException)
        {
            return PdfExtractionResult.Failed();
        }
        catch (Exception exception) when (exception is PdfDocumentFormatException or ArgumentOutOfRangeException)
        {
            return PdfExtractionResult.Failed();
        }
    }

    private static string NormalizeAndBound(string text, int maximumCharacters)
    {
        var normalized = string.Join('\n', text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n').Select(line => line.TrimEnd()));
        return normalized.Length <= maximumCharacters
            ? normalized
            : normalized[..Math.Max(0, maximumCharacters - 80)] + "\n\n[Document content truncated for context safety.]";
    }

    private static PdfDocument OpenPdfDocument(Stream content)
    {
        // A missing or unresolved /Root is classified as a malformed upload only at the parser's
        // open point. This matches current main; later null references remain unexpected faults.
        try
        {
            return PdfDocument.Open(content);
        }
        catch (Exception exception) when (exception is PdfDocumentFormatException or ArgumentOutOfRangeException or NullReferenceException)
        {
            throw new InvalidDataException("The PDF could not be parsed.", exception);
        }
    }

    private static string RenderPdfPageText(PdfDocument document)
    {
        var builder = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            builder.AppendLine($"[Page {page.Number}]");
            builder.AppendLine(page.Text);
        }
        return builder.ToString();
    }
}
