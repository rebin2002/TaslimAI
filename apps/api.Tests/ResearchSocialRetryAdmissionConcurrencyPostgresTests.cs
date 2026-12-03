using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Social;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Synthetic PostgreSQL race coverage for the source-global Research/Social retry
/// admission contract. Both callers are workspace members; no provider is invoked.
/// </summary>
public sealed class ResearchSocialRetryAdmissionConcurrencyPostgresTests
{
    [DisposablePostgresFact]
    public Task Two_workspace_members_confirming_the_same_source_create_one_child_and_one_reservation() =>
        VerifyConcurrentConfirmationsAsync(previousCost: 0m);

    [DisposablePostgresFact]
    public Task Two_members_confirming_a_verified_paid_failure_preserve_the_original_charge_and_reserve_one_retry() =>
        VerifyConcurrentConfirmationsAsync(previousCost: 0.40m);

    private static async Task VerifyConcurrentConfirmationsAsync(decimal previousCost)
    {
        await using var schema = await DisposableSchema.CreateAsync();
        var barrier = new RetrySourceLockBarrier();
        using var factory = new PostgresRetryAdmissionApiFactory(schema.ScopedConnectionString, barrier);
        using var ownerClient = factory.CreateClient();
        using var memberClient = factory.CreateClient();

        var owner = await RegisterAsync(ownerClient, "Retry admission owner");
        var member = await RegisterAsync(memberClient, "Retry admission member");
        var workspaceId = owner.PersonalWorkspace.Id;
        var projectId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var now = DateTime.UtcNow;
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspaceId,
                UserId = member.User.Id,
                Role = WorkspaceRole.Member,
                JoinedAt = now,
            });
            db.Projects.Add(new Project
            {
                Id = projectId,
                WorkspaceId = workspaceId,
                Name = "Retry admission concurrency project",
                Type = ProjectTypes.General,
                Status = ProjectStatuses.Active,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var inputJson = SocialGenerationContractMapper.SerializeInput(
            SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
            {
                WorkspaceId = workspaceId,
                ProjectId = projectId,
                Prompt = "Synthetic concurrent retry source",
            }));
        using var createSource = await PostAsync(ownerClient, "/api/generation/jobs", $"source-{Guid.NewGuid():N}", new
        {
            workspaceId,
            projectId,
            jobType = GenerationJobTypes.SocialGenerate,
            inputJson,
            title = "Synthetic retry source",
        });
        Assert.Equal(HttpStatusCode.Created, createSource.StatusCode);
        var createdSource = await createSource.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(createdSource);
        var sourceId = createdSource.Id;

        if (previousCost == 0m)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
            source.Status = GenerationJobStatus.Failed;
            source.ErrorCode = GenerationJobErrorCodes.Poisoned;
            source.FailedAt = DateTime.UtcNow;
            source.ClaimExpiresAt = null;
            var reservation = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == sourceId);
            reservation.Status = UsageTransactionStatus.Failed;
            reservation.ProviderCostKnown = true;
            reservation.ProviderCostUsd = 0m;
            reservation.CostBasis = UsageCostBasis.Actual;
            reservation.Currency = UsageCurrencies.Usd;
            await db.SaveChangesAsync();
        }

        if (previousCost > 0m)
            await AddVerifiedAttemptAsync(factory, sourceId, previousCost);

        using var ownerQuoteResponse = await ownerClient.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        using var memberQuoteResponse = await memberClient.GetAsync($"/api/social-generation/jobs/{sourceId}/retry-quote");
        Assert.True(ownerQuoteResponse.StatusCode == HttpStatusCode.OK, ownerQuoteResponse.IsSuccessStatusCode ? null : await ownerQuoteResponse.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, memberQuoteResponse.StatusCode);
        var ownerQuote = await ownerQuoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        var memberQuote = await memberQuoteResponse.Content.ReadFromJsonAsync<ResearchSocialRetryQuoteDto>();
        Assert.NotNull(ownerQuote);
        Assert.NotNull(memberQuote);

        Assert.Equal(previousCost, ownerQuote.PriorVerifiedProviderSpendUsd);
        Assert.Equal(previousCost, memberQuote.PriorVerifiedProviderSpendUsd);
        if (previousCost > 0m)
        {
            using var declined = await PostRetryAsync(ownerClient, sourceId, ownerQuote.ConfirmationToken, "no-confirmation-click", false);
            Assert.Equal(HttpStatusCode.BadRequest, declined.StatusCode);
            var declineBody = await declined.Content.ReadFromJsonAsync<ErrorEnvelope>();
            Assert.Equal("RESEARCH_SOCIAL_RETRY_CONFIRMATION_REQUIRED", declineBody?.Error.Code);
        }

        barrier.Arm();
        Task<HttpResponseMessage>? ownerConfirmation = null;
        Task<HttpResponseMessage>? memberConfirmation = null;
        try
        {
            ownerConfirmation = PostRetryAsync(ownerClient, sourceId, ownerQuote.ConfirmationToken, "owner-retry-click", previousCost > 0m);
            memberConfirmation = PostRetryAsync(memberClient, sourceId, memberQuote.ConfirmationToken, "member-retry-click", previousCost > 0m);
            await barrier.WaitForBothLockAttemptsAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            barrier.Release();
        }

        using var ownerResult = await ownerConfirmation!.WaitAsync(TimeSpan.FromSeconds(60));
        using var memberResult = await memberConfirmation!.WaitAsync(TimeSpan.FromSeconds(60));
        var results = new[] { ownerResult.StatusCode, memberResult.StatusCode };
        Assert.Equal(1, results.Count(status => status == HttpStatusCode.Accepted));
        Assert.Equal(1, results.Count(status => status == HttpStatusCode.Conflict));

        var conflict = ownerResult.StatusCode == HttpStatusCode.Conflict ? ownerResult : memberResult;
        var error = await conflict.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal("RESEARCH_SOCIAL_RETRY_ALREADY_CREATED", error?.Error.Code);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var child = Assert.Single(await verifyDb.GenerationJobs.AsNoTracking()
            .Where(job => job.RetryOfJobId == sourceId)
            .ToListAsync());
        Assert.Contains(child.CreatedByUserId, new[] { owner.User.Id, member.User.Id });
        Assert.Single(await verifyDb.UsageTransactions.AsNoTracking()
            .Where(row => row.GenerationJobId == child.Id)
            .ToListAsync());
        var originalDebit = Assert.Single(await verifyDb.UsageTransactions.AsNoTracking()
            .Where(row => row.GenerationJobId == sourceId)
            .ToListAsync());
        Assert.True(originalDebit.ProviderCostKnown);
        Assert.Equal(previousCost, originalDebit.ProviderCostUsd);
    }

    private static async Task AddVerifiedAttemptAsync(
        PostgresRetryAdmissionApiFactory factory,
        Guid sourceId,
        decimal amountUsd)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await db.GenerationJobs.SingleAsync(job => job.Id == sourceId);
        source.Status = GenerationJobStatus.Failed;
        source.ErrorCode = GenerationJobErrorCodes.ProviderOutcomeUnconfirmed;
        source.FailedAt = DateTime.UtcNow;
        source.ClaimExpiresAt = null;
        const string provider = "synthetic-retry-provider";
        var key = $"generation:{source.Id:N}:attempt:1";
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = source.Id,
            JobConcurrencyToken = source.ConcurrencyToken,
            IdempotencyKey = key,
            FinalizationKey = key,
            Capability = source.JobType,
            AttemptNumber = 1,
            Provider = provider,
            Model = "synthetic-model",
            ProviderAccountKey = $"synthetic-account:{source.WorkspaceId:N}:{provider}",
            Status = GenerationProviderAttemptStatus.SpendPending,
            ResultClassification = GenerationProviderAttemptStatus.SpendPending.ToString(),
            Currency = UsageCurrencies.Usd,
            EstimatedProviderCostUsd = source.EstimatedProviderCostUsd,
            EstimatedProviderCostKnown = source.EstimatedProviderCostKnown.GetValueOrDefault(),
            StartedAt = DateTime.UtcNow.AddMinutes(-2),
        };
        db.GenerationProviderAttempts.Add(attempt);
        await db.SaveChangesAsync();
        var receipt = new VerifiedProviderSpendReceipt(
            source.Id, attempt.Id, attempt.JobConcurrencyToken, attempt.Provider, attempt.ProviderAccountKey!,
            attempt.ProviderExecutionId, $"synthetic-receipt:{attempt.Id:N}", UsageCurrencies.Usd,
            ProviderSpendReceiptKind.FinalCost, amountUsd,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"synthetic-retry-proof|{source.Id:N}|{attempt.Id:N}|{amountUsd.ToString(System.Globalization.CultureInfo.InvariantCulture)}"))),
            ProviderSpendReceiptSource.AuthenticatedProviderResponse);
        var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
        Assert.True(await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(
            attempt, receipt, GenerationProviderAttemptStatus.Failed, source.ErrorCode, CancellationToken.None));
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string displayName)
    {
        using var response = await PostAsync(client, "/api/auth/register", $"register-{Guid.NewGuid():N}", new
        {
            displayName,
            email = $"retry-admission-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HttpResponseMessage> PostRetryAsync(
        HttpClient client, Guid sourceId, string token, string idempotencyKey, bool confirmed) =>
        await PostAsync(client, $"/api/social-generation/jobs/{sourceId}/retry", idempotencyKey,
            new { confirmationToken = token, confirmed });

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string path, string idempotencyKey, object? payload = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    private sealed class PostgresRetryAdmissionApiFactory(
        string connectionString,
        RetrySourceLockBarrier barrier) : ResearchSocialRetryAdmissionFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options
                    .UseNpgsql(connectionString)
                    .AddInterceptors(barrier));
            });
        }
    }

    private sealed class RetrySourceLockBarrier : DbCommandInterceptor
    {
        private TaskCompletionSource<bool> bothLockAttempts = NewSignal();
        private TaskCompletionSource<bool> releaseLockAttempts = NewSignal();
        private int armed;
        private int arrivals;

        public void Arm()
        {
            bothLockAttempts = NewSignal();
            releaseLockAttempts = NewSignal();
            Volatile.Write(ref arrivals, 0);
            Volatile.Write(ref armed, 1);
        }

        public Task WaitForBothLockAttemptsAsync(TimeSpan timeout) => bothLockAttempts.Task.WaitAsync(timeout);
        public void Release() => releaseLockAttempts.TrySetResult(true);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText;
            if (Volatile.Read(ref armed) == 1
                && sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("GenerationJobs", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("Status", StringComparison.OrdinalIgnoreCase))
            {
                var arrival = Interlocked.Increment(ref arrivals);
                if (arrival == 2)
                {
                    Volatile.Write(ref armed, 0);
                    bothLockAttempts.TrySetResult(true);
                }
                await releaseLockAttempts.Task.WaitAsync(cancellationToken);
            }
            return result;
        }

        private static TaskCompletionSource<bool> NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DisposableSchema(
        string adminConnectionString,
        string schemaName,
        string scopedConnectionString) : IAsyncDisposable
    {
        public string ScopedConnectionString { get; } = scopedConnectionString;

        public static async Task<DisposableSchema> CreateAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
            var schema = $"research_social_retry_{Guid.NewGuid():N}";
            await using (var admin = new NpgsqlConnection(connectionString))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE SCHEMA \"{schema}\"";
                await create.ExecuteNonQueryAsync();
            }

            var scopedBuilder = new NpgsqlConnectionStringBuilder(connectionString)
            {
                SearchPath = schema,
                Pooling = false,
            };
            try
            {
                var options = new DbContextOptionsBuilder<TaslimDbContext>()
                    .UseNpgsql(scopedBuilder.ConnectionString)
                    .Options;
                await using var db = new TaslimDbContext(options);
                await db.Database.EnsureCreatedAsync();
                return new DisposableSchema(connectionString, schema, scopedBuilder.ConnectionString);
            }
            catch
            {
                await using var cleanup = new NpgsqlConnection(connectionString);
                await cleanup.OpenAsync();
                await using var drop = cleanup.CreateCommand();
                drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
                await drop.ExecuteNonQueryAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await using var admin = new NpgsqlConnection(adminConnectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }
}
