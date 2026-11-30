using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ChatSocketDisconnectAcceptanceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnecting_a_real_stream_cancels_provider_and_a_fresh_connection_can_complete(bool receiptAvailable)
    {
        using var factory = new SocketFactory();
        _ = factory.Services;
        var runtime = factory.Runtime!;
        using (var scope = runtime.Services.CreateScope())
        using (var concurrentScope = runtime.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database;
            var concurrentDatabase = concurrentScope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database;
            Assert.NotSame(database.GetDbConnection(), concurrentDatabase.GetDbConnection());
            await database.EnsureCreatedAsync();
        }

        var address = runtime.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Assert.StartsWith("http://127.0.0.1:", address);
        var cookies = new CookieContainer();
        using var session = OpenConnection(address, cookies);
        var user = await ReadbackCancellationFixtures.Register(session);
        var chat = await ReadbackCancellationFixtures.CreateConversation(session, user);
        var firstRequest = Guid.NewGuid().ToString("N");
        factory.Completion.BeginScenario(pauseAfterFirstDelta: true, receiptBeforePause: receiptAvailable);
        using (var streamConnection = OpenConnection(address, cookies))
        using (var request = await MessageAsync(streamConnection, chat.Id, firstRequest))
        using (var response = await streamConnection.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            string? line;
            do { line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            while (line is not null && !line.Contains("before-revocation", StringComparison.Ordinal));
            Assert.NotNull(line);
            await factory.Completion.FirstDeltaObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await factory.Completion.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await factory.Completion.EnumerationDisposed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var fresh = OpenConnection(address, cookies);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            using var scope = runtime.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(x => x.ConversationId == chat.Id && x.RequestId == firstRequest);
            if (usage.Status != UsageTransactionStatus.Pending || DateTime.UtcNow >= deadline)
            {
                Assert.Equal(receiptAvailable ? UsageTransactionStatus.Failed : UsageTransactionStatus.Cancelled, usage.Status);
                Assert.Equal(receiptAvailable ? PausingChatCompletion.SyntheticReceiptCost : 0m, usage.ProviderCostUsd);
                Assert.False(usage.IsBillable);
                Assert.Equal(0m, usage.ChargedAmount);
                var assistant = await db.ChatMessages.AsNoTracking().SingleAsync(x => x.ConversationId == chat.Id && x.Role == ChatMessageRole.Assistant);
                Assert.Equal(ChatMessageStatus.Failed, assistant.Status);
                Assert.Equal(string.Empty, assistant.Content);
                break;
            }
            await Task.Delay(25);
        }

        factory.Completion.BeginScenario(pauseAfterFirstDelta: false);
        using var retry = await MessageAsync(fresh, chat.Id, Guid.NewGuid().ToString("N"));
        using var resumed = await fresh.SendAsync(retry);
        resumed.EnsureSuccessStatusCode();
        Assert.Contains("event: message.completed", await resumed.Content.ReadAsStringAsync());
    }

    private static HttpClient OpenConnection(string address, CookieContainer cookies) =>
        new(new SocketsHttpHandler { UseProxy = false, CookieContainer = cookies, MaxResponseDrainSize = 0 })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };

    private static async Task<HttpRequestMessage> MessageAsync(HttpClient client, Guid conversationId, string requestId)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/conversations/{conversationId}/messages/stream")
        {
            Content = JsonContent.Create(new { content = "Synthetic connection check", requestId })
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return request;
    }

    private sealed class SocketFactory : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection database = new($"Data Source=chat-socket-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        public PausingChatCompletion Completion { get; } = new();
        public IHost? Runtime { get; private set; }

        public SocketFactory() => database.Open();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                // Keep the database alive across both hosts while each concurrent context owns its connection.
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options.UseSqlite(database.ConnectionString));
                services.RemoveAll<IChatCompletionService>();
                services.AddSingleton<IChatCompletionService>(Completion);
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var testServer = builder.Build();
            builder.ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0"));
            Runtime = builder.Build();
            Runtime.Start();
            testServer.Start();
            return testServer;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Runtime is not null)
            {
                Runtime.StopAsync().GetAwaiter().GetResult();
                Runtime.Dispose();
            }
            base.Dispose(disposing);
            if (disposing) database.Dispose();
        }
    }
}
