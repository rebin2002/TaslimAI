using System.Runtime.CompilerServices;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Files;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ContextRecordingFactory : WebApplicationFactory<Program>
{
    private readonly SqliteConnection connection = new("DataSource=:memory:");

    public ContextRecordingFactory() => connection.Open();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, TestServerPeerStartupFilter>();
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddSingleton(connection);
            services.AddDbContext<TaslimDbContext>(options => options.UseSqlite(connection));
            services.RemoveAll<IChatCompletionService>();
            services.AddSingleton<RecordingChatCompletionService>();
            services.AddSingleton<IChatCompletionService>(services => services.GetRequiredService<RecordingChatCompletionService>());
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) connection.Dispose();
    }
}

public sealed class ContextIntegrationTests : IClassFixture<ContextRecordingFactory>
{
    private readonly ContextRecordingFactory factory;

    public ContextIntegrationTests(ContextRecordingFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Project_context_and_personal_memory_are_scoped_and_normal_chats_do_not_receive_project_context()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Context Owner");
        var project = await SendWithCsrf<ProjectDto>(client, HttpMethod.Post, $"/api/workspaces/{auth.PersonalWorkspace.Id}/projects", new
        {
            name = "GREEN Appliances Marketing", type = "Marketing",
            instructions = "Always write marketing material in a professional, simple tone.",
            contextNotes = "GREEN sells refrigerators, washing machines, dishwashers and freezers.",
        });
        Assert.Equal("Always write marketing material in a professional, simple tone.", project.Instructions);
        Assert.Equal("GREEN sells refrigerators, washing machines, dishwashers and freezers.", project.ContextNotes);
        var memory = await SendWithCsrf<PersonalMemoryDto>(client, HttpMethod.Post, $"/api/workspaces/{auth.PersonalWorkspace.Id}/memories", new
        {
            category = "Writing", title = "Preferred style", content = "Use concise paragraphs and clear headings.",
        });

        var projectConversation = await CreateConversation(client, auth.PersonalWorkspace.Id, project.Id);
        await SendMessage(client, projectConversation.Id, "Write a short campaign brief.");
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        Assert.Contains("professional, simple tone", recorder.LastRequest!.SystemInstruction, StringComparison.Ordinal);
        Assert.Contains("GREEN sells refrigerators", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        Assert.Contains("concise paragraphs", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);

        var normalConversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        await SendMessage(client, normalConversation.Id, "Write a general note.");
        Assert.DoesNotContain("Project-specific context", recorder.LastRequest!.SystemInstruction, StringComparison.Ordinal);
        Assert.DoesNotContain("GREEN sells refrigerators", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        Assert.Contains("concise paragraphs", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);

        await SendWithCsrf(client, HttpMethod.Delete, $"/api/memories/{memory.Id}", null);
        var afterDeleteConversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        await SendMessage(client, afterDeleteConversation.Id, "Write another general note.");
        Assert.DoesNotContain("concise paragraphs", recorder.LastRequest!.SystemInstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_users_memory_is_not_included_in_the_current_users_context()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner, "Context Owner One");
        using var other = factory.CreateClient();
        var otherAuth = await Register(other, "Context Owner Two");
        await SendWithCsrf<PersonalMemoryDto>(other, HttpMethod.Post, $"/api/workspaces/{otherAuth.PersonalWorkspace.Id}/memories", new
        {
            category = "Personal", title = "Other user secret", content = "OTHER_USER_MEMORY_MARKER",
        });

        var conversation = await CreateConversation(owner, ownerAuth.PersonalWorkspace.Id, null);
        await SendMessage(owner, conversation.Id, "Check my context.");
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        Assert.DoesNotContain("OTHER_USER_MEMORY_MARKER", recorder.LastRequest!.SystemInstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explicitly_selected_ready_file_is_added_to_context_without_exposing_storage_metadata()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "File Context Owner");
        var fileResponse = await UploadFile(client, auth.PersonalWorkspace.Id, "brief.txt", "PROJECT_FILE_CONTEXT_MARKER");
        Assert.Equal(HttpStatusCode.Created, fileResponse.StatusCode);
        var file = (await fileResponse.Content.ReadFromJsonAsync<StoredFileDto>())!;
        Assert.Equal("Ready", file.TextExtractionStatus);

        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var send = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "Use the selected brief.",
            requestId = Guid.NewGuid().ToString("N"),
            attachmentIds = new[] { file.Id },
        });
        Assert.True(send.IsSuccessStatusCode, await send.Content.ReadAsStringAsync());

        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        Assert.Contains("Attached file context", recorder.LastRequest!.SystemInstruction, StringComparison.Ordinal);
        Assert.Contains("PROJECT_FILE_CONTEXT_MARKER", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        Assert.DoesNotContain(file.StorageProvider, recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        Assert.DoesNotContain(file.Id.ToString(), recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        AssertAttachedFileFence(recorder.LastRequest!.SystemInstruction, 1, "brief.txt");
    }

    [Fact]
    public async Task New_conversation_first_message_with_pdf_is_associated_and_contextualized()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "PDF Context Owner");
        var fileResponse = await UploadPdfFile(client, auth.PersonalWorkspace.Id, "research proposal.pdf", "PDF_CONTEXT_MARKER");
        Assert.Equal(HttpStatusCode.Created, fileResponse.StatusCode);
        var file = (await fileResponse.Content.ReadFromJsonAsync<StoredFileDto>())!;
        Assert.Equal("Ready", file.Status);
        Assert.Equal("Ready", file.TextExtractionStatus);
        Assert.True(file.ExtractedTextLength > 0);

        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var send = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/stream", new
        {
            content = "Summarize this PDF and tell me 3 important points from it.",
            requestId = Guid.NewGuid().ToString("N"),
            attachmentIds = new[] { file.Id },
        });
        Assert.Equal(HttpStatusCode.OK, send.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Contains(db.ChatMessageAttachments, attachment => attachment.StoredFileId == file.Id);

        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        Assert.Matches(@"\[BEGIN ATTACHED FILE:[0-9a-fA-F]{32} file=1\] research proposal\.pdf", recorder.LastRequest!.SystemInstruction);
        Assert.Contains("PDF_CONTEXT_MARKER", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        Assert.Matches(@"\[END ATTACHED FILE:[0-9a-fA-F]{32} file=1\]", recorder.LastRequest.SystemInstruction);
        Assert.Single(recorder.LastRequest.Attachments!);
        // Regression guard: the forgeable static boundaries this lane replaced must stay gone,
        // and the fenced region must hold exactly one live marker pair for this file.
        Assert.DoesNotContain("[End attached file]", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        Assert.DoesNotContain("[Attached file: ", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        AssertAttachedFileFence(recorder.LastRequest.SystemInstruction, 1, "research proposal.pdf");
    }

    [Fact]
    public async Task Existing_conversation_with_pdf_attachment_reaches_the_same_context_path()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Existing PDF Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var fileResponse = await UploadPdfFile(client, auth.PersonalWorkspace.Id, "existing.pdf", "EXISTING_PDF_MARKER");
        var file = (await fileResponse.Content.ReadFromJsonAsync<StoredFileDto>())!;

        var send = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "Use the attached PDF.",
            requestId = Guid.NewGuid().ToString("N"),
            attachmentIds = new[] { file.Id },
        });
        Assert.Equal(HttpStatusCode.OK, send.StatusCode);

        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        Assert.Matches(@"\[BEGIN ATTACHED FILE:[0-9a-fA-F]{32} file=1\] existing\.pdf", recorder.LastRequest!.SystemInstruction);
        Assert.Contains("EXISTING_PDF_MARKER", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Multiple_text_attachments_are_authorized_and_bounded_in_context()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Multiple File Owner");
        var firstResponse = await UploadFile(client, auth.PersonalWorkspace.Id, "one.txt", "FIRST_ATTACHMENT_MARKER");
        var secondResponse = await UploadFile(client, auth.PersonalWorkspace.Id, "two.txt", "SECOND_ATTACHMENT_MARKER");
        var first = (await firstResponse.Content.ReadFromJsonAsync<StoredFileDto>())!;
        var second = (await secondResponse.Content.ReadFromJsonAsync<StoredFileDto>())!;
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);

        var send = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "Compare the attached notes.",
            requestId = Guid.NewGuid().ToString("N"),
            attachmentIds = new[] { first.Id, second.Id },
        });
        Assert.Equal(HttpStatusCode.OK, send.StatusCode);

        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        Assert.Matches(@"\[BEGIN ATTACHED FILE:[0-9a-fA-F]{32} file=1\] one\.txt", recorder.LastRequest!.SystemInstruction);
        Assert.Contains("FIRST_ATTACHMENT_MARKER", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
        Assert.Matches(@"\[BEGIN ATTACHED FILE:[0-9a-fA-F]{32} file=2\] two\.txt", recorder.LastRequest.SystemInstruction);
        Assert.Contains("SECOND_ATTACHMENT_MARKER", recorder.LastRequest.SystemInstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replaying_an_attachment_list_preserves_its_original_order_after_deduplication()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Attachment Replay Order");
        var workspaceId = auth.PersonalWorkspace.Id;
        using var uploadA = await UploadFile(client, workspaceId, "first.txt", "First document");
        using var uploadB = await UploadFile(client, workspaceId, "second.txt", "Second document");
        uploadA.EnsureSuccessStatusCode();
        uploadB.EnsureSuccessStatusCode();
        var fileA = (await uploadA.Content.ReadFromJsonAsync<StoredFileDto>())!.Id;
        var fileB = (await uploadB.Content.ReadFromJsonAsync<StoredFileDto>())!.Id;
        var conversation = await CreateConversation(client, workspaceId, null);
        var path = $"/api/conversations/{conversation.Id}/messages";
        var requestId = Guid.NewGuid().ToString("N");
        Task<HttpResponseMessage> Send(params Guid[] attachmentIds) =>
            SendWithCsrf(client, HttpMethod.Post, path, new { content = "Compare these documents", requestId, attachmentIds });

        using var original = await Send(fileA, fileB, fileA);
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        var originalResult = await original.Content.ReadFromJsonAsync<SendMessageResponse>();
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        var callsAfterOriginal = recorder.CallCount;

        using var reordered = await Send(fileB, fileA);
        Assert.Equal(HttpStatusCode.Conflict, reordered.StatusCode);
        var error = await reordered.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("REQUEST_ID_REUSED", error.GetProperty("error").GetProperty("code").GetString());

        using var same = await Send(fileA, fileA, fileB);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        var replay = await same.Content.ReadFromJsonAsync<SendMessageResponse>();
        Assert.Equal(originalResult!.AssistantMessage.Id, replay!.AssistantMessage.Id);
        Assert.Equal(callsAfterOriginal, recorder.CallCount);
    }

    [Fact]
    public async Task Attachment_from_another_workspace_is_rejected_before_provider_execution()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner, "Attachment Owner");
        var fileResponse = await UploadFile(owner, ownerAuth.PersonalWorkspace.Id, "private.txt", "PRIVATE_ATTACHMENT_MARKER");
        var file = (await fileResponse.Content.ReadFromJsonAsync<StoredFileDto>())!;

        using var other = factory.CreateClient();
        var otherAuth = await Register(other, "Other Workspace");
        var conversation = await CreateConversation(other, otherAuth.PersonalWorkspace.Id, null);
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        var callsBefore = recorder.CallCount;
        var response = await SendWithCsrf(other, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "Read this file.",
            requestId = Guid.NewGuid().ToString("N"),
            attachmentIds = new[] { file.Id },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ATTACHMENT_NOT_AVAILABLE", error.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(callsBefore, recorder.CallCount);
    }

    [Fact]
    public async Task Failed_extraction_is_rejected_without_text_only_provider_fallback()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Unavailable File Owner");
        var response = await UploadFile(client, auth.PersonalWorkspace.Id, "failed.pdf", "%PDF-1.4\nnot a real PDF document");
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var file = (await response.Content.ReadFromJsonAsync<StoredFileDto>())!;
        Assert.Equal("Failed", file.Status);
        Assert.Equal("Failed", file.TextExtractionStatus);

        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        var callsBefore = recorder.CallCount;
        var send = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "Summarize the file.",
            requestId = Guid.NewGuid().ToString("N"),
            attachmentIds = new[] { file.Id },
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, send.StatusCode);
        var error = await send.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ATTACHMENT_CONTENT_UNAVAILABLE", error.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("We received your file, but couldn't read its contents. Please try the file again.", error.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(callsBefore, recorder.CallCount);
    }

    [Fact]
    public void Context_builder_reserves_output_budget_and_bounds_memory_content()
    {
        var builder = new AiContextBuilder(Microsoft.Extensions.Options.Options.Create(new AiOptions
        {
            ContextBudgetTokens = 256,
            ContextOutputReserveTokens = 64,
            ProjectContextBudgetTokens = 30,
            PersonalMemoryContextBudgetTokens = 30,
            MaxPersonalMemories = 3,
            SystemInstruction = "Taslim system",
        }));
        var memories = new[]
        {
            new AiMemoryContext("Writing", "First", new string('a', 500)),
            new AiMemoryContext("Writing", "Second", new string('b', 500)),
            new AiMemoryContext("Writing", "Third", "should be excluded"),
        };
        var request = builder.Build([new AiChatMessage("user", "old"), new AiChatMessage("assistant", "recent")], new string('p', 500), "notes", memories);
        Assert.Contains("Project-specific context", request.SystemInstruction, StringComparison.Ordinal);
        Assert.Contains("First", request.SystemInstruction, StringComparison.Ordinal);
        Assert.DoesNotContain("Third", request.SystemInstruction, StringComparison.Ordinal);
        Assert.Equal("recent", request.Messages[^1].Content);
    }

    [Fact]
    public async Task Regeneration_reuses_the_source_user_context_without_including_the_response_being_replaced()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Regeneration Context Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var initial = await SendWithCsrf<SendMessageResponse>(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "SOURCE_USER_MARKER",
            requestId = Guid.NewGuid().ToString("N"),
        });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var originalAssistant = await db.ChatMessages.SingleAsync(message => message.Id == initial.AssistantMessage.Id);
        originalAssistant.Content = "SUPERSEDED_ASSISTANT_MARKER";
        await db.SaveChangesAsync();

        var regeneration = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{initial.AssistantMessage.Id}/regenerate", new
        {
            requestId = Guid.NewGuid().ToString("N"),
        });
        Assert.Equal(HttpStatusCode.OK, regeneration.StatusCode);
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        Assert.Contains(recorder.LastRequest!.Messages, message => message.Content == "SOURCE_USER_MARKER");
        Assert.DoesNotContain(recorder.LastRequest.Messages, message => message.Content == "SUPERSEDED_ASSISTANT_MARKER");

        using var firstRegenerationCompleted = ExtractEventData(await regeneration.Content.ReadAsStringAsync(), "message.completed");
        var firstRegeneratedAssistantId = firstRegenerationCompleted.RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid();
        var repeatedRegeneration = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{firstRegeneratedAssistantId}/regenerate", new
        {
            requestId = Guid.NewGuid().ToString("N"),
        });
        Assert.Equal(HttpStatusCode.OK, repeatedRegeneration.StatusCode);
        Assert.DoesNotContain(recorder.LastRequest!.Messages, message => message.Content == "SUPERSEDED_ASSISTANT_MARKER");
    }

    [Fact]
    public async Task Superseded_regenerated_response_stays_out_of_every_later_turn_context()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Superseded Later Turn Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var initial = await SendWithCsrf<SendMessageResponse>(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "SUPERSEDE_SOURCE_USER",
            requestId = Guid.NewGuid().ToString("N"),
        });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var originalAssistant = await db.ChatMessages.SingleAsync(message => message.Id == initial.AssistantMessage.Id);
        originalAssistant.Content = "SUPERSEDED_RESPONSE_MARKER";
        await db.SaveChangesAsync();

        var regeneration = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{initial.AssistantMessage.Id}/regenerate", new
        {
            requestId = Guid.NewGuid().ToString("N"),
        });
        Assert.Equal(HttpStatusCode.OK, regeneration.StatusCode);
        using var regenerated = ExtractEventData(await regeneration.Content.ReadAsStringAsync(), "message.completed");
        var replacementId = regenerated.RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid();

        // The replacement response is now the only live answer for that user turn, so the next
        // ordinary message must be built from it alone. A response the user replaced must not
        // re-enter the model context on a later turn, and the live replacement must not be
        // replayed as a second assistant answer to the original user message.
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        await SendMessage(client, conversation.Id, "SUPERSEDE_FOLLOW_UP_USER");
        Assert.DoesNotContain(recorder.LastRequest!.Messages, message => message.Content == "SUPERSEDED_RESPONSE_MARKER");
        var assistantContents = recorder.LastRequest.Messages
            .Where(message => message.Role == "assistant")
            .Select(message => message.Content)
            .ToArray();
        Assert.Single(assistantContents);
        Assert.NotEqual(Guid.Empty, replacementId);
    }

    [Fact]
    public async Task Regeneration_keeps_exactly_one_live_assistant_answer_per_user_turn()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Regeneration Live Answer Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        await SendMessage(client, conversation.Id, "SUPERSEDE_FIRST_USER");
        Assert.DoesNotContain(recorder.LastRequest!.Messages, message => message.Role == "assistant");
        await SendMessage(client, conversation.Id, "SUPERSEDE_SECOND_USER");
        Assert.Single(recorder.LastRequest.Messages, message => message.Role == "assistant");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var liveAssistant = await db.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversation.Id && message.Role == ChatMessageRole.Assistant)
            .OrderByDescending(message => message.Sequence)
            .FirstAsync();
        var latest = await db.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversation.Id && message.Role == ChatMessageRole.User)
            .OrderByDescending(message => message.Sequence)
            .FirstAsync();
        Assert.True(latest.Sequence < liveAssistant.Sequence);

        var regeneration = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{liveAssistant.Id}/regenerate", new
        {
            requestId = Guid.NewGuid().ToString("N"),
        });
        Assert.Equal(HttpStatusCode.OK, regeneration.StatusCode);
        Assert.Contains("message.completed", await regeneration.Content.ReadAsStringAsync());

        // The transcript still carries both responses for the replaced turn, but a later turn is
        // built from one live answer per user turn: nothing is dropped and nothing is duplicated.
        await SendMessage(client, conversation.Id, "SUPERSEDE_THIRD_USER");
        var history = recorder.LastRequest!.Messages.ToArray();
        Assert.Equal(3, history.Count(message => message.Role == "user"));
        Assert.Equal(2, history.Count(message => message.Role == "assistant"));
        for (var index = 1; index < history.Length; index++)
        {
            var duplicatedTurn = history[index].Role == "assistant" && history[index - 1].Role == "assistant";
            Assert.False(duplicatedTurn, $"Assistant rows at {index - 1} and {index} are adjacent, so a turn lost or duplicated its live answer.");
        }
    }

    [Fact]
    public async Task Concurrent_regeneration_outcomes_replay_only_the_winning_answer_into_later_turns()
    {
        // A synthetic stand-in for two regeneration attempts that raced for the same user turn:
        // one attempt completed and was then regenerated over, while the other never persisted an
        // answer. The transcript keeps every completed row for audit, so the only signal that a
        // row lost the race is its position behind a newer assistant row. A later turn must be
        // built from the surviving winner alone: no stale replay, and no duplicate live answer.
        using var client = factory.CreateClient();
        var auth = await Register(client, "Raced Regeneration Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        await SendMessage(client, conversation.Id, "RACE_FIRST_USER");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var superseded = await db.ChatMessages.SingleAsync(message =>
            message.ConversationId == conversation.Id && message.Role == ChatMessageRole.Assistant && message.Sequence == 2);
        superseded.Content = "RACE_SUPERSEDED_MARKER";
        // A send and its reply take two consecutive sequences, so a regeneration that won the
        // race lands directly behind the attempt it replaced: winner at sequence 3, with the
        // attempt that never persisted an answer queued behind it still in flight.
        var racedWinner = new ChatMessage
        {
            Id = Guid.NewGuid(),
            ConversationId = conversation.Id,
            Role = ChatMessageRole.Assistant,
            Content = "RACE_WINNER_MARKER",
            Status = ChatMessageStatus.Completed,
            CreatedAt = DateTime.UtcNow,
            Sequence = 3,
            RequestId = Guid.NewGuid().ToString("N"),
        };
        var racedLoser = new ChatMessage
        {
            Id = Guid.NewGuid(),
            ConversationId = conversation.Id,
            Role = ChatMessageRole.Assistant,
            Content = string.Empty,
            Status = ChatMessageStatus.Pending,
            CreatedAt = DateTime.UtcNow,
            Sequence = 4,
            RequestId = Guid.NewGuid().ToString("N"),
        };
        db.ChatMessages.AddRange(racedWinner, racedLoser);
        var racedConversation = await db.Conversations.SingleAsync(item => item.Id == conversation.Id);
        racedConversation.NextMessageSequence = 4;
        await db.SaveChangesAsync();

        await SendMessage(client, conversation.Id, "RACE_FOLLOW_UP_USER");
        var history = recorder.LastRequest!.Messages.ToArray();
        Assert.DoesNotContain(history, message => message.Content == "RACE_SUPERSEDED_MARKER");
        Assert.Contains(history, message => message.Content == "RACE_WINNER_MARKER");
        Assert.Equal(2, history.Count(message => message.Role == "user"));
        Assert.Equal(1, history.Count(message => message.Role == "assistant"));
        for (var index = 1; index < history.Length; index++)
        {
            var duplicatedTurn = history[index].Role == "assistant" && history[index - 1].Role == "assistant";
            Assert.False(duplicatedTurn, $"Assistant rows at {index - 1} and {index} are adjacent, so a raced turn lost or duplicated its live answer.");
        }
    }

    [Fact]
    public async Task Replayed_regeneration_request_returns_the_persisted_answer_without_a_second_provider_call()
    {
        // A client retried a regeneration while the first attempt's response had already been
        // superseded by the replacement it produced. The replayed request id must resolve to the
        // persisted answer without a second provider call, and the response the user replaced must
        // still be absent from every later turn's context.
        using var client = factory.CreateClient();
        var auth = await Register(client, "Replayed Regeneration Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        var initial = await SendWithCsrf<SendMessageResponse>(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "REPLAY_SOURCE_USER",
            requestId = Guid.NewGuid().ToString("N"),
        });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var originalAssistant = await db.ChatMessages.SingleAsync(message => message.Id == initial.AssistantMessage.Id);
        originalAssistant.Content = "REPLAY_SUPERSEDED_MARKER";
        await db.SaveChangesAsync();

        var requestId = Guid.NewGuid().ToString("N");
        var firstAttempt = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{initial.AssistantMessage.Id}/regenerate", new { requestId });
        Assert.Equal(HttpStatusCode.OK, firstAttempt.StatusCode);
        using var firstCompleted = ExtractEventData(await firstAttempt.Content.ReadAsStringAsync(), "message.completed");
        var winnerRowId = firstCompleted.RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid();
        var callsAfterFirstAttempt = recorder.CallCount;

        var replayedAttempt = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{winnerRowId}/regenerate", new { requestId });
        Assert.Equal(HttpStatusCode.OK, replayedAttempt.StatusCode);
        using var replayed = ExtractEventData(await replayedAttempt.Content.ReadAsStringAsync(), "message.completed");
        Assert.Equal(winnerRowId, replayed.RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid());
        Assert.Equal(callsAfterFirstAttempt, recorder.CallCount);
        var persistedAnswers = await db.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversation.Id && message.Role == ChatMessageRole.Assistant)
            .CountAsync();
        Assert.Equal(2, persistedAnswers);

        await SendMessage(client, conversation.Id, "REPLAY_FOLLOW_UP_USER");
        var history = recorder.LastRequest!.Messages.ToArray();
        Assert.DoesNotContain(history, message => message.Content == "REPLAY_SUPERSEDED_MARKER");
        Assert.Equal(2, history.Count(message => message.Role == "user"));
        // Three assistant rows were persisted (the replaced original, the regeneration winner,
        // and this follow-up answer); only the two live answers may reach a later context.
        Assert.Equal(persistedAnswers - 1, history.Count(message => message.Role == "assistant"));
        for (var index = 1; index < history.Length; index++)
        {
            var duplicatedTurn = history[index].Role == "assistant" && history[index - 1].Role == "assistant";
            Assert.False(duplicatedTurn, $"Assistant rows at {index - 1} and {index} are adjacent, so a replayed attempt duplicated its live answer.");
        }
    }

    [Fact]
    public async Task A_stale_client_cannot_regenerate_a_response_another_answer_already_replaced()
    {
        // The context builder treats the newest completed assistant answer as the
        // answer of record, but the regeneration guard only rejected a later *user*
        // turn. A stale tab could therefore bill a provider call to re-answer an
        // already-replaced response and have the new row silently displace the answer
        // the user accepted.
        using var client = factory.CreateClient();
        var auth = await Register(client, "Stale Regeneration Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id, null);
        var recorder = factory.Services.GetRequiredService<RecordingChatCompletionService>();
        var initial = await SendWithCsrf<SendMessageResponse>(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "STALE_GUARD_USER",
            requestId = Guid.NewGuid().ToString("N"),
        });

        var replacement = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{initial.AssistantMessage.Id}/regenerate", new { requestId = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.OK, replacement.StatusCode);
        using var replacementCompleted = ExtractEventData(await replacement.Content.ReadAsStringAsync(), "message.completed");
        var answerOfRecordId = replacementCompleted.RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid();
        var callsAfterReplacement = recorder.CallCount;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usageRows = db.UsageTransactions.AsNoTracking().Where(row => row.ConversationId == conversation.Id)
            .OrderBy(row => row.Id)
            .Select(row => new { row.Id, row.RequestId, row.Status, row.ChargedAmount, row.ReversedAmount, row.ProviderCostUsd });
        var creditRows = db.CreditLedgerEntries.AsNoTracking().Where(row => row.WorkspaceId == auth.PersonalWorkspace.Id)
            .OrderBy(row => row.Id).Select(row => new { row.Id, row.Amount, row.UsageTransactionId });
        var usageBefore = await usageRows.ToArrayAsync();
        var creditsBefore = await creditRows.ToArrayAsync();
        Assert.NotEmpty(usageBefore);

        var staleAttempt = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{initial.AssistantMessage.Id}/regenerate", new { requestId = Guid.NewGuid().ToString("N") });
        using var refused = ExtractEventData(await staleAttempt.Content.ReadAsStringAsync(), "message.failed");
        Assert.Equal("MESSAGE_NOT_REGENERABLE", refused.RootElement.GetProperty("code").GetString());
        Assert.Equal(callsAfterReplacement, recorder.CallCount);

        Assert.Equal(usageBefore, await usageRows.ToArrayAsync());
        Assert.Equal(creditsBefore, await creditRows.ToArrayAsync());
        var persistedAnswers = await db.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversation.Id && message.Role == ChatMessageRole.Assistant)
            .ToListAsync();
        Assert.Equal(2, persistedAnswers.Count);
        var answerOfRecord = persistedAnswers.Single(message => message.Id == answerOfRecordId);
        Assert.Equal(ChatMessageStatus.Completed, answerOfRecord.Status);
        Assert.True(answerOfRecord.Sequence > persistedAnswers.Single(message => message.Id == initial.AssistantMessage.Id).Sequence);
    }

    private async Task<AuthResponse> Register(HttpClient client, string displayName)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"context-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<ConversationDto> CreateConversation(HttpClient client, Guid workspaceId, Guid? projectId)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, $"/api/workspaces/{workspaceId}/conversations", new { projectId });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ConversationDto>())!;
    }

    private static async Task SendMessage(HttpClient client, Guid conversationId, string content)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversationId}/messages", new { content, requestId = Guid.NewGuid().ToString("N") });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<T> SendWithCsrf<T>(HttpClient client, HttpMethod method, string path, object payload)
    {
        var response = await SendWithCsrf(client, method, path, payload);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> UploadFile(HttpClient client, Guid workspaceId, string fileName, string content)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue(fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "text/plain");
        form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{workspaceId}/files") { Content = form };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> UploadPdfFile(HttpClient client, Guid workspaceId, string fileName, string marker)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(CreatePdf(marker));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{workspaceId}/files") { Content = form };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return await client.SendAsync(request);
    }

    // Asserts the nth attachment is fenced by exactly one well-formed BEGIN/END pair sharing a
    // single 32-hex per-request token, with that file's label on the BEGIN line.
    private static void AssertAttachedFileFence(string systemInstruction, int fileIndex, string fileName)
    {
        var header = new Regex($@"\[BEGIN ATTACHED FILE:([0-9a-fA-F]{{32}}) file={fileIndex}\] {Regex.Escape(fileName)}");
        var match = header.Match(systemInstruction);
        Assert.True(match.Success, $"No builder header for file {fileIndex} ({fileName}).");
        Assert.Equal(1, header.Matches(systemInstruction).Count);
        var footer = $"[END ATTACHED FILE:{match.Groups[1].Value} file={fileIndex}]";
        Assert.Equal(1, Regex.Matches(systemInstruction, Regex.Escape(footer)).Count);
        Assert.True(match.Index < systemInstruction.IndexOf(footer, StringComparison.Ordinal));
    }

    private static byte[] CreatePdf(string text)
    {
        var escaped = text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal);
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length { $"BT /F1 12 Tf 72 720 Td ({escaped}) Tj ET".Length} >>\nstream\nBT /F1 12 Tf 72 720 Td ({escaped}) Tj ET\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        using var output = new MemoryStream();
        WriteAscii(output, "%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        foreach (var (value, index) in objects.Select((value, index) => (value, index)))
        {
            offsets.Add(output.Position);
            WriteAscii(output, $"{index + 1} 0 obj\n{value}\nendobj\n");
        }
        var xrefOffset = output.Position;
        WriteAscii(output, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) WriteAscii(output, $"{offset:0000000000} 00000 n \n");
        WriteAscii(output, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return output.ToArray();
    }

    private static JsonDocument ExtractEventData(string body, string eventName)
    {
        var block = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .First(item => item.StartsWith($"event: {eventName}\n", StringComparison.Ordinal));
        var dataLine = block.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal));
        return JsonDocument.Parse(dataLine[6..]);
    }

    private static void WriteAscii(Stream output, string value) => output.Write(Encoding.ASCII.GetBytes(value));
}

public sealed class RecordingChatCompletionService : IChatCompletionService
{
    public AiChatRequest? LastRequest { get; private set; }
    public int CallCount { get; private set; }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        CallCount++;
        LastRequest = request;
        await Task.Yield();
        yield return new AiMessageDelta("recorded");
        yield return new AiMessageCompleted(new AiUsageMetadata("mock", "taslim-test-context", null, null, null, 0m, 0m, 0, "test-complete", true));
    }

    public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default)
    {
        CallCount++;
        LastRequest = request;
        return Task.FromResult(new AiGenerationResult("recorded", new AiUsageMetadata("mock", "taslim-test-context", null, null, null, 0m, 0m, 0, "test-complete", true)));
    }
}
