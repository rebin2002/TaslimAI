namespace Taslim.Api.Email;

/// <summary>
/// Applies short-lived fixed-window and in-flight limits after a recovery email
/// has been resolved to an account. It never partitions on peer addresses,
/// forwarded headers, or caller-supplied email strings. Unknown and inactive
/// accounts share one bucket, and the number of retained account buckets is
/// capped so requests cannot create unbounded state.
/// </summary>
public sealed class PasswordRecoveryAccountLimiter
{
    public const int MaximumTrackedPartitions = 4096;
    public const int RequestsPerWindow = 30;
    public const int ConcurrentRequestsPerAccount = 2;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly object sync = new();
    private readonly Dictionary<PartitionKey, PartitionState> partitions = [];
    private readonly TimeProvider timeProvider;
    private readonly int maximumPartitions;
    private readonly int requestsPerWindow;
    private readonly int concurrentRequestsPerAccount;
    private readonly TimeSpan window;
    private int callsSinceSweep;

    public PasswordRecoveryAccountLimiter(
        TimeProvider timeProvider,
        int maximumPartitions = MaximumTrackedPartitions,
        int requestsPerWindow = RequestsPerWindow,
        int concurrentRequestsPerAccount = ConcurrentRequestsPerAccount,
        TimeSpan? window = null)
    {
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        if (maximumPartitions < 1) throw new ArgumentOutOfRangeException(nameof(maximumPartitions));
        if (requestsPerWindow < 1) throw new ArgumentOutOfRangeException(nameof(requestsPerWindow));
        if (concurrentRequestsPerAccount < 1) throw new ArgumentOutOfRangeException(nameof(concurrentRequestsPerAccount));

        this.maximumPartitions = maximumPartitions;
        this.requestsPerWindow = requestsPerWindow;
        this.concurrentRequestsPerAccount = concurrentRequestsPerAccount;
        this.window = window ?? Window;
        if (this.window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
    }

    /// <summary>
    /// Acquires both account limits. A null result means the account window,
    /// per-account concurrency, or bounded partition capacity is exhausted.
    /// Callers must keep the returned lease until the request's expensive work
    /// has completed and dispose it on every exit path.
    /// </summary>
    public IDisposable? TryAcquire(Guid? resolvedUserId)
    {
        var key = resolvedUserId is { } userId && userId != Guid.Empty
            ? new PartitionKey(userId, IsUnknown: false)
            : new PartitionKey(Guid.Empty, IsUnknown: true);
        var now = timeProvider.GetUtcNow();

        lock (sync)
        {
            callsSinceSweep++;
            if (callsSinceSweep >= 64 || partitions.Count >= maximumPartitions)
            {
                SweepExpiredPartitions(now);
                callsSinceSweep = 0;
            }

            if (!partitions.TryGetValue(key, out var state))
            {
                if (partitions.Count >= maximumPartitions)
                    return null;

                state = new PartitionState(now);
                partitions.Add(key, state);
            }
            else if (now - state.WindowStartedAt >= window)
            {
                state.WindowStartedAt = now;
                state.RequestCount = 0;
            }

            if (state.RequestCount >= requestsPerWindow
                || state.ActiveRequests >= concurrentRequestsPerAccount)
                return null;

            state.RequestCount++;
            state.ActiveRequests++;
            return new Lease(this, key, state);
        }
    }

    private void SweepExpiredPartitions(DateTimeOffset now)
    {
        List<PartitionKey>? expired = null;
        foreach (var (key, state) in partitions)
        {
            if (state.ActiveRequests == 0 && now - state.WindowStartedAt >= window)
                (expired ??= []).Add(key);
        }

        if (expired is null)
            return;

        foreach (var key in expired)
            partitions.Remove(key);
    }

    private void Release(PartitionKey key, PartitionState expectedState)
    {
        lock (sync)
        {
            if (partitions.TryGetValue(key, out var current)
                && ReferenceEquals(current, expectedState)
                && current.ActiveRequests > 0)
                current.ActiveRequests--;
        }
    }

    private readonly record struct PartitionKey(Guid UserId, bool IsUnknown);

    private sealed class PartitionState(DateTimeOffset windowStartedAt)
    {
        public DateTimeOffset WindowStartedAt { get; set; } = windowStartedAt;
        public int RequestCount { get; set; }
        public int ActiveRequests { get; set; }
    }

    private sealed class Lease(PasswordRecoveryAccountLimiter owner, PartitionKey key, PartitionState state) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                owner.Release(key, state);
        }
    }
}
