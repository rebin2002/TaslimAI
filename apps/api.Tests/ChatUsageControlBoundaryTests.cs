using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// A narrow negative boundary, not a Chat policy decision: ordinary Chat does not receive a provider
/// price estimate or call UsageCostControl today. The fake provider proves the path still runs with
/// UsageControls enabled and a known exhausted workspace. Applying the configured unknown-estimate
/// rule to Chat would require an explicit owner choice, so this qualification records rather than
/// changes that behavior.
/// </summary>
public sealed class ChatUsageControlBoundaryTests
{
    [DisposablePostgresFact]
    public async Task Ordinary_chat_still_reaches_the_fake_provider_under_an_exhausted_enabled_workspace_cap()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"usage_control_chat_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(baseConnectionString))
        {
            await admin.OpenAsync();
            await using var create = admin.CreateCommand();
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString)
                .Options;
            await using (var initialize = new TaslimDbContext(options))
                await initialize.Database.EnsureCreatedAsync();

            using var factory = new UsageControlledChatApiFactory(scopedConnectionString);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var conversation = await CreateConversationAsync(client, auth.PersonalWorkspace.Id);
            const string requestId = "usage-control-chat-boundary";

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var now = DateTime.UtcNow;
                db.UsageTransactions.Add(new UsageTransaction
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = auth.PersonalWorkspace.Id,
                    UserId = auth.User.Id,
                    RequestId = "usage-control-chat-known-spend",
                    Feature = UsageFeature.Image,
                    Provider = "synthetic-provider",
                    Model = "synthetic-model",
                    Status = UsageTransactionStatus.Completed,
                    ProviderCostUsd = 0.05m,
                    ProviderCostKnown = true,
                    ChargedAmount = 0m,
                    ReversedAmount = 0m,
                    IsBillable = false,
                    ChargedUnit = UsageChargeUnit.Usd,
                    Currency = UsageCurrencies.Usd,
                    CreatedAt = now,
                    ReservedAt = now,
                    ActualRecordedAt = now,
                    CompletedAt = now,
                    BillableAt = now,
                });
                await db.SaveChangesAsync();
            }

            // The same enabled workspace policy would deny a priced operation: the daily ceiling is $0
            // while the existing, known provider spend is $0.05. Chat supplies no new estimate, and its
            // controller does not invoke this policy, so this is deliberately only a boundary control.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var policy = new Taslim.Api.Usage.UsageCostControl(
                    db,
                    Microsoft.Extensions.Options.Options.Create(new Taslim.Api.Usage.UsageControlOptions
                    {
                        GuardrailsEnabled = true,
                        DailyWorkspaceProviderCostCeilingUsd = 0m,
                    }),
                    NullLogger<Taslim.Api.Usage.UsageCostControl>.Instance);
                var denied = await policy.CheckPreflightAsync(auth.PersonalWorkspace.Id, UsageFeature.Chat, 0.01m);
                Assert.False(denied.Allowed);
                Assert.Equal("DAILY_COST_CEILING_EXCEEDED", denied.RejectionCode);
            }

            using var request = await SendWithCsrfAsync(client, HttpMethod.Post,
                $"/api/conversations/{conversation.Id}/messages", new { content = "Synthetic Chat request under an exhausted cap.", requestId });
            Assert.Equal(HttpStatusCode.OK, request.StatusCode);
            var response = await request.Content.ReadFromJsonAsync<SendMessageResponse>();
            Assert.NotNull(response);
            Assert.Equal(ChatMessageStatus.Completed.ToString(), response.AssistantMessage.Status);
            Assert.True(response.AssistantMessage.IsTestResponse);

            using var verifyScope = factory.Services.CreateScope();
            var verify = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var usage = await verify.UsageTransactions.AsNoTracking().SingleAsync(item =>
                item.WorkspaceId == auth.PersonalWorkspace.Id && item.RequestId == requestId && item.Feature == UsageFeature.Chat);
            Assert.Equal(UsageTransactionStatus.Completed, usage.Status);
            Assert.Null(usage.EstimatedProviderCostUsd);
            Assert.Equal(0m, usage.ChargedAmount);
        }
        finally
        {
            await using var admin = new NpgsqlConnection(baseConnectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Usage Control Chat Boundary",
            email = $"usage-control-chat-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<ConversationDto> CreateConversationAsync(HttpClient client, Guid workspaceId)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, $"/api/workspaces/{workspaceId}/conversations", new { });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ConversationDto>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, HttpMethod method, string path, object payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    private sealed class UsageControlledChatApiFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Ai:OpenAI:Enabled", "false");
            builder.UseSetting("Ai:AllowMockProvider", "true");
            builder.UseSetting("Billing:CustomerChargingEnabled", "false");
            builder.UseSetting("UsageControls:GuardrailsEnabled", "true");
            builder.UseSetting("UsageControls:DailyWorkspaceProviderCostCeilingUsd", "0");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options.UseNpgsql(connectionString));
            });
        }
    }
}
