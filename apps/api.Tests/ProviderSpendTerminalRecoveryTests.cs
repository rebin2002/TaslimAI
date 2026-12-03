using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderSpendTerminalRecoveryTests
{
    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate, UsageFeature.Research)]
    [InlineData(GenerationJobTypes.SocialGenerate, UsageFeature.Social)]
    public async Task Paid_research_and_social_attempts_require_scope_and_verifier_before_dispatch(
        string jobType,
        UsageFeature feature)
    {
        await AssertPaidRouteBlockedAsync(jobType, feature, hasScope: false, hasVerifier: false);
        await AssertPaidRouteBlockedAsync(jobType, feature, hasScope: true, hasVerifier: false);
        await AssertPaidRouteBlockedAsync(jobType, feature, hasScope: false, hasVerifier: true);
    }

    [Theory]
    [InlineData(GenerationJobTypes.DocumentGenerate)]
    [InlineData(GenerationJobTypes.ImageGenerate)]
    [InlineData(GenerationJobTypes.MusicGenerate)]
    public void Strict_receipt_policy_does_not_expand_to_unrelated_generation_types(string jobType) =>
        Assert.False(ProviderSpendReceiptRoutePolicy.IsResearchOrSocialPaidRoute(jobType));

    private static async Task AssertPaidRouteBlockedAsync(string jobType, UsageFeature feature, bool hasScope, bool hasVerifier)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var user = NewUser();
        var workspace = NewWorkspace();
        var job = NewJob(user.Id, workspace.Id, jobType, GenerationJobStatus.Running, Guid.NewGuid(), now);
        var reservation = NewReservation(user.Id, workspace.Id, job, feature, UsageTransactionStatus.Pending, now);
        db.AddRange(user, workspace, job, reservation);
        await db.SaveChangesAsync();

        var verifiers = hasVerifier
            ? new IProviderSpendReceiptVerifier[] { new SyntheticBoundaryVerifier() }
            : Array.Empty<IProviderSpendReceiptVerifier>();
        var resolver = hasScope ? new SyntheticAccountScopeResolver() : null;
        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions { RequireVerifiedProviderCostForResearchAndSocial = true }),
            NullLogger<GenerationBudgetService>.Instance,
            verifiers,
            resolver);

        var rejected = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => budget.BeginAttemptAsync(
            job,
            "synthetic-provider",
            "synthetic-model",
            new GenerationCostEstimate(true, 0.50m, UsageCurrencies.Usd, null, null, null, [])));

        Assert.Equal(GenerationJobErrorCodes.ProviderSpendReceiptRequired, rejected.Code);
        Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking().ToListAsync());
        var durableJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == job.Id);
        Assert.Equal(GenerationJobStatus.Running, durableJob.Status);
        Assert.Equal(job.ConcurrencyToken, durableJob.ConcurrencyToken);
    }

    [Theory]
    [InlineData(GenerationJobStatus.Failed, UsageTransactionStatus.Failed, GenerationProviderAttemptStatus.Failed)]
    [InlineData(GenerationJobStatus.Cancelled, UsageTransactionStatus.Cancelled, GenerationProviderAttemptStatus.Cancelled)]
    public async Task Terminal_readback_uses_immutable_attempt_token_and_updates_cost_without_charging_or_mutating_job(
        GenerationJobStatus jobStatus,
        UsageTransactionStatus usageStatus,
        GenerationProviderAttemptStatus attemptStatus)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var user = NewUser();
        var workspace = NewWorkspace();
        var originalAttemptToken = Guid.NewGuid();
        var currentJobToken = Guid.NewGuid();
        var job = NewJob(user.Id, workspace.Id, GenerationJobTypes.ResearchGenerate, jobStatus, currentJobToken, now);
        job.ErrorCode = jobStatus == GenerationJobStatus.Cancelled ? "RESEARCH_CANCELLED" : "RESEARCH_FAILED";
        var attempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(),
            GenerationJobId = job.Id,
            JobConcurrencyToken = originalAttemptToken,
            IdempotencyKey = $"generation:{job.Id:N}:attempt:1",
            FinalizationKey = $"generation:{job.Id:N}:attempt:1",
            Capability = job.JobType,
            AttemptNumber = 1,
            Provider = "synthetic-terminal-provider",
            Model = "synthetic-model",
            ProviderAccountKey = "synthetic-test-account-scope",
            ProviderExecutionId = "synthetic-execution-1",
            Status = GenerationProviderAttemptStatus.SpendPending,
            ResultClassification = "SpendPending",
            EstimatedProviderCostUsd = 0.50m,
            EstimatedProviderCostKnown = true,
            Currency = UsageCurrencies.Usd,
            StartedAt = now,
        };
        var reservation = NewReservation(user.Id, workspace.Id, job, UsageFeature.Research, usageStatus, now);
        reservation.FailureCode = job.ErrorCode;
        db.AddRange(user, workspace, job, attempt, reservation);
        await db.SaveChangesAsync();

        var verifier = new SyntheticTerminalReceiptVerifier();
        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions()),
            NullLogger<GenerationBudgetService>.Instance,
            [verifier]);
        var charging = new CountingUsageChargingService();
        var ledger = new UsageLedgerService(
            db,
            new AiCostCalculator(new AiModelCatalog(new ConfigurationBuilder().Build())),
            charging,
            new UsageCostControl(db, Options.Create(new UsageControlOptions()), NullLogger<UsageCostControl>.Instance),
            NullLogger<UsageLedgerService>.Instance);
        var usage = new GenerationJobUsageService(ledger);

        var receipt = await budget.VerifyProviderSpendReceiptAsync(job, attempt, adapterUsage: null);

        Assert.NotNull(receipt);
        Assert.Equal(originalAttemptToken, verifier.LastRequest?.JobConcurrencyToken);
        Assert.Equal(originalAttemptToken, receipt!.JobConcurrencyToken);
        Assert.True(await budget.FinalizeWithVerifiedProviderSpendReceiptAsync(attempt, receipt, attemptStatus, job.ErrorCode));
        var verifiedUsage = ProviderSpendReceiptValidation.WithVerifiedCost(null, attempt, receipt, aggregateFinalCostUsd: 0.21m);
        var transaction = await db.UsageTransactions.SingleAsync(item => item.Id == reservation.Id);

        await usage.ReconcileVerifiedTerminalSpendAsync(transaction, jobStatus, job.ErrorCode!, verifiedUsage);
        await usage.ReconcileVerifiedTerminalSpendAsync(transaction, jobStatus, job.ErrorCode!, verifiedUsage);
        await budget.CompleteAttemptAsync(attempt, 9.99m, actualCostKnown: true, attemptStatus, "stale-worker");

        var durableJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == job.Id);
        var durableAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == attempt.Id);
        var durableReservation = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == reservation.Id);
        Assert.Equal(jobStatus, durableJob.Status);
        Assert.Equal(currentJobToken, durableJob.ConcurrencyToken);
        Assert.Equal(attemptStatus, durableAttempt.Status);
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(durableAttempt));
        Assert.Equal(0.21m, durableAttempt.ActualProviderCostUsd);
        Assert.Equal(usageStatus, durableReservation.Status);
        Assert.True(durableReservation.ProviderCostKnown);
        Assert.Equal(0.21m, durableReservation.ProviderCostUsd);
        Assert.Equal(0m, durableReservation.ChargedAmount);
        Assert.Equal(0m, durableReservation.ReversedAmount);
        Assert.False(durableReservation.IsBillable);
        Assert.Equal(job.ErrorCode, durableReservation.FailureCode);
        Assert.Equal(0, charging.CallCount);
    }

    private static ApplicationUser NewUser() => new()
    {
        Id = Guid.NewGuid(),
        UserName = $"provider-recovery-{Guid.NewGuid():N}",
        DisplayName = "Synthetic provider recovery owner",
    };

    private static Workspace NewWorkspace() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Synthetic provider recovery workspace",
        Slug = Guid.NewGuid().ToString("N"),
        Type = WorkspaceType.Personal,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private static GenerationJob NewJob(Guid userId, Guid workspaceId, string jobType, GenerationJobStatus status, Guid concurrencyToken, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        CreatedByUserId = userId,
        JobType = jobType,
        Status = status,
        InputJson = "{}",
        EstimatedProviderCostUsd = 0.50m,
        EstimatedProviderCostKnown = true,
        ConcurrencyToken = concurrencyToken,
        ErrorMessage = status == GenerationJobStatus.Failed ? "Synthetic failure" : status == GenerationJobStatus.Cancelled ? "Synthetic cancellation" : null,
        CreatedAt = now,
        StartedAt = now,
        FailedAt = status == GenerationJobStatus.Failed ? now : null,
        CancelledAt = status == GenerationJobStatus.Cancelled ? now : null,
    };

    private static UsageTransaction NewReservation(
        Guid userId,
        Guid workspaceId,
        GenerationJob job,
        UsageFeature feature,
        UsageTransactionStatus status,
        DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        UserId = userId,
        GenerationJobId = job.Id,
        RequestId = $"generation:{job.Id:N}",
        Feature = feature,
        Provider = "synthetic-terminal-provider",
        Model = "synthetic-model",
        Status = status,
        EstimatedProviderCostUsd = 0.50m,
        ReservedAt = now,
        Currency = UsageCurrencies.Usd,
        ChargedUnit = UsageChargeUnit.Usd,
        ProviderCostUsd = 0m,
        ProviderCostKnown = false,
        ChargedAmount = 0m,
        ReversedAmount = 0m,
        IsBillable = false,
        CreatedAt = now,
    };

    private sealed class SyntheticTerminalReceiptVerifier : IProviderSpendReceiptVerifier
    {
        public ProviderSpendReceiptVerificationRequest? LastRequest { get; private set; }
        public bool CanVerify(string providerKey) => string.Equals(providerKey, "synthetic-terminal-provider", StringComparison.Ordinal);

        public Task<VerifiedProviderSpendReceipt?> VerifyAsync(ProviderSpendReceiptVerificationRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastRequest = request;
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.ProviderAttemptId.ToString("N"))));
            return Task.FromResult<VerifiedProviderSpendReceipt?>(new VerifiedProviderSpendReceipt(
                request.GenerationJobId,
                request.ProviderAttemptId,
                request.JobConcurrencyToken,
                request.ProviderKey,
                request.ProviderAccountKey!,
                request.ProviderExecutionId,
                $"synthetic-terminal-receipt-{request.ProviderAttemptId:N}",
                UsageCurrencies.Usd,
                ProviderSpendReceiptKind.FinalCost,
                0.21m,
                digest,
                ProviderSpendReceiptSource.AuthenticatedReadback));
        }
    }

    private sealed class CountingUsageChargingService : IUsageChargingService
    {
        public int CallCount { get; private set; }
        public decimal CalculateCustomerCharge(UsageTransaction transaction)
        {
            CallCount++;
            return transaction.ProviderCostUsd * 10m;
        }
    }

    private sealed class SyntheticAccountScopeResolver : IProviderAccountScopeResolver
    {
        public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) => "synthetic-test-account-scope";
    }

    private sealed class SyntheticBoundaryVerifier : IProviderSpendReceiptVerifier
    {
        public bool CanVerify(string providerKey) => string.Equals(providerKey, "synthetic-provider", StringComparison.Ordinal);

        public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
            ProviderSpendReceiptVerificationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<VerifiedProviderSpendReceipt?>(null);
    }
}
