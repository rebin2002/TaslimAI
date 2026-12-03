using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Infrastructure;
using Taslim.Api.Social;
using Taslim.Api.Usage;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/social-generation")]
public sealed class SocialGenerationController(
    IGenerationJobService jobs,
    IOptions<SocialGenerationOptions> options,
    IUsageCostControl costControl,
    WorkspaceAccessService access,
    ResearchSocialRetryAdmissionService retryAdmission) : ControllerBase
{
    [HttpPost("jobs")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.ExpensiveAi)]
    public async Task<IActionResult> Create([FromBody] SocialGenerationRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var expectedUser = Request.Headers["X-Taslim-Expected-User"].FirstOrDefault();
            if (expectedUser is not null && (!Guid.TryParse(expectedUser, out var expectedUserId) || expectedUserId != GetUserId()))
                return ApiResults.Error(this, StatusCodes.Status409Conflict, "AUTHENTICATED_USER_CHANGED", "Your session changed. Please review your request and try again.");
            if (GenerationStudioAvailability.ForSocial(options.Value) is { } unavailable)
                return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, unavailable.Code, unavailable.Message);
            var idempotencyKey = Request.Headers["Idempotency-Key"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(idempotencyKey)) return ApiResults.Error(this, StatusCodes.Status400BadRequest, "IDEMPOTENCY_KEY_REQUIRED", "A unique Idempotency-Key header is required for social generation.");
            var input = SocialGenerationContractMapper.ToInput(request);
            SocialGenerationRequestValidator.Validate(input, options.Value);
            if (!await access.IsMemberAsync(GetUserId(), input.WorkspaceId, cancellationToken)) return Forbid();
            var preflight = await costControl.CheckPreflightAsync(input.WorkspaceId, UsageFeature.Social, SocialGenerationCostEstimator.Estimate(options.Value), cancellationToken);
            if (!preflight.Allowed) return ApiResults.Error(this, StatusCodes.Status429TooManyRequests, preflight.RejectionCode ?? "COST_GUARDRAIL_REJECTED", preflight.RejectionMessage ?? "This operation exceeds a configured safety limit.");
            var job = await jobs.CreateAsync(GetUserId(), new CreateGenerationJobRequest
            {
                WorkspaceId = input.WorkspaceId,
                ProjectId = input.ProjectId,
                JobType = GenerationJobTypes.SocialGenerate,
                Title = TruncateTitle(input.Prompt),
                InputJson = SocialGenerationContractMapper.SerializeInput(input),
                EstimatedProviderCostUsd = preflight.EstimatedProviderCostUsd,
            }, cancellationToken, idempotencyKey);
            return Accepted(new CreateSocialGenerationResponse(GenerationJobContractMapper.ToDto(job)));
        }
        catch (SocialRequestValidationException exception) { return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message); }
        catch (GenerationJobValidationException exception) { return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message); }
        catch (GenerationJobForbiddenException) { return Forbid(); }
        catch (UsageGuardrailRejectedException exception) { return ApiResults.Error(this, StatusCodes.Status429TooManyRequests, exception.Code, exception.Message); }
    }

    [HttpGet("jobs/{jobId:guid}/retry-quote")]
    public async Task<IActionResult> RetryQuote(Guid jobId, CancellationToken cancellationToken)
    {
        var result = await retryAdmission.GetQuoteAsync(GetUserId(), jobId, GenerationJobTypes.SocialGenerate, cancellationToken);
        return result.Quote is not null
            ? Ok(result.Quote)
            : ApiResults.Error(this, result.StatusCode, result.ErrorCode!, result.ErrorMessage!);
    }

    [HttpPost("jobs/{jobId:guid}/retry")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.ExpensiveAi)]
    public async Task<IActionResult> Retry(Guid jobId, [FromBody] ResearchSocialRetryConfirmationRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return ApiResults.Validation(this);
        if (string.IsNullOrWhiteSpace(Request.Headers["Idempotency-Key"].FirstOrDefault()))
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, "IDEMPOTENCY_KEY_REQUIRED", "A unique Idempotency-Key header is required for Social retries.");
        try
        {
            var result = await retryAdmission.ConfirmAsync(GetUserId(), jobId, GenerationJobTypes.SocialGenerate, request, cancellationToken);
            return result.Job is not null
                ? Accepted(GenerationJobContractMapper.ToDto(result.Job))
                : ApiResults.Error(this, result.StatusCode, result.ErrorCode!, result.ErrorMessage!);
        }
        catch (GenerationJobForbiddenException) { return Forbid(); }
    }

    private Guid GetUserId() => Guid.Parse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? throw new InvalidOperationException("Authenticated user identifier is missing."));

    // Job titles derive from the user prompt. Cutting at the 160-character
    // boundary must never split a surrogate pair, which would persist a
    // dangling high surrogate and emit invalid JSON string content — the same
    // rule the document contract enforces for provider payloads.
    private static string TruncateTitle(string prompt)
    {
        if (prompt.Length <= 160) return prompt;
        var length = 160;
        if (char.IsHighSurrogate(prompt[length - 1]) && length < prompt.Length && char.IsLowSurrogate(prompt[length]))
            length -= 1;
        return prompt[..length];
    }
}

public sealed record CreateSocialGenerationResponse(GenerationJobDto Job);
