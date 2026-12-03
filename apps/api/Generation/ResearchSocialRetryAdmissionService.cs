using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Usage;

namespace Taslim.Api.Generation;

/// <summary>
/// Holds the normal Research/Social retry confirmation boundary. It permits a retry
/// after a possibly-dispatched attempt only when every such attempt has a matching,
/// persisted #1077 verified receipt; durable NotDispatched attempts prove zero spend.
/// </summary>
public sealed class ResearchSocialRetryAdmissionService(
    IGenerationJobService jobs,
    TaslimDbContext db,
    IUsageCostControl usageCostControl,
    IGenerationCostGuardrailService costGuardrails,
    IOptions<ResearchGenerationOptions> researchOptions,
    IOptions<AiOptions> aiOptions,
    AiModelCatalog modelCatalog,
    IAiModelRouter modelRouter,
    IOptions<SocialGenerationOptions> socialOptions,
    IDataProtectionProvider protectionProvider,
    TimeProvider timeProvider,
    IGenerationBudgetService? receiptBudget = null)
{
    public const string DedicatedRetryRouteRequiredCode = "RESEARCH_SOCIAL_RETRY_STUDIO_ROUTE_REQUIRED";
    public const string DedicatedRetryIdempotencyKeyPrefix = "research-social-retry-v1-";
    private static readonly TimeSpan QuoteLifetime = TimeSpan.FromMinutes(5);
    private readonly IDataProtector protector = protectionProvider.CreateProtector("Taslim.ResearchSocialRetryConfirmation.v1");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ResearchSocialRetryAdmissionResult> GetQuoteAsync(
        Guid userId,
        Guid jobId,
        string expectedJobType,
        CancellationToken cancellationToken = default)
    {
        var current = await EvaluateCurrentAsync(userId, jobId, expectedJobType, cancellationToken);
        if (!current.Allowed) return current.Result;

        var claims = new RetryConfirmationClaims(
            Version: 1,
            UserId: userId,
            JobId: current.Source!.Id,
            JobType: current.Source.JobType,
            Snapshot: current.Snapshot!,
            IssuedAtUtc: timeProvider.GetUtcNow().UtcDateTime);
        var token = protector.Protect(JsonSerializer.Serialize(claims, JsonOptions));
        return ResearchSocialRetryAdmissionResult.FromQuote(new ResearchSocialRetryQuoteDto(
            current.Source.Id,
            current.ConfirmationRequired,
            PriorVerifiedProviderSpendUsd: current.PriorVerifiedProviderSpendUsd,
            current.Estimate!.AmountUsd,
            UsageCurrencies.Usd,
            token));
    }

    public async Task<ResearchSocialRetryAdmissionResult> ConfirmAsync(
        Guid userId,
        Guid jobId,
        string expectedJobType,
        ResearchSocialRetryConfirmationRequest request,
        CancellationToken cancellationToken = default)
    {
        RetryConfirmationClaims claims;
        try
        {
            claims = JsonSerializer.Deserialize<RetryConfirmationClaims>(protector.Unprotect(request.ConfirmationToken), JsonOptions)!;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or ArgumentException)
        {
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status409Conflict,
                "RESEARCH_SOCIAL_RETRY_CONFIRMATION_STALE", "Refresh the retry details before trying again.");
        }

        if (claims is null || claims.Version != 1 || claims.UserId != userId || claims.JobId != jobId
            || !string.Equals(claims.JobType, expectedJobType, StringComparison.OrdinalIgnoreCase)
            || timeProvider.GetUtcNow().UtcDateTime - claims.IssuedAtUtc > QuoteLifetime
            || claims.IssuedAtUtc > timeProvider.GetUtcNow().UtcDateTime.AddMinutes(1))
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status409Conflict,
                "RESEARCH_SOCIAL_RETRY_CONFIRMATION_STALE", "Refresh the retry details before trying again.");

        var replaySource = await jobs.GetAsync(userId, jobId, cancellationToken);
        if (replaySource is null || !string.Equals(replaySource.JobType, expectedJobType, StringComparison.OrdinalIgnoreCase))
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status404NotFound, GenerationJobErrorCodes.NotFound, "Job not found.");
        var stableIdempotencyKey = $"{DedicatedRetryIdempotencyKeyPrefix}{jobId:N}";
        // This optimistic lookup preserves same-caller replay behavior. It is not
        // the admission guard: a source-row lock and a second lookup below decide
        // which project member may create the only child.
        var existingChildren = await db.GenerationJobs.AsNoTracking()
            .Where(job => job.RetryOfJobId == jobId)
            .OrderBy(job => job.CreatedAt)
            .ToListAsync(cancellationToken);
        if (existingChildren.Count > 0)
        {
            var sameCallerChild = existingChildren.FirstOrDefault(job => job.CreatedByUserId == userId
                && string.Equals(job.IdempotencyKey, stableIdempotencyKey, StringComparison.Ordinal));
            if (sameCallerChild is not null) return ResearchSocialRetryAdmissionResult.FromJob(sameCallerChild);
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status409Conflict,
                "RESEARCH_SOCIAL_RETRY_ALREADY_CREATED", "A retry already exists for this job.");
        }

        var current = await EvaluateCurrentAsync(userId, jobId, expectedJobType, cancellationToken,
            recordVerifiedReceipt: true, checkForRetryChild: false);
        if (!current.Allowed) return current.Result;
        if (!string.Equals(claims.Snapshot, current.Snapshot, StringComparison.Ordinal))
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status409Conflict,
                "RESEARCH_SOCIAL_RETRY_CONFIRMATION_STALE", "The job or cost estimate changed. Review the retry details again.");

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // A no-op UPDATE is a transaction-scoped row lock on PostgreSQL and the
        // other supported relational providers. Keeping it in the transaction
        // that creates the child, reservation, and queue entry serializes members
        // of the same workspace even though idempotency keys are caller-scoped.
        var lockedSource = await db.GenerationJobs
            .Where(row => row.Id == jobId && row.JobType == replaySource.JobType)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, row => row.Status), cancellationToken);
        if (lockedSource != 1)
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status404NotFound,
                GenerationJobErrorCodes.NotFound, "Job not found.");

        // The first lookup can race; this is the decisive read after acquiring the
        // source lock. A different member receives a conflict, while the original
        // caller can safely replay the existing child.
        existingChildren = await db.GenerationJobs.AsNoTracking()
            .Where(job => job.RetryOfJobId == jobId)
            .OrderBy(job => job.CreatedAt)
            .ToListAsync(cancellationToken);
        if (existingChildren.Count > 0)
        {
            var sameCallerChild = existingChildren.FirstOrDefault(job => job.CreatedByUserId == userId
                && string.Equals(job.IdempotencyKey, stableIdempotencyKey, StringComparison.Ordinal));
            if (sameCallerChild is not null)
                return ResearchSocialRetryAdmissionResult.FromJob(sameCallerChild);
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status409Conflict,
                "RESEARCH_SOCIAL_RETRY_ALREADY_CREATED", "A retry already exists for this job.");
        }

        // Re-read source/proof/reservation/caps under the lock. Receipt reconciliation
        // already ran before the transaction; skipping its nested transaction here is
        // safe because this fresh evaluation requires the reconciled ledger to match.
        current = await EvaluateCurrentAsync(userId, jobId, expectedJobType, cancellationToken,
            recordVerifiedReceipt: false, checkForRetryChild: false);
        if (!current.Allowed) return current.Result;
        if (!string.Equals(claims.Snapshot, current.Snapshot, StringComparison.Ordinal))
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status409Conflict,
                "RESEARCH_SOCIAL_RETRY_CONFIRMATION_STALE", "The job or cost estimate changed. Review the retry details again.");
        if (current.ConfirmationRequired && !request.Confirmed)
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status400BadRequest,
                "RESEARCH_SOCIAL_RETRY_CONFIRMATION_REQUIRED", "Explicit confirmation is required before queueing this retry.");

        // Re-run both the feature-level daily/monthly spending policy and the
        // shared user/workspace/project guardrails immediately before CreateAsync.
        // CreateAsync then rechecks its own guardrail and commits the new job,
        // reservation and queue transition in one transaction. The source Usage
        // transaction is left untouched, so an earlier actual is never copied or
        // counted a second time.
        var estimate = current.Estimate!;
        var feature = FeatureFor(expectedJobType);
        var usagePreflight = await usageCostControl.CheckPreflightAsync(
            current.Source!.WorkspaceId, feature, estimate.AmountUsd, cancellationToken);
        if (!usagePreflight.Allowed)
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status429TooManyRequests,
                usagePreflight.RejectionCode ?? "COST_GUARDRAIL_REJECTED",
                usagePreflight.RejectionMessage ?? "This operation exceeds a configured safety limit.");

        var guardrail = await costGuardrails.EvaluateAsync(
            userId, current.Source.WorkspaceId, current.Source.ProjectId, estimate,
            request.Confirmed, cancellationToken);
        if (!guardrail.Allowed)
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status429TooManyRequests,
                guardrail.RejectionCode ?? "GENERATION_COST_CAP_EXCEEDED",
                guardrail.RejectionMessage ?? "This generation exceeds a configured safety limit.");
        if (guardrail.ConfirmationRequired && !request.Confirmed)
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status400BadRequest,
                "RESEARCH_SOCIAL_RETRY_CONFIRMATION_REQUIRED", "Explicit confirmation is required before queueing this retry.");

        try
        {
            var job = await jobs.CreateAsync(userId, new CreateGenerationJobRequest
            {
                WorkspaceId = current.Source.WorkspaceId,
                ProjectId = current.Source.ProjectId,
                JobType = current.Source.JobType,
                Title = current.Source.Title,
                InputJson = current.Source.InputJson,
                EstimatedProviderCostUsd = usagePreflight.EstimatedProviderCostUsd,
                InternalCostEstimate = estimate,
                InternalCostEstimateJson = estimate.ToJson(),
                ConfirmationAccepted = request.Confirmed,
                InternalResearchSocialRetryProofValidated = true,
            }, cancellationToken, stableIdempotencyKey, requestId: null, retryOfJobId: current.Source.Id);
            await transaction.CommitAsync(cancellationToken);
            return ResearchSocialRetryAdmissionResult.FromJob(job);
        }
        catch (GenerationJobForbiddenException)
        {
            return ResearchSocialRetryAdmissionResult.Error(StatusCodes.Status404NotFound,
                GenerationJobErrorCodes.NotFound, "Job not found.");
        }
        catch (GenerationJobValidationException exception)
        {
            var capRejected = exception.Code.Contains("CAP", StringComparison.OrdinalIgnoreCase)
                || exception.Code.Contains("COST", StringComparison.OrdinalIgnoreCase)
                || exception.Code == "WORKSPACE_COST_UNKNOWN"
                || exception.Code == "USER_COST_UNKNOWN"
                || exception.Code == "PROJECT_COST_UNKNOWN";
            return ResearchSocialRetryAdmissionResult.Error(
                capRejected ? StatusCodes.Status429TooManyRequests : StatusCodes.Status409Conflict,
                exception.Code, exception.Message);
        }
    }

    private async Task<CurrentRetryEvaluation> EvaluateCurrentAsync(
        Guid userId,
        Guid jobId,
        string expectedJobType,
        CancellationToken cancellationToken,
        bool recordVerifiedReceipt = true,
        bool checkForRetryChild = true)
    {
        var source = await jobs.GetAsync(userId, jobId, cancellationToken);
        if (source is null || !string.Equals(source.JobType, expectedJobType, StringComparison.OrdinalIgnoreCase))
            return CurrentRetryEvaluation.Reject(StatusCodes.Status404NotFound, GenerationJobErrorCodes.NotFound, "Job not found.");
        var unavailable = string.Equals(expectedJobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)
            ? GenerationStudioAvailability.ForResearch(researchOptions.Value)
            : GenerationStudioAvailability.ForSocial(socialOptions.Value);
        if (unavailable is not null)
            return CurrentRetryEvaluation.Reject(StatusCodes.Status503ServiceUnavailable, unavailable.Code, unavailable.Message);
        if (source.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled))
            return CurrentRetryEvaluation.Reject(StatusCodes.Status409Conflict, "RETRY_SOURCE_NOT_TERMINAL", "Only failed or cancelled jobs can be retried.");
        if (!string.IsNullOrWhiteSpace(source.ResultJson)
            || source.Outputs.Count > 0
            || await db.GenerationJobOutputs.AsNoTracking().AnyAsync(output => output.GenerationJobId == source.Id, cancellationToken)
            || await db.Assets.AsNoTracking().AnyAsync(asset => asset.SourceGenerationJobId == source.Id, cancellationToken))
            return CurrentRetryEvaluation.Reject(StatusCodes.Status409Conflict, "RETRY_RESULT_ALREADY_AVAILABLE", "A result is already available for this job.");
        if (checkForRetryChild
            && await db.GenerationJobs.AsNoTracking().AnyAsync(retry => retry.RetryOfJobId == source.Id, cancellationToken))
            return CurrentRetryEvaluation.Reject(StatusCodes.Status409Conflict, "RESEARCH_SOCIAL_RETRY_ALREADY_CREATED", "A retry already exists for this job.");

        var attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJobId == source.Id)
            .OrderBy(attempt => attempt.AttemptNumber)
            .ThenBy(attempt => attempt.Id)
            .ToListAsync(cancellationToken);
        if (source.ErrorCode == GenerationJobErrorCodes.ProviderOutcomeUnconfirmed && attempts.Count == 0)
            return ProviderProofRequired();
        var outcomeAttempts = attempts
            .Where(attempt => !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt))
            .ToList();
        if (outcomeAttempts.Any(attempt => attempt.Status == GenerationProviderAttemptStatus.NotDispatched))
            return ProviderProofRequired();

        if (recordVerifiedReceipt)
        {
            foreach (var attempt in outcomeAttempts)
            {
                if (ProviderSpendReceiptValidation.TryGetPersistedReceipt(attempt) is not null) continue;
                if (!await ReconcileTerminalAttemptAsync(source, attempt, cancellationToken))
                    return ProviderProofRequired();
            }

            // Read back what the authenticated finalizer actually committed. The
            // subsequent ledger reconciliation and quote snapshot use only durable
            // receipt state, never a transient verifier response.
            attempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(attempt => attempt.GenerationJobId == source.Id)
                .OrderBy(attempt => attempt.AttemptNumber)
                .ThenBy(attempt => attempt.Id)
                .ToListAsync(cancellationToken);
            outcomeAttempts = attempts
                .Where(attempt => !ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt))
                .ToList();
        }

        var verifiedReceipts = new List<(GenerationProviderAttempt Attempt, VerifiedProviderSpendReceipt Receipt)>();
        foreach (var attempt in outcomeAttempts)
        {
            var receipt = ProviderSpendReceiptValidation.TryGetPersistedReceipt(attempt);
            if (receipt is null || !ProviderSpendReceiptValidation.PersistedReceiptMatches(attempt, receipt))
                return ProviderProofRequired();
            verifiedReceipts.Add((attempt, receipt));
        }
        if (verifiedReceipts.Select(item => (
                item.Attempt.Provider, item.Attempt.ProviderAccountKey, item.Receipt.ReceiptId))
            .Distinct().Count() != verifiedReceipts.Count)
            return ProviderProofRequired();

        var priorVerifiedSpend = verifiedReceipts.Sum(item => item.Receipt.Kind == ProviderSpendReceiptKind.FinalCost
            ? item.Receipt.FinalCostUsd : 0m);
        if (recordVerifiedReceipt && verifiedReceipts.Count > 0)
        {
            var latest = verifiedReceipts[^1];
            if (!await ResearchSocialProviderReceipt.RecordAsync(
                    db, source, latest.Attempt, latest.Receipt, cancellationToken))
                return ProviderProofRequired();
        }

        var feature = FeatureFor(expectedJobType);
        var usageRows = await db.UsageTransactions.AsNoTracking()
            .Where(row => row.GenerationJobId == source.Id)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync(cancellationToken);
        if (usageRows.Count != 1) return ProviderProofRequired();
        var usageRow = usageRows[0];
        var terminalLedger = usageRow.Status is UsageTransactionStatus.Failed or UsageTransactionStatus.Cancelled;
        var exactReservation = usageRow.WorkspaceId == source.WorkspaceId
            && usageRow.UserId == source.CreatedByUserId
            && usageRow.ProjectId == source.ProjectId
            && usageRow.RequestId == $"generation:{source.Id:N}"
            && usageRow.Feature == feature
            && !usageRow.IsBillable && usageRow.ChargedAmount == 0m
            && usageRow.ReversedAmount == 0m && usageRow.BillableAt is null;
        if (!exactReservation || !terminalLedger || !usageRow.ProviderCostKnown
            || usageRow.Currency != UsageCurrencies.Usd || usageRow.CostBasis != UsageCostBasis.Actual
            || usageRow.ProviderCostUsd != priorVerifiedSpend)
            return ProviderProofRequired();

        var estimate = EstimateFor(source, out var estimateError);
        if (estimateError is not null)
            return CurrentRetryEvaluation.Reject(estimateError.StatusCode, estimateError.Code, estimateError.Message);
        var usagePreflight = await usageCostControl.CheckPreflightAsync(source.WorkspaceId, feature, estimate.AmountUsd, cancellationToken);
        if (!usagePreflight.Allowed)
            return CurrentRetryEvaluation.Reject(StatusCodes.Status429TooManyRequests,
                usagePreflight.RejectionCode ?? "COST_GUARDRAIL_REJECTED",
                usagePreflight.RejectionMessage ?? "This operation exceeds a configured safety limit.");

        var guardrail = await costGuardrails.EvaluateAsync(userId, source.WorkspaceId, source.ProjectId, estimate,
            confirmationAccepted: false, cancellationToken);
        if (!guardrail.Allowed)
            return CurrentRetryEvaluation.Reject(StatusCodes.Status429TooManyRequests,
                guardrail.RejectionCode ?? "GENERATION_COST_CAP_EXCEEDED",
                guardrail.RejectionMessage ?? "This generation exceeds a configured safety limit.");

        var attemptState = string.Join(";", attempts.Select(attempt => string.Join(",",
            attempt.Id.ToString("N"), attempt.Status, attempt.Provider, attempt.ProviderAccountKey ?? "",
            attempt.Capability ?? "", attempt.JobConcurrencyToken.ToString("N"), attempt.ProviderExecutionId ?? "",
            attempt.ProviderSpendReceiptId ?? "", attempt.ProviderSpendReceiptDigest ?? "",
            attempt.ProviderSpendReceiptKind ?? "", attempt.ProviderSpendReceiptSource ?? "",
            attempt.ProviderSpendReceiptVerifiedAt?.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "",
            attempt.ActualProviderCostKnown ? "1" : "0",
            attempt.ActualProviderCostUsd?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            attempt.Currency ?? "")));
        var usageState = string.Join(";", usageRows.Select(row => string.Join(",",
            row.Id.ToString("N"), row.Status, row.ProviderCostKnown ? "1" : "0",
            row.ProviderCostUsd.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Currency,
            row.CostBasis ?? "", row.EstimatedProviderCostUsd?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            row.IsBillable ? "1" : "0", row.ChargedAmount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            row.ReversedAmount.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        var outputState = string.Join(";", source.Outputs.Select(output => output.Id.ToString("N")));
        var snapshotJson = JsonSerializer.Serialize(new RetrySnapshot(
            source.Id, userId, source.WorkspaceId, source.ProjectId, source.JobType,
            source.Status, source.ConcurrencyToken, source.RetryCount,
            source.InputJson, source.ResultJson, outputState, attemptState, usageState, priorVerifiedSpend,
            estimate.ToJson(), guardrail.WorkspaceCap, guardrail.UserCap, guardrail.ProjectCap), JsonOptions);
        var snapshot = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return CurrentRetryEvaluation.Allow(source, estimate, snapshot,
            priorVerifiedSpend > 0m || guardrail.ConfirmationRequired, priorVerifiedSpend);
    }

    private static CurrentRetryEvaluation ProviderProofRequired() => CurrentRetryEvaluation.Reject(
        StatusCodes.Status409Conflict,
        GenerationJobErrorCodes.ProviderOutcomeRetryBlocked,
        "Prior provider exposure is unresolved. Every possibly dispatched attempt needs a unique matching persisted verified receipt, or durable proof that it was not dispatched; the reservation remains held.");

    private async Task<bool> ReconcileTerminalAttemptAsync(
        GenerationJob source,
        GenerationProviderAttempt attempt,
        CancellationToken cancellationToken)
    {
        if (receiptBudget is null
            || source.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled)
            || attempt.Status == GenerationProviderAttemptStatus.NotDispatched
            || ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt))
            return false;

        // Lease recovery rotates the job's current token. The attempt's durable token
        // is the immutable identity required for authenticated provider readback; use
        // a detached verifier context and never rewrite the terminal job or its token.
        var attemptContext = new GenerationJob
        {
            Id = source.Id,
            ConcurrencyToken = attempt.JobConcurrencyToken,
        };
        var receipt = await receiptBudget.VerifyProviderSpendReceiptAsync(
            attemptContext, attempt, adapterUsage: null, cancellationToken: cancellationToken);
        if (receipt is null || !ProviderSpendReceiptValidation.Matches(attempt, receipt))
            return false;

        var terminalAttemptStatus = source.Status == GenerationJobStatus.Cancelled
            ? GenerationProviderAttemptStatus.Cancelled
            : GenerationProviderAttemptStatus.Failed;
        return await receiptBudget.FinalizeWithVerifiedProviderSpendReceiptAsync(
            attempt, receipt, terminalAttemptStatus, source.ErrorCode, cancellationToken);
    }

    private GenerationCostEstimate EstimateFor(GenerationJob source, out RetryEstimateError? error)
    {
        error = null;
        if (string.Equals(source.JobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase))
        {
            var options = researchOptions.Value;
            if (!ResearchGenerationContractMapper.TryDeserializeInput(source.InputJson, out var input)
                || input is null
                || input.Question is null
                || input.Title is null
                || input.Depth is null
                || input.ReportType is null
                || input.Language is null
                || input.PreferredDomains is null
                || input.ExcludedDomains is null
                || input.AttachmentIds is null)
            {
                error = new RetryEstimateError(StatusCodes.Status400BadRequest,
                    GenerationJobErrorCodes.ResearchRequestInvalid, "The research request is invalid.");
                return GenerationCostEstimate.Unknown("research_request_invalid");
            }

            try
            {
                ResearchGenerationRequestValidator.Validate(input, options);
            }
            catch (ResearchRequestValidationException exception)
            {
                error = new RetryEstimateError(StatusCodes.Status400BadRequest, exception.Code, exception.Message);
                return GenerationCostEstimate.Unknown("research_request_invalid");
            }

            if (input.WorkspaceId != source.WorkspaceId || input.ProjectId != source.ProjectId)
            {
                error = new RetryEstimateError(StatusCodes.Status400BadRequest,
                    GenerationJobErrorCodes.ResearchRequestInvalid, "The research request scope does not match its source job.");
                return GenerationCostEstimate.Unknown("research_request_scope_mismatch");
            }
            if (input.AttachmentIds.Any(id => id == Guid.Empty))
            {
                error = new RetryEstimateError(StatusCodes.Status400BadRequest,
                    GenerationJobErrorCodes.ResearchSourceUnavailable, "One or more selected source files are unavailable.");
                return GenerationCostEstimate.Unknown("research_source_unavailable");
            }

            var quote = ResearchGenerationCostEstimator.Quote(
                options, input.UseWebSources, modelRouter, modelCatalog, aiOptions.Value.OpenAI.BaseUrl);
            if (!quote.IsKnown || quote.AmountUsd is null)
                error = new RetryEstimateError(StatusCodes.Status503ServiceUnavailable,
                    ResearchGenerationErrorCodes.PricingUnavailable,
                    "Research pricing is not configured for every enabled provider stage.");
            return quote;
        }

        var socialOptionsValue = socialOptions.Value;
        var socialAmount = SocialGenerationCostEstimator.Estimate(socialOptionsValue);
        return socialAmount.HasValue
            ? new GenerationCostEstimate(true, socialAmount, UsageCurrencies.Usd, null, null, null, [])
            : GenerationCostEstimate.Unknown("social_rate_missing");
    }

    private sealed record RetryEstimateError(int StatusCode, string Code, string Message);

    private static UsageFeature FeatureFor(string jobType) =>
        string.Equals(jobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase)
            ? UsageFeature.Research
            : UsageFeature.Social;

    private sealed record RetryConfirmationClaims(int Version, Guid UserId, Guid JobId, string JobType, string Snapshot, DateTime IssuedAtUtc);
    private sealed record RetrySnapshot(
        Guid JobId,
        Guid UserId,
        Guid WorkspaceId,
        Guid? ProjectId,
        string JobType,
        GenerationJobStatus Status,
        Guid ConcurrencyToken,
        int RetryCount,
        string InputJson,
        string? ResultJson,
        string OutputState,
        string AttemptState,
        string UsageState,
        decimal PriorVerifiedProviderSpendUsd,
        string CostEstimateJson,
        GenerationCostCapState? WorkspaceCap,
        GenerationCostCapState? UserCap,
        GenerationCostCapState? ProjectCap);

    private sealed record CurrentRetryEvaluation(
        bool Allowed,
        int StatusCode,
        string? ErrorCode,
        string? ErrorMessage,
        GenerationJob? Source,
        GenerationCostEstimate? Estimate,
        string? Snapshot,
        bool ConfirmationRequired,
        decimal PriorVerifiedProviderSpendUsd)
    {
        public ResearchSocialRetryAdmissionResult Result => ResearchSocialRetryAdmissionResult.Error(StatusCode, ErrorCode!, ErrorMessage!);
        public static CurrentRetryEvaluation Reject(int statusCode, string code, string message) => new(false, statusCode, code, message, null, null, null, false, 0m);
        public static CurrentRetryEvaluation Allow(GenerationJob source, GenerationCostEstimate estimate, string snapshot, bool confirmationRequired, decimal priorVerifiedProviderSpendUsd) =>
            new(true, 200, null, null, source, estimate, snapshot, confirmationRequired, priorVerifiedProviderSpendUsd);
    }
}

public sealed class ResearchSocialRetryConfirmationRequest
{
    [Required, StringLength(8192, MinimumLength = 1)]
    public string ConfirmationToken { get; set; } = string.Empty;

    public bool Confirmed { get; set; }
}

public sealed record ResearchSocialRetryQuoteDto(
    Guid JobId,
    bool ConfirmationRequired,
    decimal PriorVerifiedProviderSpendUsd,
    decimal? EstimatedNextAttemptProviderCostUsd,
    string Currency,
    string ConfirmationToken);

public sealed record ResearchSocialRetryAdmissionResult(
    int StatusCode,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    ResearchSocialRetryQuoteDto? Quote = null,
    GenerationJob? Job = null)
{
    public bool Succeeded => ErrorCode is null;
    public static ResearchSocialRetryAdmissionResult Error(int statusCode, string code, string message) => new(statusCode, code, message);
    public static ResearchSocialRetryAdmissionResult FromQuote(ResearchSocialRetryQuoteDto quote) => new(StatusCodes.Status200OK, Quote: quote);
    public static ResearchSocialRetryAdmissionResult FromJob(GenerationJob job) => new(StatusCodes.Status202Accepted, Job: job);
}
