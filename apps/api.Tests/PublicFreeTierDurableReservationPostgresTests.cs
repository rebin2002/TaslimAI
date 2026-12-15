using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using NpgsqlTypes;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class PublicFreeTierDurableReservationPostgresTests
{
    [DisposablePostgresFact]
    public async Task Free_spend_migration_round_trips_when_empty_and_preserves_an_existing_reservation()
    {
        const string prior = "20261215194638_AddPhoneRegistration";
        const string current = "20261215200000_AddFreeSpendReservations";
        await using var store = await CreateIsolatedStoreAsync(migrated: true);
        await using var db = CreateMigrationDbContext(store.ScopedConnectionString);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(prior);
        Assert.DoesNotContain(current, await db.Database.GetAppliedMigrationsAsync());
        await migrator.MigrateAsync(current);
        Assert.Equal(0, await ReadReservationCountAsync(store));

        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        await SeedAsync(store, [new UserSeed(user, EmailConfirmed: false)], [new WorkspaceSeed(workspace)],
            [new MembershipSeed(user, workspace)]);
        db.SignupPhoneClaims.Add(new Registration.SignupPhoneClaim
            { UserId = user, PhoneHash = new string('c', 64), KeyId = new string('d', 64), VerifiedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var options = Options(userDaily: 1m, workspaceDaily: 1m, globalDaily: 1m);
        options.RequireVerifiedPhone = true;
        var bound = CreateLedger(store, options, Utc(2026, 11, 30, 12)).BindToPrincipal(Principal(user));
        var intent = ForgedRequest(user, workspace, "migration-reservation");
        Assert.Equal("PUBLIC_FREE_TIER_EMAIL_CONFIRMATION_REQUIRED",
            (await bound.TryReserveBeforeProviderCallAsync(intent)).Decision.Code);
        options.RequireConfirmedEmail = false;
        var hold = await bound.TryReserveBeforeProviderCallAsync(intent);
        Assert.True(hold.Reserved);
        Assert.False((await db.Users.AsNoTracking().SingleAsync(u => u.Id == user)).EmailConfirmed);

        var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(prior));
        Assert.Contains("Free spend ledger contains records", failure.MessageText);
        Assert.Contains(current, await db.Database.GetAppliedMigrationsAsync());
        Assert.Equal(user, await ReadReservationUserIdAsync(store, hold.ReservationId!.Value));
        Assert.True((await bound.ReleaseUndispatchedAsync(hold.ReservationId.Value, "release")).Applied);
        Assert.Equal(1, await ReadReservationCountAsync(store));
    }

    [DisposablePostgresFact]
    public async Task Required_phone_is_checked_against_the_signed_in_user_for_reservations_and_dispatch()
    {
        await using var store = await CreateIsolatedStoreAsync();
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        await SeedAsync(store, [new UserSeed(user)], [new WorkspaceSeed(workspace)], [new MembershipSeed(user, workspace)]);
        var options = Options(userDaily: 1m, workspaceDaily: 1m, globalDaily: 1m);
        var now = Utc(2026, 11, 30, 12);
        var ledger = CreateLedger(store, options, now).BindToPrincipal(Principal(user));
        var other = Guid.NewGuid();
        var intent = ForgedRequest(other, workspace, "old-hold");
        var hold = await ledger.TryReserveBeforeProviderCallAsync(intent);
        Assert.True(hold.Reserved);
        options.RequireVerifiedPhone = true;
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(store.ScopedConnectionString).Options);
        db.SignupPhoneClaims.Add(new Registration.SignupPhoneClaim
            { UserId = other, PhoneHash = new string('a', 64), KeyId = new string('f', 64), VerifiedAt = now.UtcDateTime });
        await db.SaveChangesAsync();
        var request = ForgedRequest(other, workspace, "new-hold");
        var rejected = await ledger.TryReserveBeforeProviderCallAsync(request);
        Assert.False(rejected.Reserved);
        Assert.Equal("PUBLIC_FREE_TIER_PHONE_REQUIRED", rejected.Decision.Code);
        var denied = await ledger.TryAuthorizeProviderDispatchAsync(hold.ReservationId!.Value, "dispatch");
        Assert.False(denied.DispatchAuthorized);
        Assert.Equal("PUBLIC_FREE_TIER_PHONE_REQUIRED", denied.Code);
        db.SignupPhoneClaims.Add(new Registration.SignupPhoneClaim
            { UserId = user, PhoneHash = new string('b', 64), KeyId = new string('f', 64), VerifiedAt = now.UtcDateTime });
        await db.SaveChangesAsync();
        Assert.True((await ledger.TryAuthorizeProviderDispatchAsync(hold.ReservationId.Value, "dispatch")).DispatchAuthorized);
        Assert.True((await ledger.TryReserveBeforeProviderCallAsync(request)).Reserved);
    }

    [DisposablePostgresFact]
    public async Task Eligibility_comes_from_the_authenticated_principal_and_locked_application_rows()
    {
        await using var store = await CreateIsolatedStoreAsync();
        var activeUser = Guid.NewGuid();
        var inactiveUser = Guid.NewGuid();
        var unconfirmedUser = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        var freeWorkspace = Guid.NewGuid();
        var archivedWorkspace = Guid.NewGuid();
        var paidWorkspace = Guid.NewGuid();
        var unsubscribedWorkspace = Guid.NewGuid();

        await SeedAsync(
            store,
            [
                new UserSeed(activeUser),
                new UserSeed(inactiveUser, IsActive: false),
                new UserSeed(unconfirmedUser, EmailConfirmed: false),
                new UserSeed(outsider),
            ],
            [
                new WorkspaceSeed(freeWorkspace),
                new WorkspaceSeed(archivedWorkspace, IsArchived: true),
                new WorkspaceSeed(paidWorkspace, PlanCode: "pro"),
                new WorkspaceSeed(unsubscribedWorkspace, PlanCode: null),
            ],
            [
                new MembershipSeed(activeUser, freeWorkspace),
                new MembershipSeed(activeUser, archivedWorkspace),
                new MembershipSeed(activeUser, paidWorkspace),
                new MembershipSeed(activeUser, unsubscribedWorkspace),
                new MembershipSeed(inactiveUser, freeWorkspace),
                new MembershipSeed(unconfirmedUser, freeWorkspace),
            ]);

        var now = Utc(2026, 11, 30, 12);
        var options = Options(userDaily: 1m, workspaceDaily: 1m, globalDaily: 1m);
        var request = ForgedRequest(Guid.NewGuid(), freeWorkspace, "principal-bound-success");
        var principal = Principal(activeUser);
        var bound = CreateLedger(store, options, now).BindToPrincipal(principal);

        var accepted = await bound.TryReserveBeforeProviderCallAsync(request);
        Assert.True(accepted.Reserved);
        Assert.Equal(PublicFreeTierReservationState.Reserved, accepted.State);
        Assert.Equal(activeUser, await ReadReservationUserIdAsync(store, accepted.ReservationId!.Value));

        var outsiderBound = CreateLedger(store, options, now).BindToPrincipal(Principal(outsider));
        var stolenDispatch = await outsiderBound.TryAuthorizeProviderDispatchAsync(accepted.ReservationId.Value, "outsider-dispatch");
        Assert.False(stolenDispatch.DispatchAuthorized);
        Assert.Equal("RESERVATION_NOT_FOUND", stolenDispatch.Code);
        var stolenOutcome = await outsiderBound.RecordProviderOutcomeAsync(
            accepted.ReservationId.Value,
            "outsider-outcome",
            PublicFreeTierProviderOutcome.Succeeded,
            actualCostKnown: true,
            actualProviderCostUsd: 0m);
        Assert.False(stolenOutcome.Applied);
        Assert.Equal("RESERVATION_NOT_FOUND", stolenOutcome.Code);
        var stolenRelease = await outsiderBound.ReleaseUndispatchedAsync(accepted.ReservationId.Value, "outsider-release");
        Assert.False(stolenRelease.Applied);
        Assert.Equal("RESERVATION_NOT_FOUND", stolenRelease.Code);

        var inactive = await CreateLedger(store, options, now)
            .BindToPrincipal(Principal(inactiveUser))
            .TryReserveBeforeProviderCallAsync(ForgedRequest(activeUser, freeWorkspace, "inactive"));
        Assert.Equal("PUBLIC_FREE_TIER_ACCOUNT_NOT_ELIGIBLE", inactive.Decision.Code);

        var unconfirmed = await CreateLedger(store, options, now)
            .BindToPrincipal(Principal(unconfirmedUser))
            .TryReserveBeforeProviderCallAsync(ForgedRequest(activeUser, freeWorkspace, "unconfirmed"));
        Assert.Equal("PUBLIC_FREE_TIER_EMAIL_CONFIRMATION_REQUIRED", unconfirmed.Decision.Code);

        var notMember = await CreateLedger(store, options, now)
            .BindToPrincipal(Principal(outsider))
            .TryReserveBeforeProviderCallAsync(ForgedRequest(activeUser, freeWorkspace, "not-a-member"));
        Assert.Equal("PUBLIC_FREE_TIER_WORKSPACE_ACCESS_DENIED", notMember.Decision.Code);

        var archived = await bound.TryReserveBeforeProviderCallAsync(
            ForgedRequest(activeUser, archivedWorkspace, "archived"));
        Assert.Equal("PUBLIC_FREE_TIER_WORKSPACE_ACCESS_DENIED", archived.Decision.Code);

        var paid = await bound.TryReserveBeforeProviderCallAsync(
            ForgedRequest(activeUser, paidWorkspace, "paid"));
        Assert.Equal("PUBLIC_FREE_TIER_PLAN_REQUIRED", paid.Decision.Code);

        var noSubscription = await bound.TryReserveBeforeProviderCallAsync(
            ForgedRequest(activeUser, unsubscribedWorkspace, "no-active-subscription"));
        Assert.Equal("PUBLIC_FREE_TIER_PLAN_REQUIRED", noSubscription.Decision.Code);

        var defaultDisabled = await CreateLedger(store, new PublicFreeTierPolicyOptions(), now)
            .BindToPrincipal(principal)
            .TryReserveBeforeProviderCallAsync(ForgedRequest(activeUser, freeWorkspace, "default-disabled"));
        Assert.Equal("PUBLIC_FREE_TIER_FIREWALL_DISABLED", defaultDisabled.Decision.Code);

        Assert.Equal(1, await ReadReservationCountAsync(store));
    }

    [DisposablePostgresFact]
    public async Task Durable_outcomes_are_idempotent_unknown_cost_blocks_and_release_only_releases_undispatched_holds()
    {
        await using var store = await CreateIsolatedStoreAsync();
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var releaseUser = Guid.NewGuid();
        var releaseWorkspace = Guid.NewGuid();
        await SeedAsync(
            store,
            [new UserSeed(user), new UserSeed(releaseUser)],
            [new WorkspaceSeed(workspace), new WorkspaceSeed(releaseWorkspace)],
            [new MembershipSeed(user, workspace), new MembershipSeed(releaseUser, releaseWorkspace)]);

        var options = Options(userDaily: 0.03m, workspaceDaily: 0.03m, globalDaily: 0.03m);
        var november = Utc(2026, 11, 30, 12);
        var bound = CreateLedger(store, options, november).BindToPrincipal(Principal(user));
        var intent = Intent(workspace, "durable-outcome", 0.02m);
        var request = bound.CreateAdmissionRequest(intent);

        var first = await bound.TryReserveBeforeProviderCallAsync(request);
        Assert.True(first.Reserved);
        var replay = await bound.TryReserveBeforeProviderCallAsync(request);
        Assert.False(replay.Reserved);
        Assert.True(replay.IsIdempotentReplay);
        Assert.Equal(first.ReservationId, replay.ReservationId);

        var conflictingRequest = await bound.TryReserveBeforeProviderCallAsync(request with { InputTokens = request.InputTokens + 1 });
        Assert.Equal("PUBLIC_FREE_TIER_IDEMPOTENCY_KEY_CONFLICT", conflictingRequest.Decision.Code);

        var dispatch = await bound.TryAuthorizeProviderDispatchAsync(first.ReservationId!.Value, "dispatch-once");
        Assert.True(dispatch.DispatchAuthorized);
        Assert.Equal(PublicFreeTierReservationState.Dispatched, dispatch.State);
        var dispatchReplay = await bound.TryAuthorizeProviderDispatchAsync(first.ReservationId.Value, "dispatch-once");
        Assert.False(dispatchReplay.DispatchAuthorized);
        Assert.True(dispatchReplay.IsIdempotentReplay);

        var unknown = await bound.RecordProviderOutcomeAsync(
            first.ReservationId.Value,
            "completion-unknown",
            PublicFreeTierProviderOutcome.Failed,
            actualCostKnown: false,
            actualProviderCostUsd: null);
        Assert.True(unknown.Applied);
        Assert.True(unknown.ReconciliationRequired);

        var unknownReplay = await bound.RecordProviderOutcomeAsync(
            first.ReservationId.Value,
            "completion-unknown",
            PublicFreeTierProviderOutcome.Failed,
            actualCostKnown: false,
            actualProviderCostUsd: null);
        Assert.True(unknownReplay.Applied);
        Assert.True(unknownReplay.IsIdempotentReplay);
        Assert.True(unknownReplay.ReconciliationRequired);

        var newAdmissionWhileUnknown = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "blocked-by-unknown", 0.001m)));
        Assert.Equal("PUBLIC_FREE_TIER_UNKNOWN_PROVIDER_EXPOSURE", newAdmissionWhileUnknown.Decision.Code);

        var repeatedUnknownUnderNewKey = await bound.RecordProviderOutcomeAsync(
            first.ReservationId.Value,
            "completion-still-unknown",
            PublicFreeTierProviderOutcome.Failed,
            actualCostKnown: false,
            actualProviderCostUsd: null);
        Assert.False(repeatedUnknownUnderNewKey.Applied);
        Assert.True(repeatedUnknownUnderNewKey.ReconciliationRequired);
        Assert.Equal("RECONCILIATION_REQUIRED", repeatedUnknownUnderNewKey.Code);

        var unverifiedKnownCost = await bound.RecordProviderOutcomeAsync(
            first.ReservationId.Value,
            "completion-unverified-known-cost",
            PublicFreeTierProviderOutcome.Failed,
            actualCostKnown: true,
            actualProviderCostUsd: 0.01m);
        Assert.False(unverifiedKnownCost.Applied);
        Assert.Equal("FINAL_PROVIDER_RECEIPT_REQUIRED", unverifiedKnownCost.Code);

        var finalReceipt = new PublicFreeTierFinalProviderReceipt(
            first.ReservationId.Value,
            "dispatch-once",
            "receipt-reconciled-010",
            "USD",
            0.01m,
            IsFinal: true);
        var reconciled = await bound.RecordFinalProviderReceiptAsync(
            first.ReservationId.Value,
            "dispatch-once",
            PublicFreeTierProviderOutcome.Failed,
            finalReceipt);
        Assert.True(reconciled.Applied);
        Assert.False(reconciled.ReconciliationRequired);

        var oldOutcomeReplayAfterReconciliation = await bound.RecordProviderOutcomeAsync(
            first.ReservationId.Value,
            "completion-unknown",
            PublicFreeTierProviderOutcome.Failed,
            actualCostKnown: false,
            actualProviderCostUsd: null);
        Assert.True(oldOutcomeReplayAfterReconciliation.Applied);
        Assert.True(oldOutcomeReplayAfterReconciliation.IsIdempotentReplay);
        Assert.False(oldOutcomeReplayAfterReconciliation.ReconciliationRequired);

        var reconciliationReplay = await bound.RecordFinalProviderReceiptAsync(
            first.ReservationId.Value,
            "dispatch-once",
            PublicFreeTierProviderOutcome.Failed,
            finalReceipt);
        Assert.True(reconciliationReplay.Applied);
        Assert.True(reconciliationReplay.IsIdempotentReplay);
        Assert.False(reconciliationReplay.ReconciliationRequired);

        await using (var constraintConnection = new NpgsqlConnection(store.ScopedConnectionString))
        {
            await constraintConnection.OpenAsync();
            await using var invalidReservationOutcome = new NpgsqlCommand(
                "UPDATE public_free_tier_reservations SET provider_outcome = NULL WHERE reservation_id = @reservation_id",
                constraintConnection);
            invalidReservationOutcome.Parameters.Add("reservation_id", NpgsqlDbType.Uuid).Value = first.ReservationId.Value;
            var reservationConstraint = await Assert.ThrowsAsync<PostgresException>(
                async () => await invalidReservationOutcome.ExecuteNonQueryAsync());
            Assert.Equal("ck_public_free_tier_reservation_outcome_state", reservationConstraint.ConstraintName);

            await using var invalidHistoryOutcome = new NpgsqlCommand(
                "UPDATE public_free_tier_reservation_outcomes SET provider_outcome = NULL WHERE reservation_id = @reservation_id AND idempotency_key = 'provider-receipt:receipt-reconciled-010'",
                constraintConnection);
            invalidHistoryOutcome.Parameters.Add("reservation_id", NpgsqlDbType.Uuid).Value = first.ReservationId.Value;
            var historyConstraint = await Assert.ThrowsAsync<PostgresException>(
                async () => await invalidHistoryOutcome.ExecuteNonQueryAsync());
            Assert.Equal("ck_public_free_tier_outcome_payload", historyConstraint.ConstraintName);
        }

        var outcomeKeyConflict = await bound.RecordFinalProviderReceiptAsync(
            first.ReservationId.Value,
            "dispatch-once",
            PublicFreeTierProviderOutcome.Failed,
            finalReceipt with { ActualProviderCostUsd = 0.011m });
        Assert.False(outcomeKeyConflict.Applied);
        Assert.Equal("COMPLETION_KEY_CONFLICT", outcomeKeyConflict.Code);

        var providerCalls = 0;
        var replayDispatch = await new PublicFreeTierProviderDispatchGate(bound).ExecuteAsync(
            request,
            "dispatch-once",
            "completion-reconciled",
            _ =>
            {
                Interlocked.Increment(ref providerCalls);
                return Task.FromResult(new PublicFreeTierProviderCallResult<string>(
                    "should-not-run",
                    PublicFreeTierProviderOutcome.Succeeded,
                    true,
                    0.01m));
            });
        Assert.False(replayDispatch.ProviderInvoked);
        Assert.Equal(0, providerCalls);

        // The final receipt replaces the $0.02 estimate with known $0.01 provider exposure.
        // A new $0.019 hold therefore fits below the $0.03 cap only if the final receipt is used.
        var afterSettlement = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "after-settlement", 0.019m)));
        Assert.True(afterSettlement.Reserved);

        var december = Utc(2026, 12, 1, 12);
        var releaseBound = CreateLedger(store, options, december).BindToPrincipal(Principal(releaseUser));
        var releaseRequest = releaseBound.CreateAdmissionRequest(Intent(releaseWorkspace, "release-hold", 0.02m));
        var releaseReservation = await releaseBound.TryReserveBeforeProviderCallAsync(releaseRequest);
        Assert.True(releaseReservation.Reserved);

        var released = await releaseBound.ReleaseUndispatchedAsync(releaseReservation.ReservationId!.Value, "release-key");
        Assert.True(released.Applied);
        Assert.Equal("RELEASED", released.Code);
        var releaseReplay = await releaseBound.ReleaseUndispatchedAsync(releaseReservation.ReservationId.Value, "release-key");
        Assert.True(releaseReplay.Applied);
        Assert.True(releaseReplay.IsIdempotentReplay);

        var releasedAdmissionReplay = await releaseBound.TryReserveBeforeProviderCallAsync(releaseRequest);
        Assert.False(releasedAdmissionReplay.Reserved);
        Assert.True(releasedAdmissionReplay.IsIdempotentReplay);
        Assert.Equal(PublicFreeTierReservationState.Released, releasedAdmissionReplay.State);
        var dispatchAfterRelease = await releaseBound.TryAuthorizeProviderDispatchAsync(releaseReservation.ReservationId.Value, "too-late");
        Assert.False(dispatchAfterRelease.DispatchAuthorized);
        Assert.Equal("RESERVATION_ALREADY_RELEASED", dispatchAfterRelease.Code);

        var afterRelease = await releaseBound.TryReserveBeforeProviderCallAsync(
            releaseBound.CreateAdmissionRequest(Intent(releaseWorkspace, "new-after-release", 0.025m)));
        Assert.True(afterRelease.Reserved);
        Assert.Equal(3, await ReadOutcomeCountAsync(store));
    }

    [DisposablePostgresFact]
    public async Task Matching_final_receipt_replaces_the_060_hold_with_040_and_refunds_do_not_erase_provider_spend()
    {
        await using var store = await CreateIsolatedStoreAsync();
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        await SeedAsync(store, [new UserSeed(user)], [new WorkspaceSeed(workspace)], [new MembershipSeed(user, workspace)]);

        var now = Utc(2026, 11, 30, 12);
        var options = Options(userDaily: 0.80m, workspaceDaily: 0.80m, globalDaily: 0.80m);
        var bound = CreateLedger(store, options, now).BindToPrincipal(Principal(user));
        var reservation = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "reserve-060", 0.60m)));
        Assert.True(reservation.Reserved);
        var reservationId = reservation.ReservationId!.Value;
        const string dispatchKey = "provider-dispatch-060";
        Assert.True((await bound.TryAuthorizeProviderDispatchAsync(reservationId, dispatchKey)).DispatchAuthorized);

        var receipt = new PublicFreeTierFinalProviderReceipt(
            reservationId,
            dispatchKey,
            "synthetic-receipt-040",
            "USD",
            0.40m,
            IsFinal: true);
        var settled = await bound.RecordFinalProviderReceiptAsync(
            reservationId,
            dispatchKey,
            PublicFreeTierProviderOutcome.Succeeded,
            receipt);
        Assert.True(settled.Applied);
        Assert.False(settled.ReconciliationRequired);
        Assert.Equal("SETTLED", settled.Code);

        var duplicate = await bound.RecordFinalProviderReceiptAsync(
            reservationId,
            dispatchKey,
            PublicFreeTierProviderOutcome.Succeeded,
            receipt);
        Assert.True(duplicate.Applied);
        Assert.True(duplicate.IsIdempotentReplay);
        Assert.False(duplicate.ReconciliationRequired);

        // A customer credit refund is separate from this provider-spend ledger. Even a full
        // customer reversal cannot lower the known provider receipt exposure.
        await RecordSyntheticCustomerRefundAsync(store, user, workspace, now.UtcDateTime, 0.40m);

        // The old $0.60 hold would have blocked this; the matching final receipt releases $0.20.
        var afterSettlement = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "admit-040-after-receipt", 0.40m)));
        Assert.True(afterSettlement.Reserved);
        var overLimit = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "admit-over-080-limit", 0.001m)));
        Assert.False(overLimit.Reserved);
        Assert.Equal("PUBLIC_FREE_TIER_USER_DAILY_SPEND_LIMIT", overLimit.Decision.Code);
    }

    [DisposablePostgresFact]
    public async Task Foreign_or_wrong_dispatch_receipts_keep_the_hold_until_an_explicit_final_zero_receipt()
    {
        await using var store = await CreateIsolatedStoreAsync();
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        await SeedAsync(store, [new UserSeed(user)], [new WorkspaceSeed(workspace)], [new MembershipSeed(user, workspace)]);

        var now = Utc(2026, 12, 1, 12);
        var options = Options(userDaily: 0.60m, workspaceDaily: 0.60m, globalDaily: 0.60m);
        var bound = CreateLedger(store, options, now).BindToPrincipal(Principal(user));
        var reservation = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "reserve-for-receipt-check", 0.60m)));
        Assert.True(reservation.Reserved);
        var reservationId = reservation.ReservationId!.Value;
        const string dispatchKey = "expected-dispatch-key";
        Assert.True((await bound.TryAuthorizeProviderDispatchAsync(reservationId, dispatchKey)).DispatchAuthorized);

        var foreignReceipt = new PublicFreeTierFinalProviderReceipt(
            Guid.NewGuid(),
            dispatchKey,
            "foreign-reservation-receipt",
            "USD",
            0m,
            IsFinal: true);
        var foreign = await bound.RecordFinalProviderReceiptAsync(
            reservationId,
            dispatchKey,
            PublicFreeTierProviderOutcome.Succeeded,
            foreignReceipt);
        Assert.True(foreign.Applied);
        Assert.True(foreign.ReconciliationRequired);

        var wrongDispatchReceipt = foreignReceipt with
        {
            ReservationId = reservationId,
            DispatchIdempotencyKey = "another-attempt",
            ReceiptId = "wrong-dispatch-receipt",
        };
        var wrongDispatch = await bound.RecordFinalProviderReceiptAsync(
            reservationId,
            dispatchKey,
            PublicFreeTierProviderOutcome.Succeeded,
            wrongDispatchReceipt);
        Assert.True(wrongDispatch.ReconciliationRequired);

        var blocked = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "blocked-until-zero-proven", 0.001m)));
        Assert.False(blocked.Reserved);
        Assert.Equal("PUBLIC_FREE_TIER_UNKNOWN_PROVIDER_EXPOSURE", blocked.Decision.Code);

        var zeroReceipt = new PublicFreeTierFinalProviderReceipt(
            reservationId,
            dispatchKey,
            "explicit-final-zero",
            "USD",
            0m,
            IsFinal: true);
        var zeroSettlement = await bound.RecordFinalProviderReceiptAsync(
            reservationId,
            dispatchKey,
            PublicFreeTierProviderOutcome.Succeeded,
            zeroReceipt);
        Assert.True(zeroSettlement.Applied);
        Assert.False(zeroSettlement.ReconciliationRequired);
        Assert.Equal("SETTLED", zeroSettlement.Code);

        var zeroReplay = await bound.RecordFinalProviderReceiptAsync(
            reservationId,
            dispatchKey,
            PublicFreeTierProviderOutcome.Succeeded,
            zeroReceipt);
        Assert.True(zeroReplay.IsIdempotentReplay);
        Assert.False(zeroReplay.ReconciliationRequired);

        var afterZero = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "admit-after-explicit-zero", 0.60m)));
        Assert.True(afterZero.Reserved);
    }

    [DisposablePostgresFact]
    public async Task Admission_waiting_behind_settlement_observes_the_settled_actual_exposure()
    {
        await using var store = await CreateIsolatedStoreAsync();
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        await SeedAsync(
            store,
            [new UserSeed(user)],
            [new WorkspaceSeed(workspace)],
            [new MembershipSeed(user, workspace)]);

        var options = Options(userDaily: 0.05m, workspaceDaily: 5m, globalDaily: 5m);
        var bound = CreateLedger(store, options, Utc(2026, 11, 30, 12)).BindToPrincipal(Principal(user));
        var initial = await bound.TryReserveBeforeProviderCallAsync(
            bound.CreateAdmissionRequest(Intent(workspace, "serialize-settlement", 0.02m)));
        Assert.True(initial.Reserved);
        Assert.True((await bound.TryAuthorizeProviderDispatchAsync(initial.ReservationId!.Value, "serialize-dispatch")).DispatchAuthorized);

        await using var blocker = new NpgsqlConnection(store.ScopedConnectionString);
        await blocker.OpenAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var ensureLockRow = new NpgsqlCommand(
            "INSERT INTO public_free_tier_budget_locks (lock_key) VALUES ('global') ON CONFLICT (lock_key) DO NOTHING",
            blocker,
            blockerTransaction))
            await ensureLockRow.ExecuteNonQueryAsync();
        await using (var holdGlobalLock = new NpgsqlCommand(
            "SELECT lock_key FROM public_free_tier_budget_locks WHERE lock_key = 'global' FOR UPDATE",
            blocker,
            blockerTransaction))
            Assert.Equal("global", await holdGlobalLock.ExecuteScalarAsync());

        var settlementConnection = new NpgsqlConnectionStringBuilder(store.ScopedConnectionString)
        {
            ApplicationName = "pf699-settlement-waiter",
        }.ConnectionString;
        var settlementDb = CreateDbContext(settlementConnection);
        store.Track(settlementDb);
        var settlementLedger = new NpgsqlPublicFreeTierSpendLedger(
            settlementDb,
            options,
            new FixedTimeProvider(Utc(2026, 11, 30, 12)))
            .BindToPrincipal(Principal(user));
        var settlementTask = settlementLedger.RecordFinalProviderReceiptAsync(
            initial.ReservationId.Value,
            "serialize-dispatch",
            PublicFreeTierProviderOutcome.Succeeded,
            new PublicFreeTierFinalProviderReceipt(
                initial.ReservationId.Value,
                "serialize-dispatch",
                "serialize-receipt-040",
                "USD",
                0.04m,
                IsFinal: true));
        await WaitForLockWaitAsync(store, "pf699-settlement-waiter");

        var admissionConnection = new NpgsqlConnectionStringBuilder(store.ScopedConnectionString)
        {
            ApplicationName = "pf699-admission-waiter",
        }.ConnectionString;
        var admissionDb = CreateDbContext(admissionConnection);
        store.Track(admissionDb);
        var admissionLedger = new NpgsqlPublicFreeTierSpendLedger(
            admissionDb,
            options,
            new FixedTimeProvider(Utc(2026, 11, 30, 12)))
            .BindToPrincipal(Principal(user));
        var admissionTask = admissionLedger.TryReserveBeforeProviderCallAsync(
            admissionLedger.CreateAdmissionRequest(Intent(workspace, "after-serialized-settlement", 0.02m)));
        await WaitForLockWaitAsync(store, "pf699-admission-waiter");

        // PostgreSQL grants row locks in wait-queue order: settlement was queued first, so the
        // admission must read its committed $0.04 actual exposure instead of the old $0.02 hold.
        await blockerTransaction.CommitAsync();
        var settlement = await settlementTask;
        var admission = await admissionTask;

        Assert.True(settlement.Applied);
        Assert.Equal("SETTLED", settlement.Code);
        Assert.False(admission.Reserved);
        Assert.Equal("PUBLIC_FREE_TIER_USER_DAILY_SPEND_LIMIT", admission.Decision.Code);
        Assert.Equal(1, await ReadReservationCountAsync(store));
    }

    [DisposablePostgresFact]
    public async Task Independent_ledger_instances_serialize_user_workspace_and_global_caps_in_PostgreSQL()
    {
        await using var store = await CreateIsolatedStoreAsync();
        const int contenders = 10;
        var sharedWorkspace = Guid.NewGuid();
        var sharedWorkspaceUsers = Enumerable.Range(0, contenders).Select(_ => Guid.NewGuid()).ToArray();
        var globalParticipants = Enumerable.Range(0, contenders)
            .Select(_ => new MemberSeed(Guid.NewGuid(), Guid.NewGuid()))
            .ToArray();
        var sharedUser = Guid.NewGuid();
        var sharedUserWorkspaces = Enumerable.Range(0, contenders)
            .Select(_ => new MemberSeed(sharedUser, Guid.NewGuid()))
            .ToArray();

        var allMemberships = sharedWorkspaceUsers.Select(user => new MembershipSeed(user, sharedWorkspace))
            .Concat(globalParticipants.Select(item => new MembershipSeed(item.UserId, item.WorkspaceId)))
            .Concat(sharedUserWorkspaces.Select(item => new MembershipSeed(item.UserId, item.WorkspaceId)))
            .ToArray();
        var userSeeds = sharedWorkspaceUsers.Concat(globalParticipants.Select(item => item.UserId))
            .Append(sharedUser).Distinct().Select(user => new UserSeed(user)).ToArray();
        var workspaceSeeds = new[] { new WorkspaceSeed(sharedWorkspace) }
            .Concat(globalParticipants.Select(item => new WorkspaceSeed(item.WorkspaceId)))
            .Concat(sharedUserWorkspaces.Select(item => new WorkspaceSeed(item.WorkspaceId)))
            .ToArray();
        await SeedAsync(store, userSeeds, workspaceSeeds, allMemberships);

        var sharedWorkspacePhase = await RunParallelAdmissionsAsync(
            store,
            sharedWorkspaceUsers.Select(user => new MemberSeed(user, sharedWorkspace)).ToArray(),
            Options(userDaily: 1m, workspaceDaily: 0.10m, globalDaily: 5m),
            Utc(2026, 11, 28, 12),
            "workspace-scope");
        AssertOneProviderInvocation(sharedWorkspacePhase);
        Assert.Contains(sharedWorkspacePhase.Results, result => result.Code == "PUBLIC_FREE_TIER_WORKSPACE_DAILY_SPEND_LIMIT");

        var globalPhase = await RunParallelAdmissionsAsync(
            store,
            globalParticipants,
            Options(userDaily: 1m, workspaceDaily: 1m, globalDaily: 0.10m),
            Utc(2026, 11, 29, 12),
            "global-scope");
        AssertOneProviderInvocation(globalPhase);
        Assert.Contains(globalPhase.Results, result => result.Code == "PUBLIC_FREE_TIER_GLOBAL_DAILY_SPEND_LIMIT");

        var userPhase = await RunParallelAdmissionsAsync(
            store,
            sharedUserWorkspaces,
            Options(userDaily: 0.10m, workspaceDaily: 1m, globalDaily: 5m),
            Utc(2026, 11, 30, 12),
            "user-scope");
        AssertOneProviderInvocation(userPhase);
        Assert.Contains(userPhase.Results, result => result.Code == "PUBLIC_FREE_TIER_USER_DAILY_SPEND_LIMIT");
        Assert.Equal(3, await ReadReservationCountAsync(store));
    }

    private static async Task<ParallelPhaseResult> RunParallelAdmissionsAsync(
        IsolatedStore store,
        IReadOnlyList<MemberSeed> participants,
        PublicFreeTierPolicyOptions options,
        DateTimeOffset now,
        string phase)
    {
        var providerCalls = 0;
        var results = await Task.WhenAll(participants.Select(async (participant, index) =>
        {
            await using var db = CreateDbContext(store.ScopedConnectionString);
            var bound = new NpgsqlPublicFreeTierSpendLedger(db, options, new FixedTimeProvider(now))
                .BindToPrincipal(Principal(participant.UserId));
            var request = bound.CreateAdmissionRequest(Intent(
                participant.WorkspaceId,
                $"{phase}-{index}",
                0.06m));
            return await new PublicFreeTierProviderDispatchGate(bound).ExecuteWithDispatchContextAsync(
                request,
                $"dispatch-{phase}-{index}",
                $"completion-{phase}-{index}",
                (dispatch, _) =>
                {
                    Interlocked.Increment(ref providerCalls);
                    return Task.FromResult(new PublicFreeTierProviderCallResult<string>(
                        "provider-free-synthetic-result",
                        PublicFreeTierProviderOutcome.Succeeded,
                        true,
                        0.06m,
                        new PublicFreeTierFinalProviderReceipt(
                            dispatch.ReservationId,
                            dispatch.DispatchIdempotencyKey,
                            $"receipt-{phase}-{index}",
                            "USD",
                            0.06m,
                            IsFinal: true)));
                });
        }));
        return new ParallelPhaseResult(providerCalls, results);
    }

    private static void AssertOneProviderInvocation(ParallelPhaseResult phase)
    {
        Assert.Equal(1, phase.ProviderCalls);
        Assert.Single(phase.Results, result => result.ProviderInvoked);
        Assert.Single(phase.Results, result => result.OutcomeRecorded);
        Assert.Equal(phase.Results.Count - 1, phase.Results.Count(result => !result.ProviderInvoked));
    }

    private static async Task<IsolatedStore> CreateIsolatedStoreAsync(bool migrated = false)
    {
        var rootConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        if (string.IsNullOrWhiteSpace(rootConnectionString))
            throw new InvalidOperationException("ConnectionStrings__Postgres must point to the disposable test database.");
        var schema = $"public_free_tier_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(rootConnectionString))
        {
            await admin.OpenAsync();
            await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin);
            await createSchema.ExecuteNonQueryAsync();
        }

        var scopedConnectionString = new NpgsqlConnectionStringBuilder(rootConnectionString)
        {
            SearchPath = schema,
            Pooling = false,
        }.ConnectionString;
        try
        {
            if (migrated)
            {
                await using var migratedDb = CreateMigrationDbContext(scopedConnectionString);
                await migratedDb.Database.MigrateAsync();
                return new IsolatedStore(rootConnectionString, scopedConnectionString, schema);
            }
            await using (var db = CreateDbContext(scopedConnectionString))
                await db.Database.EnsureCreatedAsync();
            var schemaFile = FindRepositoryFile("qualification/public-free-tier/durable-reservation-schema.sql");
            var schemaSql = await File.ReadAllTextAsync(schemaFile);
            await using var scopedConnection = new NpgsqlConnection(scopedConnectionString);
            await scopedConnection.OpenAsync();
            await using var createCandidate = new NpgsqlCommand(schemaSql, scopedConnection);
            await createCandidate.ExecuteNonQueryAsync();
            return new IsolatedStore(rootConnectionString, scopedConnectionString, schema);
        }
        catch
        {
            await DropSchemaAsync(rootConnectionString, schema);
            throw;
        }
    }

    private static async Task SeedAsync(
        IsolatedStore store,
        IReadOnlyCollection<UserSeed> users,
        IReadOnlyCollection<WorkspaceSeed> workspaces,
        IReadOnlyCollection<MembershipSeed> memberships)
    {
        await using var db = CreateDbContext(store.ScopedConnectionString);
        var now = Utc(2026, 11, 1, 0).UtcDateTime;
        foreach (var seed in users)
        {
            var email = $"{seed.Id:N}@example.test";
            db.Users.Add(new ApplicationUser
            {
                Id = seed.Id,
                UserName = email,
                NormalizedUserName = email.ToUpperInvariant(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = seed.EmailConfirmed,
                DisplayName = "Synthetic public Free user",
                CreatedAt = now,
                UpdatedAt = now,
                IsActive = seed.IsActive,
            });
        }

        foreach (var seed in workspaces)
        {
            db.Workspaces.Add(new Workspace
            {
                Id = seed.Id,
                Name = "Synthetic public Free workspace",
                Slug = $"public-free-{seed.Id:N}",
                Type = WorkspaceType.Personal,
                CreatedAt = now,
                UpdatedAt = now,
                IsArchived = seed.IsArchived,
            });

            if (seed.PlanCode is not null)
            {
                var planId = seed.PlanCode.Equals("free", StringComparison.OrdinalIgnoreCase)
                    ? DefaultPlanCatalog.FreeId
                    : DefaultPlanCatalog.ProId;
                db.Subscriptions.Add(new Subscription
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = seed.Id,
                    PlanId = planId,
                    Status = SubscriptionStatus.Active,
                    CurrentPeriodStart = now,
                    CurrentPeriodEnd = now.AddMonths(1),
                    NextRenewalAt = now.AddMonths(1),
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
        }

        foreach (var member in memberships)
        {
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = member.WorkspaceId,
                UserId = member.UserId,
                Role = WorkspaceRole.Member,
                JoinedAt = now,
            });
        }
        await db.SaveChangesAsync();
    }

    private static TaslimDbContext CreateMigrationDbContext(string connectionString)
    {
        var schema = new NpgsqlConnectionStringBuilder(connectionString).SearchPath!;
        return new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(connectionString, options => options.MigrationsHistoryTable("__EFMigrationsHistory", schema))
            .Options);
    }

    private static TaslimDbContext CreateDbContext(string connectionString) => new(
        new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(connectionString).Options);

    private static NpgsqlPublicFreeTierSpendLedger CreateLedger(
        IsolatedStore store,
        PublicFreeTierPolicyOptions options,
        DateTimeOffset now)
    {
        var db = CreateDbContext(store.ScopedConnectionString);
        store.Track(db);
        return new NpgsqlPublicFreeTierSpendLedger(db, options, new FixedTimeProvider(now));
    }

    private static PublicFreeTierPolicyOptions Options(decimal userDaily, decimal workspaceDaily, decimal globalDaily) => new()
    {
        Enabled = true,
        RequireConfirmedEmail = true,
        MaxChatMessagesPerUserPerUtcDay = 20,
        MaxChatMessagesPerUserPerUtcWeek = 100,
        MaxInputTokens = 2_000,
        MaxOutputTokens = 512,
        MaxExposureSnapshotAgeSeconds = 15,
        MaxProviderSpendPerUserPerUtcDayUsd = userDaily,
        MaxProviderSpendPerUserPerUtcMonthUsd = 5m,
        MaxProviderSpendPerWorkspacePerUtcDayUsd = workspaceDaily,
        MaxProviderSpendPerWorkspacePerUtcMonthUsd = 5m,
        MaxGlobalProviderSpendPerUtcDayUsd = globalDaily,
        MaxGlobalProviderSpendPerUtcMonthUsd = 5m,
        AllowedCapabilities = [PublicFreeTierCapability.TextChat],
    };

    private static PublicFreeTierServerAdmissionIntent Intent(Guid workspaceId, string key, decimal cost) => new(
        workspaceId,
        PublicFreeTierCapability.TextChat,
        InputTokens: 50,
        MaxOutputTokens: 32,
        EstimatedProviderCostUsd: cost,
        Currency: "USD",
        PricingVersion: "synthetic-pricing-v1",
        IdempotencyKey: key);

    private static PublicFreeTierAdmissionRequest ForgedRequest(Guid claimedUserId, Guid workspaceId, string key) => new(
        IsAuthenticated: true,
        UserId: claimedUserId,
        WorkspaceId: workspaceId,
        AccountIsActive: true,
        EmailIsConfirmed: true,
        WorkspaceIsActive: true,
        IsWorkspaceMember: true,
        Plan: PublicFreeTierPlan.Free,
        Capability: PublicFreeTierCapability.TextChat,
        InputTokens: 50,
        MaxOutputTokens: 32,
        EstimatedProviderCostUsd: 0.02m,
        Currency: "USD",
        PricingVersion: "synthetic-pricing-v1",
        IdempotencyKey: key);

    private static ClaimsPrincipal Principal(Guid userId) => new(
        new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
            authenticationType: "synthetic-test"));

    private static string FindRepositoryFile(string relativePath)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException($"Could not locate repository file {relativePath}.");
    }

    private static async Task<Guid> ReadReservationUserIdAsync(IsolatedStore store, Guid reservationId)
    {
        await using var connection = new NpgsqlConnection(store.ScopedConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT user_id FROM public_free_tier_reservations WHERE reservation_id = @reservation_id",
            connection);
        command.Parameters.Add("reservation_id", NpgsqlDbType.Uuid).Value = reservationId;
        return (Guid)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<int> ReadReservationCountAsync(IsolatedStore store) =>
        await ReadCountAsync(store, "SELECT COUNT(*) FROM public_free_tier_reservations");

    private static async Task<int> ReadOutcomeCountAsync(IsolatedStore store) =>
        await ReadCountAsync(store, "SELECT COUNT(*) FROM public_free_tier_reservation_outcomes");

    private static async Task RecordSyntheticCustomerRefundAsync(
        IsolatedStore store,
        Guid userId,
        Guid workspaceId,
        DateTime occurredAt,
        decimal amountUsd)
    {
        var transactionId = Guid.NewGuid();
        await using var db = CreateDbContext(store.ScopedConnectionString);
        db.UsageTransactions.Add(new UsageTransaction
        {
            Id = transactionId,
            WorkspaceId = workspaceId,
            UserId = userId,
            RequestId = $"synthetic-refund-{transactionId:N}",
            Feature = UsageFeature.Chat,
            Provider = "synthetic-provider",
            Model = "synthetic-model",
            Status = UsageTransactionStatus.Refunded,
            ProviderCostUsd = amountUsd,
            ProviderCostKnown = true,
            ChargedAmount = amountUsd,
            ReversedAmount = amountUsd,
            IsBillable = true,
            Currency = "USD",
            CostBasis = UsageCostBasis.Actual,
            PricingVersion = "synthetic-refund-test-v1",
            CreatedAt = occurredAt,
            ActualRecordedAt = occurredAt,
            BillableAt = occurredAt,
            CompletedAt = occurredAt,
            RefundedAt = occurredAt,
        });
        db.UsageTransactionAdjustments.Add(new UsageTransactionAdjustment
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UsageTransactionId = transactionId,
            Type = UsageTransactionAdjustmentType.Refund,
            AmountUsd = amountUsd,
            Currency = "USD",
            IdempotencyKey = $"synthetic-refund-{transactionId:N}",
            Reason = "Synthetic customer refund; provider cost remains known.",
            CreatedAt = occurredAt,
        });
        await db.SaveChangesAsync();

        var persisted = await db.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.Id == transactionId);
        Assert.Equal(UsageTransactionStatus.Refunded, persisted.Status);
        Assert.True(persisted.ProviderCostKnown);
        Assert.Equal(amountUsd, persisted.ProviderCostUsd);
    }

    private static async Task<int> ReadCountAsync(IsolatedStore store, string sql)
    {
        await using var connection = new NpgsqlConnection(store.ScopedConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task WaitForLockWaitAsync(IsolatedStore store, string applicationName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(store.RootConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT wait_event_type FROM pg_stat_activity WHERE application_name = @application_name AND state = 'active' LIMIT 1",
                connection);
            command.Parameters.AddWithValue("application_name", applicationName);
            if (string.Equals(await command.ExecuteScalarAsync() as string, "Lock", StringComparison.Ordinal))
                return;
            await Task.Delay(25);
        }
        throw new TimeoutException($"PostgreSQL session {applicationName} did not reach the expected budget-lock wait.");
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour) =>
        new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    private static async Task DropSchemaAsync(string connectionString, string schema)
    {
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
        await drop.ExecuteNonQueryAsync();
    }

    private sealed class IsolatedStore : IAsyncDisposable
    {
        private readonly List<TaslimDbContext> _contexts = [];
        private readonly string _rootConnectionString;
        private readonly string _schema;

        public IsolatedStore(string rootConnectionString, string scopedConnectionString, string schema)
        {
            _rootConnectionString = rootConnectionString;
            _schema = schema;
            RootConnectionString = rootConnectionString;
            ScopedConnectionString = scopedConnectionString;
        }

        public string RootConnectionString { get; }
        public string ScopedConnectionString { get; }

        public void Track(TaslimDbContext context) => _contexts.Add(context);

        public async ValueTask DisposeAsync()
        {
            foreach (var context in _contexts)
                await context.DisposeAsync();
            await DropSchemaAsync(_rootConnectionString, _schema);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record UserSeed(Guid Id, bool IsActive = true, bool EmailConfirmed = true);
    private sealed record WorkspaceSeed(Guid Id, bool IsArchived = false, string? PlanCode = "free");
    private sealed record MembershipSeed(Guid UserId, Guid WorkspaceId);
    private sealed record MemberSeed(Guid UserId, Guid WorkspaceId);
    private sealed record ParallelPhaseResult(int ProviderCalls, IReadOnlyList<PublicFreeTierGuardedDispatchResult<string>> Results);
}
