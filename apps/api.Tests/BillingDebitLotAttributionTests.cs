using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Billing;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Issue #330 billing-ledger behavior under the later owner-approved allocation
/// and expiry policy. New debits spend included credits, then administrative
/// courtesy credits, then purchased credits; FEFO applies within each category,
/// with perpetual entitlements last. A debit spanning entitlements has signed
/// allocation rows while its unique usage debit remains one ledger entry.
/// Existing unknown historical movements remain unchanged and unallocated.
/// Undelivered-job refunds restore valid lots and use non-expiring replacements
/// for expired portions, without broad historical backfill.
/// Provider-free: every fixture lives in a throwaway in-memory SQLite
/// database, no provider, payment gateway, customer balance or production
/// database is contacted, and the shipped customer-charging-disabled default
/// is asserted to write nothing.
/// </summary>
public sealed class BillingDebitLotAttributionTests
{
    [Fact]
    public async Task Sqlite_debit_with_a_single_covering_lot_is_attributed_at_write()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 100);

        var usage = await scenario.AddCompletedUsageAsync("attribution:usage:1");
        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 40, "attribution:debit:1", "Synthetic single-lot usage");

        Assert.NotNull(debit);
        Assert.True(debit!.Created);
        Assert.Equal(-40L, debit.Entry.Amount);
        // Unambiguous coverage: the debit must be bound to the lot it consumed.
        Assert.Equal(scenario.FirstLotId, debit.Entry.CreditEntitlementId);

        var account = await scenario.GetAccountAsync();
        Assert.Equal(60L, account.Credits.IncludedRemaining);
        Assert.Equal(60L, account.Credits.TotalRemaining);
    }

    [Fact]
    public async Task Sqlite_full_consumed_expired_lot_leaves_next_grant_available_in_projection_and_admission()
    {
        // The literal #330 example: +100, its -100 debit, normal expiry, fresh +100.
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 100);

        var oldUsage = await scenario.AddCompletedUsageAsync("attribution:usage:old");
        var oldDebit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, oldUsage.Id, 100, "attribution:debit:old", "Synthetic old-period usage");
        Assert.NotNull(oldDebit);
        Assert.Equal(scenario.FirstLotId, oldDebit!.Entry.CreditEntitlementId);

        await scenario.ExpireFirstLotAsync();
        await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 100,
            "attribution:grant:fresh", "Synthetic fresh-period grant", expiresAt: DateTime.UtcNow.AddDays(30));

        // Projection: the expired lot (grant and its attributed debit) leaves the
        // balance entirely; the fresh grant is fully available.
        var account = await scenario.GetAccountAsync();
        Assert.Equal(100L, account.Credits.IncludedRemaining);
        Assert.Equal(100L, account.Credits.TotalRemaining);

        // Admission must agree: 30 fits the fresh grant, a further 71 does not.
        var newUsage = await scenario.AddCompletedUsageAsync("attribution:usage:new");
        var newDebit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, newUsage.Id, 30, "attribution:debit:new", "Synthetic new-period usage");
        Assert.NotNull(newDebit);
        Assert.True(newDebit!.Created);

        var overflowUsage = await scenario.AddCompletedUsageAsync("attribution:usage:overflow");
        var overflow = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scenario.ChargingEnabled.RecordUsageDebitAsync(
                scenario.WorkspaceId, overflowUsage.Id, 71, "attribution:debit:overflow", "Synthetic overdraw attempt"));
        Assert.Contains("does not have enough credits", overflow.Message, StringComparison.Ordinal);

        account = await scenario.GetAccountAsync();
        Assert.Equal(70L, account.Credits.TotalRemaining);
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());
    }

    [Fact]
    public async Task Sqlite_partial_expired_lot_debit_does_not_reduce_later_grant()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 100);

        var oldUsage = await scenario.AddCompletedUsageAsync("partial:usage:old");
        var oldDebit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, oldUsage.Id, 25, "partial:debit:old", "Synthetic partial old-period usage");
        Assert.NotNull(oldDebit);
        Assert.Equal(scenario.FirstLotId, oldDebit!.Entry.CreditEntitlementId);

        await scenario.ExpireFirstLotAsync();
        await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 50,
            "partial:grant:fresh", "Synthetic fresh-period grant", expiresAt: DateTime.UtcNow.AddDays(30));

        // The old -25 belonged to the expired lot and must not block a 30-credit
        // debit against the fresh 50-credit grant (the recorded #330 rejection).
        var newUsage = await scenario.AddCompletedUsageAsync("partial:usage:new");
        var newDebit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, newUsage.Id, 30, "partial:debit:new", "Synthetic new-period usage");
        Assert.NotNull(newDebit);
        Assert.True(newDebit!.Created);

        var account = await scenario.GetAccountAsync();
        Assert.Equal(20L, account.Credits.IncludedRemaining);
        Assert.Equal(20L, account.Credits.TotalRemaining);
    }

    [Fact]
    public async Task Sqlite_split_debit_follows_included_first_and_preserves_per_lot_allocations()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        var included = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 40,
            "split:grant:included", "Synthetic expiring lot", expiresAt: DateTime.UtcNow.AddDays(5));
        var purchased = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.Purchased, 40,
            "split:grant:purchased", "Synthetic later-expiring lot", expiresAt: DateTime.UtcNow.AddDays(30));

        var usage = await scenario.AddCompletedUsageAsync("split:usage");
        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 60, "split:debit", "Synthetic cross-lot usage");

        Assert.NotNull(debit);
        Assert.True(debit!.Created);
        Assert.Null(debit.Entry.CreditEntitlementId);
        var allocations = await scenario.AllocationsForEntryAsync(debit.Entry.Id);
        Assert.Equal(2, allocations.Count);
        Assert.Equal(-60L, allocations.Sum(item => item.Amount));
        Assert.Equal(-40L, allocations.Single(item => item.CreditEntitlementId == included.Entry.CreditEntitlementId).Amount);
        Assert.Equal(-20L, allocations.Single(item => item.CreditEntitlementId == purchased.Entry.CreditEntitlementId).Amount);

        var replay = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 60, "split:debit", "Synthetic cross-lot usage");
        Assert.NotNull(replay);
        Assert.False(replay!.Created);
        Assert.Equal(debit.Entry.Id, replay.Entry.Id);
        Assert.Equal(2, (await scenario.AllocationsForEntryAsync(debit.Entry.Id)).Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 60, "split:debit:second-key", "Synthetic cross-lot usage"));

        var account = await scenario.GetAccountAsync();
        Assert.Equal(20L, account.Credits.TotalRemaining);
        Assert.Equal(0L, account.Credits.IncludedRemaining);
        Assert.Equal(20L, account.Credits.PurchasedRemaining);

        // Admission agrees with the allocated spendable total: one more credit does not fit.
        var nextUsage = await scenario.AddCompletedUsageAsync("split:usage:next");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scenario.ChargingEnabled.RecordUsageDebitAsync(
                scenario.WorkspaceId, nextUsage.Id, 21, "split:debit:next", "Synthetic overdraw attempt"));
    }

    [Fact]
    public async Task Sqlite_included_credits_precede_purchased_when_either_lot_could_cover_the_debit()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        var included = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 100,
            "ambiguous:grant:included", "Synthetic included lot", expiresAt: DateTime.UtcNow.AddDays(30));
        await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.Purchased, 100,
            "ambiguous:grant:purchased", "Synthetic purchased lot", expiresAt: DateTime.UtcNow.AddDays(60));

        var usage = await scenario.AddCompletedUsageAsync("ambiguous:usage");
        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 50, "ambiguous:debit", "Synthetic ambiguous usage");

        Assert.NotNull(debit);
        Assert.Equal(included.Entry.CreditEntitlementId, debit!.Entry.CreditEntitlementId);
        Assert.Empty(await scenario.AllocationsForEntryAsync(debit.Entry.Id));

        var account = await scenario.GetAccountAsync();
        Assert.Equal(150L, account.Credits.TotalRemaining);
        Assert.Equal(50L, account.Credits.IncludedRemaining);
        Assert.Equal(100L, account.Credits.PurchasedRemaining);
    }

    [Fact]
    public async Task Sqlite_thirty_included_plus_ten_purchased_debit_records_exact_signed_split()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        var included = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 30,
            "split-30-10:included", "Synthetic included credits", expiresAt: DateTime.UtcNow.AddDays(5));
        var purchased = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.Purchased, 100,
            "split-30-10:purchased", "Synthetic purchased credits", expiresAt: DateTime.UtcNow.AddDays(30));
        var usage = await scenario.AddCompletedUsageAsync("split-30-10:usage");

        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 40, "split-30-10:debit", "Synthetic cross-category usage");

        Assert.NotNull(debit);
        Assert.Null(debit!.Entry.CreditEntitlementId);
        var allocations = await scenario.AllocationsForEntryAsync(debit.Entry.Id);
        Assert.Equal(-40L, allocations.Sum(item => item.Amount));
        Assert.Equal(-30L, allocations.Single(item => item.CreditEntitlementId == included.Entry.CreditEntitlementId).Amount);
        Assert.Equal(-10L, allocations.Single(item => item.CreditEntitlementId == purchased.Entry.CreditEntitlementId).Amount);
        var account = await scenario.GetAccountAsync();
        Assert.Equal(0L, account.Credits.IncludedRemaining);
        Assert.Equal(90L, account.Credits.PurchasedRemaining);
        Assert.Equal(90L, account.Credits.TotalRemaining);
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());
    }

    [Fact]
    public async Task Sqlite_fefo_is_applied_within_category_and_perpetual_lots_are_last()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        var shortExpiry = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 20,
            "fefo:included:soon", "Synthetic soon-expiring included credits", expiresAt: DateTime.UtcNow.AddDays(1));
        var longExpiry = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 50,
            "fefo:included:later", "Synthetic later-expiring included credits", expiresAt: DateTime.UtcNow.AddDays(30));
        var perpetual = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 100,
            "fefo:included:perpetual", "Synthetic perpetual included credits");
        var usage = await scenario.AddCompletedUsageAsync("fefo:usage");

        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 80, "fefo:debit", "Synthetic FEFO usage");

        Assert.NotNull(debit);
        var allocations = await scenario.AllocationsForEntryAsync(debit!.Entry.Id);
        Assert.Equal(-80L, allocations.Sum(item => item.Amount));
        Assert.Equal(-20L, allocations.Single(item => item.CreditEntitlementId == shortExpiry.Entry.CreditEntitlementId).Amount);
        Assert.Equal(-50L, allocations.Single(item => item.CreditEntitlementId == longExpiry.Entry.CreditEntitlementId).Amount);
        Assert.Equal(-10L, allocations.Single(item => item.CreditEntitlementId == perpetual.Entry.CreditEntitlementId).Amount);
        Assert.Equal(90L, (await scenario.GetAccountAsync()).Credits.TotalRemaining);
    }

    [Fact]
    public async Task Sqlite_equal_expiry_and_issue_time_use_entitlement_id_as_stable_tie_breaker()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        var expiresAt = DateTime.UtcNow.AddDays(20);
        var first = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 40,
            "tie:first", "Synthetic tied-expiry lot A", expiresAt: expiresAt);
        var second = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 40,
            "tie:second", "Synthetic tied-expiry lot B", expiresAt: expiresAt);
        var firstEntitlementId = first.Entry.CreditEntitlementId!.Value;
        var secondEntitlementId = second.Entry.CreditEntitlementId!.Value;
        var sameIssueTime = DateTime.UtcNow.AddDays(-1);
        await scenario.SetEntitlementGrantedAtAsync(firstEntitlementId, sameIssueTime);
        await scenario.SetEntitlementGrantedAtAsync(secondEntitlementId, sameIssueTime);
        var firstId = firstEntitlementId.CompareTo(secondEntitlementId) <= 0 ? firstEntitlementId : secondEntitlementId;
        var usage = await scenario.AddCompletedUsageAsync("tie:usage");

        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 60, "tie:debit", "Synthetic tied-order usage");

        Assert.NotNull(debit);
        var allocations = await scenario.AllocationsForEntryAsync(debit!.Entry.Id);
        Assert.Equal(-40L, allocations.Single(item => item.CreditEntitlementId == firstId).Amount);
        Assert.Equal(-60L, allocations.Sum(item => item.Amount));
    }

    [Fact]
    public async Task Sqlite_administrative_courtesy_is_spent_after_included_and_before_purchased()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        var included = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 10,
            "courtesy:included", "Synthetic included credits", expiresAt: DateTime.UtcNow.AddDays(5));
        var courtesy = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.AdministrativeCorrection, 20,
            "courtesy:admin", "Synthetic administrative courtesy credits", expiresAt: DateTime.UtcNow.AddDays(10));
        await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.Purchased, 30,
            "courtesy:purchased", "Synthetic purchased credits", expiresAt: DateTime.UtcNow.AddDays(30));
        var usage = await scenario.AddCompletedUsageAsync("courtesy:usage");

        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 25, "courtesy:debit", "Synthetic courtesy-priority usage");

        Assert.NotNull(debit);
        var allocations = await scenario.AllocationsForEntryAsync(debit!.Entry.Id);
        Assert.Equal(-25L, allocations.Sum(item => item.Amount));
        Assert.Equal(-10L, allocations.Single(item => item.CreditEntitlementId == included.Entry.CreditEntitlementId).Amount);
        Assert.Equal(-15L, allocations.Single(item => item.CreditEntitlementId == courtesy.Entry.CreditEntitlementId).Amount);
        var account = await scenario.GetAccountAsync();
        Assert.Equal(0L, account.Credits.IncludedRemaining);
        Assert.Equal(5L, account.Credits.AdjustmentBalance);
        Assert.Equal(30L, account.Credits.PurchasedRemaining);
        Assert.Equal(35L, account.Credits.TotalRemaining);
    }

    [Fact]
    public async Task Sqlite_reversal_of_purchased_debit_restores_the_purchased_entitlement_classification()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        var purchased = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.Purchased, 50,
            "purchased-reversal:grant", "Synthetic purchased-credit grant", expiresAt: DateTime.UtcNow.AddDays(30));
        var usage = await scenario.AddCompletedUsageAsync("purchased-reversal:usage");
        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 20, "purchased-reversal:debit", "Synthetic purchased-credit usage");
        Assert.NotNull(debit);

        var reversal = await scenario.ChargingEnabled.ReverseAsync(
            scenario.WorkspaceId, debit!.Entry.Id, "purchased-reversal:correction", "Synthetic purchased-credit correction");

        Assert.Equal(20L, reversal.Entry.Amount);
        Assert.Equal(purchased.Entry.CreditEntitlementId, reversal.Entry.CreditEntitlementId);
        Assert.Empty(await scenario.AllocationsForEntryAsync(reversal.Entry.Id));
        var account = await scenario.GetAccountAsync();
        Assert.Equal(50L, account.Credits.PurchasedRemaining);
        Assert.Equal(50L, account.Credits.TotalRemaining);
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());
    }

    [Fact]
    public async Task Sqlite_undelivered_refund_replaces_expired_allocations_once_and_returns_valid_parts_to_original_lots()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        var expiringIncluded = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 30,
            "undelivered:included", "Synthetic expiring included credits", expiresAt: DateTime.UtcNow.AddDays(1));
        var validPurchased = await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.Purchased, 10,
            "undelivered:purchased", "Synthetic still-valid purchased credits", expiresAt: DateTime.UtcNow.AddDays(30));
        var usage = await scenario.AddCompletedUsageAsync("undelivered:usage");
        await scenario.AttachGenerationJobAsync(usage.Id, GenerationJobStatus.Failed);
        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 40, "undelivered:debit", "Synthetic undelivered job usage");
        Assert.NotNull(debit);
        await scenario.SetEntitlementExpiryAsync(expiringIncluded.Entry.CreditEntitlementId!.Value, DateTime.UtcNow.AddMinutes(-1));
        var rowsBefore = await scenario.CaptureLedgerRowsAsync();

        var refund = await scenario.ChargingEnabled.RefundUndeliveredUsageAsync(
            scenario.WorkspaceId, debit!.Entry.Id, "undelivered:refund", "Synthetic confirmed undelivered job refund");

        Assert.True(refund.Created);
        Assert.Equal(CreditLedgerEntryType.Refund, refund.Entry.Type);
        Assert.Equal(debit.Entry.Id, refund.Entry.ReversesEntryId);
        Assert.Equal(40L, refund.Entry.Amount);
        var allocations = await scenario.AllocationsForEntryAsync(refund.Entry.Id);
        Assert.Equal(40L, allocations.Sum(item => item.Amount));
        var includedReplacement = allocations.Single(item => item.CreditEntitlementId != validPurchased.Entry.CreditEntitlementId);
        var replacementEntitlement = await scenario.EntitlementAsync(includedReplacement.CreditEntitlementId);
        Assert.Equal(30L, includedReplacement.Amount);
        Assert.Equal(CreditEntitlementType.IncludedMonthly, replacementEntitlement.Type);
        Assert.Null(replacementEntitlement.ExpiresAt);
        Assert.Equal(10L, allocations.Single(item => item.CreditEntitlementId == validPurchased.Entry.CreditEntitlementId).Amount);

        var replay = await scenario.ChargingEnabled.RefundUndeliveredUsageAsync(
            scenario.WorkspaceId, debit.Entry.Id, "undelivered:refund", "Synthetic confirmed undelivered job refund");
        Assert.False(replay.Created);
        Assert.Equal(refund.Entry.Id, replay.Entry.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ChargingEnabled.RefundUndeliveredUsageAsync(
            scenario.WorkspaceId, debit.Entry.Id, "undelivered:refund:second-key", "Synthetic confirmed undelivered job refund"));

        var rowsAfter = await scenario.CaptureLedgerRowsAsync();
        var byId = rowsAfter.ToDictionary(item => item.Id);
        foreach (var original in rowsBefore)
            Assert.Equal(original, byId[original.Id]);
        Assert.Equal(rowsBefore.Count + 1, rowsAfter.Count);
        var account = await scenario.GetAccountAsync();
        Assert.Equal(30L, account.Credits.IncludedRemaining);
        Assert.Equal(10L, account.Credits.PurchasedRemaining);
        Assert.Equal(40L, account.Credits.TotalRemaining);
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());
    }

    [Fact]
    public async Task Sqlite_undelivered_refund_rejects_a_successfully_delivered_generation_job()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 100);
        var usage = await scenario.AddCompletedUsageAsync("delivered-refund:usage");
        await scenario.AttachGenerationJobAsync(usage.Id, GenerationJobStatus.Succeeded);
        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 20, "delivered-refund:debit", "Synthetic delivered usage");
        Assert.NotNull(debit);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ChargingEnabled.RefundUndeliveredUsageAsync(
            scenario.WorkspaceId, debit!.Entry.Id, "delivered-refund:refund", "Synthetic attempted delivered-job refund"));

        Assert.Contains("failed state", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, await scenario.LedgerRowCountAsync());
        Assert.Empty(await scenario.AllocationsForEntryAsync(debit!.Entry.Id));
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());
    }

    [Fact]
    public async Task Sqlite_refund_of_expired_lot_debit_never_inflates_the_next_grant()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 100);

        var oldUsage = await scenario.AddCompletedUsageAsync("refund-ceiling:usage:old");
        var oldDebit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, oldUsage.Id, 100, "refund-ceiling:debit:old", "Synthetic old-period usage");
        Assert.NotNull(oldDebit);
        await scenario.ExpireFirstLotAsync();
        await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 100,
            "refund-ceiling:grant:fresh", "Synthetic fresh-period grant", expiresAt: DateTime.UtcNow.AddDays(30));

        var rowsBefore = await scenario.CaptureLedgerRowsAsync();
        var refund = await scenario.ChargingEnabled.RefundAsync(
            scenario.WorkspaceId, oldDebit!.Entry.Id, "refund-ceiling:refund", "Synthetic refund of expired-period debit");

        Assert.True(refund.Created);
        // Existing refund contract: the compensating row inherits the source lot,
        // so it lands on the expired lot and cannot mint spendable credits.
        Assert.Equal(scenario.FirstLotId, refund.Entry.CreditEntitlementId);

        // Same key replays; a second key must not compensate twice.
        var replay = await scenario.ChargingEnabled.RefundAsync(
            scenario.WorkspaceId, oldDebit!.Entry.Id, "refund-ceiling:refund", "Synthetic refund of expired-period debit");
        Assert.False(replay.Created);
        Assert.Equal(refund.Entry.Id, replay.Entry.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ChargingEnabled.RefundAsync(
            scenario.WorkspaceId, oldDebit!.Entry.Id, "refund-ceiling:refund:second-key", "Synthetic refund of expired-period debit"));

        var account = await scenario.GetAccountAsync();
        Assert.Equal(100L, account.Credits.TotalRemaining);

        // Admission agrees: 30 fits, 71 does not; availability is never 200.
        var fitUsage = await scenario.AddCompletedUsageAsync("refund-ceiling:usage:fit");
        var fit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, fitUsage.Id, 30, "refund-ceiling:debit:fit", "Synthetic post-refund usage");
        Assert.NotNull(fit);
        var overUsage = await scenario.AddCompletedUsageAsync("refund-ceiling:usage:over");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scenario.ChargingEnabled.RecordUsageDebitAsync(
                scenario.WorkspaceId, overUsage.Id, 71, "refund-ceiling:debit:over", "Synthetic post-refund overdraw"));

        // Append-only: no pre-existing row changed, exactly the refund and the
        // admitted debit were added, and no PaymentAttempt was created.
        var rowsAfter = await scenario.CaptureLedgerRowsAsync();
        var byId = rowsAfter.ToDictionary(item => item.Id);
        foreach (var original in rowsBefore)
            Assert.Equal(original, byId[original.Id]);
        Assert.Equal(rowsBefore.Count + 2, rowsAfter.Count);
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());
    }

    [Fact]
    public async Task Sqlite_attributed_debit_replay_is_idempotent_and_rejects_a_second_key_or_usage()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 100);

        var usage = await scenario.AddCompletedUsageAsync("replay:usage");
        var first = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 25, "replay:debit", "Synthetic replayed usage");
        Assert.NotNull(first);

        var replay = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 25, "replay:debit", "Synthetic replayed usage");
        Assert.NotNull(replay);
        Assert.False(replay!.Created);
        Assert.Equal(first!.Entry.Id, replay.Entry.Id);
        Assert.Equal(scenario.FirstLotId, replay.Entry.CreditEntitlementId);

        // A second idempotency key for the same usage transaction is rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 25, "replay:debit:second-key", "Synthetic replayed usage"));

        // The same key bound to a different usage transaction is rejected.
        var otherUsage = await scenario.AddCompletedUsageAsync("replay:usage:other");
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, otherUsage.Id, 25, "replay:debit", "Different movement, same key"));

        Assert.Equal(2, await scenario.LedgerRowCountAsync());
    }

    [Fact]
    public async Task Sqlite_unidentified_legacy_debit_remains_byte_for_byte_unallocated_after_new_activity()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 100,
            "legacy-preserve:grant", "Synthetic active included lot", expiresAt: DateTime.UtcNow.AddDays(30));
        var historical = await scenario.AddLegacyUnallocatedDebitAsync("legacy-preserve:old-usage", 13);
        var before = (await scenario.CaptureLedgerRowsAsync()).Single(item => item.Id == historical.Id);

        var usage = await scenario.AddCompletedUsageAsync("legacy-preserve:new-usage");
        var debit = await scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 70, "legacy-preserve:new-debit", "Synthetic new usage after unknown history");

        Assert.NotNull(debit);
        Assert.NotEqual(Guid.Empty, debit!.Entry.CreditEntitlementId);
        Assert.Empty(await scenario.AllocationsForEntryAsync(historical.Id));
        var after = (await scenario.CaptureLedgerRowsAsync()).Single(item => item.Id == historical.Id);
        Assert.Equal(before, after);
        Assert.Equal(-13L, (await scenario.EntryAsync(historical.Id)).Amount);

        var account = await scenario.GetAccountAsync();
        Assert.Equal(17L, account.Credits.TotalRemaining);
        Assert.Equal(17L, account.Credits.IncludedRemaining);
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());
    }

    [Fact]
    public async Task Sqlite_positive_unidentified_history_cannot_fund_a_debit_or_inflate_spendable_total()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 0);
        await scenario.ChargingEnabled.GrantAsync(
            scenario.WorkspaceId, CreditEntitlementType.IncludedMonthly, 5,
            "unknown-positive:grant", "Synthetic attributable included credits", expiresAt: DateTime.UtcNow.AddDays(30));
        var historical = await scenario.AddLegacyUnallocatedMovementAsync(
            "unknown-positive:refund", CreditLedgerEntryType.Refund, 10);
        var rowsBefore = await scenario.CaptureLedgerRowsAsync();
        var usage = await scenario.AddCompletedUsageAsync("unknown-positive:usage");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ChargingEnabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, usage.Id, 6, "unknown-positive:debit", "Synthetic attempted spend of unknown credits"));

        Assert.Contains("does not have enough credits", exception.Message, StringComparison.Ordinal);
        Assert.Equal(rowsBefore, await scenario.CaptureLedgerRowsAsync());
        Assert.Null((await scenario.EntryAsync(historical.Id)).CreditEntitlementId);
        Assert.Empty(await scenario.AllocationsForEntryAsync(historical.Id));
        var account = await scenario.GetAccountAsync();
        Assert.Equal(5L, account.Credits.IncludedRemaining);
        Assert.Equal(5L, account.Credits.TotalRemaining);
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());
    }

    [Fact]
    public async Task Sqlite_expired_lot_scenario_writes_nothing_while_customer_charging_is_disabled()
    {
        await using var scenario = await BillingScenario.CreateAsync(lotCredits: 100, chargingEnabledForFixture: false);

        var rowsBefore = await scenario.CaptureLedgerRowsAsync();
        var debit = await scenario.ChargingDisabled.RecordUsageDebitAsync(
            scenario.WorkspaceId, scenario.FixtureUsageId, 100, "disabled:debit", "Synthetic debit while charging is disabled");

        Assert.Null(debit);
        Assert.Equal(rowsBefore, await scenario.CaptureLedgerRowsAsync());
        Assert.Equal(0, await scenario.PaymentAttemptCountAsync());

        var account = await scenario.GetAccountAsync();
        Assert.Equal("disabled", account.PaymentStatus.Status);
        Assert.False(account.Actions.CheckoutAvailable);
        Assert.Contains("charging is intentionally disabled", account.Actions.DisabledReason, StringComparison.OrdinalIgnoreCase);
    }

    [DisposablePostgresFact]
    public async Task Postgres_concurrent_identical_split_debit_retries_create_one_entry_and_one_allocation_set()
    {
        await using var scenario = await PostgresBillingScenario.CreateAsync(includedCredits: 30, purchasedCredits: 100);
        var barrier = new BothWritesBarrierInterceptor(participants: 2);
        var options = scenario.ContextOptions(barrier);
        async Task<CreditMovementResult?> AttemptAsync()
        {
            await using var db = new TaslimDbContext(options);
            var ledger = new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));
            return await ledger.RecordUsageDebitAsync(scenario.WorkspaceId, scenario.FirstUsageId, 40,
                "pg-split-replay:debit", "Synthetic concurrent split replay");
        }

        var results = await Task.WhenAll(Task.Run(AttemptAsync), Task.Run(AttemptAsync));

        Assert.All(results, item => Assert.NotNull(item));
        Assert.Single(results, item => item?.Created == true);
        Assert.Equal(results[0]!.Entry.Id, results[1]!.Entry.Id);
        await using var verify = new TaslimDbContext(scenario.ContextOptions());
        var debit = await verify.CreditLedgerEntries.AsNoTracking()
            .SingleAsync(item => item.WorkspaceId == scenario.WorkspaceId && item.Type == CreditLedgerEntryType.Debit);
        var allocations = await verify.CreditLedgerAllocations.AsNoTracking()
            .Where(item => item.CreditLedgerEntryId == debit.Id).ToListAsync();
        Assert.Equal(2, allocations.Count);
        Assert.Equal(-40L, allocations.Sum(item => item.Amount));
        Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId));
        Assert.Equal(0, await verify.PaymentAttempts.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId));
    }

    [DisposablePostgresFact]
    public async Task Postgres_concurrent_distinct_usage_debits_cannot_overdraw_the_same_lot()
    {
        await using var scenario = await PostgresBillingScenario.CreateAsync(includedCredits: 40, purchasedCredits: 0);
        var otherUsageId = await scenario.AddCompletedUsageAsync("pg-compete:usage:other");
        var barrier = new BothWritesBarrierInterceptor(participants: 2);
        var options = scenario.ContextOptions(barrier);
        async Task<(CreditMovementResult? Result, Exception? Error)> AttemptAsync(Guid usageId, string key)
        {
            try
            {
                await using var db = new TaslimDbContext(options);
                var ledger = new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));
                return (await ledger.RecordUsageDebitAsync(scenario.WorkspaceId, usageId, 30, key,
                    "Synthetic competing charge"), null);
            }
            catch (Exception exception)
            {
                return (null, exception);
            }
        }

        var outcomes = await Task.WhenAll(
            Task.Run(() => AttemptAsync(scenario.FirstUsageId, "pg-compete:debit:first")),
            Task.Run(() => AttemptAsync(otherUsageId, "pg-compete:debit:second")));

        Assert.Single(outcomes, item => item.Error is null && item.Result?.Created == true);
        Assert.Single(outcomes, item => item.Error is not null);
        await using var verify = new TaslimDbContext(scenario.ContextOptions());
        var debits = await verify.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.WorkspaceId == scenario.WorkspaceId && item.Type == CreditLedgerEntryType.Debit)
            .ToListAsync();
        Assert.Single(debits);
        Assert.Equal(-30L, debits[0].Amount);
        Assert.Equal(10L, await verify.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.WorkspaceId == scenario.WorkspaceId && item.CreditEntitlementId == scenario.IncludedEntitlementId)
            .SumAsync(item => item.Amount));
        Assert.Equal(0, await verify.PaymentAttempts.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId));
    }

    [DisposablePostgresFact]
    public async Task Postgres_concurrent_same_key_refunds_create_one_compensating_entry()
    {
        await using var scenario = await PostgresBillingScenario.CreateAsync(includedCredits: 100, purchasedCredits: 0);
        var debit = await scenario.RecordDebitAsync(scenario.FirstUsageId, 40,
            "pg-refund:debit", "Synthetic refund source debit");
        var barrier = new BothWritesBarrierInterceptor(participants: 2);
        var options = scenario.ContextOptions(barrier);
        async Task<CreditMovementResult> AttemptAsync()
        {
            await using var db = new TaslimDbContext(options);
            var ledger = new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));
            return await ledger.RefundAsync(scenario.WorkspaceId, debit.Id,
                "pg-refund:refund", "Synthetic concurrent refund replay");
        }

        var results = await Task.WhenAll(Task.Run(AttemptAsync), Task.Run(AttemptAsync));

        Assert.Single(results, item => item.Created);
        Assert.Single(results, item => !item.Created);
        Assert.Equal(results[0].Entry.Id, results[1].Entry.Id);
        await using var verify = new TaslimDbContext(scenario.ContextOptions());
        Assert.Equal(1, await verify.CreditLedgerEntries.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId && item.Type == CreditLedgerEntryType.Refund));
        Assert.Equal(3, await verify.CreditLedgerEntries.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId));
        Assert.Equal(0, await verify.PaymentAttempts.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId));

        await using var secondKeyContext = new TaslimDbContext(scenario.ContextOptions());
        var secondKeyLedger = new CreditLedgerService(secondKeyContext, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => secondKeyLedger.RefundAsync(
            scenario.WorkspaceId, debit.Id, "pg-refund:refund:second-key", "Synthetic duplicate refund attempt"));
    }

    [DisposablePostgresFact]
    public async Task Postgres_concurrent_undelivered_refunds_replace_expired_split_credits_only_once()
    {
        await using var scenario = await PostgresBillingScenario.CreateAsync(includedCredits: 30, purchasedCredits: 10);
        var debit = await scenario.RecordDebitAsync(scenario.FirstUsageId, 40,
            "pg-undelivered:debit", "Split debit for a failed generation");
        Guid purchasedId;
        await using (var setup = new TaslimDbContext(scenario.ContextOptions()))
        {
            var now = DateTime.UtcNow;
            var job = new GenerationJob
            {
                Id = Guid.NewGuid(),
                WorkspaceId = scenario.WorkspaceId,
                CreatedByUserId = scenario.UserId,
                JobType = "synthetic-billing-refund-test",
                Status = GenerationJobStatus.Failed,
                Title = "Failed generation for concurrent refund",
                InputJson = "{}",
                CreatedAt = now,
                FailedAt = now,
            };
            setup.GenerationJobs.Add(job);
            var usage = await setup.UsageTransactions.SingleAsync(item => item.Id == scenario.FirstUsageId);
            usage.GenerationJobId = job.Id;
            var included = await setup.CreditEntitlements.SingleAsync(item => item.Id == scenario.IncludedEntitlementId);
            included.ExpiresAt = now.AddMinutes(-1);
            purchasedId = await setup.CreditEntitlements.Where(item =>
                item.WorkspaceId == scenario.WorkspaceId && item.Type == CreditEntitlementType.Purchased)
                .Select(item => item.Id).SingleAsync();
            await setup.SaveChangesAsync();
        }

        var options = scenario.ContextOptions(new BothWritesBarrierInterceptor(participants: 2));
        async Task<CreditMovementResult> AttemptAsync()
        {
            await using var db = new TaslimDbContext(options);
            var ledger = new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));
            return await ledger.RefundUndeliveredUsageAsync(scenario.WorkspaceId, debit.Id,
                "pg-undelivered:refund", "Confirmed failed generation");
        }

        var results = await Task.WhenAll(AttemptAsync(), AttemptAsync());
        Assert.Single(results, result => result.Created);
        Assert.Equal(results[0].Entry.Id, results[1].Entry.Id);

        await using var verify = new TaslimDbContext(scenario.ContextOptions());
        var refund = await verify.CreditLedgerEntries.SingleAsync(entry => entry.ReversesEntryId == debit.Id);
        Assert.Equal(results[0].Entry.Id, refund.Id);
        Assert.Equal(CreditLedgerEntryType.Refund, refund.Type);
        Assert.Equal(40L, refund.Amount);
        var replacement = await verify.CreditEntitlements.SingleAsync(item =>
            item.WorkspaceId == scenario.WorkspaceId && item.Id != scenario.IncludedEntitlementId && item.Id != purchasedId);
        Assert.Equal(CreditEntitlementType.IncludedMonthly, replacement.Type);
        Assert.Equal(30L, replacement.GrantedCredits);
        Assert.Null(replacement.ExpiresAt);
        var parts = await verify.CreditLedgerAllocations.Where(item => item.CreditLedgerEntryId == refund.Id)
            .ToDictionaryAsync(item => item.CreditEntitlementId, item => item.Amount);
        Assert.Equal(2, parts.Count);
        Assert.Equal(30L, parts[replacement.Id]);
        Assert.Equal(10L, parts[purchasedId]);
        Assert.Equal(0, await verify.PaymentAttempts.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId));
    }

    [DisposablePostgresFact]
    public async Task Postgres_usage_debit_refuses_a_weaker_ambient_transaction()
    {
        await using var scenario = await PostgresBillingScenario.CreateAsync(includedCredits: 100, purchasedCredits: 0);
        await using var db = new TaslimDbContext(scenario.ContextOptions());
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var ledger = new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.RecordUsageDebitAsync(
            scenario.WorkspaceId, scenario.FirstUsageId, 20, "pg-weak-isolation:debit", "Synthetic weak-isolation attempt"));

        Assert.Contains("Serializable", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId));
        Assert.Equal(0, await db.PaymentAttempts.CountAsync(item => item.WorkspaceId == scenario.WorkspaceId));
    }

    [DisposablePostgresFact]
    public async Task Postgres_compensations_reject_weaker_caller_transactions_without_writing()
    {
        await using var scenario = await PostgresBillingScenario.CreateAsync(includedCredits: 100, purchasedCredits: 0);
        var debit = await scenario.RecordDebitAsync(scenario.FirstUsageId, 20, "ambient:debit", "Synthetic source");
        await using var db = new TaslimDbContext(scenario.ContextOptions());
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var ledger = new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));

        var reverse = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ledger.ReverseAsync(scenario.WorkspaceId, debit.Id, "ambient:reverse", "Synthetic reversal"));
        var refund = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ledger.RefundAsync(scenario.WorkspaceId, debit.Id, "ambient:refund", "Synthetic refund"));
        var undelivered = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ledger.RefundUndeliveredUsageAsync(scenario.WorkspaceId, debit.Id, "ambient:undelivered", "Synthetic failed job"));
        foreach (var rejection in new[] { reverse, refund, undelivered })
            Assert.Contains("Serializable", rejection.Message, StringComparison.Ordinal);

        Assert.Same(transaction, db.Database.CurrentTransaction);
        Assert.Empty(await db.CreditLedgerEntries.Where(entry => entry.ReversesEntryId == debit.Id).ToListAsync());
        Assert.Equal(2, await db.CreditLedgerEntries.CountAsync(entry => entry.WorkspaceId == scenario.WorkspaceId));
    }

    [DisposablePostgresFact]
    public async Task Postgres_allocation_migration_is_additive_and_preserves_unknown_ledger_rows()
    {
        const string previousMigration = "20261127200658_RecordProviderFinalizationOutcome";
        const string allocationMigration = "20261129155309_AddCreditLedgerSplitAllocations";
        var rawConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"billing_migration_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(rawConnectionString) { Pooling = false };
        await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = admin.CreateCommand();
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            var scopedBuilder = new NpgsqlConnectionStringBuilder(rawConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            };
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedBuilder.ConnectionString, postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", schema))
                .Options;
            await using var db = new TaslimDbContext(options);
            await db.Database.GetService<IMigrator>().MigrateAsync(previousMigration);
            Assert.Contains(previousMigration, await db.Database.GetAppliedMigrationsAsync());

            var now = DateTime.UtcNow;
            var workspace = new Workspace
            {
                Id = Guid.NewGuid(),
                Name = "Disposable migration compatibility workspace",
                Slug = $"billing-migration-{Guid.NewGuid():N}",
                Type = WorkspaceType.Personal,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync();
            var historical = new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                Type = CreditLedgerEntryType.Debit,
                Amount = -9,
                IdempotencyKey = $"legacy-migration:{Guid.NewGuid():N}",
                Reason = "Synthetic historical debit with unknown entitlement",
                CreatedAt = DateTime.UtcNow,
            };
            db.CreditLedgerEntries.Add(historical);
            await db.SaveChangesAsync();
            var beforeEntity = await db.CreditLedgerEntries.AsNoTracking().SingleAsync(item => item.Id == historical.Id);
            var before = ToLedgerRow(beforeEntity);

            await db.Database.MigrateAsync();
            db.ChangeTracker.Clear();
            var afterEntity = await db.CreditLedgerEntries.AsNoTracking().SingleAsync(item => item.Id == historical.Id);

            Assert.Equal(before, ToLedgerRow(afterEntity));
            Assert.Empty(await db.CreditLedgerAllocations.AsNoTracking()
                .Where(item => item.CreditLedgerEntryId == historical.Id).ToListAsync());
            Assert.Contains(allocationMigration, await db.Database.GetAppliedMigrationsAsync());
        }
        finally
        {
            await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static LedgerRow ToLedgerRow(CreditLedgerEntry item) => new(
        item.Id, item.WorkspaceId, item.CreditEntitlementId, item.UsageTransactionId, item.ReversesEntryId, item.Type,
        item.Amount, item.IdempotencyKey, item.Reason, item.ActorUserId, item.CreatedAt);

    /// <summary>
    /// Throwaway in-memory SQLite fixture: workspace, user, plan/subscription/period
    /// shell (no auto-provisioned grant), and optionally one synthetic active lot.
    /// </summary>
    private sealed class BillingScenario : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly TaslimDbContext _db;

        private BillingScenario(SqliteConnection connection, TaslimDbContext db, Workspace workspace, Guid firstLotId)
        {
            _connection = connection;
            _db = db;
            Workspace = workspace;
            FirstLotId = firstLotId;
            ChargingEnabled = new CreditLedgerService(db, NewOptions(enabled: true));
            ChargingDisabled = new CreditLedgerService(db, NewOptions(enabled: false));
        }

        public Workspace Workspace { get; }

        public Guid WorkspaceId => Workspace.Id;

        public Guid FirstLotId { get; }

        public Guid FixtureUsageId { get; private set; }

        public CreditLedgerService ChargingEnabled { get; }

        public CreditLedgerService ChargingDisabled { get; }

        public static async Task<BillingScenario> CreateAsync(int lotCredits = 0, bool chargingEnabledForFixture = true)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
            var db = new TaslimDbContext(options);
            await db.Database.EnsureCreatedAsync();

            var now = DateTime.UtcNow;
            var workspace = NewWorkspace();
            var user = NewUser();
            db.Workspaces.Add(workspace);
            db.Users.Add(user);
            await db.SaveChangesAsync();

            var plan = new Plan
            {
                Id = Guid.NewGuid(),
                Code = $"issue330-attribution-{Guid.NewGuid():N}",
                Name = "Issue 330 attribution fixture",
                MonthlyCreditAllowance = 1_000,
                Currency = "USD",
                IsActive = true,
                SortOrder = 99,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var subscription = new Subscription
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                PlanId = plan.Id,
                Status = SubscriptionStatus.Active,
                CurrentPeriodStart = now.Date,
                CurrentPeriodEnd = now.Date.AddMonths(1),
                NextRenewalAt = now.Date.AddMonths(1),
                CreatedAt = now,
                UpdatedAt = now,
            };
            var period = new BillingPeriod
            {
                Id = Guid.NewGuid(),
                SubscriptionId = subscription.Id,
                Status = BillingPeriodStatus.Open,
                StartsAt = now.Date,
                EndsAt = now.Date.AddMonths(1),
                IncludedCredits = plan.MonthlyCreditAllowance,
                CreatedAt = now,
            };
            db.Plans.Add(plan);
            db.Subscriptions.Add(subscription);
            db.BillingPeriods.Add(period);
            await db.SaveChangesAsync();

            var usage = NewCompletedUsage(workspace.Id, user.Id, "fixture:usage");
            db.UsageTransactions.Add(usage);
            await db.SaveChangesAsync();

            var ledger = new CreditLedgerService(db, NewOptions(enabled: chargingEnabledForFixture));
            var firstLotId = Guid.Empty;
            if (lotCredits > 0)
            {
                var grant = await ledger.GrantAsync(
                    workspace.Id, CreditEntitlementType.IncludedMonthly, lotCredits,
                    "fixture:grant:first-lot", "Synthetic first-period lot", expiresAt: now.AddDays(1));
                firstLotId = grant.Entry.CreditEntitlementId!.Value;
            }

            var scenario = new BillingScenario(connection, db, workspace, firstLotId);
            scenario.FixtureUsageId = usage.Id;
            return scenario;
        }

        public async Task ExpireFirstLotAsync()
        {
            var entitlement = await _db.CreditEntitlements.SingleAsync(item => item.Id == FirstLotId);
            entitlement.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await _db.SaveChangesAsync();
        }

        public async Task<UsageTransaction> AddCompletedUsageAsync(string requestId)
        {
            var usage = NewCompletedUsage(WorkspaceId, _db.Users.AsNoTracking().Select(item => item.Id).Single(), requestId);
            _db.UsageTransactions.Add(usage);
            await _db.SaveChangesAsync();
            return usage;
        }

        public async Task<GenerationJob> AttachGenerationJobAsync(Guid usageTransactionId, GenerationJobStatus status)
        {
            var usage = await _db.UsageTransactions.SingleAsync(item => item.Id == usageTransactionId);
            var now = DateTime.UtcNow;
            var job = new GenerationJob
            {
                Id = Guid.NewGuid(),
                WorkspaceId = WorkspaceId,
                CreatedByUserId = usage.UserId,
                JobType = "synthetic-billing-refund-test",
                Status = status,
                Title = "Synthetic billing refund job",
                InputJson = "{}",
                CreatedAt = now,
                CompletedAt = status == GenerationJobStatus.Succeeded ? now : null,
                FailedAt = status == GenerationJobStatus.Failed ? now : null,
            };
            usage.GenerationJobId = job.Id;
            _db.GenerationJobs.Add(job);
            await _db.SaveChangesAsync();
            return job;
        }

        public async Task<CreditLedgerEntry> AddLegacyUnallocatedDebitAsync(string requestId, long credits)
        {
            if (credits <= 0) throw new ArgumentOutOfRangeException(nameof(credits));
            var usage = await AddCompletedUsageAsync(requestId);
            var entry = new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                WorkspaceId = WorkspaceId,
                UsageTransactionId = usage.Id,
                Type = CreditLedgerEntryType.Debit,
                Amount = -credits,
                IdempotencyKey = $"legacy:{requestId}",
                Reason = "Synthetic pre-attribution debit; source grant unknown",
                CreatedAt = DateTime.UtcNow,
            };
            _db.CreditLedgerEntries.Add(entry);
            await _db.SaveChangesAsync();
            return entry;
        }

        public async Task<CreditLedgerEntry> AddLegacyUnallocatedMovementAsync(
            string idempotencyKey, CreditLedgerEntryType type, long amount)
        {
            if (amount == 0) throw new ArgumentOutOfRangeException(nameof(amount));
            var entry = new CreditLedgerEntry
            {
                Id = Guid.NewGuid(),
                WorkspaceId = WorkspaceId,
                Type = type,
                Amount = amount,
                IdempotencyKey = $"legacy:{idempotencyKey}",
                Reason = "Synthetic historical movement with unknown source entitlement",
                CreatedAt = DateTime.UtcNow,
            };
            _db.CreditLedgerEntries.Add(entry);
            await _db.SaveChangesAsync();
            return entry;
        }

        public async Task SetEntitlementExpiryAsync(Guid entitlementId, DateTime? expiresAt)
        {
            var entitlement = await _db.CreditEntitlements.SingleAsync(item => item.Id == entitlementId);
            entitlement.ExpiresAt = expiresAt;
            await _db.SaveChangesAsync();
        }

        public async Task SetEntitlementGrantedAtAsync(Guid entitlementId, DateTime grantedAt)
        {
            var entitlement = await _db.CreditEntitlements.SingleAsync(item => item.Id == entitlementId);
            entitlement.GrantedAt = grantedAt;
            await _db.SaveChangesAsync();
        }

        public Task<CreditEntitlement> EntitlementAsync(Guid entitlementId) =>
            _db.CreditEntitlements.AsNoTracking().SingleAsync(item => item.Id == entitlementId);

        public Task<List<CreditLedgerAllocation>> AllocationsForEntryAsync(Guid entryId) =>
            _db.CreditLedgerAllocations.AsNoTracking()
                .Where(item => item.CreditLedgerEntryId == entryId)
                .OrderBy(item => item.CreditEntitlementId)
                .ToListAsync();

        public Task<CreditLedgerEntry> EntryAsync(Guid entryId) =>
            _db.CreditLedgerEntries.AsNoTracking().SingleAsync(item => item.Id == entryId);

        public Task<BillingAccountDto> GetAccountAsync() =>
            new BillingAccountService(
                _db,
                new BillingProvisioningService(_db, NullLogger<BillingProvisioningService>.Instance),
                NewOptions(enabled: false)).GetAccountAsync(WorkspaceId);

        public Task<int> PaymentAttemptCountAsync() =>
            _db.PaymentAttempts.AsNoTracking().CountAsync(item => item.WorkspaceId == WorkspaceId);

        public Task<int> LedgerRowCountAsync() =>
            _db.CreditLedgerEntries.AsNoTracking().CountAsync(item => item.WorkspaceId == WorkspaceId);

        public async Task<List<LedgerRow>> CaptureLedgerRowsAsync()
        {
            var rows = await _db.CreditLedgerEntries.AsNoTracking()
                .Where(item => item.WorkspaceId == WorkspaceId)
                .OrderBy(item => item.CreatedAt)
                .ToListAsync();
            return rows.Select(item => new LedgerRow(
                item.Id, item.WorkspaceId, item.CreditEntitlementId, item.UsageTransactionId, item.ReversesEntryId, item.Type,
                item.Amount, item.IdempotencyKey, item.Reason, item.ActorUserId, item.CreatedAt)).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            await _db.DisposeAsync();
            _connection.Dispose();
        }

        private static IOptions<BillingOptions> NewOptions(bool enabled) =>
            Options.Create(new BillingOptions
            {
                CustomerChargingEnabled = enabled,
                Provider = "unconfigured",
            });

        private static Workspace NewWorkspace() => new()
        {
            Id = Guid.NewGuid(),
            Name = "Debit lot attribution workspace",
            Slug = $"debit-lot-attribution-{Guid.NewGuid():N}",
            Type = WorkspaceType.Personal,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        private static ApplicationUser NewUser() => new()
        {
            Id = Guid.NewGuid(),
            UserName = $"debit-lot-attribution-{Guid.NewGuid():N}@example.test",
            NormalizedUserName = $"DEBIT-LOT-ATTRIBUTION-{Guid.NewGuid():N}@EXAMPLE.TEST",
            Email = $"debit-lot-attribution-{Guid.NewGuid():N}@example.test",
            NormalizedEmail = $"DEBIT-LOT-ATTRIBUTION-{Guid.NewGuid():N}@EXAMPLE.TEST",
            DisplayName = "Debit Lot Attribution",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        private static UsageTransaction NewCompletedUsage(Guid workspaceId, Guid userId, string requestId) => new()
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UserId = userId,
            RequestId = requestId,
            Feature = UsageFeature.Generation,
            Provider = "synthetic",
            Model = "synthetic",
            Status = UsageTransactionStatus.Completed,
            IsBillable = true,
            CreatedAt = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// A disposable schema inside the CI-only taslim_tests database. No test uses
    /// application secrets, live billing credentials, or payment/provider APIs.
    /// </summary>
    private sealed class PostgresBillingScenario : IAsyncDisposable
    {
        private readonly string adminConnectionString;
        private readonly string scopedConnectionString;
        private readonly string schema;

        private PostgresBillingScenario(string adminConnectionString, string scopedConnectionString, string schema,
            Guid workspaceId, Guid userId)
        {
            this.adminConnectionString = adminConnectionString;
            this.scopedConnectionString = scopedConnectionString;
            this.schema = schema;
            WorkspaceId = workspaceId;
            UserId = userId;
        }

        public Guid WorkspaceId { get; }
        public Guid UserId { get; }
        public Guid IncludedEntitlementId { get; private set; }
        public Guid FirstUsageId { get; private set; }

        public static async Task<PostgresBillingScenario> CreateAsync(long includedCredits, long purchasedCredits)
        {
            var rawConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
                ?? throw new InvalidOperationException("The disposable PostgreSQL connection string is unavailable.");
            var schema = $"billing_race_{Guid.NewGuid():N}";
            var adminBuilder = new NpgsqlConnectionStringBuilder(rawConnectionString) { Pooling = false };
            await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE SCHEMA \"{schema}\"";
                await create.ExecuteNonQueryAsync();
            }

            var scopedBuilder = new NpgsqlConnectionStringBuilder(rawConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            };
            var scenario = new PostgresBillingScenario(
                adminBuilder.ConnectionString, scopedBuilder.ConnectionString, schema,
                Guid.NewGuid(), Guid.NewGuid());
            try
            {
                await scenario.InitializeAsync(includedCredits, purchasedCredits);
                return scenario;
            }
            catch
            {
                await scenario.DisposeAsync();
                throw;
            }
        }

        public DbContextOptions<TaslimDbContext> ContextOptions(params IInterceptor[] interceptors)
        {
            var builder = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scopedConnectionString);
            if (interceptors.Length > 0) builder.AddInterceptors(interceptors);
            return builder.Options;
        }

        public async Task<Guid> AddCompletedUsageAsync(string requestId)
        {
            var usage = NewCompletedUsage(WorkspaceId, UserId, requestId);
            await using var db = new TaslimDbContext(ContextOptions());
            db.UsageTransactions.Add(usage);
            await db.SaveChangesAsync();
            return usage.Id;
        }

        public async Task<CreditLedgerEntry> RecordDebitAsync(Guid usageId, long credits, string idempotencyKey, string reason)
        {
            await using var db = new TaslimDbContext(ContextOptions());
            var ledger = new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));
            var result = await ledger.RecordUsageDebitAsync(WorkspaceId, usageId, credits, idempotencyKey, reason)
                ?? throw new InvalidOperationException("The synthetic debit unexpectedly returned null.");
            return result.Entry;
        }

        private async Task InitializeAsync(long includedCredits, long purchasedCredits)
        {
            await using var db = new TaslimDbContext(ContextOptions());
            await db.Database.EnsureCreatedAsync();
            var now = DateTime.UtcNow;
            db.Workspaces.Add(new Workspace
            {
                Id = WorkspaceId,
                Name = "Disposable billing race workspace",
                Slug = $"billing-race-{Guid.NewGuid():N}",
                Type = WorkspaceType.Personal,
                CreatedAt = now,
                UpdatedAt = now,
            });
            db.Users.Add(new ApplicationUser
            {
                Id = UserId,
                UserName = $"billing-race-{Guid.NewGuid():N}@example.test",
                NormalizedUserName = $"BILLING-RACE-{Guid.NewGuid():N}@EXAMPLE.TEST",
                Email = $"billing-race-{Guid.NewGuid():N}@example.test",
                NormalizedEmail = $"BILLING-RACE-{Guid.NewGuid():N}@EXAMPLE.TEST",
                DisplayName = "Disposable Billing Race",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();

            var ledger = new CreditLedgerService(db, Options.Create(new BillingOptions { CustomerChargingEnabled = true }));
            if (includedCredits > 0)
                await ledger.GrantAsync(WorkspaceId, CreditEntitlementType.IncludedMonthly, includedCredits,
                    $"pg-seed:included:{Guid.NewGuid():N}", "Synthetic included grant", expiresAt: now.AddDays(30));
            if (purchasedCredits > 0)
                await ledger.GrantAsync(WorkspaceId, CreditEntitlementType.Purchased, purchasedCredits,
                    $"pg-seed:purchased:{Guid.NewGuid():N}", "Synthetic purchased grant", expiresAt: now.AddDays(60));

            var includedEntitlement = await db.CreditEntitlements.AsNoTracking()
                .SingleOrDefaultAsync(item => item.WorkspaceId == WorkspaceId && item.Type == CreditEntitlementType.IncludedMonthly);
            IncludedEntitlementId = includedEntitlement?.Id ?? Guid.Empty;
            var usage = NewCompletedUsage(WorkspaceId, UserId, $"pg-seed:usage:{Guid.NewGuid():N}");
            db.UsageTransactions.Add(usage);
            await db.SaveChangesAsync();
            FirstUsageId = usage.Id;
        }

        public async ValueTask DisposeAsync()
        {
            await using var admin = new NpgsqlConnection(adminConnectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }

        private static UsageTransaction NewCompletedUsage(Guid workspaceId, Guid userId, string requestId) => new()
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UserId = userId,
            RequestId = requestId,
            Feature = UsageFeature.Generation,
            Provider = "synthetic",
            Model = "synthetic",
            Status = UsageTransactionStatus.Completed,
            IsBillable = true,
            CreatedAt = DateTime.UtcNow,
        };
    }

    private sealed class BothWritesBarrierInterceptor(int participants) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource<bool> allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref arrivals) == participants)
                allArrived.TrySetResult(true);
            await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    private sealed record LedgerRow(
        Guid Id, Guid WorkspaceId, Guid? CreditEntitlementId, Guid? UsageTransactionId, Guid? ReversesEntryId,
        CreditLedgerEntryType Type, long Amount, string IdempotencyKey, string Reason,
        Guid? ActorUserId, DateTime CreatedAt);
}
