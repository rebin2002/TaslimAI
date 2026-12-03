using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MusicOwnerAccountingAuditIntegrationTests : IClassFixture<MusicOwnerMarginApiFactory>
{
    private readonly MusicOwnerMarginApiFactory factory;

    public MusicOwnerAccountingAuditIntegrationTests(MusicOwnerMarginApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Confirmed_admin_can_settle_only_a_synthetic_fixture_and_only_platform_owner_can_read_music_audit()
    {
        using var ownerClient = factory.CreateClient();
        var owner = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(ownerClient, $"music-audit-owner-{Guid.NewGuid():N}@example.test");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = owner.User.Id.ToString("D");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, owner.User.Email);

        using var memberClient = factory.CreateClient();
        var member = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(memberClient, $"music-audit-member-{Guid.NewGuid():N}@example.test");
        var fixture = await SeedSyntheticAccountingAsync(member);

        using var adminClient = factory.CreateClient();
        var admin = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(adminClient, $"music-audit-admin-{Guid.NewGuid():N}@example.test");
        await AdminTestUsers.GrantConfirmedRoleAsync(factory.Services, admin.User.Email);

        const string syntheticEvidenceReference = "synthetic-test-receipt:music-audit-fixture-001";
        var settlement = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(
            adminClient,
            HttpMethod.Post,
            $"/api/admin/usage/music-provider-cost-settlements/{fixture.SettledAttemptId:D}",
            new { actualProviderCostUsd = 0.037m, evidenceReference = syntheticEvidenceReference });
        Assert.Equal(HttpStatusCode.Conflict, settlement.StatusCode);
        var settlementBody = await settlement.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MUSIC_PROVIDER_COST_RECEIPT_REQUIRED", settlementBody.GetProperty("error").GetProperty("code").GetString());

        var notDispatchedSettlement = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(
            adminClient,
            HttpMethod.Post,
            $"/api/admin/usage/music-provider-cost-settlements/{fixture.NotDispatchedAttemptId:D}",
            new { actualProviderCostUsd = 0.777m, evidenceReference = "synthetic-test-not-dispatched" });
        Assert.Equal(HttpStatusCode.Conflict, notDispatchedSettlement.StatusCode);
        var notDispatchedSettlementBody = await notDispatchedSettlement.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            "MUSIC_PROVIDER_COST_RECEIPT_REQUIRED",
            notDispatchedSettlementBody.GetProperty("error").GetProperty("code").GetString());

        var pendingSettlement = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(
            adminClient,
            HttpMethod.Post,
            $"/api/admin/usage/music-provider-cost-settlements/{fixture.PendingAttemptId:D}",
            new { actualProviderCostUsd = 0.012m, evidenceReference = "synthetic-test-pending-attempt" });
        Assert.Equal(HttpStatusCode.Conflict, pendingSettlement.StatusCode);
        var pendingSettlementBody = await pendingSettlement.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            "MUSIC_PROVIDER_COST_RECEIPT_REQUIRED",
            pendingSettlementBody.GetProperty("error").GetProperty("code").GetString());

        using var pendingCandidatesResponse = await adminClient.GetAsync("/api/admin/usage/music-provider-cost-settlements/pending");
        Assert.Equal(HttpStatusCode.OK, pendingCandidatesResponse.StatusCode);
        var pendingCandidates = await pendingCandidatesResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(pendingCandidates.EnumerateArray()
            .Any(candidate => candidate.GetProperty("attemptId").GetGuid() == fixture.NotDispatchedAttemptId));

        var auditResponse = await ownerClient.GetAsync("/api/admin/owner/music-margin/audit?page=1&pageSize=100");
        Assert.Equal(HttpStatusCode.OK, auditResponse.StatusCode);
        var audit = await auditResponse.Content.ReadFromJsonAsync<JsonElement>();
        var summary = audit.GetProperty("summary");
        Assert.Equal(0m, summary.GetProperty("recordedKnownProviderCostUsd").GetDecimal());
        Assert.Equal(4, summary.GetProperty("unresolvedReservationCount").GetInt32());
        Assert.Equal(0.532m, summary.GetProperty("unresolvedReservationEstimateUsd").GetDecimal());
        Assert.Equal(1, summary.GetProperty("unresolvedReservationWithoutUsdEstimateCount").GetInt32());
        Assert.Equal(0.532m, summary.GetProperty("recordedAndEstimatedProviderExposureUsd").GetDecimal());
        Assert.False(summary.GetProperty("cumulativeMaximumProviderCostProven").GetBoolean());
        Assert.Null(summary.GetProperty("cumulativeMaximumProviderCostUsd").GetDecimalOrNull());
        Assert.False(summary.GetProperty("verifiedProviderInvoiceEvidenceAvailable").GetBoolean());
        Assert.Null(summary.GetProperty("verifiedProviderInvoiceCostUsd").GetDecimalOrNull());
        Assert.Equal(10m, summary.GetProperty("grossAttributableCustomerChargesUsd").GetDecimal());
        Assert.Equal(2m, summary.GetProperty("reversedAttributableCustomerChargesUsd").GetDecimal());
        Assert.Equal(8m, summary.GetProperty("netAttributableCustomerChargesUsd").GetDecimal());
        Assert.False(summary.GetProperty("merchantNetRevenueAfterFeesProven").GetBoolean());
        Assert.Null(summary.GetProperty("merchantNetRevenueAfterFeesUsd").GetDecimalOrNull());
        Assert.False(summary.GetProperty("musicGenerationEnabled").GetBoolean());

        var manualAttempt = audit.GetProperty("attempts").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("attemptId").GetGuid() == fixture.SettledAttemptId);
        Assert.False(manualAttempt.GetProperty("recordedActualProviderCostKnown").GetBoolean());
        Assert.NotEqual("verified_receipt", manualAttempt.GetProperty("costEvidenceStatus").GetString());
        Assert.False(manualAttempt.GetProperty("providerInvoiceEvidenceVerified").GetBoolean());
        Assert.True(manualAttempt.GetProperty("isUnresolvedReservation").GetBoolean());
        Assert.Equal(0.020m, manualAttempt.GetProperty("unresolvedReservationEstimateUsd").GetDecimal());

        var possiblySent = audit.GetProperty("attempts").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("status").GetString() == nameof(GenerationProviderAttemptStatus.SpendPending));
        Assert.Equal("estimate_only", possiblySent.GetProperty("costEvidenceStatus").GetString());
        Assert.True(possiblySent.GetProperty("isUnresolvedReservation").GetBoolean());
        Assert.Equal(0.012m, possiblySent.GetProperty("unresolvedReservationEstimateUsd").GetDecimal());
        Assert.False(possiblySent.GetProperty("hasUnknownUsdExposure").GetBoolean());
        using (var usageScope = factory.Services.CreateScope())
        {
            var pendingUsage = await usageScope.ServiceProvider.GetRequiredService<TaslimDbContext>().UsageTransactions
                .AsNoTracking().SingleAsync(item => item.GenerationJobId == fixture.UnresolvedJobId);
            Assert.Equal(UsageTransactionStatus.Pending, pendingUsage.Status);
            Assert.False(pendingUsage.ProviderCostKnown);
            Assert.Equal(UsageCostBasis.Unknown, pendingUsage.CostBasis);
            Assert.Equal(0m, pendingUsage.ProviderCostUsd);
        }

        var rejected = audit.GetProperty("attempts").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("status").GetString() == nameof(GenerationProviderAttemptStatus.Rejected));
        Assert.Equal("estimate_only", rejected.GetProperty("costEvidenceStatus").GetString());
        Assert.True(rejected.GetProperty("isUnresolvedReservation").GetBoolean());
        Assert.Equal(0.5m, rejected.GetProperty("unresolvedReservationEstimateUsd").GetDecimal());

        var notDispatched = audit.GetProperty("attempts").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("status").GetString() == nameof(GenerationProviderAttemptStatus.NotDispatched));
        Assert.Equal("not_dispatched", notDispatched.GetProperty("costEvidenceStatus").GetString());
        Assert.False(notDispatched.GetProperty("isUnresolvedReservation").GetBoolean());
        Assert.Null(notDispatched.GetProperty("unresolvedReservationEstimateUsd").GetDecimalOrNull());
        Assert.False(notDispatched.GetProperty("hasUnknownUsdExposure").GetBoolean());

        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.GetAsync("/api/admin/owner/music-margin/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await memberClient.GetAsync("/api/admin/owner/music-margin/audit")).StatusCode);
        using var anonymousClient = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymousClient.GetAsync("/api/admin/owner/music-margin/audit")).StatusCode);

        var jobStatus = await memberClient.GetFromJsonAsync<JsonElement>($"/api/generation/jobs/{fixture.UnresolvedJobId:D}");
        Assert.Equal("Failed", jobStatus.GetProperty("status").GetString());
        Assert.False(jobStatus.TryGetProperty("providerCostUsd", out _));
        Assert.False(jobStatus.TryGetProperty("estimatedProviderCostUsd", out _));
        Assert.False(jobStatus.TryGetProperty("evidenceReference", out _));

        var disabledMusicRequest = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(
            memberClient,
            HttpMethod.Post,
            "/api/music-generation/jobs",
            new
            {
                workspaceId = member.PersonalWorkspace.Id,
                description = "Synthetic status-gate request only",
                purpose = "Regression test fixture",
                genre = "ambient",
                mood = "calm",
                durationSeconds = 15,
                creationMode = "instrumental",
                vocalPreference = "instrumental",
                language = "auto",
            });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, disabledMusicRequest.StatusCode);
        var disabledBody = await disabledMusicRequest.Content.ReadAsStringAsync();
        Assert.DoesNotContain("invoice", disabledBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("providerCost", disabledBody, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<SyntheticAccountingFixture> SeedSyntheticAccountingAsync(AuthResponse member)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var now = DateTime.UtcNow;
        var jobs = Enumerable.Range(0, 5).Select(index => new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = member.PersonalWorkspace.Id,
            CreatedByUserId = member.User.Id,
            JobType = GenerationJobTypes.MusicGenerate,
            Status = GenerationJobStatus.Failed,
            Title = $"Synthetic test fixture {index + 1}",
            ErrorCode = "MUSIC_PROVIDER_SUBMISSION_UNCONFIRMED",
            ErrorMessage = "Music generation did not complete.",
            InputJson = "{}",
            ConcurrencyToken = Guid.NewGuid(),
            CreatedAt = now.AddMinutes(-index),
            FailedAt = now.AddMinutes(-index),
            CompletedAt = now.AddMinutes(-index),
        }).ToArray();
        db.GenerationJobs.AddRange(jobs);

        var attempts = new[]
        {
            MakeAttempt(jobs[0], 1, GenerationProviderAttemptStatus.Failed, estimate: 0.020m, estimateKnown: true),
            MakeAttempt(jobs[1], 1, GenerationProviderAttemptStatus.SpendPending, estimate: 0.012m, estimateKnown: true),
            MakeAttempt(jobs[2], 1, GenerationProviderAttemptStatus.Cancelled),
            MakeAttempt(jobs[0], 2, GenerationProviderAttemptStatus.Rejected, estimate: 0.5m, estimateKnown: true),
            MakeAttempt(jobs[4], 1, GenerationProviderAttemptStatus.NotDispatched, estimate: 0.777m, estimateKnown: true),
        };
        db.GenerationProviderAttempts.AddRange(attempts);
        db.UsageTransactions.AddRange(
            new UsageTransaction
            {
                Id = Guid.NewGuid(), WorkspaceId = member.PersonalWorkspace.Id, UserId = member.User.Id,
                GenerationJobId = jobs[0].Id, RequestId = $"synthetic-test-music-ledger:{Guid.NewGuid():N}",
                Feature = UsageFeature.Music, Provider = "synthetic-fixture", Model = "synthetic-fixture",
                Status = UsageTransactionStatus.Failed, ChargedAmount = 10m, ReversedAmount = 2m,
                IsBillable = true, Currency = UsageCurrencies.Usd, CreatedAt = now,
            },
            new UsageTransaction
            {
                Id = Guid.NewGuid(), WorkspaceId = member.PersonalWorkspace.Id, UserId = member.User.Id,
                GenerationJobId = jobs[4].Id, RequestId = $"synthetic-test-not-dispatched-ledger:{Guid.NewGuid():N}",
                Feature = UsageFeature.Music, Provider = "synthetic-fixture", Model = "synthetic-fixture",
                Status = UsageTransactionStatus.Failed, IsBillable = false, Currency = UsageCurrencies.Usd, CreatedAt = now,
            },
            new UsageTransaction
            {
                Id = Guid.NewGuid(), WorkspaceId = member.PersonalWorkspace.Id, UserId = member.User.Id,
                GenerationJobId = jobs[1].Id, RequestId = $"synthetic-test-pending-music-ledger:{Guid.NewGuid():N}",
                Feature = UsageFeature.Music, Provider = "synthetic-fixture", Model = "synthetic-fixture",
                Status = UsageTransactionStatus.Pending, ProviderCostUsd = 0m, ProviderCostKnown = false,
                CostBasis = UsageCostBasis.Unknown, IsBillable = true, Currency = UsageCurrencies.Usd, CreatedAt = now,
            },
            new UsageTransaction
            {
                Id = Guid.NewGuid(), WorkspaceId = member.PersonalWorkspace.Id, UserId = member.User.Id,
                RequestId = $"synthetic-test-unlinked-music-ledger:{Guid.NewGuid():N}",
                Feature = UsageFeature.Music, Provider = "synthetic-fixture", Model = "synthetic-fixture",
                Status = UsageTransactionStatus.Failed, Currency = UsageCurrencies.Usd, CreatedAt = now,
            });
        await db.SaveChangesAsync();
        return new SyntheticAccountingFixture(attempts[0].Id, attempts[4].Id, attempts[1].Id, jobs[1].Id);
    }

    private static GenerationProviderAttempt MakeAttempt(
        GenerationJob job,
        int attemptNumber,
        GenerationProviderAttemptStatus status,
        decimal? estimate = null,
        bool estimateKnown = false) => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = job.Id,
        JobConcurrencyToken = job.ConcurrencyToken,
        IdempotencyKey = $"synthetic-test-attempt:{Guid.NewGuid():N}",
        Capability = GenerationJobTypes.MusicGenerate,
        AttemptNumber = attemptNumber,
        Provider = "synthetic-fixture",
        Model = "synthetic-fixture",
        Status = status,
        ResultClassification = status.ToString(),
        EstimatedProviderCostUsd = estimate,
        EstimatedProviderCostKnown = estimateKnown,
        Currency = UsageCurrencies.Usd,
        FinalizationKey = $"synthetic-test-finalization:{Guid.NewGuid():N}",
        StartedAt = DateTime.UtcNow,
        CompletedAt = status == GenerationProviderAttemptStatus.Started ? null : DateTime.UtcNow,
    };

    private sealed record SyntheticAccountingFixture(
        Guid SettledAttemptId,
        Guid NotDispatchedAttemptId,
        Guid PendingAttemptId,
        Guid UnresolvedJobId);
}

internal static class AuditJsonElementExtensions
{
    public static decimal? GetDecimalOrNull(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Null ? null : element.GetDecimal();
}
