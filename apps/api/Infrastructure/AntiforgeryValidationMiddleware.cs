using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Taslim.Api.Contracts;

namespace Taslim.Api.Infrastructure;

public sealed class AntiforgeryValidationMiddleware(
    RequestDelegate next,
    IAntiforgery antiforgery,
    ILogger<AntiforgeryValidationMiddleware> logger)
{
    private static bool IsRequestBodyTooLarge(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is Microsoft.AspNetCore.Server.Kestrel.Core.BadHttpRequestException
                { StatusCode: StatusCodes.Status413PayloadTooLarge })
            {
                return true;
            }
        }

        return false;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // All current state-changing /api endpoints are CSRF-protected. MVC's
        // [ValidateAntiForgeryToken] is a controller filter and is not always
        // present in endpoint metadata, so use the API boundary as the safe
        // enforcement scope while retaining the MVC attributes as defense in
        // depth.
        var endpointRequiresAntiforgery = context.Request.Path.StartsWithSegments("/api");
        var isStateChanging = HttpMethods.IsPost(context.Request.Method)
            || HttpMethods.IsPut(context.Request.Method)
            || HttpMethods.IsPatch(context.Request.Method)
            || HttpMethods.IsDelete(context.Request.Method);
        var isAnonymousAuthenticationEndpoint = context.Request.Path.Value is "/api/auth/login"
            or "/api/auth/register"
            or "/api/auth/register/code"
            or "/api/auth/password/forgot"
            or "/api/auth/password/reset";
        var hasExplicitAntiforgeryExemption = context.GetEndpoint()?.Metadata.GetMetadata<IgnoreAntiforgeryTokenAttribute>() is not null;

        if (endpointRequiresAntiforgery
            && isStateChanging
            && !hasExplicitAntiforgeryExemption
            && (context.User.Identity?.IsAuthenticated == true || isAnonymousAuthenticationEndpoint))
        {
            try
            {
                // Validate before MVC so anonymous login/registration failures receive
                // the same safe error envelope as authenticated API mutations. The
                // MVC [ValidateAntiForgeryToken] attributes remain defense in depth.
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (Exception exception) when (IsRequestBodyTooLarge(exception))
            {
                logger.LogWarning(
                    "Request body exceeded its configured limit during antiforgery validation for {Method} {Path}. TraceId={TraceId}",
                    context.Request.Method,
                    context.Request.Path,
                    context.TraceIdentifier);

                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            catch (AntiforgeryValidationException exception)
            {
                logger.LogWarning(
                    "Antiforgery validation failed for {Method} {Path}. TraceId={TraceId}; Authenticated={Authenticated}; ErrorType={ErrorType}",
                    context.Request.Method,
                    context.Request.Path,
                    context.TraceIdentifier,
                    context.User.Identity?.IsAuthenticated == true,
                    exception.GetType().Name);

                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new ErrorEnvelope(
                    new ErrorBody("CSRF_VALIDATION_FAILED", "Request validation failed.")));
                return;
            }
        }

        await next(context);
    }
}
