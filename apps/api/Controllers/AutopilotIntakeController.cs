using System.Text;
using System.Text.Json;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Autopilot;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

/// <summary>
/// Taslim completion bridge intake. Events are authenticated with an HMAC
/// signature, protected against replay, deduplicated by idempotency key, and
/// persisted into the durable completion queue before any orchestration runs.
/// The endpoint is anonymous at the HTTP layer and authorized by signature only.
/// </summary>
[ApiController]
[AllowAnonymous]
[IgnoreAntiforgeryToken]
[Route("api/autopilot")]
public sealed class AutopilotIntakeController(
    IAutopilotEventIntake intake,
    TaslimDbContext db,
    IAutopilotEventAuthenticator authenticator,
    TimeProvider timeProvider,
    AutopilotOptions options,
    IAutopilotLockService locks,
    IServiceScopeFactory serviceScopeFactory,
    ILogger<AutopilotIntakeController> logger,
    Action? notifyCommittedEvent = null) : ControllerBase
{
    private readonly Action eventNotifier = notifyCommittedEvent ?? AutopilotEventDispatchSignal.NotifyCommittedEvent;
    public const string SignatureHeader = "X-Autopilot-Signature";
    public const string TimestampHeader = "X-Autopilot-Timestamp";
    public const string SignatureVersionHeader = "X-Autopilot-Signature-Version";
    public const string SourceHeader = "X-Autopilot-Source";
    public const string EventIdHeader = "X-Autopilot-Event-Id";
    public const string EventTypeHeader = "X-Autopilot-Event-Type";

    [HttpPost("events")]
    [EnableRateLimiting(RateLimiting.Generation)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status413RequestEntityTooLarge)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Submit(CancellationToken cancellationToken)
    {
        var rawPayloadResult = await ReadRawBodyAsync(Request.Body, options.MaxEventPayloadCharacters, cancellationToken);
        if (rawPayloadResult.TooLarge)
            return ApiResults.Error(this, StatusCodes.Status413RequestEntityTooLarge, "AUTOPILOT_EVENT_TOO_LARGE", "The event payload is too large.");

        var versionValues = Request.Headers[SignatureVersionHeader];
        if (versionValues.Count > 1)
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, "AUTOPILOT_EVENT_REJECTED", "The event was rejected.");
        var signatureVersion = versionValues.Count == 1 ? versionValues[0] : null;
        var signatureHeader = Request.Headers[SignatureHeader].ToString();
        var hasV2SignaturePrefix = signatureHeader.TrimStart().StartsWith("v2=", StringComparison.Ordinal);
        var isV2Request = string.Equals(signatureVersion, "v2", StringComparison.Ordinal) || hasV2SignaturePrefix;
        if (signatureVersion is not null && !string.Equals(signatureVersion, "v2", StringComparison.Ordinal))
            return Unauthorized(new { error = new { code = "AUTOPILOT_EVENT_UNAUTHENTICATED", message = "The event could not be authenticated." } });
        if (isV2Request && !string.Equals(signatureVersion, "v2", StringComparison.Ordinal))
            return Unauthorized(new { error = new { code = "AUTOPILOT_EVENT_UNAUTHENTICATED", message = "The event could not be authenticated." } });

        string source;
        string externalEventId;
        string eventType;
        string timestamp;
        if (isV2Request)
        {
            if (!TryGetSingleHeader(Request.Headers, SignatureHeader, out signatureHeader)
                || !TryGetSingleHeader(Request.Headers, TimestampHeader, out timestamp)
                || !TryGetSingleHeader(Request.Headers, SourceHeader, out source)
                || !TryGetSingleHeader(Request.Headers, EventIdHeader, out externalEventId)
                || !TryGetSingleHeader(Request.Headers, EventTypeHeader, out eventType)
                || !HasV2ContentType(Request.Headers["Content-Type"], Request.ContentType)
                || Request.QueryString.HasValue
                || !string.Equals(Request.Method, "POST", StringComparison.Ordinal)
                || !string.Equals(Request.Path.Value, "/api/autopilot/events", StringComparison.Ordinal))
                return ApiResults.Error(this, StatusCodes.Status400BadRequest, "AUTOPILOT_EVENT_REJECTED", "The event was rejected.");
        }
        else
        {
            source = Request.Headers[SourceHeader].ToString();
            externalEventId = Request.Headers[EventIdHeader].ToString();
            eventType = Request.Headers[EventTypeHeader].ToString();
            timestamp = Request.Headers[TimestampHeader].ToString();
        }

        if (string.IsNullOrWhiteSpace(source.Trim())
            || string.IsNullOrWhiteSpace(externalEventId.Trim())
            || !AutopilotEventTypes.Supported.Contains(eventType.Trim()))
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, "AUTOPILOT_EVENT_REJECTED", "The event was rejected.");

        string payload;
        AutopilotSignatureResult verification;
        if (isV2Request)
        {
            verification = authenticator.VerifyMethodPathV2(
                signatureHeader,
                timestamp,
                rawPayloadResult.Body,
                Request.Method,
                Request.Path.Value,
                source,
                externalEventId,
                eventType,
                timeProvider.GetUtcNow().UtcDateTime);
            if (!verification.Valid)
                return SignatureFailure(verification);

            if (!TryDecodeV2Payload(rawPayloadResult.Body, options.MaxEventPayloadCharacters, out payload, out var payloadTooLarge))
                return payloadTooLarge
                    ? ApiResults.Error(this, StatusCodes.Status413RequestEntityTooLarge, "AUTOPILOT_EVENT_TOO_LARGE", "The event payload is too large.")
                    : ApiResults.Error(this, StatusCodes.Status400BadRequest, "AUTOPILOT_EVENT_REJECTED", "The event was rejected.");
        }
        else
        {
            if (!TryDecodeLegacyPayload(rawPayloadResult.Body, options.MaxEventPayloadCharacters, out payload))
                return ApiResults.Error(this, StatusCodes.Status413RequestEntityTooLarge, "AUTOPILOT_EVENT_TOO_LARGE", "The event payload is too large.");

            // Reuse the legacy v1 verifier before acquiring the shared launch fence.
            // SubmitWithFenceAsync verifies again while holding the fence before persistence.
            verification = authenticator.Verify(
                signatureHeader,
                timestamp,
                payload,
                timeProvider.GetUtcNow().UtcDateTime);
            if (!verification.Valid)
                return SignatureFailure(verification);
        }

        if (!AutopilotEventIntake.HasValidManusBridgeReceiptEventIdBinding(payload, source, externalEventId, eventType))
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, "AUTOPILOT_EVENT_REJECTED", "The event was rejected.");

        AutopilotLockHandle fence;
        try
        {
            fence = await locks.AcquireAsync(
                AutopilotCompletionLaunchFence.ResourceKey,
                "autopilot-event-intake",
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                "Autopilot intake fence acquisition failed. EventId={EventId}; ExceptionType={ExceptionType}",
                externalEventId, exception.GetType().Name);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable,
                "AUTOPILOT_EVENT_RETRY", "The event was not accepted; retry the same event ID and payload.");
        }

        if (!fence.IsAcquired)
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable,
                "AUTOPILOT_EVENT_RETRY", "The event was not accepted; retry the same event ID and payload.");

        AsyncServiceScope renewalScope;
        try
        {
            renewalScope = serviceScopeFactory.CreateAsyncScope();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Autopilot intake could not create an isolated renewal scope. EventId={EventId}", externalEventId);
            try { _ = await locks.ReleaseAsync(fence, CancellationToken.None); }
            catch (Exception releaseException)
            {
                logger.LogError(releaseException, "Autopilot intake could not release a fence after scope creation failure. EventId={EventId}", externalEventId);
            }
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable,
                "AUTOPILOT_EVENT_RETRY", "The event was not accepted; retry the same event ID and payload.");
        }
        await using var renewalScopeLifetime = renewalScope;

        IAutopilotLockService renewalLocks;
        try
        {
            renewalLocks = renewalScopeLifetime.ServiceProvider.GetRequiredService<IAutopilotLockService>();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Autopilot intake could not resolve an isolated renewal lock service. EventId={EventId}", externalEventId);
            try { _ = await locks.ReleaseAsync(fence, CancellationToken.None); }
            catch (Exception releaseException)
            {
                logger.LogError(releaseException, "Autopilot intake could not release a fence after renewal service resolution failure. EventId={EventId}", externalEventId);
            }
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable,
                "AUTOPILOT_EVENT_RETRY", "The event was not accepted; retry the same event ID and payload.");
        }

        var fenceHeartbeat = await AutopilotLockLeaseHeartbeat.StartAsync(
            renewalLocks,
            fence,
            AutopilotCompletionLaunchFence.RenewalInterval(options.LockLeaseMinutes),
            logger,
            CancellationToken.None);
        if (fenceHeartbeat is null)
        {
            try { _ = await renewalLocks.ReleaseAsync(fence, CancellationToken.None); }
            catch (Exception exception)
            {
                logger.LogError(exception, "Autopilot intake could not release a fence after initial renewal failure. EventId={EventId}", externalEventId);
            }
            logger.LogError("Autopilot intake fence could not be renewed before persistence. EventId={EventId}", externalEventId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable,
                "AUTOPILOT_EVENT_RETRY", "The event was not accepted; retry the same event ID and payload.");
        }
        await using var fenceHeartbeatScope = fenceHeartbeat;

        AutopilotIntakeResult? result = null;
        var fenceReleased = false;
        try
        {
            // Stop the child-scope heartbeat before opening the persistence
            // transaction. Renew the exact owner/token using this request's
            // DbContext inside the transaction; that UPDATE row-locks the fence
            // until SubmitWithFenceAsync and all its audit writes commit or roll back.
            await fenceHeartbeatScope.StopRenewalLoopAsync();
            if (!fenceHeartbeatScope.IsLost
                && locks is IAutopilotLockLeaseRenewalService requestScopeRenewal)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var transactionFence = await requestScopeRenewal.RenewAsync(fence, cancellationToken);
                if (transactionFence.IsAcquired
                    && transactionFence.FencingToken == fence.FencingToken
                    && string.Equals(transactionFence.OwnerToken, fence.OwnerToken, StringComparison.Ordinal))
                {
                    result = await intake.SubmitWithFenceAsync(new AutopilotIntakeRequest(
                        signatureHeader,
                        timestamp,
                        payload,
                        source,
                        externalEventId,
                        eventType,
                        HttpContext.TraceIdentifier,
                        isV2Request ? "v2" : null,
                        isV2Request ? rawPayloadResult.Body : null,
                        isV2Request ? Request.Method : null,
                        isV2Request ? Request.Path.Value : null), transactionFence, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                else
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    logger.LogError("Autopilot intake fence token was not live inside the persistence transaction. EventId={EventId}", externalEventId);
                }
            }
            else
            {
                logger.LogError("Autopilot intake lost its fence before opening the persistence transaction. EventId={EventId}", externalEventId);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            result = null;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Autopilot intake transaction failed before durable acknowledgement. EventId={EventId}", externalEventId);
            result = null;
        }
        finally
        {
            try
            {
                await fenceHeartbeatScope.StopRenewalLoopAsync();
                if (!fenceHeartbeatScope.IsLost
                    && await fenceHeartbeatScope.RenewNowAsync(CancellationToken.None))
                    fenceReleased = await renewalLocks.ReleaseAsync(fenceHeartbeatScope.CurrentHandle, CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Autopilot intake fence renewal/release failed. EventId={EventId}", externalEventId);
            }
        }

        if (!fenceReleased || fenceHeartbeatScope.IsLost || result is null)
        {
            logger.LogError("Autopilot intake lost its completion/launch fence before acknowledgement. EventId={EventId}", externalEventId);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable,
                "AUTOPILOT_EVENT_RETRY", "The event acknowledgement is uncertain; retry the same event ID and payload.");
        }

        if (result.Outcome is AutopilotIntakeOutcomes.Accepted or AutopilotIntakeOutcomes.Duplicate)
            eventNotifier();

        return result.Outcome switch
        {
            AutopilotIntakeOutcomes.Accepted => Accepted(new { status = result.Outcome, eventId = result.EventId, externalEventId = externalEventId.Trim() }),
            AutopilotIntakeOutcomes.Duplicate => Ok(new { status = result.Outcome, eventId = result.EventId, externalEventId = externalEventId.Trim(), reason = result.Reason }),
            // Reused signed-event identity with a different payload and durable-SHA
            // conflicts are deterministic, non-retryable outcomes bound to an
            // existing durable row. Acknowledge them with the same external-to-
            // internal identity binding as accepted/duplicate (HTTP 409) so the
            // sender can map its signed event idempotently; never wake dispatch.
            AutopilotIntakeOutcomes.PayloadConflict => Conflict(new { status = result.Outcome, eventId = result.EventId, externalEventId = externalEventId.Trim(), reason = result.Reason }),
            AutopilotIntakeOutcomes.ShaConflict => Conflict(new { status = result.Outcome, eventId = result.EventId, externalEventId = externalEventId.Trim(), reason = result.Reason }),
            AutopilotIntakeOutcomes.RejectedUnsigned => Unauthorized(new { error = new { code = "AUTOPILOT_EVENT_UNAUTHENTICATED", message = "The event could not be authenticated." } }),
            AutopilotIntakeOutcomes.FenceUnavailable => ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable,
                "AUTOPILOT_EVENT_RETRY", "The event was not accepted; retry the same event ID and payload."),
            _ => ApiResults.Error(this, StatusCodes.Status400BadRequest, "AUTOPILOT_EVENT_REJECTED", "The event was rejected."),
        };
    }

    private IActionResult SignatureFailure(AutopilotSignatureResult verification)
    {
        if (string.Equals(verification.FailureReason, "timestamp_out_of_tolerance", StringComparison.Ordinal)
            || string.Equals(verification.FailureReason, "timestamp_invalid", StringComparison.Ordinal))
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, "AUTOPILOT_EVENT_REJECTED", "The event was rejected.");

        return Unauthorized(new { error = new { code = "AUTOPILOT_EVENT_UNAUTHENTICATED", message = "The event could not be authenticated." } });
    }

    private static async Task<(byte[] Body, bool TooLarge)> ReadRawBodyAsync(
        Stream body,
        int configuredMaximumCharacters,
        CancellationToken cancellationToken)
    {
        var maximumCharacters = Math.Clamp(configuredMaximumCharacters, 256, 1_000_000);
        var maximumBytes = (long)maximumCharacters * 4 + 4;
        var buffer = new byte[8192];
        using var bytes = new MemoryStream();
        while (true)
        {
            var read = await body.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) return (bytes.ToArray(), false);
            if (bytes.Length + read > maximumBytes) return (Array.Empty<byte>(), true);
            bytes.Write(buffer, 0, read);
        }
    }

    private static bool TryDecodeLegacyPayload(byte[] rawBody, int configuredMaximumCharacters, out string payload)
    {
        var maximumCharacters = Math.Clamp(configuredMaximumCharacters, 256, 1_000_000);
        var buffer = new char[Math.Min(4096, maximumCharacters + 1)];
        var builder = new StringBuilder(Math.Min(maximumCharacters, 4096));
        using var reader = new StreamReader(new MemoryStream(rawBody), Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: false);
        while (true)
        {
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                payload = builder.ToString();
                return true;
            }
            if (builder.Length > maximumCharacters - read)
            {
                payload = string.Empty;
                return false;
            }
            builder.Append(buffer, 0, read);
        }
    }

    private static bool TryDecodeV2Payload(byte[] rawBody, int configuredMaximumCharacters, out string payload, out bool tooLarge)
    {
        payload = string.Empty;
        tooLarge = false;
        if (rawBody.Length >= 3 && rawBody[0] == 0xef && rawBody[1] == 0xbb && rawBody[2] == 0xbf)
            return false;

        try
        {
            payload = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(rawBody);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        var maximumCharacters = Math.Clamp(configuredMaximumCharacters, 256, 1_000_000);
        if (payload.Length > maximumCharacters)
        {
            payload = string.Empty;
            tooLarge = true;
            return false;
        }
        return true;
    }

    private static bool TryGetSingleHeader(IHeaderDictionary headers, string name, out string value)
    {
        value = string.Empty;
        var values = headers[name];
        if (values.Count != 1 || string.IsNullOrEmpty(values[0])) return false;
        value = values[0]!;
        return !value.Contains('\r') && !value.Contains('\n');
    }

    private static bool HasV2ContentType(Microsoft.Extensions.Primitives.StringValues values, string? contentType)
    {
        if (values.Count != 1 || !string.Equals(values[0], contentType, StringComparison.Ordinal)) return false;
        if (!MediaTypeHeaderValue.TryParse(contentType, out var parsed)
            || !string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return false;
        var charset = parsed.CharSet?.Trim('"');
        return string.IsNullOrEmpty(charset) || string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase);
    }
}
