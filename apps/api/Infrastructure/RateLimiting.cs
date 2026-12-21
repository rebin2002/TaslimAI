using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Taslim.Api.Contracts;

namespace Taslim.Api.Infrastructure;

public static class RateLimiting
{
    public const string Authentication = "authentication";
    public const string Registration = "registration";
    public const string Health = "health";
    public const string HealthLiveness = "health-live";
    public const string Chat = "chat-generation";
    public const string Generation = "generation-creation";
    public const string Upload = "uploads";
    public const string Search = "search";
    public const string ExpensiveAi = "expensive-ai";
    public const string AccountSecurity = "account-security";
    public const string OwnerRegistration = "owner-registration";
    public const string OwnerModelTests = "owner-model-tests";
    public const string OwnerRoutingControl = "owner-routing-control";
    public const string PasswordRecovery = "password-recovery";

    public static void Configure(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, cancellationToken) =>
        {
            context.HttpContext.Response.Headers.RetryAfter = "60";
            context.HttpContext.Response.ContentType = "application/json";
            await context.HttpContext.Response.WriteAsJsonAsync(
                new ErrorEnvelope(new ErrorBody("RATE_LIMITED", "Too many requests. Please try again later.")),
                cancellationToken);
        };

        // Endpoint policies below bound requests over time. Recovery is the
        // exception: its account-aware fixed window and concurrency checks run
        // after Identity resolves the target, while this global limiter only
        // bounds pre-resolution work and deliberately does not trust peer IPs.
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        {
            var policyName = httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
            var permitLimit = policyName switch
            {
                Authentication => 4,
                Registration => 2,
                Health => 4,
                HealthLiveness => 4,
                Chat => 2,
                Generation => 4,
                Upload => 2,
                Search => 8,
                ExpensiveAi => 2,
                AccountSecurity => 1,
                OwnerModelTests => 12,
                OwnerRoutingControl or OwnerRegistration => 4,
                PasswordRecovery => 64,
                _ => 0,
            };

            return permitLimit > 0
                ? RateLimitPartition.GetConcurrencyLimiter(
                    policyName switch
                    {
                        Registration => $"concurrency:{RegistrationPartition(httpContext)}",
                        PasswordRecovery => "concurrency:password-recovery:process-capacity",
                        _ => Partition($"concurrency:{policyName}", httpContext),
                    },
                    _ => new ConcurrencyLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        QueueLimit = 0,
                        QueueProcessingOrder = QueueProcessingOrder.NewestFirst,
                    })
                : RateLimitPartition.GetNoLimiter<string>("unlimited");
        });

        options.AddPolicy(Authentication, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            Partition("auth", httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        options.AddPolicy(Registration, httpContext =>
        {
            // Sign-up provisions a user, workspace, owner membership, and billing
            // ledger. Keep it separate from the login-tuned authentication bucket.
            // The immediate transport peer—not a forwarded header, connection id,
            // or newly authenticated user—owns both registration limiter arms.
            var peerAddress = httpContext.Connection.RemoteIpAddress;
            var normalizedPeer = peerAddress is not null && peerAddress.IsIPv4MappedToIPv6
                ? peerAddress.MapToIPv4()
                : peerAddress;
            var sameHost = normalizedPeer is not null && IPAddress.IsLoopback(normalizedPeer);

            return RateLimitPartition.GetFixedWindowLimiter(
                RegistrationPartition(httpContext),
                _ => new FixedWindowRateLimiterOptions
                {
                    // A missing peer shares the strict remote budget; only an
                    // observed loopback transport receives the finite local allowance.
                    PermitLimit = sameHost ? 600 : 10,
                    Window = TimeSpan.FromMinutes(15),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
        });

        // Keep cheap process checks independent from readiness work on database and storage.
        // Anonymous requests behind the same ingress peer can share a partition. Four
        // concurrent readiness checks allow the three overlapping requests observed at
        // the production edge plus one spare. Excess requests never wait in a queue.
        options.AddPolicy(HealthLiveness, httpContext => RateLimitPartition.GetTokenBucketLimiter(
            Partition("health-live", httpContext),
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 60,
                TokensPerPeriod = 60,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        // A short readiness burst may spend up to 60 tokens; replenishment is 30 per minute.
        options.AddPolicy(Health, httpContext => RateLimitPartition.GetTokenBucketLimiter(
            Partition("health", httpContext),
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 60,
                TokensPerPeriod = 30,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        options.AddPolicy(Chat, httpContext => RateLimitPartition.GetTokenBucketLimiter(
            Partition("chat", httpContext),
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 30,
                TokensPerPeriod = 30,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        options.AddPolicy(Generation, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            Partition("generation", httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 12,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        options.AddPolicy(Upload, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            Partition("upload", httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        options.AddPolicy(Search, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            Partition("search", httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        options.AddPolicy(ExpensiveAi, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            Partition("ai", httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        options.AddPolicy(OwnerRegistration, context => RateLimitPartition.GetFixedWindowLimiter(
            Partition("owner-registration-" + context.Request.Method, context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
            }));

        // Trial previews and per-studio edits must never consume the owner's
        // emergency pause quota or the separate account security quota.
        options.AddPolicy(OwnerModelTests, context => RateLimitPartition.GetFixedWindowLimiter(
            Partition("owner-model-tests-" + context.Request.Method, context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = HttpMethods.IsGet(context.Request.Method) ? 180 : 24,
                Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
            }));

        options.AddPolicy(OwnerRoutingControl, context => RateLimitPartition.GetFixedWindowLimiter(
            Partition("routing-" + context.Request.Method +
                (context.Request.RouteValues["task"]?.ToString() == "all" ? "-global" : "-department"), context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
            }));

        options.AddPolicy(AccountSecurity, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            Partition("account-security", httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        // Recovery's fixed window must use the resolved account ID, not an
        // untrusted/shared ingress peer or caller-supplied email. The action
        // filter applies both account controls; this no-op endpoint policy
        // keeps the process-wide capacity limiter associated with the route.
        options.AddPolicy(PasswordRecovery, _ => RateLimitPartition.GetNoLimiter<string>("password-recovery-account-policy"));
    }

    private static string Partition(string prefix, HttpContext context, bool includePath = false)
    {
        var identity = PartitionIdentity(context);
        return includePath ? $"{prefix}:{identity}:{context.Request.Path}" : $"{prefix}:{identity}";
    }

    // Resolution of the caller a budget belongs to. Two properties have to hold at
    // once, and the obvious single-input implementations each destroy one of them:
    // a budget must follow one client (otherwise the limit is an exemption), and a
    // budget must not be shared by unrelated clients (otherwise a neighbour's
    // exhausted permits surface as this caller's 429, which the caller cannot
    // recover from). Every branch below therefore returns a stable, per-client key
    // that never carries the transport material it was derived from.
    private static string PartitionIdentity(HttpContext context)
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            return $"user:{userId}";
        }

        // Non-authenticated traffic - which is what the public AI generation intake
        // and probes present as - is addressed by where it arrived from. That
        // address is the only client identifier this API reads anywhere (see
        // docs/AUTHENTICATION.md: forwarded client IP is not consumed), and a
        // partition key is held by the limiter for as long as the window it bounds,
        // so the address must be digested rather than retained verbatim. The salt is
        // per-process: keys, budgets and windows all live in memory and reset
        // together, so rotation cannot strand a client's spent permits.
        var peerAddress = context.Connection.RemoteIpAddress;
        if (peerAddress is not null)
        {
            return $"{AnonymousPartitionPrefix}:{Digest(NormalizeAddress(peerAddress))}";
        }

        // A transport that exposes no peer address (unix socket, in-memory host) is
        // still not one client. Falling back to a single literal key made every
        // caller on that transport share one budget, so the first four in-flight
        // anonymous generation requests 429-ed everyone else behind the socket. The
        // server-assigned connection id separates those neighbours without
        // introducing any client-supplied input: it is neither guessable nor
        // shareable by a caller, callers that can reach a unix socket at all are
        // already inside the boundary that grants the socket, and an idle partition
        // is reclaimed by the framework's limiter cache, so the key space stays
        // bounded by live connections rather than growing per request.
        var connectionId = context.Connection.Id;
        return string.IsNullOrWhiteSpace(connectionId)
            ? $"{AnonymousPartitionPrefix}:peerless"
            : $"{AnonymousPartitionPrefix}:conn-{Digest(connectionId)}";
    }

    // A dual-stack listener reports the same IPv4 caller as either a plain address or
    // its IPv4-mapped IPv6 form. Those are one client, and splitting them would let a
    // caller pick the transport that leaves its own budget untouched. Merging only
    // ever tightens a budget, so this cannot relax an existing limit.
    private static string NormalizeAddress(System.Net.IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();

    // 128 bits of keyed digest: collision-resistant across clients, and truncation
    // that keeps limiter keys and any future key-bearing diagnostic short.
    private static string Digest(string material) =>
        Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            AnonymousKeySalt, System.Text.Encoding.UTF8.GetBytes(material)))[..32].ToLowerInvariant();

    // Registration is the deliberate exception to authenticated-user partitioning:
    // a successful signup issues an auth cookie, but that must not mint a fresh signup
    // budget. Key only from the immediate transport peer, using #898's process-keyed
    // digest; missing-peer requests share one strict (10/15m) fallback bucket.
    private static string RegistrationPartition(HttpContext context)
    {
        var peerAddress = context.Connection.RemoteIpAddress;
        return peerAddress is null
            ? "registration:peerless"
            : $"registration:peer:{Digest(NormalizeAddress(peerAddress))}";
    }

    private const string AnonymousPartitionPrefix = "anon";
    private static readonly byte[] AnonymousKeySalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
}
