using System.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Email;

namespace Taslim.Api.Infrastructure;

/// <summary>
/// Resolves recovery targets through Identity, then acquires bounded account
/// limits before either action can queue mail or perform a password reset.
/// Authorization filters (including antiforgery validation) run before this
/// action filter, so rejected-CSRF requests do not spend recovery permits.
/// </summary>
public sealed class PasswordRecoveryAdmissionFilter(
    UserManager<ApplicationUser> userManager,
    PasswordRecoveryAccountLimiter accountLimiter,
    IOptionsMonitor<PasswordRecoveryOptions> recoveryOptions,
    IEmailSender emailSender,
    IWebHostEnvironment environment) : IAsyncActionFilter
{
    private static readonly object ResolvedUserKey = new();
    private static readonly object LookupFaultKey = new();
    private static readonly object RateLimitedKey = new();
    private static readonly object RequestTimerKey = new();

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!context.ModelState.IsValid
            || !recoveryOptions.CurrentValue.IsReady(environment.IsProduction(), emailSender))
        {
            await next();
            return;
        }

        var recoveryRequest = context.ActionArguments.Values.FirstOrDefault(value =>
            value is ForgotPasswordRequest or ResetPasswordRequest);
        var email = recoveryRequest switch
        {
            ForgotPasswordRequest request => request.Email,
            ResetPasswordRequest request => request.Email,
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(email))
        {
            await next();
            return;
        }

        context.HttpContext.Items[RequestTimerKey] = Stopwatch.StartNew();
        ApplicationUser? resolvedUser;
        try
        {
            resolvedUser = await userManager.FindByEmailAsync(email.Trim());
        }
        catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A failed lookup follows the same anonymous-account path as a miss.
            // The controller records only the exception type while preserving the
            // endpoint's generic response; request cancellation still propagates.
            context.HttpContext.Items[LookupFaultKey] = exception;
            resolvedUser = null;
        }

        if (resolvedUser is not { IsActive: true })
            resolvedUser = null;

        context.HttpContext.Items[ResolvedUserKey] = resolvedUser;
        using var lease = accountLimiter.TryAcquire(resolvedUser?.Id);
        if (lease is null)
            context.HttpContext.Items[RateLimitedKey] = true;

        await next();
    }

    public static ApplicationUser? GetResolvedUser(HttpContext context) =>
        context.Items.TryGetValue(ResolvedUserKey, out var user) ? user as ApplicationUser : null;

    public static Exception? GetLookupFault(HttpContext context) =>
        context.Items.TryGetValue(LookupFaultKey, out var exception) ? exception as Exception : null;

    public static bool IsRateLimited(HttpContext context) =>
        context.Items.TryGetValue(RateLimitedKey, out var limited) && limited is true;

    public static Stopwatch? GetRequestTimer(HttpContext context) =>
        context.Items.TryGetValue(RequestTimerKey, out var timer) ? timer as Stopwatch : null;
}
