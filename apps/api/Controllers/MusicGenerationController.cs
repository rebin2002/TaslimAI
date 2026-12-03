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
using Taslim.Api.Music;
using Taslim.Api.Usage;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/music-generation")]
public sealed class MusicGenerationController(
    IGenerationJobService jobs,
    IOptions<MusicGenerationOptions> options,
    IUsageCostControl costControl,
    IGenerationCostEstimator costEstimator,
    WorkspaceAccessService access) : ControllerBase
{
    [HttpPost("jobs")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.ExpensiveAi)]
    public async Task<IActionResult> Create([FromBody] MusicGenerationRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (!await access.IsMemberAsync(GetUserId(), request.WorkspaceId, cancellationToken))
                return Forbid();

            if (GenerationStudioAvailability.ForMusic(options.Value) is { } unavailable)
                return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, unavailable.Code, unavailable.Message);
            var input = MusicGenerationContractMapper.ToInput(request);
            MusicGenerationRequestValidator.Validate(input, options.Value);
            var estimate = costEstimator.Estimate(new GenerationCostEstimationRequest(
                options.Value.ProviderKey,
                options.Value.Model,
                MusicDurationSeconds: input.DurationSeconds));
            if (!estimate.IsKnown
                || estimate.AmountUsd is not { } quotedAmount
                || quotedAmount <= 0m
                || !string.Equals(estimate.Currency, UsageCurrencies.Usd, StringComparison.OrdinalIgnoreCase))
                return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, GenerationJobErrorCodes.MusicPricingUnavailable, "The configured music provider has no valid USD cost estimate.");

            var preflight = await costControl.CheckPreflightAsync(request.WorkspaceId, UsageFeature.Music, quotedAmount, cancellationToken);
            if (!preflight.Allowed)
                return ApiResults.Error(this, StatusCodes.Status429TooManyRequests, preflight.RejectionCode ?? "COST_GUARDRAIL_REJECTED", preflight.RejectionMessage ?? "This operation exceeds a configured safety limit.");
            var reservedAmount = preflight.EstimatedProviderCostUsd is { } preflightAmount
                ? Math.Max(quotedAmount, preflightAmount)
                : quotedAmount;
            var persistedQuote = estimate with { AmountUsd = reservedAmount };
            var job = await jobs.CreateAsync(GetUserId(), new CreateGenerationJobRequest
            {
                WorkspaceId = request.WorkspaceId,
                ProjectId = request.ProjectId,
                JobType = GenerationJobTypes.MusicGenerate,
                Title = request.Title,
                InputJson = System.Text.Json.JsonSerializer.Serialize(input),
                EstimatedProviderCostUsd = reservedAmount,
                InternalCostEstimate = persistedQuote,
                InternalCostEstimateJson = persistedQuote.ToJson(),
            }, cancellationToken, Request.Headers["Idempotency-Key"].FirstOrDefault());
            return Accepted(new CreateMusicGenerationResponse(GenerationJobContractMapper.ToDto(job)));
        }
        catch (MusicRequestValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message);
        }
        catch (GenerationJobValidationException exception)
        {
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, exception.Code, exception.Message);
        }
        catch (GenerationJobForbiddenException)
        {
            return Forbid();
        }
    }

    private Guid GetUserId() => Guid.Parse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? throw new InvalidOperationException("Authenticated user identifier is missing."));
}
