using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Taslim.PdfExtractionWorker;

internal static class PdfParser
{
    public static PdfExtractionResult ExtractFile(string path, int maximumCharacters)
    {
        try
        {
            using var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            using var document = OpenPdfDocument(content);
            return RenderPdfPageText(document, maximumCharacters);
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

    private static PdfExtractionResult RenderPdfPageText(PdfDocument document, int maximumCharacters)
    {
        var text = new StringBuilder();
        long rawLength = 0;
        var truncated = false;
        foreach (var page in document.GetPages())
        {
            var heading = $"[Page {page.Number}]";
            rawLength += heading.Length + Environment.NewLine.Length;
            if (!AppendLine(heading)) break;

            // Recover word gaps from glyph positions while retaining this physical page's content order.
            var remaining = ContentOrderTextExtractor.GetText(page).AsSpan();
            rawLength += remaining.Length + Environment.NewLine.Length;
            while (true)
            {
                var separator = remaining.IndexOfAny('\r', '\n');
                var line = separator < 0 ? remaining : remaining[..separator];
                // Distinguish the physical page headings emitted above from page text.
                var escape = line.StartsWith("[Page ", StringComparison.Ordinal)
                    || line.StartsWith("[Document content truncated", StringComparison.Ordinal);
                if (!AppendLine(line, escape)) return Ready();
                if (separator < 0) break;
                var separatorLength = remaining[separator..].StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1;
                remaining = remaining[(separator + separatorLength)..];
            }
        }
        return text.Length == 0 ? PdfExtractionResult.Failed("EXTRACTION_EMPTY", "{\"kind\":\"pdf\"}") : Ready();

        bool AppendLine(ReadOnlySpan<char> line, bool escape = false)
        {
            var normalized = line.TrimEnd();
            var available = maximumCharacters - text.Length;
            if (escape && available > 0)
            {
                text.Append(' ');
                available--;
            }
            if (normalized.Length < available)
            {
                text.Append(normalized).Append('\n');
                return true;
            }

            truncated = true;
            text.Append(normalized[..available]);
            text.Length = Math.Max(0, maximumCharacters - 80);
            text.Append("\n\n[Document content truncated for context safety.]");
            return false;
        }

        PdfExtractionResult Ready() => new(PdfExtractionStatus.Ready, text.ToString(), text.Length,
            $"{{\"kind\":\"pdf\",\"bounded\":{(truncated || rawLength > text.Length ? "true" : "false")} }}");
    }
}
