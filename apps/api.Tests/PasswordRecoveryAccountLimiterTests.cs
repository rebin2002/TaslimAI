using Taslim.Api.Email;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class PasswordRecoveryAccountLimiterTests
{
    [Fact]
    public void Fixed_windows_are_isolated_by_resolved_account_id()
    {
        var limiter = new PasswordRecoveryAccountLimiter(new MutableTimeProvider());
        var accountA = UserId(1);
        var accountB = UserId(2);

        for (var index = 0; index < PasswordRecoveryAccountLimiter.RequestsPerWindow; index++)
        {
            using var permit = limiter.TryAcquire(accountA);
            Assert.NotNull(permit);
        }

        Assert.Null(limiter.TryAcquire(accountA));
        using var independent = limiter.TryAcquire(accountB);
        Assert.NotNull(independent);
    }

    [Fact]
    public void Concurrency_is_limited_per_account_without_using_shared_peer_identity()
    {
        var limiter = new PasswordRecoveryAccountLimiter(new MutableTimeProvider());
        var accountA = UserId(3);
        var accountB = UserId(4);
        var first = limiter.TryAcquire(accountA);
        var second = limiter.TryAcquire(accountA);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(limiter.TryAcquire(accountA));

        using var independent = limiter.TryAcquire(accountB);
        Assert.NotNull(independent);

        first!.Dispose();
        using var sameAccountAfterRelease = limiter.TryAcquire(accountA);
        Assert.NotNull(sameAccountAfterRelease);
        second!.Dispose();
    }

    [Fact]
    public void All_unknown_addresses_share_one_bucket_while_known_accounts_remain_independent()
    {
        var limiter = new PasswordRecoveryAccountLimiter(new MutableTimeProvider());

        for (var index = 0; index < PasswordRecoveryAccountLimiter.RequestsPerWindow; index++)
        {
            using var unknownAddress = limiter.TryAcquire(null);
            Assert.NotNull(unknownAddress);
        }

        Assert.Null(limiter.TryAcquire(null));
        using var knownAccount = limiter.TryAcquire(UserId(5));
        Assert.NotNull(knownAccount);
    }

    [Fact]
    public void Partition_state_is_capped_and_expired_entries_are_reclaimed()
    {
        var clock = new MutableTimeProvider();
        const int capacity = 8;
        var limiter = new PasswordRecoveryAccountLimiter(
            clock,
            maximumPartitions: capacity,
            requestsPerWindow: 100,
            concurrentRequestsPerAccount: 10,
            window: TimeSpan.FromSeconds(30));

        for (var index = 1; index <= capacity; index++)
        {
            using var account = limiter.TryAcquire(UserId(index));
            Assert.NotNull(account);
        }

        Assert.Null(limiter.TryAcquire(UserId(capacity + 1)));
        Assert.Null(limiter.TryAcquire(null));

        clock.Advance(TimeSpan.FromSeconds(31));
        using var reclaimed = limiter.TryAcquire(UserId(capacity + 1));
        Assert.NotNull(reclaimed);
    }

    [Fact]
    public void Rejected_concurrency_does_not_spend_a_fixed_window_permit_and_leases_are_idempotent()
    {
        var limiter = new PasswordRecoveryAccountLimiter(
            new MutableTimeProvider(),
            requestsPerWindow: 3,
            concurrentRequestsPerAccount: 1);
        var account = UserId(9);
        var held = limiter.TryAcquire(account);

        Assert.NotNull(held);
        Assert.Null(limiter.TryAcquire(account));
        held!.Dispose();
        held.Dispose();

        using (var second = limiter.TryAcquire(account))
            Assert.NotNull(second);
        using (var third = limiter.TryAcquire(account))
            Assert.NotNull(third);
        Assert.Null(limiter.TryAcquire(account));
    }

    private static Guid UserId(int value) => new(value, 0, 0, new byte[8]);

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset utcNow = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan duration) => utcNow = utcNow.Add(duration);
    }
}
