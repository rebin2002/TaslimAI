using Taslim.Api.Music;

namespace Taslim.Api.Tests;

/// <summary>
/// Test-only owner-margin approval for synthetic accounting fixtures. These tests do not dispatch
/// real Music provider calls; policy enforcement remains covered by MusicOwnerMarginIntegrationTests.
/// </summary>
internal sealed class SyntheticTestMusicOwnerMarginService : IMusicOwnerMarginService
{
    public Task<decimal> GetMinimumMarginPercentAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(25m);

    public Task<MusicOwnerMarginUpdateResult> UpdateMinimumMarginPercentAsync(
        Guid actorUserId,
        decimal minimumMarginPercent,
        decimal expectedMarginPercent,
        string? requestId,
        CancellationToken cancellationToken = default) =>
        Task.FromException<MusicOwnerMarginUpdateResult>(
            new NotSupportedException("Synthetic test owner-margin settings are immutable."));

    public Task EnsurePaidDispatchAllowedAsync(
        string? providerKey,
        Guid generationJobId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}
