using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Usage;

namespace Taslim.Api.Generation;

/// <summary>
/// Holds the normal Research/Social retry confirmation boundary. It deliberately
/// fails closed after every possibly-dispatched provider attempt: the current
/// ResearchSocialProviderReceipt path consumes adapter AiUsageMetadata and is not
/// a provider-authenticated final-spend receipt. No such durable proof source is
/// currently wired into the application, so customer confirmation alone cannot
/// authorize a second paid dispatch.
/// </summary>
public sealed class ResearchSocialRetryAdmissionService(
    IGenerationJobService jobs,
    TaslimDbContext db,
    IUsageCostControl usageCostControl,
    IGenerationCostGuardrailService costGuardrails,
    IOptions<ResearchGenerationOptions> researchOptions,
    IOptions<SocialGenerationOptions> socialOptions,
    IDataProtectionProvider protectionProvider,
    TimeProvider timeProvider)
{
    public const string DedicatedRetryRouteRequiredCode = "RESEARCH_SOCIAL_RETRY_STUDIO_ROUTE_REQUIRED";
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
            PriorVerifiedProviderSpendUsd: 0m,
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
        var stableIdempotencyKey = $"research-social-retry-v1-{jobId:N}";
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

        var current = await EvaluateCurrentAsync(userId, jobId, expectedJobType, cancellationToken);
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
            }, cancellationToken, stableIdempotencyKey, requestId: null, retryOfJobId: current.Source.Id);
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
        CancellationToken cancellationToken)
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
        if (source.ErrorCode == GenerationJobErrorCodes.ProviderOutcomeUnconfirmed)
            return ProviderProofRequired();
        if (!string.IsNullOrWhiteSpace(source.ResultJson)
            || source.Outputs.Count > 0
            || await db.GenerationJobOutputs.AsNoTracking().AnyAsync(output => output.GenerationJobId == source.Id, cancellationToken)
            || await db.Assets.AsNoTracking().AnyAsync(asset => asset.SourceGenerationJobId == source.Id, cancellationToken))
            return CurrentRetryEvaluation.Reject(StatusCodes.Status409Conflict, "RETRY_RESULT_ALREADY_AVAILABLE", "A result is already available for this job.");
        if (await db.GenerationJobs.AsNoTracking().AnyAsync(retry => retry.RetryOfJobId == source.Id, cancellationToken))
            return CurrentRetryEvaluation.Reject(StatusCodes.Status409Conflict, "RESEARCH_SOCIAL_RETRY_ALREADY_CREATED", "A retry already exists for this job.");

        var attempts = await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJobId == source.Id)
            .OrderBy(attempt => attempt.AttemptNumber)
            .ThenBy(attempt => attempt.Id)
            .ToListAsync(cancellationToken);

        // There is no provider-authenticated final-spend receipt entity or source
        // on this branch. In particular, ActualProviderCostKnown and matching
        // adapter AiUsageMetadata written by ResearchSocialProviderReceipt are not
        // sufficient proof. This branch also predates the explicit NotDispatched
        // attempt state; therefore every persisted legacy attempt, including
        // Rejected, remains held. No attempt row is necessary but not sufficient:
        // usage must also be settled with no positive or unresolved exposure.
        if (attempts.Count > 0) return ProviderProofRequired();

        var feature = FeatureFor(expectedJobType);
        var usageRows = await db.UsageTransactions.AsNoTracking()
            .Where(row => row.GenerationJobId == source.Id)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync(cancellationToken);
        if (usageRows.Any(row => row.Status == UsageTransactionStatus.Pending
                || row.ProviderCostKnown && row.ProviderCostUsd != 0m
                || (row.Status is UsageTransactionStatus.Failed or UsageTransactionStatus.Completed or UsageTransactionStatus.Refunded)
                    && !row.ProviderCostKnown))
            return ProviderProofRequired();

        var estimate = EstimateFor(expectedJobType);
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
            attempt.Id.ToString("N"), attempt.Status, attempt.Capability ?? "", attempt.JobConcurrencyToken.ToString("N"),
            attempt.ActualProviderCostKnown ? "1" : "0",
            attempt.ActualProviderCostUsd?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            attempt.Currency ?? "")));
        var outputState = string.Join(";", source.Outputs.Select(output => output.Id.ToString("N")));
        var snapshotJson = JsonSerializer.Serialize(new RetrySnapshot(
            source.Id, userId, source.WorkspaceId, source.ProjectId, source.JobType,
            source.Status, source.ConcurrencyToken, source.RetryCount,
            source.InputJson, source.ResultJson, outputState, attemptState,
            estimate.ToJson(), guardrail.WorkspaceCap, guardrail.UserCap, guardrail.ProjectCap), JsonOptions);
        var snapshot = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return CurrentRetryEvaluation.Allow(source, estimate, snapshot, guardrail.ConfirmationRequired);
    }

    private static CurrentRetryEvaluation ProviderProofRequired() => CurrentRetryEvaluation.Reject(
        StatusCodes.Status409Conflict,
        GenerationJobErrorCodes.ProviderOutcomeRetryBlocked,
        "Prior provider exposure is unresolved. Adapter-reported usage is not an authenticated final-spend receipt, so no new paid attempt can be authorized until provider receipt reconciliation is available.");

    private GenerationCostEstimate EstimateFor(string jobType)
    {
        if (string.Equals(jobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase))
        {
            var options = researchOptions.Value;
            var amount = ResearchGenerationCostEstimator.Estimate(options);
            return amount.HasValue
                ? new GenerationCostEstimate(true, amount, UsageCurrencies.Usd, options.PricingVersion, null, options.PricingSource, [])
                : GenerationCostEstimate.Unknown("research_rate_missing");
        }

        var socialOptionsValue = socialOptions.Value;
        var socialAmount = SocialGenerationCostEstimator.Estimate(socialOptionsValue);
        return socialAmount.HasValue
            ? new GenerationCostEstimate(true, socialAmount, UsageCurrencies.Usd, null, null, null, [])
            : GenerationCostEstimate.Unknown("social_rate_missing");
    }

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
        bool ConfirmationRequired)
    {
        public ResearchSocialRetryAdmissionResult Result => ResearchSocialRetryAdmissionResult.Error(StatusCode, ErrorCode!, ErrorMessage!);
        public static CurrentRetryEvaluation Reject(int statusCode, string code, string message) => new(false, statusCode, code, message, null, null, null, false);
        public static CurrentRetryEvaluation Allow(GenerationJob source, GenerationCostEstimate estimate, string snapshot, bool confirmationRequired) => new(true, 200, null, null, source, estimate, snapshot, confirmationRequired);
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
