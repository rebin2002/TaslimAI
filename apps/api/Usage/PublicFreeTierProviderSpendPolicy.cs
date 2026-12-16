namespace Taslim.Api.Usage;

/// <summary>
/// A server-classified capability. Callers must derive this from the API route/job type;
/// it must never be accepted from a query string or request body.
/// </summary>
public enum PublicFreeTierCapability
{
    Unspecified = 0,
    TextChat = 1,
    LowCostResearchLookup = 2,
    ImageGeneration = 20,
    VideoGeneration = 21,
    VoiceGeneration = 22,
    MusicGeneration = 23,
    ShortFormClipGeneration = 24,
    BackgroundProviderJob = 25,
    OtherProviderRoute = 100,
}

public enum PublicFreeTierPlan
{
    Unknown = 0,
    Free = 1,
    Paid = 2,
}

public enum PublicFreeTierProviderOutcome
{
    Succeeded = 1,
    Failed = 2,
    CancelledAfterDispatch = 3,
}

/// <summary>
/// Trusted provider-adapter evidence for the final cost of exactly one authorized dispatch.
/// The receipt is internal server data; it must never be accepted from a client payload.
/// </summary>
public sealed record PublicFreeTierFinalProviderReceipt(
    Guid ReservationId,
    string DispatchIdempotencyKey,
    string ReceiptId,
    string Currency,
    decimal ActualProviderCostUsd,
    bool IsFinal);

public sealed record PublicFreeTierProviderDispatchContext(
    Guid ReservationId,
    string DispatchIdempotencyKey);

/// <summary>Lifecycle state of one provider-attempt exposure reservation.</summary>
public enum PublicFreeTierReservationState
{
    None = 0,
    Reserved = 1,
    Dispatched = 2,
    ReconciliationRequired = 3,
    Settled = 4,
    Released = 5,
}

/// <summary>
/// Conservative defaults for the public free tier. Enabled is intentionally false: a
/// deployment must explicitly enable this only after the durable gate is integrated and
/// independently reviewed. Turning the option off makes Evaluate deny, never allow.
/// </summary>
public sealed class PublicFreeTierPolicyOptions
{
    public bool Enabled { get; set; }
    public bool RequireVerifiedPhone { get; set; }
    public bool RequireConfirmedEmail { get; set; } = true;
    public int MaxChatMessagesPerUserPerUtcDay { get; set; } = 3;
    public int MaxChatMessagesPerUserPerUtcWeek { get; set; } = 10;
    public int MaxInputTokens { get; set; } = 2_000;
    public int MaxOutputTokens { get; set; } = 512;
    public int MaxExposureSnapshotAgeSeconds { get; set; } = 15;

    // All amounts are estimated provider exposure in USD, including live reservations.
    public decimal MaxProviderSpendPerUserPerUtcDayUsd { get; set; } = 0.10m;
    public decimal MaxProviderSpendPerUserPerUtcMonthUsd { get; set; } = 0.50m;
    public decimal MaxProviderSpendPerWorkspacePerUtcDayUsd { get; set; } = 0.25m;
    public decimal MaxProviderSpendPerWorkspacePerUtcMonthUsd { get; set; } = 1.00m;
    public decimal MaxGlobalProviderSpendPerUtcDayUsd { get; set; } = 1.00m;
    public decimal MaxGlobalProviderSpendPerUtcMonthUsd { get; set; } = 5.00m;

    /// <summary>
    /// Only text chat is approved by default. Add another capability only after its pricing,
    /// token/resource bounds, routes, and tests have been reviewed. Media/jobs remain denied.
    /// </summary>
    public HashSet<PublicFreeTierCapability> AllowedCapabilities { get; set; } =
        new() { PublicFreeTierCapability.TextChat };
}

/// <summary>
/// Internal admission facts. The integration layer must create these from the authenticated
/// principal, canonical plan/billing state, and server-side workspace authorization. Never
/// bind this record directly from an HTTP payload.
/// </summary>
public sealed record PublicFreeTierAdmissionRequest(
    bool IsAuthenticated,
    Guid UserId,
    Guid WorkspaceId,
    bool AccountIsActive,
    bool EmailIsConfirmed,
    bool WorkspaceIsActive,
    bool IsWorkspaceMember,
    PublicFreeTierPlan Plan,
    PublicFreeTierCapability Capability,
    int InputTokens,
    int MaxOutputTokens,
    decimal? EstimatedProviderCostUsd,
    string Currency,
    string? PricingVersion,
    string IdempotencyKey);

/// <summary>
/// Snapshot returned only by the internal durable-ledger adapter. Every spend value includes
/// settled provider exposure and outstanding reservations. User message/spend counters are
/// aggregated across all of that user's workspaces; global counters include every free user.
/// Window keys and capture time are UTC. This snapshot is for policy evaluation only: the
/// adapter must re-read and reserve atomically in the same durable transaction.
/// </summary>
public sealed record PublicFreeTierExposureSnapshot(
    Guid UserId,
    Guid WorkspaceId,
    DateTimeOffset CapturedAtUtc,
    DateOnly UtcDay,
    DateOnly UtcIsoWeekStart,
    DateOnly UtcMonthStart,
    int UserMessagesForUtcDay,
    int UserMessagesForUtcWeek,
    decimal UserProviderExposureForUtcDayUsd,
    decimal UserProviderExposureForUtcMonthUsd,
    decimal WorkspaceProviderExposureForUtcDayUsd,
    decimal WorkspaceProviderExposureForUtcMonthUsd,
    decimal GlobalProviderExposureForUtcDayUsd,
    decimal GlobalProviderExposureForUtcMonthUsd,
    int UnknownProviderCostEntries);

/// <summary>HTTP-facing result for a future API adapter; no customer credit balance is involved.</summary>
public sealed record PublicFreeTierAdmissionDecision(
    bool Allowed,
    int StatusCode,
    string Code,
    string Message,
    DateTimeOffset? RetryAfterUtc = null)
{
    public static PublicFreeTierAdmissionDecision Allow() =>
        new(true, 200, "PUBLIC_FREE_TIER_ADMITTED", "The request is within the public free-tier policy.");

    public static PublicFreeTierAdmissionDecision Deny(
        int statusCode,
        string code,
        string message,
        DateTimeOffset? retryAfterUtc = null) =>
        new(false, statusCode, code, message, retryAfterUtc);
}

/// <summary>
/// Pure admission rules used by the runtime admission filter and durable spend ledger. The
/// default remains disabled, and Free requests are rejected before provider dispatch until each
/// route has a verified final-receipt source and approved qualification DDL.
/// </summary>
public static class PublicFreeTierPolicy
{
    public static PublicFreeTierAdmissionDecision Evaluate(
        PublicFreeTierAdmissionRequest request,
        PublicFreeTierExposureSnapshot snapshot,
        PublicFreeTierPolicyOptions options,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);

        nowUtc = nowUtc.ToUniversalTime();
        if (!options.Enabled)
            return Deny(503, "PUBLIC_FREE_TIER_FIREWALL_DISABLED", "Public free AI is temporarily unavailable.");
        if (!IsValid(options))
            return Deny(503, "PUBLIC_FREE_TIER_POLICY_MISCONFIGURED", "Public free AI is temporarily unavailable.");

        if (!request.IsAuthenticated)
            return Deny(401, "PUBLIC_FREE_TIER_AUTHENTICATION_REQUIRED", "Sign in to use free AI.");
        if (request.UserId == Guid.Empty || request.WorkspaceId == Guid.Empty || !request.AccountIsActive)
            return Deny(403, "PUBLIC_FREE_TIER_ACCOUNT_NOT_ELIGIBLE", "This account is not eligible for free AI.");
        if (options.RequireConfirmedEmail && !request.EmailIsConfirmed)
            return Deny(403, "PUBLIC_FREE_TIER_EMAIL_CONFIRMATION_REQUIRED", "Confirm your email before using free AI.");
        if (!request.WorkspaceIsActive || !request.IsWorkspaceMember)
            return Deny(403, "PUBLIC_FREE_TIER_WORKSPACE_ACCESS_DENIED", "This workspace is not available to your account.");
        if (request.Plan != PublicFreeTierPlan.Free)
            return Deny(403, "PUBLIC_FREE_TIER_PLAN_REQUIRED", "This access policy is for authenticated free-plan users only.");
        if (!Enum.IsDefined(request.Capability)
            || request.Capability == PublicFreeTierCapability.Unspecified
            || request.Capability is not (PublicFreeTierCapability.TextChat or PublicFreeTierCapability.LowCostResearchLookup)
            || !options.AllowedCapabilities.Contains(request.Capability))
            return Deny(403, "PUBLIC_FREE_TIER_CAPABILITY_NOT_ENABLED", "This AI capability is not available on the free plan.");

        if (request.InputTokens < 0 || request.MaxOutputTokens < 1)
            return Deny(400, "PUBLIC_FREE_TIER_INVALID_TOKEN_BUDGET", "The request token budget is invalid.");
        if (request.InputTokens > options.MaxInputTokens || request.MaxOutputTokens > options.MaxOutputTokens)
            return Deny(413, "PUBLIC_FREE_TIER_TOKEN_LIMIT_EXCEEDED", "This request exceeds the free-plan token limit.");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
            return Deny(400, "PUBLIC_FREE_TIER_IDEMPOTENCY_KEY_REQUIRED", "The request could not be admitted safely.");

        if (!string.Equals(request.Currency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase)
            || !request.EstimatedProviderCostUsd.HasValue
            || request.EstimatedProviderCostUsd.Value <= 0m
            || string.IsNullOrWhiteSpace(request.PricingVersion))
            return Deny(503, "PUBLIC_FREE_TIER_PRICE_UNAVAILABLE", "This AI request is unavailable because its provider cost cannot be verified.");

        if (snapshot.UserId != request.UserId || snapshot.WorkspaceId != request.WorkspaceId)
            return Deny(503, "PUBLIC_FREE_TIER_ACCOUNTING_SCOPE_MISMATCH", "Free AI usage could not be verified safely.");

        var snapshotAge = nowUtc - snapshot.CapturedAtUtc.ToUniversalTime();
        if (snapshotAge < TimeSpan.Zero || snapshotAge > TimeSpan.FromSeconds(options.MaxExposureSnapshotAgeSeconds))
            return Deny(503, "PUBLIC_FREE_TIER_ACCOUNTING_SNAPSHOT_STALE", "Free AI usage could not be verified safely.");

        var today = DateOnly.FromDateTime(nowUtc.UtcDateTime);
        var weekStart = UtcIsoWeekStart(today);
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        if (snapshot.UtcDay != today || snapshot.UtcIsoWeekStart != weekStart || snapshot.UtcMonthStart != monthStart)
            return Deny(503, "PUBLIC_FREE_TIER_ACCOUNTING_WINDOW_MISMATCH", "Free AI usage could not be verified safely.");

        if (snapshot.UnknownProviderCostEntries > 0)
            return Deny(503, "PUBLIC_FREE_TIER_UNKNOWN_PROVIDER_EXPOSURE", "Free AI is paused while provider usage is reconciled.");
        if (snapshot.UnknownProviderCostEntries < 0
            || snapshot.UserMessagesForUtcDay < 0
            || snapshot.UserMessagesForUtcWeek < 0
            || HasNegativeExposure(snapshot))
            return Deny(503, "PUBLIC_FREE_TIER_ACCOUNTING_DATA_INVALID", "Free AI usage could not be verified safely.");

        if (snapshot.UserMessagesForUtcDay >= options.MaxChatMessagesPerUserPerUtcDay)
            return Deny(429, "PUBLIC_FREE_TIER_DAILY_MESSAGE_LIMIT", "You have reached today's free AI message limit.", NextUtcDay(nowUtc));
        if (snapshot.UserMessagesForUtcWeek >= options.MaxChatMessagesPerUserPerUtcWeek)
            return Deny(429, "PUBLIC_FREE_TIER_WEEKLY_MESSAGE_LIMIT", "You have reached this week's free AI message limit.", NextUtcIsoWeek(nowUtc));

        var estimatedCost = request.EstimatedProviderCostUsd.Value;
        var userDaily = CheckCap(snapshot.UserProviderExposureForUtcDayUsd, estimatedCost, options.MaxProviderSpendPerUserPerUtcDayUsd,
            "PUBLIC_FREE_TIER_USER_DAILY_SPEND_LIMIT", "Today's free AI budget has been reached.", NextUtcDay(nowUtc));
        if (userDaily is not null) return userDaily;
        var userMonthly = CheckCap(snapshot.UserProviderExposureForUtcMonthUsd, estimatedCost, options.MaxProviderSpendPerUserPerUtcMonthUsd,
            "PUBLIC_FREE_TIER_USER_MONTHLY_SPEND_LIMIT", "This month's free AI budget has been reached.", NextUtcMonth(nowUtc));
        if (userMonthly is not null) return userMonthly;
        var workspaceDaily = CheckCap(snapshot.WorkspaceProviderExposureForUtcDayUsd, estimatedCost, options.MaxProviderSpendPerWorkspacePerUtcDayUsd,
            "PUBLIC_FREE_TIER_WORKSPACE_DAILY_SPEND_LIMIT", "Today's free AI workspace budget has been reached.", NextUtcDay(nowUtc));
        if (workspaceDaily is not null) return workspaceDaily;
        var workspaceMonthly = CheckCap(snapshot.WorkspaceProviderExposureForUtcMonthUsd, estimatedCost, options.MaxProviderSpendPerWorkspacePerUtcMonthUsd,
            "PUBLIC_FREE_TIER_WORKSPACE_MONTHLY_SPEND_LIMIT", "This month's free AI workspace budget has been reached.", NextUtcMonth(nowUtc));
        if (workspaceMonthly is not null) return workspaceMonthly;
        var globalDaily = CheckCap(snapshot.GlobalProviderExposureForUtcDayUsd, estimatedCost, options.MaxGlobalProviderSpendPerUtcDayUsd,
            "PUBLIC_FREE_TIER_GLOBAL_DAILY_SPEND_LIMIT", "Free AI is temporarily paused after today's provider budget was reached.", NextUtcDay(nowUtc));
        if (globalDaily is not null) return globalDaily;
        var globalMonthly = CheckCap(snapshot.GlobalProviderExposureForUtcMonthUsd, estimatedCost, options.MaxGlobalProviderSpendPerUtcMonthUsd,
            "PUBLIC_FREE_TIER_GLOBAL_MONTHLY_SPEND_LIMIT", "Free AI is temporarily paused after this month's provider budget was reached.", NextUtcMonth(nowUtc));
        if (globalMonthly is not null) return globalMonthly;

        return PublicFreeTierAdmissionDecision.Allow();
    }

    private static bool IsValid(PublicFreeTierPolicyOptions options) =>
        options.MaxChatMessagesPerUserPerUtcDay > 0
        && options.MaxChatMessagesPerUserPerUtcWeek >= options.MaxChatMessagesPerUserPerUtcDay
        && options.MaxInputTokens > 0
        && options.MaxOutputTokens > 0
        && options.MaxExposureSnapshotAgeSeconds > 0
        && options.MaxProviderSpendPerUserPerUtcDayUsd > 0m
        && options.MaxProviderSpendPerUserPerUtcMonthUsd > 0m
        && options.MaxProviderSpendPerWorkspacePerUtcDayUsd > 0m
        && options.MaxProviderSpendPerWorkspacePerUtcMonthUsd > 0m
        && options.MaxGlobalProviderSpendPerUtcDayUsd > 0m
        && options.MaxGlobalProviderSpendPerUtcMonthUsd > 0m
        && options.AllowedCapabilities is not null
        && !options.AllowedCapabilities.Contains(PublicFreeTierCapability.Unspecified);

    private static bool HasNegativeExposure(PublicFreeTierExposureSnapshot snapshot) =>
        snapshot.UserProviderExposureForUtcDayUsd < 0m
        || snapshot.UserProviderExposureForUtcMonthUsd < 0m
        || snapshot.WorkspaceProviderExposureForUtcDayUsd < 0m
        || snapshot.WorkspaceProviderExposureForUtcMonthUsd < 0m
        || snapshot.GlobalProviderExposureForUtcDayUsd < 0m
        || snapshot.GlobalProviderExposureForUtcMonthUsd < 0m;

    private static PublicFreeTierAdmissionDecision? CheckCap(
        decimal usedUsd,
        decimal requestedUsd,
        decimal limitUsd,
        string code,
        string message,
        DateTimeOffset retryAfterUtc)
    {
        // Subtraction avoids decimal addition overflow when the accounting store is corrupt.
        if (usedUsd > limitUsd || requestedUsd > limitUsd - usedUsd)
            return Deny(429, code, message, retryAfterUtc);
        return null;
    }

    private static PublicFreeTierAdmissionDecision Deny(
        int statusCode,
        string code,
        string message,
        DateTimeOffset? retryAfterUtc = null) =>
        PublicFreeTierAdmissionDecision.Deny(statusCode, code, message, retryAfterUtc);

    private static DateOnly UtcIsoWeekStart(DateOnly day)
    {
        var daysSinceMonday = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-daysSinceMonday);
    }

    private static DateTimeOffset NextUtcDay(DateTimeOffset nowUtc) =>
        new DateTimeOffset(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, TimeSpan.Zero).AddDays(1);

    private static DateTimeOffset NextUtcIsoWeek(DateTimeOffset nowUtc)
    {
        var today = DateOnly.FromDateTime(nowUtc.UtcDateTime);
        return new DateTimeOffset(UtcIsoWeekStart(today).AddDays(7).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }

    private static DateTimeOffset NextUtcMonth(DateTimeOffset nowUtc) =>
        new DateTimeOffset(new DateOnly(nowUtc.Year, nowUtc.Month, 1).AddMonths(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}

/// <summary>
/// Provider-cost reservation boundary for server admission. Implementations must be durable and
/// cross-replica atomic: read all applicable user/workspace/global windows,
/// evaluate this policy, and persist the idempotent reservation in one transaction. A reservation
/// only holds exposure; neither Reserved nor Decision.Allowed authorizes a provider call. The
/// successful one-shot TryAuthorizeProviderDispatchAsync transition is the only dispatch permit.
/// An in-memory limiter or a caller-supplied snapshot is not sufficient.
/// </summary>
public interface IPublicFreeTierSpendLedger
{
    Task<PublicFreeTierReservationResult> TryReserveBeforeProviderCallAsync(
        PublicFreeTierAdmissionRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically transitions an undispatched reservation to Dispatched. Only a successful
    /// DispatchAuthorized result permits one provider invocation; a replay, race loser, or
    /// terminal state must never authorize dispatch again. Persist this transition before I/O.
    /// </summary>
    Task<PublicFreeTierDispatchAuthorizationResult> TryAuthorizeProviderDispatchAsync(
        Guid reservationId,
        string dispatchIdempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PublicFreeTierSettlementResult> RecordProviderOutcomeAsync(
        Guid reservationId,
        string completionIdempotencyKey,
        PublicFreeTierProviderOutcome outcome,
        bool actualCostKnown,
        decimal? actualProviderCostUsd,
        CancellationToken cancellationToken = default);

    /// <summary>Release estimated exposure only when the provider request is proven never dispatched.</summary>
    Task<PublicFreeTierSettlementResult> ReleaseUndispatchedAsync(
        Guid reservationId,
        string completionIdempotencyKey,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Receipt-aware settlement. Durable implementations also verify that the receipt's dispatch
/// key is the one already persisted by the Reserved-to-Dispatched transition.
/// </summary>
public interface IPublicFreeTierFinalReceiptLedger
{
    Task<PublicFreeTierSettlementResult> RecordFinalProviderReceiptAsync(
        Guid reservationId,
        string dispatchIdempotencyKey,
        PublicFreeTierProviderOutcome outcome,
        PublicFreeTierFinalProviderReceipt? receipt,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Reserved indicates a live exposure hold, not dispatch permission. Use only the separate
/// dispatch-authorization result to decide whether one provider call may be made.
/// </summary>
public sealed record PublicFreeTierReservationResult(
    bool Reserved,
    Guid? ReservationId,
    bool IsIdempotentReplay,
    PublicFreeTierAdmissionDecision Decision,
    PublicFreeTierReservationState State = PublicFreeTierReservationState.None);

/// <summary>One-shot result of the atomic Reserved-to-Dispatched state transition.</summary>
public sealed record PublicFreeTierDispatchAuthorizationResult(
    bool DispatchAuthorized,
    bool IsIdempotentReplay,
    PublicFreeTierReservationState State,
    string Code);

public sealed record PublicFreeTierSettlementResult(
    bool Applied,
    bool IsIdempotentReplay,
    bool ReconciliationRequired,
    string Code);

/// <summary>Outcome returned by one physical provider invocation to the dispatch gate.</summary>
public sealed record PublicFreeTierProviderCallResult<T>(
    T Value,
    PublicFreeTierProviderOutcome Outcome,
    bool ActualCostKnown,
    decimal? ActualProviderCostUsd,
    PublicFreeTierFinalProviderReceipt? FinalReceipt = null);

/// <summary>Provider-free observable result of the reserve-authorize-dispatch-settle sequence.</summary>
public sealed record PublicFreeTierGuardedDispatchResult<T>(
    bool ProviderInvoked,
    bool OutcomeRecorded,
    bool ReconciliationRequired,
    T? Value,
    string Code);

/// <summary>
/// Safe composition for a future route/worker integration. A policy Allow decision or a held
/// reservation alone never reaches the provider: this gate requires a fresh non-replay hold and
/// a fresh one-shot Reserved-to-Dispatched authorization. Each physical retry/fallback must call
/// this method with its own stable attempt keys. This type is deliberately not registered or
/// wired to production routes in this owner-safe change.
/// </summary>
public sealed class PublicFreeTierProviderDispatchGate(IPublicFreeTierSpendLedger ledger)
{
    public Task<PublicFreeTierGuardedDispatchResult<T>> ExecuteAsync<T>(
        PublicFreeTierAdmissionRequest request,
        string dispatchIdempotencyKey,
        string completionIdempotencyKey,
        Func<CancellationToken, Task<PublicFreeTierProviderCallResult<T>>> providerCall,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providerCall);
        return ExecuteCoreAsync(
            request,
            dispatchIdempotencyKey,
            completionIdempotencyKey,
            (_, _, token) => providerCall(token),
            cancellationToken);
    }

    public Task<PublicFreeTierGuardedDispatchResult<T>> ExecuteWithDispatchContextAsync<T>(
        PublicFreeTierAdmissionRequest request,
        string dispatchIdempotencyKey,
        string completionIdempotencyKey,
        Func<PublicFreeTierProviderDispatchContext, CancellationToken, Task<PublicFreeTierProviderCallResult<T>>> providerCall,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providerCall);
        return ExecuteCoreAsync(
            request,
            dispatchIdempotencyKey,
            completionIdempotencyKey,
            (reservationId, dispatchKey, token) => providerCall(
                new PublicFreeTierProviderDispatchContext(reservationId, dispatchKey),
                token),
            cancellationToken);
    }

    private async Task<PublicFreeTierGuardedDispatchResult<T>> ExecuteCoreAsync<T>(
        PublicFreeTierAdmissionRequest request,
        string dispatchIdempotencyKey,
        string completionIdempotencyKey,
        Func<Guid, string, CancellationToken, Task<PublicFreeTierProviderCallResult<T>>> providerCall,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(providerCall);
        if (string.IsNullOrWhiteSpace(dispatchIdempotencyKey) || dispatchIdempotencyKey.Length > 200
            || string.IsNullOrWhiteSpace(completionIdempotencyKey) || completionIdempotencyKey.Length > 200)
            return Blocked<T>("PUBLIC_FREE_TIER_IDEMPOTENCY_KEY_REQUIRED");

        PublicFreeTierReservationResult? reservation;
        try
        {
            reservation = await ledger.TryReserveBeforeProviderCallAsync(request, cancellationToken);
        }
        catch (Exception)
        {
            return Blocked<T>("PUBLIC_FREE_TIER_LEDGER_UNAVAILABLE");
        }

        if (reservation is null || !reservation.Reserved || reservation.IsIdempotentReplay
            || reservation.ReservationId is not { } reservationId
            || reservation.State != PublicFreeTierReservationState.Reserved
            || reservation.Decision is not { Allowed: true })
        {
            var code = reservation?.Decision is { Allowed: false } decision
                ? decision.Code
                : reservation?.IsIdempotentReplay == true
                    ? "PUBLIC_FREE_TIER_RESERVATION_REPLAY"
                    : "PUBLIC_FREE_TIER_RESERVATION_REQUIRED";
            return Blocked<T>(code);
        }

        PublicFreeTierDispatchAuthorizationResult? authorization;
        try
        {
            authorization = await ledger.TryAuthorizeProviderDispatchAsync(
                reservationId,
                dispatchIdempotencyKey,
                cancellationToken);
        }
        catch (Exception)
        {
            return Blocked<T>("PUBLIC_FREE_TIER_DISPATCH_AUTHORIZATION_UNAVAILABLE");
        }

        if (authorization is null || !authorization.DispatchAuthorized || authorization.IsIdempotentReplay
            || authorization.State != PublicFreeTierReservationState.Dispatched)
            return Blocked<T>(authorization?.Code ?? "PUBLIC_FREE_TIER_DISPATCH_NOT_AUTHORIZED");

        PublicFreeTierProviderCallResult<T>? providerResult;
        try
        {
            providerResult = await providerCall(reservationId, dispatchIdempotencyKey, cancellationToken);
        }
        catch (Exception exception)
        {
            await TryRecordUnknownOutcomeAsync(
                reservationId,
                completionIdempotencyKey,
                exception is OperationCanceledException
                    ? PublicFreeTierProviderOutcome.CancelledAfterDispatch
                    : PublicFreeTierProviderOutcome.Failed);
            return new(true, false, true, default, "PUBLIC_FREE_TIER_PROVIDER_OUTCOME_UNKNOWN");
        }

        if (providerResult is null || !Enum.IsDefined(providerResult.Outcome)
            || (providerResult.ActualCostKnown
                ? !providerResult.ActualProviderCostUsd.HasValue || providerResult.ActualProviderCostUsd.Value < 0m
                : providerResult.ActualProviderCostUsd.HasValue))
        {
            await TryRecordUnknownOutcomeAsync(
                reservationId,
                completionIdempotencyKey,
                PublicFreeTierProviderOutcome.Failed);
            return new(true, false, true, default, "PUBLIC_FREE_TIER_PROVIDER_COST_INVALID");
        }

        var receiptMatchesDispatch = providerResult.ActualCostKnown
            && IsMatchingFinalReceipt(
                providerResult.FinalReceipt,
                reservationId,
                dispatchIdempotencyKey,
                providerResult.ActualProviderCostUsd!.Value);
        var actualCostKnown = providerResult.ActualCostKnown && receiptMatchesDispatch;
        PublicFreeTierSettlementResult? settlement;
        try
        {
            // Persist outcome even if the client disconnected after the provider may have run.
            if (actualCostKnown && ledger is IPublicFreeTierFinalReceiptLedger receiptLedger)
            {
                settlement = await receiptLedger.RecordFinalProviderReceiptAsync(
                    reservationId,
                    dispatchIdempotencyKey,
                    providerResult.Outcome,
                    providerResult.FinalReceipt,
                    CancellationToken.None);
            }
            else
            {
                settlement = await ledger.RecordProviderOutcomeAsync(
                    reservationId,
                    completionIdempotencyKey,
                    providerResult.Outcome,
                    actualCostKnown,
                    actualCostKnown ? providerResult.ActualProviderCostUsd : null,
                    CancellationToken.None);
            }
        }
        catch (Exception)
        {
            // The durable Dispatched hold remains conservative if reconciliation storage fails.
            return new(true, false, true, default, "PUBLIC_FREE_TIER_OUTCOME_RECORD_FAILED");
        }

        if (settlement is null || !settlement.Applied || settlement.IsIdempotentReplay)
            return new(true, false, true, default, settlement?.Code ?? "PUBLIC_FREE_TIER_SETTLEMENT_REJECTED");

        return new(
            true,
            true,
            settlement.ReconciliationRequired,
            providerResult.Value,
            settlement.ReconciliationRequired ? "PUBLIC_FREE_TIER_RECONCILIATION_REQUIRED" : "PUBLIC_FREE_TIER_SETTLED");
    }

    private async Task TryRecordUnknownOutcomeAsync(
        Guid reservationId,
        string completionIdempotencyKey,
        PublicFreeTierProviderOutcome outcome)
    {
        try
        {
            await ledger.RecordProviderOutcomeAsync(
                reservationId,
                completionIdempotencyKey,
                outcome,
                actualCostKnown: false,
                actualProviderCostUsd: null,
                cancellationToken: CancellationToken.None);
        }
        catch (Exception)
        {
            // Never release a possibly dispatched hold when outcome persistence is unavailable.
        }
    }

    private static bool IsMatchingFinalReceipt(
        PublicFreeTierFinalProviderReceipt? receipt,
        Guid reservationId,
        string dispatchIdempotencyKey,
        decimal actualProviderCostUsd) =>
        receipt is not null
        && receipt.IsFinal
        && receipt.ReservationId == reservationId
        && string.Equals(receipt.DispatchIdempotencyKey, dispatchIdempotencyKey, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(receipt.ReceiptId)
        && receipt.ReceiptId.Length <= 160
        && string.Equals(receipt.Currency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase)
        && receipt.ActualProviderCostUsd >= 0m
        && receipt.ActualProviderCostUsd == actualProviderCostUsd;

    private static PublicFreeTierGuardedDispatchResult<T> Blocked<T>(string code) =>
        new(false, false, false, default, code);
}
