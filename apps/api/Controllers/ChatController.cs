using System.Data;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using FileSettings = Taslim.Api.Files.FileOptions;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize]
[Route("api")]
public sealed class ChatController(
    TaslimDbContext db,
    WorkspaceAccessService access,
    IChatCompletionService completion,
    IAiModelRouter modelRouter,
    AiContextBuilder contextBuilder,
    AiChatCostEstimator chatCostEstimator,
    IUsageLedgerService usageLedger,
    IGenerationCostGuardrailService generationCostGuardrails,
    IUsageCostControl usageCostControl,
    IAiCostCalculator aiCostCalculator,
    IOptions<GenerationBudgetOptions> generationBudgetOptions,
    IOptions<Microsoft.AspNetCore.Mvc.JsonOptions> mvcJsonOptions,
    IFileStorageService fileStorage,
    IOptions<FileSettings> fileOptions,
    IOptions<IdentityOptions> identityOptions,
    IServiceScopeFactory scopeFactory,
    ILogger<ChatController> logger) : ControllerBase
{
    [HttpPost("workspaces/{workspaceId:guid}/conversations")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateConversation(Guid workspaceId, CreateConversationRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (!ModelState.IsValid) return ApiResults.Validation(this);
        if (!await access.IsMemberAsync(userId, workspaceId, cancellationToken)) return Forbid();

        if (request.ProjectId is not null)
        {
            var belongsToActiveProject = await db.Projects.AnyAsync(project => project.Id == request.ProjectId && project.WorkspaceId == workspaceId && project.Status == ProjectStatuses.Active, cancellationToken);
            if (!belongsToActiveProject) return ApiResults.Error(this, StatusCodes.Status404NotFound, "PROJECT_NOT_FOUND", "Project not found.");
        }

        var now = DateTime.UtcNow;
        var conversation = new Conversation
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            ProjectId = request.ProjectId,
            UserId = userId,
            Title = NormalizeTitle(request.Title) ?? "New chat",
            Status = ConversationStatus.Active,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Conversations.Add(conversation);
        await db.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(GetConversation), new { conversationId = conversation.Id }, ToDto(conversation));
    }

    [HttpGet("workspaces/{workspaceId:guid}/conversations")]
    public async Task<IActionResult> ListConversations(Guid workspaceId, [FromQuery] string? status, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (!await access.IsMemberAsync(userId, workspaceId, cancellationToken)) return Forbid();
        var requestedStatus = string.Equals(status, ConversationStatus.Archived.ToString(), StringComparison.OrdinalIgnoreCase)
            ? ConversationStatus.Archived : ConversationStatus.Active;
        var conversations = await db.Conversations.AsNoTracking()
            .Where(conversation => conversation.WorkspaceId == workspaceId && conversation.UserId == userId && conversation.Status == requestedStatus)
            .OrderByDescending(conversation => conversation.UpdatedAt)
            .Select(conversation => ToDto(conversation))
            .ToListAsync(cancellationToken);
        return Ok(conversations);
    }

    [HttpGet("conversations/{conversationId:guid}")]
    public async Task<IActionResult> GetConversation(Guid conversationId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out _)) return Unauthorized();
        var conversation = await FindAuthorizedConversation(conversationId, cancellationToken);
        return conversation is null
            ? ApiResults.Error(this, StatusCodes.Status404NotFound, "CONVERSATION_NOT_FOUND", "Conversation not found.")
            : Ok(ToDto(conversation));
    }

    [HttpGet("conversations/{conversationId:guid}/messages")]
    public async Task<IActionResult> GetMessages(Guid conversationId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out _)) return Unauthorized();
        var conversation = await FindAuthorizedConversation(conversationId, cancellationToken);
        if (conversation is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "CONVERSATION_NOT_FOUND", "Conversation not found.");
        var messages = (await db.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversationId && (message.Role == ChatMessageRole.User || message.Role == ChatMessageRole.Assistant))
            .OrderBy(message => message.Sequence)
            .ThenBy(message => message.CreatedAt)
            .ThenBy(message => message.Id)
            .ToListAsync(cancellationToken))
            .Select(message => ToMessageDto(message, string.Equals(message.ProviderKey, "mock", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return Ok(messages);
    }

    [HttpPatch("conversations/{conversationId:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RenameConversation(Guid conversationId, RenameConversationRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out _)) return Unauthorized();
        if (!ModelState.IsValid) return ApiResults.Validation(this);
        var conversation = await FindAuthorizedConversation(conversationId, cancellationToken);
        if (conversation is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "CONVERSATION_NOT_FOUND", "Conversation not found.");
        conversation.Title = NormalizeTitle(request.Title) ?? conversation.Title;
        conversation.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return Ok(ToDto(conversation));
    }

    [HttpPost("conversations/{conversationId:guid}/archive")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ArchiveConversation(Guid conversationId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out _)) return Unauthorized();
        var conversation = await FindAuthorizedConversation(conversationId, cancellationToken);
        if (conversation is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "CONVERSATION_NOT_FOUND", "Conversation not found.");
        conversation.Status = ConversationStatus.Archived;
        conversation.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return Ok(ToDto(conversation));
    }

    [HttpDelete("conversations/{conversationId:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConversation(Guid conversationId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out _)) return Unauthorized();
        var conversation = await FindAuthorizedConversation(conversationId, cancellationToken);
        if (conversation is null) return ApiResults.Error(this, StatusCodes.Status404NotFound, "CONVERSATION_NOT_FOUND", "Conversation not found.");

        // Preserve file bytes and usage records. Chat-message relationships cascade and usage
        // references are set to null by the existing relational configuration.
        db.Conversations.Remove(conversation);
        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    [HttpPost("conversations/{conversationId:guid}/messages/{messageId:guid}/regenerate")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Chat)]
    public async Task RegenerateMessage(Guid conversationId, Guid messageId, RegenerateMessageRequest request, CancellationToken cancellationToken)
    {
        // The principal is resolved before any streaming header is written: once the 200 and the
        // event-stream content type are on the wire, the response can no longer carry a 401.
        if (!TryGetUserId(out _))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache, no-transform";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.Append("X-Accel-Buffering", "no");

        if (!ModelState.IsValid)
        {
            await WriteEventAsync("message.failed", new { code = "VALIDATION_ERROR", message = "The regeneration request is invalid." }, cancellationToken);
            return;
        }

        var conversation = await FindAuthorizedConversation(conversationId, cancellationToken);
        if (conversation is null)
        {
            await WriteEventAsync("message.failed", new { code = "CONVERSATION_NOT_FOUND", message = "Conversation not found." }, cancellationToken);
            return;
        }
        if (conversation.Status == ConversationStatus.Archived)
        {
            await WriteEventAsync("message.failed", new { code = "CONVERSATION_ARCHIVED", message = "Archived conversations cannot receive new messages." }, cancellationToken);
            return;
        }

        var assistant = await db.ChatMessages.FirstOrDefaultAsync(message =>
            message.Id == messageId &&
            message.ConversationId == conversationId &&
            message.Role == ChatMessageRole.Assistant &&
            message.Status == ChatMessageStatus.Completed,
            cancellationToken);
        if (assistant is null)
        {
            await WriteEventAsync("message.failed", new { code = "MESSAGE_NOT_REGENERABLE", message = "Only a completed assistant response can be regenerated." }, cancellationToken);
            return;
        }

        var requestId = request.RequestId.Trim();
        var existingRequest = await db.ChatMessages.AsNoTracking().FirstOrDefaultAsync(message =>
            message.ConversationId == conversationId && message.RequestId == requestId,
            cancellationToken);
        var existingRequestBelongsToTurn = await RequestBelongsToRegenerationTurnAsync(conversationId, assistant.Id, assistant.Sequence, existingRequest, cancellationToken);
        if (existingRequest is not null && !existingRequestBelongsToTurn)
        {
            await WriteEventAsync("message.failed", new { code = "REQUEST_ID_REUSED", message = "That regeneration request cannot be reused for a different response." }, cancellationToken);
            return;
        }

        var targetWasSuperseded = !existingRequestBelongsToTurn && await db.ChatMessages.AnyAsync(message =>
            message.ConversationId == conversationId &&
            (message.Role == ChatMessageRole.User || (message.Role == ChatMessageRole.Assistant && message.Status == ChatMessageStatus.Completed)) &&
            message.Sequence > assistant.Sequence,
            cancellationToken);
        if (targetWasSuperseded)
        {
            await WriteEventAsync("message.failed", new { code = "MESSAGE_NOT_REGENERABLE", message = "Regenerate the latest response before continuing the conversation." }, cancellationToken);
            return;
        }

        var sourceUser = await db.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversationId && message.Role == ChatMessageRole.User && message.Sequence < assistant.Sequence)
            .OrderByDescending(message => message.Sequence)
            .FirstOrDefaultAsync(cancellationToken);
        if (sourceUser is null)
        {
            await WriteEventAsync("message.failed", new { code = "MESSAGE_NOT_REGENERABLE", message = "The source message for this response is unavailable." }, cancellationToken);
            return;
        }

        await StreamRegenerationAsync(conversation, sourceUser, assistant.Id, assistant.Sequence, requestId, cancellationToken);
    }

    private async Task StreamRegenerationAsync(Conversation conversation, ChatMessage sourceUser, Guid replacedAssistantId, long replacedAssistantSequence, string requestId, CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        var sessionStamp = CurrentSecurityStamp();
        ChatMessage? assistant = null;
        UsageTransaction? usageTransaction = null;
        var persisted = false;
        var providerMayHaveDispatched = false;
        AiUsageMetadata? providerReceipt = null;
        var isNewAssistantRow = false;
        try
        {
            var existing = await db.ChatMessages.FirstOrDefaultAsync(message => message.ConversationId == conversation.Id && message.RequestId == requestId, cancellationToken);
            if (existing is not null)
            {
                // The controller's earlier lookup may have observed no row, then another request
                // may have claimed this ID for a different turn before this second read. Reuse
                // the same ownership fence as the unique-index collision path before inspecting
                // or claiming the row's state.
                if (!await RequestBelongsToRegenerationTurnAsync(conversation.Id, replacedAssistantId, replacedAssistantSequence, existing, cancellationToken))
                {
                    await WriteEventAsync("message.failed", new { code = "REQUEST_ID_REUSED", message = "That regeneration request cannot be reused for a different response." }, cancellationToken);
                    return;
                }
                if (existing.Status == ChatMessageStatus.Completed)
                {
                    var completed = new SendMessageResponse(ToDto(conversation), ToMessageDto(sourceUser), ToMessageDto(existing, string.Equals(existing.ProviderKey, "mock", StringComparison.OrdinalIgnoreCase)));
                    await WriteReplayAsync(completed, cancellationToken);
                    return;
                }
                if (existing.Status == ChatMessageStatus.Pending)
                {
                    await WriteEventAsync("message.failed", new { code = "MESSAGE_IN_PROGRESS", message = "That regeneration is already in progress." }, cancellationToken);
                    return;
                }

                if (!await CanGenerateForStoredTurnAsync(sourceUser.Id, cancellationToken))
                {
                    await WriteEventAsync("message.failed", new { code = ProviderUnavailableCode, message = ProviderUnavailableMessage }, cancellationToken);
                    return;
                }
                var claimed = await TryClaimFailedAssistantAsync(existing.Id, cancellationToken);
                if (!claimed)
                {
                    await WriteEventAsync("message.failed", new { code = "MESSAGE_IN_PROGRESS", message = "That regeneration is already in progress." }, cancellationToken);
                    return;
                }
                await db.Entry(existing).ReloadAsync(cancellationToken);
                assistant = existing;
                ResetAssistantForRetry(assistant);
            }
            else
            {
                // Ordinary sends reserve their pair atomically. Reserve the regeneration slot with
                // the same compare-and-swap order, then recheck admission: a send that won after
                // the initial check must not leave this older turn's answer after the newer turn.
                if (!await CanGenerateForStoredTurnAsync(sourceUser.Id, cancellationToken))
                {
                    await WriteEventAsync("message.failed", new { code = ProviderUnavailableCode, message = ProviderUnavailableMessage }, cancellationToken);
                    return;
                }
                var assistantSequence = await ReserveNextMessageSequenceAsync(conversation.Id, cancellationToken);
                var targetWasSuperseded = await db.ChatMessages.AnyAsync(message =>
                    message.ConversationId == conversation.Id &&
                    (message.Role == ChatMessageRole.User || (message.Role == ChatMessageRole.Assistant && message.Status == ChatMessageStatus.Completed)) &&
                    message.Sequence > replacedAssistantSequence,
                    cancellationToken);
                if (targetWasSuperseded)
                {
                    await WriteEventAsync("message.failed", new { code = "MESSAGE_NOT_REGENERABLE", message = "Regenerate the latest response before continuing the conversation." }, cancellationToken);
                    return;
                }

                conversation.NextMessageSequence = assistantSequence;
                db.Entry(conversation).Property(item => item.NextMessageSequence).IsModified = false;
                assistant = new ChatMessage
                {
                    Id = Guid.NewGuid(),
                    ConversationId = conversation.Id,
                    RequestId = requestId,
                    RegenerationTargetMessageId = replacedAssistantId,
                    Role = ChatMessageRole.Assistant,
                    Content = string.Empty,
                    Status = ChatMessageStatus.Pending,
                    CreatedAt = DateTime.UtcNow,
                    Sequence = assistantSequence,
                };
                db.ChatMessages.Add(assistant);
                isNewAssistantRow = true;
            }

            conversation.UpdatedAt = DateTime.UtcNow;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException) when (isNewAssistantRow)
            {
                // The unique request-ID index is the cross-process claim fence. Another request
                // may have inserted the same ID after our lookup; report that persisted row's state
                // instead of failing it as a provider error or trying to persist our losing row.
                var winner = await db.ChatMessages.AsNoTracking()
                    .FirstOrDefaultAsync(message => message.ConversationId == conversation.Id && message.RequestId == requestId, CancellationToken.None);
                if (winner is null) throw;
                if (assistant is not null) db.Entry(assistant).State = EntityState.Detached;
                await WriteExistingRegenerationStateAsync(conversation, sourceUser, replacedAssistantId, replacedAssistantSequence, winner, CancellationToken.None);
                return;
            }
            var context = await BuildContextAsync(conversation, sourceUser.Id, cancellationToken, sourceUser.Sequence, deferImageReadback: true);
            usageTransaction = await BeginUsageAsync(conversation, requestId, context, cancellationToken);
            context = await HydrateImageAttachmentsAsync(conversation.Id, sourceUser.Id, context, cancellationToken);
            StartStreamingResponse();
            await EnsureStreamAuthorizationAsync(userId, conversation.WorkspaceId, sessionStamp, cancellationToken);
            await WriteEventAsync("message.started", new { conversation = ToDto(conversation), userMessage = ToMessageDto(sourceUser), assistantMessage = ToMessageDto(assistant) }, cancellationToken);

            providerMayHaveDispatched = true;
            var result = await StreamAuthorizedAsync(conversation, context, userId, sessionStamp, receipt => providerReceipt = receipt,
                (delta, token) => WriteEventAsync("message.delta", new { messageId = assistant.Id, delta }, token),
                cancellationToken);
            await FinalizeAuthorizedStreamAsync(conversation, assistant, userId, sessionStamp, usageTransaction, result, cancellationToken);
            persisted = true;
            if (!await access.IsSessionMemberAsync(userId, conversation.WorkspaceId, sessionStamp, cancellationToken))
                throw new ChatStreamAuthorizationRevokedException(result.Usage);
            await WriteEventAsync("message.completed", new SendMessageResponse(ToDto(conversation), ToMessageDto(sourceUser), ToMessageDto(assistant, result.Usage.IsTestResponse)), cancellationToken);
        }
        catch (ChatStreamCommitOutcomeUnknownException exception)
        {
            logger.LogError(exception, "Chat settlement could not be verified. UsageId={UsageId}; TraceId={TraceId}", usageTransaction?.Id, HttpContext.TraceIdentifier);
        }
        catch (ChatStreamAuthorizationRevokedException exception)
        {
            if (!persisted && assistant is not null)
            {
                await PersistRegenerationFailureAsync(conversation, assistant);
                await RecordInterruptedUsageAsync(usageTransaction, "CHAT_STREAM_ACCESS_REVOKED", providerReceipt ?? exception.Usage, providerMayHaveDispatched);
                logger.LogInformation("Chat regeneration stopped after stream authorization changed. ConversationId={ConversationId}; TraceId={TraceId}", conversation.Id, HttpContext.TraceIdentifier);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested)
        {
            if (!persisted && assistant is not null)
            {
                await PersistRegenerationFailureAsync(conversation, assistant);
                await RecordInterruptedUsageAsync(usageTransaction, UsageFailureCodes.FromException(new OperationCanceledException()), providerReceipt, providerMayHaveDispatched);
                logger.LogInformation("Chat regeneration cancelled. ConversationId={ConversationId}; TraceId={TraceId}", conversation.Id, HttpContext.TraceIdentifier);
            }
        }
        catch (FileContentUnavailableException)
        {
            if (!persisted && assistant is not null)
            {
                await PersistRegenerationFailureAsync(conversation, assistant);
                if (usageTransaction is not null)
                    await usageLedger.FailAsync(usageTransaction, "ATTACHMENT_CONTENT_UNAVAILABLE", cancellationToken: CancellationToken.None);
            }
            try
            {
                if (!Response.HasStarted)
                {
                    Response.Clear();
                    Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                    await Response.WriteAsJsonAsync(new ErrorEnvelope(new ErrorBody("ATTACHMENT_CONTENT_UNAVAILABLE", AttachmentContentFailureMessage)), CancellationToken.None);
                }
                else
                {
                    await WriteEventAsync("message.failed", new { code = "ATTACHMENT_CONTENT_UNAVAILABLE", message = AttachmentContentFailureMessage }, CancellationToken.None);
                }
            }
            catch { /* client disconnected */ }
        }
        catch (ChatSpendAdmissionException exception)
        {
            if (!persisted && assistant is not null)
                await PersistRegenerationFailureAsync(conversation, assistant);
            if (!Response.HasStarted)
            {
                Response.Clear();
                Response.StatusCode = exception.StatusCode;
                await Response.WriteAsJsonAsync(new ErrorEnvelope(new ErrorBody(exception.Code, exception.Message)), CancellationToken.None);
            }
            else
            {
                try { await WriteEventAsync("message.failed", new { code = exception.Code, message = exception.Message }, CancellationToken.None); } catch { /* client disconnected */ }
            }
        }
        catch (Exception exception)
        {
            if (!persisted && assistant is not null)
            {
                await PersistRegenerationFailureAsync(conversation, assistant);
                var receipt = providerReceipt ?? (exception as AiProviderException)?.Usage;
                if (usageTransaction is not null && !ShouldRetainUnknownPaidReservation(usageTransaction, providerMayHaveDispatched, receipt))
                    await usageLedger.FailAsync(usageTransaction, UsageFailureCodes.FromException(exception), usage: receipt, cancellationToken: CancellationToken.None);
                LogGenerationFailure(exception, conversation.Id);
            }
            try
            {
                if (!Response.HasStarted) StartStreamingResponse();
                await WriteEventAsync("message.failed", new { code = "AI_GENERATION_FAILED", message = "Taslim could not regenerate a response right now." }, CancellationToken.None);
            }
            catch { /* client disconnected */ }
        }
    }

    private async Task<bool> RequestBelongsToRegenerationTurnAsync(Guid conversationId, Guid replacedAssistantId, long replacedAssistantSequence, ChatMessage? requestRow, CancellationToken cancellationToken)
    {
        if (requestRow is null || requestRow.Role != ChatMessageRole.Assistant) return false;
        // A completed request may be replayed against its own persisted winning assistant. Permit
        // that exact row identity as well as the original target.
        if (requestRow.Id == replacedAssistantId) return true;
        if (requestRow.RegenerationTargetMessageId is Guid targetId) return targetId == replacedAssistantId;
        // Older rows did not record which assistant within the turn was targeted.
        if (requestRow.Sequence <= replacedAssistantSequence) return false;
        // A completed/failed retry may follow a later user turn, but no user row may separate the
        // requested assistant from the claimed regeneration row.
        return !await db.ChatMessages.AnyAsync(message =>
            message.ConversationId == conversationId &&
            message.Role == ChatMessageRole.User &&
            message.Sequence > replacedAssistantSequence &&
            message.Sequence < requestRow.Sequence,
            cancellationToken);
    }

    private async Task WriteExistingRegenerationStateAsync(Conversation conversation, ChatMessage sourceUser, Guid replacedAssistantId, long replacedAssistantSequence, ChatMessage existing, CancellationToken cancellationToken)
    {
        if (!await RequestBelongsToRegenerationTurnAsync(conversation.Id, replacedAssistantId, replacedAssistantSequence, existing, cancellationToken))
        {
            await WriteEventAsync("message.failed", new { code = "REQUEST_ID_REUSED", message = "That regeneration request cannot be reused for a different response." }, cancellationToken);
            return;
        }
        if (existing.Status == ChatMessageStatus.Completed)
        {
            var completed = new SendMessageResponse(ToDto(conversation), ToMessageDto(sourceUser), ToMessageDto(existing, string.Equals(existing.ProviderKey, "mock", StringComparison.OrdinalIgnoreCase)));
            await WriteReplayAsync(completed, cancellationToken);
            return;
        }
        if (existing.Status == ChatMessageStatus.Pending)
        {
            await WriteEventAsync("message.failed", new { code = "MESSAGE_IN_PROGRESS", message = "That regeneration is already in progress." }, cancellationToken);
            return;
        }
        await WriteEventAsync("message.failed", new { code = "AI_GENERATION_FAILED", message = "The existing regeneration failed; retry it using the same request ID." }, cancellationToken);
    }

    [HttpPost("conversations/{conversationId:guid}/messages")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Chat)]
    public async Task<IActionResult> SendMessage(Guid conversationId, SendMessageRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out _)) return Unauthorized();
        if (!ModelState.IsValid) return ApiResults.Validation(this, "Please enter a message.");
        var prepared = await PrepareMessageAsync(conversationId, request, cancellationToken);
        if (prepared.Error is not null) return prepared.Error;
        if (prepared.ExistingResult is not null) return Ok(prepared.ExistingResult);

        UsageTransaction? usage = null;
        var providerMayHaveDispatched = false;
        try
        {
            var context = await BuildContextAsync(prepared.Conversation!, prepared.UserMessage!.Id, cancellationToken, deferImageReadback: true);
            usage = await BeginUsageAsync(prepared, context, cancellationToken);
            context = await HydrateImageAttachmentsAsync(prepared.Conversation!.Id, prepared.UserMessage!.Id, context, cancellationToken);
            providerMayHaveDispatched = true;
            var result = await completion.CompleteAsync(context, cancellationToken);
            PersistSuccess(prepared, result);
            if (!ShouldRetainUnknownPaidReservation(usage, providerMayHaveDispatched, result.Usage))
                await usageLedger.CompleteAsync(usage, result.Usage, cancellationToken);
            else
                await db.SaveChangesAsync(cancellationToken);
            return Ok(new SendMessageResponse(ToDto(prepared.Conversation!), ToMessageDto(prepared.UserMessage!), ToMessageDto(prepared.AssistantMessage!, result.Usage.IsTestResponse)));
        }
        catch (FileContentUnavailableException)
        {
            await PersistFailureAsync(prepared, new FileContentUnavailableException());
            if (usage is not null) await usageLedger.FailAsync(usage, "ATTACHMENT_CONTENT_UNAVAILABLE", cancellationToken: CancellationToken.None);
            return AttachmentContentFailure();
        }
        catch (ChatSpendAdmissionException exception)
        {
            await PersistFailureAsync(prepared, exception);
            return ApiResults.Error(this, exception.StatusCode, exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await PersistFailureAsync(prepared, exception);
            var receipt = (exception as AiProviderException)?.Usage;
            if (usage is not null && !ShouldRetainUnknownPaidReservation(usage, providerMayHaveDispatched, receipt))
                await usageLedger.FailAsync(usage, UsageFailureCodes.FromException(exception), usage: receipt, cancellationToken: CancellationToken.None);
            LogGenerationFailure(exception, prepared.Conversation!.Id);
            return GenerationFailure();
        }
        catch (OperationCanceledException exception)
        {
            await PersistFailureAsync(prepared, exception);
            if (usage is not null && !ShouldRetainUnknownPaidReservation(usage, providerMayHaveDispatched, null))
                await usageLedger.CancelAsync(usage, UsageFailureCodes.FromException(exception), CancellationToken.None);
            throw;
        }
    }

    [HttpPost("conversations/{conversationId:guid}/messages/stream")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Chat)]
    public async Task StreamMessage(Guid conversationId, SendMessageRequest request, CancellationToken cancellationToken)
    {
        // The principal is resolved before any streaming header is written: once the 200 and the
        // event-stream content type are on the wire, the response can no longer carry a 401.
        if (!TryGetUserId(out _))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!ModelState.IsValid)
        {
            StartStreamingResponse();
            await WriteEventAsync("message.failed", new { code = "VALIDATION_ERROR", message = "Please enter a message." }, cancellationToken);
            return;
        }

        PreparedChat? prepared = null;
        UsageTransaction? usageTransaction = null;
        var persisted = false;
        var providerMayHaveDispatched = false;
        AiUsageMetadata? providerReceipt = null;
        var userId = GetUserId();
        var sessionStamp = CurrentSecurityStamp();
        try
        {
            prepared = await PrepareMessageAsync(conversationId, request, cancellationToken);
            if (prepared.Error is not null)
            {
                StartStreamingResponse();
                await WriteEventAsync("message.failed", ErrorData(prepared.Error), cancellationToken);
                return;
            }

            if (prepared.ExistingResult is not null)
            {
                StartStreamingResponse();
                await WriteReplayAsync(prepared.ExistingResult, cancellationToken);
                return;
            }

            var context = await BuildContextAsync(prepared.Conversation!, prepared.UserMessage!.Id, cancellationToken, deferImageReadback: true);
            usageTransaction = await BeginUsageAsync(prepared, context, cancellationToken);
            context = await HydrateImageAttachmentsAsync(prepared.Conversation!.Id, prepared.UserMessage!.Id, context, cancellationToken);
            StartStreamingResponse();
            await EnsureStreamAuthorizationAsync(userId, prepared.Conversation!.WorkspaceId, sessionStamp, cancellationToken);
            await WriteEventAsync("message.started", new
            {
                conversation = ToDto(prepared.Conversation!),
                userMessage = ToMessageDto(prepared.UserMessage!),
                assistantMessage = ToMessageDto(prepared.AssistantMessage!),
            }, cancellationToken);

            providerMayHaveDispatched = true;
            var result = await StreamAuthorizedAsync(prepared.Conversation!, context, userId, sessionStamp, receipt => providerReceipt = receipt,
                (delta, token) => WriteEventAsync("message.delta", new { messageId = prepared.AssistantMessage!.Id, delta }, token),
                cancellationToken);
            await FinalizeAuthorizedStreamAsync(prepared.Conversation!, prepared.AssistantMessage!, userId, sessionStamp, usageTransaction, result, cancellationToken);
            persisted = true;
            if (!await access.IsSessionMemberAsync(userId, prepared.Conversation!.WorkspaceId, sessionStamp, cancellationToken))
                throw new ChatStreamAuthorizationRevokedException(result.Usage);
            var finalResponse = new SendMessageResponse(ToDto(prepared.Conversation!), ToMessageDto(prepared.UserMessage!), ToMessageDto(prepared.AssistantMessage!, result.Usage.IsTestResponse));
            await WriteEventAsync("message.completed", finalResponse, cancellationToken);
        }
        catch (ChatStreamCommitOutcomeUnknownException exception)
        {
            logger.LogError(exception, "Chat settlement could not be verified. UsageId={UsageId}; TraceId={TraceId}", usageTransaction?.Id, HttpContext.TraceIdentifier);
        }
        catch (ChatStreamAuthorizationRevokedException exception)
        {
            if (!persisted && prepared is not null && prepared.ExistingResult is null)
            {
                await PersistFailureAsync(prepared, exception);
                await RecordInterruptedUsageAsync(usageTransaction, "CHAT_STREAM_ACCESS_REVOKED", providerReceipt ?? exception.Usage, providerMayHaveDispatched);
                logger.LogInformation("Chat generation stopped after stream authorization changed. ConversationId={ConversationId}; TraceId={TraceId}", prepared.Conversation!.Id, HttpContext.TraceIdentifier);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested)
        {
            if (!persisted && prepared is not null && prepared.ExistingResult is null)
            {
                await PersistFailureAsync(prepared, new AiGenerationException("The generation request was cancelled."));
                await RecordInterruptedUsageAsync(usageTransaction, UsageFailureCodes.FromException(new OperationCanceledException()), providerReceipt, providerMayHaveDispatched);
                logger.LogInformation("Chat generation cancelled. ConversationId={ConversationId}; TraceId={TraceId}", prepared.Conversation!.Id, HttpContext.TraceIdentifier);
            }
        }
        catch (FileContentUnavailableException)
        {
            if (!persisted && prepared is not null && prepared.ExistingResult is null)
            {
                await PersistFailureAsync(prepared, new FileContentUnavailableException());
                if (usageTransaction is not null) await usageLedger.FailAsync(usageTransaction, "ATTACHMENT_CONTENT_UNAVAILABLE", cancellationToken: CancellationToken.None);
            }
            try
            {
                if (!Response.HasStarted) StartStreamingResponse();
                await WriteEventAsync("message.failed", new { code = "ATTACHMENT_CONTENT_UNAVAILABLE", message = AttachmentContentFailureMessage }, CancellationToken.None);
            }
            catch { /* client disconnected */ }
        }
        catch (ChatSpendAdmissionException exception)
        {
            if (!persisted && prepared is not null && prepared.ExistingResult is null)
                await PersistFailureAsync(prepared, exception);
            if (!Response.HasStarted)
            {
                Response.Clear();
                Response.StatusCode = exception.StatusCode;
                await Response.WriteAsJsonAsync(new ErrorEnvelope(new ErrorBody(exception.Code, exception.Message)), CancellationToken.None);
            }
            else
            {
                try { await WriteEventAsync("message.failed", new { code = exception.Code, message = exception.Message }, CancellationToken.None); } catch { /* client disconnected */ }
            }
        }
        catch (Exception exception)
        {
            if (!persisted && prepared is not null && prepared.ExistingResult is null)
            {
                await PersistFailureAsync(prepared, exception);
                var receipt = providerReceipt ?? (exception as AiProviderException)?.Usage;
                if (usageTransaction is not null && !ShouldRetainUnknownPaidReservation(usageTransaction, providerMayHaveDispatched, receipt))
                    await usageLedger.FailAsync(usageTransaction, UsageFailureCodes.FromException(exception), usage: receipt, cancellationToken: CancellationToken.None);
                LogGenerationFailure(exception, prepared.Conversation!.Id);
            }
            try
            {
                if (!Response.HasStarted) StartStreamingResponse();
                await WriteEventAsync("message.failed", new { code = "AI_GENERATION_FAILED", message = "Taslim could not generate a response right now. Your message was saved." }, CancellationToken.None);
            }
            catch { /* client disconnected */ }
        }
    }

    private async Task WriteReplayAsync(SendMessageResponse replay, CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        var workspaceId = replay.Conversation.WorkspaceId;
        var stamp = CurrentSecurityStamp();
        await EnsureStreamAuthorizationAsync(userId, workspaceId, stamp, cancellationToken);
        await WriteEventAsync("message.started", new { conversation = replay.Conversation, userMessage = replay.UserMessage, assistantMessage = replay.AssistantMessage }, cancellationToken);
        if (replay.AssistantMessage.Status != ChatMessageStatus.Completed.ToString())
        {
            await WriteEventAsync("message.failed", new { code = "AI_GENERATION_FAILED", message = "Taslim could not generate a response right now." }, cancellationToken);
            return;
        }

        await EnsureStreamAuthorizationAsync(userId, workspaceId, stamp, cancellationToken);
        await WriteEventAsync("message.delta", new { messageId = replay.AssistantMessage.Id, delta = replay.AssistantMessage.Content }, cancellationToken);
        await EnsureStreamAuthorizationAsync(userId, workspaceId, stamp, cancellationToken);
        await WriteEventAsync("message.completed", replay, cancellationToken);
    }

    private string? CurrentSecurityStamp() => User.FindFirstValue(identityOptions.Value.ClaimsIdentity.SecurityStampClaimType);

    private async Task EnsureStreamAuthorizationAsync(Guid userId, Guid workspaceId, string? sessionStamp, CancellationToken cancellationToken)
    {
        if (!await access.IsSessionMemberAsync(userId, workspaceId, sessionStamp, cancellationToken))
            throw new ChatStreamAuthorizationRevokedException(null);
    }

    private async Task<AiGenerationResult> StreamAuthorizedAsync(
        Conversation conversation,
        AiChatRequest context,
        Guid userId,
        string? sessionStamp,
        Action<AiUsageMetadata> recordReceipt,
        Func<string, CancellationToken, Task> emitDeltaAsync,
        CancellationToken requestCancellationToken)
    {
        var traceId = HttpContext.TraceIdentifier;
        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(requestCancellationToken, HttpContext.RequestAborted);
        using var monitorCancellation = new CancellationTokenSource();
        await using var authorizationScope = scopeFactory.CreateAsyncScope();
        var streamAccess = authorizationScope.ServiceProvider.GetRequiredService<WorkspaceAccessService>();
        using var accessCheckGate = new SemaphoreSlim(1, 1);
        var authorizationRevoked = 0;
        AiUsageMetadata? usage = null;
        var content = new StringBuilder();
        var monitorTask = Task.CompletedTask;

        void CancelForRevocation()
        {
            if (Interlocked.Exchange(ref authorizationRevoked, 1) != 0) return;
            try { streamCancellation.Cancel(); } catch (AggregateException) { /* cancellation still reached registered observers */ }
        }

        async Task<bool> RevalidateAsync(CancellationToken token)
        {
            await accessCheckGate.WaitAsync(token);
            try { return await streamAccess.IsSessionMemberAsync(userId, conversation.WorkspaceId, sessionStamp, token); }
            finally { accessCheckGate.Release(); }
        }

        async Task MonitorAuthorizationAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(monitorCancellation.Token))
                {
                    bool authorized;
                    try { authorized = await RevalidateAsync(monitorCancellation.Token); }
                    catch (OperationCanceledException) when (monitorCancellation.IsCancellationRequested) { return; }
                    catch
                    {
                        CancelForRevocation();
                        logger.LogInformation("Chat stream stopped because authorization could not be revalidated. ConversationId={ConversationId}; TraceId={TraceId}", conversation.Id, traceId);
                        return;
                    }
                    if (authorized) continue;
                    CancelForRevocation();
                    return;
                }
            }
            catch (OperationCanceledException) when (monitorCancellation.IsCancellationRequested) { }
        }

        try
        {
            if (!await RevalidateAsync(requestCancellationToken))
            {
                CancelForRevocation();
                throw new ChatStreamAuthorizationRevokedException(null);
            }
            monitorTask = MonitorAuthorizationAsync();
            try
            {
                await foreach (var item in completion.StreamAsync(context, streamCancellation.Token).WithCancellation(streamCancellation.Token))
                {
                    if (item is AiMessageCompleted completed)
                    {
                        usage = completed.Usage;
                        recordReceipt(usage);
                    }
                    if (!await RevalidateAsync(requestCancellationToken) || Volatile.Read(ref authorizationRevoked) != 0)
                    {
                        CancelForRevocation();
                        throw new ChatStreamAuthorizationRevokedException(usage);
                    }
                    if (item is AiMessageDelta delta && !string.IsNullOrEmpty(delta.Delta))
                    {
                        content.Append(delta.Delta);
                        await emitDeltaAsync(delta.Delta, streamCancellation.Token);
                    }
                }

                if (!await RevalidateAsync(requestCancellationToken))
                {
                    CancelForRevocation();
                    throw new ChatStreamAuthorizationRevokedException(usage);
                }
            }
            catch (OperationCanceledException) when (Volatile.Read(ref authorizationRevoked) != 0)
            {
                throw new ChatStreamAuthorizationRevokedException(usage);
            }
        }
        finally
        {
            monitorCancellation.Cancel();
            await monitorTask;
        }

        // The monitor can cancel while the final provider move completes normally.
        if (Volatile.Read(ref authorizationRevoked) != 0) throw new ChatStreamAuthorizationRevokedException(usage);
        streamCancellation.Token.ThrowIfCancellationRequested();
        if (usage is null) throw new AiGenerationException("AI response did not complete.");
        return new AiGenerationResult(content.ToString(), usage);
    }

    private async Task FinalizeAuthorizedStreamAsync(
        Conversation conversation, ChatMessage assistant, Guid userId, string? sessionStamp,
        UsageTransaction usageTransaction, AiGenerationResult result, CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, HttpContext.RequestAborted);
        var token = request.Token;
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await CommitAuthorizedStreamAsync(conversation, assistant, userId, sessionStamp, usageTransaction, result, token);
                return;
            }
            catch (Exception error) when (IsSerializationFailure(error))
            {
                // PostgreSQL aborted this attempt. SaveChanges accepted the tracked values before
                // COMMIT, so restore all three rows before applying the same provider receipt again.
                try
                {
                    var assistantEntry = db.Entry(assistant);
                    var conversationEntry = db.Entry(conversation);
                    var usageEntry = db.Entry(usageTransaction);
                    await assistantEntry.ReloadAsync(CancellationToken.None);
                    await conversationEntry.ReloadAsync(CancellationToken.None);
                    await usageEntry.ReloadAsync(CancellationToken.None);
                    if (assistantEntry.State == EntityState.Detached || conversationEntry.State == EntityState.Detached
                        || usageEntry.State == EntityState.Detached || assistant.Status != ChatMessageStatus.Pending
                        || usageTransaction.Status != UsageTransactionStatus.Pending)
                        throw new InvalidOperationException("Chat settlement requires reconciliation.");
                }
                catch (Exception verificationError) { throw new ChatStreamCommitOutcomeUnknownException(verificationError); }
                if (attempt >= maxAttempts) throw;
                await Task.Delay(Random.Shared.Next(10, 31) * attempt, token);
            }
        }
    }

    private static bool IsSerializationFailure(Exception error)
    {
        // A statement failure may pass through EF's update and execution-strategy wrappers.
        while ((error is DbUpdateException or InvalidOperationException) && error.InnerException is { } cause)
            error = cause;
        return error is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure };
    }

    private async Task CommitAuthorizedStreamAsync(
        Conversation conversation, ChatMessage assistant, Guid userId, string? sessionStamp,
        UsageTransaction usageTransaction, AiGenerationResult result, CancellationToken token)
    {
        var commitStarted = false;
        var retainReservation = ShouldRetainUnknownPaidReservation(usageTransaction, providerMayHaveDispatched: true, result.Usage);
        await using var finalization = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        try
        {
            if (!await access.IsSessionMemberAsync(userId, conversation.WorkspaceId, sessionStamp, token))
                throw new ChatStreamAuthorizationRevokedException(result.Usage);
            PersistAssistantSuccess(conversation, assistant, result);
            await db.SaveChangesAsync(CancellationToken.None);
            // A concurrent turn may have advanced the conversation while the provider was running.
            await db.Conversations
                .Where(item => item.Id == conversation.Id && (item.LastMessageAt == null || item.LastMessageAt < assistant.CreatedAt))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.LastMessageAt, assistant.CreatedAt), CancellationToken.None);
            await db.Entry(conversation).ReloadAsync(CancellationToken.None);
            if (!retainReservation)
                await usageLedger.CompleteAsync(usageTransaction, result.Usage, CancellationToken.None);
            token.ThrowIfCancellationRequested();
            commitStarted = true;
            await finalization.CommitAsync(CancellationToken.None);
        }
        catch (Exception error)
        {
            try { await finalization.RollbackAsync(CancellationToken.None); } catch { /* preserve the original failure */ }
            if (IsSerializationFailure(error)) throw;
            if (commitStarted)
            {
                // A lost commit acknowledgement must never downgrade a durably completed response.
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var verification = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                    var resultState = await verification.UsageTransactions.AsNoTracking()
                        .Where(item => item.Id == usageTransaction.Id)
                        .Select(item => new
                        {
                            item.Status,
                            AssistantCompleted = verification.ChatMessages.Any(message =>
                                message.Id == assistant.Id && message.ConversationId == conversation.Id
                                && message.Status == ChatMessageStatus.Completed),
                        }).SingleAsync(CancellationToken.None);
                    if (resultState.AssistantCompleted
                        && (resultState.Status == UsageTransactionStatus.Completed
                            || (retainReservation && resultState.Status == UsageTransactionStatus.Pending))) return;
                    if (resultState.Status != UsageTransactionStatus.Pending || resultState.AssistantCompleted)
                        throw new InvalidOperationException("Chat settlement requires reconciliation.");
                }
                catch (Exception verificationError) { throw new ChatStreamCommitOutcomeUnknownException(verificationError); }
            }
            try { await db.Entry(usageTransaction).ReloadAsync(CancellationToken.None); }
            catch (Exception verificationError) { throw new ChatStreamCommitOutcomeUnknownException(verificationError); }
            throw;
        }
    }

    private async Task RecordInterruptedUsageAsync(
        UsageTransaction? usageTransaction,
        string reason,
        AiUsageMetadata? usage,
        bool providerMayHaveDispatched)
    {
        if (usageTransaction is null) return;
        if (ShouldRetainUnknownPaidReservation(usageTransaction, providerMayHaveDispatched, usage))
        {
            logger.LogWarning("Chat provider spend remains reserved because no trusted final cost receipt is available. TransactionId={TransactionId}; ConversationId={ConversationId}",
                usageTransaction.Id, usageTransaction.ConversationId);
            return;
        }
        if (usage is null)
            await usageLedger.CancelAsync(usageTransaction, reason, CancellationToken.None);
        else
            await usageLedger.FailAsync(usageTransaction, reason, usage, CancellationToken.None);
    }

    private sealed class ChatStreamCommitOutcomeUnknownException(Exception inner)
        : Exception("The durable chat settlement could not be verified.", inner);

    private sealed class ChatStreamAuthorizationRevokedException(AiUsageMetadata? usage)
        : Exception("Chat stream authorization changed before generation completed.")
    {
        public AiUsageMetadata? Usage { get; } = usage;
    }

    private async Task<PreparedChat> PrepareMessageAsync(Guid conversationId, SendMessageRequest request, CancellationToken cancellationToken)
    {
        var content = request.Content.Trim();
        if (content.Length == 0 || content.Length > ChatMessageLimits.MaximumContentLength)
            return PreparedChat.Failure(ApiResults.Validation(this, "Please enter a message under 20,000 characters."));
        if (!string.IsNullOrWhiteSpace(request.RequestId) && request.RequestId.Trim().Length < 8)
            return PreparedChat.Failure(ApiResults.Validation(this, "The message request identifier is invalid."));
        var requestId = string.IsNullOrWhiteSpace(request.RequestId) ? Guid.NewGuid().ToString("N") : request.RequestId.Trim();

        var conversation = await FindAuthorizedConversation(conversationId, cancellationToken);
        if (conversation is null) return PreparedChat.Failure(ApiResults.Error(this, StatusCodes.Status404NotFound, "CONVERSATION_NOT_FOUND", "Conversation not found."));
        if (conversation.Status == ConversationStatus.Archived)
            return PreparedChat.Failure(ApiResults.Error(this, StatusCodes.Status409Conflict, "CONVERSATION_ARCHIVED", "Archived conversations cannot receive new messages."));

        var existingUser = await db.ChatMessages.FirstOrDefaultAsync(message => message.ConversationId == conversationId && message.RequestId == requestId, cancellationToken);
        if (existingUser is not null)
        {
            var mismatch = await CheckRetryIdentityAsync(existingUser, content, request.AttachmentIds, cancellationToken);
            if (mismatch is not null) return PreparedChat.Failure(mismatch);
            // Pair the replayed user message with its own turn response through the deterministic
            // Sequence key. CreatedAt cannot carry this boundary: PostgreSQL timestamptz stores
            // microseconds, so the 0.1-microsecond offset the send path adds to the assistant row
            // truncates onto the user row's stored timestamp. A strict `>` comparison then hides
            // the paired response (a completed turn replays as a stuck in-progress conflict) and
            // the unordered scan slides onto a later turn's answer, duplicating and skipping
            // thread items at the equal-timestamp boundary. That turn's response is the first
            // assistant at exactly the following Sequence; never consume a later turn's response.
            var existingAssistant = await db.ChatMessages
                .Where(message => message.ConversationId == conversationId && message.Role == ChatMessageRole.Assistant && message.Sequence == existingUser.Sequence + 1)
                .FirstOrDefaultAsync(cancellationToken);
            // A same-sequence assistant can already exist while the first request is still generating.
            // Do not replay its empty Pending body as a successful completed response.
            if (existingAssistant is null || existingAssistant.Status == ChatMessageStatus.Pending)
                return PreparedChat.Failure(ApiResults.Error(this, StatusCodes.Status409Conflict, "MESSAGE_IN_PROGRESS", "That message is already being generated."));
            if (existingAssistant.Status == ChatMessageStatus.Failed)
            {
                if (!await CanGenerateForStoredTurnAsync(existingUser.Id, cancellationToken)) return PreparedChat.Failure(ProviderUnavailable());
                var claimed = await TryClaimFailedAssistantAsync(existingAssistant.Id, cancellationToken);
                if (!claimed) return PreparedChat.Failure(ApiResults.Error(this, StatusCodes.Status409Conflict, "MESSAGE_IN_PROGRESS", "That message is already being generated."));
                await db.Entry(existingAssistant).ReloadAsync(cancellationToken);
                ResetAssistantForRetry(existingAssistant);
                return PreparedChat.New(conversation, existingUser, existingAssistant);
            }
            return PreparedChat.FromExisting(new SendMessageResponse(ToDto(conversation), ToMessageDto(existingUser), ToMessageDto(existingAssistant, string.Equals(existingAssistant.ProviderKey, "mock", StringComparison.OrdinalIgnoreCase))));
        }

        var now = DateTime.UtcNow;
        var userMessage = new ChatMessage
        {
            Id = Guid.NewGuid(),
            ConversationId = conversation.Id,
            RequestId = requestId,
            Role = ChatMessageRole.User,
            Content = content,
            Status = ChatMessageStatus.Completed,
            CreatedAt = now,
            Sequence = 0,
        };
        var assistantMessage = new ChatMessage
        {
            Id = Guid.NewGuid(),
            ConversationId = conversation.Id,
            Role = ChatMessageRole.Assistant,
            Content = string.Empty,
            Status = ChatMessageStatus.Pending,
            CreatedAt = now.AddTicks(1),
            Sequence = 0,
        };
        var admissionError = await PrepareAttachmentsForGenerationAsync(conversation, userMessage.Id, request.AttachmentIds, cancellationToken);
        if (admissionError is not null) return PreparedChat.Failure(admissionError);
        if (conversation.Title == "New chat") conversation.Title = BuildTitle(content);
        conversation.UpdatedAt = now;
        conversation.LastMessageAt = now;
        db.ChatMessages.AddRange(userMessage, assistantMessage);
        await using var sequenceTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var assistantSequence = await ReserveMessageSequencePairAsync(conversation.Id, cancellationToken);
        userMessage.Sequence = assistantSequence - 1;
        assistantMessage.Sequence = assistantSequence;
        conversation.NextMessageSequence = assistantSequence;
        db.Entry(conversation).Property(item => item.NextMessageSequence).IsModified = false;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await sequenceTransaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await sequenceTransaction.RollbackAsync(CancellationToken.None);
            var duplicate = await db.ChatMessages.AsNoTracking().FirstOrDefaultAsync(message => message.ConversationId == conversationId && message.RequestId == requestId, cancellationToken);
            if (duplicate is not null)
            {
                var mismatch = await CheckRetryIdentityAsync(duplicate, content, request.AttachmentIds, cancellationToken);
                return PreparedChat.Failure(mismatch ?? ApiResults.Error(this, StatusCodes.Status409Conflict, "MESSAGE_IN_PROGRESS", "That message is already being generated."));
            }
            throw;
        }
        return PreparedChat.New(conversation, userMessage, assistantMessage);
    }

    private async Task<IActionResult?> CheckRetryIdentityAsync(ChatMessage original, string content, IReadOnlyCollection<Guid>? requestedIds, CancellationToken cancellationToken)
    {
        if (original.Role != ChatMessageRole.User)
            return ApiResults.Error(this, StatusCodes.Status409Conflict, "REQUEST_ID_REUSED", "That request identifier belongs to a different operation.");
        if (!string.Equals(original.Content, content, StringComparison.Ordinal))
            return ApiResults.Error(this, StatusCodes.Status409Conflict, "REQUEST_ID_REUSED", "That message request cannot be reused with different content.");

        var storedIds = await db.ChatMessageAttachments.AsNoTracking()
            .Where(attachment => attachment.ChatMessageId == original.Id)
            .OrderBy(attachment => attachment.SortOrder)
            .Select(attachment => attachment.StoredFileId)
            .ToArrayAsync(cancellationToken);
        return storedIds.SequenceEqual(requestedIds?.Distinct() ?? [])
            ? null
            : ApiResults.Error(this, StatusCodes.Status409Conflict, "REQUEST_ID_REUSED", "That message request cannot be reused with different attachments.");
    }

    private async Task<AiChatRequest> BuildContextAsync(
        Conversation conversation,
        Guid currentMessageId,
        CancellationToken cancellationToken,
        long? includedThroughSequence = null,
        bool deferImageReadback = false)
    {
        var history = await db.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversation.Id
                && (message.Role == ChatMessageRole.User || message.Role == ChatMessageRole.Assistant)
                && message.Status == ChatMessageStatus.Completed
                && (includedThroughSequence == null || message.Sequence <= includedThroughSequence.Value))
            .OrderBy(message => message.Sequence)
            .ThenBy(message => message.CreatedAt)
            .ThenBy(message => message.Id)
            .Select(message => new
            {
                Role = message.Role.ToString().ToLowerInvariant(),
                message.Content,
                message.CreatedAt,
            })
            .ToListAsync(cancellationToken);
        // New writes serialize send pairs and regeneration slots, so an assistant run normally
        // means repeated answers to one user turn. The legacy ordering migration can place multiple
        // same-timestamp users before later assistants without a turn link; preserve the next
        // assistant run rather than guessing which legacy answer belongs to which user.
        var usersByTimestampSinceAssistantRun = new Dictionary<DateTime, int>();
        var ambiguousUsersPendingAssistantRun = false;
        var retainedCount = 0;
        for (var readIndex = 0; readIndex < history.Count;)
        {
            var message = history[readIndex];
            if (message.Role == "user")
            {
                history[retainedCount++] = message;
                var sameTimestampUserCount = usersByTimestampSinceAssistantRun.GetValueOrDefault(message.CreatedAt) + 1;
                usersByTimestampSinceAssistantRun[message.CreatedAt] = sameTimestampUserCount;
                if (sameTimestampUserCount > 1) ambiguousUsersPendingAssistantRun = true;
                readIndex++;
                continue;
            }

            var runEnd = readIndex + 1;
            while (runEnd < history.Count && history[runEnd].Role == "assistant") runEnd++;
            if (ambiguousUsersPendingAssistantRun)
            {
                for (var runIndex = readIndex; runIndex < runEnd; runIndex++) history[retainedCount++] = history[runIndex];
            }
            else
            {
                // Keep the newest answer in each unambiguous adjacent assistant run. Compaction
                // overwrites in place and removes one tail range, so work is O(n), even for long
                // regeneration chains.
                history[retainedCount++] = history[runEnd - 1];
            }
            readIndex = runEnd;
            ambiguousUsersPendingAssistantRun = false;
            usersByTimestampSinceAssistantRun.Clear();
        }
        if (retainedCount < history.Count) history.RemoveRange(retainedCount, history.Count - retainedCount);
        var project = conversation.ProjectId is null
            ? null
            : await db.Projects.AsNoTracking()
                .Where(item => item.Id == conversation.ProjectId && item.WorkspaceId == conversation.WorkspaceId)
                .Select(item => new { item.Instructions, item.ContextNotes })
                .FirstOrDefaultAsync(cancellationToken);
        var memories = await db.PersonalMemories.AsNoTracking()
            .Where(memory => memory.UserId == GetUserId() && memory.WorkspaceId == conversation.WorkspaceId && memory.IsActive)
            .OrderByDescending(memory => memory.UpdatedAt)
            .ThenByDescending(memory => memory.CreatedAt)
            .Take(50)
            .Select(memory => new AiMemoryContext(memory.Category, memory.Title, memory.Content))
            .ToListAsync(cancellationToken);
        var attachmentCount = await db.ChatMessageAttachments.CountAsync(attachment => attachment.ChatMessageId == currentMessageId, cancellationToken);
        var files = await db.ChatMessageAttachments.AsNoTracking()
            .Where(attachment => attachment.ChatMessageId == currentMessageId)
            .OrderBy(attachment => attachment.SortOrder)
            .Select(attachment => new
            {
                attachment.StoredFileId,
                attachment.StoredFile.OriginalFileName,
                attachment.StoredFile.ContentType,
                attachment.StoredFile.Extension,
                attachment.StoredFile.SizeBytes,
                attachment.StoredFile.ExtractedText,
                attachment.StoredFile.Status,
                attachment.StoredFile.TextExtractionStatus,
                attachment.StoredFile.ExtractedTextLength,
                attachment.StoredFile.StorageKey,
            })
            .ToListAsync(cancellationToken);
        if (files.Count != attachmentCount) throw new FileContentUnavailableException();
        var fileContexts = new List<AiFileContext>();
        foreach (var file in files)
        {
            logger.LogInformation("Chat attachment inspected. ConversationId={ConversationId}; MessageId={MessageId}; FileId={FileId}; Status={Status}; TextExtractionStatus={TextExtractionStatus}; ExtractedCharacterCount={ExtractedCharacterCount}", conversation.Id, currentMessageId, file.StoredFileId, file.Status, file.TextExtractionStatus, file.ExtractedTextLength ?? 0);
            if (file.Status != StoredFileStatus.Ready || (!FileContentTypes.IsImage(file.Extension) && (file.TextExtractionStatus != FileExtractionStatus.Ready || string.IsNullOrWhiteSpace(file.ExtractedText))))
                throw new FileContentUnavailableException();
            string? dataUrl = null;
            if (FileContentTypes.IsImage(file.Extension))
                dataUrl = deferImageReadback
                    ? DeferredImageDataUrlMarker
                    : await ReadImageDataUrlAsync(conversation.Id, currentMessageId, file.StoredFileId, file.StorageKey, file.ContentType, file.SizeBytes, cancellationToken);
            fileContexts.Add(new AiFileContext(file.OriginalFileName, file.ContentType, file.ExtractedText, dataUrl));
        }
        var attachmentCharacters = fileContexts.Sum(file => file.ExtractedText?.Length ?? 0);
        logger.LogInformation("Chat attachment context prepared. ConversationId={ConversationId}; MessageId={MessageId}; AttachmentCount={AttachmentCount}; ContextIncluded={ContextIncluded}; AttachmentContextCharacterCount={AttachmentContextCharacterCount}; AttachmentContextTokenEstimate={AttachmentContextTokenEstimate}", conversation.Id, currentMessageId, files.Count, fileContexts.Count > 0, attachmentCharacters, (attachmentCharacters + 3) / 4);
        return contextBuilder.Build(history.Select(message => new AiChatMessage(message.Role, message.Content)).ToList(), project?.Instructions, project?.ContextNotes, memories, fileContexts);
    }

    private async Task<AiChatRequest> HydrateImageAttachmentsAsync(
        Guid conversationId,
        Guid currentMessageId,
        AiChatRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Attachments is null || !request.Attachments.Any(file => string.Equals(file.DataUrl, DeferredImageDataUrlMarker, StringComparison.Ordinal)))
            return request;

        var files = await db.ChatMessageAttachments.AsNoTracking()
            .Where(attachment => attachment.ChatMessageId == currentMessageId)
            .OrderBy(attachment => attachment.SortOrder)
            .Select(attachment => new
            {
                attachment.StoredFileId,
                attachment.StoredFile.ContentType,
                attachment.StoredFile.Extension,
                attachment.StoredFile.SizeBytes,
                attachment.StoredFile.Status,
                attachment.StoredFile.StorageKey,
            })
            .ToListAsync(cancellationToken);
        if (files.Count != request.Attachments.Count) throw new FileContentUnavailableException();

        var hydrated = request.Attachments.ToArray();
        for (var index = 0; index < hydrated.Length; index++)
        {
            if (!string.Equals(hydrated[index].DataUrl, DeferredImageDataUrlMarker, StringComparison.Ordinal)) continue;
            var file = files[index];
            if (file.Status != StoredFileStatus.Ready || !FileContentTypes.IsImage(file.Extension))
                throw new FileContentUnavailableException();
            var dataUrl = await ReadImageDataUrlAsync(
                conversationId, currentMessageId, file.StoredFileId, file.StorageKey, file.ContentType, file.SizeBytes, cancellationToken);
            hydrated[index] = hydrated[index] with { DataUrl = dataUrl };
        }

        return request with { Attachments = hydrated };
    }

    private async Task<string> ReadImageDataUrlAsync(
        Guid conversationId,
        Guid currentMessageId,
        Guid fileId,
        string storageKey,
        string contentType,
        long sizeBytes,
        CancellationToken cancellationToken)
    {
        // Bound both open and streamed-body work. Provider wrappers can surface body-read
        // failures after the initial open, so retain the sanitized storage-fault contract.
        using var readbackTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readbackTimeout.CancelAfter(fileOptions.Value.StorageOperationTimeout);
        var readbackToken = readbackTimeout.Token;
        var readbackBound = StorageReadbackFaults.ResolveReadbackBound(fileOptions.Value.MaxFileSizeBytes, sizeBytes);
        try
        {
            await using var stream = await fileStorage.OpenReadAsync(storageKey, readbackToken) ?? throw new FileContentUnavailableException();
            var bytes = await StorageReadbackFaults.ReadBoundedAsync(stream, readbackBound, readbackToken);
            if (bytes.LongLength != sizeBytes)
                throw new InvalidDataException("Stored attachment content did not match its recorded size.");
            return $"data:{contentType};base64,{Convert.ToBase64String(bytes)}";
        }
        catch (Exception exception) when (StorageReadbackFaults.Classify(exception) == StorageReadbackFaults.FailureCategory.Cancelled)
        {
            if (exception is OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested || !readbackTimeout.IsCancellationRequested)
                    throw;
            }
            else if (cancellationToken.IsCancellationRequested)
            {
                throw StorageReadbackFaults.FindCancellation(exception)!;
            }
            logger.LogWarning(
                "Chat attachment readback failed. ConversationId={ConversationId}; MessageId={MessageId}; FileId={FileId}; StorageProvider={StorageProvider}; FailureClass={FailureClass}; TimeoutSeconds={TimeoutSeconds}",
                conversationId, currentMessageId, fileId, fileStorage.ProviderKey, "timeout", fileOptions.Value.StorageOperationTimeout.TotalSeconds);
            throw new FileContentUnavailableException();
        }
        catch (Exception exception) when (StorageReadbackFaults.IsReadbackFault(exception))
        {
            logger.LogWarning(
                "Chat attachment readback failed. ConversationId={ConversationId}; MessageId={MessageId}; FileId={FileId}; StorageProvider={StorageProvider}; FailureClass={FailureClass}; TimeoutSeconds={TimeoutSeconds}",
                conversationId, currentMessageId, fileId, fileStorage.ProviderKey,
                StorageReadbackFaults.Classify(exception).ToString("G").ToLowerInvariant(), fileOptions.Value.StorageOperationTimeout.TotalSeconds);
            throw new FileContentUnavailableException();
        }
    }

    private async Task<bool> CanGenerateForStoredTurnAsync(Guid userMessageId, CancellationToken cancellationToken)
    {
        var extensions = await db.ChatMessageAttachments.AsNoTracking()
            .Where(attachment => attachment.ChatMessageId == userMessageId)
            .Select(attachment => attachment.StoredFile.Extension)
            .ToListAsync(cancellationToken);
        return modelRouter.IsChatGenerationAvailable(extensions.Any(FileContentTypes.IsImage));
    }

    private async Task<IActionResult?> PrepareAttachmentsForGenerationAsync(Conversation conversation, Guid messageId, IReadOnlyCollection<Guid>? requestedIds, CancellationToken cancellationToken)
    {
        var ids = requestedIds?.Distinct().ToList() ?? [];
        var maximumAttachments = Math.Clamp(fileOptions.Value.MaxAttachmentsPerMessage, 1, 20);
        if (ids.Count > maximumAttachments) return ApiResults.Validation(this, $"You can attach up to {maximumAttachments} files to one message.");
        if (ids.Count == 0) return modelRouter.IsChatGenerationAvailable(false) ? null : ProviderUnavailable();
        var userId = GetUserId();
        var files = await db.StoredFiles
            .Where(file => ids.Contains(file.Id)
                && file.WorkspaceId == conversation.WorkspaceId
                && file.UserId == userId
                && (file.ProjectId == null || file.ProjectId == conversation.ProjectId)
                && (file.ConversationId == null || file.ConversationId == conversation.Id))
            .ToListAsync(cancellationToken);
        if (files.Count != ids.Count) return ApiResults.Error(this, StatusCodes.Status400BadRequest, "ATTACHMENT_NOT_AVAILABLE", "One or more selected files are unavailable.");
        if (files.Any(file => file.Status != StoredFileStatus.Ready || (!FileContentTypes.IsImage(file.Extension) && (file.TextExtractionStatus != FileExtractionStatus.Ready || string.IsNullOrWhiteSpace(file.ExtractedText)))))
            return ApiResults.Error(this, StatusCodes.Status422UnprocessableEntity, "ATTACHMENT_CONTENT_UNAVAILABLE", AttachmentContentFailureMessage);
        if (!modelRouter.IsChatGenerationAvailable(files.Any(file => FileContentTypes.IsImage(file.Extension)))) return ProviderUnavailable();
        for (var index = 0; index < ids.Count; index++)
        {
            db.ChatMessageAttachments.Add(new ChatMessageAttachment { ChatMessageId = messageId, StoredFileId = ids[index], SortOrder = index });
        }
        return null;
    }

    private static void PersistSuccess(PreparedChat prepared, AiGenerationResult result)
    {
        PersistAssistantSuccess(prepared.Conversation!, prepared.AssistantMessage!, result);
        prepared.Conversation!.LastMessageAt = prepared.AssistantMessage!.CreatedAt;
    }

    private static void PersistAssistantSuccess(Conversation conversation, ChatMessage assistant, AiGenerationResult result)
    {
        assistant.Content = result.Content;
        assistant.Status = ChatMessageStatus.Completed;
        assistant.ProviderKey = result.Usage.ProviderKey;
        assistant.ModelKey = result.Usage.ModelKey;
        assistant.InputTokens = result.Usage.InputTokens;
        assistant.CachedInputTokens = result.Usage.CachedInputTokens;
        assistant.OutputTokens = result.Usage.OutputTokens;
        assistant.EstimatedCost = result.Usage.EstimatedCost;
        assistant.ActualCost = result.Usage.ActualCost;
        assistant.LatencyMs = result.Usage.LatencyMs;
        assistant.FinishReason = result.Usage.FinishReason;
        conversation.UpdatedAt = DateTime.UtcNow;
    }

    private static void ResetAssistantForRetry(ChatMessage assistant)
    {
        assistant.Status = ChatMessageStatus.Pending;
        assistant.Content = string.Empty;
        assistant.ProviderKey = null;
        assistant.ModelKey = null;
        assistant.InputTokens = null;
        assistant.CachedInputTokens = null;
        assistant.OutputTokens = null;
        assistant.EstimatedCost = null;
        assistant.ActualCost = null;
        assistant.LatencyMs = null;
        assistant.FinishReason = null;
    }
    private async Task<bool> TryClaimFailedAssistantAsync(Guid assistantId, CancellationToken cancellationToken)
    {
        // The conditional update is the idempotency fence for retries from
        // multiple tabs/devices. Only one caller may move a failed assistant
        // back to Pending; every loser must observe MESSAGE_IN_PROGRESS.
        var updated = await db.ChatMessages
            .Where(message => message.Id == assistantId && message.Role == ChatMessageRole.Assistant && message.Status == ChatMessageStatus.Failed)
            .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.Status, ChatMessageStatus.Pending), cancellationToken);
        return updated == 1;
    }

    private async Task<long> ReserveNextMessageSequenceAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        // Serialize a single regeneration slot with ordinary two-row send reservations. Sequence
        // gaps are harmless; the key is monotonic ordering, not a dense count of transcript rows.
        const int maxAttempts = 64;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var current = await db.Conversations.AsNoTracking()
                .Where(item => item.Id == conversationId)
                .Select(item => item.NextMessageSequence)
                .SingleAsync(cancellationToken);
            var nextSequence = current + 1;
            var updated = await db.Conversations
                .Where(item => item.Id == conversationId && item.NextMessageSequence == current)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.NextMessageSequence, nextSequence), cancellationToken);
            if (updated == 1) return nextSequence;

            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(25, attempt + 1)), cancellationToken);
        }

        throw new InvalidOperationException($"Could not reserve conversation message sequence after {maxAttempts} attempts.");
    }

    private async Task<long> ReserveMessageSequencePairAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        // Reserve both message slots with a compare-and-swap update. The
        // transaction keeps the reservation and message inserts atomic while
        // the conditional update serializes concurrent writers without
        // provider-specific locking SQL.
        const int maxAttempts = 64;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var current = await db.Conversations.AsNoTracking()
                .Where(item => item.Id == conversationId)
                .Select(item => item.NextMessageSequence)
                .SingleAsync(cancellationToken);
            var assistantSequence = current + 2;
            var updated = await db.Conversations
                .Where(item => item.Id == conversationId && item.NextMessageSequence == current)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.NextMessageSequence, assistantSequence), cancellationToken);
            if (updated == 1) return assistantSequence;

            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(25, attempt + 1)), cancellationToken);
        }

        throw new InvalidOperationException($"Could not reserve conversation message sequence after {maxAttempts} attempts.");
    }

    private Task<UsageTransaction> BeginUsageAsync(PreparedChat prepared, AiChatRequest context, CancellationToken cancellationToken) =>
        BeginUsageAsync(prepared.Conversation!, prepared.UserMessage!.RequestId!, context, cancellationToken);

    private async Task<UsageTransaction> BeginUsageAsync(
        Conversation conversation,
        string requestId,
        AiChatRequest context,
        CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        var quote = chatCostEstimator.Estimate(context);
        var spendingControlsEnabled = !quote.Selection.IsTestProvider
            && (generationBudgetOptions.Value.Enabled || usageCostControl.GuardrailsEnabled);
        if (spendingControlsEnabled && !quote.IsKnown)
            throw new ChatSpendAdmissionException("COST_ESTIMATE_UNKNOWN", "The paid Chat cost could not be estimated safely.");

        // A test/mock route is deliberately free and remains available under exhausted paid
        // budgets. The configured catalog maximum is still retained for priced paid requests,
        // even when guardrails are disabled, so a later strict cap sees the pending exposure.
        var estimatedCost = quote.Selection.IsTestProvider ? null : quote.Estimate.AmountUsd;
        var estimateJson = quote.Selection.IsTestProvider || !quote.IsKnown ? null : quote.Estimate.ToJson();
        if (!spendingControlsEnabled)
        {
            var existingUnguarded = await db.UsageTransactions.SingleOrDefaultAsync(row =>
                row.WorkspaceId == conversation.WorkspaceId && row.RequestId == requestId && row.Feature == UsageFeature.Chat,
                cancellationToken);
            if (existingUnguarded is not null)
                RejectPaidReplay(existingUnguarded, userId, conversation, quote.Selection.IsTestProvider);

            var unguarded = await usageLedger.GetOrCreatePendingAsync(
                conversation.WorkspaceId, userId, conversation.ProjectId, conversation.Id, requestId, UsageFeature.Chat,
                cancellationToken, estimatedProviderCostUsd: estimatedCost, costEstimateJson: estimateJson);
            unguarded.Provider = quote.Selection.ProviderKey;
            unguarded.Model = quote.Selection.ModelKey;
            await db.SaveChangesAsync(cancellationToken);
            return unguarded;
        }

        await using var admission = await db.Database.BeginTransactionAsync(cancellationToken);
        await SharedSpendingBudgetLocks.AcquireChatAdmissionAsync(
            db, userId, conversation.WorkspaceId, conversation.ProjectId,
            generationBudgetOptions.Value, usageCostControl, cancellationToken);

        // Check the exact request key while the shared user/workspace/project locks are held.
        // Replays never consume another quote, and terminal failures are not overwritten because
        // this schema has one Chat ledger row per request rather than one row per provider attempt.
        var existing = await db.UsageTransactions.SingleOrDefaultAsync(row =>
            row.WorkspaceId == conversation.WorkspaceId && row.RequestId == requestId && row.Feature == UsageFeature.Chat,
            cancellationToken);
        if (existing is not null)
            RejectPaidReplay(existing, userId, conversation, quote.Selection.IsTestProvider);

        var generationPreflight = await generationCostGuardrails.EvaluateAsync(
            userId, conversation.WorkspaceId, conversation.ProjectId, quote.Estimate, confirmationAccepted: true, cancellationToken);
        if (!generationPreflight.Allowed)
            throw new ChatSpendAdmissionException(
                generationPreflight.RejectionCode ?? "COST_ESTIMATE_UNKNOWN",
                generationPreflight.RejectionMessage ?? "This Chat request exceeds a configured spending limit.");

        if (usageCostControl.GuardrailsEnabled)
        {
            var usagePreflight = await usageCostControl.CheckPreflightAsync(
                conversation.WorkspaceId, UsageFeature.Chat, estimatedCost, cancellationToken);
            if (!usagePreflight.Allowed)
                throw new ChatSpendAdmissionException(
                    usagePreflight.RejectionCode ?? "COST_ESTIMATE_UNKNOWN",
                    usagePreflight.RejectionMessage ?? "This Chat request exceeds a configured spending limit.");
        }

        var transaction = await usageLedger.GetOrCreatePendingAsync(
            conversation.WorkspaceId, userId, conversation.ProjectId, conversation.Id, requestId, UsageFeature.Chat,
            cancellationToken, estimatedProviderCostUsd: estimatedCost, costEstimateJson: estimateJson);
        transaction.Provider = quote.Selection.ProviderKey;
        transaction.Model = quote.Selection.ModelKey;
        await db.SaveChangesAsync(cancellationToken);
        await admission.CommitAsync(cancellationToken);
        return transaction;
    }

    private static void RejectPaidReplay(UsageTransaction existing, Guid userId, Conversation conversation, bool isTestProvider)
    {
        if (existing.UserId != userId || existing.ProjectId != conversation.ProjectId || existing.ConversationId != conversation.Id)
            throw new ChatSpendAdmissionException("REQUEST_ID_REUSED", "That request identifier belongs to a different Chat operation.", StatusCodes.Status409Conflict);
        if (existing.Status == UsageTransactionStatus.Pending)
            throw new ChatSpendAdmissionException("MESSAGE_IN_PROGRESS", "That Chat request already has a pending provider reservation.", StatusCodes.Status409Conflict);
        if (existing.Status is UsageTransactionStatus.Completed or UsageTransactionStatus.Refunded
            || ((existing.Status is UsageTransactionStatus.Failed or UsageTransactionStatus.Cancelled)
                && (!isTestProvider || !string.Equals(existing.Provider, "mock", StringComparison.OrdinalIgnoreCase))))
            throw new ChatSpendAdmissionException("GENERATION_RESERVATION_REQUIRED", "This Chat request already has a provider-spend record. Start a new request to reserve any additional attempt.", StatusCodes.Status409Conflict);
        // Only an explicitly marked free/mock failure or cancellation may be reopened by the
        // existing ledger idempotency path. Paid and legacy-unmarked terminal rows stay fenced.
    }

    private bool ShouldRetainUnknownPaidReservation(
        UsageTransaction transaction,
        bool providerMayHaveDispatched,
        AiUsageMetadata? receipt) =>
        providerMayHaveDispatched
        && transaction.Feature == UsageFeature.Chat
        && !string.Equals(transaction.Provider, "mock", StringComparison.OrdinalIgnoreCase)
        && (receipt is null || !aiCostCalculator.Calculate(receipt).HasValue);

    private void StartStreamingResponse()
    {
        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache, no-transform";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
    }

    private sealed class ChatSpendAdmissionException(string code, string message, int statusCode = StatusCodes.Status400BadRequest)
        : Exception(message)
    {
        public string Code { get; } = code;
        public int StatusCode { get; } = statusCode;
    }

    private async Task PersistFailureAsync(PreparedChat prepared, Exception exception)
    {
        try
        {
            prepared.AssistantMessage!.Status = ChatMessageStatus.Failed;
            prepared.AssistantMessage.Content = string.Empty;
            prepared.Conversation!.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception persistException)
        {
            logger.LogError(persistException, "Failed to persist AI failure state. ConversationId={ConversationId}; TraceId={TraceId}", prepared.Conversation?.Id, HttpContext.TraceIdentifier);
        }
    }

    private async Task PersistRegenerationFailureAsync(Conversation conversation, ChatMessage assistant)
    {
        try
        {
            assistant.Status = ChatMessageStatus.Failed;
            assistant.Content = string.Empty;
            conversation.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception persistException)
        {
            logger.LogError(persistException, "Failed to persist chat regeneration failure. ConversationId={ConversationId}; TraceId={TraceId}", conversation.Id, HttpContext.TraceIdentifier);
        }
    }

    private void LogGenerationFailure(Exception exception, Guid conversationId) => logger.LogError(exception, "Chat generation failed. Provider architecture handled the failure. ConversationId={ConversationId}; UserId={UserId}; TraceId={TraceId}", conversationId, GetUserId(), HttpContext.TraceIdentifier);

    private const string DeferredImageDataUrlMarker = "quote-only://deferred-image-readback";
    private const string AttachmentContentFailureMessage = "We received your file, but couldn't read its contents. Please try the file again.";

    private IActionResult AttachmentContentFailure() => ApiResults.Error(this, StatusCodes.Status422UnprocessableEntity, "ATTACHMENT_CONTENT_UNAVAILABLE", AttachmentContentFailureMessage);

    private static object ErrorData(IActionResult result) => result is ObjectResult { Value: ErrorEnvelope envelope }
        ? new { code = envelope.Error.Code, message = envelope.Error.Message }
        : new { code = "CHAT_REQUEST_FAILED", message = "Taslim could not process that chat request." };

    private const string ProviderUnavailableCode = "AI_PROVIDER_UNAVAILABLE";

    private const string ProviderUnavailableMessage = "Taslim Chat is not available right now. Please try again later.";

    private IActionResult ProviderUnavailable() => ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, ProviderUnavailableCode, ProviderUnavailableMessage);

    private IActionResult GenerationFailure() => ApiResults.Error(this, StatusCodes.Status503ServiceUnavailable, "AI_GENERATION_FAILED", "Taslim could not generate a response right now. Your message was saved.");

    private async Task<Conversation?> FindAuthorizedConversation(Guid conversationId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return null;
        var conversation = await db.Conversations.FirstOrDefaultAsync(item => item.Id == conversationId, cancellationToken);
        if (conversation is null || conversation.UserId != userId) return null;
        return await access.IsMemberAsync(userId, conversation.WorkspaceId, cancellationToken) ? conversation : null;
    }

    /// <summary>
    /// Resolves the calling principal fail-closed. This identifier scopes workspace membership,
    /// conversation ownership, attachment selection and usage attribution, so a claim that is
    /// missing, malformed or the zero GUID is never treated as a caller identity:
    /// <c>Guid.Parse</c> accepts <c>00000000-0000-0000-0000-000000000000</c>, which let a forged
    /// claim act as that default identity, and it throws <see cref="FormatException"/> for any
    /// other unusable value, which the global handler surfaces as a 500 instead of a 401.
    /// </summary>
    private bool TryGetUserId(out Guid userId)
    {
        var value = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(value, out userId) && userId != Guid.Empty;
    }

    private Guid GetUserId() => TryGetUserId(out var userId)
        ? userId
        : throw new InvalidOperationException("Authenticated user identifier is missing or malformed.");

    private async Task WriteEventAsync(string type, object data, CancellationToken cancellationToken)
    {
        await Response.WriteAsync($"event: {type}\n", cancellationToken);
        await Response.WriteAsync($"data: {JsonSerializer.Serialize(data, mvcJsonOptions.Value.JsonSerializerOptions)}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    private static ConversationDto ToDto(Conversation conversation) => new(conversation.Id, conversation.WorkspaceId, conversation.ProjectId, conversation.Title, conversation.Status.ToString(), conversation.CreatedAt, conversation.UpdatedAt, conversation.LastMessageAt);

    private static ChatMessageDto ToMessageDto(ChatMessage message, bool isTestResponse = false) => new(message.Id, message.ConversationId, message.Role.ToString(), message.Content, message.Status.ToString(), message.CreatedAt, message.Sequence, isTestResponse);

    private static string? NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var clean = string.Join(' ', title.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length <= 160 ? clean : clean[..157].TrimEnd() + "...";
    }

    private static string BuildTitle(string content)
    {
        var clean = string.Join(' ', content.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var boundary = clean.IndexOfAny(['.', '!', '?', '\n']);
        if (boundary is > 0 and <= 80) clean = clean[..boundary];
        var title = NormalizeTitle(clean) ?? "New chat";
        return title.Length <= 60 ? title : title[..57].TrimEnd() + "...";
    }

    private sealed class PreparedChat
    {
        public Conversation? Conversation { get; private init; }
        public ChatMessage? UserMessage { get; private init; }
        public ChatMessage? AssistantMessage { get; private init; }
        public IActionResult? Error { get; private init; }
        public SendMessageResponse? ExistingResult { get; private init; }
        public static PreparedChat New(Conversation conversation, ChatMessage user, ChatMessage assistant) => new() { Conversation = conversation, UserMessage = user, AssistantMessage = assistant };
        public static PreparedChat FromExisting(SendMessageResponse existing) => new() { ExistingResult = existing };
        public static PreparedChat Failure(IActionResult error) => new() { Error = error };
    }
}
