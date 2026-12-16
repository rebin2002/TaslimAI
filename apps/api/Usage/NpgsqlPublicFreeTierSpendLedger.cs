using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

/// <summary>
/// Server-derived route and pricing facts for the public Free policy. Do not bind this type from
/// an HTTP payload: capability, token limits, estimate, currency, and pricing version must come
/// from the selected server route and its trusted price quote. Identity and eligibility fields
/// are deliberately absent and are supplied by <see cref="PrincipalBoundPublicFreeTierSpendLedger"/>.
/// </summary>
public sealed record PublicFreeTierServerAdmissionIntent(
    Guid WorkspaceId,
    PublicFreeTierCapability Capability,
    int InputTokens,
    int MaxOutputTokens,
    decimal? EstimatedProviderCostUsd,
    string Currency,
    string? PricingVersion,
    string IdempotencyKey)
{
    public PublicFreeTierAdmissionRequest ToAdmissionRequest() => new(
        IsAuthenticated: false,
        UserId: Guid.Empty,
        WorkspaceId,
        AccountIsActive: false,
        EmailIsConfirmed: false,
        WorkspaceIsActive: false,
        IsWorkspaceMember: false,
        Plan: PublicFreeTierPlan.Unknown,
        Capability,
        InputTokens,
        MaxOutputTokens,
        EstimatedProviderCostUsd,
        Currency,
        PricingVersion,
        IdempotencyKey);
}

/// <summary>
/// PostgreSQL durable store for #699's reservation contract. It does not create schema on
/// application startup. A reviewed migration/schema owner must install the companion qualification
/// DDL before production use. Every admission re-reads trusted eligibility, locks the
/// user/workspace/global budget scopes, reads the exposure snapshot, evaluates the policy, and
/// inserts the reservation in one transaction.
/// </summary>
public sealed class NpgsqlPublicFreeTierSpendLedger
{
    private const string ReservationsTable = "public_free_tier_reservations";
    private const string BudgetLocksTable = "public_free_tier_budget_locks";
    private const string OutcomesTable = "public_free_tier_reservation_outcomes";

    private readonly TaslimDbContext _db;
    private readonly PublicFreeTierPolicyOptions _options;
    private readonly TimeProvider _clock;

    public NpgsqlPublicFreeTierSpendLedger(
        TaslimDbContext db,
        PublicFreeTierPolicyOptions options,
        TimeProvider? clock = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Binds the persistence contract to the authenticated API principal. A caller-supplied
    /// UserId or eligibility/plan fact is ignored by the bound ledger; canonical values are
    /// re-read from PostgreSQL while rows are locked.
    /// </summary>
    public PrincipalBoundPublicFreeTierSpendLedger BindToPrincipal(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var authenticatedIdentity = principal.Identities.FirstOrDefault(identity =>
            identity.IsAuthenticated && identity.FindFirst(ClaimTypes.NameIdentifier) is not null);
        var authenticated = authenticatedIdentity is not null;
        var subject = authenticatedIdentity?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var userId = Guid.TryParse(subject, out var parsed) ? parsed : Guid.Empty;
        return new PrincipalBoundPublicFreeTierSpendLedger(this, authenticated, userId);
    }

    internal async Task<PublicFreeTierReservationResult> TryReserveAsync(
        PublicFreeTierAdmissionRequest request,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow().ToUniversalTime();
        var availability = EvaluateAvailability(request, now);
        if (availability is not null)
            return Denied(availability);

        if (!request.IsAuthenticated || request.UserId == Guid.Empty || request.WorkspaceId == Guid.Empty)
        {
            var decision = PublicFreeTierPolicy.Evaluate(
                request,
                EmptySnapshot(request, now),
                _options,
                now);
            return Denied(decision);
        }

        return await InTransactionAsync(async (connection, transaction) =>
        {
            var account = await ReadAccountEligibilityAsync(connection, transaction, request.UserId, cancellationToken);
            var workspaceIsActive = await ReadWorkspaceEligibilityAsync(connection, transaction, request.WorkspaceId, cancellationToken);
            var isMember = await ReadMembershipAsync(connection, transaction, request.UserId, request.WorkspaceId, cancellationToken);
            var plan = await ReadCurrentPlanAsync(connection, transaction, request.WorkspaceId, cancellationToken);
            var trustedRequest = request with
            {
                AccountIsActive = account.IsActive,
                EmailIsConfirmed = account.EmailConfirmed,
                WorkspaceIsActive = workspaceIsActive,
                IsWorkspaceMember = isMember,
                Plan = plan,
            };

            // Validate identity, eligibility, route bounds, currency, and trusted price before
            // checking replay or budget state. A stale/now-ineligible principal cannot dispatch
            // an old reservation through the gate.
            var emptyDecision = PublicFreeTierPolicy.Evaluate(
                trustedRequest,
                EmptySnapshot(trustedRequest, now),
                _options,
                now);
            if (!emptyDecision.Allowed)
                return Denied(emptyDecision);

            if (_options.RequireVerifiedPhone && !await HasVerifiedPhoneAsync(connection, transaction, trustedRequest.UserId, cancellationToken))
                return Denied(PublicFreeTierAdmissionDecision.Deny(403, "PUBLIC_FREE_TIER_PHONE_REQUIRED",
                    "Verify a mobile number to use Free AI."));

            await LockBudgetScopesAsync(connection, transaction, trustedRequest.UserId, trustedRequest.WorkspaceId, cancellationToken);
            // Budget locks may wait across a UTC boundary. Select the day/week/month only after
            // the shared locks are held, and use this same instant for evaluation and insertion.
            var admittedAtUtc = _clock.GetUtcNow().ToUniversalTime();
            var lockedDecision = PublicFreeTierPolicy.Evaluate(
                trustedRequest,
                EmptySnapshot(trustedRequest, admittedAtUtc),
                _options,
                admittedAtUtc);
            if (!lockedDecision.Allowed)
                return Denied(lockedDecision);

            var fingerprint = RequestFingerprint(trustedRequest);
            var existing = await FindByIdempotencyKeyAsync(
                connection,
                transaction,
                trustedRequest.UserId,
                trustedRequest.WorkspaceId,
                trustedRequest.IdempotencyKey,
                cancellationToken);
            if (existing is not null)
            {
                if (!string.Equals(existing.RequestFingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return new PublicFreeTierReservationResult(
                        false,
                        existing.Id,
                        false,
                        PublicFreeTierAdmissionDecision.Deny(
                            409,
                            "PUBLIC_FREE_TIER_IDEMPOTENCY_KEY_CONFLICT",
                            "This request key was already used for a different request."),
                        existing.State);
                }

                return new PublicFreeTierReservationResult(
                    false,
                    existing.Id,
                    true,
                    PublicFreeTierAdmissionDecision.Allow(),
                    existing.State);
            }

            var snapshot = await ReadExposureSnapshotAsync(connection, transaction, trustedRequest, admittedAtUtc, cancellationToken);
            var decision = PublicFreeTierPolicy.Evaluate(trustedRequest, snapshot, _options, admittedAtUtc);
            if (!decision.Allowed)
                return Denied(decision);

            var id = Guid.NewGuid();
            await InsertReservationAsync(
                connection,
                transaction,
                id,
                trustedRequest,
                fingerprint,
                admittedAtUtc,
                cancellationToken);
            return new PublicFreeTierReservationResult(
                true,
                id,
                false,
                PublicFreeTierAdmissionDecision.Allow(),
                PublicFreeTierReservationState.Reserved);
        }, cancellationToken);
    }

    internal async Task<PublicFreeTierDispatchAuthorizationResult> AuthorizeDispatchAsync(
        Guid principalUserId,
        Guid reservationId,
        string dispatchIdempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!ValidIdempotencyKey(dispatchIdempotencyKey))
        {
            return new PublicFreeTierDispatchAuthorizationResult(
                false,
                false,
                PublicFreeTierReservationState.None,
                "DISPATCH_IDEMPOTENCY_KEY_INVALID");
        }

        return await InTransactionAsync(async (connection, transaction) =>
        {
            var current = await ReadReservationForUpdateAsync(connection, transaction, reservationId, principalUserId, cancellationToken);
            if (current is null)
                return new PublicFreeTierDispatchAuthorizationResult(false, false, PublicFreeTierReservationState.None, "RESERVATION_NOT_FOUND");

            if (current.State == PublicFreeTierReservationState.Dispatched)
            {
                return string.Equals(current.DispatchKey, dispatchIdempotencyKey, StringComparison.Ordinal)
                    ? new PublicFreeTierDispatchAuthorizationResult(false, true, current.State, "IDEMPOTENT_DISPATCH_REPLAY")
                    : new PublicFreeTierDispatchAuthorizationResult(false, false, current.State, "PROVIDER_DISPATCH_ALREADY_AUTHORIZED");
            }

            if (current.State != PublicFreeTierReservationState.Reserved)
                return new PublicFreeTierDispatchAuthorizationResult(false, false, current.State, DispatchDeniedCode(current.State));

            if (_options.RequireVerifiedPhone && !await HasVerifiedPhoneAsync(connection, transaction, principalUserId, cancellationToken))
                return new PublicFreeTierDispatchAuthorizationResult(false, false, current.State, "PUBLIC_FREE_TIER_PHONE_REQUIRED");

            await using var command = Command(connection, transaction, $"""
                UPDATE {ReservationsTable}
                SET state = @dispatched,
                    dispatch_idempotency_key = @dispatch_key,
                    updated_at_utc = @now
                WHERE reservation_id = @reservation_id AND user_id = @user_id AND state = @reserved
                """);
            Add(command, "dispatched", NpgsqlDbType.Smallint, (short)PublicFreeTierReservationState.Dispatched);
            Add(command, "dispatch_key", NpgsqlDbType.Varchar, dispatchIdempotencyKey);
            Add(command, "now", NpgsqlDbType.TimestampTz, UtcNowForPostgres());
            Add(command, "reservation_id", NpgsqlDbType.Uuid, reservationId);
            Add(command, "user_id", NpgsqlDbType.Uuid, principalUserId);
            Add(command, "reserved", NpgsqlDbType.Smallint, (short)PublicFreeTierReservationState.Reserved);
            var changed = await command.ExecuteNonQueryAsync(cancellationToken);
            if (changed != 1)
                return new PublicFreeTierDispatchAuthorizationResult(false, false, current.State, "RESERVATION_NOT_DISPATCHABLE");

            return new PublicFreeTierDispatchAuthorizationResult(
                true,
                false,
                PublicFreeTierReservationState.Dispatched,
                "DISPATCH_AUTHORIZED");
        }, cancellationToken);
    }

    internal async Task<PublicFreeTierSettlementResult> RecordOutcomeAsync(
        Guid principalUserId,
        Guid reservationId,
        string completionIdempotencyKey,
        PublicFreeTierProviderOutcome outcome,
        bool actualCostKnown,
        decimal? actualProviderCostUsd,
        CancellationToken cancellationToken,
        string? expectedDispatchIdempotencyKey = null,
        string? receiptEvidenceFingerprint = null)
    {
        if (!ValidIdempotencyKey(completionIdempotencyKey))
            return new PublicFreeTierSettlementResult(false, false, false, "COMPLETION_IDEMPOTENCY_KEY_INVALID");
        if (!Enum.IsDefined(outcome))
            return new PublicFreeTierSettlementResult(false, false, false, "PROVIDER_OUTCOME_INVALID");
        if (actualCostKnown
                ? !actualProviderCostUsd.HasValue || actualProviderCostUsd.Value < 0m
                : actualProviderCostUsd.HasValue)
            return new PublicFreeTierSettlementResult(false, false, false, "ACTUAL_COST_INVALID");

        var outcomeFingerprint = OutcomeFingerprint(
            kind: ReservationOutcomeKind.Provider,
            outcome,
            actualCostKnown,
            actualProviderCostUsd,
            receiptEvidenceFingerprint);

        return await InTransactionAsync(async (connection, transaction) =>
        {
            var scope = await ReadReservationScopeAsync(connection, transaction, reservationId, principalUserId, cancellationToken);
            if (scope is null)
                return new PublicFreeTierSettlementResult(false, false, false, "RESERVATION_NOT_FOUND");

            // Exposure-changing outcomes must serialize with admissions on identical scope locks.
            await LockBudgetScopesAsync(connection, transaction, scope.UserId, scope.WorkspaceId, cancellationToken);
            var current = await ReadReservationForUpdateAsync(connection, transaction, reservationId, principalUserId, cancellationToken);
            if (current is null)
                return new PublicFreeTierSettlementResult(false, false, false, "RESERVATION_NOT_FOUND");

            if (actualCostKnown && expectedDispatchIdempotencyKey is null)
                return new PublicFreeTierSettlementResult(false, false, false, "FINAL_PROVIDER_RECEIPT_REQUIRED");

            if (expectedDispatchIdempotencyKey is not null
                && !string.Equals(current.DispatchKey, expectedDispatchIdempotencyKey, StringComparison.Ordinal))
                return new PublicFreeTierSettlementResult(false, false, true, "PROVIDER_DISPATCH_KEY_MISMATCH");

            var previous = await FindOutcomeAsync(
                connection,
                transaction,
                reservationId,
                completionIdempotencyKey,
                cancellationToken);
            if (previous is not null)
            {
                var same = string.Equals(previous, outcomeFingerprint, StringComparison.Ordinal);
                return new PublicFreeTierSettlementResult(
                    same,
                    same,
                    current.State == PublicFreeTierReservationState.ReconciliationRequired,
                    same ? "IDEMPOTENT_REPLAY" : "COMPLETION_KEY_CONFLICT");
            }

            if (current.State == PublicFreeTierReservationState.ReconciliationRequired && !actualCostKnown)
                return new PublicFreeTierSettlementResult(false, false, true, "RECONCILIATION_REQUIRED");
            if (current.State is PublicFreeTierReservationState.Settled or PublicFreeTierReservationState.Released)
                return new PublicFreeTierSettlementResult(false, false, false, "RESERVATION_ALREADY_FINALIZED");
            if (current.State is not (PublicFreeTierReservationState.Dispatched or PublicFreeTierReservationState.ReconciliationRequired))
                return new PublicFreeTierSettlementResult(false, false, false, "PROVIDER_DISPATCH_NOT_AUTHORIZED");

            await InsertOutcomeAsync(
                connection,
                transaction,
                reservationId,
                completionIdempotencyKey,
                outcomeFingerprint,
                ReservationOutcomeKind.Provider,
                outcome,
                actualCostKnown,
                actualProviderCostUsd,
                _clock.GetUtcNow().UtcDateTime,
                cancellationToken);

            var newState = actualCostKnown
                ? PublicFreeTierReservationState.Settled
                : PublicFreeTierReservationState.ReconciliationRequired;
            await UpdateOutcomeStateAsync(
                connection,
                transaction,
                reservationId,
                newState,
                outcome,
                actualCostKnown,
                actualProviderCostUsd,
                principalUserId,
                _clock.GetUtcNow().UtcDateTime,
                cancellationToken);

            return new PublicFreeTierSettlementResult(
                true,
                false,
                newState == PublicFreeTierReservationState.ReconciliationRequired,
                newState == PublicFreeTierReservationState.ReconciliationRequired ? "RECONCILIATION_REQUIRED" : "SETTLED");
        }, cancellationToken);
    }

    internal async Task<PublicFreeTierSettlementResult> RecordFinalProviderReceiptAsync(
        Guid principalUserId,
        Guid reservationId,
        string dispatchIdempotencyKey,
        PublicFreeTierProviderOutcome outcome,
        PublicFreeTierFinalProviderReceipt? receipt,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(outcome))
            return new PublicFreeTierSettlementResult(false, false, false, "PROVIDER_OUTCOME_INVALID");

        var receiptId = receipt?.ReceiptId?.Trim();
        var matchingReceipt = receipt is not null
            && receipt.IsFinal
            && receipt.ReservationId == reservationId
            && string.Equals(receipt.DispatchIdempotencyKey, dispatchIdempotencyKey, StringComparison.Ordinal)
            && receiptId is { Length: > 0 and <= 160 }
            && !string.IsNullOrWhiteSpace(receiptId)
            && string.Equals(receipt.Currency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase)
            && receipt.ActualProviderCostUsd >= 0m
            && ValidIdempotencyKey(dispatchIdempotencyKey);

        if (receipt is null || !matchingReceipt)
        {
            return await RecordOutcomeAsync(
                principalUserId,
                reservationId,
                UnverifiedReceiptKey(reservationId, dispatchIdempotencyKey, receipt, outcome),
                outcome,
                actualCostKnown: false,
                actualProviderCostUsd: null,
                cancellationToken);
        }

        var verifiedReceipt = receipt ?? throw new InvalidOperationException("Receipt validation lost its non-null provider evidence.");
        receiptId = verifiedReceipt.ReceiptId.Trim();
        var evidence = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            ReservationId = reservationId,
            DispatchIdempotencyKey = dispatchIdempotencyKey,
            ReceiptId = receiptId,
            Currency = verifiedReceipt.Currency.Trim().ToUpperInvariant(),
            verifiedReceipt.ActualProviderCostUsd,
            verifiedReceipt.IsFinal,
            Outcome = (short)outcome,
        })));
        var result = await RecordOutcomeAsync(
            principalUserId,
            reservationId,
            $"provider-receipt:{receiptId}",
            outcome,
            actualCostKnown: true,
            actualProviderCostUsd: verifiedReceipt.ActualProviderCostUsd,
            cancellationToken,
            expectedDispatchIdempotencyKey: dispatchIdempotencyKey,
            receiptEvidenceFingerprint: evidence);
        if (!string.Equals(result.Code, "PROVIDER_DISPATCH_KEY_MISMATCH", StringComparison.Ordinal))
            return result;

        // A valid-looking but uncorrelated receipt cannot release a possibly dispatched hold.
        return await RecordOutcomeAsync(
            principalUserId,
            reservationId,
            UnverifiedReceiptKey(reservationId, dispatchIdempotencyKey, receipt, outcome),
            outcome,
            actualCostKnown: false,
            actualProviderCostUsd: null,
            cancellationToken);
    }

    internal async Task<PublicFreeTierSettlementResult> ReleaseAsync(
        Guid principalUserId,
        Guid reservationId,
        string completionIdempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!ValidIdempotencyKey(completionIdempotencyKey))
            return new PublicFreeTierSettlementResult(false, false, false, "COMPLETION_IDEMPOTENCY_KEY_INVALID");

        var outcomeFingerprint = OutcomeFingerprint(
            ReservationOutcomeKind.Release,
            outcome: null,
            actualCostKnown: false,
            actualProviderCostUsd: null);

        return await InTransactionAsync(async (connection, transaction) =>
        {
            var scope = await ReadReservationScopeAsync(connection, transaction, reservationId, principalUserId, cancellationToken);
            if (scope is null)
                return new PublicFreeTierSettlementResult(false, false, false, "RESERVATION_NOT_FOUND");

            await LockBudgetScopesAsync(connection, transaction, scope.UserId, scope.WorkspaceId, cancellationToken);
            var current = await ReadReservationForUpdateAsync(connection, transaction, reservationId, principalUserId, cancellationToken);
            if (current is null)
                return new PublicFreeTierSettlementResult(false, false, false, "RESERVATION_NOT_FOUND");

            var previous = await FindOutcomeAsync(
                connection,
                transaction,
                reservationId,
                completionIdempotencyKey,
                cancellationToken);
            if (previous is not null)
            {
                var same = string.Equals(previous, outcomeFingerprint, StringComparison.Ordinal);
                return new PublicFreeTierSettlementResult(
                    same,
                    same,
                    current.State == PublicFreeTierReservationState.ReconciliationRequired,
                    same ? "IDEMPOTENT_REPLAY" : "COMPLETION_KEY_CONFLICT");
            }

            if (current.State != PublicFreeTierReservationState.Reserved)
            {
                var code = current.State switch
                {
                    PublicFreeTierReservationState.Dispatched => "PROVIDER_ALREADY_DISPATCHED",
                    PublicFreeTierReservationState.ReconciliationRequired => "RECONCILIATION_REQUIRED",
                    PublicFreeTierReservationState.Settled => "RESERVATION_ALREADY_FINALIZED",
                    PublicFreeTierReservationState.Released => "RESERVATION_ALREADY_RELEASED",
                    _ => "RESERVATION_NOT_DISPATCHABLE",
                };
                return new PublicFreeTierSettlementResult(
                    false,
                    false,
                    current.State == PublicFreeTierReservationState.ReconciliationRequired,
                    code);
            }

            await InsertOutcomeAsync(
                connection,
                transaction,
                reservationId,
                completionIdempotencyKey,
                outcomeFingerprint,
                ReservationOutcomeKind.Release,
                outcome: null,
                actualCostKnown: false,
                actualProviderCostUsd: null,
                _clock.GetUtcNow().UtcDateTime,
                cancellationToken);
            await using var command = Command(connection, transaction, $"""
                UPDATE {ReservationsTable}
                SET state = @released,
                    updated_at_utc = @now
                WHERE reservation_id = @reservation_id AND user_id = @user_id AND state = @reserved
                """);
            Add(command, "released", NpgsqlDbType.Smallint, (short)PublicFreeTierReservationState.Released);
            Add(command, "now", NpgsqlDbType.TimestampTz, UtcNowForPostgres());
            Add(command, "reservation_id", NpgsqlDbType.Uuid, reservationId);
            Add(command, "user_id", NpgsqlDbType.Uuid, principalUserId);
            Add(command, "reserved", NpgsqlDbType.Smallint, (short)PublicFreeTierReservationState.Reserved);
            var changed = await command.ExecuteNonQueryAsync(cancellationToken);
            if (changed != 1)
                throw new InvalidOperationException("The locked public Free reservation changed before it could be released.");

            return new PublicFreeTierSettlementResult(true, false, false, "RELEASED");
        }, cancellationToken);
    }

    private PublicFreeTierAdmissionDecision? EvaluateAvailability(
        PublicFreeTierAdmissionRequest request,
        DateTimeOffset now)
    {
        // Run the policy's own option validation with a neutral valid request so this component
        // returns the canonical disabled/misconfigured codes without opening PostgreSQL.
        var probe = new PublicFreeTierAdmissionRequest(
            true,
            Guid.NewGuid(),
            Guid.NewGuid(),
            true,
            true,
            true,
            true,
            PublicFreeTierPlan.Free,
            PublicFreeTierCapability.TextChat,
            0,
            1,
            0.001m,
            "USD",
            "availability-probe",
            "availability-probe");
        var availability = PublicFreeTierPolicy.Evaluate(probe, EmptySnapshot(probe, now), _options, now);
        return availability.Code is "PUBLIC_FREE_TIER_FIREWALL_DISABLED" or "PUBLIC_FREE_TIER_POLICY_MISCONFIGURED"
            ? availability
            : null;
    }

    private static async Task<bool> HasVerifiedPhoneAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT 1 FROM "SignupPhoneClaims" WHERE "UserId" = @user_id FOR KEY SHARE
            """);
        Add(command, "user_id", NpgsqlDbType.Uuid, userId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private async Task<TrustedAccountFacts> ReadAccountEligibilityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT "IsActive", "EmailConfirmed"
            FROM "AspNetUsers"
            WHERE "Id" = @user_id
            FOR UPDATE
            """);
        Add(command, "user_id", NpgsqlDbType.Uuid, userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new TrustedAccountFacts(reader.GetBoolean(0), reader.GetBoolean(1))
            : new TrustedAccountFacts(false, false);
    }

    private static async Task<bool> ReadWorkspaceEligibilityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid workspaceId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT "IsArchived"
            FROM "Workspaces"
            WHERE "Id" = @workspace_id
            FOR UPDATE
            """);
        Add(command, "workspace_id", NpgsqlDbType.Uuid, workspaceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.GetBoolean(0);
    }

    private static async Task<bool> ReadMembershipAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid userId,
        Guid workspaceId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT "Id"
            FROM "WorkspaceMembers"
            WHERE "UserId" = @user_id AND "WorkspaceId" = @workspace_id
            FOR UPDATE
            """);
        Add(command, "user_id", NpgsqlDbType.Uuid, userId);
        Add(command, "workspace_id", NpgsqlDbType.Uuid, workspaceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken);
    }

    private static async Task<PublicFreeTierPlan> ReadCurrentPlanAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid workspaceId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT p."Code"
            FROM "Subscriptions" s
            INNER JOIN "Plans" p ON p."Id" = s."PlanId"
            WHERE s."WorkspaceId" = @workspace_id AND s."Status" = @active_status
            FOR UPDATE OF s, p
            """);
        Add(command, "workspace_id", NpgsqlDbType.Uuid, workspaceId);
        Add(command, "active_status", NpgsqlDbType.Varchar, SubscriptionStatus.Active.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return PublicFreeTierPlan.Unknown;
        var code = reader.GetString(0);
        return string.Equals(code, "free", StringComparison.OrdinalIgnoreCase)
            ? PublicFreeTierPlan.Free
            : PublicFreeTierPlan.Paid;
    }

    private static async Task LockBudgetScopesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid userId,
        Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var keys = new[]
        {
            "global",
            $"user:{userId:N}",
            $"workspace:{workspaceId:N}",
        };
        foreach (var key in keys.OrderBy(value => value, StringComparer.Ordinal))
        {
            await using (var insert = Command(connection, transaction, $"""
                INSERT INTO {BudgetLocksTable} (lock_key)
                VALUES (@lock_key)
                ON CONFLICT (lock_key) DO NOTHING
                """))
            {
                Add(insert, "lock_key", NpgsqlDbType.Text, key);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var select = Command(connection, transaction, $"""
                SELECT lock_key
                FROM {BudgetLocksTable}
                WHERE lock_key = @lock_key
                FOR UPDATE
                """);
            Add(select, "lock_key", NpgsqlDbType.Text, key);
            var found = await select.ExecuteScalarAsync(cancellationToken);
            if (found is null)
                throw new InvalidOperationException("The public Free budget lock could not be acquired.");
        }
    }

    private static async Task<ExistingReservation?> FindByIdempotencyKeyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid userId,
        Guid workspaceId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT reservation_id, request_fingerprint, state
            FROM {ReservationsTable}
            WHERE user_id = @user_id AND workspace_id = @workspace_id AND idempotency_key = @idempotency_key
            FOR UPDATE
            """);
        Add(command, "user_id", NpgsqlDbType.Uuid, userId);
        Add(command, "workspace_id", NpgsqlDbType.Uuid, workspaceId);
        Add(command, "idempotency_key", NpgsqlDbType.Varchar, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new ExistingReservation(
            reader.GetGuid(0),
            reader.GetString(1),
            ReadReservationState(reader.GetInt16(2)));
    }

    private static async Task<PublicFreeTierExposureSnapshot> ReadExposureSnapshotAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PublicFreeTierAdmissionRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var weekStart = UtcIsoWeekStart(day);
        var monthStart = new DateOnly(day.Year, day.Month, 1);
        var sql = $"""
            SELECT
                COUNT(*) FILTER (WHERE user_id = @user_id AND utc_day = @day AND state <> @released),
                COUNT(*) FILTER (WHERE user_id = @user_id AND utc_iso_week_start = @week_start AND state <> @released),
                COALESCE(SUM(CASE WHEN actual_cost_known THEN actual_provider_cost_usd ELSE estimated_provider_cost_usd END)
                    FILTER (WHERE user_id = @user_id AND utc_day = @day AND state <> @released), 0::numeric),
                COALESCE(SUM(CASE WHEN actual_cost_known THEN actual_provider_cost_usd ELSE estimated_provider_cost_usd END)
                    FILTER (WHERE user_id = @user_id AND utc_month_start = @month_start AND state <> @released), 0::numeric),
                COALESCE(SUM(CASE WHEN actual_cost_known THEN actual_provider_cost_usd ELSE estimated_provider_cost_usd END)
                    FILTER (WHERE workspace_id = @workspace_id AND utc_day = @day AND state <> @released), 0::numeric),
                COALESCE(SUM(CASE WHEN actual_cost_known THEN actual_provider_cost_usd ELSE estimated_provider_cost_usd END)
                    FILTER (WHERE workspace_id = @workspace_id AND utc_month_start = @month_start AND state <> @released), 0::numeric),
                COALESCE(SUM(CASE WHEN actual_cost_known THEN actual_provider_cost_usd ELSE estimated_provider_cost_usd END)
                    FILTER (WHERE state <> @released AND utc_day = @day), 0::numeric),
                COALESCE(SUM(CASE WHEN actual_cost_known THEN actual_provider_cost_usd ELSE estimated_provider_cost_usd END)
                    FILTER (WHERE state <> @released AND utc_month_start = @month_start), 0::numeric),
                COUNT(*) FILTER (WHERE state = @reconciliation_required)
            FROM {ReservationsTable}
            """;
        await using var command = Command(connection, transaction, sql);
        Add(command, "user_id", NpgsqlDbType.Uuid, request.UserId);
        Add(command, "workspace_id", NpgsqlDbType.Uuid, request.WorkspaceId);
        Add(command, "day", NpgsqlDbType.Date, day);
        Add(command, "week_start", NpgsqlDbType.Date, weekStart);
        Add(command, "month_start", NpgsqlDbType.Date, monthStart);
        Add(command, "released", NpgsqlDbType.Smallint, (short)PublicFreeTierReservationState.Released);
        Add(command, "reconciliation_required", NpgsqlDbType.Smallint, (short)PublicFreeTierReservationState.ReconciliationRequired);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The public Free exposure snapshot was not returned.");
        return new PublicFreeTierExposureSnapshot(
            request.UserId,
            request.WorkspaceId,
            now,
            day,
            weekStart,
            monthStart,
            CountAsInt(reader.GetInt64(0)),
            CountAsInt(reader.GetInt64(1)),
            reader.GetDecimal(2),
            reader.GetDecimal(3),
            reader.GetDecimal(4),
            reader.GetDecimal(5),
            reader.GetDecimal(6),
            reader.GetDecimal(7),
            CountAsInt(reader.GetInt64(8)));
    }

    private static async Task InsertReservationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid id,
        PublicFreeTierAdmissionRequest request,
        string fingerprint,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var weekStart = UtcIsoWeekStart(day);
        var monthStart = new DateOnly(day.Year, day.Month, 1);
        await using var command = Command(connection, transaction, $"""
            INSERT INTO {ReservationsTable} (
                reservation_id, user_id, workspace_id, idempotency_key, request_fingerprint,
                state, capability, input_tokens, max_output_tokens, estimated_provider_cost_usd,
                actual_cost_known, actual_provider_cost_usd, provider_outcome,
                currency, pricing_version, utc_day, utc_iso_week_start, utc_month_start,
                created_at_utc, updated_at_utc)
            VALUES (
                @reservation_id, @user_id, @workspace_id, @idempotency_key, @request_fingerprint,
                @state, @capability, @input_tokens, @max_output_tokens, @estimated_cost,
                FALSE, NULL, NULL,
                @currency, @pricing_version, @day, @week_start, @month_start,
                @now, @now)
            """);
        Add(command, "reservation_id", NpgsqlDbType.Uuid, id);
        Add(command, "user_id", NpgsqlDbType.Uuid, request.UserId);
        Add(command, "workspace_id", NpgsqlDbType.Uuid, request.WorkspaceId);
        Add(command, "idempotency_key", NpgsqlDbType.Varchar, request.IdempotencyKey);
        Add(command, "request_fingerprint", NpgsqlDbType.Text, fingerprint);
        Add(command, "state", NpgsqlDbType.Smallint, (short)PublicFreeTierReservationState.Reserved);
        Add(command, "capability", NpgsqlDbType.Smallint, checked((short)request.Capability));
        Add(command, "input_tokens", NpgsqlDbType.Integer, request.InputTokens);
        Add(command, "max_output_tokens", NpgsqlDbType.Integer, request.MaxOutputTokens);
        Add(command, "estimated_cost", NpgsqlDbType.Numeric, request.EstimatedProviderCostUsd!.Value);
        Add(command, "currency", NpgsqlDbType.Text, request.Currency);
        Add(command, "pricing_version", NpgsqlDbType.Text, request.PricingVersion!);
        Add(command, "day", NpgsqlDbType.Date, day);
        Add(command, "week_start", NpgsqlDbType.Date, weekStart);
        Add(command, "month_start", NpgsqlDbType.Date, monthStart);
        Add(command, "now", NpgsqlDbType.TimestampTz, now.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<ReservationScope?> ReadReservationScopeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid reservationId,
        Guid principalUserId,
        CancellationToken cancellationToken)
    {
        // Scope columns are immutable; read them before acquiring budget locks so lifecycle
        // operations use the same lock order as admission (budget scopes, then reservation row).
        await using var command = Command(connection, transaction, $"""
            SELECT user_id, workspace_id
            FROM {ReservationsTable}
            WHERE reservation_id = @reservation_id AND user_id = @user_id
            """);
        Add(command, "reservation_id", NpgsqlDbType.Uuid, reservationId);
        Add(command, "user_id", NpgsqlDbType.Uuid, principalUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ReservationScope(reader.GetGuid(0), reader.GetGuid(1))
            : null;
    }

    private static async Task<ReservationForUpdate?> ReadReservationForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid reservationId,
        Guid principalUserId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT state, dispatch_idempotency_key
            FROM {ReservationsTable}
            WHERE reservation_id = @reservation_id AND user_id = @user_id
            FOR UPDATE
            """);
        Add(command, "reservation_id", NpgsqlDbType.Uuid, reservationId);
        Add(command, "user_id", NpgsqlDbType.Uuid, principalUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new ReservationForUpdate(
            ReadReservationState(reader.GetInt16(0)),
            reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static async Task<string?> FindOutcomeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid reservationId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT outcome_fingerprint
            FROM {OutcomesTable}
            WHERE reservation_id = @reservation_id AND idempotency_key = @idempotency_key
            FOR UPDATE
            """);
        Add(command, "reservation_id", NpgsqlDbType.Uuid, reservationId);
        Add(command, "idempotency_key", NpgsqlDbType.Varchar, idempotencyKey);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task InsertOutcomeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid reservationId,
        string idempotencyKey,
        string fingerprint,
        ReservationOutcomeKind kind,
        PublicFreeTierProviderOutcome? outcome,
        bool actualCostKnown,
        decimal? actualProviderCostUsd,
        DateTime occurredAtUtc,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"""
            INSERT INTO {OutcomesTable} (
                outcome_id, reservation_id, idempotency_key, outcome_fingerprint,
                outcome_kind, provider_outcome, actual_cost_known, actual_provider_cost_usd, created_at_utc)
            VALUES (
                @outcome_id, @reservation_id, @idempotency_key, @fingerprint,
                @kind, @provider_outcome, @actual_cost_known, @actual_cost, @now)
            """);
        Add(command, "outcome_id", NpgsqlDbType.Uuid, Guid.NewGuid());
        Add(command, "reservation_id", NpgsqlDbType.Uuid, reservationId);
        Add(command, "idempotency_key", NpgsqlDbType.Varchar, idempotencyKey);
        Add(command, "fingerprint", NpgsqlDbType.Text, fingerprint);
        Add(command, "kind", NpgsqlDbType.Smallint, (short)kind);
        Add(command, "provider_outcome", NpgsqlDbType.Smallint, outcome is null ? DBNull.Value : (short)outcome.Value);
        Add(command, "actual_cost_known", NpgsqlDbType.Boolean, actualCostKnown);
        Add(command, "actual_cost", NpgsqlDbType.Numeric, actualProviderCostUsd is null ? DBNull.Value : actualProviderCostUsd.Value);
        Add(command, "now", NpgsqlDbType.TimestampTz, occurredAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateOutcomeStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid reservationId,
        PublicFreeTierReservationState state,
        PublicFreeTierProviderOutcome outcome,
        bool actualCostKnown,
        decimal? actualProviderCostUsd,
        Guid principalUserId,
        DateTime updatedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"""
            UPDATE {ReservationsTable}
            SET state = @state,
                provider_outcome = @provider_outcome,
                actual_cost_known = @actual_cost_known,
                actual_provider_cost_usd = @actual_cost,
                updated_at_utc = @now
            WHERE reservation_id = @reservation_id AND user_id = @user_id
            """);
        Add(command, "state", NpgsqlDbType.Smallint, (short)state);
        Add(command, "provider_outcome", NpgsqlDbType.Smallint, (short)outcome);
        Add(command, "actual_cost_known", NpgsqlDbType.Boolean, actualCostKnown);
        Add(command, "actual_cost", NpgsqlDbType.Numeric, actualProviderCostUsd is null ? DBNull.Value : actualProviderCostUsd.Value);
        Add(command, "now", NpgsqlDbType.TimestampTz, updatedAtUtc);
        Add(command, "reservation_id", NpgsqlDbType.Uuid, reservationId);
        Add(command, "user_id", NpgsqlDbType.Uuid, principalUserId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<T> InTransactionAsync<T>(
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(_db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
            throw new InvalidOperationException("The durable public Free spend ledger requires PostgreSQL.");

        await _db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var efTransaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            var connection = (NpgsqlConnection)_db.Database.GetDbConnection();
            var transaction = (NpgsqlTransaction)efTransaction.GetDbTransaction();
            var result = await operation(connection, transaction);
            await efTransaction.CommitAsync(cancellationToken);
            return result;
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    private static PublicFreeTierExposureSnapshot EmptySnapshot(
        PublicFreeTierAdmissionRequest request,
        DateTimeOffset now)
    {
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        return new PublicFreeTierExposureSnapshot(
            request.UserId,
            request.WorkspaceId,
            now,
            day,
            UtcIsoWeekStart(day),
            new DateOnly(day.Year, day.Month, 1),
            0,
            0,
            0m,
            0m,
            0m,
            0m,
            0m,
            0m,
            0);
    }

    private static string RequestFingerprint(PublicFreeTierAdmissionRequest request) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));

    private static string OutcomeFingerprint(
        ReservationOutcomeKind kind,
        PublicFreeTierProviderOutcome? outcome,
        bool actualCostKnown,
        decimal? actualProviderCostUsd,
        string? receiptEvidenceFingerprint = null) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new OutcomePayload(
                (short)kind,
                outcome is null ? null : (short)outcome.Value,
                actualCostKnown,
                actualProviderCostUsd,
                receiptEvidenceFingerprint))));

    private static string UnverifiedReceiptKey(
        Guid reservationId,
        string? dispatchIdempotencyKey,
        PublicFreeTierFinalProviderReceipt? receipt,
        PublicFreeTierProviderOutcome outcome)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            ReservationId = reservationId,
            DispatchIdempotencyKey = dispatchIdempotencyKey,
            Receipt = receipt,
            Outcome = (short)outcome,
        })));
        return $"unverified-receipt:{fingerprint}";
    }

    private static bool ValidIdempotencyKey(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 200;

    private static PublicFreeTierReservationResult Denied(PublicFreeTierAdmissionDecision decision) =>
        new(false, null, false, decision, PublicFreeTierReservationState.None);

    private static string DispatchDeniedCode(PublicFreeTierReservationState state) => state switch
    {
        PublicFreeTierReservationState.ReconciliationRequired => "RECONCILIATION_REQUIRED",
        PublicFreeTierReservationState.Settled => "RESERVATION_ALREADY_SETTLED",
        PublicFreeTierReservationState.Released => "RESERVATION_ALREADY_RELEASED",
        _ => "RESERVATION_NOT_DISPATCHABLE",
    };

    private static PublicFreeTierReservationState ReadReservationState(short value)
    {
        var state = (PublicFreeTierReservationState)value;
        if (!Enum.IsDefined(state) || state is PublicFreeTierReservationState.None)
            throw new InvalidOperationException("The durable public Free reservation has an invalid state.");
        return state;
    }

    private static int CountAsInt(long count) => checked((int)count);

    private static DateOnly UtcIsoWeekStart(DateOnly day)
    {
        var daysSinceMonday = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-daysSinceMonday);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static void Add(NpgsqlCommand command, string name, NpgsqlDbType type, object value) =>
        command.Parameters.Add(name, type).Value = value;

    private DateTime UtcNowForPostgres() => _clock.GetUtcNow().UtcDateTime;

    private sealed record TrustedAccountFacts(bool IsActive, bool EmailConfirmed);
    private sealed record ExistingReservation(Guid Id, string RequestFingerprint, PublicFreeTierReservationState State);
    private sealed record ReservationScope(Guid UserId, Guid WorkspaceId);
    private sealed record ReservationForUpdate(PublicFreeTierReservationState State, string? DispatchKey);
    private sealed record OutcomePayload(
        short Kind,
        short? Outcome,
        bool ActualCostKnown,
        decimal? ActualProviderCostUsd,
        string? ReceiptEvidenceFingerprint);

    private enum ReservationOutcomeKind : short
    {
        Provider = 1,
        Release = 2,
    }
}

/// <summary>
/// #699's ledger contract bound to one authenticated principal. It overwrites every caller-supplied
/// identity/eligibility/plan fact and leaves only server-derived route and pricing inputs intact.
/// </summary>
public sealed class PrincipalBoundPublicFreeTierSpendLedger : IPublicFreeTierSpendLedger, IPublicFreeTierFinalReceiptLedger
{
    private readonly NpgsqlPublicFreeTierSpendLedger _owner;
    private readonly bool _authenticated;
    private readonly Guid _userId;

    internal PrincipalBoundPublicFreeTierSpendLedger(
        NpgsqlPublicFreeTierSpendLedger owner,
        bool authenticated,
        Guid userId)
    {
        _owner = owner;
        _authenticated = authenticated;
        _userId = userId;
    }

    public PublicFreeTierAdmissionRequest CreateAdmissionRequest(PublicFreeTierServerAdmissionIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return intent.ToAdmissionRequest() with
        {
            IsAuthenticated = _authenticated,
            UserId = _userId,
        };
    }

    public Task<PublicFreeTierReservationResult> TryReserveBeforeProviderCallAsync(
        PublicFreeTierAdmissionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var boundRequest = request with
        {
            IsAuthenticated = _authenticated,
            UserId = _userId,
            AccountIsActive = false,
            EmailIsConfirmed = false,
            WorkspaceIsActive = false,
            IsWorkspaceMember = false,
            Plan = PublicFreeTierPlan.Unknown,
        };
        return _owner.TryReserveAsync(boundRequest, cancellationToken);
    }

    public Task<PublicFreeTierDispatchAuthorizationResult> TryAuthorizeProviderDispatchAsync(
        Guid reservationId,
        string dispatchIdempotencyKey,
        CancellationToken cancellationToken = default) =>
        _owner.AuthorizeDispatchAsync(_userId, reservationId, dispatchIdempotencyKey, cancellationToken);

    public Task<PublicFreeTierSettlementResult> RecordProviderOutcomeAsync(
        Guid reservationId,
        string completionIdempotencyKey,
        PublicFreeTierProviderOutcome outcome,
        bool actualCostKnown,
        decimal? actualProviderCostUsd,
        CancellationToken cancellationToken = default) =>
        _owner.RecordOutcomeAsync(
            _userId,
            reservationId,
            completionIdempotencyKey,
            outcome,
            actualCostKnown,
            actualProviderCostUsd,
            cancellationToken);

    public Task<PublicFreeTierSettlementResult> RecordFinalProviderReceiptAsync(
        Guid reservationId,
        string dispatchIdempotencyKey,
        PublicFreeTierProviderOutcome outcome,
        PublicFreeTierFinalProviderReceipt? receipt,
        CancellationToken cancellationToken = default) =>
        _owner.RecordFinalProviderReceiptAsync(
            _userId,
            reservationId,
            dispatchIdempotencyKey,
            outcome,
            receipt,
            cancellationToken);

    public Task<PublicFreeTierSettlementResult> ReleaseUndispatchedAsync(
        Guid reservationId,
        string completionIdempotencyKey,
        CancellationToken cancellationToken = default) =>
        _owner.ReleaseAsync(_userId, reservationId, completionIdempotencyKey, cancellationToken);
}
