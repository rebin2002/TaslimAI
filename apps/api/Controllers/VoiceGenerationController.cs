using Taslim.Api.Operations;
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
using Taslim.Api.Usage;
using Taslim.Api.Voice;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/voice-generation")]
public sealed class VoiceGenerationController(
    IGenerationJobService jobs,
    IOptions<VoiceGenerationOptions> options,
    IUsageCostControl costControl,
    WorkspaceAccessService access,
    ProviderRouteCatalog? routes = null) : ControllerBase
{
    [HttpPost("jobs")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.ExpensiveAi)]
    public async Task<IActionResult> Create([FromBody] VoiceGenerationRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (!await access.IsMemberAsync(GetUserId(), request.WorkspaceId, cancellationToken))
                return Forbid();

            if (GenerationStudioAvailability.ForVoice(options.Value) is { } unavailable)
                return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, unavailable.Code, unavailable.Message);
            var input = VoiceGenerationContractMapper.ToInput(request);
            var profile = routes?.Voice(input) ?? options.Value;
            VoiceGenerationRequestValidator.Validate(input, profile);
            // Refuse a request the configured provider can never synthesise before the cost
            // guard, the durable job, or the usage reservation exist.
            VoiceGenerationAdmissionPolicy.ValidateProviderSupport(input, profile);
            var quote = VoiceGenerationCostEstimator.Estimate(input, profile);
            if (!quote.IsKnown || quote.AmountUsd is not { } quotedAmount || quotedAmount <= 0m)
                return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "VOICE_PRICING_UNAVAILABLE", "The configured voice provider has no valid USD cost estimate.");

            var preflight = await costControl.CheckPreflightAsync(request.WorkspaceId, UsageFeature.Voice, quotedAmount, cancellationToken);
            if (!preflight.Allowed)
                return ApiResults.Error(this, StatusCodes.Status429TooManyRequests, preflight.RejectionCode ?? "COST_GUARDRAIL_REJECTED", preflight.RejectionMessage ?? "This operation exceeds a configured safety limit.");

            // Do not let an absent or rounded-down preflight echo weaken the quote saved on
            // the job. A more conservative guard result, if any, remains the reservation.
            var reservedAmount = preflight.EstimatedProviderCostUsd is { } preflightAmount
                ? Math.Max(quotedAmount, preflightAmount)
                : quotedAmount;
            var persistedQuote = quote with
            {
                AmountUsd = reservedAmount,
                Components = quote.Components.Select(component => component with { AmountUsd = reservedAmount }).ToArray(),
            };

            var job = await jobs.CreateAsync(GetUserId(), new CreateGenerationJobRequest
            {
                WorkspaceId = request.WorkspaceId,
                ProjectId = request.ProjectId,
                JobType = GenerationJobTypes.VoiceGenerate,
                Title = request.Title,
                InputJson = VoiceGenerationContractMapper.SerializeInput(input),
                EstimatedProviderCostUsd = reservedAmount,
                InternalCostEstimate = persistedQuote,
                InternalCostEstimateJson = persistedQuote.ToJson(),
            }, cancellationToken, Request.Headers["Idempotency-Key"].FirstOrDefault());
            return Accepted(new CreateVoiceGenerationResponse(GenerationJobContractMapper.ToDto(job)));
        }
        catch (RouteBlockedException)
        {
            return ApiResults.Error(this, 503, "ROUTE_UNAVAILABLE", "No approved route is available for this request.");
        }
        catch (VoiceRequestValidationException exception)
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
