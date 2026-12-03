using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderSpendPendingSettlementTests
{
    [Fact]
    public async Task Successful_job_pending_spend_is_late_settled_from_exact_authenticated_readback()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"late-settlement-{Guid.NewGuid():N}", DisplayName = "Synthetic owner" };
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic late settlement", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal };
        var job = NewJob(user.Id, workspace.Id, now);
        var attempt = NewAttempt(job, now, hasAccountScope: true);
        var reservation = NewReservation(user.Id, workspace.Id, job.Id, now);
        db.AddRange(user, workspace, job, attempt, reservation);
        await db.SaveChangesAsync();

        var verifier = new SyntheticLateReceiptVerifier();
        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions()),
            NullLogger<GenerationBudgetService>.Instance,
            [verifier]);
        var usage = new SyntheticLateSettlementUsageService(db);
        var reconciler = new ProviderSpendPendingSettlementService(
            db,
            budget,
            usage,
            NullLogger<ProviderSpendPendingSettlementService>.Instance);

        var settled = await reconciler.ReconcileSuccessfulPendingAsync();

        Assert.Equal(1, settled);
        Assert.Equal(1, verifier.CallCount);
        Assert.NotNull(verifier.LastRequest?.AdapterUsage);
        Assert.Equal(UsageCostBasis.Unknown, verifier.LastRequest!.AdapterUsage!.CostBasis);
        Assert.Null(verifier.LastRequest.AdapterUsage.ActualCost);
        Assert.Contains("researchStage", verifier.LastRequest.AdapterUsage.SafeMetadataJson, StringComparison.Ordinal);
        Assert.Equal(0.21m, usage.LastUsage?.ActualCost);
        Assert.Equal(UsageCostBasis.Actual, usage.LastUsage?.CostBasis);
        var persistedAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == attempt.Id);
        Assert.Equal(GenerationProviderAttemptStatus.Succeeded, persistedAttempt.Status);
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(persistedAttempt));
        Assert.Equal(0.21m, persistedAttempt.ActualProviderCostUsd);
        Assert.Equal(ProviderSpendReceiptSource.AuthenticatedReadback.ToString(), persistedAttempt.ProviderSpendReceiptSource);
        var persistedUsage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == job.Id);
        Assert.Equal(UsageTransactionStatus.Completed, persistedUsage.Status);
        Assert.True(persistedUsage.ProviderCostKnown);
        Assert.Equal(0.21m, persistedUsage.ProviderCostUsd);
        Assert.True(persistedUsage.IsBillable);
    }

    [Fact]
    public async Task Unscoped_pending_attempt_is_not_given_an_inferred_provider_account()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"unscoped-settlement-{Guid.NewGuid():N}", DisplayName = "Synthetic owner" };
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic unscoped settlement", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal };
        var job = NewJob(user.Id, workspace.Id, now);
        var attempt = NewAttempt(job, now, hasAccountScope: false);
        var reservation = NewReservation(user.Id, workspace.Id, job.Id, now);
        db.AddRange(user, workspace, job, attempt, reservation);
        await db.SaveChangesAsync();

        var verifier = new SyntheticLateReceiptVerifier();
        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions()),
            NullLogger<GenerationBudgetService>.Instance,
            [verifier]);
        var usage = new SyntheticLateSettlementUsageService(db);
        var reconciler = new ProviderSpendPendingSettlementService(
            db,
            budget,
            usage,
            NullLogger<ProviderSpendPendingSettlementService>.Instance);

        var settled = await reconciler.ReconcileSuccessfulPendingAsync();

        Assert.Equal(0, settled);
        Assert.Equal(0, verifier.CallCount);
        Assert.Null(usage.LastUsage);
        var persistedAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == attempt.Id);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, persistedAttempt.Status);
        Assert.False(persistedAttempt.ProviderSpendReceiptVerified);
        var persistedUsage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == job.Id);
        Assert.Equal(UsageTransactionStatus.Pending, persistedUsage.Status);
        Assert.False(persistedUsage.ProviderCostKnown);
    }

    private static GenerationJob NewJob(Guid userId, Guid workspaceId, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        CreatedByUserId = userId,
        JobType = GenerationJobTypes.MusicGenerate,
        Status = GenerationJobStatus.Succeeded,
        EstimatedProviderCostUsd = 0.50m,
        EstimatedProviderCostKnown = true,
        InputJson = "{}",
        ConcurrencyToken = Guid.NewGuid(),
        CreatedAt = now,
        StartedAt = now,
        CompletedAt = now,
    };

    private static GenerationProviderAttempt NewAttempt(GenerationJob job, DateTime now, bool hasAccountScope) => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = job.Id,
        JobConcurrencyToken = job.ConcurrencyToken,
        IdempotencyKey = $"generation:{job.Id:N}:attempt:1",
        FinalizationKey = $"generation:{job.Id:N}:attempt:1",
        Capability = job.JobType,
        AttemptNumber = 1,
        Provider = "synthetic-late-provider",
        ProviderAccountKey = hasAccountScope ? "synthetic-test-account" : null,
        ProviderExecutionId = "synthetic-execution-123",
        Status = GenerationProviderAttemptStatus.SpendPending,
        ResultClassification = "SpendPending",
        EstimatedProviderCostUsd = 0.50m,
        EstimatedProviderCostKnown = true,
        Currency = UsageCurrencies.Usd,
        SafeMetadataJson = "{\"researchStage\":\"report\",\"providerCostScope\":\"stage\"}",
        StartedAt = now,
        CompletedAt = now,
    };

    private static UsageTransaction NewReservation(Guid userId, Guid workspaceId, Guid jobId, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        UserId = userId,
        GenerationJobId = jobId,
        RequestId = $"generation:{jobId:N}",
        Feature = UsageFeature.Music,
        Provider = "synthetic-late-provider",
        Model = "synthetic-model",
        Status = UsageTransactionStatus.Pending,
        EstimatedProviderCostUsd = 0.50m,
        ReservedAt = now,
        Currency = UsageCurrencies.Usd,
        ChargedUnit = UsageChargeUnit.Usd,
        ProviderCostUsd = 0m,
        ProviderCostKnown = false,
        ChargedAmount = 0m,
        IsBillable = false,
        CreatedAt = now,
    };

    private sealed class SyntheticLateReceiptVerifier : IProviderSpendReceiptVerifier
    {
        public int CallCount { get; private set; }
        public ProviderSpendReceiptVerificationRequest? LastRequest { get; private set; }
        public bool CanVerify(string providerKey) => providerKey == "synthetic-late-provider";

        public Task<VerifiedProviderSpendReceipt?> VerifyAsync(ProviderSpendReceiptVerificationRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastRequest = request;
            return Task.FromResult<VerifiedProviderSpendReceipt?>(new VerifiedProviderSpendReceipt(
                request.GenerationJobId,
                request.ProviderAttemptId,
                request.JobConcurrencyToken,
                request.ProviderKey,
                request.ProviderAccountKey!,
                request.ProviderExecutionId,
                "synthetic-late-receipt-123",
                UsageCurrencies.Usd,
                ProviderSpendReceiptKind.FinalCost,
                0.21m,
                new string('B', 64),
                ProviderSpendReceiptSource.AuthenticatedReadback));
        }
    }

    private sealed class SyntheticLateSettlementUsageService(TaslimDbContext db) : IGenerationJobUsageService
    {
        public AiUsageMetadata? LastUsage { get; private set; }

        public Task<UsageTransaction> BeginAsync(GenerationJob job, decimal? estimatedProviderCostUsd = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The late reconciler must settle only an existing pending reservation.");

        public async Task CompleteAsync(UsageTransaction transaction, AiUsageMetadata usage, bool hasBillableAsset = true, CancellationToken cancellationToken = default)
        {
            LastUsage = usage;
            transaction.Status = UsageTransactionStatus.Completed;
            transaction.Provider = usage.ProviderKey;
            transaction.Model = usage.ModelKey;
            transaction.ProviderCostUsd = usage.ActualCost ?? 0m;
            transaction.ProviderCostKnown = usage.ActualCost.HasValue;
            transaction.Currency = usage.Currency ?? UsageCurrencies.Usd;
            transaction.CostBasis = usage.CostBasis;
            transaction.IsBillable = hasBillableAsset;
            transaction.ActualRecordedAt = DateTime.UtcNow;
            transaction.BillableAt = DateTime.UtcNow;
            transaction.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }

        public Task FailAsync(UsageTransaction transaction, string failureCode, AiUsageMetadata? usage = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CancelAsync(UsageTransaction transaction, string cancellationCode, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
