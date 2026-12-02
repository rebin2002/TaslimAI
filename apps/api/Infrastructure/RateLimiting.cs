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

        // Endpoint policies below bound the number of requests over time. The
        // global limiter adds a no-queue concurrency bound to the same
        // provider-neutral user/IP partitions, so slow database, storage, or
        // provider work cannot accumulate behind an otherwise valid rate.
        // Registration uses a peer-only key in both layers so signup cannot re-key it.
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
                _ => 0,
            };

            return permitLimit > 0
                ? RateLimitPartition.GetConcurrencyLimiter(
                    policyName == Registration
                        ? $"concurrency:{RegistrationPartition(httpContext)}"
                        : Partition($"concurrency:{policyName}", httpContext),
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
            // Registration provisions a workspace and billing ledger per
            // account, so it must not ride the login-tuned 60/minute window.
            // A loopback peer keeps a separate, generous but finite allowance
            // for same-host tooling; it is not an exemption. The actual peer
            // behind a deployed proxy remains a topology dependency and must be
            // verified independently of local tests.
            var peerAddress = httpContext.Connection.RemoteIpAddress;
            var sameHost = peerAddress is not null && IPAddress.IsLoopback(peerAddress);

            return RateLimitPartition.GetFixedWindowLimiter(
                RegistrationPartition(httpContext),
                _ => new FixedWindowRateLimiterOptions
                {
                    // A missing transport peer must never receive the loopback
                    // allowance; it fails closed under the strict remote budget.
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

        options.AddPolicy(AccountSecurity, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            Partition("account-security", httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    }

    private static string Partition(string prefix, HttpContext context, bool includePath = false)
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var identity = string.IsNullOrWhiteSpace(userId)
            ? context.Connection.RemoteIpAddress?.ToString() ?? "unknown-client"
            : $"user:{userId}";
        return includePath ? $"{prefix}:{identity}:{context.Request.Path}" : $"{prefix}:{identity}";
    }

    // Registration abuse accounting must stay stable across successful signup,
    // which authenticates the response client. Only the immediate transport peer
    // is used; forwarded client-IP headers are intentionally not consulted.
    private static string RegistrationPartition(HttpContext context) =>
        $"registration:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown-client"}";
}
