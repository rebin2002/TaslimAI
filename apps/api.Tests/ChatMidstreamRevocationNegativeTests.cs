using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ChatMidstreamRevocationNegativeTests : IClassFixture<ChatRevocationAcceptanceFactory>
{
    private const string Password = "StrongPassword!123";
    private readonly ChatRevocationAcceptanceFactory factory;

    public ChatMidstreamRevocationNegativeTests(ChatRevocationAcceptanceFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Repeated_session_membership_checks_use_current_account_and_workspace_state()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"chat-session-check-{Guid.NewGuid():N}@example.test");
        var userId = auth.User.Id;
        var workspaceId = auth.PersonalWorkspace.Id;
        await using var reader = factory.Services.CreateAsyncScope();
        var access = reader.ServiceProvider.GetRequiredService<WorkspaceAccessService>();
        await using var writer = factory.Services.CreateAsyncScope();
        var db = writer.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var user = db.Users.Where(account => account.Id == userId);
        var workspace = db.Workspaces.Where(item => item.Id == workspaceId);

        await user.ExecuteUpdateAsync(set => set.SetProperty(account => account.SecurityStamp, "TestStamp"));
        Assert.True(await access.IsSessionMemberAsync(userId, workspaceId, "TestStamp"));
        Assert.False(await access.IsSessionMemberAsync(userId, workspaceId, "teststamp"));
        Assert.False(await access.IsSessionMemberAsync(userId, workspaceId, null));
        await workspace.ExecuteUpdateAsync(set => set.SetProperty(item => item.IsArchived, true));
        Assert.False(await access.IsSessionMemberAsync(userId, workspaceId, "TestStamp"));
        await workspace.ExecuteUpdateAsync(set => set.SetProperty(item => item.IsArchived, false));
        await user.ExecuteUpdateAsync(set => set.SetProperty(account => account.IsActive, false));
        Assert.False(await access.IsSessionMemberAsync(userId, workspaceId, "TestStamp"));
    }

    [Fact]
    public async Task Session_revocation_during_stream_stops_provider_delta_before_completion()
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: true);
        var email = $"chat-revoke-{Guid.NewGuid():N}@example.test";
        using var streamingSession = factory.CreateClient();
        var auth = await Register(streamingSession, email);
        using var revokingSession = factory.CreateClient();
        await Login(revokingSession, email);
        var conversation = await CreateConversation(streamingSession, auth.PersonalWorkspace.Id);

        var streamTask = StartStream(streamingSession, conversation.Id);
        await factory.Provider.FirstDeltaObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var revoke = await SendWithCsrf(revokingSession, HttpMethod.Post, "/api/auth/sessions/revoke", null);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await streamingSession.GetAsync("/api/auth/me")).StatusCode);
        // Keep the synthetic provider idle: revoked sessions must cancel even if no next event arrives.
        await factory.Provider.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var body = await streamTask;
        await AssertProviderStoppedAsync();
        var evidence = await ReadEvidence(conversation.Id);
        Assert.DoesNotContain("after-revocation", body, StringComparison.Ordinal);
        Assert.DoesNotContain("event: message.completed", body, StringComparison.Ordinal);
        Assert.NotEqual(ChatMessageStatus.Completed, evidence.AssistantStatus);
        Assert.Equal(0, evidence.CompletedUsage);
        Assert.Equal(0m, evidence.ChargedAmount);
        Assert.Equal(0, evidence.BillableUsage);
    }

    [Fact]
    public async Task Workspace_membership_removal_during_stream_stops_provider_delta_before_completion()
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: true);
        var email = $"chat-membership-{Guid.NewGuid():N}@example.test";
        using var streamingSession = factory.CreateClient();
        var auth = await Register(streamingSession, email);
        var conversation = await CreateConversation(streamingSession, auth.PersonalWorkspace.Id);
        var streamTask = StartStream(streamingSession, conversation.Id);
        await factory.Provider.FirstDeltaObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var membership = await db.WorkspaceMembers.SingleAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.UserId == auth.User.Id);
            db.WorkspaceMembers.Remove(membership);
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.NotFound, (await streamingSession.GetAsync($"/api/conversations/{conversation.Id}/messages")).StatusCode);
        factory.Provider.Release();

        var body = await streamTask;
        await AssertProviderStoppedAsync();
        var evidence = await ReadEvidence(conversation.Id);
        Assert.DoesNotContain("after-revocation", body, StringComparison.Ordinal);
        Assert.DoesNotContain("event: message.completed", body, StringComparison.Ordinal);
        Assert.NotEqual(ChatMessageStatus.Completed, evidence.AssistantStatus);
        Assert.Equal(0, evidence.CompletedUsage);
        Assert.Equal(0m, evidence.ChargedAmount);
        Assert.Equal(0, evidence.BillableUsage);
    }

    [Fact]
    public async Task Session_revocation_during_regeneration_stream_stops_provider_delta_before_completion()
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: false);
        var email = $"chat-regenerate-revoke-{Guid.NewGuid():N}@example.test";
        using var streamingSession = factory.CreateClient();
        var auth = await Register(streamingSession, email);
        using var revokingSession = factory.CreateClient();
        await Login(revokingSession, email);
        var conversation = await CreateConversation(streamingSession, auth.PersonalWorkspace.Id);
        var initialBody = await StartStream(streamingSession, conversation.Id);
        var assistantId = ExtractEventData(initialBody, "message.completed").RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid();

        factory.Provider.BeginScenario(pauseAfterFirstDelta: true);
        var requestId = Guid.NewGuid().ToString("N");
        var regenerationTask = StartRegeneration(streamingSession, conversation.Id, assistantId, requestId);
        await factory.Provider.FirstDeltaObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var revoke = await SendWithCsrf(revokingSession, HttpMethod.Post, "/api/auth/sessions/revoke", null);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await streamingSession.GetAsync("/api/auth/me")).StatusCode);
        factory.Provider.Release();

        var body = await regenerationTask;
        await AssertProviderStoppedAsync();
        var evidence = await ReadEvidence(conversation.Id, requestId);
        Assert.DoesNotContain("after-revocation", body, StringComparison.Ordinal);
        Assert.DoesNotContain("event: message.completed", body, StringComparison.Ordinal);
        Assert.NotEqual(ChatMessageStatus.Completed, evidence.AssistantStatus);
        Assert.Equal(0, evidence.CompletedUsage);
        Assert.Equal(0m, evidence.ChargedAmount);
        Assert.Equal(0, evidence.BillableUsage);
    }

    [Fact]
    public async Task Workspace_membership_removal_during_regeneration_stream_stops_provider_delta_before_completion()
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: false);
        using var streamingSession = factory.CreateClient();
        var auth = await Register(streamingSession, $"chat-regenerate-membership-{Guid.NewGuid():N}@example.test");
        var conversation = await CreateConversation(streamingSession, auth.PersonalWorkspace.Id);
        var initialBody = await StartStream(streamingSession, conversation.Id);
        var assistantId = ExtractEventData(initialBody, "message.completed").RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid();

        factory.Provider.BeginScenario(pauseAfterFirstDelta: true);
        var requestId = Guid.NewGuid().ToString("N");
        var regenerationTask = StartRegeneration(streamingSession, conversation.Id, assistantId, requestId);
        await factory.Provider.FirstDeltaObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var membership = await db.WorkspaceMembers.SingleAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.UserId == auth.User.Id);
            db.WorkspaceMembers.Remove(membership);
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.NotFound, (await streamingSession.GetAsync($"/api/conversations/{conversation.Id}/messages")).StatusCode);
        factory.Provider.Release();

        var body = await regenerationTask;
        await AssertProviderStoppedAsync();
        var evidence = await ReadEvidence(conversation.Id, requestId);
        Assert.DoesNotContain("after-revocation", body, StringComparison.Ordinal);
        Assert.DoesNotContain("event: message.completed", body, StringComparison.Ordinal);
        Assert.NotEqual(ChatMessageStatus.Completed, evidence.AssistantStatus);
        Assert.Equal(0, evidence.CompletedUsage);
        Assert.Equal(0m, evidence.ChargedAmount);
        Assert.Equal(0, evidence.BillableUsage);
    }

    [Fact]
    public async Task Pre_revocation_regeneration_stream_control_completes_and_finalizes_usage()
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: false);
        using var client = factory.CreateClient();
        var auth = await Register(client, $"chat-regenerate-control-{Guid.NewGuid():N}@example.test");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var initialBody = await StartStream(client, conversation.Id);
        var assistantId = ExtractEventData(initialBody, "message.completed").RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid();
        var requestId = Guid.NewGuid().ToString("N");

        var body = await StartRegeneration(client, conversation.Id, assistantId, requestId);
        var evidence = await ReadEvidence(conversation.Id, requestId);
        Assert.Contains("event: message.delta", body);
        Assert.Contains("event: message.completed", body);
        Assert.Equal(ChatMessageStatus.Completed, evidence.AssistantStatus);
        Assert.Equal(1, evidence.CompletedUsage);
        Assert.Equal(1, evidence.BillableUsage);
    }

    [Fact]
    public async Task Pre_revocation_stream_control_completes_and_finalizes_usage()
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: false);
        using var client = factory.CreateClient();
        var auth = await Register(client, $"chat-control-{Guid.NewGuid():N}@example.test");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);

        var body = await StartStream(client, conversation.Id);
        var evidence = await ReadEvidence(conversation.Id);
        Assert.Contains("event: message.delta", body);
        Assert.Contains("event: message.completed", body);
        Assert.Equal(ChatMessageStatus.Completed, evidence.AssistantStatus);
        Assert.Equal(1, evidence.CompletedUsage);
        Assert.Equal(1, evidence.BillableUsage);
    }

    [Fact]
    public async Task An_observed_stop_is_final_even_if_membership_returns_before_the_provider_exits()
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: true, receiptBeforePause: true, waitForExplicitRelease: true);
        using var client = factory.CreateClient();
        var auth = await Register(client, $"stop-latch-{Guid.NewGuid():N}@example.test");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        var streaming = StartStream(client, conversation.Id);
        await factory.Provider.FirstDeltaObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var membership = await db.WorkspaceMembers.SingleAsync(x => x.UserId == auth.User.Id && x.WorkspaceId == auth.PersonalWorkspace.Id);
        try
        {
            db.WorkspaceMembers.Remove(membership);
            await db.SaveChangesAsync();
            await factory.Provider.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
            db.WorkspaceMembers.Add(membership);
            await db.SaveChangesAsync();
        }
        finally { factory.Provider.Release(); }

        var body = await streaming;
        Assert.DoesNotContain("event: message.completed", body);
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(x => x.ConversationId == conversation.Id);
        Assert.Equal(UsageTransactionStatus.Failed, usage.Status);
        Assert.Equal(PausingChatCompletion.SyntheticReceiptCost, usage.ProviderCostUsd);
        Assert.False(usage.IsBillable);
        Assert.Equal(0m, usage.ChargedAmount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reported_cost_survives_a_rolled_back_or_acknowledgement_lost_commit(bool committed)
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: false, receiptBeforePause: true);
        using var client = factory.CreateClient();
        var auth = await Register(client, $"settlement-{Guid.NewGuid():N}@example.test");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        factory.Settlement.Arm(committed);
        var body = await StartStream(client, conversation.Id);
        Assert.True(factory.Settlement.Fired);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(x => x.ConversationId == conversation.Id);
        var assistant = await db.ChatMessages.AsNoTracking().SingleAsync(x => x.ConversationId == conversation.Id && x.Role == ChatMessageRole.Assistant);
        Assert.Equal(PausingChatCompletion.SyntheticReceiptCost, usage.ProviderCostUsd);
        Assert.Equal(committed, usage.IsBillable);
        Assert.Equal(committed, body.Contains("event: message.completed", StringComparison.Ordinal));
        Assert.Equal(committed ? UsageTransactionStatus.Completed : UsageTransactionStatus.Failed, usage.Status);
        Assert.Equal(committed ? ChatMessageStatus.Completed : ChatMessageStatus.Failed, assistant.Status);
        if (!committed) Assert.Equal(0m, usage.ChargedAmount);
    }

    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(false, 1, true)]
    [InlineData(true, 1, true)]
    [InlineData(false, 3, false)]
    public async Task Serialization_retries_settlement_without_repeating_the_provider(bool regenerate, int aborts, bool wrapped)
    {
        factory.Provider.BeginScenario(pauseAfterFirstDelta: false, receiptBeforePause: true);
        using var client = factory.CreateClient();
        var auth = await Register(client, $"settlement-retry-{Guid.NewGuid():N}@example.test");
        var conversation = await CreateConversation(client, auth.PersonalWorkspace.Id);
        Guid? originalAssistant = null;
        if (regenerate)
        {
            var initial = await StartStream(client, conversation.Id);
            using var completed = ExtractEventData(initial, "message.completed");
            originalAssistant = completed.RootElement.GetProperty("assistantMessage").GetProperty("id").GetGuid();
            factory.Provider.BeginScenario(pauseAfterFirstDelta: false, receiptBeforePause: true);
        }

        factory.Settlement.ArmSerializationFailures(aborts, wrapped);
        var requestId = Guid.NewGuid().ToString("N");
        var body = originalAssistant.HasValue
            ? await StartRegeneration(client, conversation.Id, originalAssistant.Value, requestId)
            : await StartStream(client, conversation.Id);
        var evidence = await ReadEvidence(conversation.Id, regenerate ? requestId : null);
        Assert.Equal(aborts, factory.Settlement.SerializationFailures);
        Assert.Equal(1, factory.Provider.YieldedEventCount);
        var succeeded = aborts == 1;
        Assert.Equal(succeeded, body.Contains("event: message.completed", StringComparison.Ordinal));
        Assert.Equal(succeeded ? ChatMessageStatus.Completed : ChatMessageStatus.Failed, evidence.AssistantStatus);
        Assert.Equal(succeeded ? 1 : 0, evidence.CompletedUsage);
        Assert.Equal(succeeded ? 1 : 0, evidence.BillableUsage);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var rows = db.UsageTransactions.AsNoTracking().Where(row => row.ConversationId == conversation.Id);
        var usage = regenerate ? await rows.SingleAsync(row => row.RequestId == requestId) : await rows.SingleAsync();
        Assert.Equal(PausingChatCompletion.SyntheticReceiptCost, usage.ProviderCostUsd);
        if (!succeeded) Assert.Equal(0m, usage.ChargedAmount);
    }

    private async Task<string> StartStream(HttpClient client, Guid conversationId)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/conversations/{conversationId}/messages/stream")
        {
            Content = JsonContent.Create(new { content = "synthetic paused stream", requestId = Guid.NewGuid().ToString("N") })
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<string> StartRegeneration(HttpClient client, Guid conversationId, Guid assistantId, string requestId)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, $"/api/conversations/{conversationId}/messages/{assistantId}/regenerate", new { requestId });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<(ChatMessageStatus? AssistantStatus, int CompletedUsage, decimal ChargedAmount, int BillableUsage)> ReadEvidence(Guid conversationId, string? requestId = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var assistant = await db.ChatMessages
            .Where(item => item.ConversationId == conversationId && item.Role == ChatMessageRole.Assistant)
            .OrderByDescending(item => item.Sequence)
            .FirstOrDefaultAsync();
        var usageQuery = db.UsageTransactions.Where(item => item.ConversationId == conversationId);
        if (requestId is not null) usageQuery = usageQuery.Where(item => item.RequestId == requestId);
        var usage = await usageQuery.ToListAsync();
        return (assistant?.Status, usage.Count(item => item.Status == UsageTransactionStatus.Completed), usage.Sum(item => item.ChargedAmount), usage.Count(item => item.IsBillable));
    }

    private async Task AssertProviderStoppedAsync()
    {
        await factory.Provider.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await factory.Provider.EnumerationDisposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.InRange(factory.Provider.YieldedEventCount, 1, 2);
    }

    private static JsonDocument ExtractEventData(string body, string eventName)
    {
        var block = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .First(item => item.StartsWith($"event: {eventName}\n", StringComparison.Ordinal));
        var dataLine = block.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal));
        return JsonDocument.Parse(dataLine[6..]);
    }

    private static async Task<AuthResponse> Register(HttpClient client, string email)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new { displayName = "Synthetic Chat User", email, password = Password, preferredLanguage = "en" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task Login(HttpClient client, string email)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/login", new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<ConversationDto> CreateConversation(HttpClient client, Guid workspaceId)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, $"/api/workspaces/{workspaceId}/conversations", new { });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ConversationDto>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}

public sealed class ChatRevocationAcceptanceFactory : WebApplicationFactory<Program>
{
    private readonly SqliteConnection connection = new("DataSource=:memory:");
    public PausingChatCompletion Provider { get; } = new();
    public ChatSettlementTestInterceptor Settlement { get; } = new();

    public ChatRevocationAcceptanceFactory() => connection.Open();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, TestServerPeerStartupFilter>();
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddSingleton(connection);
            services.AddDbContext<TaslimDbContext>(options => options.UseSqlite(connection).AddInterceptors(Settlement));
            services.RemoveAll<IChatCompletionService>();
            services.AddSingleton<IChatCompletionService>(Provider);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) connection.Dispose();
    }
}

public sealed class ChatSettlementTestInterceptor : DbTransactionInterceptor
{
    private bool armed;
    private bool afterCommit;
    private int remainingSerializationFailures;
    private bool wrapSerializationFailure;
    public int SerializationFailures { get; private set; }
    public bool Fired { get; private set; }

    public void ArmSerializationFailures(int count, bool wrapped)
    {
        Arm(afterCommit: false);
        remainingSerializationFailures = count;
        wrapSerializationFailure = wrapped;
    }

    public void Arm(bool afterCommit)
    {
        this.afterCommit = afterCommit;
        remainingSerializationFailures = 0;
        SerializationFailures = 0;
        Fired = false;
        armed = true;
    }

    private void Check(DbContext? context, bool committed)
    {
        if (!armed || committed != afterCommit || context is null) return;
        if (!context.ChangeTracker.Entries<UsageTransaction>().Any(x => x.Entity.Status == UsageTransactionStatus.Completed)) return;
        Fired = true;
        if (remainingSerializationFailures > 0)
        {
            SerializationFailures++;
            armed = --remainingSerializationFailures > 0;
            var error = new PostgresException("Synthetic serialization conflict.", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
            if (wrapSerializationFailure)
                throw new InvalidOperationException("Synthetic transient failure.", new DbUpdateException("Synthetic update failure.", error));
            throw error;
        }
        armed = false;
        throw new IOException("Synthetic chat transaction acknowledgement failure.");
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Check(eventData.Context, false);
        return ValueTask.FromResult(result);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Check(eventData.Context, true);
        return Task.CompletedTask;
    }
}

public sealed class PausingChatCompletion : IChatCompletionService
{
    private TaskCompletionSource<bool> firstDeltaObserved = NewSignal();
    private TaskCompletionSource<bool> release = NewSignal();
    private TaskCompletionSource<bool> cancellationObserved = NewSignal();
    private TaskCompletionSource<bool> enumerationDisposed = NewSignal();
    private int yieldedEventCount;
    public const decimal SyntheticReceiptCost = 0.0123m;
    private bool pauseAfterFirstDelta;
    private bool receiptBeforePause;
    private bool waitForExplicitRelease;

    public TaskCompletionSource<bool> FirstDeltaObserved => firstDeltaObserved;
    public TaskCompletionSource<bool> CancellationObserved => cancellationObserved;
    public TaskCompletionSource<bool> EnumerationDisposed => enumerationDisposed;
    public int YieldedEventCount => Volatile.Read(ref yieldedEventCount);

    public void BeginScenario(bool pauseAfterFirstDelta, bool receiptBeforePause = false, bool waitForExplicitRelease = false)
    {
        this.receiptBeforePause = receiptBeforePause;
        this.waitForExplicitRelease = waitForExplicitRelease;
        this.pauseAfterFirstDelta = pauseAfterFirstDelta;
        firstDeltaObserved = NewSignal();
        release = NewSignal();
        cancellationObserved = NewSignal();
        enumerationDisposed = NewSignal();
        Interlocked.Exchange(ref yieldedEventCount, 0);
        if (!pauseAfterFirstDelta) release.TrySetResult(true);
    }

    public void Release() => release.TrySetResult(true);

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var registration = cancellationToken.Register(() => cancellationObserved.TrySetResult(true));
        try
        {
            Interlocked.Increment(ref yieldedEventCount);
            yield return new AiMessageDelta("before-revocation");
            if (receiptBeforePause)
            {
                yield return new AiMessageCompleted(new AiUsageMetadata("synthetic", "synthetic", null, null, null,
                    SyntheticReceiptCost, SyntheticReceiptCost, 0, "synthetic", true));
                firstDeltaObserved.TrySetResult(true);
                if (pauseAfterFirstDelta)
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10), waitForExplicitRelease ? CancellationToken.None : cancellationToken);
                yield break;
            }
            firstDeltaObserved.TrySetResult(true);
            if (pauseAfterFirstDelta) await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Interlocked.Increment(ref yieldedEventCount);
            yield return new AiMessageDelta("after-revocation");
            Interlocked.Increment(ref yieldedEventCount);
            yield return new AiMessageCompleted(new AiUsageMetadata("synthetic", "synthetic", null, null, null, 0m, 0m, 0, "synthetic", true));
        }
        finally
        {
            // WaitAsync can unwind and dispose the registration while Cancel is invoking callbacks.
            // Observe the provider's own token at enumeration exit as well.
            if (cancellationToken.IsCancellationRequested) cancellationObserved.TrySetResult(true);
            enumerationDisposed.TrySetResult(true);
        }
    }

    public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
