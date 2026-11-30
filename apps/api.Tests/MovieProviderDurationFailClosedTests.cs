using System.Reflection;
using Taslim.Api.Generation;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Xunit;

namespace Taslim.Api.Tests;

// Provider-free regression for #263/#361's shared worker publication seam.
// The parser is intentionally private; reflection avoids expanding production API.
public sealed class MovieProviderDurationFailClosedTests
{
    private static int? Parse(string? metadata)
    {
        var parser = typeof(GenerationJobWorker).GetMethod(
            "ReadDurationSeconds", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(parser);
        return (int?)parser!.Invoke(null, [metadata]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("{}")]
    [InlineData("{\"durationSeconds\":null}")]
    [InlineData("{\"durationSeconds\":\"8\"}")]
    [InlineData("{\"durationSeconds\":true}")]
    [InlineData("{\"durationSeconds\":[]}")]
    [InlineData("{\"durationSeconds\":{}}")]
    [InlineData("{\"durationSeconds\":8.5}")]
    [InlineData("{\"durationSeconds\":0}")]
    [InlineData("{\"durationSeconds\":-1}")]
    [InlineData("{\"durationSeconds\":3601}")]
    [InlineData("{\"durationSeconds\":2147483648}")]
    [InlineData("{\"durationSeconds\":}")]
    public void Missing_malformed_or_out_of_range_measured_duration_is_rejected(string? metadata)
    {
        Assert.Null(Parse(metadata));
    }

    [Theory]
    [InlineData("{\"durationSeconds\":1}", 1)]
    [InlineData("{\"durationSeconds\":8}", 8)]
    [InlineData("{\"durationSeconds\":3600}", 3600)]
    public void Bounded_numeric_measured_duration_is_accepted(string metadata, int expected)
    {
        Assert.Equal(expected, Parse(metadata));
    }

    [Theory]
    [InlineData("USD", "Actual", 0.037, true, "Actual")]
    [InlineData("usd", "actual", 0.0, true, "Actual")]
    [InlineData("EUR", "Actual", 0.037, false, "Unknown")]
    [InlineData("USD", "Estimated", 0.037, false, "Estimated")]
    [InlineData("USD", "Unknown", 0.037, false, "Estimated")]
    [InlineData("USD", "Actual", -0.01, false, "Estimated")]
    [InlineData(null, "Actual", 0.037, false, "Unknown")]
    public void Invalid_movie_output_counts_only_valid_reported_usd_as_actual(
        string? currency, string basis, double amount, bool known, string expectedBasis)
    {
        var usage = new AiUsageMetadata(
            "fake", "fake", null, null, null, 0.05m, (decimal)amount, 1, "failed",
            false, Currency: currency, CostBasis: basis);

        var result = GenerationJobWorker.NormalizeMovieOutputFailureUsage(usage);

        Assert.NotNull(result);
        Assert.Equal(known ? (decimal?)amount : null, result.ActualCost);
        Assert.Equal(expectedBasis, result.CostBasis);
        Assert.Equal(currency?.Equals("USD", StringComparison.OrdinalIgnoreCase) == true ? (decimal?)0.05m : null, result.EstimatedCost);
    }
}
