using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchSocialProviderReceiptTests : IAsyncLifetime
{
    private const decimal Actual = 0.12345678m;
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private TaslimDbContext db = null!;

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await db.DisposeAsync();
        await connection.DisposeAsync();
    }

    [Theory]
    [InlineData("actual-cost")]
    [InlineData("orphan-receipt")]
    [InlineData("provider-execution-id")]
    public async Task Valid_late_receipt_does_not_settle_with_malformed_not_dispatched_sibling(string evidence)
    {
        var (job, attempt) = await SeedAsync();
        var sibling = NewAttempt(job, 2, GenerationProviderAttemptStatus.NotDispatched);
        switch (evidence)
        {
            case "actual-cost": sibling.ActualProviderCostUsd = 0.19m; break;
            case "orphan-receipt": sibling.ProviderSpendReceiptDigest = new string('B', 64); break;
            case "provider-execution-id": sibling.ProviderExecutionId = "synthetic-submission-evidence"; break;
        }
        db.GenerationProviderAttempts.Add(sibling);
        await db.SaveChangesAsync();
        var receipt = await PersistProofAsync(job, attempt, Actual, ProviderSpendReceiptKind.FinalCost);

        Assert.False(await ResearchSocialProviderReceipt.RecordAsync(db, job, attempt, receipt, CancellationToken.None));
        await AssertHeldAsync();
        var storedSibling = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.Id == sibling.Id);
        Assert.Equal(GenerationProviderAttemptStatus.NotDispatched, storedSibling.Status);
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationJobStatus.Failed, false)]
    [InlineData(GenerationJobTypes.SocialGenerate, GenerationJobStatus.Cancelled, false)]
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationJobStatus.Cancelled, true)]
    [InlineData(GenerationJobTypes.SocialGenerate, GenerationJobStatus.Failed, true)]
    public async Task Persisted_verified_receipt_reconciles_late_usage_and_replay_is_idempotent(
        string capability, GenerationJobStatus terminal, bool explicitNoSpend)
    {
        var (job, attempt) = await SeedAsync(capability, terminal);
        var amount = explicitNoSpend ? 0m : Actual;
        var kind = explicitNoSpend ? ProviderSpendReceiptKind.ExplicitNoSpend : ProviderSpendReceiptKind.FinalCost;
        var receipt = await PersistProofAsync(job, attempt, amount, kind);
        var trackedReservation = await db.UsageTransactions.SingleAsync();
        var estimateBefore = trackedReservation.EstimatedProviderCostUsd;

        Assert.True(await ResearchSocialProviderReceipt.RecordAsync(db, job, attempt, receipt, CancellationToken.None));
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(attempt));
        Assert.Equal(amount, attempt.ActualProviderCostUsd);
        Assert.Equal(terminal == GenerationJobStatus.Cancelled
            ? GenerationProviderAttemptStatus.Cancelled
            : GenerationProviderAttemptStatus.Failed, attempt.Status);
        Assert.True(trackedReservation.ProviderCostKnown);
        Assert.Equal(amount, trackedReservation.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Actual, trackedReservation.CostBasis);
        Assert.Equal(estimateBefore, trackedReservation.EstimatedProviderCostUsd);

        var recorded = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.True(await ResearchSocialProviderReceipt.RecordAsync(db, job, attempt, receipt, CancellationToken.None));
        var replayed = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(recorded.Id, replayed.Id);
        Assert.Equal(recorded.ActualRecordedAt, replayed.ActualRecordedAt);
        Assert.True(replayed.ProviderCostKnown);
        Assert.Equal(amount, replayed.ProviderCostUsd);
        Assert.Equal(terminal == GenerationJobStatus.Cancelled ? UsageTransactionStatus.Cancelled : UsageTransactionStatus.Failed, replayed.Status);
        Assert.False(replayed.IsBillable);
        Assert.Equal(0m, replayed.ChargedAmount);
        Assert.Equal(0m, replayed.ReversedAmount);
        Assert.Null(replayed.BillableAt);
        Assert.False(await db.UsageTransactionAdjustments.AnyAsync());
    }

    [Fact]
    public async Task Adapter_metadata_cannot_overwrite_attempt_cost_or_release_unknown_reservation()
    {
        var (job, attempt) = await SeedAsync();
        var usage = new AiUsageMetadata("synthetic", "model", 100, null, 20, 0.05m, Actual, 5,
            "stop", false, Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual);

#pragma warning disable CS0618
        Assert.False(await ResearchSocialProviderReceipt.RecordAsync(db, job, attempt, usage, CancellationToken.None));
#pragma warning restore CS0618

        var storedAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        var storedUsage = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.False(storedAttempt.ActualProviderCostKnown);
        Assert.Null(storedAttempt.ActualProviderCostUsd);
        Assert.False(storedAttempt.ProviderSpendReceiptVerified);
        Assert.False(storedUsage.ProviderCostKnown);
        Assert.Equal(0m, storedUsage.ProviderCostUsd);
        Assert.Equal(0.50m, storedUsage.EstimatedProviderCostUsd);
        Assert.Equal(UsageTransactionStatus.Pending, storedUsage.Status);
    }

    [Fact]
    public async Task Mismatched_or_missing_receipt_proof_leaves_ledger_held()
    {
        var (job, attempt) = await SeedAsync();
        var receipt = CreateReceipt(job, attempt, Actual, ProviderSpendReceiptKind.FinalCost);
        var mismatched = receipt with { ProviderAttemptId = Guid.NewGuid() };
        Assert.False(await Budget().FinalizeWithVerifiedProviderSpendReceiptAsync(
            attempt, mismatched, GenerationProviderAttemptStatus.Failed, job.ErrorCode, CancellationToken.None));
        Assert.False(await ResearchSocialProviderReceipt.RecordAsync(db, job, attempt, receipt, CancellationToken.None));
        await AssertHeldAsync();
    }

    [Fact]
    public async Task One_unverified_attempt_prevents_a_verified_receipt_from_settling_the_job_total()
    {
        var (job, attempt) = await SeedAsync();
        var unknown = NewAttempt(job, 2, GenerationProviderAttemptStatus.SpendPending);
        db.GenerationProviderAttempts.Add(unknown);
        await db.SaveChangesAsync();
        var receipt = await PersistProofAsync(job, attempt, Actual, ProviderSpendReceiptKind.FinalCost);

        Assert.False(await ResearchSocialProviderReceipt.RecordAsync(db, job, attempt, receipt, CancellationToken.None));
        var unknownAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.Id == unknown.Id);
        Assert.False(unknownAttempt.ActualProviderCostKnown);
        await AssertHeldAsync();
    }

    [Fact]
    public async Task A_conflicting_actual_ledger_amount_is_never_overwritten_by_a_receipt()
    {
        const decimal conflictingAmount = 0.22m;
        var (job, attempt) = await SeedAsync();
        var ledger = await db.UsageTransactions.SingleAsync();
        ledger.ProviderCostKnown = true;
        ledger.ProviderCostUsd = conflictingAmount;
        ledger.CostBasis = UsageCostBasis.Actual;
        ledger.Status = UsageTransactionStatus.Failed;
        await db.SaveChangesAsync();
        var receipt = await PersistProofAsync(job, attempt, Actual, ProviderSpendReceiptKind.FinalCost);

        Assert.False(await ResearchSocialProviderReceipt.RecordAsync(db, job, attempt, receipt, CancellationToken.None));
        var stored = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(conflictingAmount, stored.ProviderCostUsd);
        Assert.True(stored.ProviderCostKnown);
        Assert.Equal(Actual, (await db.GenerationProviderAttempts.AsNoTracking().SingleAsync()).ActualProviderCostUsd);
    }

    private async Task AssertHeldAsync()
    {
        var ledger = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(UsageTransactionStatus.Pending, ledger.Status);
        Assert.False(ledger.ProviderCostKnown);
        Assert.Equal(0m, ledger.ProviderCostUsd);
        Assert.Equal(0.50m, ledger.EstimatedProviderCostUsd);
        Assert.Equal(0m, ledger.ChargedAmount);
        Assert.False(ledger.IsBillable);
    }

    private async Task<VerifiedProviderSpendReceipt> PersistProofAsync(
        GenerationJob job,
        GenerationProviderAttempt attempt,
        decimal amount,
        ProviderSpendReceiptKind kind)
    {
        var receipt = CreateReceipt(job, attempt, amount, kind);
        Assert.True(await Budget().FinalizeWithVerifiedProviderSpendReceiptAsync(
            attempt, receipt,
            job.Status == GenerationJobStatus.Cancelled ? GenerationProviderAttemptStatus.Cancelled : GenerationProviderAttemptStatus.Failed,
            job.ErrorCode, CancellationToken.None));
        return receipt;
    }

    private GenerationBudgetService Budget() => new(
        db,
        Options.Create(new GenerationBudgetOptions()),
        NullLogger<GenerationBudgetService>.Instance);

    private static VerifiedProviderSpendReceipt CreateReceipt(
        GenerationJob job,
        GenerationProviderAttempt attempt,
        decimal amount,
        ProviderSpendReceiptKind kind) => new(
        job.Id, attempt.Id, attempt.JobConcurrencyToken, attempt.Provider, attempt.ProviderAccountKey!,
        attempt.ProviderExecutionId, $"synthetic-receipt:{attempt.Id:N}", UsageCurrencies.Usd, kind, amount,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"synthetic-proof|{job.Id:N}|{attempt.Id:N}|{amount.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{kind}"))),
        ProviderSpendReceiptSource.AuthenticatedProviderResponse);

    private async Task<(GenerationJob Job, GenerationProviderAttempt Attempt)> SeedAsync(
        string capability = GenerationJobTypes.SocialGenerate,
        GenerationJobStatus terminal = GenerationJobStatus.Failed)
    {
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = user, UserName = user.ToString("N"), DisplayName = "Synthetic" });
        db.Workspaces.Add(new Workspace { Id = workspace, Name = "Synthetic", Slug = workspace.ToString("N"), Type = WorkspaceType.Personal });
        var input = capability == GenerationJobTypes.ResearchGenerate
            ? ResearchGenerationContractMapper.SerializeInput(ResearchGenerationContractMapper.ToInput(new ResearchGenerationRequest
                { WorkspaceId = workspace, Question = "Synthetic question", UseWebSources = true }))
            : SocialGenerationContractMapper.SerializeInput(SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
                { WorkspaceId = workspace, Prompt = "Synthetic prompt" }));
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(), WorkspaceId = workspace, CreatedByUserId = user, JobType = capability,
            ConcurrencyToken = Guid.NewGuid(), Status = terminal, ErrorCode = GenerationJobErrorCodes.ProviderOutcomeUnconfirmed,
            FailedAt = terminal == GenerationJobStatus.Failed ? DateTime.UtcNow : null,
            CancelledAt = terminal == GenerationJobStatus.Cancelled ? DateTime.UtcNow : null,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5), InputJson = input,
        };
        db.GenerationJobs.Add(job);
        var attempt = NewAttempt(job, 1, GenerationProviderAttemptStatus.SpendPending);
        db.GenerationProviderAttempts.Add(attempt);
        db.UsageTransactions.Add(new UsageTransaction
        {
            Id = Guid.NewGuid(), GenerationJobId = job.Id, WorkspaceId = workspace, UserId = user,
            RequestId = $"generation:{job.Id:N}",
            Feature = capability == GenerationJobTypes.ResearchGenerate ? UsageFeature.Research : UsageFeature.Social,
            Provider = "synthetic", Model = "model", Status = UsageTransactionStatus.Pending,
            Currency = UsageCurrencies.Usd, CostBasis = UsageCostBasis.Unknown,
            EstimatedProviderCostUsd = 0.50m, ProviderCostKnown = false, ProviderCostUsd = 0m,
            ChargedAmount = 0m, ReversedAmount = 0m, IsBillable = false,
            CreatedAt = job.CreatedAt, ReservedAt = job.CreatedAt,
        });
        await db.SaveChangesAsync();
        return (job, attempt);
    }

    private static GenerationProviderAttempt NewAttempt(GenerationJob job, int number, GenerationProviderAttemptStatus status)
    {
        var key = $"generation:{job.Id:N}:attempt:{number}";
        return new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = job.Id, JobConcurrencyToken = job.ConcurrencyToken,
            IdempotencyKey = key, FinalizationKey = key, Capability = job.JobType, AttemptNumber = number,
            Provider = "synthetic", Model = "model", ProviderAccountKey = $"synthetic-account:{job.WorkspaceId:N}",
            Status = status, ResultClassification = status.ToString(), Currency = UsageCurrencies.Usd,
            EstimatedProviderCostUsd = 0.50m, EstimatedProviderCostKnown = true, StartedAt = job.CreatedAt,
        };
    }
}
