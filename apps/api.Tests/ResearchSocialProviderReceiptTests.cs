using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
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
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationJobStatus.Failed, false)]
    [InlineData(GenerationJobTypes.SocialGenerate, GenerationJobStatus.Cancelled, false)]
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationJobStatus.Cancelled, true)]
    [InlineData(GenerationJobTypes.SocialGenerate, GenerationJobStatus.Failed, true)]
    public async Task Late_actual_enriches_only_provider_cost_and_identical_replay_is_idempotent(
        string capability, GenerationJobStatus terminal, bool zero)
    {
        var (job, attempt) = await SeedAsync(capability, terminal);
        var amount = zero ? 0m : Actual;
        var receipt = Report(amount);
        var trackedReservation = await db.UsageTransactions.SingleAsync();
        Assert.True(await RecordAsync(job, attempt, receipt));
        Assert.True(attempt.ActualProviderCostKnown);
        Assert.Equal(amount, attempt.ActualProviderCostUsd);
        Assert.Equal(GenerationProviderAttemptStatus.Cancelled, attempt.Status);
        Assert.True(trackedReservation.ProviderCostKnown);
        Assert.Equal(amount, trackedReservation.ProviderCostUsd);

        // A later worker SaveChanges on the same EF-tracked attempt must preserve the receipt.
        attempt.LatencyMs = 902;
        await db.SaveChangesAsync();
        var recorded = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.True(await RecordAsync(job, attempt, receipt));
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
        var stored = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        Assert.Equal(attempt.Id, stored.Id);
        Assert.True(stored.ActualProviderCostKnown);
        Assert.Equal(amount, stored.ActualProviderCostUsd);
        Assert.Equal(job.ConcurrencyToken, stored.JobConcurrencyToken);
        Assert.Equal(GenerationProviderAttemptStatus.Cancelled, stored.Status);
        var durable = await db.GenerationJobs.AsNoTracking().SingleAsync();
        Assert.Equal(terminal, durable.Status);
        Assert.NotEqual(job.ConcurrencyToken, durable.ConcurrencyToken);
    }

    [Theory]
    [InlineData("null-usage")]
    [InlineData("absent-actual")]
    [InlineData("estimate-only")]
    [InlineData("negative")]
    [InlineData("simulated")]
    [InlineData("too-precise")]
    [InlineData("too-large")]
    [InlineData("foreign-currency")]
    [InlineData("missing-currency")]
    [InlineData("raw-foreign-display-usd")]
    [InlineData("raw-no-currency-display-usd")]
    public async Task Invalid_receipt_leaves_attempt_and_reservation_unknown(string kind)
    {
        var (job, attempt) = await SeedAsync();
        var usd = Report(Actual);
        var usage = kind switch
        {
            "null-usage" => null,
            "absent-actual" => usd with { ActualCost = null },
            "estimate-only" => usd with { CostBasis = UsageCostBasis.Estimated },
            "negative" => usd with { ActualCost = -1m },
            "simulated" => usd with { IsTestResponse = true },
            "too-precise" => usd with { ActualCost = 0.000000001m },
            "too-large" => usd with { ActualCost = 10_000_000_000m },
            "foreign-currency" => usd with { Currency = "EUR" },
            "missing-currency" => usd with { Currency = null },
            "raw-foreign-display-usd" => usd with { ProviderReport = (Actual, "EUR") },
            "raw-no-currency-display-usd" => usd with { ProviderReport = (Actual, null) },
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        Assert.False(await RecordAsync(job, attempt, usage));
        await AssertBothUnknownAsync();
    }

    [Fact]
    public async Task Raw_USD_provider_receipt_survives_catalog_estimate_enrichment()
    {
        var (job, attempt) = await SeedAsync();
        var usage = Report(0.88m) with { CostBasis = UsageCostBasis.Estimated, ProviderReport = (Actual, "USD") };
        Assert.True(await RecordAsync(job, attempt, usage));
        Assert.Equal(Actual, (await db.GenerationProviderAttempts.AsNoTracking().SingleAsync()).ActualProviderCostUsd);
        Assert.Equal(Actual, (await db.UsageTransactions.AsNoTracking().SingleAsync()).ProviderCostUsd);
    }

    [Fact]
    public async Task Web_research_report_receipt_does_not_establish_cost_of_search_plus_report()
    {
        var (job, attempt) = await SeedAsync(GenerationJobTypes.ResearchGenerate, webSources: true);
        Assert.False(await RecordAsync(job, attempt, Report(Actual)));
        await AssertBothUnknownAsync();
    }

    [Theory]
    [InlineData("job")]
    [InlineData("workspace")]
    [InlineData("user")]
    [InlineData("capability")]
    [InlineData("claim")]
    [InlineData("attempt")]
    [InlineData("running")]
    [InlineData("succeeded")]
    public async Task Late_receipt_requires_its_original_dispatch_and_a_failed_or_cancelled_durable_job(string mismatch)
    {
        var (job, attempt) = await SeedAsync();
        switch (mismatch)
        {
            case "job": job.Id = Guid.NewGuid(); break;
            case "workspace": job.WorkspaceId = Guid.NewGuid(); break;
            case "user": job.CreatedByUserId = Guid.NewGuid(); break;
            case "capability": job.JobType = GenerationJobTypes.ResearchGenerate; break;
            case "claim": job.ConcurrencyToken = Guid.NewGuid(); break;
            case "attempt":
                attempt = new GenerationProviderAttempt { Id = Guid.NewGuid(), GenerationJobId = job.Id,
                    Capability = job.JobType, JobConcurrencyToken = job.ConcurrencyToken };
                break;
            case "running":
            case "succeeded":
                var status = mismatch == "running" ? GenerationJobStatus.Running : GenerationJobStatus.Succeeded;
                await db.GenerationJobs.ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, status));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mismatch));
        }
        Assert.False(await RecordAsync(job, attempt, Report(Actual)));
        await AssertBothUnknownAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflicting_durable_actual_is_never_overwritten_or_copied_to_other_row(bool conflictOnAttempt)
    {
        const decimal previous = 0.22m;
        var (job, attempt) = await SeedAsync();
        if (conflictOnAttempt)
            await db.GenerationProviderAttempts.ExecuteUpdateAsync(update => update.SetProperty(row => row.ActualProviderCostKnown, true)
                .SetProperty(row => row.ActualProviderCostUsd, previous));
        else
            await db.UsageTransactions.ExecuteUpdateAsync(update => update.SetProperty(row => row.ProviderCostKnown, true)
                .SetProperty(row => row.CostBasis, UsageCostBasis.Actual).SetProperty(row => row.ProviderCostUsd, previous));

        Assert.False(await RecordAsync(job, attempt, Report(Actual)));
        var stored = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        var ledger = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(conflictOnAttempt, stored.ActualProviderCostKnown);
        Assert.Equal(conflictOnAttempt ? previous : (decimal?)null, stored.ActualProviderCostUsd);
        Assert.Equal(!conflictOnAttempt, ledger.ProviderCostKnown);
        Assert.Equal(conflictOnAttempt ? 0m : previous, ledger.ProviderCostUsd);
    }

    [Theory]
    [InlineData(GenerationProviderAttemptStatus.Failed, false)]
    [InlineData(GenerationProviderAttemptStatus.Rejected, true)]
    public async Task Only_sole_nonrejected_attempt_can_establish_the_total_on_the_reservation(
        GenerationProviderAttemptStatus otherStatus, bool sole)
    {
        var (job, attempt) = await SeedAsync();
        var other = NewAttempt(job, 2, otherStatus);
        db.GenerationProviderAttempts.Add(other);
        await db.SaveChangesAsync();
        Assert.True(await RecordAsync(job, attempt, Report(Actual)));
        var rows = await db.GenerationProviderAttempts.AsNoTracking().OrderBy(a => a.AttemptNumber).ToListAsync();
        Assert.True(rows[0].ActualProviderCostKnown);
        Assert.Equal(Actual, rows[0].ActualProviderCostUsd);
        Assert.False(rows[1].ActualProviderCostKnown);
        Assert.Null(rows[1].ActualProviderCostUsd);
        var ledger = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(sole, ledger.ProviderCostKnown);
        Assert.Equal(sole ? Actual : 0m, ledger.ProviderCostUsd);
        Assert.False(ledger.IsBillable);
        Assert.Equal(0m, ledger.ChargedAmount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Actual_replaces_an_estimate_without_erasing_the_original_estimate(bool separateEstimate)
    {
        var (job, attempt) = await SeedAsync();
        var ledger = await db.UsageTransactions.SingleAsync();
        ledger.ProviderCostKnown = true;
        ledger.ProviderCostUsd = 0.52m;
        ledger.CostBasis = UsageCostBasis.Estimated;
        ledger.EstimatedProviderCostUsd = separateEstimate ? 0.46m : null;
        await db.SaveChangesAsync();
        Assert.True(await RecordAsync(job, attempt, Report(Actual)));
        var stored = await db.UsageTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(Actual, stored.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Actual, stored.CostBasis);
        Assert.Equal(separateEstimate ? 0.46m : 0.52m, stored.EstimatedProviderCostUsd);
        Assert.False(stored.IsBillable);
        Assert.Equal(0m, stored.ChargedAmount);
    }

    [Theory]
    [InlineData("feature")]
    [InlineData("workspace")]
    [InlineData("user")]
    [InlineData("request")]
    [InlineData("completed")]
    [InlineData("charged")]
    [InlineData("missing")]
    public async Task An_unassociated_or_ineligible_reservation_never_receives_an_attempts_actual(string mismatch)
    {
        var (job, attempt) = await SeedAsync();
        var ledger = await db.UsageTransactions.SingleAsync();
        switch (mismatch)
        {
            case "feature": ledger.Feature = UsageFeature.Research; break;
            case "workspace":
                var workspaceId = Guid.NewGuid();
                db.Workspaces.Add(new Workspace { Id = workspaceId, Name = "Other", Slug = workspaceId.ToString("N"), Type = WorkspaceType.Personal });
                ledger.WorkspaceId = workspaceId;
                break;
            case "user":
                var userId = Guid.NewGuid();
                db.Users.Add(new ApplicationUser { Id = userId, UserName = userId.ToString("N"), DisplayName = "Other" });
                ledger.UserId = userId;
                break;
            case "request": ledger.RequestId = "unrelated-request"; break;
            case "completed": ledger.Status = UsageTransactionStatus.Completed; break;
            case "charged": ledger.IsBillable = true; ledger.ChargedAmount = 4m; break;
            case "missing": db.UsageTransactions.Remove(ledger); break;
            default: throw new ArgumentOutOfRangeException(nameof(mismatch));
        }
        await db.SaveChangesAsync();
        Assert.True(await RecordAsync(job, attempt, Report(Actual)));
        var original = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        Assert.True(original.ActualProviderCostKnown);
        Assert.Equal(Actual, original.ActualProviderCostUsd);
        if (mismatch == "missing")
            Assert.False(await db.UsageTransactions.AnyAsync());
        else
        {
            var unchanged = await db.UsageTransactions.AsNoTracking().SingleAsync();
            Assert.False(unchanged.ProviderCostKnown);
            Assert.Equal(0m, unchanged.ProviderCostUsd);
            Assert.Equal(mismatch == "charged" ? 4m : 0m, unchanged.ChargedAmount);
        }
    }

    private async Task AssertBothUnknownAsync()
    {
        var ledger = await db.UsageTransactions.AsNoTracking().SingleAsync();
        var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        Assert.False(attempt.ActualProviderCostKnown);
        Assert.Null(attempt.ActualProviderCostUsd);
        Assert.False(ledger.ProviderCostKnown);
        Assert.Equal(0m, ledger.ProviderCostUsd);
        Assert.Equal(0m, ledger.ChargedAmount);
        Assert.False(ledger.IsBillable);
    }

    private Task<bool> RecordAsync(GenerationJob job, GenerationProviderAttempt attempt, AiUsageMetadata? usage) =>
        ResearchSocialProviderReceipt.RecordAsync(db, job, attempt, usage, CancellationToken.None);

    private static AiUsageMetadata Report(decimal cost) => new("synthetic", "model",
        null, null, null, 0.41m, cost, 210, "stop", false, Currency: "USD", CostBasis: UsageCostBasis.Actual);

    private async Task<(GenerationJob Job, GenerationProviderAttempt Attempt)> SeedAsync(
        string capability = GenerationJobTypes.SocialGenerate, GenerationJobStatus terminal = GenerationJobStatus.Failed, bool webSources = false)
    {
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = user, UserName = user.ToString("N"), DisplayName = "Synthetic" });
        db.Workspaces.Add(new Workspace { Id = workspace, Name = "Synthetic", Slug = workspace.ToString("N"), Type = WorkspaceType.Personal });
        var input = capability == GenerationJobTypes.ResearchGenerate
            ? ResearchGenerationContractMapper.SerializeInput(ResearchGenerationContractMapper.ToInput(new ResearchGenerationRequest
                { WorkspaceId = workspace, Question = "Synthetic question", UseWebSources = webSources }))
            : SocialGenerationContractMapper.SerializeInput(SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
                { WorkspaceId = workspace, Prompt = "Synthetic prompt" }));
        var job = new GenerationJob { Id = Guid.NewGuid(), WorkspaceId = workspace, CreatedByUserId = user, JobType = capability,
            ConcurrencyToken = Guid.NewGuid(), Status = GenerationJobStatus.Running, CreatedAt = DateTime.UtcNow.AddMinutes(-5), InputJson = input };
        db.GenerationJobs.Add(job);
        var attempt = NewAttempt(job, 1, GenerationProviderAttemptStatus.Started);
        db.GenerationProviderAttempts.Add(attempt);
        db.UsageTransactions.Add(new UsageTransaction { Id = Guid.NewGuid(), GenerationJobId = job.Id, WorkspaceId = workspace,
            UserId = user, RequestId = $"generation:{job.Id:N}", Provider = "synthetic", Model = "model",
            Feature = capability == GenerationJobTypes.ResearchGenerate ? UsageFeature.Research : UsageFeature.Social,
            Status = terminal == GenerationJobStatus.Cancelled ? UsageTransactionStatus.Cancelled : UsageTransactionStatus.Failed,
            Currency = "USD", CreatedAt = job.CreatedAt, ReservedAt = job.CreatedAt, CompletedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // The worker holds the dispatched job and tracked attempt while lease recovery commits a new token and terminal state.
        var tracked = await db.GenerationProviderAttempts.SingleAsync();
        var terminalToken = Guid.NewGuid();
        await db.GenerationJobs.ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, terminal)
            .SetProperty(row => row.ConcurrencyToken, terminalToken));
        await db.GenerationProviderAttempts.ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, GenerationProviderAttemptStatus.Cancelled)
            .SetProperty(row => row.ResultClassification, "Cancelled"));
        return (job, tracked);
    }

    private static GenerationProviderAttempt NewAttempt(GenerationJob job, int number, GenerationProviderAttemptStatus status)
    {
        var key = $"generation:{job.Id:N}:attempt:{number}";
        return new GenerationProviderAttempt { Id = Guid.NewGuid(), GenerationJobId = job.Id, JobConcurrencyToken = job.ConcurrencyToken,
            IdempotencyKey = key, FinalizationKey = key, Capability = job.JobType, AttemptNumber = number, Provider = "synthetic",
            Model = "model", Status = status, ResultClassification = status.ToString(), Currency = "USD", StartedAt = job.CreatedAt };
    }
}
