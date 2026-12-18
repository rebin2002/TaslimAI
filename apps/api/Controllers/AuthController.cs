using Taslim.Api.Registration;
using System.Diagnostics;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Billing;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Email;
using Taslim.Api.Infrastructure;
using Taslim.Api.Localization;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(
    UserManager<ApplicationUser> userManager,
    SignInManager<ApplicationUser> signInManager,
    TaslimDbContext db,
    IAntiforgery antiforgery,
    IOptions<IdentityOptions> identityOptions,
    PhoneRegistration registration,
    IBillingProvisioningService billingProvisioning,
    IOptionsMonitor<PasswordRecoveryOptions> passwordRecoveryOptions,
    IEmailSender emailSender,
    PasswordResetOutboxService passwordResetOutbox,
    IWebHostEnvironment environment,
    ILogger<AuthController> logger) : ControllerBase
{
    [HttpGet("csrf")]
    [AllowAnonymous]
    public IActionResult Csrf()
    {
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        Response.Headers.CacheControl = "no-store, no-cache";
        Response.Headers.Pragma = "no-cache";
        logger.LogInformation("CSRF token issued. TraceId={TraceId}; CookieIssued={CookieIssued}; Authenticated={Authenticated}", HttpContext.TraceIdentifier, !string.IsNullOrWhiteSpace(tokens.CookieToken), User.Identity?.IsAuthenticated == true);
        return Ok(new { token = tokens.RequestToken });
    }

    [HttpGet("password-policy")]
    [AllowAnonymous]
    public IActionResult PasswordPolicy()
    {
        SetNoStoreHeaders();
        var password = identityOptions.Value.Password;
        return Ok(new PasswordPolicyDto(
            password.RequiredLength,
            password.RequireUppercase,
            password.RequireLowercase,
            password.RequireDigit,
            password.RequireNonAlphanumeric,
            password.RequiredUniqueChars,
            registration.Required,
            registration.Ready));
    }

    [HttpGet("password-recovery/availability")]
    [AllowAnonymous]
    public IActionResult PasswordRecoveryAvailability()
    {
        SetNoStoreHeaders();
        var available = passwordRecoveryOptions.CurrentValue.IsReady(environment.IsProduction(), emailSender);
        return Ok(new { available });
    }

    [HttpPost("password/forgot")]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.PasswordRecovery)]
    [ServiceFilter(typeof(PasswordRecoveryAdmissionFilter))]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        var options = passwordRecoveryOptions.CurrentValue;
        if (!options.IsReady(environment.IsProduction(), emailSender))
        {
            logger.LogWarning("Password recovery request unavailable. TraceId={TraceId}; Reason=DeliveryNotConfigured", HttpContext.TraceIdentifier);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "PASSWORD_RECOVERY_UNAVAILABLE", "Password recovery is temporarily unavailable. Please try again later.");
        }

        if (!ModelState.IsValid)
            return ApiResults.Validation(this, "Please enter a valid email address.");

        var requestTimer = PasswordRecoveryAdmissionFilter.GetRequestTimer(HttpContext) ?? Stopwatch.StartNew();
        var lookupFault = PasswordRecoveryAdmissionFilter.GetLookupFault(HttpContext);
        if (lookupFault is not null)
        {
            LogPasswordRecoveryRequestFailure(lookupFault);
            return await PasswordResetRequestAcceptedAsync(requestTimer, cancellationToken);
        }

        if (PasswordRecoveryAdmissionFilter.IsRateLimited(HttpContext))
            return await PasswordResetRequestAcceptedAsync(requestTimer, cancellationToken);

        var user = PasswordRecoveryAdmissionFilter.GetResolvedUser(HttpContext);
        if (user is null || !user.IsActive)
            return await PasswordResetRequestAcceptedAsync(requestTimer, cancellationToken);

        try
        {
            await passwordResetOutbox.TryQueueAsync(
                user.Id,
                TimeSpan.FromMinutes(options.RequestCooldownMinutes),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Queuing is the only step that runs for an existing account and not for
            // an unknown one, so an unmasked outbox or storage fault (missing table,
            // unapplied migration, permission loss, constraint clash) answers 500 for
            // exactly one class of address and becomes an account-enumeration oracle
            // during an outage. The response is the same masked 202 as the unknown
            // path; the fault is recorded server-side as a stable classification only,
            // never an address, token or provider message.
            LogPasswordRecoveryRequestFailure(exception);
        }

        return await PasswordResetRequestAcceptedAsync(requestTimer, cancellationToken);
    }

    [HttpPost("password/reset")]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.PasswordRecovery)]
    [ServiceFilter(typeof(PasswordRecoveryAdmissionFilter))]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        cancellationToken.ThrowIfCancellationRequested();
        var requestTimer = Stopwatch.StartNew();
        if (!passwordRecoveryOptions.CurrentValue.IsReady(environment.IsProduction(), emailSender))
        {
            logger.LogWarning("Password recovery reset unavailable. TraceId={TraceId}; Reason=DeliveryNotConfigured", HttpContext.TraceIdentifier);
            return ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "PASSWORD_RECOVERY_UNAVAILABLE", "Password recovery is temporarily unavailable. Please try again later.");
        }
        if (!ModelState.IsValid)
            return ApiResults.Validation(this, "Please provide the reset link and a new password.");

        var lookupFault = PasswordRecoveryAdmissionFilter.GetLookupFault(HttpContext);
        if (lookupFault is not null)
            LogPasswordRecoveryRequestFailure(lookupFault);

        if (PasswordRecoveryAdmissionFilter.IsRateLimited(HttpContext))
            return await InvalidPasswordResetAsync(requestTimer, cancellationToken);

        var user = PasswordRecoveryAdmissionFilter.GetResolvedUser(HttpContext);
        if (user is null || !user.IsActive)
            return await InvalidPasswordResetAsync(requestTimer, cancellationToken);

        IDbContextTransaction? transaction = null;
        try
        {
            transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var result = await userManager.ResetPasswordAsync(user, request.Token, request.NewPassword);
            if (!result.Succeeded)
            {
                var passwordErrors = ToPasswordFieldErrors(result.Errors);
                if (passwordErrors.Length > 0)
                    return ApiResults.Validation(this, "Please choose a password that meets the requirements.",
                        new Dictionary<string, string[]> { ["newPassword"] = passwordErrors });
                return await InvalidPasswordResetAsync(requestTimer, cancellationToken);
            }

            // Keep the credential change and outbox retirement in one database commit.
            // A worker may have passed its first claim check already, but it must never
            // observe the new security stamp while the corresponding claim still appears live.
            await passwordResetOutbox.CancelForUserAsync(user.Id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                "Password reset processing failed. TraceId={TraceId}; ErrorType={ErrorType}",
                HttpContext.TraceIdentifier,
                exception.GetType().Name);

            if (transaction is not null)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception rollbackException)
                {
                    logger.LogError(
                        "Password reset transaction rollback failed. TraceId={TraceId}; ErrorType={ErrorType}",
                        HttpContext.TraceIdentifier,
                        rollbackException.GetType().Name);
                }
            }

            return await InvalidPasswordResetAsync(requestTimer, cancellationToken);
        }
        finally
        {
            if (transaction is not null)
            {
                try
                {
                    await transaction.DisposeAsync();
                }
                catch (Exception disposeException)
                {
                    logger.LogError(
                        "Password reset transaction disposal failed. TraceId={TraceId}; ErrorType={ErrorType}",
                        HttpContext.TraceIdentifier,
                        disposeException.GetType().Name);
                }
            }
        }

        // Expiring the CSRF cookie ensures this response never leaves a request token
        // bound to the pre-reset browser session. No authentication cookie is issued.
        ExpireCsrfCookie();
        return Ok(new { success = true });
    }

    private async Task<IActionResult> PasswordResetRequestAcceptedAsync(Stopwatch requestTimer, CancellationToken cancellationToken)
    {
        var privacyFloor = TimeSpan.FromMilliseconds(200);
        // The admission filter starts this stopwatch before the Identity lookup, so
        // the floor applies to the observable lookup-to-response path, not just the handler.
        while (requestTimer.Elapsed < privacyFloor)
        {
            var remaining = privacyFloor - requestTimer.Elapsed;
            await Task.Delay(remaining, cancellationToken);
        }
        return Accepted(new { message = "If an account matches that email, password reset instructions will be sent." });
    }

    private void LogPasswordRecoveryRequestFailure(Exception exception) =>
        logger.LogError(
            "Password reset request processing failed. TraceId={TraceId}; ErrorType={ErrorType}",
            HttpContext.TraceIdentifier,
            exception.GetType().Name);

    private IActionResult InvalidPasswordReset() =>
        ApiResults.Error(this, StatusCodes.Status400BadRequest, "PASSWORD_RESET_INVALID", "This reset link is invalid or expired. Request a new one.");

    private async Task<IActionResult> InvalidPasswordResetAsync(Stopwatch requestTimer, CancellationToken cancellationToken)
    {
        var privacyFloor = TimeSpan.FromMilliseconds(200);
        while (requestTimer.Elapsed < privacyFloor)
        {
            var remaining = privacyFloor - requestTimer.Elapsed;
            await Task.Delay(remaining, cancellationToken);
        }
        return InvalidPasswordReset();
    }

    private void SetNoStoreHeaders()
    {
        Response.Headers.CacheControl = "no-store, no-cache";
        Response.Headers.Pragma = "no-cache";
    }

    [HttpPost("register/code")]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Registration)]
    public async Task<IActionResult> SendRegistrationCode(SendRegistrationCodeRequest request, CancellationToken ct)
    {
        SetNoStoreHeaders();
        var (status, id) = await registration.SendAsync(request.Phone, request.Email, ct);
        return status switch
        {
            SendResult.Submitted => Ok(new { challengeId = id }),
            SendResult.InvalidNumber => ApiResults.Error(this, 400, "PHONE_INVALID", "Enter a valid mobile number with its country code."),
            SendResult.Limited => ApiResults.Error(this, 429, "PHONE_LIMIT", "Please wait before requesting another code."),
            _ => PhoneUnavailable()
        };
    }

    private IActionResult PhoneUnavailable() =>
        ApiResults.Error(this, 503, "PHONE_UNAVAILABLE", "Phone verification is temporarily unavailable.");

    [HttpPost("register")]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Registration)]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || string.IsNullOrWhiteSpace(request.DisplayName) || !IsSupportedInterfaceLanguage(request.PreferredLanguage, allowEmpty: true))
            return ApiResults.Validation(this, "Please provide a valid name, email, password, and language.");

        var now = DateTime.UtcNow;
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = request.Email.Trim(),
            Email = request.Email.Trim(),
            DisplayName = request.DisplayName.Trim(),
            PreferredLanguage = NormalizeLanguage(request.PreferredLanguage),
            CreatedAt = now,
            UpdatedAt = now,
            IsActive = true,
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (registration.Required)
        {
            SetNoStoreHeaders();
            if (!registration.Ready) return PhoneUnavailable();
            if (!await registration.ClaimAsync(request.Phone, request.Email, request.ChallengeId,
                request.VerificationCode, user.Id, cancellationToken))
            {
                // Failed guesses must survive the return. No identity has been created yet.
                await transaction.CommitAsync(cancellationToken);
                return ApiResults.Error(this, 400, "PHONE_CODE_INVALID", "Check the verification code or request another one.");
            }
        }
        var identityResult = await userManager.CreateAsync(user, request.Password);
        if (!identityResult.Succeeded)
        {
            var passwordErrors = ToPasswordFieldErrors(identityResult.Errors);
            if (passwordErrors.Length > 0)
            {
                var fields = new Dictionary<string, string[]> { ["password"] = passwordErrors };
                return ApiResults.Validation(this, "Please choose a password that meets the requirements.", fields);
            }

            logger.LogInformation("Registration rejected by identity policy. TraceId={TraceId}; ErrorCount={ErrorCount}", HttpContext.TraceIdentifier, identityResult.Errors.Count());
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, "REGISTRATION_FAILED", "We could not create your account. Check your details and try again.");
        }

        var workspace = new Workspace
        {
            Id = Guid.NewGuid(),
            Name = $"{user.DisplayName}'s Workspace",
            Slug = Slugify(user.DisplayName, Guid.NewGuid()),
            Type = WorkspaceType.Personal,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Workspaces.Add(workspace);
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            UserId = user.Id,
            Role = WorkspaceRole.Owner,
            JoinedAt = now,
        });
        await db.SaveChangesAsync(cancellationToken);
        await billingProvisioning.EnsureProvisionedAsync(workspace.Id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await signInManager.SignInAsync(user, isPersistent: true);
        ExpireCsrfCookie();
        return Ok(new AuthResponse(await ToUserDtoAsync(user, workspace.Id), ToWorkspaceDto(workspace, WorkspaceRole.Owner)));
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Authentication)]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            logger.LogInformation("Login validation rejected request. TraceId={TraceId}; Reason=ModelValidation", HttpContext.TraceIdentifier);
            return ApiResults.Validation(this, "Please enter your email and password.");
        }

        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || !user.IsActive)
        {
            logger.LogInformation("Login validation rejected credentials. TraceId={TraceId}; Reason=InvalidCredentials", HttpContext.TraceIdentifier);
            return ApiResults.Error(this, StatusCodes.Status401Unauthorized, "INVALID_CREDENTIALS", "Invalid email or password.");
        }

        var result = await signInManager.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            logger.LogInformation("Login validation rejected credentials. TraceId={TraceId}; Reason={Reason}", HttpContext.TraceIdentifier, result.IsLockedOut ? "LockedOut" : result.IsNotAllowed ? "NotAllowed" : "InvalidCredentials");
            return ApiResults.Error(this, StatusCodes.Status401Unauthorized, "INVALID_CREDENTIALS", "Invalid email or password.");
        }

        var workspace = await FindPersonalWorkspace(user.Id, cancellationToken);
        if (workspace is null)
        {
            logger.LogError("Login validation found incomplete account bootstrap. TraceId={TraceId}; UserId={UserId}", HttpContext.TraceIdentifier, user.Id);
            return ApiResults.Error(this, StatusCodes.Status500InternalServerError, "ACCOUNT_SETUP_INCOMPLETE", "Your account setup is incomplete. Please contact support.");
        }

        user.LastLoginAt = DateTime.UtcNow;
        user.UpdatedAt = DateTime.UtcNow;
        await userManager.UpdateAsync(user);
        await signInManager.SignInAsync(user, isPersistent: true);

        logger.LogInformation("Login validation succeeded. TraceId={TraceId}", HttpContext.TraceIdentifier);
        ExpireCsrfCookie();
        return Ok(new AuthResponse(await ToUserDtoAsync(user, workspace.Id), ToWorkspaceDto(workspace, WorkspaceRole.Owner)));
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null || !user.IsActive)
            return Unauthorized();
        var workspace = await FindPersonalWorkspace(user.Id, cancellationToken);
        if (workspace is null)
            return ApiResults.Error(this, StatusCodes.Status500InternalServerError, "ACCOUNT_SETUP_INCOMPLETE", "Your account setup is incomplete. Please contact support.");
        return Ok(new AuthResponse(await ToUserDtoAsync(user, workspace.Id), ToWorkspaceDto(workspace, WorkspaceRole.Owner)));
    }

    [HttpPost("logout")]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await signInManager.SignOutAsync();
        ExpireCsrfCookie();
        return Ok(new { success = true });
    }

    [HttpPost("sessions/revoke")]
    [Authorize]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public async Task<IActionResult> RevokeOtherSessions()
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null || !user.IsActive) return Unauthorized();

        var result = await userManager.UpdateSecurityStampAsync(user);
        if (!result.Succeeded)
        {
            logger.LogError("Security stamp rotation failed while revoking other sessions. TraceId={TraceId}; UserId={UserId}", HttpContext.TraceIdentifier, user.Id);
            return ApiResults.Error(this, StatusCodes.Status500InternalServerError, "SESSION_REVOCATION_FAILED", "We could not revoke the other sessions.");
        }

        // Keep this request's session alive with the new stamp; every other
        // cookie is rejected by the zero-interval security-stamp validator.
        await signInManager.RefreshSignInAsync(user);
        ExpireCsrfCookie();
        return Ok(new { success = true });
    }

    [HttpPost("admin-email/confirm")]
    [Authorize]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    [Consumes("application/json")]
    [RequestSizeLimit(16 * 1024)]
    public async Task<IActionResult> ConfirmAdminEmail(
        ConfirmAdminEmailRequest request,
        [FromServices] AdminEmailConfirmationTokens tokens,
        CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        var user = await userManager.GetUserAsync(User);
        if (user is null || !user.IsActive) return Unauthorized();

        if (user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email)
            || !string.Equals(userManager.NormalizeEmail(user.Email), user.NormalizedEmail, StringComparison.Ordinal))
            return InvalidAdminEmailConfirmation();

        var identityToken = tokens.Unprotect(user, request.Token);
        if (identityToken is null || !await userManager.IsInRoleAsync(user, AdminPolicies.Role))
            return InvalidAdminEmailConfirmation();

        // Existing sessions must never gain administrator access just because another
        // browser proved mailbox ownership. Publish confirmation and revocation together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var confirmation = await userManager.ConfirmEmailAsync(user, identityToken);
        if (!confirmation.Succeeded) return InvalidAdminEmailConfirmation();

        var rotation = await userManager.UpdateSecurityStampAsync(user);
        if (!rotation.Succeeded)
        {
            logger.LogError("Administrator email confirmation rolled back during session rotation. UserId={UserId}; TraceId={TraceId}", user.Id, HttpContext.TraceIdentifier);
            return ApiResults.Error(this, StatusCodes.Status500InternalServerError, "ADMIN_EMAIL_CONFIRMATION_UNAVAILABLE", "Email confirmation is temporarily unavailable.");
        }

        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Administrator confirmed mailbox ownership. UserId={UserId}; TraceId={TraceId}", user.Id, HttpContext.TraceIdentifier);
        await signInManager.RefreshSignInAsync(user);
        ExpireCsrfCookie();
        return Ok(new { success = true });
    }

    private IActionResult InvalidAdminEmailConfirmation() =>
        ApiResults.Error(this, StatusCodes.Status400BadRequest, "ADMIN_EMAIL_CONFIRMATION_INVALID", "This confirmation link is invalid or has expired for this account.");

    [HttpPatch("profile")]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateProfile(UpdateProfileRequest request)
    {
        if (!ModelState.IsValid || string.IsNullOrWhiteSpace(request.DisplayName) || !IsSupportedInterfaceLanguage(request.PreferredLanguage)
            || (request.DefaultGenerationLanguage is not null && !IsSupportedGenerationLanguage(request.DefaultGenerationLanguage))
            || (request.TimeZone is not null && !TimeZoneInfo.GetSystemTimeZones().Any(zone => string.Equals(zone.Id, request.TimeZone.Trim(), StringComparison.Ordinal)))
            || (request.OutputPreference is not null && !OutputPreferences.Supported.Contains(request.OutputPreference.Trim())))
            return ApiResults.Validation(this, "Please provide valid profile and preference values.");
        var user = await userManager.GetUserAsync(User);
        if (user is null || !user.IsActive) return Unauthorized();
        user.DisplayName = request.DisplayName.Trim();
        user.PreferredLanguage = NormalizeLanguage(request.PreferredLanguage);
        if (request.DefaultGenerationLanguage is not null) user.DefaultGenerationLanguage = NormalizeLanguage(request.DefaultGenerationLanguage);
        if (request.TimeZone is not null) user.TimeZone = request.TimeZone.Trim();
        if (request.OutputPreference is not null) user.OutputPreference = request.OutputPreference.Trim().ToLowerInvariant();
        if (request.IncludeSourceLinks.HasValue) user.IncludeSourceLinks = request.IncludeSourceLinks.Value;
        if (request.AllowEconomyRender is bool allow)
        {
            // Track the opt-in alongside the profile so Identity saves them
            // together, with the user's existing concurrency protection.
            var optIn = await db.MovieEconomyRenderOptIns.SingleOrDefaultAsync(
                entry => entry.UserId == user.Id, HttpContext.RequestAborted);
            if (allow && optIn is null)
                db.MovieEconomyRenderOptIns.Add(new MovieEconomyRenderOptIn { UserId = user.Id, OptedInAt = DateTime.UtcNow });
            else if (!allow && optIn is not null)
                db.MovieEconomyRenderOptIns.Remove(optIn);
        }
        user.UpdatedAt = DateTime.UtcNow;
        var result = await userManager.UpdateAsync(user);
        if (!result.Succeeded)
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, "PROFILE_UPDATE_FAILED", "We could not update your profile.");
        var workspace = await FindPersonalWorkspace(user.Id, HttpContext.RequestAborted);
        if (workspace is null) return ApiResults.Error(this, 500, "ACCOUNT_SETUP_INCOMPLETE", "Your account setup is incomplete. Please contact support.");
        return Ok(new AuthResponse(await ToUserDtoAsync(user, workspace.Id), ToWorkspaceDto(workspace, WorkspaceRole.Owner)));
    }

    [HttpPost("onboarding/complete")]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CompleteOnboarding(CompleteOnboardingRequest request, CancellationToken cancellationToken)
    {
        var displayName = request.DisplayName?.Trim();
        var intent = string.IsNullOrWhiteSpace(request.Intent) ? null : request.Intent.Trim().ToLowerInvariant();
        if (!ModelState.IsValid
            || !IsSupportedInterfaceLanguage(request.PreferredLanguage)
            || !IsSupportedGenerationLanguage(request.DefaultGenerationLanguage)
            || (displayName is not null && displayName.Length > 0 && displayName.Length < 2)
            || (intent is not null && !OnboardingIntents.Supported.Contains(intent)))
            return ApiResults.Validation(this, "Please provide valid onboarding preferences.");

        var user = await userManager.GetUserAsync(User);
        if (user is null || !user.IsActive) return Unauthorized();

        if (!string.IsNullOrWhiteSpace(displayName)) user.DisplayName = displayName;
        user.PreferredLanguage = LanguagePackCatalog.NormalizeInterfaceLanguage(request.PreferredLanguage);
        user.DefaultGenerationLanguage = request.DefaultGenerationLanguage.Trim().ToLowerInvariant();
        user.OnboardingIntent = intent;
        user.OnboardingCompletedAt = DateTime.UtcNow;
        user.UpdatedAt = DateTime.UtcNow;

        var result = await userManager.UpdateAsync(user);
        if (!result.Succeeded)
            return ApiResults.Error(this, StatusCodes.Status400BadRequest, "ONBOARDING_UPDATE_FAILED", "We could not save your onboarding choices.");

        var workspace = await FindPersonalWorkspace(user.Id, cancellationToken);
        if (workspace is null) return ApiResults.Error(this, 500, "ACCOUNT_SETUP_INCOMPLETE", "Your account setup is incomplete. Please contact support.");
        return Ok(new AuthResponse(await ToUserDtoAsync(user, workspace.Id), ToWorkspaceDto(workspace, WorkspaceRole.Owner)));
    }

    [HttpPost("password")]
    [Authorize]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request)
    {
        if (!ModelState.IsValid)
            return ApiResults.Validation(this, "Please provide your current password and a new password.");

        var user = await userManager.GetUserAsync(User);
        if (user is null || !user.IsActive) return Unauthorized();

        var result = await userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(error => error.Code == "PasswordMismatch"))
                return ApiResults.Error(this, StatusCodes.Status400BadRequest, "CURRENT_PASSWORD_INVALID", "Your current password is not correct.");

            var errors = ToPasswordFieldErrors(result.Errors);
            return ApiResults.Validation(this, "Please choose a password that meets the requirements.", errors.Length > 0
                ? new Dictionary<string, string[]> { ["newPassword"] = errors }
                : null);
        }

        await signInManager.RefreshSignInAsync(user);
        return Ok(new { success = true });
    }

    private async Task<Workspace?> FindPersonalWorkspace(Guid userId, CancellationToken cancellationToken) =>
        await db.Workspaces.AsNoTracking()
            .Where(workspace => workspace.Type == WorkspaceType.Personal && workspace.Members.Any(member => member.UserId == userId && member.Role == WorkspaceRole.Owner))
            .OrderBy(workspace => workspace.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

    private void ExpireCsrfCookie()
    {
        // Authentication changes the user binding of antiforgery request tokens.
        // Expire the browser's old cookie in the same response so concurrent
        // login/logout responses cannot leave a stale token available for a
        // later state-changing request. The client obtains a fresh pair from
        // GET /api/auth/csrf after applying this response.
        Response.Cookies.Delete("taslim.csrf", new CookieOptions
        {
            Path = "/",
            Secure = HttpContext.Request.IsHttps,
            SameSite = HttpContext.Request.IsHttps ? SameSiteMode.None : SameSiteMode.Lax,
        });
        Response.Headers.CacheControl = "no-store";
    }

    private static bool IsSupportedInterfaceLanguage(string? language, bool allowEmpty = false) =>
        string.IsNullOrWhiteSpace(language) ? allowEmpty : LanguagePackCatalog.IsInterfaceLanguage(language);
    private static bool IsSupportedGenerationLanguage(string? language) =>
        !string.IsNullOrWhiteSpace(language) && LanguageCodes.Supported.Contains(language.Trim());
    private static string NormalizeLanguage(string? language) =>
        LanguagePackCatalog.NormalizeInterfaceLanguage(language);
    private static string[] ToPasswordFieldErrors(IEnumerable<IdentityError> errors) => errors
        .Select(error => error.Code)
        .Where(code => code is "PasswordTooShort" or "PasswordRequiresUpper" or "PasswordRequiresLower" or "PasswordRequiresDigit" or "PasswordRequiresNonAlphanumeric" or "PasswordRequiresUniqueChars")
        .Select(code => code switch
        {
            "PasswordTooShort" => "PASSWORD_TOO_SHORT",
            "PasswordRequiresUpper" => "PASSWORD_REQUIRES_UPPERCASE",
            "PasswordRequiresLower" => "PASSWORD_REQUIRES_LOWERCASE",
            "PasswordRequiresDigit" => "PASSWORD_REQUIRES_DIGIT",
            "PasswordRequiresNonAlphanumeric" => "PASSWORD_REQUIRES_NON_ALPHANUMERIC",
            "PasswordRequiresUniqueChars" => "PASSWORD_REQUIRES_UNIQUE_CHARS",
            _ => "PASSWORD_REQUIREMENTS"
        })
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    private static string Slugify(string name, Guid suffix) => $"{new string(name.Trim().ToLowerInvariant().Where(character => char.IsLetterOrDigit(character) || character == ' ').ToArray()).Replace(' ', '-')}-{suffix.ToString("N")[..8]}";
    private async Task<UserDto> ToUserDtoAsync(ApplicationUser user, Guid workspaceId) => new(
        user.Id,
        user.Email ?? string.Empty,
        user.DisplayName,
        user.PreferredLanguage,
        workspaceId,
        user.CreatedAt,
        user.DefaultGenerationLanguage,
        user.TimeZone,
        user.OutputPreference,
        user.IncludeSourceLinks,
        user.OnboardingCompletedAt,
        user.OnboardingIntent,
        await AdminPolicies.IsAdministratorAsync(user, userManager),
        await db.MovieEconomyRenderOptIns.AnyAsync(entry => entry.UserId == user.Id, HttpContext.RequestAborted));
    private static WorkspaceSummaryDto ToWorkspaceDto(Workspace workspace, WorkspaceRole role) => new(workspace.Id, workspace.Name, workspace.Slug, workspace.Type.ToString(), role.ToString());
}
