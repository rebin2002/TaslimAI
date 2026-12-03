using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;

namespace Taslim.Api.Infrastructure;

/// <summary>
/// The generic generation endpoint accepts multiple job types, but new Social creation
/// and retry work must use the same expensive-AI policy as the dedicated Social endpoint.
/// Matching authorized retry replays remain on the ordinary request policy and do not
/// consume new-work quota. Routing and authentication have completed by this point.
/// Small known-length request inspection uses MVC's JSON formatter so classification agrees
/// with later model binding, including supported charsets. Large or unknown-length generic
/// creates fail closed to the shared expensive-AI policy without reading their bodies.
/// </summary>
public sealed class SocialGenerationRateLimitClassificationMiddleware(
    RequestDelegate next,
    IOptions<MvcOptions> mvcOptions,
    IModelMetadataProvider metadataProvider)
{
    // The generic endpoint can accept bodies up to Kestrel's 30,000,000-byte limit. Do not
    // parse or buffer those bodies before rate limiting; conservatively classify anything
    // outside this small, explicit inspection window as expensive AI work.
    private const long MaximumInspectionBytes = 64 * 1024;
    private const int BufferMemoryThresholdBytes = 32 * 1024;

    private readonly SystemTextJsonInputFormatter? jsonInputFormatter = mvcOptions.Value.InputFormatters
        .OfType<SystemTextJsonInputFormatter>()
        .FirstOrDefault();

    public async Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (context.User.Identity?.IsAuthenticated == true
            && HttpMethods.IsPost(context.Request.Method)
            && endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>() is
                { ControllerName: "GenerationJobs", ActionName: "Create" }
            && await IsSocialRequestAsync(context.Request, context.RequestAborted))
        {
            // Replace the generic action's one existing policy with the same named
            // ExpensiveAi policy used by SocialGenerationController. This avoids
            // charging a request to both buckets.
            context.SetEndpoint(WithRateLimitPolicy(endpoint, RateLimiting.ExpensiveAi));
        }
        else if (context.User.Identity?.IsAuthenticated == true
            && HttpMethods.IsPost(context.Request.Method)
            && endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>() is
                { ControllerName: "GenerationJobs", ActionName: "Retry" }
            && Guid.TryParse(context.Request.RouteValues["id"]?.ToString(), out var jobId)
            && Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            var jobs = context.RequestServices.GetRequiredService<IGenerationJobService>();
            var source = await jobs.GetAsync(userId, jobId, context.RequestAborted);
            if (source is not null && string.Equals(source.JobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase))
            {
                var idempotencyKey = context.Request.Headers["Idempotency-Key"].FirstOrDefault();
                try
                {
                    var replay = await jobs.FindExistingSocialRetryReplayAsync(userId, jobId, idempotencyKey, context.RequestAborted);
                    context.SetEndpoint(WithRateLimitPolicy(endpoint, replay is null ? RateLimiting.ExpensiveAi : RateLimiting.Generation));
                }
                catch (GenerationJobValidationException)
                {
                    // Invalid or ineligible retries remain governed by the endpoint's
                    // original policy; the controller returns the canonical response.
                }
            }
        }
        else if (context.User.Identity?.IsAuthenticated == true
            && HttpMethods.IsPost(context.Request.Method)
            && endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>() is
                { ControllerName: "SocialGeneration", ActionName: "Retry" }
            && Guid.TryParse(context.Request.RouteValues["jobId"]?.ToString(), out var dedicatedJobId)
            && Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var dedicatedUserId))
        {
            var jobs = context.RequestServices.GetRequiredService<IGenerationJobService>();
            var stableIdempotencyKey = $"{ResearchSocialRetryAdmissionService.DedicatedRetryIdempotencyKeyPrefix}{dedicatedJobId:N}";
            try
            {
                // The confirmed route ignores the request key after validating its presence;
                // its durable child uses this source-bound stable key. Replays return that
                // child before evaluating cost or creating work, so they belong to the
                // ordinary request bucket rather than spending another expensive-AI permit.
                var replay = await jobs.FindExistingSocialRetryReplayAsync(
                    dedicatedUserId, dedicatedJobId, stableIdempotencyKey, context.RequestAborted);
                context.SetEndpoint(WithRateLimitPolicy(endpoint, replay is null ? RateLimiting.ExpensiveAi : RateLimiting.Generation));
            }
            catch (GenerationJobValidationException)
            {
                // Invalid or ineligible retries remain governed by the endpoint's
                // original policy; the controller returns the canonical response.
            }
        }

        await next(context);
    }

    private async Task<bool> IsSocialRequestAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is null || request.ContentLength > MaximumInspectionBytes) return true;
        if (!request.Body.CanRead) return false;
        var formatter = jsonInputFormatter;
        if (formatter is null) return false;

        // Buffering keeps the inspection bounded while allowing MVC to bind the same
        // body after this middleware. Larger requests spill to a temporary file rather
        // than being retained entirely in memory.
        request.EnableBuffering(
            bufferThreshold: BufferMemoryThresholdBytes,
            bufferLimit: MaximumInspectionBytes);
        var bodyStream = request.Body;
        var originalPosition = bodyStream.CanSeek ? bodyStream.Position : 0;
        try
        {
            if (bodyStream.CanSeek) bodyStream.Position = 0;
            var formatterContext = new InputFormatterContext(
                request.HttpContext,
                string.Empty,
                new ModelStateDictionary(),
                metadataProvider.GetMetadataForType(typeof(CreateGenerationJobRequest)),
                (stream, encoding) => new StreamReader(stream, encoding));
            if (!formatter.CanRead(formatterContext)) return false;

            var result = await formatter.ReadAsync(formatterContext);
            return !result.HasError
                && result.Model is CreateGenerationJobRequest body
                && string.Equals(
                    body.JobType?.Trim(),
                    GenerationJobTypes.SocialGenerate,
                    StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            // Malformed requests retain the generic policy and continue to MVC, which
            // remains responsible for its existing validation response.
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (UnsupportedContentTypeException)
        {
            return false;
        }
        catch (IOException)
        {
            // A chunked body exceeding the finite inspection ceiling falls through to
            // the existing MVC/Kestrel handling rather than changing its error response.
            return false;
        }
        finally
        {
            if (bodyStream.CanSeek) bodyStream.Position = originalPosition;
        }
    }

    private static Endpoint WithRateLimitPolicy(Endpoint endpoint, string policyName)
    {
        var metadata = endpoint.Metadata
            .Where(item => item is not EnableRateLimitingAttribute)
            .Append(new EnableRateLimitingAttribute(policyName))
            .ToArray();

        if (endpoint is RouteEndpoint routeEndpoint)
        {
            var builder = new RouteEndpointBuilder(
                routeEndpoint.RequestDelegate,
                routeEndpoint.RoutePattern,
                routeEndpoint.Order)
            {
                DisplayName = routeEndpoint.DisplayName,
            };
            foreach (var item in metadata) builder.Metadata.Add(item);
            return builder.Build();
        }

        return new Endpoint(
            endpoint.RequestDelegate,
            new EndpointMetadataCollection(metadata),
            endpoint.DisplayName);
    }
}
