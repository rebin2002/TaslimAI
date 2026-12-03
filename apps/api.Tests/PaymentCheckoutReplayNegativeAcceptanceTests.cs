using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Domain;
using Taslim.Api.Payments;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

// Provider-free negative acceptance for the canonical checkout replay contract.
// Exact replay may return the original safe synthetic URL or explicitly fail closed; this
// test does not require persisting a raw checkout URL.
public sealed class PaymentCheckoutReplayNegativeAcceptanceTests
{
    private const string IdempotencyKey = "checkout-replay-contract-key";
    private const string SuccessUrl = "https://example.test/success";
    private const string CancelUrl = "https://example.test/cancel";
    private static readonly Guid TestOwnerUserId = Guid.Parse("11111111-1111-4111-8111-111111111111");

    [Fact]
    public async Task First_checkout_returns_a_usable_synthetic_destination()
    {
        var workspace = NewWorkspace();
        await using var store = await SqliteCheckoutTestStore.CreateAsync(workspace);
        var provider = new FakeCheckoutProvider("fake");

        var result = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);

        Assert.True(result.Available, "A first synthetic checkout should be available.");
        Assert.NotNull(result.CheckoutSessionId);
        Assert.True(IsSafeSyntheticDestination(result.CheckoutUrl), "The fake provider must return only its synthetic HTTPS destination.");
        Assert.Equal(FakeCheckoutProvider.UrlForCall(1), result.CheckoutUrl);
        Assert.Equal(1, provider.CheckoutCreateCallCount);
    }

    [Fact]
    public async Task Exact_replay_returns_the_same_safe_destination_or_explicitly_fails_closed()
    {
        var workspace = NewWorkspace();
        await using var store = await SqliteCheckoutTestStore.CreateAsync(workspace);
        var provider = new FakeCheckoutProvider("fake");

        var first = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);
        AssertUsableFirstCheckout(first, provider);

        // Each invocation uses a fresh DbContext, so the replay is read from durable SQLite state.
        var replay = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);
        var reusableDestination = replay.Available
            && replay.CheckoutSessionId == first.CheckoutSessionId
            && IsSafeSyntheticDestination(replay.CheckoutUrl)
            && string.Equals(replay.CheckoutUrl, first.CheckoutUrl, StringComparison.Ordinal);
        var explicitFailClosed = !replay.Available && replay.CheckoutUrl is null;

        var failures = new List<string>();
        if (!reusableDestination && !explicitFailClosed)
            failures.Add("Exact replay must return the same safe reusable destination or be explicitly unavailable; Available=true with a null, unsafe, or different URL is forbidden.");
        if (provider.CheckoutCreateCallCount != 1)
            failures.Add($"Exact replay must not call the provider again; observed {provider.CheckoutCreateCallCount} calls.");

        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    [Fact]
    public async Task Exact_replay_invokes_the_fake_provider_at_most_once()
    {
        var workspace = NewWorkspace();
        await using var store = await SqliteCheckoutTestStore.CreateAsync(workspace);
        var provider = new FakeCheckoutProvider("fake");

        _ = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);
        _ = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);

        Assert.Equal(1, provider.CheckoutCreateCallCount);
    }

    [Fact]
    public async Task Same_key_with_a_different_plan_is_rejected_without_reusing_the_original_session()
    {
        var workspace = NewWorkspace();
        await using var store = await SqliteCheckoutTestStore.CreateAsync(workspace);
        var provider = new FakeCheckoutProvider("fake");

        var first = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);
        AssertUsableFirstCheckout(first, provider);

        var changedRequest = await CreateCheckoutAsync(store, workspace.Id, "mega", IdempotencyKey, "fake", provider);

        AssertMismatchFailsClosed(first, changedRequest, (provider, 1));
    }

    [Fact]
    public async Task Same_key_with_a_changed_plan_amount_is_rejected_without_reusing_the_original_session()
    {
        var workspace = NewWorkspace();
        await using var store = await SqliteCheckoutTestStore.CreateAsync(workspace);
        var provider = new FakeCheckoutProvider("fake");

        var first = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);
        AssertUsableFirstCheckout(first, provider);

        await using (var db = store.CreateDbContext())
        {
            var plan = await db.Plans.SingleAsync(item => item.Code == "pro");
            plan.MonthlyPriceUsd += 1.25m;
            plan.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var changedRequest = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);

        AssertMismatchFailsClosed(first, changedRequest, (provider, 1));
    }

    [Fact]
    public async Task Same_key_with_a_different_configured_provider_is_rejected_without_reusing_the_original_session()
    {
        var workspace = NewWorkspace();
        await using var store = await SqliteCheckoutTestStore.CreateAsync(workspace);
        var originalProvider = new FakeCheckoutProvider("fake");
        var changedProvider = new FakeCheckoutProvider("alternate-fake");

        var first = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", originalProvider, changedProvider);
        AssertUsableFirstCheckout(first, originalProvider);

        var changedRequest = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "alternate-fake", originalProvider, changedProvider);

        AssertMismatchFailsClosed(first, changedRequest, (originalProvider, 1), (changedProvider, 0));
    }

    [Fact]
    public async Task Caller_without_workspace_billing_role_is_rejected_before_persistence_or_provider_call()
    {
        var callerWorkspace = NewWorkspace();
        var workspace = NewWorkspace();
        await using var store = await SqliteCheckoutTestStore.CreateAsync(callerWorkspace, workspace);
        await store.RemoveMembershipAsync(TestOwnerUserId, workspace.Id);
        var ordinaryMemberId = await store.AddMemberAsync(workspace.Id, WorkspaceRole.Member);
        var provider = new FakeCheckoutProvider("fake");

        var outsiderResult = await CreateCheckoutAsAsync(store, Guid.NewGuid(), workspace.Id, "pro", IdempotencyKey, "fake", provider);
        var memberResult = await CreateCheckoutAsAsync(store, ordinaryMemberId, workspace.Id, "pro", IdempotencyKey, "fake", provider);
        var crossWorkspaceOwnerResult = await CreateCheckoutAsync(store, workspace.Id, "pro", IdempotencyKey, "fake", provider);

        AssertWorkspaceAccessDenied(outsiderResult);
        AssertWorkspaceAccessDenied(memberResult);
        AssertWorkspaceAccessDenied(crossWorkspaceOwnerResult);
        Assert.Equal(0, provider.CheckoutCreateCallCount);
        await using var db = store.CreateDbContext();
        Assert.Empty(await db.CheckoutSessions.ToListAsync());
    }

    [Fact]
    public async Task Same_idempotency_key_in_another_workspace_is_isolated_at_the_provider()
    {
        var workspaceA = NewWorkspace();
        var workspaceB = NewWorkspace();
        await using var store = await SqliteCheckoutTestStore.CreateAsync(workspaceA, workspaceB);
        var provider = new FakeCheckoutProvider("fake");

        var checkoutA = await CreateCheckoutAsync(store, workspaceA.Id, "pro", IdempotencyKey, "fake", provider);
        var checkoutB = await CreateCheckoutAsync(store, workspaceB.Id, "pro", IdempotencyKey, "fake", provider);

        Assert.True(IsUsableDestination(checkoutA), "Workspace A should receive its own usable synthetic checkout.");
        Assert.True(IsUsableDestination(checkoutB), "Workspace B should receive its own usable synthetic checkout.");
        Assert.NotEqual(checkoutA.CheckoutSessionId, checkoutB.CheckoutSessionId);
        Assert.Equal(2, provider.CheckoutCreateCallCount);
        Assert.Equal(2, provider.DistinctSessionsCreated);
        var providerKeys = provider.Requests.Select(request => request.IdempotencyKey).ToArray();
        Assert.Equal(2, providerKeys.Distinct(StringComparer.Ordinal).Count());
        Assert.All(providerKeys, key => Assert.Matches("^[0-9a-f]{64}$", key));
        Assert.DoesNotContain(IdempotencyKey, providerKeys);

        await using var db = store.CreateDbContext();
        var persistedSessions = await db.CheckoutSessions
            .Where(item => item.IdempotencyKey == IdempotencyKey)
            .ToListAsync();
        Assert.Equal(2, persistedSessions.Count);
        Assert.Equal(2, persistedSessions.Select(item => item.WorkspaceId).Distinct().Count());
        Assert.Equal(2, persistedSessions.Select(item => item.ProviderSessionReference).Distinct().Count());
    }

    [Fact]
    public async Task Provider_key_is_stable_for_a_retry_of_the_same_workspace_intent()
    {
        var workspace = NewWorkspace();
        var provider = new FakeCheckoutProvider("fake");
        string? firstProviderReference;
        await using (var firstStore = await SqliteCheckoutTestStore.CreateAsync(workspace))
        {
            var first = await CreateCheckoutAsync(firstStore, workspace.Id, "pro", "  stable-retry-key  ", "fake", provider);
            Assert.True(IsUsableDestination(first));
            await using var db = firstStore.CreateDbContext();
            firstProviderReference = await db.CheckoutSessions
                .Where(item => item.Id == first.CheckoutSessionId)
                .Select(item => item.ProviderSessionReference)
                .SingleAsync();
        }

        // A fresh empty local store simulates a retry after an uncertain persistence boundary;
        // the provider-faithful fake must map the same workspace/client intent to the same session.
        await using (var retryStore = await SqliteCheckoutTestStore.CreateAsync(CopyWorkspace(workspace)))
        {
            var retry = await CreateCheckoutAsync(retryStore, workspace.Id, "pro", "stable-retry-key", "fake", provider);
            Assert.True(IsUsableDestination(retry));
            Assert.Equal(provider.Requests[0].IdempotencyKey, provider.Requests[1].IdempotencyKey);
            Assert.Equal(1, provider.DistinctSessionsCreated);
            Assert.Equal(2, provider.CheckoutCreateCallCount);
            await using var db = retryStore.CreateDbContext();
            var retryProviderReference = await db.CheckoutSessions
                .Where(item => item.Id == retry.CheckoutSessionId)
                .Select(item => item.ProviderSessionReference)
                .SingleAsync();
            Assert.Equal(firstProviderReference, retryProviderReference);
        }
    }

    private static async Task<CheckoutSessionResult> CreateCheckoutAsync(
        SqliteCheckoutTestStore store,
        Guid workspaceId,
        string planCode,
        string idempotencyKey,
        string selectedProvider,
        params IPaymentProvider[] providers) =>
        await CreateCheckoutAsAsync(store, TestOwnerUserId, workspaceId, planCode, idempotencyKey, selectedProvider, providers);

    private static async Task<CheckoutSessionResult> CreateCheckoutAsAsync(
        SqliteCheckoutTestStore store,
        Guid userId,
        Guid workspaceId,
        string planCode,
        string idempotencyKey,
        string selectedProvider,
        params IPaymentProvider[] providers)
    {
        await using var db = store.CreateDbContext();
        var service = new CheckoutSessionService(
            db,
            new WorkspaceAccessService(db),
            Options.Create(new BillingOptions
            {
                // Enabled only in this synthetic, local test fixture so the service path can be exercised.
                // No application setting, default, or customer charging state is changed.
                CustomerChargingEnabled = true,
                Provider = selectedProvider,
            }),
            providers,
            NullLogger<CheckoutSessionService>.Instance);

        return await service.CreateAsync(userId, workspaceId, planCode, idempotencyKey, SuccessUrl, CancelUrl);
    }

    private static void AssertWorkspaceAccessDenied(CheckoutSessionResult result)
    {
        Assert.False(result.Available);
        Assert.Equal("CHECKOUT_WORKSPACE_ACCESS_DENIED", result.Code);
        Assert.Null(result.CheckoutSessionId);
        Assert.Null(result.CheckoutUrl);
    }

    private static void AssertUsableFirstCheckout(CheckoutSessionResult result, FakeCheckoutProvider provider)
    {
        Assert.True(result.Available, "The initial provider-free checkout must be available.");
        Assert.NotNull(result.CheckoutSessionId);
        Assert.True(IsSafeSyntheticDestination(result.CheckoutUrl), "The first checkout must expose the usable synthetic HTTPS URL returned by the fake provider.");
        Assert.Equal(FakeCheckoutProvider.UrlForCall(1), result.CheckoutUrl);
        Assert.Equal(1, provider.CheckoutCreateCallCount);
    }

    private static void AssertMismatchFailsClosed(
        CheckoutSessionResult original,
        CheckoutSessionResult changedRequest,
        params (FakeCheckoutProvider Provider, int ExpectedCalls)[] expectedCalls)
    {
        var failures = new List<string>();
        if (changedRequest.Available)
            failures.Add("A changed plan, amount, or provider under an existing idempotency key must fail closed.");
        if (changedRequest.CheckoutSessionId == original.CheckoutSessionId)
            failures.Add("A changed request must not reuse the original checkout-session identifier.");
        if (changedRequest.CheckoutUrl is not null)
            failures.Add("A changed request rejected by the idempotency binding must not return a checkout URL.");

        foreach (var (provider, expected) in expectedCalls)
        {
            if (provider.CheckoutCreateCallCount != expected)
                failures.Add($"Provider '{provider.Key}' expected {expected} invocation(s), observed {provider.CheckoutCreateCallCount}.");
        }

        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    private static bool IsUsableDestination(CheckoutSessionResult result) =>
        result.Available
        && result.CheckoutSessionId.HasValue
        && IsSafeSyntheticDestination(result.CheckoutUrl);

    private static bool IsSafeSyntheticDestination(string? checkoutUrl) =>
        Uri.TryCreate(checkoutUrl, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, "checkout.example.test", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/synthetic/session/", StringComparison.Ordinal)
        && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment);

    private static Workspace NewWorkspace() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Checkout Replay Test Workspace",
        Slug = $"checkout-{Guid.NewGuid():N}",
        Type = WorkspaceType.Personal,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private static Workspace CopyWorkspace(Workspace workspace) => new()
    {
        Id = workspace.Id,
        Name = workspace.Name,
        Slug = workspace.Slug,
        Type = workspace.Type,
        CreatedAt = workspace.CreatedAt,
        UpdatedAt = workspace.UpdatedAt,
        IsArchived = workspace.IsArchived,
    };

    private sealed class SqliteCheckoutTestStore(SqliteConnection connection, DbContextOptions<TaslimDbContext> options) : IAsyncDisposable
    {
        public static async Task<SqliteCheckoutTestStore> CreateAsync(params Workspace[] workspaces)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
            var store = new SqliteCheckoutTestStore(connection, options);

            try
            {
                await using var db = store.CreateDbContext();
                await db.Database.EnsureCreatedAsync();
                var now = DateTime.UtcNow;
                db.Users.Add(new ApplicationUser
                {
                    Id = TestOwnerUserId,
                    UserName = "checkout-test-owner",
                    NormalizedUserName = "CHECKOUT-TEST-OWNER",
                    DisplayName = "Synthetic checkout owner",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                db.Workspaces.AddRange(workspaces);
                db.WorkspaceMembers.AddRange(workspaces.Select(workspace => new WorkspaceMember
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = workspace.Id,
                    UserId = TestOwnerUserId,
                    Role = WorkspaceRole.Owner,
                    JoinedAt = now,
                }));
                await db.SaveChangesAsync();
                return store;
            }
            catch
            {
                await store.DisposeAsync();
                throw;
            }
        }

        public async Task<Guid> AddMemberAsync(Guid workspaceId, WorkspaceRole role)
        {
            var now = DateTime.UtcNow;
            var member = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = $"checkout-test-member-{Guid.NewGuid():N}",
                DisplayName = "Synthetic checkout member",
                CreatedAt = now,
                UpdatedAt = now,
            };
            await using var db = CreateDbContext();
            db.Users.Add(member);
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspaceId,
                UserId = member.Id,
                Role = role,
                JoinedAt = now,
            });
            await db.SaveChangesAsync();
            return member.Id;
        }

        public async Task RemoveMembershipAsync(Guid userId, Guid workspaceId)
        {
            await using var db = CreateDbContext();
            var membership = await db.WorkspaceMembers.SingleAsync(item => item.UserId == userId && item.WorkspaceId == workspaceId);
            db.WorkspaceMembers.Remove(membership);
            await db.SaveChangesAsync();
        }

        public TaslimDbContext CreateDbContext() => new(options);

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class FakeCheckoutProvider(string key) : IPaymentProvider
    {
        private readonly object sync = new();
        private readonly Dictionary<string, ProviderCheckoutSessionResult> sessionsByIdempotencyKey = new(StringComparer.Ordinal);
        private readonly List<ProviderCheckoutRequest> requests = [];
        private int checkoutCreateCallCount;

        public string Key { get; } = key;
        public int CheckoutCreateCallCount => Volatile.Read(ref checkoutCreateCallCount);
        public int DistinctSessionsCreated
        {
            get
            {
                lock (sync) return sessionsByIdempotencyKey.Count;
            }
        }
        public IReadOnlyList<ProviderCheckoutRequest> Requests
        {
            get
            {
                lock (sync) return requests.ToArray();
            }
        }
        public IWebhookSignatureVerifier WebhookSignatureVerifier { get; } = new RejectingSignatureVerifier();

        public static string UrlForCall(int callNumber) => $"https://checkout.example.test/synthetic/session/{callNumber}";

        public Task<ProviderCheckoutSessionResult> CreateCheckoutSessionAsync(
            ProviderCheckoutRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                requests.Add(request);
                Interlocked.Increment(ref checkoutCreateCallCount);
                if (!sessionsByIdempotencyKey.TryGetValue(request.IdempotencyKey, out var result))
                {
                    var sessionNumber = sessionsByIdempotencyKey.Count + 1;
                    result = new ProviderCheckoutSessionResult(
                        $"synthetic-session-{sessionNumber}",
                        UrlForCall(sessionNumber),
                        DateTime.UtcNow.AddMinutes(30));
                    sessionsByIdempotencyKey.Add(request.IdempotencyKey, result);
                }

                return Task.FromResult(result);
            }
        }

        public ProviderPaymentEvent ParseWebhook(string rawPayload) =>
            throw new InvalidOperationException("Checkout replay acceptance must not invoke webhook parsing.");
    }

    private sealed class RejectingSignatureVerifier : IWebhookSignatureVerifier
    {
        public bool Verify(string rawPayload, string signature) => false;
    }
}
