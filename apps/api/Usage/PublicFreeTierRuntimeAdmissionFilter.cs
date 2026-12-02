using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;

namespace Taslim.Api.Usage;

/// <summary>
/// Runtime admission boundary for HTTP entry points that can cause provider work.
/// When Public Free is enabled, paid workspaces continue through the existing route
/// unchanged and a canonical Free workspace must obtain a durable ledger decision before
/// the action can enqueue or dispatch anything. When the feature is disabled, this filter
/// leaves established plan/credit route behavior unchanged. The Free provider adapters are intentionally not enabled here:
/// until a route has a verified final-receipt source, even a successful reservation is
/// released as proven-undispatched and the request fails closed.
/// </summary>
public sealed class PublicFreeTierRuntimeAdmissionFilter(
    TaslimDbContext db,
    IPublicFreeTierSpendLedger ledger,
    IOptions<PublicFreeTierPolicyOptions> options,
    IGenerationCostEstimator costEstimator,
    AiModelCatalog modelCatalog,
    IOptions<AiOptions> aiOptions) : IAsyncActionFilter, IOrderedFilter
{
    private readonly PublicFreeTierPolicyOptions policy = options.Value;

    // Run after authorization and model binding, before any controller action or job creation.
    public int Order => -1_000;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor descriptor
            || !TryClassifyProviderRoute(descriptor, context.HttpContext.Request.Method, out var capability))
        {
            await next();
            return;
        }

        // This filter implements the proposed Public Free provider path, not a replacement
        // for legacy plan/credit entitlement. With the feature switch off, let the existing
        // controller and its established usage path decide access exactly as before.
        if (!policy.Enabled)
        {
            await next();
            return;
        }

        var principal = context.HttpContext.User;
        if (principal.Identity?.IsAuthenticated != true
            || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
            || userId == Guid.Empty)
        {
            // Endpoint authorization remains authoritative for anonymous requests.
            await next();
            return;
        }

        Guid? workspaceId;
        ProviderFreeTierWorkspaceFacts facts;
        try
        {
            workspaceId = await ResolveWorkspaceIdAsync(context, descriptor, context.HttpContext.RequestAborted);
            if (workspaceId is null)
            {
                context.Result = Error(503, "PUBLIC_FREE_TIER_ACCOUNTING_SCOPE_UNAVAILABLE",
                    "Free AI usage could not be verified safely.");
                return;
            }

            facts = await ReadWorkspaceFactsAsync(userId, workspaceId.Value, context.HttpContext.RequestAborted);
        }
        catch (Exception)
        {
            context.Result = Error(503, "PUBLIC_FREE_TIER_ACCOUNTING_UNAVAILABLE",
                "Free AI usage could not be verified safely.");
            return;
        }

        // Only the canonical active Free plan enters this policy. A known non-Free active
        // subscription keeps its existing route and billing behavior.
        if (facts.PlanCode is not null
            && !string.Equals(facts.PlanCode, "free", StringComparison.OrdinalIgnoreCase))
        {
            await next();
            return;
        }

        var intent = CreateAdmissionRequest(context, userId, workspaceId.Value, facts, capability);
        PublicFreeTierReservationResult reservation;
        try
        {
            reservation = await ledger.TryReserveBeforeProviderCallAsync(intent, context.HttpContext.RequestAborted);
        }
        catch (Exception)
        {
            context.Result = Error(503, "PUBLIC_FREE_TIER_LEDGER_UNAVAILABLE",
                "Free AI is temporarily unavailable while usage is verified.");
            return;
        }

        if (!reservation.Reserved || !reservation.Decision.Allowed
            || reservation.ReservationId is not { } reservationId
            || reservation.State != PublicFreeTierReservationState.Reserved)
        {
            var decision = reservation.Decision;
            var code = decision.Allowed
                ? reservation.IsIdempotentReplay ? "PUBLIC_FREE_TIER_RESERVATION_REPLAY" : "PUBLIC_FREE_TIER_RESERVATION_REQUIRED"
                : decision.Code;
            var message = decision.Allowed
                ? "Free AI is temporarily unavailable because this request has no fresh dispatch reservation."
                : decision.Message;
            var status = decision.Allowed ? StatusCodes.Status503ServiceUnavailable : decision.StatusCode;
            context.Result = Error(status, code, message);
            return;
        }

        // Current live provider adapters do not return an authoritative final USD receipt
        // correlated to this one-shot reservation. Never turn admission into dispatch by
        // inference: this action will not run, so release only this provably undispatched hold.
        try
        {
            await ledger.ReleaseUndispatchedAsync(
                reservationId,
                CompletionKey(intent.IdempotencyKey, reservationId),
                CancellationToken.None);
        }
        catch (Exception)
        {
            // A failed release intentionally leaves the durable exposure hold in place.
        }

        context.Result = Error(503, "PUBLIC_FREE_TIER_FINAL_RECEIPT_SOURCE_UNAVAILABLE",
            "Free AI is temporarily unavailable because provider-cost receipts cannot yet be verified.");
    }

    private PublicFreeTierAdmissionRequest CreateAdmissionRequest(
        ActionExecutingContext context,
        Guid userId,
        Guid workspaceId,
        ProviderFreeTierWorkspaceFacts facts,
        PublicFreeTierCapability capability)
    {
        var outputMaximum = Math.Max(1, policy.MaxOutputTokens);
        // The existing Chat context builder can include prior messages and attachments, but
        // no server tokenizer currently measures the complete prompt. Do not estimate from
        // client character counts and claim a bounded prompt; use an over-limit sentinel so
        // Chat fails closed until a server-owned complete-prompt token quote is available.
        var inputMaximum = Math.Max(1, policy.MaxInputTokens);
        var inputTokens = capability == PublicFreeTierCapability.TextChat
            ? checked(inputMaximum + 1)
            : 0;
        var quote = capability == PublicFreeTierCapability.TextChat
            ? GetServerOwnedChatQuote(context, inputMaximum, outputMaximum)
            : GenerationCostEstimate.Unknown("capability_not_priced");
        var key = BuildIdempotencyKey(context, userId, workspaceId, capability);

        return new PublicFreeTierAdmissionRequest(
            IsAuthenticated: true,
            UserId: userId,
            WorkspaceId: workspaceId,
            AccountIsActive: facts.AccountIsActive,
            EmailIsConfirmed: facts.EmailConfirmed,
            WorkspaceIsActive: facts.WorkspaceIsActive,
            IsWorkspaceMember: facts.IsWorkspaceMember,
            Plan: string.Equals(facts.PlanCode, "free", StringComparison.OrdinalIgnoreCase)
                ? PublicFreeTierPlan.Free
                : PublicFreeTierPlan.Unknown,
            Capability: capability,
            InputTokens: inputTokens,
            MaxOutputTokens: outputMaximum,
            EstimatedProviderCostUsd: quote.IsKnown ? quote.AmountUsd : null,
            Currency: quote.Currency,
            PricingVersion: quote.IsKnown ? quote.PricingVersion : null,
            IdempotencyKey: key);
    }

    private GenerationCostEstimate GetServerOwnedChatQuote(
        ActionExecutingContext context,
        int inputTokens,
        int outputTokens)
    {
        var ai = aiOptions.Value;
        if (!ai.OpenAI.Enabled || string.IsNullOrWhiteSpace(ai.OpenAI.ApiKey))
            return GenerationCostEstimate.Unknown("chat_provider_unavailable");

        var actionName = context.ActionDescriptor is ControllerActionDescriptor descriptor
            ? descriptor.ActionName
            : string.Empty;
        var requiresStreaming = actionName.Contains("Stream", StringComparison.OrdinalIgnoreCase)
            || actionName.Contains("Regenerate", StringComparison.OrdinalIgnoreCase);
        var selectedModel = modelCatalog.GetForTier(ai.DefaultChatTier, "openai", requiresStreaming: requiresStreaming);
        if (selectedModel is null)
            return GenerationCostEstimate.Unknown("chat_model_unavailable");

        var quote = costEstimator.Estimate(new GenerationCostEstimationRequest(
            ProviderKey: selectedModel.ProviderKey,
            ModelKey: selectedModel.ModelKey,
            InputTokens: inputTokens,
            OutputTokens: outputTokens));
        return quote.IsKnown
            && quote.AmountUsd is > 0m
            && string.Equals(quote.Currency, "USD", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(quote.PricingVersion)
            && !string.IsNullOrWhiteSpace(quote.PricingSource)
                ? quote
                : GenerationCostEstimate.Unknown(quote.UnknownReason ?? "versioned_usd_quote_unavailable", quote.Currency);
    }

    private async Task<ProviderFreeTierWorkspaceFacts> ReadWorkspaceFactsAsync(
        Guid userId,
        Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var account = await db.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new { user.IsActive, user.EmailConfirmed })
            .SingleOrDefaultAsync(cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(item => item.Id == workspaceId)
            .Select(item => new { item.IsArchived })
            .SingleOrDefaultAsync(cancellationToken);
        var member = await db.WorkspaceMembers.AsNoTracking()
            .AnyAsync(item => item.UserId == userId && item.WorkspaceId == workspaceId, cancellationToken);
        var planCode = await db.Subscriptions.AsNoTracking()
            .Where(subscription => subscription.WorkspaceId == workspaceId && subscription.Status == SubscriptionStatus.Active)
            .OrderByDescending(subscription => subscription.UpdatedAt)
            .Select(subscription => subscription.Plan.Code)
            .FirstOrDefaultAsync(cancellationToken);

        return new ProviderFreeTierWorkspaceFacts(
            account?.IsActive == true,
            account?.EmailConfirmed == true,
            workspace is not null && !workspace.IsArchived,
            member,
            planCode);
    }

    private async Task<Guid?> ResolveWorkspaceIdAsync(
        ActionExecutingContext context,
        ControllerActionDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        foreach (var pair in context.ActionArguments)
        {
            if (string.Equals(pair.Key, "workspaceId", StringComparison.OrdinalIgnoreCase)
                && TryGuid(pair.Value, out var namedWorkspace))
                return namedWorkspace;
            if (TryReadGuidProperty(pair.Value, "WorkspaceId", out var bodyWorkspace))
                return bodyWorkspace;
        }

        if (TryRouteGuid(context, "workspaceId", out var routeWorkspace))
            return routeWorkspace;

        if (string.Equals(descriptor.ControllerName, "Chat", StringComparison.OrdinalIgnoreCase)
            && TryRouteGuid(context, "conversationId", out var conversationId))
        {
            var workspace = await db.Conversations.AsNoTracking()
                .Where(item => item.Id == conversationId)
                .Select(item => item.WorkspaceId)
                .SingleOrDefaultAsync(cancellationToken);
            return workspace == Guid.Empty ? null : workspace;
        }

        if (TryRouteGuid(context, "shotId", out var shotId))
        {
            var workspace = await db.MovieShots.AsNoTracking()
                .Where(item => item.Id == shotId)
                .Select(item => item.Scene.MovieProject.WorkspaceId)
                .SingleOrDefaultAsync(cancellationToken);
            return workspace == Guid.Empty ? null : workspace;
        }

        if (TryRouteGuid(context, "sceneId", out var sceneId))
        {
            var workspace = await db.MovieScenes.AsNoTracking()
                .Where(item => item.Id == sceneId)
                .Select(item => item.MovieProject.WorkspaceId)
                .SingleOrDefaultAsync(cancellationToken);
            return workspace == Guid.Empty ? null : workspace;
        }

        if (TryRouteGuid(context, "movieProjectId", out var movieProjectId)
            || TryRouteGuid(context, "projectId", out movieProjectId)
            || TryRouteGuid(context, "id", out movieProjectId))
        {
            var movieWorkspace = await db.MovieProjects.AsNoTracking()
                .Where(item => item.Id == movieProjectId)
                .Select(item => item.WorkspaceId)
                .SingleOrDefaultAsync(cancellationToken);
            if (movieWorkspace != Guid.Empty) return movieWorkspace;

            var projectWorkspace = await db.Projects.AsNoTracking()
                .Where(item => item.Id == movieProjectId)
                .Select(item => item.WorkspaceId)
                .SingleOrDefaultAsync(cancellationToken);
            if (projectWorkspace != Guid.Empty) return projectWorkspace;
        }

        if (TryRouteGuid(context, "jobId", out var jobId))
        {
            var workspace = await db.GenerationJobs.AsNoTracking()
                .Where(item => item.Id == jobId)
                .Select(item => item.WorkspaceId)
                .SingleOrDefaultAsync(cancellationToken);
            return workspace == Guid.Empty ? null : workspace;
        }

        return null;
    }

    private static bool TryClassifyProviderRoute(
        ControllerActionDescriptor descriptor,
        string method,
        out PublicFreeTierCapability capability)
    {
        capability = PublicFreeTierCapability.OtherProviderRoute;
        if (!HttpMethods.IsPost(method) && !HttpMethods.IsPut(method) && !HttpMethods.IsPatch(method))
            return false;

        var controller = descriptor.ControllerName;
        var action = descriptor.ActionName;
        var template = descriptor.AttributeRouteInfo?.Template ?? string.Empty;

        if (string.Equals(controller, "Chat", StringComparison.OrdinalIgnoreCase)
            && action is "SendMessage" or "StreamMessage" or "RegenerateMessage")
        {
            capability = PublicFreeTierCapability.TextChat;
            return true;
        }

        if (string.Equals(controller, "ImageGeneration", StringComparison.OrdinalIgnoreCase))
        {
            capability = PublicFreeTierCapability.ImageGeneration;
            return string.Equals(action, "Create", StringComparison.OrdinalIgnoreCase);
        }
        if (string.Equals(controller, "VoiceGeneration", StringComparison.OrdinalIgnoreCase))
        {
            capability = PublicFreeTierCapability.VoiceGeneration;
            return string.Equals(action, "Create", StringComparison.OrdinalIgnoreCase);
        }
        if (string.Equals(controller, "MusicGeneration", StringComparison.OrdinalIgnoreCase))
        {
            capability = PublicFreeTierCapability.MusicGeneration;
            return string.Equals(action, "Create", StringComparison.OrdinalIgnoreCase);
        }
        if (string.Equals(controller, "ResearchGeneration", StringComparison.OrdinalIgnoreCase))
        {
            capability = PublicFreeTierCapability.LowCostResearchLookup;
            return string.Equals(action, "Create", StringComparison.OrdinalIgnoreCase);
        }
        if (string.Equals(controller, "DocumentGeneration", StringComparison.OrdinalIgnoreCase)
            || string.Equals(controller, "PresentationGeneration", StringComparison.OrdinalIgnoreCase)
            || string.Equals(controller, "SocialGeneration", StringComparison.OrdinalIgnoreCase))
        {
            capability = PublicFreeTierCapability.OtherProviderRoute;
            return string.Equals(action, "Create", StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(controller, "GenerationJobs", StringComparison.OrdinalIgnoreCase)
            && (action.Contains("Create", StringComparison.OrdinalIgnoreCase)
                || action.Contains("Retry", StringComparison.OrdinalIgnoreCase)
                || action.Contains("Requeue", StringComparison.OrdinalIgnoreCase)))
        {
            capability = PublicFreeTierCapability.BackgroundProviderJob;
            return true;
        }

        if (template.Contains("/generate", StringComparison.OrdinalIgnoreCase)
            || template.Contains("/synthesize", StringComparison.OrdinalIgnoreCase))
        {
            capability = template.Contains("image", StringComparison.OrdinalIgnoreCase)
                ? PublicFreeTierCapability.ImageGeneration
                : template.Contains("voice", StringComparison.OrdinalIgnoreCase)
                    ? PublicFreeTierCapability.VoiceGeneration
                    : template.Contains("music", StringComparison.OrdinalIgnoreCase)
                        ? PublicFreeTierCapability.MusicGeneration
                        : template.Contains("movie", StringComparison.OrdinalIgnoreCase)
                            ? PublicFreeTierCapability.VideoGeneration
                            : PublicFreeTierCapability.OtherProviderRoute;
            return true;
        }

        if (string.Equals(controller, "MovieDirector", StringComparison.OrdinalIgnoreCase)
            && (action.Contains("Generate", StringComparison.OrdinalIgnoreCase)
                || action.Contains("Draft", StringComparison.OrdinalIgnoreCase)
                || action.Contains("Plan", StringComparison.OrdinalIgnoreCase)
                || action.Contains("Suggest", StringComparison.OrdinalIgnoreCase)))
        {
            capability = PublicFreeTierCapability.OtherProviderRoute;
            return true;
        }

        return false;
    }

    private static string BuildIdempotencyKey(
        ActionExecutingContext context,
        Guid userId,
        Guid workspaceId,
        PublicFreeTierCapability capability)
    {
        var clientKey = context.HttpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(clientKey))
        {
            foreach (var value in context.ActionArguments.Values)
            {
                if (TryReadStringProperty(value, "RequestId", out var requestId) && !string.IsNullOrWhiteSpace(requestId))
                {
                    clientKey = requestId;
                    break;
                }
            }
        }
        clientKey = string.IsNullOrWhiteSpace(clientKey) ? context.HttpContext.TraceIdentifier : clientKey.Trim();
        var material = string.Join('|', "public-free-v1", userId.ToString("N"), workspaceId.ToString("N"), capability,
            context.HttpContext.Request.Method, context.HttpContext.Request.Path.Value ?? string.Empty, clientKey);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private static string CompletionKey(string admissionKey, Guid reservationId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"undispatched|{admissionKey}|{reservationId:N}"))).ToLowerInvariant();

    private static ObjectResult Error(int status, string code, string message) => new(new { error = new { code, message } })
    {
        StatusCode = status,
    };

    private static bool TryRouteGuid(ActionExecutingContext context, string key, out Guid value)
    {
        value = Guid.Empty;
        return context.RouteData.Values.TryGetValue(key, out var raw) && TryGuid(raw, out value);
    }

    private static bool TryGuid(object? value, out Guid result)
    {
        if (value is Guid guid)
        {
            result = guid;
            return result != Guid.Empty;
        }
        return Guid.TryParse(value?.ToString(), out result) && result != Guid.Empty;
    }

    private static bool TryReadGuidProperty(object? value, string property, out Guid result)
    {
        result = Guid.Empty;
        var candidate = value?.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)?.GetValue(value);
        return TryGuid(candidate, out result);
    }

    private static bool TryReadStringProperty(object? value, string property, out string? result)
    {
        result = value?.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)?.GetValue(value) as string;
        return result is not null;
    }

    private sealed record ProviderFreeTierWorkspaceFacts(
        bool AccountIsActive,
        bool EmailConfirmed,
        bool WorkspaceIsActive,
        bool IsWorkspaceMember,
        string? PlanCode);
}
