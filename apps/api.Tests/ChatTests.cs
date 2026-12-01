using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ConcurrentChatApiFactory : WebApplicationFactory<Program>
{
    private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"taslim-chat-concurrency-{Guid.NewGuid():N}.db");
    public BlockingFailureAiProvider Provider { get; } = new();

    public ConcurrentChatApiFactory()
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL;";
            pragma.ExecuteNonQuery();
        }
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        using var db = new TaslimDbContext(options);
        db.Database.EnsureCreated();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Ai:OpenAI:Enabled", "false");
        builder.UseSetting("Ai:AllowMockProvider", "true");
        builder.UseSetting("Billing:CustomerChargingEnabled", "false");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddDbContext<TaslimDbContext>(options => options.UseSqlite($"Data Source={databasePath};Cache=Shared;Default Timeout=30"));
            services.RemoveAll<IAiProvider>();
            services.AddSingleton<IAiProvider>(Provider);
            services.PostConfigure<RateLimiterOptions>(options =>
                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetNoLimiter("chat-concurrency-test")));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) File.Delete(databasePath);
    }
}

public sealed class BlockingFailureAiProvider : IAiProvider
{
    private int failureCalls;
    private int providerCalls;

    public string Key => "mock";
    public int CallCount => Volatile.Read(ref providerCalls);
    public TaskCompletionSource RetryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseRetry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiChatRequest request,
        AiProviderSelection selection,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref providerCalls);
        var latestUserMessage = request.Messages.LastOrDefault(message => string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content ?? string.Empty;
        if (latestUserMessage.Contains("[[mock-failure]]", StringComparison.OrdinalIgnoreCase))
        {
            if (Interlocked.Increment(ref failureCalls) == 2)
            {
                RetryEntered.TrySetResult();
                await ReleaseRetry.Task.WaitAsync(cancellationToken);
            }

            throw new MockAiProviderException();
        }

        yield return new AiMessageDelta("safe test response");
        yield return new AiMessageCompleted(new AiUsageMetadata(
            selection.ProviderKey,
            selection.ModelKey,
            InputTokens: null,
            CachedInputTokens: null,
            OutputTokens: null,
            EstimatedCost: 0m,
            ActualCost: 0m,
            LatencyMs: 0,
            FinishReason: "mock-complete",
            IsTestResponse: true));
    }
}

public sealed class ChatTests : IClassFixture<TaslimApiFactory>, IClassFixture<ConcurrentChatApiFactory>
{
    private readonly TaslimApiFactory factory;
    private readonly ConcurrentChatApiFactory concurrentFactory;

    public ChatTests(TaslimApiFactory factory, ConcurrentChatApiFactory concurrentFactory)
    {
        this.factory = factory;
        this.concurrentFactory = concurrentFactory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Unauthenticated_user_cannot_create_conversation()
    {
        using var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync($"/api/workspaces/{Guid.NewGuid()}/conversations", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Authenticated_user_creates_conversation_and_sends_through_mock_ai_core()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        Assert.Equal("New chat", conversation.Title);

        var response = await SendMessage(client, conversation.Id, "Hello Taslim");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<SendMessageResponse>();
        Assert.NotNull(result);
        Assert.Equal("Hello Taslim", result.UserMessage.Content);
        Assert.Equal(ChatMessageStatus.Completed.ToString(), result.AssistantMessage.Status);
        Assert.True(result.AssistantMessage.IsTestResponse);
        Assert.Contains("connected and ready", result.AssistantMessage.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Hello Taslim", result.Conversation.Title);

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(2, messages.Count);
        Assert.Equal("User", messages[0].Role);
        Assert.Equal("Assistant", messages[1].Role);
        Assert.True(messages[1].IsTestResponse);
    }

    [Fact]
    public async Task Conversation_list_rename_and_archive_are_persisted()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Lifecycle Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var listed = await client.GetFromJsonAsync<List<ConversationDto>>($"/api/workspaces/{auth.PersonalWorkspace.Id}/conversations");
        Assert.Contains(listed!, item => item.Id == conversation.Id);

        var renamed = await SendWithCsrf<ConversationDto>(client, HttpMethod.Patch, $"/api/conversations/{conversation.Id}", new { title = "Planning session" });
        Assert.Equal("Planning session", renamed.Title);
        var archived = await SendWithCsrf<ConversationDto>(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/archive", null);
        Assert.Equal("Archived", archived.Status);
        var active = await client.GetFromJsonAsync<List<ConversationDto>>($"/api/workspaces/{auth.PersonalWorkspace.Id}/conversations?status=Active");
        Assert.DoesNotContain(active!, item => item.Id == conversation.Id);
    }

    [Fact]
    public async Task Conversation_delete_removes_history_only_for_the_authorized_owner()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Delete Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        await SendMessage(client, conversation.Id, "A private conversation");

        var deleted = await SendWithCsrf(client, HttpMethod.Delete, $"/api/conversations/{conversation.Id}", null);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var get = await client.GetAsync($"/api/conversations/{conversation.Id}");
        var messages = await client.GetAsync($"/api/conversations/{conversation.Id}/messages");
        var listed = await client.GetFromJsonAsync<List<ConversationDto>>($"/api/workspaces/{auth.PersonalWorkspace.Id}/conversations");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, messages.StatusCode);
        Assert.DoesNotContain(listed!, item => item.Id == conversation.Id);
    }

    [Fact]
    public async Task Cross_user_conversation_access_is_denied_without_content_leak()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner, "Private Chat Owner");
        var conversation = await CreateConversation(owner, ownerAuth.PersonalWorkspace.Id);
        await SendMessage(owner, conversation.Id, "Private content");

        using var other = factory.CreateClient();
        await Register(other, "Other Chat User");
        var get = await other.GetAsync($"/api/conversations/{conversation.Id}");
        var messages = await other.GetAsync($"/api/conversations/{conversation.Id}/messages");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, messages.StatusCode);
        Assert.DoesNotContain("Private content", await get.Content.ReadAsStringAsync());
        Assert.DoesNotContain("Private content", await messages.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Cross_workspace_conversation_creation_is_denied()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner, "Workspace Chat Owner");
        using var other = factory.CreateClient();
        await Register(other, "Workspace Chat Other");
        var response = await SendWithCsrf(other, HttpMethod.Post, $"/api/workspaces/{ownerAuth.PersonalWorkspace.Id}/conversations", new { });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Oversized_message_is_rejected_before_ai_execution()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Long Message Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var response = await SendMessage(client, conversation.Id, new string('x', 20001));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("VALIDATION_ERROR", error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Null_attachment_list_is_treated_as_no_attachments()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Null Attachments Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);

        var response = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages", new
        {
            content = "Message without attachments",
            requestId = Guid.NewGuid().ToString("N"),
            attachmentIds = (Guid[]?)null,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<SendMessageResponse>();
        Assert.NotNull(result);
        Assert.Equal(ChatMessageStatus.Completed.ToString(), result.AssistantMessage.Status);
    }

    [Fact]
    public async Task Failed_mock_provider_marks_assistant_message_failed_and_preserves_user_message()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Failure Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var response = await SendMessage(client, conversation.Id, "[[mock-failure]]");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("AI_GENERATION_FAILED", error.GetProperty("error").GetProperty("code").GetString());

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(2, messages.Count);
        Assert.Equal("Completed", messages[0].Status);
        Assert.Equal("Failed", messages[1].Status);
    }

    [Fact]
    public async Task Chat_mutations_require_csrf()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "CSRF Chat Owner");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{auth.PersonalWorkspace.Id}/conversations") { Content = JsonContent.Create(new { }) };
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CSRF_VALIDATION_FAILED", error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Streaming_endpoint_emits_provider_independent_events_and_persists_final_content()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Streaming Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var response = await SendMessage(client, conversation.Id, "Hello Taslim", Guid.NewGuid().ToString("N"), stream: true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("event: message.started", body);
        Assert.Contains("event: message.delta", body);
        Assert.Contains("event: message.completed", body);
        Assert.Contains("connected and ready", body, StringComparison.OrdinalIgnoreCase);

        using var started = ExtractEventData(body, "message.started");
        using var delta = ExtractEventData(body, "message.delta");
        using var completed = ExtractEventData(body, "message.completed");
        Assert.True(started.RootElement.TryGetProperty("conversation", out _));
        Assert.True(started.RootElement.TryGetProperty("userMessage", out var startedUser));
        Assert.True(started.RootElement.TryGetProperty("assistantMessage", out var startedAssistant));
        Assert.True(startedUser.TryGetProperty("id", out _));
        Assert.True(startedAssistant.TryGetProperty("id", out _));
        Assert.True(delta.RootElement.TryGetProperty("messageId", out _));
        Assert.True(delta.RootElement.TryGetProperty("delta", out _));
        Assert.True(completed.RootElement.TryGetProperty("conversation", out _));
        Assert.True(completed.RootElement.TryGetProperty("userMessage", out var completedUser));
        Assert.True(completed.RootElement.TryGetProperty("assistantMessage", out var completedAssistant));
        Assert.True(completedUser.TryGetProperty("id", out _));
        Assert.True(completedAssistant.TryGetProperty("id", out _));
        Assert.DoesNotContain("\"Conversation\"", body);
        Assert.DoesNotContain("\"UserMessage\"", body);
        Assert.DoesNotContain("\"AssistantMessage\"", body);
        Assert.DoesNotContain("\"MessageId\"", body);

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal("Completed", messages[^1].Status);
        Assert.Contains("connected and ready", messages[^1].Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Repeating_the_same_request_id_returns_the_existing_result_without_duplicate_messages()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Idempotent Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var requestId = Guid.NewGuid().ToString("N");
        var first = await SendMessage(client, conversation.Id, "Hello Taslim", requestId);
        var second = await SendMessage(client, conversation.Id, "Hello Taslim", requestId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<SendMessageResponse>();
        var secondBody = await second.Content.ReadFromJsonAsync<SendMessageResponse>();
        Assert.NotNull(firstBody);
        Assert.NotNull(secondBody);
        Assert.Equal(firstBody.UserMessage.Id, secondBody.UserMessage.Id);
        Assert.Equal(firstBody.AssistantMessage.Id, secondBody.AssistantMessage.Id);

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(2, messages.Count);
    }

    [Fact]
    public async Task Retrying_a_failed_stream_request_reuses_the_same_assistant_without_duplicate_messages()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Failed Retry Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var requestId = Guid.NewGuid().ToString("N");

        var first = await SendMessage(client, conversation.Id, "[[mock-failure]]", requestId, stream: true);
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains("event: message.failed", firstBody);

        var retry = await SendMessage(client, conversation.Id, "[[mock-failure]]", requestId, stream: true);
        var retryBody = await retry.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Contains("event: message.failed", retryBody);

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(["User", "Assistant"], messages.Select(message => message.Role));
        Assert.Equal(["Completed", "Failed"], messages.Select(message => message.Status));
    }

    [Fact]
    public async Task Concurrent_failed_retries_have_one_provider_attempt_and_one_in_progress_terminal_event()
    {
        using var client = concurrentFactory.CreateClient();
        var auth = await Register(client, "Concurrent Failed Retry Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var requestId = Guid.NewGuid().ToString("N");

        var initial = await SendMessage(client, conversation.Id, "[[mock-failure]]", requestId, stream: true);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.Contains("event: message.failed", await initial.Content.ReadAsStringAsync());

        var retries = new[]
        {
            SendMessage(client, conversation.Id, "[[mock-failure]]", requestId, stream: true),
            SendMessage(client, conversation.Id, "[[mock-failure]]", requestId, stream: true),
        };
        await concurrentFactory.Provider.RetryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var completedLoser = await Task.WhenAny(retries);
        var loserBody = await completedLoser.Result.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, completedLoser.Result.StatusCode);
        Assert.Contains("MESSAGE_IN_PROGRESS", loserBody);

        concurrentFactory.Provider.ReleaseRetry.TrySetResult();
        var responses = await Task.WhenAll(retries);
        var bodies = await Task.WhenAll(responses.Select(response => response.Content.ReadAsStringAsync()));
        Assert.All(bodies, body => Assert.Contains("event: message.failed", body));

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(["User", "Assistant"], messages.Select(message => message.Role));
        Assert.Equal(["Completed", "Failed"], messages.Select(message => message.Status));
    }

    [Fact]
    public async Task Latest_assistant_response_can_be_regenerated_idempotently_without_a_duplicate_user_message()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Regeneration Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var initial = await SendMessage(client, conversation.Id, "Give me a concise plan.");
        var initialResult = await initial.Content.ReadFromJsonAsync<SendMessageResponse>();
        Assert.NotNull(initialResult);
        var requestId = Guid.NewGuid().ToString("N");

        var firstRegeneration = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{initialResult!.AssistantMessage.Id}/regenerate", new { requestId });
        Assert.Equal(HttpStatusCode.OK, firstRegeneration.StatusCode);
        var firstBody = await firstRegeneration.Content.ReadAsStringAsync();
        Assert.Contains("event: message.started", firstBody);
        Assert.Contains("event: message.delta", firstBody);
        Assert.Contains("event: message.completed", firstBody);
        using var firstCompleted = ExtractEventData(firstBody, "message.completed");
        var firstAssistantId = firstCompleted.RootElement.GetProperty("assistantMessage").GetProperty("id").GetString();

        var repeatedRegeneration = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversation.Id}/messages/{initialResult.AssistantMessage.Id}/regenerate", new { requestId });
        Assert.Equal(HttpStatusCode.OK, repeatedRegeneration.StatusCode);
        var repeatedBody = await repeatedRegeneration.Content.ReadAsStringAsync();
        using var repeatedCompleted = ExtractEventData(repeatedBody, "message.completed");
        Assert.Equal(firstAssistantId, repeatedCompleted.RootElement.GetProperty("assistantMessage").GetProperty("id").GetString());

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(["User", "Assistant", "Assistant"], messages.Select(message => message.Role));
        Assert.Equal([1L, 2L, 3L], messages.Select(message => message.Sequence));
        Assert.All(messages.Where(message => message.Role == "Assistant"), message => Assert.Equal("Completed", message.Status));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Regeneration_replay_preserves_its_target_and_historic_turn_compatibility(bool legacy, bool historicallyTargetedOriginal)
    {
        using var client = concurrentFactory.CreateClient();
        var auth = await Register(client, "Regeneration target owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var path = $"/api/conversations/{conversation.Id}/messages";
        async Task<string> RegenerateAsync(Guid target, string requestId)
        {
            using var response = await SendWithCsrf(client, HttpMethod.Post, $"{path}/{target}/regenerate", new { requestId });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync();
        }

        var initialRequestId = Guid.NewGuid().ToString("N");
        var callsBeforeInitial = concurrentFactory.Provider.CallCount;
        using var first = await SendMessage(client, conversation.Id, "Compare these options.", initialRequestId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var initial = (await first.Content.ReadFromJsonAsync<SendMessageResponse>())!;
        var original = initial.AssistantMessage.Id;
        var sourceUser = initial.UserMessage.Id;
        Assert.Equal(callsBeforeInitial + 1, concurrentFactory.Provider.CallCount);
        Assert.Equal(1, (await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id)).UsageTransactionCount);

        var firstRegenerationRequestId = Guid.NewGuid().ToString("N");
        var callsBeforeFirstRegeneration = concurrentFactory.Provider.CallCount;
        var firstRegeneration = await RegenerateAsync(original, firstRegenerationRequestId);
        Assert.Contains("event: message.completed", firstRegeneration);
        var (firstRegenerationUser, previous) = CompletedReplayIdentity(firstRegeneration);
        Assert.Equal(sourceUser, firstRegenerationUser);
        Assert.Equal(callsBeforeFirstRegeneration + 1, concurrentFactory.Provider.CallCount);
        var afterFirstRegeneration = await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id);
        Assert.Equal(2, afterFirstRegeneration.UsageTransactionCount);
        var firstUsage = await ReadChatUsageAsync(concurrentFactory, conversation.Id, firstRegenerationRequestId);
        Assert.Equal(UsageTransactionStatus.Completed, firstUsage.Status);
        Assert.Equal(UsageFeature.Chat, firstUsage.Feature);

        // Positive control: a fresh regeneration of the current target invokes the local fake
        // once and persists one completed usage row. Billing stays at the application's safe-zero
        // amount, so it creates no debit and does not change the synthetic ledger balance.
        var secondRequestId = Guid.NewGuid().ToString("N");
        var beforeCurrentTargetControl = await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id);
        var callsBeforeCurrentTargetControl = concurrentFactory.Provider.CallCount;
        var currentTargetControl = await RegenerateAsync(previous, secondRequestId);
        Assert.Contains("event: message.completed", currentTargetControl);
        var (controlUser, winner) = CompletedReplayIdentity(currentTargetControl);
        Assert.Equal(sourceUser, controlUser);
        Assert.NotEqual(previous, winner);
        Assert.Equal(callsBeforeCurrentTargetControl + 1, concurrentFactory.Provider.CallCount);
        var afterCurrentTargetControl = await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id);
        Assert.Equal(beforeCurrentTargetControl.MessageCount + 1, afterCurrentTargetControl.MessageCount);
        Assert.Equal(beforeCurrentTargetControl.UsageTransactionCount + 1, afterCurrentTargetControl.UsageTransactionCount);
        Assert.Equal(beforeCurrentTargetControl.CreditLedgerEntryCount, afterCurrentTargetControl.CreditLedgerEntryCount);
        Assert.Equal(beforeCurrentTargetControl.UsageDebitEntryCount, afterCurrentTargetControl.UsageDebitEntryCount);
        Assert.Equal(beforeCurrentTargetControl.UsageDebitTotal, afterCurrentTargetControl.UsageDebitTotal);
        Assert.Equal(beforeCurrentTargetControl.CreditLedgerTotal, afterCurrentTargetControl.CreditLedgerTotal);
        Assert.Equal(beforeCurrentTargetControl.CreditLedgerEntriesJson, afterCurrentTargetControl.CreditLedgerEntriesJson);
        var controlUsage = await ReadChatUsageAsync(concurrentFactory, conversation.Id, secondRequestId);
        Assert.NotEqual(Guid.Empty, controlUsage.Id);
        Assert.Equal(auth.User.Id, controlUsage.UserId);
        Assert.Equal(auth.PersonalWorkspace.Id, controlUsage.WorkspaceId);
        Assert.Equal(conversation.Id, controlUsage.ConversationId);
        Assert.Equal(secondRequestId, controlUsage.RequestId);
        Assert.Equal(UsageFeature.Chat, controlUsage.Feature);
        Assert.Equal(UsageTransactionStatus.Completed, controlUsage.Status);
        Assert.Equal("mock", controlUsage.Provider);
        Assert.True(controlUsage.IsBillable);
        Assert.Equal(0m, controlUsage.ChargedAmount);
        Assert.False(await HasUsageDebitAsync(concurrentFactory, controlUsage.Id));

        // Existing conversations may have bound the completed receipt to an older answer, or
        // predate target recording entirely. Keep both durable legacy shapes in this test.
        Guid? recordedTarget = legacy ? null : historicallyTargetedOriginal ? original : previous;
        using (var scope = concurrentFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var stored = db.ChatMessages.Where(message => message.Id == winner);
            Assert.Equal(previous, await stored.Select(message => message.RegenerationTargetMessageId).SingleAsync());
            if (recordedTarget != previous)
                await stored.ExecuteUpdateAsync(set => set.SetProperty(message => message.RegenerationTargetMessageId, recordedTarget));
        }

        var laterRequestId = Guid.NewGuid().ToString("N");
        var callsBeforeLaterTurn = concurrentFactory.Provider.CallCount;
        using var later = await SendMessage(client, conversation.Id, "Next question.", laterRequestId);
        Assert.Equal(HttpStatusCode.OK, later.StatusCode);
        var laterResult = (await later.Content.ReadFromJsonAsync<SendMessageResponse>())!;
        var laterTarget = laterResult.AssistantMessage.Id;
        Assert.Equal(callsBeforeLaterTurn + 1, concurrentFactory.Provider.CallCount);
        var beforeRetries = await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id);
        Assert.Equal(4, beforeRetries.UsageTransactionCount);

        // A fresh request against a superseded target is rejected before reserving a message,
        // creating usage, or calling the fake provider.
        var freshSupersededRequestId = Guid.NewGuid().ToString("N");
        var beforeSupersededRejection = await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id);
        var callsBeforeSupersededRejection = concurrentFactory.Provider.CallCount;
        var supersededRejection = await RegenerateAsync(original, freshSupersededRequestId);
        AssertFailedCode(supersededRejection, "MESSAGE_NOT_REGENERABLE");
        Assert.Equal(callsBeforeSupersededRejection, concurrentFactory.Provider.CallCount);
        var afterSupersededRejection = await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id);
        Assert.Equal(beforeSupersededRejection, afterSupersededRejection);
        using (var scope = concurrentFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.False(await db.ChatMessages.AnyAsync(message => message.ConversationId == conversation.Id && message.RequestId == freshSupersededRequestId));
            Assert.False(await db.UsageTransactions.AnyAsync(item => item.ConversationId == conversation.Id && item.RequestId == freshSupersededRequestId));
        }

        async Task<string> ReadOnlyRetryAsync(Guid target)
        {
            var before = await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id);
            var callsBeforeRetry = concurrentFactory.Provider.CallCount;
            var body = await RegenerateAsync(target, secondRequestId);
            Assert.Equal(callsBeforeRetry, concurrentFactory.Provider.CallCount);
            var after = await CaptureReplaySnapshotAsync(concurrentFactory, auth.PersonalWorkspace.Id, conversation.Id);
            Assert.Equal(before, after);
            return body;
        }

        var originalRetry = await ReadOnlyRetryAsync(original);
        if (legacy || historicallyTargetedOriginal)
            AssertCompletedReplayIdentity(originalRetry, sourceUser, winner);
        else
            AssertFailedCode(originalRetry, "REQUEST_ID_REUSED");

        AssertCompletedReplayIdentity(await ReadOnlyRetryAsync(winner), sourceUser, winner);

        var previousRetry = await ReadOnlyRetryAsync(previous);
        if (legacy || !historicallyTargetedOriginal)
            AssertCompletedReplayIdentity(previousRetry, sourceUser, winner);
        else
            AssertFailedCode(previousRetry, "REQUEST_ID_REUSED");

        AssertFailedCode(await ReadOnlyRetryAsync(laterTarget), "REQUEST_ID_REUSED");
        Assert.Equal(6, afterSupersededRejection.MessageCount);
        Assert.Equal(beforeRetries.UsageTransactionCount, afterSupersededRejection.UsageTransactionCount);
    }

    [Fact]
    public async Task Multiple_turns_keep_user_then_assistant_order_after_database_reload()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Ordering Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        await SendMessage(client, conversation.Id, "First turn", Guid.NewGuid().ToString("N"));
        await SendMessage(client, conversation.Id, "Second turn", Guid.NewGuid().ToString("N"));

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(["User", "Assistant", "User", "Assistant"], messages.Select(message => message.Role));
        Assert.Equal([1L, 2L, 3L, 4L], messages.Select(message => message.Sequence));
        Assert.Equal(["First turn", "Second turn"], messages.Where(message => message.Role == "User").Select(message => message.Content));
    }

    [Fact]
    public async Task Concurrent_new_turns_reserve_distinct_message_sequences()
    {
        using var client = concurrentFactory.CreateClient();
        var auth = await Register(client, "Concurrent Ordering Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        var csrfToken = csrf.GetProperty("token").GetString()!;

        var responses = await Task.WhenAll(
            SendConcurrentMessage(client, conversation.Id, "Concurrent first", csrfToken),
            SendConcurrentMessage(client, conversation.Id, "Concurrent second", csrfToken));

        foreach (var response in responses)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        }
        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(4, messages.Count);
        Assert.Equal([1L, 2L, 3L, 4L], messages.Select(message => message.Sequence));
        Assert.Equal(2, messages.Count(message => message.Role == "User"));
        Assert.Equal(2, messages.Count(message => message.Role == "Assistant"));
    }

    [Fact]
    public async Task High_contention_new_turns_eventually_reserve_distinct_message_sequences()
    {
        using var client = concurrentFactory.CreateClient();
        var auth = await Register(client, "High Contention Ordering Chat Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        var csrfToken = csrf.GetProperty("token").GetString()!;

        var responses = await Task.WhenAll(Enumerable.Range(1, 9)
            .Select(index => SendConcurrentMessage(client, conversation.Id, $"Concurrent burst {index}", csrfToken)));

        foreach (var response in responses)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        }

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(18, messages.Count);
        Assert.Equal(Enumerable.Range(1, 18).Select(value => (long)value), messages.Select(message => message.Sequence));
    }

    [Fact]
    public async Task Streaming_provider_failure_emits_failed_terminal_event_and_persists_failure()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Streaming Failure Owner");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var response = await SendMessage(client, conversation.Id, "[[mock-failure]]", Guid.NewGuid().ToString("N"), stream: true);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("event: message.started", body);
        Assert.Contains("event: message.failed", body);
        Assert.DoesNotContain("event: message.completed", body);

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/conversations/{conversation.Id}/messages");
        Assert.NotNull(messages);
        Assert.Equal(["User", "Assistant"], messages.Select(message => message.Role));
        Assert.Equal("Failed", messages[1].Status);
    }

    private static async Task<ChatRegenerationFinancialSnapshot> CaptureReplaySnapshotAsync(
        ConcurrentChatApiFactory testFactory, Guid workspaceId, Guid conversationId)
    {
        using var scope = testFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var conversation = await db.Conversations.AsNoTracking()
            .Where(item => item.Id == conversationId)
            .Select(item => new
            {
                item.Id, item.WorkspaceId, item.ProjectId, item.UserId, item.Title, item.Status,
                item.CreatedAt, item.UpdatedAt, item.LastMessageAt, item.NextMessageSequence,
            }).SingleAsync();
        var messages = await db.ChatMessages.AsNoTracking()
            .Where(item => item.ConversationId == conversationId)
            .OrderBy(item => item.Sequence)
            .Select(item => new
            {
                item.Id, item.ConversationId, item.Role, item.Content, item.Status, item.CreatedAt,
                item.Sequence, item.RequestId, item.RegenerationTargetMessageId, item.AttachmentManifestJson,
                item.ProviderKey, item.ModelKey, item.InputTokens, item.CachedInputTokens, item.OutputTokens,
                item.EstimatedCost, item.ActualCost, item.LatencyMs, item.FinishReason,
            }).ToListAsync();
        var usages = await db.UsageTransactions.AsNoTracking()
            .Where(item => item.ConversationId == conversationId && item.Feature == UsageFeature.Chat)
            .OrderBy(item => item.RequestId)
            .Select(item => new
            {
                item.Id, item.WorkspaceId, item.UserId, item.ProjectId, item.ConversationId, item.GenerationJobId,
                item.RequestId, item.Feature, item.Provider, item.Model, item.Status, item.InputTokens,
                item.CachedInputTokens, item.OutputTokens, item.ImageInputTokens, item.ImageOutputTokens,
                item.LatencyMs, item.EstimatedProviderCostUsd, item.ProviderCostUsd, item.ProviderCostKnown,
                item.ChargedAmount, item.ReversedAmount, item.IsBillable, item.ChargedUnit, item.Currency,
                item.CostBasis, item.PricingVersion, item.PricingSnapshotJson, item.CostEstimateJson,
                item.SafeMetadataJson, item.IsAnomalous, item.AnomalyCode, item.AnomalyDetectedAt,
                item.CreatedAt, item.ReservedAt, item.ActualRecordedAt, item.BillableAt, item.CompletedAt,
                item.RefundedAt, item.FailureCode,
            }).ToListAsync();
        var ledger = await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id)
            .Select(item => new
            {
                item.Id, item.WorkspaceId, item.CreditEntitlementId, item.UsageTransactionId,
                item.ReversesEntryId, item.Type, item.Amount, item.IdempotencyKey, item.Reason,
                item.ActorUserId, item.CreatedAt,
            }).ToListAsync();

        return new ChatRegenerationFinancialSnapshot(
            conversation.NextMessageSequence,
            conversation.UpdatedAt,
            conversation.LastMessageAt,
            JsonSerializer.Serialize(conversation),
            messages.Count,
            JsonSerializer.Serialize(messages),
            usages.Count,
            usages.Sum(item => item.ProviderCostUsd),
            usages.Sum(item => item.ChargedAmount),
            JsonSerializer.Serialize(usages),
            ledger.Count,
            ledger.Count(item => item.Type == CreditLedgerEntryType.Debit),
            ledger.Where(item => item.Type == CreditLedgerEntryType.Debit).Sum(item => item.Amount),
            ledger.Sum(item => item.Amount),
            JsonSerializer.Serialize(ledger));
    }

    private static async Task<UsageTransaction> ReadChatUsageAsync(ConcurrentChatApiFactory testFactory, Guid conversationId, string requestId)
    {
        using var scope = testFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.UsageTransactions.AsNoTracking().SingleAsync(item =>
            item.ConversationId == conversationId && item.Feature == UsageFeature.Chat && item.RequestId == requestId);
    }

    private static async Task<bool> HasUsageDebitAsync(ConcurrentChatApiFactory testFactory, Guid usageTransactionId)
    {
        using var scope = testFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.CreditLedgerEntries.AsNoTracking().AnyAsync(item =>
            item.UsageTransactionId == usageTransactionId && item.Type == CreditLedgerEntryType.Debit);
    }

    private static (Guid UserMessageId, Guid AssistantMessageId) CompletedReplayIdentity(string body)
    {
        using var completed = ExtractEventData(body, "message.completed");
        return (
            completed.RootElement.GetProperty("userMessage").GetProperty("id").GetGuid(),
            completed.RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid());
    }

    private static void AssertCompletedReplayIdentity(string body, Guid expectedUserMessageId, Guid expectedAssistantMessageId)
    {
        Assert.Contains("event: message.completed", body);
        var (userMessageId, assistantMessageId) = CompletedReplayIdentity(body);
        Assert.Equal(expectedUserMessageId, userMessageId);
        Assert.Equal(expectedAssistantMessageId, assistantMessageId);
    }

    private static void AssertFailedCode(string body, string expectedCode)
    {
        Assert.Contains("event: message.failed", body);
        using var failed = ExtractEventData(body, "message.failed");
        Assert.Equal(expectedCode, failed.RootElement.GetProperty("code").GetString());
    }

    private sealed record ChatRegenerationFinancialSnapshot(
        long NextMessageSequence,
        DateTime UpdatedAt,
        DateTime? LastMessageAt,
        string ConversationJson,
        int MessageCount,
        string ChatMessagesJson,
        int UsageTransactionCount,
        decimal ProviderCostTotalUsd,
        decimal ChargedAmountTotal,
        string UsageTransactionsJson,
        int CreditLedgerEntryCount,
        int UsageDebitEntryCount,
        long UsageDebitTotal,
        long CreditLedgerTotal,
        string CreditLedgerEntriesJson);

    private async Task<AuthResponse> Register(HttpClient client, string displayName)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName,
            email = $"chat-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en"
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<ConversationDto> CreateConversation(HttpClient client, Guid workspaceId)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, $"/api/workspaces/{workspaceId}/conversations", new { });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ConversationDto>())!;
    }

    private static async Task<HttpResponseMessage> SendMessage(HttpClient client, Guid conversationId, string content, string? requestId = null, bool stream = false) =>
        await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversationId}/messages{(stream ? "/stream" : string.Empty)}", new { content, requestId });

    private static async Task<HttpResponseMessage> SendConcurrentMessage(HttpClient client, Guid conversationId, string content, string csrfToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/conversations/{conversationId}/messages");
        request.Headers.Add("X-CSRF-TOKEN", csrfToken);
        request.Content = JsonContent.Create(new { content, requestId = Guid.NewGuid().ToString("N") });
        return await client.SendAsync(request);
    }

    private static async Task<T> SendWithCsrf<T>(HttpClient client, HttpMethod method, string path, object? payload)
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

    private static JsonDocument ExtractEventData(string body, string eventName)
    {
        var block = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .First(item => item.StartsWith($"event: {eventName}\n", StringComparison.Ordinal));
        var dataLine = block.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal));
        return JsonDocument.Parse(dataLine[6..]);
    }
}
