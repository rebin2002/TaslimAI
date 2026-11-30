namespace Taslim.PdfExtractionWorker;

public sealed record PdfWorkerOptions
{
    public const long ExistingUploadLimitBytes = 25L * 1024 * 1024;
    public const int DefaultTimeoutMillisecondsCandidate = 10_000;
    public const int DefaultMaxConcurrencyCandidate = 2;
    public const int DefaultMaxExtractedTextCharacters = 80_000;

    public long MaxInputBytes => ExistingUploadLimitBytes;
    public int TimeoutMilliseconds { get; init; } = DefaultTimeoutMillisecondsCandidate;
    public int MaxConcurrency { get; init; } = DefaultMaxConcurrencyCandidate;
    public int MaxExtractedTextCharacters { get; init; } = DefaultMaxExtractedTextCharacters;
    public bool RequireFiniteContainerMemoryLimit { get; internal init; } = true;

    public static PdfWorkerOptions FromEnvironment()
    {
        var timeout = ReadInt("PDF_WORKER_TIMEOUT_MS", DefaultTimeoutMillisecondsCandidate, 100, 600_000);
        var concurrency = ReadInt("PDF_WORKER_MAX_CONCURRENCY", DefaultMaxConcurrencyCandidate, 1, 8);
        var outputCharacters = ReadInt("PDF_WORKER_MAX_EXTRACTED_CHARACTERS", DefaultMaxExtractedTextCharacters, 1_000, 1_000_000);

        return new PdfWorkerOptions
        {
            TimeoutMilliseconds = timeout,
            MaxConcurrency = concurrency,
            MaxExtractedTextCharacters = outputCharacters,
        };
    }

    private static int ReadInt(string name, int defaultValue, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;
        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"{name} must be an integer from {minimum} through {maximum}.");
        return parsed;
    }

}
