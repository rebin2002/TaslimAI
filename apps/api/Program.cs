using Taslim.Api.Registration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using Taslim.Api.Ai;
using Taslim.Api.Activity;
using Taslim.Api.AcademicSources;
using Taslim.Api.Assets;
using Taslim.Api.Autopilot;
using Taslim.Api.Authorization;
using Taslim.Api.AcademicEvidence;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.Billing;
using Taslim.Api.Benchmarking;
using Taslim.Api.Domain;
using Taslim.Api.Email;
using Taslim.Api.Documents;
using Taslim.Api.Presentations;
using Taslim.Api.Research;
using Taslim.Api.Social;
using Taslim.Api.Operations;
using Taslim.Api.Infrastructure;
using Taslim.Api.Images;
using Taslim.Api.Music;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Taslim.Api.Files;
using Taslim.Api.Finance;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Payments;
using Taslim.Api.Notifications;
using Taslim.Api.Resilience;
using Taslim.Api.Voice;
using Taslim.Api.Upscaling;
using Taslim.Api.Video;
using FileSettings = Taslim.Api.Files.FileOptions;

var sendAdminConfirmation = args is ["send-admin-confirmation", ..];
if (sendAdminConfirmation && (args.Length != 2 || string.IsNullOrWhiteSpace(args[1])))
{
    Console.Error.WriteLine("Usage: dotnet Taslim.Api.dll send-admin-confirmation <email>");
    Environment.ExitCode = 2;
    return;
}

var builder = WebApplication.CreateBuilder(sendAdminConfirmation ? Array.Empty<string>() : args);
if (sendAdminConfirmation) builder.Logging.ClearProviders();
var isProduction = builder.Environment.IsProduction();

builder.Services.AddControllersWithViews(options =>
    {
        options.Filters.Add(new ProducesAttribute("application/json"));
        // Normalizes antiforgery rejections that reach MVC instead of the middleware so
        // every double-submit rejection returns the same CSRF_VALIDATION_FAILED envelope.
        options.Filters.AddService<AntiforgeryFailureEnvelopeFilter>(
            AntiforgeryFailureEnvelopeFilter.EnvelopeOrder);
        options.Filters.AddService<PublicFreeTierRuntimeAdmissionFilter>();
    })
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
            new BadRequestObjectResult(new { error = new { code = "VALIDATION_ERROR", message = "Please check the highlighted fields." } });
    });
builder.Services.AddSingleton<AntiforgeryFailureEnvelopeFilter>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddOptions<HealthOptions>()
    .Bind(builder.Configuration.GetSection("Health"))
    .Validate(options => options.ProbeTimeoutSeconds is >= 1 and <= 60, "Health:ProbeTimeoutSeconds must be between 1 and 60 seconds.")
    .Validate(options => options.WorkerProbeCacheSeconds is >= 0 and <= 60, "Health:WorkerProbeCacheSeconds must be between 0 and 60 seconds.")
    .ValidateOnStart();
// Replica-wide so consecutive anonymous readiness probes share one bounded
// heartbeat read instead of issuing one query each. It holds only a status
// string, so a singleton here captures no scoped services.
builder.Services.AddSingleton(sp => new WorkerLivenessProbeCache(
    sp.GetRequiredService<IOptions<HealthOptions>>().Value.WorkerProbeCache));
builder.Services.AddScoped<OperationalHealthService>();
builder.Services.AddOptions<FileSettings>()
    .Bind(builder.Configuration.GetSection("Files"))
    .Validate(options => FileSettings.IsValidMaxFileSizeBytes(options.MaxFileSizeBytes), $"Files:MaxFileSizeBytes must be between 1 and {FileSettings.MaxUserUploadFileSizeBytes} bytes.")
    .ValidateOnStart();
var maxUploadRequestBodyBytes = builder.Configuration.GetValue<long>("Files:MaxFileSizeBytes", FileSettings.MaxUserUploadFileSizeBytes)
    + FileSettings.MultipartFormOverheadBytes;
const long maxPasswordRecoveryRequestBodyBytes = 16 * 1024;
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = maxUploadRequestBodyBytes);

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    // Railway terminates TLS at its edge and forwards the original scheme.
    // Only consume the scheme, and only one proxy hop, because the API does
    // not need forwarded client IP or host data for authentication/CSRF.
    options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;

    var configuredProxyIps = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
    foreach (var value in configuredProxyIps)
    {
        if (System.Net.IPAddress.TryParse(value, out var address)) options.KnownProxies.Add(address);
    }

    if (isProduction && configuredProxyIps.Length == 0)
    {
        // Railway's public ingress source IPs are not a stable application
        // setting. The service is reachable through Railway's ingress, so
        // trust exactly one upstream hop while allowing an operator to add
        // explicit KnownProxies if the hosting topology becomes stricter.
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
    }
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var connectionString = DatabaseConnectionString.Resolve(builder.Configuration);
builder.Services.AddDbContext<TaslimDbContext>(options => options.UseNpgsql(connectionString));
if (builder.Configuration.GetValue("Database:ApplyMigrations", isProduction))
    builder.Services.AddHostedService<DatabaseStartupService>();
builder.Services.AddDataProtection()
    .SetApplicationName("Taslim.Api")
    .PersistKeysToDbContext<TaslimDbContext>();

var identityBuilder = builder.Services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 10;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = true;
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<TaslimDbContext>()
    .AddDefaultTokenProviders();
// The recovery window must apply to password-reset tokens only. Configuring the
// shared DataProtectionTokenProviderOptions would instead give email confirmation,
// phone-change and two-factor tokens the same 60-minute lifetime, so the reset
// purpose is routed through a provider with its own options and purpose chain.
identityBuilder.AddPasswordResetTokenProvider();
// The application already loads the current user on every authenticated request
// for active-account enforcement. Validate Identity's security stamp on that
// same cadence so password changes and explicit revocations do not leave other
// cookies usable during Identity's default 30-minute validation interval.
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
    options.ValidationInterval = TimeSpan.Zero);
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AdminPolicies.Usage, policy =>
        policy.RequireAuthenticatedUser().AddRequirements(new AdminUsageRequirement()));
    options.AddPolicy(AdminPolicies.OwnerRegistration, policy =>
        policy.RequireAuthenticatedUser().AddRequirements(new AdminUsageRequirement(), new ConfiguredPlatformOwnerRequirement()));
    options.AddPolicy(AdminPolicies.ProviderRouting, policy =>
        policy.RequireAuthenticatedUser().AddRequirements(new AdminUsageRequirement(), new ConfiguredPlatformOwnerRequirement()));
    options.AddPolicy(AdminPolicies.PlatformOwnerMusicMargin, policy =>
        policy.RequireAuthenticatedUser().AddRequirements(new AdminUsageRequirement(), new ConfiguredPlatformOwnerRequirement()));
});
builder.Services.AddScoped<IAuthorizationHandler, AdminUsageAuthorizationHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ConfiguredPlatformOwnerAuthorizationHandler>();
builder.Services.AddFinanceAccess();
builder.Services.Configure<ConfiguredPlatformOwnerOptions>(options =>
    options.SubjectId = builder.Configuration["Security:PlatformOwnerSubjectId"]);
builder.Services.AddRateLimiter(RateLimiting.Configure);
builder.Services.Configure<PasswordRecoveryOptions>(builder.Configuration.GetSection("PasswordRecovery"));
builder.Services.Configure<SmtpEmailOptions>(builder.Configuration.GetSection("Email"));
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddSingleton<AdminEmailConfirmationTokens>();
builder.Services.AddScoped<AdminEmailConfirmationSender>();
builder.Services.AddSingleton<PasswordRecoveryAccountLimiter>();
builder.Services.AddScoped<PasswordRecoveryAdmissionFilter>();
builder.Services.AddScoped<PasswordResetOutboxService>();
builder.Services.AddOptions<PhoneRegistrationOptions>()
    .Bind(builder.Configuration.GetSection("PhoneRegistration"))
    .Configure<IConfiguration>((registration, configuration) =>
    {
        // Treat ARQAM routing and credentials as one project. Never fill a missing
        // or disabled project setting from a different set of credentials.
        var project = configuration.GetSection("ArqamOtp");
        if (!project.Exists()) return;
        var enabled = bool.TryParse(project["Enabled"], out var active) && active;
        registration.ApiKey = enabled ? project["ApiKey"] : null;
        registration.WhatsAppOnlyConfirmed =
            bool.TryParse(project["WhatsAppOnlyConfirmed"], out var confirmed) && confirmed;
    });
builder.Services.AddScoped<PhoneRegistration>();
builder.Services.AddHttpClient<IRegistrationSender, ArqamRegistrationSender>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
        client.MaxResponseContentBufferSize = 8192;
    })
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<IPasswordResetTokenIssuer, IdentityPasswordResetTokenIssuer>();
builder.Services.AddSingleton<IPasswordResetWorkerInterlock, NoOpPasswordResetWorkerInterlock>();
builder.Services.AddHostedService<PasswordResetEmailWorker>();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "taslim.auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = isProduction ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.Cookie.SameSite = isProduction ? SameSiteMode.None : SameSiteMode.Lax;
    options.ExpireTimeSpan = TimeSpan.FromDays(30);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
    options.Events.OnValidatePrincipal = async context =>
    {
        // Keep Identity's built-in security-stamp validation when adding the
        // per-request active-user check below. Password changes and explicit
        // stamp revocations must invalidate previously issued cookies.
        await SecurityStampValidator.ValidatePrincipalAsync(context);
        if (context.Principal is null) return;

        var userId = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userId, out var parsedUserId))
        {
            context.RejectPrincipal();
            return;
        }

        var userManager = context.HttpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByIdAsync(parsedUserId.ToString());
        if (user is null || !user.IsActive)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        }
    };
});

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = "taslim.csrf";
    options.Cookie.HttpOnly = false;
    options.Cookie.SecurePolicy = isProduction ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.Cookie.SameSite = isProduction ? SameSiteMode.None : SameSiteMode.Lax;
});

var allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:3000"];
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
    policy.WithOrigins(allowedOrigins)
        .AllowAnyHeader()
        .AllowAnyMethod()
        // The project revision fence is only usable from a browser if the revision
        // the API publishes can be read back. ETag is not a CORS-safelisted
        // response header, so an origin-separated frontend would receive a fenced
        // answer without being able to see its token; exposing it lets that client
        // declare the revision it edited instead of degrading to an unfenced write.
        // The served topology is same-origin through the web proxy and unaffected.
        .WithExposedHeaders("ETag")
        .AllowCredentials()));
builder.Services.AddScoped<WorkspaceAccessService>();
builder.Services.AddScoped<MovieCollaborationAccess>();
builder.Services.AddScoped<MovieAuthorizationService>();
builder.Services.Configure<BillingOptions>(builder.Configuration.GetSection("Billing"));
builder.Services.AddScoped<IBillingProvisioningService, BillingProvisioningService>();
builder.Services.AddScoped<IBillingAccountService, BillingAccountService>();
builder.Services.AddScoped<VerifiedFreeRenewal>();
if (builder.Configuration.GetValue<bool>("Billing:RenewVerifiedFree")
    && builder.Configuration.GetValue<bool>("PhoneRegistration:Required")
    && builder.Configuration.GetValue<bool>("PublicFreeTier:Enabled")
    && builder.Configuration.GetValue<bool>("UsageControls:GuardrailsEnabled")
    && builder.Configuration.GetValue<bool>("GenerationBudget:Enabled"))
    builder.Services.AddHostedService<VerifiedFreeRenewalWorker>();
builder.Services.Configure<WaylPlanPrices>(builder.Configuration.GetSection("WaylPricing"));
builder.Services.AddScoped<IWaylIqdPriceCalculator, WaylPlanPricing>();
builder.Services.AddScoped<ICreditLedgerService, CreditLedgerService>();
builder.Services.AddScoped<ICheckoutSessionService, CheckoutSessionService>();
builder.Services.AddScoped<IPaymentLifecycleService, PaymentLifecycleService>();
builder.Services.AddScoped<IPaymentWebhookService, PaymentWebhookService>();
builder.Services.AddScoped<IPaymentReconciliationService, PaymentReconciliationService>();
builder.Services.AddSingleton<IPaymentProvider, UnconfiguredPaymentProvider>();
builder.Services.AddScoped<PaymentFinanceService>();
builder.Services.AddScoped<WaylSettlementService>();
builder.Services.AddScoped<ProviderBillUsageService>();
builder.Services.AddScoped<ProviderBillService>();
builder.Services.AddScoped<ProviderWalletService>();
builder.Services.Configure<ErpNextFinanceOptions>(builder.Configuration.GetSection(ErpNextFinanceOptions.SectionName));
builder.Services.AddHttpClient<ErpNextDraftClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<IAssetService, AssetService>();
builder.Services.AddScoped<IGeneratedAssetPublisher, GeneratedAssetPublisher>();
// Music Studio reference selection (#708 criteria 3-4): read-only asset authorization evidence
// joined to the fail-closed eligibility decision. Provider-free, generation-free and billing-free
// by construction - this boundary admits nothing to any paid path and enables no generation.
builder.Services.AddScoped<IMusicReferenceAssetAuthorizer, MusicReferenceAssetAuthorizer>();
builder.Services.AddScoped<IMusicReferenceEligibilityBoundary, MusicReferenceEligibilityBoundary>();
builder.Services.AddSingleton<IGeneratedMediaRetentionHook, NoopGeneratedMediaRetentionHook>();
builder.Services.Configure<GenerationQualityControlOptions>(builder.Configuration.GetSection("GenerationQualityControl"));
builder.Services.AddScoped<IGenerationQualityControl, GenerationQualityControlService>();
builder.Services.Configure<MovieProductionQualityControlOptions>(builder.Configuration.GetSection("MovieProductionQualityControl"));
builder.Services.AddSingleton<IMovieProductionQualityControl, MovieProductionQualityControlService>();
builder.Services.Configure<MovieSelectsQualityControlOptions>(builder.Configuration.GetSection("MovieSelectsQualityControl"));
builder.Services.AddSingleton<IMovieSelectsQualityControl, MovieSelectsQualityControlService>();
builder.Services.AddScoped<IUsageLedgerService, UsageLedgerService>();
builder.Services.AddSingleton<IUsageChargingService, SafeUsageChargingService>();
builder.Services.Configure<UsageControlOptions>(builder.Configuration.GetSection("UsageControls"));
builder.Services.AddScoped<IUsageCostControl, UsageCostControl>();
builder.Services.Configure<GenerationCostPricingOptions>(builder.Configuration.GetSection("GenerationCostPricing"));
builder.Services.AddSingleton<IGenerationCostEstimator, GenerationCostEstimator>();
builder.Services.Configure<MovieGenerationCostEstimatorOptions>(builder.Configuration.GetSection("MovieGenerationCostEstimator"));
builder.Services.AddScoped<IMovieGenerationCostEstimator, MovieGenerationCostEstimator>();
builder.Services.AddScoped<IMovieBudgetDirectorService, MovieBudgetDirectorService>();
builder.Services.Configure<GenerationBudgetOptions>(builder.Configuration.GetSection("GenerationBudget"));
if (isProduction)
    builder.Services.Configure<ProviderAccountScopeOptions>(builder.Configuration.GetSection("ProviderAccountScopes"));
builder.Services.Configure<ProviderAccountScopeOptions>(builder.Configuration.GetSection("ProviderSpendReceipts"));
builder.Services.AddSingleton<IProviderAccountScopeResolver, ConfiguredProviderAccountScopeResolver>();
builder.Services.AddScoped<IGenerationBudgetService, GenerationBudgetService>();
builder.Services.AddScoped<IGenerationCostGuardrailService, GenerationCostGuardrailService>();
builder.Services.AddScoped<IAdminUsageService, AdminUsageService>();
builder.Services.AddScoped<IAdminOperationsService, AdminOperationsService>();
builder.Services.AddScoped<ProviderHealthService>();
builder.Services.AddOptions<ProviderCapabilityRegistryOptions>()
    .Bind(builder.Configuration.GetSection("ProviderCapabilities"))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<ProviderCapabilityRegistryOptions>, ProviderCapabilityRegistryOptionsValidator>();
builder.Services.AddSingleton<IProviderCapabilityRegistry, ProviderCapabilityRegistry>();
builder.Services.AddOptions<GenerationJobOptions>()
    .Bind(builder.Configuration.GetSection("GenerationJobs"))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<GenerationJobOptions>, GenerationJobOptionsValidator>();
builder.Services.PostConfigure<GenerationJobOptions>(options =>
    options.WorkerEnabled = builder.Configuration.GetValue("GenerationJobs:WorkerEnabled", !builder.Environment.IsEnvironment("Testing")));
builder.Services.Configure<ProviderResilienceOptions>(builder.Configuration.GetSection("ProviderResilience"));
builder.Services.AddScoped<IGenerationJobQueue, DatabaseGenerationJobQueue>();
builder.Services.AddScoped<IGenerationJobUsageService, GenerationJobUsageService>();
builder.Services.AddScoped<ProviderSpendPendingSettlementService>();
builder.Services.AddScoped<IGenerationJobService, GenerationJobService>();
builder.Services.AddScoped<ResearchSocialRetryAdmissionService>();
builder.Services.Configure<UpscalingJobOptions>(builder.Configuration.GetSection("UpscalingJobs"));
builder.Services.AddScoped<IUpscalingJobService, UpscalingJobService>();
builder.Services.AddSingleton<IUpscalingProvider, UnavailableUpscalingProvider>();
builder.Services.AddScoped<IProviderResilienceStore, EfProviderResilienceStore>();
builder.Services.AddScoped<IProviderResilienceOrchestrator, ProviderResilienceOrchestrator>();
builder.Services.AddScoped<IProviderBenchmarkService, ProviderBenchmarkService>();
builder.Services.AddHttpClient<ModelTestProvider>(client => client.Timeout = TimeSpan.FromSeconds(30))
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(services => ProviderPinnedConnections.CreatePinnedHandler(services.GetRequiredService<IProviderHostResolver>()));
builder.Services.AddScoped<ModelTestLedger>();
builder.Services.AddScoped<VideoToolLedger>();
builder.Services.AddScoped<VideoToolReferences>();
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<ModelTestMonitor>();
builder.Services.Configure<PublicFreeTierPolicyOptions>(builder.Configuration.GetSection("PublicFreeTier"));
builder.Services.AddOptions<PublicFreeTierPolicyOptions>()
    .PostConfigure<IOptions<PhoneRegistrationOptions>>((policy, registration) =>
        policy.RequireVerifiedPhone |= registration.Value.Required);
builder.Services.AddScoped(sp => sp.GetRequiredService<IOptions<PublicFreeTierPolicyOptions>>().Value);
builder.Services.AddScoped<NpgsqlPublicFreeTierSpendLedger>();
builder.Services.AddScoped<IPublicFreeTierSpendLedger>(sp =>
    sp.GetRequiredService<NpgsqlPublicFreeTierSpendLedger>().BindToPrincipal(
        sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.User ?? new ClaimsPrincipal()));
builder.Services.AddScoped<PublicFreeTierRuntimeAdmissionFilter>();
builder.Services.AddSingleton<IProviderCostGuard, ConfiguredProviderCostGuard>();
builder.Services.AddSingleton(TimeProvider.System);
// Academic Research Studio integration lane: Phase B evidence services + persistence and
// the Phase C workflow engine over the shared context. The deterministic Plan handler is
// enabled only by an explicit API opt-in. Discovery, screening, extraction, synthesis, drafting and verification
// remain unconnected and are reported as the exact missing stage.
builder.Services.AddAcademicProjects(builder.Configuration);
builder.Services.Configure<AutopilotOptions>(builder.Configuration.GetSection("Autopilot"));
builder.Services.PostConfigure<AutopilotOptions>(options => options.Normalize());
builder.Services.AddSingleton(services => services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AutopilotOptions>>().Value);
builder.Services.AddScoped<IAutopilotEventAuthenticator, AutopilotEventAuthenticator>();
builder.Services.AddScoped<IAutopilotAuditLog, EfAutopilotAuditLog>();
builder.Services.AddScoped<IAutopilotEventIntake, AutopilotEventIntake>();
builder.Services.AddScoped<IAutopilotLockService, EfAutopilotLockService>();
builder.Services.AddScoped<IAutopilotOrchestrator, AutopilotOrchestrator>();
builder.Services.AddScoped<AutopilotConsoleService>();
builder.Services.AddScoped<AutopilotBacklogService>();
// Provider-neutral wave launch. The controller depends only on IWaveLaunchProvider;
// the Taslim Manus Bridge implementation talks to the already-deployed bridge API and
// is only selected when a bridge base URL is configured. Without it, the fallback
// provider never performs an external call and live launch stays blocked.
builder.Services.AddHttpClient<ManusBridgeWaveLaunchProvider>();
builder.Services.AddScoped<IWaveLaunchProvider>(services =>
    string.IsNullOrWhiteSpace(services.GetRequiredService<AutopilotOptions>().BridgeBaseUrl)
        ? new NullWaveLaunchProvider()
        : services.GetRequiredService<ManusBridgeWaveLaunchProvider>());
// Optional authenticated-user-wide Manus inventory. Disabled by default and
// deliberately separate from the Autopilot master launch switch. A configured
// identity must match the Bridge's actual user.me identity on every response;
// a missing bearer credential or incomplete inventory fails closed before any
// external Manus task can be launched.
if (builder.Configuration.GetValue<bool>("Autopilot:GlobalInventory:Enabled", false))
{
    var bridgeTasksUrl = builder.Configuration["Autopilot:GlobalInventory:BridgeTasksUrl"];
    var expectedManusUserId = builder.Configuration["Autopilot:GlobalInventory:ExpectedManusUserId"];
    if (!Uri.TryCreate(bridgeTasksUrl, UriKind.Absolute, out var bridgeTasksUri)
        || !string.Equals(bridgeTasksUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(bridgeTasksUri.AbsolutePath, "/v1/tasks", StringComparison.Ordinal)
        || !string.IsNullOrEmpty(bridgeTasksUri.Query)
        || !string.IsNullOrEmpty(bridgeTasksUri.Fragment)
        || !string.IsNullOrEmpty(bridgeTasksUri.UserInfo)
        || string.IsNullOrWhiteSpace(expectedManusUserId)
        || expectedManusUserId.Length > 256
        || expectedManusUserId.Any(char.IsWhiteSpace)
        || expectedManusUserId.Any(char.IsControl))
        throw new InvalidOperationException("Autopilot global inventory requires a validated HTTPS BridgeTasksUrl and verified ExpectedManusUserId.");

    builder.Services.AddScoped<IAutopilotGlobalTaskInventoryPageSource>(_ =>
        new ManusBridgeUserWideTaskInventoryPageSource(
            () => Environment.GetEnvironmentVariable("TASLIM_BRIDGE_TOKEN"),
            bridgeTasksUri,
            expectedManusUserId));
    builder.Services.AddScoped(services =>
        new AutopilotGlobalTaskInventoryReader(
            services.GetRequiredService<IAutopilotGlobalTaskInventoryPageSource>(),
            AutopilotGlobalTaskInventoryScopeIds.ManusBridgeAuthenticatedUserWide));
    builder.Services.AddScoped(services =>
        new AutopilotGlobalTaskSlotAllocator(
            services.GetRequiredService<TaslimDbContext>(),
            AutopilotGlobalTaskInventoryScopeIds.ManusBridgeAuthenticatedUserWide,
            services.GetRequiredService<TimeProvider>(),
            Math.Clamp(services.GetRequiredService<AutopilotOptions>().MaxConcurrency, 1, AutopilotGlobalTaskSlotAllocator.HardMaximum)));
}
builder.Services.AddScoped<IAutopilotNextWaveService, AutopilotNextWaveService>();
if (builder.Configuration.GetValue("Autopilot:WatchdogEnabled", !builder.Environment.IsEnvironment("Testing")))
{
    builder.Services.AddHostedService<AutopilotWatchdogService>();
}
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<INotificationService>(services => services.GetRequiredService<NotificationService>());
builder.Services.AddScoped<INotificationEventWriter>(services => services.GetRequiredService<NotificationService>());
builder.Services.AddScoped<IMovieStudioService, MovieStudioService>();
builder.Services.AddScoped<IMovieLocationGeographySheetService, MovieLocationGeographySheetService>();
builder.Services.AddScoped<IMovieProductionComplexityService, MovieProductionComplexityService>();
builder.Services.AddScoped<MovieShotImportanceClassifier>();
builder.Services.AddScoped<MovieShotImportanceService>();
builder.Services.AddScoped<IMovieDurationBudgetService, MovieDurationBudgetService>();
builder.Services.AddScoped<IMovieCinematographyPlanningService, MovieCinematographyPlanningService>();
builder.Services.AddScoped<IMovieProductionGenerationOrchestrator, MovieProductionGenerationOrchestrator>();
builder.Services.AddScoped<IMovieSoundService, MovieSoundService>();
builder.Services.AddScoped<MovieProductionOutputRecovery>();
if (Guid.TryParse(builder.Configuration["MovieVideo:RecoverPublicationJobId"], out _))
    builder.Services.AddHostedService<ConfiguredMovieRecovery>();
builder.Services.AddScoped<IMovieProductionCheckpointService, MovieProductionCheckpointService>();
builder.Services.AddScoped<IMovieStoryCastService, MovieStoryCastService>();
    builder.Services.AddScoped<IMovieCharacterContinuityService, MovieCharacterContinuityService>();
builder.Services.AddScoped<IMovieCharacterProductionSheetService, MovieCharacterProductionSheetService>();
builder.Services.AddScoped<MovieWorldContinuityProjector>();
builder.Services.AddScoped<IMovieWorldContinuityService, MovieWorldContinuityService>();
builder.Services.AddScoped<IMovieProductionContinuityService, MovieProductionContinuityService>();
builder.Services.AddScoped<IMovieProductionReferencePackageService, MovieProductionReferencePackageService>();
builder.Services.AddScoped<IMovieProductionPreflightService, MovieProductionPreflightService>();
builder.Services.AddSingleton<IMovieRecurringPropDetector, DeterministicMovieRecurringPropDetector>();
builder.Services.AddScoped<IMoviePropBibleService, MoviePropBibleService>();
builder.Services.AddScoped<IMovieReferenceReadinessService, MovieReferenceReadinessService>();
builder.Services.AddScoped<IMovieV2Service, MovieV2Service>();
builder.Services.AddScoped<IMovieDialogueProductionService, MovieDialogueProductionService>();
builder.Services.AddScoped<MovieDialogueVoiceExecutionStore>();
builder.Services.AddScoped<IMovieTimelineService, MovieTimelineService>();
builder.Services.AddScoped<IMovieTimelineTransitionService, MovieTimelineTransitionService>();
builder.Services.AddScoped<IMovieTakeSelectService, MovieTakeSelectService>();
    builder.Services.AddScoped<IMovieFinalMasteringService, MovieFinalMasteringService>();
builder.Services.AddScoped<IMovieMissingInsertPlannerService, MovieMissingInsertPlannerService>();
builder.Services.AddScoped<IMovieMissingInsertDecisionService, MovieMissingInsertDecisionService>();
builder.Services.AddScoped<IMovieFinalAssemblyService, MovieFinalAssemblyService>();
builder.Services.Configure<MovieFinalAssemblyOptions>(builder.Configuration.GetSection("MovieFinalAssembly"));
builder.Services.AddScoped<MovieFinalAssemblyExecutionStore>();
builder.Services.AddSingleton<MovieFinalAssemblyQualityControl>();
builder.Services.AddSingleton<FfmpegMovieFinalAssemblyExecutor>();
builder.Services.AddSingleton<IMovieFinalAssemblyExecutor>(services =>
{
    var options = services.GetRequiredService<IOptions<MovieFinalAssemblyOptions>>().Value;
    return options.Enabled ? services.GetRequiredService<FfmpegMovieFinalAssemblyExecutor>() : new UnavailableMovieFinalAssemblyExecutor();
});
builder.Services.AddScoped<IMovieTakeUpscaleEligibilityService, MovieTakeUpscaleEligibilityService>();
// Soundtrack media remains unavailable until a durable media-generation worker can
// publish provider output through the normal StoredFile/Asset boundary.
builder.Services.AddSingleton<IMovieSoundtrackMediaService, UnavailableMovieSoundtrackMediaService>();
builder.Services.AddScoped<IMovieSoundtrackService, MovieSoundtrackService>();
builder.Services.AddScoped<IMovieScenesService, MovieScenesService>();
builder.Services.AddScoped<IMovieGuideService, MovieGuideService>();
builder.Services.AddScoped<IMovieProductionKitService, MovieProductionKitService>();
builder.Services.AddScoped<IMovieStoryService, MovieStoryService>();
builder.Services.AddScoped<IMovieCollaborationService, MovieCollaborationService>();
builder.Services.AddScoped<MovieStoryScenePlanningContextAssembler>();
builder.Services.AddSingleton<IMovieCaptionFormatAdapter, SrtMovieCaptionFormatAdapter>();
builder.Services.AddSingleton<IMovieCaptionFormatAdapter, WebVttMovieCaptionFormatAdapter>();
builder.Services.AddScoped<IMovieCaptionService, MovieCaptionService>();
builder.Services.AddScoped<MovieDirectorContextAssembler>();
builder.Services.AddScoped<IDirectorCostEstimator, MovieDirectorCostEstimator>();
builder.Services.AddSingleton<IMovieSalvageDirector, MovieSalvageDirector>();
builder.Services.Configure<MovieDirectorCreativeOutputValidationOptions>(builder.Configuration.GetSection("MovieDirectorCreativeValidation"));
builder.Services.AddScoped<IMovieDirectorCreativeOutputValidator, MovieDirectorCreativeOutputValidator>();
builder.Services.Configure<MovieWave2CreativeOutputValidationOptions>(builder.Configuration.GetSection("MovieWave2CreativeValidation"));
builder.Services.AddScoped<IMovieWave2CreativeOutputValidator>(services => new MovieWave2CreativeOutputValidator(
    services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MovieWave2CreativeOutputValidationOptions>>().Value));
builder.Services.AddScoped<DirectorQualityPlanner>();
builder.Services.AddScoped<IMovieSynopsisDevelopmentService, AiMovieSynopsisDevelopmentService>();
builder.Services.AddScoped<DirectorStoryProposalPlanner>();
builder.Services.AddScoped<IDirectorCreativeCostEstimator, DirectorCreativeCostEstimator>();
builder.Services.AddScoped<DirectorCreativeQualityPlanner>();
builder.Services.AddScoped<MovieDirectorStoryAiService>();
builder.Services.Configure<MovieDirectorScenePlanningOptions>(builder.Configuration.GetSection("MovieDirectorScenePlanning"));
builder.Services.AddScoped<IMovieDirectorScenePlanValidator, MovieDirectorScenePlanValidator>();
builder.Services.AddScoped<MovieDirectorScenePlanningAiService>();
builder.Services.AddScoped<MovieShotPlanningContextAssembler>();
builder.Services.AddScoped<MovieShotPlanningAiService>();
builder.Services.AddScoped<IMovieDirectorService, MovieDirectorService>();
builder.Services.AddSingleton<IMovieResolutionPlanner, MovieResolutionPlanner>();
builder.Services.AddScoped<IMovieShotExecutionService, MovieShotExecutionService>();
builder.Services.Configure<MovieVideoOptions>(builder.Configuration.GetSection("MovieVideo"));
builder.Services.Configure<MovieDialogueVoiceOptions>(builder.Configuration.GetSection("MovieDialogueVoice"));
builder.Services.Configure<DirectVideoProviderOptions>(builder.Configuration.GetSection("DirectVideoProviders"));
builder.Services.AddHttpClient<DirectVideoHttpProviderAdapter>()
    .ConfigurePrimaryHttpMessageHandler(services => ProviderPinnedConnections.CreatePinnedHandler(services.GetRequiredService<IProviderHostResolver>()))
    // The pinned handler disables auto-redirect (every hop must pass endpoint admission), so this
    // bounded resolver revalidates and follows legitimate public 3xx output hops for adapters whose
    // fetch code has no manual loop of its own (Mubert keeps its own loop; StableAudio's audio
    // arrives inline in its 200 responses, so no API redirect hop is load-bearing there). Following
    // is limited to bodyless GET/HEAD artifact fetches: a 3xx on a generation POST is surfaced to
    // the provider's failure mapping, never followed, rewritten, or replayed (the create paths
    // deliberately never retry a billable submission).
    .AddHttpMessageHandler(services => new ProviderRedirectResolver(services.GetRequiredService<IProviderUrlPolicy>()));
builder.Services.Configure<VideoGenerationAdapterOptions>(builder.Configuration.GetSection("VideoGenerationAdapters"));
builder.Services.AddSingleton<IVideoGenerationAdapter, UnavailableVideoGenerationAdapter>();
builder.Services.AddSingleton<VideoGenerationAdapterExecutionService>();
builder.Services.AddScoped<MovieVideoExecutionStore>();
builder.Services.AddHttpClient<RunwayMovieVideoProvider>()
    .ConfigurePrimaryHttpMessageHandler(services => ProviderPinnedConnections.CreatePinnedHandler(services.GetRequiredService<IProviderHostResolver>()))
    .AddHttpMessageHandler(services => new ProviderRedirectResolver(services.GetRequiredService<IProviderUrlPolicy>()));
builder.Services.AddHttpClient<SeedanceMovieVideoProvider>()
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(services => ProviderPinnedConnections.CreatePinnedHandler(services.GetRequiredService<IProviderHostResolver>()))
    .AddHttpMessageHandler(services => new ProviderRedirectResolver(services.GetRequiredService<IProviderUrlPolicy>()));
builder.Services.AddHttpClient<ManusMovieVideoProvider>()
    .ConfigurePrimaryHttpMessageHandler(services => ProviderPinnedConnections.CreatePinnedHandler(services.GetRequiredService<IProviderHostResolver>()))
    .AddHttpMessageHandler(services => new ProviderRedirectResolver(services.GetRequiredService<IProviderUrlPolicy>()));
// No bare AddSingleton<RunwayMovieVideoProvider>()/AddSingleton<ManusMovieVideoProvider>() here.
// A later last-wins singleton registration shadows the typed client above (Microsoft DI resolves
// the final descriptor) and rebuilds the provider on the container's default HttpClient, so the
// pinned primary handler never reaches the provider the registry uses — the exact composition bug
// the #358 review proved on e9903fa8. The registry factory below resolves each typed client once;
// because the registry itself is a singleton, each provider still exists exactly once for the
// lifetime of the app (the same pattern the music lane uses with IMusicGenerationProvider).
builder.Services.AddSingleton<IMovieVideoProviderRegistry>(services => new MovieVideoProviderRegistry(
[
    .. MovieOutputProfile.All.Select(services.GetRequiredService<SeedanceMovieVideoProvider>().ForModel),
    services.GetRequiredService<RunwayMovieVideoProvider>(),
    services.GetRequiredService<ManusMovieVideoProvider>(),
    .. (services.GetRequiredService<SeedanceMovieVideoProvider>() is { IsAvailable: true } direct
        ? new IMovieVideoProvider[] { direct } : Array.Empty<IMovieVideoProvider>()),
]));
builder.Services.AddSingleton<IMovieVideoProvider>(services =>
{
    var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MovieVideoOptions>>().Value;
    if (!options.Enabled) return new UnavailableMovieVideoProvider();
    return services.GetRequiredService<IMovieVideoProviderRegistry>().Resolve(options.ProviderKey);
});
builder.Services.AddHttpClient<DirectVideoHttpAdapter>((services, client) =>
{
    var configuration = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DirectVideoProviderOptions>>().Value.ToConfiguration();
    if (configuration.ApiBaseUri is not null) client.BaseAddress = configuration.ApiBaseUri;
    client.Timeout = TimeSpan.FromSeconds(configuration.RequestTimeoutSeconds);
});
builder.Services.AddSingleton<IDirectVideoProviderAdapter>(services => services.GetRequiredService<DirectVideoHttpAdapter>());
builder.Services.AddScoped<IDirectorActionExecutor, MovieDirectorActionExecutor>();
builder.Services.AddScoped<IDirectorActionExecutor, MovieDirectorEditRepairAudioActionExecutor>();
builder.Services.AddScoped<IDirectorActionExecutor, MovieDirectorStoryActionExecutor>();
builder.Services.AddScoped<IDirectorActionExecutor, MovieDirectorScenePlanActionExecutor>();
builder.Services.AddScoped<IDirectorActionExecutor, MovieShotPlanningActionExecutor>();
builder.Services.AddScoped<IDirectorActionExecutor, MovieShotPlanningRegenerationActionExecutor>();
builder.Services.AddScoped<IDirectorActionExecutor>(_ => new MovieDirectorPlanningActionExecutor(DirectorActionTypes.ScenePlanning));
builder.Services.AddScoped<IDirectorActionExecutor>(_ => new MovieDirectorPlanningActionExecutor(DirectorActionTypes.ShotPlanning));
builder.Services.AddScoped<IDirectorActionExecutor>(_ => new MovieDirectorPlanningActionExecutor(DirectorActionTypes.StoryboardPreparation));
builder.Services.AddScoped<IDirectorActionExecutor>(_ => new MovieDirectorPlanningActionExecutor(DirectorActionTypes.ProductionReadiness));
builder.Services.AddScoped<IDirectorActionExecutor>(_ => new MovieDirectorPlanningActionExecutor(DirectorActionTypes.ProjectReadiness));
builder.Services.AddScoped<IActivityCenterService, ActivityCenterService>();
builder.Services.AddSingleton<IGenerationJobHandler, SystemTestGenerationJobHandler>();
builder.Services.AddScoped<IGenerationJobHandler, VideoGenerationAdapterJobHandler>();
if (builder.Configuration.GetValue("GenerationJobs:WorkerEnabled", !builder.Environment.IsEnvironment("Testing")))
{
    builder.Services.AddHostedService<GenerationJobWorker>();
}
builder.Services.Configure<AiOptions>(builder.Configuration.GetSection("Ai"));
builder.Services.AddOptions<ImageGenerationOptions>()
    .Bind(builder.Configuration.GetSection("ImageGeneration"))
    .ValidateOnStart();
builder.Services.Configure<DocumentGenerationOptions>(builder.Configuration.GetSection("DocumentGeneration"));
builder.Services.AddOptions<PresentationGenerationOptions>()
    .Bind(builder.Configuration.GetSection("PresentationGeneration"))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<PresentationGenerationOptions>, PresentationGenerationOptionsValidator>();
builder.Services.Configure<ResearchGenerationOptions>(builder.Configuration.GetSection("ResearchGeneration"));
builder.Services.Configure<SocialGenerationOptions>(builder.Configuration.GetSection("SocialGeneration"));
builder.Services.Configure<MusicGenerationOptions>(builder.Configuration.GetSection("MusicGeneration"));
builder.Services.AddScoped<IMusicOwnerMarginEvidenceSource, UnavailableMusicOwnerMarginEvidenceSource>();
builder.Services.AddScoped<IMusicOwnerMarginService, MusicOwnerMarginService>();
builder.Services.AddScoped<IMusicOwnerAccountingAuditService, MusicOwnerAccountingAuditService>();
builder.Services.Configure<MovieSoundOptions>(builder.Configuration.GetSection("MovieSoundGeneration"));
builder.Services.Configure<VoiceGenerationOptions>(builder.Configuration.GetSection("VoiceGeneration"));
builder.Services.AddSingleton<AiModelCatalog>();
builder.Services.AddSingleton<IAiCostCalculator, AiCostCalculator>();
builder.Services.AddSingleton<AiChatCostEstimator>();
builder.Services.AddSingleton<AiContextBuilder>();
builder.Services.AddHttpClient<OpenAiProvider>();
builder.Services.AddHttpClient<OpenAiImageGenerationProvider>();
builder.Services.AddHttpClient<OpenAiVoiceGenerationProvider>();
// Research requests have their own bounded cancellation token (ResearchGenerationOptions.ProviderTimeoutSeconds).
// The HttpClient default 100-second timeout must not preempt longer deep web searches.
builder.Services.AddHttpClient<OpenAiResearchSearchProvider>(client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddHttpClient<AzureSpeechVoiceGenerationProvider>();
builder.Services.AddSingleton<ProviderRouting>();
builder.Services.AddScoped<ProviderRouteCatalog>();
builder.Services.AddScoped<MovieRoutingAccess>();
builder.Services.AddScoped<MovieRouteSelector>();
builder.Services.AddHttpClient("routed-text", client =>
{
    client.Timeout = TimeSpan.FromSeconds(90);
    client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
foreach (var provider in new[] { "gemini", "deepseek" })
{
    if (RoutedTextProvider.Ready(provider, builder.Configuration))
        builder.Services.AddSingleton<IAiProvider>(sp => new RoutedTextProvider(provider,
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("routed-text"), builder.Configuration));
}
builder.Services.AddSingleton<IAiModelRouter, AiModelRouter>();
builder.Services.AddSingleton<IAiProvider, MockAiProvider>();
builder.Services.AddSingleton<IAiProvider>(services => services.GetRequiredService<OpenAiProvider>());
builder.Services.AddScoped<IChatCompletionService, ChatCompletionService>();
builder.Services.AddSingleton<IImagePromptBuilder, TaslimImagePromptBuilder>();
builder.Services.AddSingleton<IImageGenerationProvider>(services => services.GetRequiredService<OpenAiImageGenerationProvider>());
builder.Services.AddScoped<IGenerationJobHandler, ImageGenerationJobHandler>();
builder.Services.AddScoped<IGenerationJobHandler, MovieVideoGenerationJobHandler>();
builder.Services.AddScoped<IGenerationJobHandler, MovieDialogueVoiceGenerationJobHandler>();
builder.Services.AddScoped<MovieVoiceEnrollmentHandler>();
builder.Services.AddScoped<IGenerationJobHandler>(s => s.GetRequiredService<MovieVoiceEnrollmentHandler>());
builder.Services.AddScoped<IGenerationJobHandler, MovieFinalAssemblyJobHandler>();
builder.Services.AddSingleton<IDocumentPromptBuilder, DocumentPromptBuilder>();
builder.Services.AddScoped<IDocumentGenerationProvider, AiDocumentGenerationProvider>();
builder.Services.AddSingleton<IDocumentRenderer, DocumentRenderer>();
builder.Services.AddScoped<IGenerationJobHandler, DocumentGenerationJobHandler>();
builder.Services.AddSingleton<IPresentationPromptBuilder, PresentationPromptBuilder>();
builder.Services.AddScoped<IPresentationGenerationProvider, AiPresentationGenerationProvider>();
builder.Services.AddScoped<IPresentationRenderer, PresentationRenderer>();
builder.Services.AddScoped<IGenerationJobHandler, PresentationGenerationJobHandler>();
builder.Services.AddSingleton<IResearchPlanner, DeterministicResearchPlanner>();
builder.Services.AddSingleton<IResearchContentFetcher, PassthroughResearchContentFetcher>();
builder.Services.AddSingleton<IResearchEvidenceProcessor, DeterministicResearchEvidenceProcessor>();
builder.Services.AddSingleton<IResearchPromptBuilder, ResearchPromptBuilder>();
builder.Services.AddScoped<IResearchSearchProvider>(services => services.GetRequiredService<OpenAiResearchSearchProvider>());
builder.Services.AddScoped<IResearchReportProvider, AiResearchReportProvider>();
builder.Services.AddScoped<IGenerationJobHandler, ResearchGenerationJobHandler>();
// Issue #1267 slice 1: scholarly source discovery for the Academic Research Studio. The standard
// research pipeline above is untouched; this registers the Phase A (#1262) adapters behind the
// workspace-scoped read-only endpoint only. With no AcademicSourceDiscovery section written,
// every switch stays off, so this adds configuration-bound options and singletons but performs
// no outbound calls; enabling egress remains an explicit deployment decision.
builder.Services.AddAcademicSourceDiscovery(builder.Configuration);
builder.Services.AddSingleton<ISocialPromptBuilder, SocialPromptBuilder>();
builder.Services.AddScoped<ISocialGenerationProvider, AiSocialGenerationProvider>();
builder.Services.AddScoped<IGenerationJobHandler, SocialGenerationJobHandler>();
// The resolver seam keeps endpoint admission testable (fixed address tables instead of live
// DNS) and gives the URL policy and the pinned connect callback one shared answer source.
builder.Services.AddSingleton<IProviderHostResolver, SystemProviderHostResolver>();
builder.Services.AddSingleton<IProviderUrlPolicy>(services =>
    new ProviderUrlPolicy(services.GetRequiredService<IProviderHostResolver>()));
builder.Services.AddHttpClient<MubertMusicGenerationProvider>()
    .ConfigurePrimaryHttpMessageHandler(services => ProviderPinnedConnections.CreatePinnedHandler(services.GetRequiredService<IProviderHostResolver>()));
builder.Services.AddSingleton<IMusicGenerationProvider>(services => services.GetRequiredService<MubertMusicGenerationProvider>());
builder.Services.AddHttpClient<StableAudioMusicGenerationProvider>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IMusicGenerationProvider>(services => services.GetRequiredService<StableAudioMusicGenerationProvider>());
builder.Services.AddScoped<IGenerationJobHandler, MusicGenerationJobHandler>();
builder.Services.AddSingleton<IMovieSoundProvider>(services =>
{
    var options = services.GetRequiredService<IOptions<MovieSoundOptions>>().Value;
    if (options.Enabled && string.Equals(options.ProviderKey, "fake", StringComparison.OrdinalIgnoreCase))
        return new FakeMovieSoundProvider();
    return new UnavailableMovieSoundProvider();
});
builder.Services.AddScoped<IGenerationJobHandler, MovieSoundGenerationJobHandler>();
builder.Services.AddSingleton<IVoiceGenerationProvider>(services => services.GetRequiredService<OpenAiVoiceGenerationProvider>());
builder.Services.AddSingleton<IVoiceGenerationProvider, UnconfiguredVoiceGenerationProvider>();
builder.Services.AddSingleton<IVoiceGenerationProvider>(services => services.GetRequiredService<AzureSpeechVoiceGenerationProvider>());
builder.Services.AddScoped<IGenerationJobHandler, VoiceGenerationJobHandler>();
builder.Services.AddSingleton<IMovieDialogueVoiceProvider>(services =>
{
    var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MovieDialogueVoiceOptions>>().Value;
    if (!options.Enabled) return new UnavailableMovieDialogueVoiceProvider();
    if (string.Equals(options.ProviderKey, "fake", StringComparison.OrdinalIgnoreCase)) return new DeterministicMovieDialogueVoiceProvider();
    return new UnavailableMovieDialogueVoiceProvider();
});
builder.Services.AddSingleton<IMovieDialogueVoiceProvider>(services => new MovieDialogueVoiceProviderAdapter(
    services.GetRequiredService<OpenAiVoiceGenerationProvider>(),
    services.GetRequiredService<IOptions<MovieDialogueVoiceOptions>>(),
    services.GetRequiredService<IOptions<VoiceGenerationOptions>>()));
builder.Services.AddSingleton<IMovieDialogueVoiceProvider>(services => new MovieDialogueVoiceProviderAdapter(
    services.GetRequiredService<AzureSpeechVoiceGenerationProvider>(),
    services.GetRequiredService<IOptions<MovieDialogueVoiceOptions>>(),
    services.GetRequiredService<IOptions<VoiceGenerationOptions>>()));
builder.Services.AddScoped<IMovieDialogueVoiceProvider, RunwayMovieDialogueProvider>();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<ElevenMovieVoice>().ConfigurePrimaryHttpMessageHandler(
    () => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddScoped<IMovieDialogueVoiceProvider>(services => services.GetRequiredService<ElevenMovieVoice>());
builder.Services.AddScoped<FileValidationService>();
builder.Services.AddPdfExtractionWorker(builder.Configuration);
builder.Services.AddScoped<FileProcessingService>();
builder.Services.AddSingleton<IFileStorageService>(services =>
{
    var settings = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<FileSettings>>().Value;
    var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<FileSettings>>();
    if (string.Equals(settings.StorageProvider, FileStorageProviders.Local, StringComparison.OrdinalIgnoreCase))
    {
        return new LocalFileStorageService(
            options,
            services.GetRequiredService<ILogger<LocalFileStorageService>>());
    }

    if (string.Equals(settings.StorageProvider, FileStorageProviders.S3Compatible, StringComparison.OrdinalIgnoreCase)
        && settings.IsS3Configured)
    {
        return new S3CompatibleFileStorageService(
            options,
            services.GetRequiredService<ILogger<S3CompatibleFileStorageService>>());
    }

    return new UnconfiguredFileStorageService(options);
});
var app = builder.Build();
ProductionConfigurationValidator.Validate(app.Configuration, app.Environment);

if (sendAdminConfirmation)
{
    try
    {
        await using var scope = app.Services.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<AdminEmailConfirmationSender>();
        await sender.SendAsync(args[1], CancellationToken.None);
        Console.WriteLine("SMTP accepted the administrator confirmation email.");
    }
    catch (Exception)
    {
        Console.Error.WriteLine("Could not verify SMTP acceptance for the administrator confirmation email.");
        Environment.ExitCode = 1;
    }
    await app.DisposeAsync();
    return;
}

// Must run before exception handling, CORS, authentication, and antiforgery
// so Request.IsHttps reflects Railway's external HTTPS request.
app.UseForwardedHeaders();
if (app.Environment.IsStaging())
{
    // The public staging endpoint uses HTTPS even when the internal proxy hop uses HTTP.
    app.UseCookiePolicy(new CookiePolicyOptions { Secure = CookieSecurePolicy.Always });
}
app.UseMiddleware<RequestCorrelationMiddleware>();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Taslim.UnexpectedApiException");
        var exception = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
        logger.LogError(exception, "Unexpected API exception. RequestId={RequestId}; Method={Method}; Path={Path}; ExceptionType={ExceptionType}",
            context.TraceIdentifier, context.Request.Method, context.Request.Path, exception?.GetType().Name);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new { error = new { code = "INTERNAL_ERROR", message = "An unexpected error occurred." } });
    }));
}

app.UseMiddleware<SecurityHeadersMiddleware>();
if (isProduction) app.UseHsts();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("Frontend");
app.UseRouting();
app.Use(async (context, next) =>
{
    if (HttpMethods.IsPost(context.Request.Method)
        && context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is
            { ControllerName: "Auth", ActionName: "ForgotPassword" or "ResetPassword" })
    {
        var requestBodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (requestBodySizeFeature is { IsReadOnly: false })
            requestBodySizeFeature.MaxRequestBodySize = maxPasswordRecoveryRequestBodyBytes;

        if (context.Request.ContentLength is long recoveryContentLength
            && recoveryContentLength > maxPasswordRecoveryRequestBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            context.Response.Headers.CacheControl = "no-store";
            return;
        }
    }

    if (HttpMethods.IsPost(context.Request.Method)
        && context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is { ControllerName: "Files", ActionName: "Upload" })
    {
        var requestBodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (requestBodySizeFeature is { IsReadOnly: false })
        {
            requestBodySizeFeature.MaxRequestBodySize = maxUploadRequestBodyBytes;
        }

        if (context.Request.ContentLength is long contentLength && contentLength > maxUploadRequestBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
    }

    await next();
});
app.UseAuthentication();
app.UseMiddleware<SocialGenerationRateLimitClassificationMiddleware>();
app.UseRateLimiter();
app.UseMiddleware<AntiforgeryValidationMiddleware>();
app.UseAuthorization();
static void SetHealthResponseHeaders(HttpResponse response)
{
    response.Headers.CacheControl = "no-store";
    response.Headers.Pragma = "no-cache";
}
static IResult LivenessEndpoint(OperationalHealthService health, HttpContext context)
{
    SetHealthResponseHeaders(context.Response);
    return Results.Ok(health.Live(context.TraceIdentifier));
}
app.MapGet("/health", LivenessEndpoint)
    .WithName("Health")
    .WithTags("System")
    .RequireRateLimiting(RateLimiting.HealthLiveness)
    .AllowAnonymous();
app.MapGet("/health/live", LivenessEndpoint)
    .WithName("HealthLive")
    .WithTags("System")
    .RequireRateLimiting(RateLimiting.HealthLiveness)
    .AllowAnonymous();
static async Task<IResult> ReadinessEndpoint(OperationalHealthService health, HttpContext context, CancellationToken cancellationToken)
{
    SetHealthResponseHeaders(context.Response);
    var result = await health.ReadinessAsync(context.TraceIdentifier, cancellationToken);
    return Results.Json(result.Response, statusCode: result.IsReady ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
}
app.MapGet("/health/ready", ReadinessEndpoint)
    .WithName("HealthReady")
    .WithTags("System")
    .RequireRateLimiting(RateLimiting.Health)
    .AllowAnonymous();
app.MapGet("/readiness", ReadinessEndpoint)
    .WithName("Readiness")
    .WithTags("System")
    .RequireRateLimiting(RateLimiting.Health)
    .AllowAnonymous();
app.MapControllers();

var shutdown = app.Lifetime.ApplicationStopping;
try
{
    app.Run();
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    // The host was asked to stop before it finished starting.
}

public partial class Program;
