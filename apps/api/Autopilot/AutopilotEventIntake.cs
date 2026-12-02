using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Persistence;

namespace Taslim.Api.Autopilot;

public sealed record AutopilotIntakeRequest(
    string? SignatureHeader,
    string? TimestampHeader,
    string PayloadJson,
    string SourceSystem,
    string ExternalEventId,
    string EventType,
    string? RequestId = null,
    string? SignatureVersion = null,
    byte[]? RawBody = null,
    string? HttpMethod = null,
    string? HttpPath = null);

public sealed record AutopilotIntakeResult(string Outcome, Guid? EventId, string? Reason);

public static class AutopilotIntakeOutcomes
{
    public const string Accepted = "accepted";
    public const string Duplicate = "duplicate";
    public const string RejectedUnsigned = "rejected_unsigned";
    public const string RejectedReplay = "rejected_replay";
    public const string RejectedInvalid = "rejected_invalid";
    public const string PayloadConflict = "payload_conflict";
    public const string ShaConflict = "sha_conflict";
    public const string FenceUnavailable = "fence_unavailable";
}

/// <summary>
/// Durable completion queue intake. Verifies authenticity, rejects replays and
/// duplicate deliveries, enforces immutable SHAs, and persists the event before
/// any orchestration happens.
/// </summary>
public interface IAutopilotEventIntake
{
    Task<AutopilotIntakeResult> SubmitAsync(AutopilotIntakeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists an event inside a caller-owned completion/launch fence transaction.
    /// The service renews and verifies the exact token before any durable intake work.
    /// </summary>
    Task<AutopilotIntakeResult> SubmitWithFenceAsync(
        AutopilotIntakeRequest request,
        AutopilotLockHandle fence,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Submits a controller-internal, in-process completion signal derived from
    /// bounded polling of a launched task. This path is deliberately separate
    /// from the HTTP intake: it is never reachable from an HTTP request, it
    /// cannot supply a signature, and it is recorded as unsigned and
    /// unverified. A poll-derived signal never carries gate evidence, so it can
    /// only ever escalate to a human and can never fabricate a green gate.
    /// </summary>
    Task<AutopilotIntakeResult> SubmitInternalAsync(AutopilotInternalSignalRequest request, CancellationToken cancellationToken = default);

    /// <summary>Persists an internal polling signal under a caller-owned shared fence.</summary>
    Task<AutopilotIntakeResult> SubmitInternalWithFenceAsync(
        AutopilotInternalSignalRequest request,
        AutopilotLockHandle fence,
        CancellationToken cancellationToken = default);
}

/// <summary>Controller-internal sources permitted to derive a completion signal.</summary>
public static class AutopilotInternalSignalSources
{
    /// <summary>Bounded polling fallback for missed webhooks and restarts.</summary>
    public const string Polling = "autopilot-poll";

    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Polling,
    };
}

public sealed record AutopilotInternalSignalRequest(
    string SourceSystem,
    string ExternalEventId,
    string EventType,
    AutopilotCompletionSignal Signal,
    string ReasonCode);

public sealed class AutopilotEventIntake(
    TaslimDbContext db,
    IAutopilotEventAuthenticator authenticator,
    IAutopilotAuditLog audit,
    AutopilotOptions options,
    TimeProvider timeProvider,
    IAutopilotLockService? lockService = null,
    ILogger<AutopilotEventIntake>? logger = null) : IAutopilotEventIntake
{
    private readonly IAutopilotLockService completionLaunchLocks =
        lockService ?? new EfAutopilotLockService(db, options, timeProvider);

    public Task<AutopilotIntakeResult> SubmitAsync(AutopilotIntakeRequest request, CancellationToken cancellationToken = default) =>
        SubmitWithOwnedFenceAsync(
            fence => SubmitWithFenceAsync(request, fence, cancellationToken),
            cancellationToken);

    public Task<AutopilotIntakeResult> SubmitWithFenceAsync(
        AutopilotIntakeRequest request,
        AutopilotLockHandle fence,
        CancellationToken cancellationToken = default) =>
        ExecuteWithinFenceAsync(fence, () => SubmitCoreAsync(request, cancellationToken), cancellationToken);

    private async Task<AutopilotIntakeResult> SubmitCoreAsync(AutopilotIntakeRequest request, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var source = (request.SourceSystem ?? string.Empty).Trim();
        var externalId = (request.ExternalEventId ?? string.Empty).Trim();
        var eventType = (request.EventType ?? string.Empty).Trim();

        if (source.Length == 0 || externalId.Length == 0 || !AutopilotEventTypes.Supported.Contains(eventType))
            return await RejectAsync(request, AutopilotEventStatuses.RejectedInvalid, "event_identity_invalid", cancellationToken);

        if (request.PayloadJson.Length > Math.Max(256, options.MaxEventPayloadCharacters))
            return await RejectAsync(request, AutopilotEventStatuses.RejectedInvalid, "payload_too_large", cancellationToken);

        var verification = string.Equals(request.SignatureVersion, "v2", StringComparison.Ordinal)
            ? request.RawBody is null
                ? AutopilotSignatureResult.Invalid("signature_v2_raw_body_missing")
                : authenticator.VerifyMethodPathV2(
                    request.SignatureHeader,
                    request.TimestampHeader,
                    request.RawBody,
                    request.HttpMethod,
                    request.HttpPath,
                    source,
                    externalId,
                    eventType,
                    now)
            : request.SignatureVersion is not null
                ? AutopilotSignatureResult.Invalid("signature_version_invalid")
                : authenticator.Verify(request.SignatureHeader, request.TimestampHeader, request.PayloadJson, now);
        if (!verification.Valid)
        {
            // A stale timestamp is a replay, not an authentication failure.
            var isReplay = string.Equals(verification.FailureReason, "timestamp_out_of_tolerance", StringComparison.Ordinal);
            var isInvalidTimestamp = string.Equals(verification.FailureReason, "timestamp_invalid", StringComparison.Ordinal);
            return await RejectAsync(
                request,
                isReplay
                    ? AutopilotEventStatuses.RejectedReplay
                    : isInvalidTimestamp
                        ? AutopilotEventStatuses.RejectedInvalid
                        : AutopilotEventStatuses.RejectedUnsigned,
                verification.FailureReason ?? "signature_invalid",
                cancellationToken);
        }

        AutopilotCompletionSignal? signal;
        try
        {
            signal = JsonSerializer.Deserialize<AutopilotCompletionSignal>(request.PayloadJson);
        }
        catch (JsonException)
        {
            return await RejectAsync(request, AutopilotEventStatuses.RejectedInvalid, "payload_not_json", cancellationToken);
        }

        if (signal is null || string.IsNullOrWhiteSpace(signal.WaveKey) || string.IsNullOrWhiteSpace(signal.TaskId))
            return await RejectAsync(request, AutopilotEventStatuses.RejectedInvalid, "signal_incomplete", cancellationToken);

        if (!AutopilotInputValidation.TryNormalizeOutcome(signal.Outcome, out var outcome))
            return await RejectAsync(request, AutopilotEventStatuses.RejectedInvalid, "outcome_invalid", cancellationToken);

        if (!HasValidManusBridgeReceiptEventIdBinding(request.PayloadJson, source, externalId, eventType))
            return await RejectAsync(request, AutopilotEventStatuses.RejectedInvalid, "receipt_event_id_mismatch", cancellationToken);

        var payloadHash = authenticator.ComputePayloadHash(request.PayloadJson);
        var idempotencyKey = BuildIdempotencyKey(source, externalId);

        var existing = await FindByIdentityAsync(idempotencyKey, cancellationToken);

        if (existing is not null)
        {
            if (string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                // Replay of an identical delivery: acknowledged, never re-applied.
                await audit.RecordAsync(AutopilotAuditFactory.Create(
                    AutopilotAuditActions.EventDuplicateIgnored,
                    AutopilotAuditOutcomes.Skipped,
                    reason: "duplicate_delivery",
                    waveKey: signal.WaveKey,
                    taskId: signal.TaskId,
                    targetId: existing.Id,
                    requestId: request.RequestId,
                    dryRun: options.DryRun), cancellationToken);
                return new AutopilotIntakeResult(AutopilotIntakeOutcomes.Duplicate, existing.Id, "duplicate_delivery");
            }

            // Same identity, different content: refuse to reinterpret history.
            await audit.RecordAsync(AutopilotAuditFactory.Create(
                AutopilotAuditActions.EventRejected,
                AutopilotAuditOutcomes.Blocked,
                reason: "idempotency_key_payload_conflict",
                waveKey: signal.WaveKey,
                taskId: signal.TaskId,
                targetId: existing.Id,
                requestId: request.RequestId,
                dryRun: options.DryRun), cancellationToken);
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.PayloadConflict, existing.Id, "idempotency_key_payload_conflict");
        }

        var shaConflict = await DetectShaConflictAsync(signal, cancellationToken);
        if (shaConflict is not null)
        {
            var rejected = new AutopilotEvent
            {
                Id = Guid.NewGuid(),
                EventType = eventType,
                SourceSystem = source,
                ExternalEventId = externalId,
                IdempotencyKey = idempotencyKey,
                PayloadHash = payloadHash,
                Status = AutopilotEventStatuses.RejectedInvalid,
                SignatureVerified = true,
                ReplayProtected = true,
                Reason = shaConflict,
                WaveKey = signal.WaveKey,
                TaskId = signal.TaskId,
                Branch = signal.Branch,
                BaseSha = signal.BaseSha,
                CandidateSha = signal.CandidateSha,
                ReceivedAt = now,
                ProcessedAt = now,
                ConcurrencyToken = Guid.NewGuid(),
                SignalJson = request.PayloadJson,
            };
            db.AutopilotEvents.Add(rejected);
            await db.SaveChangesAsync(cancellationToken);
            await audit.RecordAsync(AutopilotAuditFactory.Create(
                AutopilotAuditActions.SafetyStop,
                AutopilotAuditOutcomes.Blocked,
                reason: shaConflict,
                waveKey: signal.WaveKey,
                taskId: signal.TaskId,
                branch: signal.Branch,
                baseSha: signal.BaseSha,
                candidateSha: signal.CandidateSha,
                targetId: rejected.Id,
                requestId: request.RequestId,
                dryRun: options.DryRun), cancellationToken);
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.ShaConflict, rejected.Id, shaConflict);
        }

        var intakeEvent = new AutopilotEvent
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            SourceSystem = source,
            ExternalEventId = externalId,
            IdempotencyKey = idempotencyKey,
            PayloadHash = payloadHash,
            Status = AutopilotEventStatuses.Queued,
            SignatureVerified = true,
            ReplayProtected = true,
            WaveKey = signal.WaveKey,
            TaskId = signal.TaskId,
            Branch = signal.Branch,
            BaseSha = signal.BaseSha,
            CandidateSha = signal.CandidateSha,
            Attempt = Math.Max(0, signal.Attempt ?? 0),
            ReceivedAt = now,
            QueuedAt = now,
            ConcurrencyToken = Guid.NewGuid(),
            SignalJson = request.PayloadJson,
        };

        db.AutopilotEvents.Add(intakeEvent);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A concurrent delivery won the race; the queue already holds one copy.
            db.Entry(intakeEvent).State = EntityState.Detached;
            var winner = await FindByIdentityAsync(idempotencyKey, cancellationToken);
            if (winner is null) throw;
            if (!string.Equals(winner.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                await audit.RecordAsync(AutopilotAuditFactory.Create(
                    AutopilotAuditActions.EventRejected,
                    AutopilotAuditOutcomes.Blocked,
                    reason: "idempotency_key_payload_conflict",
                    waveKey: signal.WaveKey,
                    taskId: signal.TaskId,
                    targetId: winner.Id,
                    requestId: request.RequestId,
                    dryRun: options.DryRun), cancellationToken);
                return new AutopilotIntakeResult(AutopilotIntakeOutcomes.PayloadConflict, winner.Id, "idempotency_key_payload_conflict");
            }
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.Duplicate, winner.Id, "concurrent_duplicate_delivery");
        }

        await audit.RecordAsync(AutopilotAuditFactory.Create(
            AutopilotAuditActions.EventReceived,
            AutopilotAuditOutcomes.Recorded,
            reason: outcome,
            statusDetail: "queued_for_orchestration",
            waveKey: signal.WaveKey,
            taskId: signal.TaskId,
            branch: signal.Branch,
            baseSha: signal.BaseSha,
            candidateSha: signal.CandidateSha,
            targetId: intakeEvent.Id,
            requestId: request.RequestId,
            dryRun: options.DryRun), cancellationToken);

        return new AutopilotIntakeResult(AutopilotIntakeOutcomes.Accepted, intakeEvent.Id, null);
    }

    public Task<AutopilotIntakeResult> SubmitInternalAsync(
        AutopilotInternalSignalRequest request,
        CancellationToken cancellationToken = default) =>
        SubmitWithOwnedFenceAsync(
            fence => SubmitInternalWithFenceAsync(request, fence, cancellationToken),
            cancellationToken);

    public Task<AutopilotIntakeResult> SubmitInternalWithFenceAsync(
        AutopilotInternalSignalRequest request,
        AutopilotLockHandle fence,
        CancellationToken cancellationToken = default) =>
        ExecuteWithinFenceAsync(fence, () => SubmitInternalCoreAsync(request, cancellationToken), cancellationToken);

    private async Task<AutopilotIntakeResult> SubmitInternalCoreAsync(AutopilotInternalSignalRequest request, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var source = (request.SourceSystem ?? string.Empty).Trim();
        var externalId = (request.ExternalEventId ?? string.Empty).Trim();
        var eventType = (request.EventType ?? string.Empty).Trim();

        // Only a known controller-internal source may derive a completion signal.
        if (source.Length == 0
            || !AutopilotInternalSignalSources.Allowed.Contains(source)
            || externalId.Length == 0
            || !AutopilotEventTypes.Supported.Contains(eventType)
            || string.IsNullOrWhiteSpace(request.ReasonCode))
        {
            await audit.RecordAsync(AutopilotAuditFactory.Create(
                AutopilotAuditActions.EventRejected,
                AutopilotAuditOutcomes.Blocked,
                reason: "internal_signal_source_not_permitted",
                statusDetail: Bounded(source, 60),
                dryRun: options.DryRun), cancellationToken);
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.RejectedInvalid, null, "internal_signal_source_not_permitted");
        }

        var signal = request.Signal;
        if (signal is null || string.IsNullOrWhiteSpace(signal.WaveKey) || string.IsNullOrWhiteSpace(signal.TaskId))
        {
            await audit.RecordAsync(AutopilotAuditFactory.Create(
                AutopilotAuditActions.EventRejected,
                AutopilotAuditOutcomes.Blocked,
                reason: "internal_signal_incomplete",
                waveKey: signal?.WaveKey,
                taskId: signal?.TaskId,
                dryRun: options.DryRun), cancellationToken);
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.RejectedInvalid, null, "internal_signal_incomplete");
        }

        var payload = JsonSerializer.Serialize(signal);
        if (payload.Length > Math.Max(256, options.MaxEventPayloadCharacters))
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.RejectedInvalid, null, "payload_too_large");

        var payloadHash = authenticator.ComputePayloadHash(payload);
        var idempotencyKey = BuildIdempotencyKey(source, externalId);

        var existing = await FindByIdentityAsync(idempotencyKey, cancellationToken);
        if (existing is not null)
        {
            // A repeated poll of the same terminal state is acknowledged and never re-applied.
            return new AutopilotIntakeResult(
                string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal)
                    ? AutopilotIntakeOutcomes.Duplicate
                    : AutopilotIntakeOutcomes.PayloadConflict,
                existing.Id,
                "internal_signal_already_recorded");
        }

        var shaConflict = await DetectShaConflictAsync(signal, cancellationToken);
        if (shaConflict is not null)
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.ShaConflict, null, shaConflict);

        var intakeEvent = new AutopilotEvent
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            SourceSystem = source,
            ExternalEventId = externalId,
            IdempotencyKey = idempotencyKey,
            PayloadHash = payloadHash,
            Status = AutopilotEventStatuses.Queued,
            SignatureVerified = false,
            ReplayProtected = false,
            Reason = request.ReasonCode,
            WaveKey = signal.WaveKey,
            TaskId = signal.TaskId,
            Branch = signal.Branch,
            BaseSha = signal.BaseSha,
            CandidateSha = signal.CandidateSha,
            Attempt = Math.Max(0, signal.Attempt ?? 0),
            ReceivedAt = now,
            QueuedAt = now,
            ConcurrencyToken = Guid.NewGuid(),
            SignalJson = payload,
        };

        db.AutopilotEvents.Add(intakeEvent);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.Entry(intakeEvent).State = EntityState.Detached;
            var winner = await FindByIdentityAsync(idempotencyKey, cancellationToken);
            if (winner is null) throw;
            if (!string.Equals(winner.PayloadHash, payloadHash, StringComparison.Ordinal))
                return new AutopilotIntakeResult(AutopilotIntakeOutcomes.PayloadConflict, winner.Id, "idempotency_key_payload_conflict");
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.Duplicate, winner.Id, "concurrent_internal_signal");
        }

        await audit.RecordAsync(AutopilotAuditFactory.Create(
            AutopilotAuditActions.EventReceived,
            AutopilotAuditOutcomes.Recorded,
            reason: request.ReasonCode,
            statusDetail: "internal_polling_fallback_unsigned",
            waveKey: signal.WaveKey,
            taskId: signal.TaskId,
            targetId: intakeEvent.Id,
            dryRun: options.DryRun), cancellationToken);

        return new AutopilotIntakeResult(AutopilotIntakeOutcomes.Accepted, intakeEvent.Id, null);
    }

    private async Task<AutopilotIntakeResult> SubmitWithOwnedFenceAsync(
        Func<AutopilotLockHandle, Task<AutopilotIntakeResult>> submit,
        CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            logger?.LogWarning("Autopilot intake direct entrypoint refused an ambient transaction; use the explicit under-fence method.");
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.FenceUnavailable, null, "ambient_transaction_requires_explicit_fence");
        }

        AutopilotLockHandle fence;
        try
        {
            fence = await completionLaunchLocks.AcquireAsync(
                AutopilotCompletionLaunchFence.ResourceKey,
                "autopilot-event-intake-service",
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "Autopilot intake could not acquire the shared completion/launch fence.");
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.FenceUnavailable, null, "completion_launch_fence_acquire_failed");
        }

        if (!IsValidFence(fence))
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.FenceUnavailable, null, "completion_launch_fence_contended");

        AutopilotIntakeResult result;
        try
        {
            result = await submit(fence);
        }
        catch
        {
            _ = await TryReleaseFenceAsync(fence);
            throw;
        }

        if (!await TryReleaseFenceAsync(fence))
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.FenceUnavailable, null, "completion_launch_fence_release_uncertain");

        return result;
    }

    private async Task<AutopilotIntakeResult> ExecuteWithinFenceAsync(
        AutopilotLockHandle fence,
        Func<Task<AutopilotIntakeResult>> operation,
        CancellationToken cancellationToken)
    {
        if (!IsValidFence(fence)
            || completionLaunchLocks is not IAutopilotLockLeaseRenewalService renewalService)
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.FenceUnavailable, null, "completion_launch_fence_unverified");

        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? ownedTransaction = null;
        if (db.Database.CurrentTransaction is null)
            ownedTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await using var transactionLifetime = ownedTransaction;

        var renewed = await renewalService.RenewAsync(fence, cancellationToken);
        if (!SameLiveFence(fence, renewed))
            return new AutopilotIntakeResult(AutopilotIntakeOutcomes.FenceUnavailable, null, "completion_launch_fence_lost_before_persistence");

        var result = await operation();
        if (ownedTransaction is not null)
            await ownedTransaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<bool> TryReleaseFenceAsync(AutopilotLockHandle fence)
    {
        try
        {
            return await completionLaunchLocks.ReleaseAsync(fence, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger?.LogError(exception,
                "Autopilot intake could not release the shared completion/launch fence. FencingToken={FencingToken}",
                fence.FencingToken);
            return false;
        }
    }

    private static bool IsValidFence(AutopilotLockHandle fence) =>
        fence.IsAcquired
        && fence.FencingToken > 0
        && !string.IsNullOrWhiteSpace(fence.OwnerToken)
        && string.Equals(fence.ResourceKey, AutopilotCompletionLaunchFence.ResourceKey, StringComparison.Ordinal);

    private static bool SameLiveFence(AutopilotLockHandle expected, AutopilotLockHandle renewed) =>
        renewed.IsAcquired
        && renewed.FencingToken == expected.FencingToken
        && string.Equals(renewed.OwnerToken, expected.OwnerToken, StringComparison.Ordinal)
        && string.Equals(renewed.ResourceKey, expected.ResourceKey, StringComparison.Ordinal);

    internal static bool HasValidManusBridgeReceiptEventIdBinding(
        string payload,
        string source,
        string externalEventId,
        string eventType)
    {
        if (!string.Equals(source.Trim(), ManusBridgeWaveLaunchProvider.Key, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(eventType.Trim(), AutopilotEventTypes.WaveTaskCompleted, StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            using var payloadDocument = JsonDocument.Parse(payload);
            var root = payloadDocument.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetSingleStringProperty(root, "outcome", out var outcome))
                return false;

            var isSucceeded = string.Equals(outcome.Trim(), AutopilotTaskOutcomes.Succeeded, StringComparison.OrdinalIgnoreCase);
            var evidenceProperties = root.EnumerateObject().Where(property => property.NameEquals("evidence")).ToArray();
            if (evidenceProperties.Length != 1 || evidenceProperties[0].Value.ValueKind != JsonValueKind.String)
                return !isSucceeded && evidenceProperties.Length == 0;

            var evidenceJson = evidenceProperties[0].Value.GetString();
            if (string.IsNullOrWhiteSpace(evidenceJson)) return !isSucceeded;

            JsonDocument evidenceDocument;
            try
            {
                evidenceDocument = JsonDocument.Parse(evidenceJson);
            }
            catch (JsonException)
            {
                return !isSucceeded;
            }

            using (evidenceDocument)
            {
                var evidence = evidenceDocument.RootElement;
                if (evidence.ValueKind != JsonValueKind.Object)
                    return !isSucceeded;

                var hasReceiptKind = TryGetSingleStringProperty(evidence, "kind", out var kind)
                    && string.Equals(kind, AutopilotGlobalTaskDetailTerminalReceipt.RequiredKind, StringComparison.Ordinal);
                if (isSucceeded && !hasReceiptKind) return false;

                var hasEventId = evidence.EnumerateObject().Any(property => property.NameEquals("event_id"));
                if (!hasReceiptKind && !hasEventId) return true;

                return TryGetSingleStringProperty(evidence, "event_id", out var receiptEventId)
                    && externalEventId.Trim().Length > 0
                    && string.Equals(receiptEventId, externalEventId.Trim(), StringComparison.Ordinal);
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetSingleStringProperty(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        var count = 0;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            count++;
            if (property.Value.ValueKind != JsonValueKind.String) return false;
            value = property.Value.GetString() ?? string.Empty;
        }

        return count == 1;
    }

    // Source identity is case-insensitive, while external event IDs remain case-sensitive.
    public static string BuildIdempotencyKey(string sourceSystem, string externalEventId) =>
        $"autopilot:{sourceSystem.Trim().ToLowerInvariant()}:{externalEventId.Trim()}";

    private Task<AutopilotEvent?> FindByIdentityAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        db.AutopilotEvents.AsNoTracking()
            .FirstOrDefaultAsync(item => item.IdempotencyKey == idempotencyKey, cancellationToken);

    private static string Bounded(string? value, int max)
    {
        var candidate = value ?? string.Empty;
        return candidate.Length <= max ? candidate : candidate[..max];
    }

    private async Task<string?> DetectShaConflictAsync(AutopilotCompletionSignal signal, CancellationToken cancellationToken)
    {
        var run = await db.AutopilotRuns.AsNoTracking()
            .FirstOrDefaultAsync(item => item.WaveKey == signal.WaveKey, cancellationToken);
        if (run is null) return null;

        if (string.IsNullOrWhiteSpace(signal.BaseSha) || string.IsNullOrWhiteSpace(run.BaseSha))
        {
            return signal.BaseSha is not null && run.BaseSha.Length > 0 && !string.Equals(signal.BaseSha, run.BaseSha, StringComparison.Ordinal)
                ? "immutable_base_sha_conflict"
                : null;
        }

        if (!string.Equals(signal.BaseSha, run.BaseSha, StringComparison.Ordinal))
            return "immutable_base_sha_conflict";

        if (run.CandidateSha.Length > 0 && !string.IsNullOrWhiteSpace(signal.CandidateSha)
            && !string.Equals(signal.CandidateSha, run.CandidateSha, StringComparison.Ordinal))
            return "immutable_candidate_sha_conflict";

        return null;
    }

    private async Task<AutopilotIntakeResult> RejectAsync(
        AutopilotIntakeRequest request,
        string status,
        string reason,
        CancellationToken cancellationToken)
    {
        await audit.RecordAsync(AutopilotAuditFactory.Create(
            AutopilotAuditActions.EventRejected,
            AutopilotAuditOutcomes.Blocked,
            reason: reason,
            statusDetail: status,
            requestId: request.RequestId,
            dryRun: options.DryRun), cancellationToken);
        return new AutopilotIntakeResult(
            status switch
            {
                AutopilotEventStatuses.RejectedUnsigned => AutopilotIntakeOutcomes.RejectedUnsigned,
                AutopilotEventStatuses.RejectedReplay => AutopilotIntakeOutcomes.RejectedReplay,
                _ => AutopilotIntakeOutcomes.RejectedInvalid,
            },
            null,
            reason);
    }
}
