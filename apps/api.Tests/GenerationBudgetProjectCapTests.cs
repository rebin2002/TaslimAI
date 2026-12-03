using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Generation;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Taslim.Api.Voice;
using Xunit;
namespace Taslim.Api.Tests;

public sealed class GenerationBudgetProjectCapTests
{
    [Fact]
    public async Task A_verified_provider_receipt_from_another_job_is_reconciled_before_project_admission()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);

        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(jobCount: 2, now);
        var earlierAttempt = CreateAttempt(fixture.Jobs[0], 1, 0.50m, GenerationProviderAttemptStatus.Started, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project);
        db.GenerationJobs.AddRange(fixture.Jobs);
        db.GenerationProviderAttempts.Add(earlierAttempt);
        db.UsageTransactions.Add(CreateReservation(fixture.Jobs[1], 0.20m, now));
        await db.SaveChangesAsync();

        var service = CreateService(db, projectCap: 1m);
        await FinalizeWithTestReceiptAsync(db, service, fixture.Jobs[0], earlierAttempt, 1.10m,
            GenerationProviderAttemptStatus.Succeeded);

        var exception = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => service.BeginAttemptAsync(
            fixture.Jobs[1],
            "synthetic",
            "provider-neutral",
            Estimate(0.20m, now)));

        Assert.Equal("PROJECT_COST_CAP_EXCEEDED", exception.Code);
        Assert.Equal(1.10m, earlierAttempt.ActualProviderCostUsd);
        Assert.True(earlierAttempt.ActualProviderCostKnown);
        Assert.True(earlierAttempt.ProviderSpendReceiptVerified);
        Assert.Equal(1, await db.GenerationProviderAttempts.CountAsync());
    }

    [Fact]
    public async Task Unverified_adapter_cost_does_not_replace_the_held_project_estimate()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);

        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(jobCount: 2, now);
        var earlierAttempt = CreateAttempt(fixture.Jobs[0], 1, 0.50m, GenerationProviderAttemptStatus.Started, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project);
        db.GenerationJobs.AddRange(fixture.Jobs);
        db.GenerationProviderAttempts.Add(earlierAttempt);
        db.UsageTransactions.Add(CreateReservation(fixture.Jobs[1], 0.20m, now));
        await db.SaveChangesAsync();

        var service = CreateService(db, projectCap: 1m);
        await service.RecordReportedCostAsync(fixture.Jobs[0], earlierAttempt, 1.10m);
        await service.CompleteAttemptAsync(earlierAttempt, 1.10m, true, GenerationProviderAttemptStatus.Succeeded);
        await service.BeginAttemptAsync(fixture.Jobs[1], "synthetic", "provider-neutral", Estimate(0.20m, now));

        Assert.Equal(1.10m, earlierAttempt.ActualProviderCostUsd);
        Assert.False(earlierAttempt.ProviderSpendReceiptVerified);
        Assert.Equal(2, await db.GenerationProviderAttempts.CountAsync());
    }

    [Theory]
    [InlineData("USD", 0.0, true)]
    [InlineData("usd", 0.43, true)]
    [InlineData("EUR", 0.43, false)]
    [InlineData(null, 0.43, false)]
    [InlineData("USD", -0.43, false)]
    public void Project_receipt_uses_original_provider_units_before_catalog_enrichment(string? currency, double amount, bool expectedKnown)
    {
        var originalAmount = (decimal)amount;
        var usage = new AiUsageMetadata("fixture", "model", null, null, null, 0.15m, originalAmount, 0, "completed", true,
            Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Estimated) { ProviderReport = (originalAmount, currency) };
        Assert.Equal(expectedKnown ? originalAmount : (decimal?)null, GenerationJobWorker.ReportedAttemptUsd(usage));
        Assert.Null(GenerationJobWorker.ReportedAttemptUsd(usage with { ProviderReport = null }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_workspace_ceiling_keeps_its_estimate_when_only_unverified_actual_is_smaller(bool enableProjectCap)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(2, now);
        var prior = CreateAttempt(fixture.Jobs[0], 1, 0.80m, GenerationProviderAttemptStatus.Succeeded, now);
        prior.ActualProviderCostKnown = true;
        prior.ActualProviderCostUsd = 0.10m;
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, prior);
        db.GenerationJobs.AddRange(fixture.Jobs);
        db.UsageTransactions.Add(CreateReservation(fixture.Jobs[1], 0.21m, now));
        await db.SaveChangesAsync();
        var settings = new GenerationBudgetOptions { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 1m, ProjectEstimatedCostCeilingUsd = enableProjectCap ? 1m : null };
        var service = new GenerationBudgetService(db, Options.Create(settings), NullLogger<GenerationBudgetService>.Instance);
        var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
            service.BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.21m, now)));
        Assert.Equal("WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", rejection.Code);
    }

    [Theory]
    [InlineData("EUR", 0.01)]
    [InlineData("USD", -0.01)]
    public async Task Unusable_historical_actuals_retain_the_project_reservation(string currency, double invalidActual)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(2, now);
        var prior = CreateAttempt(fixture.Jobs[0], 1, 0.80m, GenerationProviderAttemptStatus.Succeeded, now);
        prior.Currency = currency;
        prior.ActualProviderCostUsd = (decimal)invalidActual;
        prior.ActualProviderCostKnown = true;
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, prior);
        db.GenerationJobs.AddRange(fixture.Jobs);
        db.UsageTransactions.Add(CreateReservation(fixture.Jobs[1], 0.21m, now));
        await db.SaveChangesAsync();
        var service = CreateService(db, 1m);
        var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
            service.BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.21m, now)));
        Assert.Equal("PROJECT_COST_CAP_EXCEEDED", rejection.Code);
        var reservation = await db.UsageTransactions.SingleAsync(row => row.GenerationJobId == fixture.Jobs[1].Id);
        reservation.EstimatedProviderCostUsd = 0.20m;
        await db.SaveChangesAsync();
        await service.BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.20m, now));
    }

    [Theory]
    [InlineData("EUR", 0.25, true)]
    [InlineData("USD", -0.25, true)]
    [InlineData("EUR", 0.25, false)]
    [InlineData("USD", -0.25, false)]
    public async Task A_failure_updates_an_invalid_stored_amount_only_with_a_valid_receipt(string currency, double invalidAmount, bool known)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var fixture = CreateProjectFixture(1, DateTime.UtcNow);
        var job = fixture.Jobs[0];
        var attempt = CreateAttempt(job, 1, 0.10m, GenerationProviderAttemptStatus.Started, DateTime.UtcNow);
        attempt.Currency = currency;
        attempt.ActualProviderCostKnown = true;
        attempt.ActualProviderCostUsd = (decimal)invalidAmount;
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, job, attempt);
        await db.SaveChangesAsync();
        var service = CreateService(db, 1m);
        if (known)
            await FinalizeWithTestReceiptAsync(db, service, job, attempt, 0.67m, GenerationProviderAttemptStatus.Failed, "OUTPUT_INVALID");
        else
            await service.CompleteAttemptAsync(attempt, null, false, GenerationProviderAttemptStatus.Failed, "OUTPUT_INVALID");
        Assert.Equal(GenerationProviderAttemptStatus.Failed, attempt.Status);
        Assert.Equal(known ? 0.67m : null, attempt.ActualProviderCostUsd);
        Assert.Equal(known, attempt.ActualProviderCostKnown);
        Assert.Equal(known ? UsageCurrencies.Usd : currency, attempt.Currency);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_attempt_keeps_its_first_reported_cost_and_first_terminal_outcome(bool reportedAfterCancellation)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(1, now);
        var job = fixture.Jobs[0];
        var attempt = CreateAttempt(job, 1, 0.12m, GenerationProviderAttemptStatus.Started, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, job, attempt);
        await db.SaveChangesAsync();
        await using var otherDb = CreateDb(connection);
        var stale = await otherDb.GenerationProviderAttempts.SingleAsync();
        var budget = CreateService(db, 1m);
        if (!reportedAfterCancellation) await budget.RecordReportedCostAsync(job, attempt, 0.67m);
        await budget.CompleteAttemptAsync(attempt, null, false, GenerationProviderAttemptStatus.Cancelled, "JOB_CANCELLED");
        var completedAt = attempt.CompletedAt;
        if (reportedAfterCancellation) await budget.RecordReportedCostAsync(job, attempt, 0.67m);
        await budget.RecordReportedCostAsync(job, attempt, 0.98m);
        await CreateService(otherDb, 1m).CompleteAttemptAsync(stale, 0.89m, true, GenerationProviderAttemptStatus.Succeeded);
        Assert.Equal(GenerationProviderAttemptStatus.Cancelled, stale.Status);
        Assert.Equal("JOB_CANCELLED", stale.FailureCode);
        Assert.Equal(completedAt, stale.CompletedAt);
        Assert.True(stale.ActualProviderCostKnown);
        Assert.Equal(0.67m, stale.ActualProviderCostUsd);
        Assert.Equal(GenerationProviderAttemptStatus.Cancelled, (await db.GenerationProviderAttempts.AsNoTracking().SingleAsync()).Status);
        Assert.False(await db.UsageTransactions.AnyAsync());
    }

    [DisposablePostgresFact]
    public Task Postgres_admission_waits_for_the_project_receipt_and_reads_its_committed_amount() =>
        WithPostgresContextsAsync(async (receiptDb, admissionDb, observer, token) =>
        {
            var now = DateTime.UtcNow;
            var fixture = CreateProjectFixture(3, now);
            receiptDb.AddRange(fixture.Workspace, fixture.User, fixture.Project);
            receiptDb.GenerationJobs.AddRange(fixture.Jobs);
            var rejectedReservation = CreateReservation(fixture.Jobs[1], 0.30m, now);
            receiptDb.UsageTransactions.AddRange(
                CreateReservation(fixture.Jobs[0], 0.10m, now),
                rejectedReservation,
                CreateReservation(fixture.Jobs[2], 0.20m, now));
            await receiptDb.SaveChangesAsync(token);
            var budget = CreateService(receiptDb, 1m);
            var attempt = await budget.BeginAttemptAsync(fixture.Jobs[0], "synthetic", null, Estimate(0.10m, now));
            var admission = CreateService(admissionDb, 1m);
            await using var transaction = await receiptDb.Database.BeginTransactionAsync(token);
            await FinalizeWithTestReceiptAsync(receiptDb, budget, fixture.Jobs[0], attempt, 0.80m,
                GenerationProviderAttemptStatus.Succeeded, cancellationToken: token);
            var pending = admission.BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.30m, now), token);
            await WaitForBudgetLockAsync(observer, receiptDb, admissionDb, pending, token);
            await transaction.CommitAsync(token);
            var rejected = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => pending);
            Assert.Equal("PROJECT_COST_CAP_EXCEEDED", rejected.Code);
            rejectedReservation.Status = UsageTransactionStatus.Cancelled;
            await receiptDb.SaveChangesAsync(token);
            await admission.BeginAttemptAsync(fixture.Jobs[2], "synthetic", null, Estimate(0.20m, now), token);
            Assert.Equal(2, await admissionDb.GenerationProviderAttempts.CountAsync(token));
            var usageRows = await admissionDb.UsageTransactions.AsNoTracking().ToListAsync(token);
            Assert.Equal(3, usageRows.Count);
            Assert.All(usageRows, row =>
            {
                Assert.Equal(0m, row.ChargedAmount);
                Assert.False(row.IsBillable);
            });
        });

    [DisposablePostgresFact]
    public Task Postgres_workspace_cap_orders_different_projects_and_users() =>
        CheckSharedAdmissionsAsync(new() { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 0.50m },
            shareWorkspace: true, shareUser: false, expectWait: true, rejectionCode: "WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED");

    [DisposablePostgresFact]
    public Task Postgres_user_safety_ceiling_orders_different_workspaces() =>
        CheckSharedAdmissionsAsync(new() { Enabled = true, UserInternalSafetyCeilingUsd = 0.50m },
            shareWorkspace: false, shareUser: true, expectWait: true, rejectionCode: "USER_INTERNAL_SAFETY_CEILING_EXCEEDED");

    [DisposablePostgresFact]
    public Task Postgres_user_cost_cap_orders_different_workspaces() =>
        CheckSharedAdmissionsAsync(new() { Enabled = true, UserEstimatedCostCeilingUsd = 0.50m },
            shareWorkspace: false, shareUser: true, expectWait: true, rejectionCode: "USER_COST_CAP_EXCEEDED");

    [DisposablePostgresFact]
    public Task Postgres_concurrent_workspace_requests_and_reported_overrun_share_one_limit() =>
        CheckSharedOverrunAsync(new() { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 1m },
            shareWorkspace: true, "WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED");

    [DisposablePostgresFact]
    public Task Postgres_concurrent_user_requests_and_reported_overrun_share_one_limit_across_workspaces() =>
        CheckSharedOverrunAsync(new() { Enabled = true, UserEstimatedCostCeilingUsd = 1m },
            shareWorkspace: false, "USER_COST_CAP_EXCEEDED");

    [DisposablePostgresFact]
    public Task Postgres_recovered_started_reservation_blocks_shared_user_spend_across_workspaces() =>
        WithPostgresContextsAsync(async (recoveryDb, admissionDb, _, token) =>
        {
            var (interruptedJob, nextWorkspaceJob) = await SeedDifferentProjectsAsync(
                recoveryDb, shareWorkspace: false, shareUser: true, token);
            var now = DateTime.UtcNow;
            var originalClaim = interruptedJob.ConcurrencyToken;
            var reservation = CreateAttempt(
                interruptedJob, 1, 0.80m, GenerationProviderAttemptStatus.Started, now);

            // Recovery has moved the job beyond the provider claim, but it cannot release
            // the old provider exposure without a provider receipt or proven non-dispatch.
            interruptedJob.Status = GenerationJobStatus.Failed;
            interruptedJob.FailedAt = now;
            interruptedJob.ConcurrencyToken = Guid.NewGuid();
            recoveryDb.GenerationProviderAttempts.Add(reservation);
            await recoveryDb.SaveChangesAsync(token);

            var budget = CreateService(admissionDb, new GenerationBudgetOptions
            {
                Enabled = true,
                UserEstimatedCostCeilingUsd = 1m,
            });
            var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
                budget.BeginAttemptAsync(nextWorkspaceJob, "synthetic", null, Estimate(0.30m, now), token));

            Assert.Equal("USER_COST_CAP_EXCEEDED", rejection.Code);
            Assert.Equal(1, await admissionDb.GenerationProviderAttempts.CountAsync(token));
            var durable = await admissionDb.GenerationProviderAttempts.AsNoTracking()
                .SingleAsync(attempt => attempt.Id == reservation.Id, token);
            Assert.Equal(originalClaim, durable.JobConcurrencyToken);
            Assert.Equal(GenerationProviderAttemptStatus.Started, durable.Status);
            Assert.Equal(0.80m, durable.EstimatedProviderCostUsd);
            Assert.False(await admissionDb.GenerationProviderAttempts.AnyAsync(
                attempt => attempt.GenerationJobId == nextWorkspaceJob.Id, token));
        });

    private static Task CheckSharedOverrunAsync(GenerationBudgetOptions settings, bool shareWorkspace, string rejectionCode) =>
        WithPostgresContextsAsync(async (firstDb, secondDb, observer, token) =>
        {
            var (first, second) = await SeedDifferentProjectsAsync(firstDb, shareWorkspace, shareUser: !shareWorkspace, token);
            var budget = CreateService(firstDb, settings);
            var otherBudget = CreateService(secondDb, settings);
            var now = DateTime.UtcNow;
            var firstReservation = await firstDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == first.Id, token);
            var secondReservation = await firstDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == second.Id, token);
            firstReservation.EstimatedProviderCostUsd = 0.60m;
            secondReservation.EstimatedProviderCostUsd = 0.60m;
            secondReservation.Status = UsageTransactionStatus.Cancelled;
            await firstDb.SaveChangesAsync(token);

            await using var transaction = await firstDb.Database.BeginTransactionAsync(token);
            var attempt = await budget.BeginAttemptAsync(first, "synthetic", null, Estimate(0.60m, now), token);
            secondReservation.Status = UsageTransactionStatus.Pending;
            await firstDb.SaveChangesAsync(token);
            var concurrent = otherBudget.BeginAttemptAsync(second, "synthetic", null, Estimate(0.60m, now), token);
            await WaitForBudgetLockAsync(observer, firstDb, secondDb, concurrent, token);
            await transaction.CommitAsync(token);
            Assert.Equal(rejectionCode, (await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => concurrent)).Code);
            Assert.Equal(1, await secondDb.GenerationProviderAttempts.CountAsync(token));

            await FinalizeWithTestReceiptAsync(firstDb, budget, first, attempt, 0.80m,
                GenerationProviderAttemptStatus.Succeeded, cancellationToken: token);
            var over = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
                otherBudget.BeginAttemptAsync(second, "synthetic", null, Estimate(0.30m, now), token));
            Assert.Equal(rejectionCode, over.Code);
            secondReservation.EstimatedProviderCostUsd = 0.20m;
            await firstDb.SaveChangesAsync(token);
            await otherBudget.BeginAttemptAsync(second, "synthetic", null, Estimate(0.20m, now), token);
            Assert.Equal(2, await secondDb.GenerationProviderAttempts.CountAsync(token));
        });

    [DisposablePostgresFact]
    public Task Postgres_rolled_back_reservation_releases_shared_caps() =>
        CheckSharedAdmissionsAsync(new() { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 0.50m, UserEstimatedCostCeilingUsd = 0.50m },
            shareWorkspace: true, shareUser: true, expectWait: true, rollBack: true);

    [DisposablePostgresFact]
    public Task Postgres_workspace_only_cap_allows_the_same_user_in_a_second_workspace_to_proceed() =>
        CheckSharedAdmissionsAsync(new() { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 0.50m },
            shareWorkspace: false, shareUser: true, expectWait: false);

    [DisposablePostgresFact]
    public Task Postgres_user_only_cap_allows_a_different_user_in_the_same_workspace_to_proceed() =>
        CheckSharedAdmissionsAsync(new() { Enabled = true, UserEstimatedCostCeilingUsd = 0.50m },
            shareWorkspace: true, shareUser: false, expectWait: false);

    [DisposablePostgresFact]
    public Task Postgres_independent_workspaces_and_users_proceed_with_all_caps_configured() =>
        CheckSharedAdmissionsAsync(new() { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 0.50m, UserEstimatedCostCeilingUsd = 0.50m, ProjectEstimatedCostCeilingUsd = 0.50m },
            shareWorkspace: false, shareUser: false, expectWait: false);

    [DisposablePostgresFact]
    public Task Postgres_shared_admission_waits_for_a_cancelled_presentation_receipt() =>
        WithPostgresContextsAsync(async (receiptDb, admissionDb, observer, token) =>
        {
            var (presentation, otherJob) = await SeedDifferentProjectsAsync(receiptDb, shareWorkspace: false, shareUser: true, token);
            presentation.JobType = GenerationJobTypes.PresentationGenerate;
            presentation.Status = GenerationJobStatus.Cancelled;
            var cancelledReservation = await receiptDb.UsageTransactions.SingleAsync(row => row.GenerationJobId == presentation.Id, token);
            cancelledReservation.Feature = UsageFeature.Presentation;
            cancelledReservation.Status = UsageTransactionStatus.Cancelled;
            var now = DateTime.UtcNow;
            var attempt = CreateAttempt(presentation, 1, 0.10m, GenerationProviderAttemptStatus.Started, DateTime.UtcNow);
            receiptDb.GenerationProviderAttempts.Add(attempt);
            await receiptDb.SaveChangesAsync(token);
            var settings = new GenerationBudgetOptions { Enabled = true, UserInternalSafetyCeilingUsd = 1m };
            var admission = CreateService(admissionDb, settings);
            await using var transaction = await receiptDb.Database.BeginTransactionAsync(token);
            await FinalizeWithTestReceiptAsync(receiptDb, CreateService(receiptDb, settings), presentation, attempt, 0.35m,
                GenerationProviderAttemptStatus.Cancelled, cancellationToken: token);
            var pending = admission.BeginAttemptAsync(otherJob, "synthetic", null, Estimate(0.30m, now), token);
            await WaitForBudgetLockAsync(observer, receiptDb, admissionDb, pending, token);
            await transaction.CommitAsync(token);
            await pending;
            var probeJob = CreateSiblingJob(otherJob, now);
            admissionDb.GenerationJobs.Add(probeJob);
            admissionDb.UsageTransactions.Add(CreateReservation(probeJob, 0.36m, now));
            await admissionDb.SaveChangesAsync(token);
            var receipt = await admissionDb.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.Id == attempt.Id, token);
            Assert.Equal(0.35m, receipt.ActualProviderCostUsd);
            Assert.Equal(GenerationProviderAttemptStatus.Cancelled, receipt.Status);
            var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
                admission.BeginAttemptAsync(probeJob, "synthetic", null, Estimate(0.36m, now), token));
            Assert.Equal("USER_INTERNAL_SAFETY_CEILING_EXCEEDED", rejection.Code);
            Assert.Equal(2, await admissionDb.GenerationProviderAttempts.CountAsync(token));
        });

    [DisposablePostgresFact]
    public Task PostgreSql_cancelled_voice_job_keeps_verified_overrun_in_shared_workspace_admission() =>
        WithPostgresContextsAsync(async (receiptDb, admissionDb, _, token) =>
        {
            var now = DateTime.UtcNow;
            var fixture = CreateProjectFixture(2, now);
            var voiceJob = fixture.Jobs[0];
            voiceJob.JobType = GenerationJobTypes.VoiceGenerate;
            voiceJob.EstimatedProviderCostKnown = true;
            voiceJob.EstimatedProviderCostUsd = 0.10m;
            voiceJob.InputJson = VoiceGenerationContractMapper.SerializeInput(new VoiceGenerationInput(
                voiceJob.WorkspaceId, voiceJob.ProjectId, "مرحبا بكم في تسليم", "ar",
                VoiceGenerationValues.Warm, VoiceGenerationValues.Clear, "Speak clearly.", null));
            receiptDb.AddRange(fixture.Workspace, fixture.User, fixture.Project);
            receiptDb.GenerationJobs.AddRange(fixture.Jobs);
            receiptDb.UsageTransactions.AddRange(
                CreateReservation(voiceJob, 0.10m, now),
                CreateReservation(fixture.Jobs[1], 0.30m, now));
            await receiptDb.SaveChangesAsync(token);

            var settings = new GenerationBudgetOptions { Enabled = true, WorkspaceInternalSafetyCeilingUsd = 1m };
            var budget = CreateService(receiptDb, settings);
            Assert.True(budget.TracksProviderReceipts(voiceJob));
            var attempt = await budget.BeginAttemptAsync(voiceJob, "voice-fixture", "voice-model", Estimate(0.10m, now), token);

            var handler = new VoiceGenerationJobHandler(
                [new CostedVoiceProvider(1m)],
                Options.Create(new VoiceGenerationOptions
                {
                    Enabled = true,
                    ProviderKey = "voice-fixture",
                    Model = "voice-fixture-model",
                    PricingUsdPerMillionCharacters = 15m,
                    PricingVersion = "voice-fixture-pricing-v1",
                }),
                NullLogger<VoiceGenerationJobHandler>.Instance);
            var handlerResult = await handler.ExecuteAsync(voiceJob, new Progress<int>(), token);
            Assert.NotNull(handlerResult.Usage);
            var reportedUsd = GenerationJobWorker.ReportedAttemptUsd(handlerResult.Usage!);
            Assert.Equal(1m, reportedUsd);
            await budget.RecordReportedCostAsync(voiceJob, attempt, reportedUsd!.Value, token);

            voiceJob.Status = GenerationJobStatus.Cancelled;
            voiceJob.CancelledAt = DateTime.UtcNow;
            await receiptDb.SaveChangesAsync(token);
            await FinalizeWithTestReceiptAsync(receiptDb, budget, voiceJob, attempt, 1m,
                GenerationProviderAttemptStatus.Cancelled, "JOB_CANCELLED", token);

            var persisted = await admissionDb.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.Id == attempt.Id, token);
            Assert.Equal(GenerationProviderAttemptStatus.Cancelled, persisted.Status);
            Assert.True(persisted.ActualProviderCostKnown);
            Assert.Equal(1m, persisted.ActualProviderCostUsd);
            Assert.Equal(UsageCurrencies.Usd, persisted.Currency);
            Assert.Equal(0.10m, persisted.EstimatedProviderCostUsd);

            var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
                CreateService(admissionDb, settings).BeginAttemptAsync(fixture.Jobs[1], "synthetic", null, Estimate(0.30m, now), token));
            Assert.Equal("WORKSPACE_INTERNAL_SAFETY_CEILING_EXCEEDED", rejection.Code);
            Assert.Equal(1, await admissionDb.GenerationProviderAttempts.CountAsync(token));
        });

    private static Task CheckSharedAdmissionsAsync(GenerationBudgetOptions settings, bool shareWorkspace, bool shareUser,
        bool expectWait, bool rollBack = false, string? rejectionCode = null) =>
        WithPostgresContextsAsync(async (firstDb, secondDb, observer, token) =>
        {
            var (firstJob, secondJob) = await SeedDifferentProjectsAsync(firstDb, shareWorkspace, shareUser, token);
            var now = DateTime.UtcNow;
            var secondService = CreateService(secondDb, settings);
            await using var transaction = await firstDb.Database.BeginTransactionAsync(token);
            await CreateService(firstDb, settings).BeginAttemptAsync(firstJob, "synthetic", null, Estimate(0.20m, now), token);
            var pending = secondService.BeginAttemptAsync(secondJob, "synthetic", null, Estimate(0.30m, now), token);
            if (expectWait) await WaitForBudgetLockAsync(observer, firstDb, secondDb, pending, token);
            else await pending; // A disjoint reservation must commit while the first transaction is open.
            if (rollBack) await transaction.RollbackAsync(token);
            else await transaction.CommitAsync(token);
            await pending;

            var stored = await secondDb.GenerationProviderAttempts.AsNoTracking().ToListAsync(token);
            Assert.Equal(rollBack ? 1 : 2, stored.Count);
            Assert.Equal(rollBack ? 0.30m : 0.50m, stored.Sum(row => row.EstimatedProviderCostUsd));
            if (rejectionCode is not null)
            {
                var probeJob = CreateSiblingJob(secondJob, now);
                secondDb.GenerationJobs.Add(probeJob);
                secondDb.UsageTransactions.Add(CreateReservation(probeJob, 0.01m, now));
                await secondDb.SaveChangesAsync(token);
                var rejection = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
                    secondService.BeginAttemptAsync(probeJob, "synthetic", null, Estimate(0.01m, now), token));
                Assert.Equal(rejectionCode, rejection.Code);
                Assert.Equal(2, await secondDb.GenerationProviderAttempts.CountAsync(token));
            }
        });

    private static async Task<(GenerationJob, GenerationJob)> SeedDifferentProjectsAsync(TaslimDbContext db,
        bool shareWorkspace, bool shareUser, CancellationToken token)
    {
        var now = DateTime.UtcNow;
        var first = CreateProjectFixture(1, now);
        var second = CreateProjectFixture(1, now);
        if (shareWorkspace)
            second.Project.WorkspaceId = second.Jobs[0].WorkspaceId = first.Workspace.Id;
        else
            db.Add(second.Workspace);
        if (shareUser)
            second.Jobs[0].CreatedByUserId = first.User.Id;
        else
            db.Add(second.User);
        db.AddRange(first.Workspace, first.User, first.Project, second.Project, first.Jobs[0], second.Jobs[0]);
        await db.SaveChangesAsync(token);
        db.UsageTransactions.AddRange(
            CreateReservation(first.Jobs[0], 0.20m, now),
            CreateReservation(second.Jobs[0], 0.30m, now));
        await db.SaveChangesAsync(token);
        return (first.Jobs[0], second.Jobs[0]);
    }

    private static async Task WaitForBudgetLockAsync(NpgsqlConnection observer, TaslimDbContext owner, TaslimDbContext waiter,
        Task pending, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT @owner = ANY(pg_blocking_pids(@waiter))", observer);
        command.Parameters.AddWithValue("owner", ((NpgsqlConnection)owner.Database.GetDbConnection()).ProcessID);
        command.Parameters.AddWithValue("waiter", ((NpgsqlConnection)waiter.Database.GetDbConnection()).ProcessID);
        while (!Equals(await command.ExecuteScalarAsync(token), true))
        {
            if (pending.IsCompleted)
            {
                await pending;
                Assert.Fail("The second reservation finished before the first transaction released its shared budget lock.");
            }
            await Task.Delay(20, token);
        }
    }

    private static async Task WithPostgresContextsAsync(
        Func<TaslimDbContext, TaslimDbContext, NpgsqlConnection, CancellationToken, Task> run)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"shared_budget_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            await using var first = new TaslimDbContext(options);
            await using var second = new TaslimDbContext(options);
            await first.Database.OpenConnectionAsync();
            await second.Database.OpenConnectionAsync();
            await first.Database.ExecuteSqlRawAsync(first.Database.GenerateCreateScript());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await run(first, second, admin, timeout.Token);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Finalizing_an_unflushed_attempt_persists_its_terminal_outcome()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(1, now);
        var job = fixture.Jobs[0];
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, job);
        await db.SaveChangesAsync();
        var attempt = CreateAttempt(job, 1, 0.10m, GenerationProviderAttemptStatus.Started, now);
        db.Add(attempt);
        var service = new GenerationBudgetService(db, Options.Create(new GenerationBudgetOptions()), NullLogger<GenerationBudgetService>.Instance);
        await service.CompleteAttemptAsync(attempt, 0.07m, true, GenerationProviderAttemptStatus.Succeeded);
        var result = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        Assert.Equal(GenerationProviderAttemptStatus.Succeeded, result.Status);
        Assert.Equal(0.07m, result.ActualProviderCostUsd);
        Assert.True(result.ActualProviderCostKnown);
    }

    [Fact]
    public async Task An_existing_finalization_transaction_owns_the_project_lock_and_rollback()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(1, now);
        var job = fixture.Jobs[0];
        var attempt = CreateAttempt(job, 1, 0.10m, GenerationProviderAttemptStatus.Started, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project, job, attempt);
        await db.SaveChangesAsync();
        var budget = CreateService(db, 1m);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await budget.RecordReportedCostAsync(job, attempt, 0.50m);
            await budget.CompleteAttemptAsync(attempt, null, false, GenerationProviderAttemptStatus.Cancelled);
            Assert.Equal(0.50m, attempt.ActualProviderCostUsd);
            await transaction.RollbackAsync();
        }
        var original = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync();
        Assert.Equal(GenerationProviderAttemptStatus.Started, original.Status);
        Assert.False(original.ActualProviderCostKnown);
        Assert.Null(original.ActualProviderCostUsd);
    }

    [Fact]
    public async Task Project_cap_sum_uses_exact_decimal_values_at_and_just_above_the_boundary()
    {
        Assert.True(await CanStartAtProjectExposureAsync(0.87654322m)); // 0.12345678 + 0.87654322 == 1.00000000
        Assert.False(await CanStartAtProjectExposureAsync(0.87654323m)); // one 1e-8 USD unit above the cap
    }

    [Fact]
    public async Task Sqlite_dirty_not_dispatched_evidence_keeps_the_estimate_in_shared_user_cap_exposure()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await VerifyDirtyNotDispatchedSharedUserCapAsync(db, CancellationToken.None);
    }

    [DisposablePostgresFact]
    public Task PostgreSql_dirty_not_dispatched_evidence_keeps_the_estimate_in_shared_user_cap_exposure() =>
        WithPostgresContextsAsync((db, _, _, token) => VerifyDirtyNotDispatchedSharedUserCapAsync(db, token));

    [Fact]
    public async Task Concurrent_jobs_with_over_cap_queued_reservations_are_never_dispatched()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"generation-budget-{Guid.NewGuid():N}.sqlite");
        try
        {
            var now = DateTime.UtcNow;
            var fixture = CreateProjectFixture(jobCount: 2, now);
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseSqlite($"Data Source={databasePath};Default Timeout=30")
                .Options;
            await using (var seedDb = new TaslimDbContext(options))
            {
                seedDb.Database.EnsureCreated();
                seedDb.AddRange(fixture.Workspace, fixture.User, fixture.Project);
                seedDb.GenerationJobs.AddRange(fixture.Jobs);
                seedDb.UsageTransactions.AddRange(
                    CreateReservation(fixture.Jobs[0], 0.60m, now),
                    CreateReservation(fixture.Jobs[1], 0.60m, now));
                await seedDb.SaveChangesAsync();
            }

            var startGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = fixture.Jobs.Select(TryStartAsync).ToArray();
            startGate.SetResult(true);
            var admitted = await Task.WhenAll(starts);

            Assert.Equal(0, admitted.Count(result => result));
            await using var verifyDb = new TaslimDbContext(options);
            Assert.Equal(0, await verifyDb.GenerationProviderAttempts.CountAsync());

            async Task<bool> TryStartAsync(GenerationJob job)
            {
                await startGate.Task;
                await using var workerDb = new TaslimDbContext(options);
                var service = CreateService(workerDb, projectCap: 1m);
                try
                {
                    await service.BeginAttemptAsync(job, "synthetic", "provider-neutral", Estimate(0.60m, now));
                    return true;
                }
                catch (GenerationBudgetRejectedException exception) when (exception.Code == "PROJECT_COST_CAP_EXCEEDED")
                {
                    return false;
                }
            }
        }
        finally
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(databasePath)!, Path.GetFileName(databasePath) + "*"))
                File.Delete(file);
        }
    }

    [Fact]
    public async Task Project_cap_is_scoped_to_workspace_and_project_provider_exposure()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);

        var now = DateTime.UtcNow;
        var workspaceId = Guid.NewGuid();
        var otherWorkspaceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var targetProjectId = Guid.NewGuid();
        var sameWorkspaceOtherProjectId = Guid.NewGuid();
        var otherWorkspaceProjectId = Guid.NewGuid();
        var targetJobId = Guid.NewGuid();
        var sameWorkspaceJobId = Guid.NewGuid();
        var otherWorkspaceJobId = Guid.NewGuid();
        var targetJobToken = Guid.NewGuid();
        var sameWorkspaceJobToken = Guid.NewGuid();
        var otherWorkspaceJobToken = Guid.NewGuid();

        var workspace = new Workspace
        {
            Id = workspaceId, Name = "Target workspace", Slug = $"target-{workspaceId:N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var otherWorkspace = new Workspace
        {
            Id = otherWorkspaceId, Name = "Other workspace", Slug = $"other-{otherWorkspaceId:N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var user = new ApplicationUser
        {
            Id = userId, UserName = "isolation@example.test", NormalizedUserName = "ISOLATION@EXAMPLE.TEST",
            Email = "isolation@example.test", NormalizedEmail = "ISOLATION@EXAMPLE.TEST",
            DisplayName = "Isolation Test", CreatedAt = now, UpdatedAt = now,
        };
        var targetProject = new Project
        {
            Id = targetProjectId, WorkspaceId = workspaceId, Name = "Target project", CreatedAt = now, UpdatedAt = now,
        };
        var sameWorkspaceOtherProject = new Project
        {
            Id = sameWorkspaceOtherProjectId, WorkspaceId = workspaceId, Name = "Other project", CreatedAt = now, UpdatedAt = now,
        };
        var otherWorkspaceProject = new Project
        {
            Id = otherWorkspaceProjectId, WorkspaceId = otherWorkspaceId, Name = "Other workspace project", CreatedAt = now, UpdatedAt = now,
        };
        var targetJob = new GenerationJob
        {
            Id = targetJobId, WorkspaceId = workspaceId, ProjectId = targetProjectId, CreatedByUserId = userId,
            JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
            InputJson = "{}", ConcurrencyToken = targetJobToken, CreatedAt = now,
        };
        var sameWorkspaceJob = new GenerationJob
        {
            Id = sameWorkspaceJobId, WorkspaceId = workspaceId, ProjectId = sameWorkspaceOtherProjectId, CreatedByUserId = userId,
            JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
            InputJson = "{}", ConcurrencyToken = sameWorkspaceJobToken, CreatedAt = now,
        };
        var otherWorkspaceJob = new GenerationJob
        {
            Id = otherWorkspaceJobId, WorkspaceId = otherWorkspaceId, ProjectId = otherWorkspaceProjectId, CreatedByUserId = userId,
            JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
            InputJson = "{}", ConcurrencyToken = otherWorkspaceJobToken, CreatedAt = now,
        };
        var sameWorkspaceOtherProjectAttempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = sameWorkspaceJobId, JobConcurrencyToken = sameWorkspaceJobToken,
            IdempotencyKey = "generation:other-project:attempt:1", AttemptNumber = 1,
            Provider = "synthetic", Capability = sameWorkspaceJob.JobType, Status = GenerationProviderAttemptStatus.Succeeded,
            ResultClassification = "Succeeded", Currency = UsageCurrencies.Usd, StartedAt = now,
            FinalizationKey = "generation:other-project:finalization:1", EstimatedProviderCostUsd = 0.95m,
            EstimatedProviderCostKnown = true,
        };
        var otherWorkspaceAttempt = new GenerationProviderAttempt
        {
            Id = Guid.NewGuid(), GenerationJobId = otherWorkspaceJobId, JobConcurrencyToken = otherWorkspaceJobToken,
            IdempotencyKey = "generation:other-workspace:attempt:1", AttemptNumber = 1,
            Provider = "synthetic", Capability = otherWorkspaceJob.JobType, Status = GenerationProviderAttemptStatus.Succeeded,
            ResultClassification = "Succeeded", Currency = UsageCurrencies.Usd, StartedAt = now,
            FinalizationKey = "generation:other-workspace:finalization:1", EstimatedProviderCostUsd = 0.95m,
            EstimatedProviderCostKnown = true,
        };
        db.AddRange(
            workspace, otherWorkspace, user,
            targetProject, sameWorkspaceOtherProject, otherWorkspaceProject,
            targetJob, sameWorkspaceJob, otherWorkspaceJob,
            sameWorkspaceOtherProjectAttempt, otherWorkspaceAttempt);
        db.UsageTransactions.Add(CreateReservation(targetJob, 0.30m, now));
        await db.SaveChangesAsync();

        var service = CreateService(db, projectCap: 1m, workspaceCap: 1.5m);
        var attempt = await service.BeginAttemptAsync(
            targetJob,
            "synthetic",
            "provider-neutral",
            Estimate(0.30m, now));

        Assert.Equal(1, attempt.AttemptNumber);
        Assert.Equal(3, await db.GenerationProviderAttempts.CountAsync());
    }

    private static async Task<bool> CanStartAtProjectExposureAsync(decimal secondPriorEstimate)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);

        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(jobCount: 3, now);
        var firstAttempt = CreateAttempt(fixture.Jobs[0], 1, 0.12345678m, GenerationProviderAttemptStatus.Succeeded, now);
        var secondAttempt = CreateAttempt(fixture.Jobs[1], 1, secondPriorEstimate, GenerationProviderAttemptStatus.Succeeded, now);
        db.AddRange(fixture.Workspace, fixture.User, fixture.Project);
        db.GenerationJobs.AddRange(fixture.Jobs);
        db.UsageTransactions.Add(CreateReservation(fixture.Jobs[2], 0m, now));
        db.GenerationProviderAttempts.AddRange(firstAttempt, secondAttempt);
        await db.SaveChangesAsync();

        var service = CreateService(db, projectCap: 1m);
        try
        {
            await service.BeginAttemptAsync(fixture.Jobs[2], "synthetic", "provider-neutral", Estimate(0m, now));
            return true;
        }
        catch (GenerationBudgetRejectedException exception) when (exception.Code == "PROJECT_COST_CAP_EXCEEDED")
        {
            return false;
        }
    }

    private static ProjectBudgetFixture CreateProjectFixture(int jobCount, DateTime now)
    {
        var workspaceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var workspace = new Workspace
        {
            Id = workspaceId, Name = "Budget workspace", Slug = $"budget-{workspaceId:N}",
            Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now,
        };
        var user = new ApplicationUser
        {
            Id = userId, UserName = $"budget-{userId:N}@example.test", NormalizedUserName = $"BUDGET-{userId:N}@EXAMPLE.TEST",
            Email = $"budget-{userId:N}@example.test", NormalizedEmail = $"BUDGET-{userId:N}@EXAMPLE.TEST",
            DisplayName = "Budget Test", CreatedAt = now, UpdatedAt = now,
        };
        var project = new Project
        {
            Id = projectId, WorkspaceId = workspaceId, Name = "Capped project", CreatedAt = now, UpdatedAt = now,
        };
        var jobs = Enumerable.Range(0, jobCount)
            .Select(_ => new GenerationJob
            {
                Id = Guid.NewGuid(), WorkspaceId = workspaceId, ProjectId = projectId, CreatedByUserId = userId,
                JobType = GenerationJobTypes.DocumentGenerate, Status = GenerationJobStatus.Running,
                InputJson = "{}", ConcurrencyToken = Guid.NewGuid(), CreatedAt = now,
            })
            .ToArray();
        return new ProjectBudgetFixture(workspace, user, project, jobs);
    }

    private static GenerationProviderAttempt CreateAttempt(
        GenerationJob job,
        int attemptNumber,
        decimal estimatedCost,
        GenerationProviderAttemptStatus status,
        DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = job.Id,
        JobConcurrencyToken = job.ConcurrencyToken,
        IdempotencyKey = $"generation:{job.Id:N}:attempt:{attemptNumber}",
        AttemptNumber = attemptNumber,
        Provider = "synthetic",
        Capability = job.JobType,
        Status = status,
        ResultClassification = status.ToString(),
        Currency = UsageCurrencies.Usd,
        StartedAt = now,
        FinalizationKey = $"generation:{job.Id:N}:finalization:{attemptNumber}",
        EstimatedProviderCostUsd = estimatedCost,
        EstimatedProviderCostKnown = true,
    };

    private static async Task FinalizeWithTestReceiptAsync(
        TaslimDbContext db,
        GenerationBudgetService service,
        GenerationJob job,
        GenerationProviderAttempt attempt,
        decimal finalCostUsd,
        GenerationProviderAttemptStatus status,
        string? failureCode = null,
        CancellationToken cancellationToken = default)
    {
        attempt.ProviderAccountKey ??= $"synthetic-account:{job.WorkspaceId:N}";
        await db.SaveChangesAsync(cancellationToken);
        var receipt = new VerifiedProviderSpendReceipt(
            job.Id,
            attempt.Id,
            attempt.JobConcurrencyToken,
            attempt.Provider,
            attempt.ProviderAccountKey,
            attempt.ProviderExecutionId,
            $"synthetic-receipt:{attempt.Id:N}",
            UsageCurrencies.Usd,
            finalCostUsd == 0m ? ProviderSpendReceiptKind.ExplicitNoSpend : ProviderSpendReceiptKind.FinalCost,
            finalCostUsd,
            new string('A', 64),
            ProviderSpendReceiptSource.AuthenticatedProviderResponse);
        Assert.True(await service.FinalizeWithVerifiedProviderSpendReceiptAsync(
            attempt, receipt, status, failureCode, cancellationToken));
    }

    private static UsageTransaction CreateReservation(GenerationJob job, decimal amountUsd, DateTime now)
    {
        var feature = string.Equals(job.JobType, GenerationJobTypes.DocumentGenerate, StringComparison.OrdinalIgnoreCase)
            ? UsageFeature.Document
            : string.Equals(job.JobType, GenerationJobTypes.PresentationGenerate, StringComparison.OrdinalIgnoreCase)
                ? UsageFeature.Presentation
                : string.Equals(job.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
                    ? UsageFeature.Social
                    : string.Equals(job.JobType, GenerationJobTypes.VoiceGenerate, StringComparison.OrdinalIgnoreCase)
                        || GenerationJobTypes.MovieDialogueVoiceTypes.Contains(job.JobType)
                            ? UsageFeature.Voice
                            : UsageFeature.Generation;
        return new UsageTransaction
        {
            Id = Guid.NewGuid(),
            WorkspaceId = job.WorkspaceId,
            UserId = job.CreatedByUserId,
            ProjectId = job.ProjectId,
            GenerationJobId = job.Id,
            RequestId = $"generation:{job.Id:N}",
            Feature = feature,
            Provider = "synthetic",
            Model = "synthetic",
            Status = UsageTransactionStatus.Pending,
            EstimatedProviderCostUsd = amountUsd,
            ProviderCostUsd = 0m,
            ProviderCostKnown = false,
            ChargedAmount = 0m,
            ReversedAmount = 0m,
            IsBillable = false,
            ChargedUnit = UsageChargeUnit.Usd,
            Currency = UsageCurrencies.Usd,
            CreatedAt = now,
            ReservedAt = now,
        };
    }

    private static GenerationJob CreateSiblingJob(GenerationJob source, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = source.WorkspaceId,
        ProjectId = source.ProjectId,
        CreatedByUserId = source.CreatedByUserId,
        JobType = source.JobType,
        Status = GenerationJobStatus.Running,
        InputJson = "{}",
        ConcurrencyToken = Guid.NewGuid(),
        CreatedAt = now,
    };

    private static GenerationCostEstimate Estimate(decimal amount, DateTime now) =>
        new(true, amount, UsageCurrencies.Usd, "test", now, "synthetic", []);

    private static GenerationBudgetService CreateService(TaslimDbContext db, GenerationBudgetOptions settings) =>
        new(db, Options.Create(settings), NullLogger<GenerationBudgetService>.Instance);

    private static GenerationBudgetService CreateService(
        TaslimDbContext db,
        decimal projectCap,
        decimal? workspaceCap = null) => CreateService(db, new GenerationBudgetOptions
        {
            Enabled = true,
            ProjectEstimatedCostCeilingUsd = projectCap,
            WorkspaceInternalSafetyCeilingUsd = workspaceCap,
        });

    private static TaslimDbContext CreateDb(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        var db = new TaslimDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private static async Task VerifyDirtyNotDispatchedSharedUserCapAsync(
        TaslimDbContext db,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var fixture = CreateProjectFixture(2, now);
        var dirtyJob = fixture.Jobs[0];
        dirtyJob.Status = GenerationJobStatus.Failed;
        dirtyJob.FailedAt = now;
        var dirtyReservation = CreateReservation(dirtyJob, 0.80m, now);
        dirtyReservation.Status = UsageTransactionStatus.Failed;
        var requestedJob = fixture.Jobs[1];
        var requestedReservation = CreateReservation(requestedJob, 0.30m, now);
        var dirtyAttempt = CreateAttempt(dirtyJob, 1, 0.80m, GenerationProviderAttemptStatus.NotDispatched, now);
        // The status claims no dispatch but contradictory actual-cost evidence makes
        // this row potentially dispatched; the known estimate must remain held.
        dirtyAttempt.ActualProviderCostUsd = 0.01m;

        db.AddRange(fixture.Workspace, fixture.User, fixture.Project);
        db.GenerationJobs.AddRange(fixture.Jobs);
        db.UsageTransactions.AddRange(dirtyReservation, requestedReservation);
        db.GenerationProviderAttempts.Add(dirtyAttempt);
        await db.SaveChangesAsync(cancellationToken);

        var service = CreateService(db, new GenerationBudgetOptions
        {
            Enabled = true,
            UserEstimatedCostCeilingUsd = 1m,
        });
        var rejected = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() =>
            service.BeginAttemptAsync(requestedJob, "synthetic", "provider-neutral", Estimate(0.30m, now), cancellationToken));
        Assert.Equal("USER_COST_CAP_EXCEEDED", rejected.Code);
        Assert.False(await db.GenerationProviderAttempts.AnyAsync(
            attempt => attempt.GenerationJobId == requestedJob.Id, cancellationToken));

        // With all contradictory fields cleared, the same preallocated estimate is a
        // clean proof of non-dispatch and no longer counts as a provider attempt. The
        // failed original reservation is terminal, so the new request is admitted.
        dirtyAttempt.ActualProviderCostUsd = null;
        await db.SaveChangesAsync(cancellationToken);
        await service.BeginAttemptAsync(
            requestedJob, "synthetic", "provider-neutral", Estimate(0.30m, now), cancellationToken);
        Assert.Equal(GenerationProviderAttemptStatus.Started,
            await db.GenerationProviderAttempts.AsNoTracking()
                .Where(attempt => attempt.GenerationJobId == requestedJob.Id)
                .Select(attempt => attempt.Status)
                .SingleAsync(cancellationToken));
    }

    private sealed record ProjectBudgetFixture(
        Workspace Workspace,
        ApplicationUser User,
        Project Project,
        GenerationJob[] Jobs);

    private sealed class CostedVoiceProvider(decimal actualUsd) : IVoiceGenerationProvider
    {
        public string Key => "voice-fixture";

        public Task<VoiceProviderResult> GenerateAsync(VoiceGenerationInput request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new VoiceProviderResult(
                new byte[320], "audio/mpeg", "mp3", 1800, 44100,
                new VoiceProviderUsage("voice-fixture-model", request.Text.Length, 320, actualUsd, 12,
                    Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Actual, EstimatedCostUsd: 0.10m)));
    }
}
