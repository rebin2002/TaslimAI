using Taslim.Api.Movies;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieApprovedRenderFrameTests
{
    [Theory]
    [InlineData("16:9", 1672, 941, "1664:936")]
    [InlineData("9:16", 941, 1672, "936:1664")]
    [InlineData("16:9", 1536, 1024, "1536:864")]
    [InlineData("9:16", 1024, 1536, "864:1536")]
    [InlineData("16:9", 1919, 1080, "1904:1071")]
    public void Uploaded_and_generated_frames_fit_the_provider_ratio_without_upscaling(
        string ratio, int width, int height, string expectedCrop)
    {
        var crop = MovieApprovedRenderFrame.CropForAspectRatio(ratio, width, height);
        Assert.Equal(expectedCrop, crop);
        var dimensions = crop!.Split(':').Select(int.Parse).ToArray();
        Assert.True(dimensions[0] <= width && dimensions[1] <= height);
        Assert.Equal(ratio == "16:9" ? 16L * dimensions[1] : 9L * dimensions[1],
            ratio == "16:9" ? 9L * dimensions[0] : 16L * dimensions[0]);
    }

    [Theory]
    [InlineData("16:9", 1920, 1080)]
    [InlineData("9:16", 1080, 1920)]
    [InlineData("16:9", 1664, 936)]
    public void Exact_frames_keep_the_original_bytes_without_preparation(string ratio, int width, int height)
    {
        Assert.Null(MovieApprovedRenderFrame.CropForAspectRatio(ratio, width, height));
    }

    [Fact]
    public void A_frame_too_small_for_the_requested_ratio_is_rejected()
    {
        Assert.Throws<MovieVideoProviderException>(() =>
            MovieApprovedRenderFrame.CropForAspectRatio("16:9", 8, 8));
    }
}
