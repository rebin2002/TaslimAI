using System.Globalization;

namespace Taslim.Api.AcademicWorkflow;

internal static class AcademicPdfEvidence
{
    public static bool HasReviewedPassage(AcademicSourceRecord source) =>
        source.AccessLevel == AcademicAccessLevel.FullText
        && source.ReviewedPdf is { PageNumber: > 0, FileName.Length: > 0, Passage.Length: > 0 and <= AcademicIntegrityGuard.MaxQuoteCharacters } pdf
        && pdf.FileId != Guid.Empty && !string.IsNullOrWhiteSpace(pdf.Passage);

    public static string Locator(AcademicReviewedPdf pdf) =>
        "PDF p. " + pdf.PageNumber.ToString(CultureInfo.InvariantCulture);

    public static bool Supports(AcademicSourceRecord source, string passage, string? locator)
    {
        if (source.ReviewedPdf is { } pdf)
            return HasReviewedPassage(source) && locator == Locator(pdf) && passage == pdf.Passage;
        return locator is null && !string.IsNullOrWhiteSpace(passage) &&
            AcademicAccessRules.NormalizeForContainment(source.AbstractText).Contains(passage, StringComparison.Ordinal);
    }
}
