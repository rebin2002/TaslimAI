using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;

namespace Taslim.Api.Infrastructure;

/// <summary>
/// The generic generation endpoint accepts multiple job types, but Social must use the
/// same expensive-AI rate-limit policy as the dedicated Social endpoint. Routing and
/// authentication have completed by this point. Request inspection is bounded to the
/// default Kestrel request-body ceiling and uses MVC's actual JSON input formatter so
/// policy selection agrees with the later model binding, including supported charsets.
/// </summary>
public sealed class SocialGenerationRateLimitClassificationMiddleware(
    RequestDelegate next,
    IOptions<MvcOptions> mvcOptions,
    IModelMetadataProvider metadataProvider)
{
    // ASP.NET Core's default Kestrel MaxRequestBodySize is 30,000,000 bytes. Keep the
    // inspection limit explicit and finite so this middleware cannot perform an
    // unbounded read; valid typed requests under that server limit are classified in full.
    private const long MaximumInspectionBytes = 30_000_000;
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

        await next(context);
    }

    private async Task<bool> IsSocialRequestAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.Body.CanRead || request.ContentLength > MaximumInspectionBytes) return false;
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
