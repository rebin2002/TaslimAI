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
            receiptVerifiers: [verifier]);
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
    public async Task Successful_job_keeps_reservation_pending_until_each_dispatched_attempt_has_its_own_receipt()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"multi-attempt-{Guid.NewGuid():N}", DisplayName = "Synthetic owner" };
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic multi-attempt settlement", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal };
        var job = NewJob(user.Id, workspace.Id, now, GenerationJobTypes.DocumentGenerate);
        var firstAttempt = NewAttempt(job, now, hasAccountScope: true, attemptNumber: 1, provider: "synthetic-late-provider-a", accountKey: "synthetic-account-a");
        var secondAttempt = NewAttempt(job, now.AddMilliseconds(1), hasAccountScope: true, attemptNumber: 2, provider: "synthetic-late-provider-b", accountKey: "synthetic-account-b");
        db.AddRange(user, workspace, job, firstAttempt, secondAttempt);
        await db.SaveChangesAsync();

        var charging = new RecordingUsageChargingService();
        var usage = CreateRealUsageService(db, charging);
        var reservation = await usage.BeginAsync(job, estimatedProviderCostUsd: 1.00m);
        var verifier = new SyntheticLateReceiptVerifier();
        verifier.ReceiptCosts[firstAttempt.Id] = 0.21m;
        verifier.ReceiptCosts[secondAttempt.Id] = 0.34m;
        verifier.UnverifiableAttemptIds.Add(secondAttempt.Id);
        var reconciler = CreateReconciler(db, verifier, usage);

        var firstSweep = await reconciler.ReconcileSuccessfulPendingAsync();

        Assert.Equal(0, firstSweep);
        Assert.Equal(2, verifier.CallCount);
        Assert.Equal(0, charging.CallCount);
        var pendingAfterFirstSweep = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == reservation.Id);
        Assert.Equal(UsageTransactionStatus.Pending, pendingAfterFirstSweep.Status);
        Assert.False(pendingAfterFirstSweep.ProviderCostKnown);
        Assert.Equal(0m, pendingAfterFirstSweep.ProviderCostUsd);
        Assert.Equal(0m, pendingAfterFirstSweep.ChargedAmount);
        Assert.Equal(0m, pendingAfterFirstSweep.ReversedAmount);
        Assert.False(pendingAfterFirstSweep.IsBillable);

        var firstPersisted = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == firstAttempt.Id);
        var secondPending = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == secondAttempt.Id);
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(firstPersisted));
        Assert.Equal(0.21m, firstPersisted.ActualProviderCostUsd);
        Assert.Equal(GenerationProviderAttemptStatus.Succeeded, firstPersisted.Status);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, secondPending.Status);
        Assert.False(secondPending.ProviderSpendReceiptVerified);
        AssertRequestMatches(verifier.Requests.Single(item => item.ProviderAttemptId == firstAttempt.Id), job, firstAttempt);
        AssertRequestMatches(verifier.Requests.Single(item => item.ProviderAttemptId == secondAttempt.Id), job, secondAttempt);

        verifier.UnverifiableAttemptIds.Remove(secondAttempt.Id);
        var secondSweep = await reconciler.ReconcileSuccessfulPendingAsync();

        Assert.Equal(1, secondSweep);
        Assert.Equal(1, verifier.Requests.Count(item => item.ProviderAttemptId == firstAttempt.Id));
        Assert.Equal(2, verifier.Requests.Count(item => item.ProviderAttemptId == secondAttempt.Id));
        var settledAttempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == job.Id)
            .OrderBy(item => item.AttemptNumber)
            .ToListAsync();
        Assert.All(settledAttempts, item => Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(item)));
        Assert.Equal(new[] { 0.21m, 0.34m }, settledAttempts.Select(item => item.ActualProviderCostUsd!.Value));
        Assert.NotEqual(settledAttempts[0].ProviderSpendReceiptId, settledAttempts[1].ProviderSpendReceiptId);

        var completed = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == reservation.Id);
        Assert.Equal(UsageTransactionStatus.Completed, completed.Status);
        Assert.True(completed.ProviderCostKnown);
        Assert.Equal(0.55m, completed.ProviderCostUsd);
        Assert.Equal(5.50m, completed.ChargedAmount);
        Assert.Equal(0m, completed.ReversedAmount);
        Assert.True(completed.IsBillable);
        Assert.Equal(UsageCostBasis.Actual, completed.CostBasis);
        Assert.Equal(1, charging.CallCount);

        Assert.Equal(0, await reconciler.ReconcileSuccessfulPendingAsync());
        Assert.Equal(1, charging.CallCount);
        Assert.Equal(5.50m, (await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == reservation.Id)).ChargedAmount);
    }

    [Fact]
    public async Task Unverified_attempt_from_a_prior_job_claim_blocks_total_settlement()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"prior-claim-{Guid.NewGuid():N}", DisplayName = "Synthetic owner" };
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic prior-claim settlement", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal };
        var job = NewJob(user.Id, workspace.Id, now, GenerationJobTypes.DocumentGenerate);
        var priorClaimAttempt = NewAttempt(job, now, hasAccountScope: true, attemptNumber: 1, provider: "synthetic-late-provider-a", accountKey: "synthetic-prior-claim-account");
        priorClaimAttempt.JobConcurrencyToken = Guid.NewGuid();
        var currentClaimAttempt = NewAttempt(job, now.AddMilliseconds(1), hasAccountScope: true, attemptNumber: 2, provider: "synthetic-late-provider-b", accountKey: "synthetic-current-claim-account");
        db.AddRange(user, workspace, job, priorClaimAttempt, currentClaimAttempt);
        await db.SaveChangesAsync();

        var charging = new RecordingUsageChargingService();
        var usage = CreateRealUsageService(db, charging);
        var reservation = await usage.BeginAsync(job, estimatedProviderCostUsd: 1.00m);
        var verifier = new SyntheticLateReceiptVerifier();
        verifier.ReceiptCosts[currentClaimAttempt.Id] = 0.21m;
        var reconciler = CreateReconciler(db, verifier, usage);

        var settled = await reconciler.ReconcileSuccessfulPendingAsync();

        Assert.Equal(0, settled);
        Assert.Equal(1, verifier.CallCount);
        AssertRequestMatches(verifier.Requests.Single(), job, currentClaimAttempt);
        var persistedPriorClaim = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == priorClaimAttempt.Id);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, persistedPriorClaim.Status);
        Assert.False(persistedPriorClaim.ProviderSpendReceiptVerified);
        var persistedCurrentClaim = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == currentClaimAttempt.Id);
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(persistedCurrentClaim));
        Assert.Equal(0.21m, persistedCurrentClaim.ActualProviderCostUsd);

        var pending = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == reservation.Id);
        Assert.Equal(UsageTransactionStatus.Pending, pending.Status);
        Assert.False(pending.ProviderCostKnown);
        Assert.Equal(0m, pending.ProviderCostUsd);
        Assert.Equal(0m, pending.ChargedAmount);
        Assert.False(pending.IsBillable);
        Assert.Equal(0, charging.CallCount);
    }

    [Fact]
    public async Task Verified_attempt_does_not_settle_while_contradictory_not_dispatched_attempt_has_unknown_spend()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"contradictory-attempt-{Guid.NewGuid():N}", DisplayName = "Synthetic owner" };
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic contradictory settlement", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal };
        var job = NewJob(user.Id, workspace.Id, now, GenerationJobTypes.DocumentGenerate);
        var verifiedAttempt = NewAttempt(job, now, hasAccountScope: true, attemptNumber: 1);
        var contradictoryAttempt = NewAttempt(job, now.AddMilliseconds(1), hasAccountScope: true, attemptNumber: 2);
        contradictoryAttempt.Status = GenerationProviderAttemptStatus.NotDispatched;
        contradictoryAttempt.ResultClassification = GenerationProviderAttemptStatus.NotDispatched.ToString();
        contradictoryAttempt.ProviderExecutionId = "synthetic-durable-provider-execution";
        contradictoryAttempt.ActualProviderCostKnown = false;
        contradictoryAttempt.ActualProviderCostUsd = null;
        db.AddRange(user, workspace, job, verifiedAttempt, contradictoryAttempt);
        await db.SaveChangesAsync();

        var charging = new RecordingUsageChargingService();
        var usage = CreateRealUsageService(db, charging);
        var reservation = await usage.BeginAsync(job, estimatedProviderCostUsd: 1.00m);
        var verifier = new SyntheticLateReceiptVerifier();
        verifier.ReceiptCosts[verifiedAttempt.Id] = 0.21m;
        var reconciler = CreateReconciler(db, verifier, usage);

        var settled = await reconciler.ReconcileSuccessfulPendingAsync();

        Assert.Equal(0, settled);
        Assert.Equal(1, verifier.CallCount);
        AssertRequestMatches(verifier.Requests.Single(), job, verifiedAttempt);
        var persistedVerified = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == verifiedAttempt.Id);
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(persistedVerified));
        Assert.Equal(0.21m, persistedVerified.ActualProviderCostUsd);
        var persistedContradictory = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == contradictoryAttempt.Id);
        Assert.Equal(GenerationProviderAttemptStatus.NotDispatched, persistedContradictory.Status);
        Assert.Equal("synthetic-durable-provider-execution", persistedContradictory.ProviderExecutionId);
        Assert.False(persistedContradictory.ActualProviderCostKnown);
        Assert.Null(persistedContradictory.ActualProviderCostUsd);
        Assert.False(ProviderSpendReceiptValidation.IsPersistedAndValid(persistedContradictory));

        var pending = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == reservation.Id);
        Assert.Equal(UsageTransactionStatus.Pending, pending.Status);
        Assert.False(pending.ProviderCostKnown);
        Assert.Equal(0m, pending.ProviderCostUsd);
        Assert.Equal(0m, pending.ChargedAmount);
        Assert.Equal(0m, pending.ReversedAmount);
        Assert.False(pending.IsBillable);
        Assert.Equal(0, charging.CallCount);
    }

    [Fact]
    public async Task Clean_not_dispatched_attempt_does_not_block_verified_late_settlement()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"clean-nondispatch-{Guid.NewGuid():N}", DisplayName = "Synthetic owner" };
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic clean settlement", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal };
        var job = NewJob(user.Id, workspace.Id, now, GenerationJobTypes.DocumentGenerate);
        var verifiedAttempt = NewAttempt(job, now, hasAccountScope: true, attemptNumber: 1);
        var cleanNotDispatchedAttempt = NewAttempt(job, now.AddMilliseconds(1), hasAccountScope: true, attemptNumber: 2);
        cleanNotDispatchedAttempt.Status = GenerationProviderAttemptStatus.NotDispatched;
        cleanNotDispatchedAttempt.ResultClassification = GenerationProviderAttemptStatus.NotDispatched.ToString();
        cleanNotDispatchedAttempt.ProviderExecutionId = null;
        cleanNotDispatchedAttempt.ActualProviderCostKnown = false;
        cleanNotDispatchedAttempt.ActualProviderCostUsd = null;
        db.AddRange(user, workspace, job, verifiedAttempt, cleanNotDispatchedAttempt);
        await db.SaveChangesAsync();

        var charging = new RecordingUsageChargingService();
        var usage = CreateRealUsageService(db, charging);
        var reservation = await usage.BeginAsync(job, estimatedProviderCostUsd: 1.00m);
        var verifier = new SyntheticLateReceiptVerifier();
        verifier.ReceiptCosts[verifiedAttempt.Id] = 0.21m;
        var reconciler = CreateReconciler(db, verifier, usage);

        var settled = await reconciler.ReconcileSuccessfulPendingAsync();

        Assert.Equal(1, settled);
        Assert.Equal(1, verifier.CallCount);
        var persistedClean = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.Id == cleanNotDispatchedAttempt.Id);
        Assert.Equal(GenerationProviderAttemptStatus.NotDispatched, persistedClean.Status);
        Assert.Null(persistedClean.ProviderExecutionId);
        Assert.False(persistedClean.ActualProviderCostKnown);
        Assert.Null(persistedClean.ActualProviderCostUsd);
        var completed = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.Id == reservation.Id);
        Assert.Equal(UsageTransactionStatus.Completed, completed.Status);
        Assert.True(completed.ProviderCostKnown);
        Assert.Equal(0.21m, completed.ProviderCostUsd);
        Assert.Equal(2.10m, completed.ChargedAmount);
        Assert.Equal(0m, completed.ReversedAmount);
        Assert.True(completed.IsBillable);
        Assert.Equal(1, charging.CallCount);
    }

    [Fact]
    public async Task Repeated_recovery_scopes_rotate_past_twenty_unverifiable_attempts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"fair-reconcile-{Guid.NewGuid():N}", DisplayName = "Synthetic owner" };
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Synthetic fair reconciliation", Slug = Guid.NewGuid().ToString("N"), Type = WorkspaceType.Personal };
        var jobs = Enumerable.Range(0, 21)
            .Select(index => NewJob(user.Id, workspace.Id, now.AddSeconds(index)))
            .ToArray();
        var attempts = jobs.Select((job, index) => NewAttempt(
            job,
            now.AddMinutes(-30).AddSeconds(index),
            hasAccountScope: true,
            provider: index < 20 ? "synthetic-unknown-provider" : "synthetic-late-provider",
            accountKey: $"synthetic-fair-account-{index:D2}"))
            .ToArray();

        await using (var seedDb = new TaslimDbContext(dbOptions))
        {
            await seedDb.Database.EnsureCreatedAsync();
            seedDb.AddRange(user, workspace);
            seedDb.AddRange(jobs);
            seedDb.AddRange(attempts);
            await seedDb.SaveChangesAsync();
            var seedUsage = CreateRealUsageService(seedDb, new RecordingUsageChargingService());
            foreach (var job in jobs)
                await seedUsage.BeginAsync(job, estimatedProviderCostUsd: 1.00m);
        }

        var charging = new RecordingUsageChargingService();
        var verifier = new SyntheticLateReceiptVerifier();
        verifier.ReceiptCosts[attempts[20].Id] = 0.42m;

        int firstSweep;
        await using (var firstScopeDb = new TaslimDbContext(dbOptions))
        {
            var firstScopeUsage = CreateRealUsageService(firstScopeDb, charging);
            firstSweep = await CreateReconciler(firstScopeDb, verifier, firstScopeUsage).ReconcileSuccessfulPendingAsync();
        }

        Assert.Equal(0, firstSweep);
        Assert.Equal(0, verifier.CallCount);
        await using (var checkDb = new TaslimDbContext(dbOptions))
        {
            var checkedAt = await checkDb.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.Id != attempts[20].Id)
                .Select(item => item.ProviderSpendReceiptLastCheckedAt)
                .ToListAsync();
            Assert.Equal(20, checkedAt.Count);
            Assert.All(checkedAt, item => Assert.True(item > DateTime.UnixEpoch));
        }

        int secondSweep;
        await using (var secondScopeDb = new TaslimDbContext(dbOptions))
        {
            var secondScopeUsage = CreateRealUsageService(secondScopeDb, charging);
            secondSweep = await CreateReconciler(secondScopeDb, verifier, secondScopeUsage).ReconcileSuccessfulPendingAsync();
        }

        Assert.Equal(1, secondSweep);
        Assert.Equal(1, verifier.Requests.Count(item => item.ProviderAttemptId == attempts[20].Id));
        AssertRequestMatches(
            verifier.Requests.Single(item => item.ProviderAttemptId == attempts[20].Id),
            jobs[20],
            attempts[20]);
        Assert.Equal(1, charging.CallCount);

        await using var assertionDb = new TaslimDbContext(dbOptions);
        var stillUnknown = await assertionDb.UsageTransactions.AsNoTracking()
            .Where(item => item.GenerationJobId != jobs[20].Id)
            .ToListAsync();
        Assert.Equal(20, stillUnknown.Count);
        Assert.All(stillUnknown, item =>
        {
            Assert.Equal(UsageTransactionStatus.Pending, item.Status);
            Assert.False(item.ProviderCostKnown);
            Assert.Equal(0m, item.ChargedAmount);
            Assert.False(item.IsBillable);
        });
        var recovered = await assertionDb.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == jobs[20].Id);
        Assert.Equal(UsageTransactionStatus.Completed, recovered.Status);
        Assert.Equal(0.42m, recovered.ProviderCostUsd);
        Assert.Equal(4.20m, recovered.ChargedAmount);
        Assert.True(recovered.IsBillable);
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
            receiptVerifiers: [verifier]);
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

    [Fact]
    public async Task A_job_larger_than_the_sweep_does_not_hide_its_last_receipt_or_another_job()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        var now = DateTime.UtcNow;
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"sweep-{Guid.NewGuid():N}", DisplayName = "Owner" };
        var workspace = new Workspace { Id = Guid.NewGuid(), Slug = Guid.NewGuid().ToString("N"), Name = "Sweep", Type = WorkspaceType.Personal };
        var many = NewJob(user.Id, workspace.Id, now, GenerationJobTypes.DocumentGenerate);
        var single = NewJob(user.Id, workspace.Id, now.AddSeconds(22), GenerationJobTypes.DocumentGenerate);
        var attempts = Enumerable.Range(1, 21).Select(n => NewAttempt(many, now.AddSeconds(n),
            hasAccountScope: true, attemptNumber: n, provider: n <= 20 ? "unsupported" : "synthetic-late-provider")).ToArray();
        var other = NewAttempt(single, now.AddSeconds(22), hasAccountScope: true);
        var verifier = new SyntheticLateReceiptVerifier();
        verifier.ReceiptCosts[attempts[^1].Id] = 0.12m;
        verifier.ReceiptCosts[other.Id] = 0.42m;
        var charging = new RecordingUsageChargingService();
        await using (var seed = new TaslimDbContext(options))
        {
            await seed.Database.EnsureCreatedAsync();
            seed.AddRange(user, workspace, many, single, other);
            seed.AddRange(attempts);
            await seed.SaveChangesAsync();
            var usage = CreateRealUsageService(seed, charging);
            await usage.BeginAsync(many, estimatedProviderCostUsd: 1m);
            await usage.BeginAsync(single, estimatedProviderCostUsd: 1m);
        }

        for (var sweep = 0; sweep < 3; sweep++)
        {
            await using var db = new TaslimDbContext(options);
            await CreateReconciler(db, verifier, CreateRealUsageService(db, charging)).ReconcileSuccessfulPendingAsync();
        }

        await using var result = new TaslimDbContext(options);
        var partial = await result.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.Id == attempts[20].Id);
        Assert.True(partial.ProviderSpendReceiptVerified);
        Assert.Equal(0.12m, partial.ActualProviderCostUsd);
        var held = await result.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == many.Id);
        Assert.Equal(UsageTransactionStatus.Pending, held.Status);
        Assert.False(held.ProviderCostKnown);
        var settled = await result.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == single.Id);
        Assert.Equal(UsageTransactionStatus.Completed, settled.Status);
        Assert.Equal(0.42m, settled.ProviderCostUsd);
        Assert.Equal(1, charging.CallCount);
    }

    private static GenerationJob NewJob(Guid userId, Guid workspaceId, DateTime now, string jobType = GenerationJobTypes.MusicGenerate) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        CreatedByUserId = userId,
        JobType = jobType,
        Status = GenerationJobStatus.Succeeded,
        EstimatedProviderCostUsd = 0.50m,
        EstimatedProviderCostKnown = true,
        InputJson = "{}",
        ConcurrencyToken = Guid.NewGuid(),
        CreatedAt = now,
        StartedAt = now,
        CompletedAt = now,
    };

    private static GenerationProviderAttempt NewAttempt(
        GenerationJob job,
        DateTime now,
        bool hasAccountScope,
        int attemptNumber = 1,
        string provider = "synthetic-late-provider",
        string? accountKey = null) => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = job.Id,
        JobConcurrencyToken = job.ConcurrencyToken,
        IdempotencyKey = $"generation:{job.Id:N}:attempt:{attemptNumber}",
        FinalizationKey = $"generation:{job.Id:N}:attempt:{attemptNumber}",
        Capability = job.JobType,
        AttemptNumber = attemptNumber,
        Provider = provider,
        ProviderAccountKey = hasAccountScope ? accountKey ?? "synthetic-test-account" : null,
        ProviderExecutionId = $"synthetic-execution-{attemptNumber}",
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
        public HashSet<Guid> UnverifiableAttemptIds { get; } = [];
        public Dictionary<Guid, decimal> ReceiptCosts { get; } = [];
        public List<ProviderSpendReceiptVerificationRequest> Requests { get; } = [];
        public int CallCount => Requests.Count;
        public ProviderSpendReceiptVerificationRequest? LastRequest => Requests.LastOrDefault();
        public bool CanVerify(string providerKey) => providerKey.StartsWith("synthetic-late-provider", StringComparison.Ordinal);

        public Task<VerifiedProviderSpendReceipt?> VerifyAsync(ProviderSpendReceiptVerificationRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (UnverifiableAttemptIds.Contains(request.ProviderAttemptId))
                return Task.FromResult<VerifiedProviderSpendReceipt?>(null);

            var finalCost = ReceiptCosts.GetValueOrDefault(request.ProviderAttemptId, 0.21m);
            return Task.FromResult<VerifiedProviderSpendReceipt?>(new VerifiedProviderSpendReceipt(
                request.GenerationJobId,
                request.ProviderAttemptId,
                request.JobConcurrencyToken,
                request.ProviderKey,
                request.ProviderAccountKey!,
                request.ProviderExecutionId,
                $"synthetic-late-receipt-{request.ProviderAttemptId:N}",
                UsageCurrencies.Usd,
                ProviderSpendReceiptKind.FinalCost,
                finalCost,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request.ProviderAttemptId.ToString("N")))),
                ProviderSpendReceiptSource.AuthenticatedReadback));
        }
    }

    private static IGenerationJobUsageService CreateRealUsageService(TaslimDbContext db, RecordingUsageChargingService charging)
    {
        var ledger = new UsageLedgerService(
            db,
            new AiCostCalculator(new AiModelCatalog(new ConfigurationBuilder().Build())),
            charging,
            new UsageCostControl(db, Options.Create(new UsageControlOptions()), NullLogger<UsageCostControl>.Instance),
            NullLogger<UsageLedgerService>.Instance);
        return new GenerationJobUsageService(ledger, db);
    }

    private static ProviderSpendPendingSettlementService CreateReconciler(
        TaslimDbContext db,
        SyntheticLateReceiptVerifier verifier,
        IGenerationJobUsageService usage)
    {
        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions()),
            NullLogger<GenerationBudgetService>.Instance,
            receiptVerifiers: [verifier]);
        return new ProviderSpendPendingSettlementService(db, budget, usage, NullLogger<ProviderSpendPendingSettlementService>.Instance);
    }

    private static void AssertRequestMatches(
        ProviderSpendReceiptVerificationRequest request,
        GenerationJob job,
        GenerationProviderAttempt attempt)
    {
        Assert.Equal(job.Id, request.GenerationJobId);
        Assert.Equal(job.ConcurrencyToken, request.JobConcurrencyToken);
        Assert.Equal(attempt.Id, request.ProviderAttemptId);
        Assert.Equal(attempt.Provider, request.ProviderKey);
        Assert.Equal(attempt.ProviderAccountKey, request.ProviderAccountKey);
        Assert.Equal(attempt.ProviderExecutionId, request.ProviderExecutionId);
        Assert.Equal(attempt.IdempotencyKey, request.AttemptIdempotencyKey);
    }

    private sealed class RecordingUsageChargingService : IUsageChargingService
    {
        public int CallCount { get; private set; }

        public decimal CalculateCustomerCharge(UsageTransaction transaction)
        {
            CallCount++;
            return transaction.ProviderCostUsd * 10m;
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
