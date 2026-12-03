using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Documents;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Exercises ordinary authenticated generation and paid Chat HTTP admission against the real API
/// and PostgreSQL. Server-owned quotes supply the estimates; the worker is disabled and paid Chat
/// is routed only to a synthetic provider. Neither request supplies a trusted cost field.
/// </summary>
public sealed class AuthenticatedHttpUserBudgetContentionTests
{
    private const decimal PerJobQuoteUsd = 0.60m;
    private const decimal UserLimitUsd = 1.00m;

    [DisposablePostgresFact]
    public async Task Concurrent_authenticated_jobs_in_two_workspaces_share_one_atomic_user_cap()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_user_budget_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString)
                .Options;
            await using (var initialize = new TaslimDbContext(dbOptions))
                await initialize.Database.EnsureCreatedAsync();

            var requestGate = new TwoRequestGate();
            using var factory = new HttpUserBudgetApiFactory(scopedConnectionString, requestGate);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var secondWorkspaceId = await CreateSecondWorkspaceAsync(factory, auth.User.Id);

            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var firstRequest = CreateDocumentRequest(auth.PersonalWorkspace.Id, csrf.GetProperty("token").GetString()!);
            using var secondRequest = CreateDocumentRequest(secondWorkspaceId, csrf.GetProperty("token").GetString()!);
            var responses = await Task.WhenAll(client.SendAsync(firstRequest), client.SendAsync(secondRequest));
            try
            {
                Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Accepted));
                var rejected = Assert.Single(responses.Where(response => response.StatusCode == HttpStatusCode.BadRequest));
                var error = await rejected.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("USER_COST_CAP_EXCEEDED", error.GetProperty("error").GetProperty("code").GetString());

                using var verification = factory.Services.CreateScope();
                var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var jobs = await db.GenerationJobs.AsNoTracking()
                    .Where(job => job.CreatedByUserId == auth.User.Id)
                    .ToListAsync();
                var reservations = await db.UsageTransactions.AsNoTracking()
                    .Where(row => row.UserId == auth.User.Id)
                    .ToListAsync();
                var providerAttempts = await db.GenerationProviderAttempts.AsNoTracking()
                    .Where(attempt => attempt.GenerationJob.CreatedByUserId == auth.User.Id)
                    .CountAsync();

                Assert.Single(jobs);
                Assert.Equal(GenerationJobStatus.Queued, jobs[0].Status);
                Assert.Equal(PerJobQuoteUsd, jobs[0].EstimatedProviderCostUsd);
                Assert.True(jobs[0].EstimatedProviderCostKnown);
                var reservation = Assert.Single(reservations);
                Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
                Assert.Equal(PerJobQuoteUsd, reservation.EstimatedProviderCostUsd);
                Assert.Equal(0m, reservation.ChargedAmount);
                Assert.Equal(PerJobQuoteUsd, reservations.Sum(ExposureUsd));
                Assert.True(reservations.Sum(ExposureUsd) <= UserLimitUsd);
                Assert.Equal(0, providerAttempts);
                Assert.Equal(0, factory.DocumentProvider.Calls);

                var publicFree = verification.ServiceProvider
                    .GetRequiredService<Microsoft.Extensions.Options.IOptions<Taslim.Api.Usage.PublicFreeTierPolicyOptions>>()
                    .Value;
                Assert.False(publicFree.Enabled);
                var charging = verification.ServiceProvider
                    .GetRequiredService<Microsoft.Extensions.Options.IOptions<BillingOptions>>()
                    .Value;
                Assert.False(charging.CustomerChargingEnabled);
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Pending_movie_and_ordinary_document_admission_share_one_cross_workspace_user_cap()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_movie_user_budget_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString)
                .Options;
            await using (var initialize = new TaslimDbContext(dbOptions))
                await initialize.Database.EnsureCreatedAsync();

            var requestGate = new TwoRequestGate();
            using var factory = new HttpUserBudgetApiFactory(scopedConnectionString, requestGate);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var documentWorkspaceId = await CreateSecondWorkspaceAsync(factory, auth.User.Id);
            var movie = await SeedApprovedMovieAsync(factory, auth.User.Id, auth.PersonalWorkspace.Id);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var documentRequest = CreateDocumentRequest(documentWorkspaceId, csrf.GetProperty("token").GetString()!);
            var movieRequest = CreateMovieRequest(auth.PersonalWorkspace.Id, movie, movie.ClipId);
            using var movieScope = factory.Services.CreateScope();
            var movieJobs = movieScope.ServiceProvider.GetRequiredService<IGenerationJobService>();

            var movieTask = Task.Run(async () =>
            {
                await requestGate.WaitAsync(CancellationToken.None);
                try
                {
                    var job = await movieJobs.CreatePendingMovieProductionAsync(
                        auth.User.Id, movieRequest, $"movie-budget-{Guid.NewGuid():N}",
                        cancellationToken: CancellationToken.None, requestId: $"movie-budget:{Guid.NewGuid():N}");
                    return new PendingMovieAdmission(job, null);
                }
                catch (GenerationJobValidationException exception)
                {
                    return new PendingMovieAdmission(null, exception.Code);
                }
            });
            var documentTask = client.SendAsync(documentRequest);
            await Task.WhenAll(movieTask, documentTask);
            var movieResult = await movieTask;
            using var documentResponse = await documentTask;

            string? documentErrorCode = null;
            if (documentResponse.StatusCode == HttpStatusCode.BadRequest)
            {
                var error = await documentResponse.Content.ReadFromJsonAsync<JsonElement>();
                documentErrorCode = error.GetProperty("error").GetProperty("code").GetString();
            }
            var documentAccepted = documentResponse.StatusCode == HttpStatusCode.Accepted;
            Assert.True(documentAccepted || documentErrorCode == "USER_COST_CAP_EXCEEDED");
            Assert.True(movieResult.Job is not null || movieResult.ErrorCode == "USER_COST_CAP_EXCEEDED");
            Assert.Equal(1, (documentAccepted ? 1 : 0) + (movieResult.Job is not null ? 1 : 0));

            if (movieResult.Job is not null)
            {
                using var links = factory.Services.CreateScope();
                await LinkDurableProductionRowsAsync(
                    links.ServiceProvider.GetRequiredService<TaslimDbContext>(), movie, movieResult.Job.Id, auth.User.Id);
                using var publisher = factory.Services.CreateScope();
                var published = await publisher.ServiceProvider.GetRequiredService<IGenerationJobService>()
                    .PublishPendingMovieProductionAsync(auth.User.Id, movieResult.Job.Id);
                Assert.NotNull(published);
                Assert.Equal(GenerationJobStatus.Queued, published!.Status);
            }

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var jobs = await db.GenerationJobs.AsNoTracking().Where(job => job.CreatedByUserId == auth.User.Id).ToListAsync();
            var reservations = await db.UsageTransactions.AsNoTracking().Where(row => row.UserId == auth.User.Id).ToListAsync();
            var providerAttempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(attempt => attempt.GenerationJob.CreatedByUserId == auth.User.Id)
                .CountAsync();
            Assert.Single(jobs);
            Assert.Equal(GenerationJobStatus.Queued, jobs[0].Status);
            Assert.Equal(PerJobQuoteUsd, jobs[0].EstimatedProviderCostUsd);
            var reservation = Assert.Single(reservations);
            Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
            Assert.Equal(PerJobQuoteUsd, reservation.EstimatedProviderCostUsd);
            Assert.Equal(0m, reservation.ChargedAmount);
            Assert.Equal(PerJobQuoteUsd, reservations.Sum(ExposureUsd));
            Assert.True(reservations.Sum(ExposureUsd) <= UserLimitUsd);
            Assert.Equal(0, providerAttempts);
            Assert.Equal(0, factory.DocumentProvider.Calls);
            AssertSafetyFeaturesDisabled(verification.ServiceProvider);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Concurrent_pending_movie_same_key_replay_keeps_one_reservation_through_publication()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_movie_replay_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString)
                .Options;
            await using (var initialize = new TaslimDbContext(dbOptions))
                await initialize.Database.EnsureCreatedAsync();

            var requestGate = new TwoRequestGate();
            using var factory = new HttpUserBudgetApiFactory(scopedConnectionString, requestGate);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var movie = await SeedApprovedMovieAsync(factory, auth.User.Id, auth.PersonalWorkspace.Id);
            var request = CreateMovieRequest(auth.PersonalWorkspace.Id, movie, movie.ClipId);
            var idempotencyKey = $"movie-replay-{Guid.NewGuid():N}";

            Task<GenerationJob> SubmitAsync() => SubmitPendingMovieAfterGateAsync(
                factory, requestGate, auth.User.Id, request, idempotencyKey);
            var firstTask = SubmitAsync();
            var replayTask = SubmitAsync();
            await Task.WhenAll(firstTask, replayTask);
            var first = await firstTask;
            var replay = await replayTask;
            Assert.Equal(first.Id, replay.Id);
            Assert.Equal(GenerationJobStatus.Pending, first.Status);
            Assert.Equal(GenerationJobStatus.Pending, replay.Status);

            using (var beforePublish = factory.Services.CreateScope())
            {
                var db = beforePublish.ServiceProvider.GetRequiredService<TaslimDbContext>();
                Assert.Equal(1, await db.GenerationJobs.CountAsync(job => job.CreatedByUserId == auth.User.Id && job.IdempotencyKey == idempotencyKey));
                var reservation = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == first.Id);
                Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
                Assert.Equal(PerJobQuoteUsd, reservation.EstimatedProviderCostUsd);
                Assert.Equal(0m, reservation.ChargedAmount);
            }

            using (var links = factory.Services.CreateScope())
                await LinkDurableProductionRowsAsync(
                    links.ServiceProvider.GetRequiredService<TaslimDbContext>(), movie, first.Id, auth.User.Id);
            using (var publisher = factory.Services.CreateScope())
            {
                var published = await publisher.ServiceProvider.GetRequiredService<IGenerationJobService>()
                    .PublishPendingMovieProductionAsync(auth.User.Id, first.Id);
                Assert.NotNull(published);
                Assert.Equal(GenerationJobStatus.Queued, published!.Status);
            }

            using var verification = factory.Services.CreateScope();
            var verificationDb = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Equal(1, await verificationDb.GenerationJobs.CountAsync(job => job.CreatedByUserId == auth.User.Id));
            var durable = await verificationDb.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == first.Id);
            Assert.Equal(UsageTransactionStatus.Pending, durable.Status);
            Assert.Equal(PerJobQuoteUsd, durable.EstimatedProviderCostUsd);
            Assert.Equal(0m, durable.ChargedAmount);
            Assert.Equal(1, await verificationDb.UsageTransactions.CountAsync(row => row.UserId == auth.User.Id));
            Assert.Equal(0, await verificationDb.GenerationProviderAttempts.CountAsync(attempt => attempt.GenerationJob.CreatedByUserId == auth.User.Id));
            Assert.Equal(0, factory.DocumentProvider.Calls);
            AssertSafetyFeaturesDisabled(verification.ServiceProvider);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public Task Generation_first_blocks_fresh_paid_chat_across_workspaces() =>
        VerifyChatAndDocumentAdmissionOrderAsync(documentFirst: true);

    [DisposablePostgresFact]
    public Task Fresh_paid_chat_first_blocks_document_job_across_workspaces() =>
        VerifyChatAndDocumentAdmissionOrderAsync(documentFirst: false);

    [DisposablePostgresFact]
    public async Task Concurrent_fresh_paid_chat_and_document_job_share_one_postgres18_user_cap()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_chat_race_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            await using (var initialize = new TaslimDbContext(dbOptions)) await initialize.Database.EnsureCreatedAsync();

            var gate = new TwoRequestGate();
            using var factory = new HttpUserBudgetApiFactory(scoped, gate, gateDocumentRequests: true, gateChatRequests: true);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var otherWorkspace = await CreateSecondWorkspaceAsync(factory, auth.User.Id);
            var conversation = await CreateConversationAsync(client, otherWorkspace);
            await SeedLongChatContextAsync(factory, conversation.Id);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var chatRequest = CreateChatRequest(conversation.Id, csrf.GetProperty("token").GetString()!, "pg18-race-chat-001", stream: true);
            using var documentRequest = CreateDocumentRequest(auth.PersonalWorkspace.Id, csrf.GetProperty("token").GetString()!);

            var chatTask = client.SendAsync(chatRequest);
            var documentTask = client.SendAsync(documentRequest);
            await Task.WhenAll(chatTask, documentTask);
            using var chatResponse = await chatTask;
            using var documentResponse = await documentTask;
            var chatAdmitted = chatResponse.StatusCode == HttpStatusCode.OK;
            var documentAdmitted = documentResponse.StatusCode == HttpStatusCode.Accepted;
            Assert.NotEqual(chatAdmitted, documentAdmitted);
            var rejected = chatAdmitted ? documentResponse : chatResponse;
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal("USER_COST_CAP_EXCEEDED", await ReadErrorCodeAsync(rejected));
            Assert.Equal(chatAdmitted ? 1 : 0, factory.PaidChatProvider.Calls);

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var reservations = await db.UsageTransactions.AsNoTracking().Where(row => row.UserId == auth.User.Id).ToListAsync();
            Assert.Single(reservations);
            Assert.True(reservations[0].EstimatedProviderCostUsd > 0m);
            Assert.Equal(0m, reservations[0].ChargedAmount);
            AssertSafetyFeaturesDisabled(verification.ServiceProvider);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public Task Unpriced_paid_stream_refuses_with_http_status_before_reservation_or_provider_call() =>
        VerifyUnpricedPaidStreamRefusalAsync(budgetControlsEnabled: true);

    [DisposablePostgresFact]
    public Task Unpriced_paid_stream_refuses_before_dispatch_even_without_a_configured_limit() =>
        VerifyUnpricedPaidStreamRefusalAsync(budgetControlsEnabled: false);

    private async Task VerifyUnpricedPaidStreamRefusalAsync(bool budgetControlsEnabled)
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_chat_unknown_price_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            await using (var initialize = new TaslimDbContext(dbOptions)) await initialize.Database.EnsureCreatedAsync();

            using var factory = new HttpUserBudgetApiFactory(scoped, new TwoRequestGate(), gateDocumentRequests: false,
                invalidChatPrice: true, budgetControlsEnabled: budgetControlsEnabled);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var conversation = await CreateConversationAsync(client, auth.PersonalWorkspace.Id);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var request = CreateChatRequest(conversation.Id, csrf.GetProperty("token").GetString()!, "unpriced-chat-stream-001", stream: true);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("COST_ESTIMATE_UNKNOWN", await ReadErrorCodeAsync(response));
            Assert.Equal(0, factory.PaidChatProvider.Calls);

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(row => row.UserId == auth.User.Id && row.Feature == UsageFeature.Chat));
            AssertSafetyFeaturesDisabled(verification.ServiceProvider);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Paid_chat_failure_without_receipt_keeps_hold_and_same_request_retry_does_not_dispatch_again()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_chat_uncertain_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            await using (var initialize = new TaslimDbContext(dbOptions)) await initialize.Database.EnsureCreatedAsync();

            using var factory = new HttpUserBudgetApiFactory(scoped, new TwoRequestGate(), gateDocumentRequests: false, failChatWithoutReceipt: true);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var conversation = await CreateConversationAsync(client, auth.PersonalWorkspace.Id);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var first = CreateChatRequest(conversation.Id, csrf.GetProperty("token").GetString()!, "uncertain-chat-request-001");
            using var firstResponse = await client.SendAsync(first);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, firstResponse.StatusCode);
            Assert.Equal(1, factory.PaidChatProvider.Calls);

            using var retry = CreateChatRequest(conversation.Id, csrf.GetProperty("token").GetString()!, "uncertain-chat-request-001");
            using var retryResponse = await client.SendAsync(retry);
            Assert.Equal(HttpStatusCode.Conflict, retryResponse.StatusCode);
            Assert.Equal("MESSAGE_IN_PROGRESS", await ReadErrorCodeAsync(retryResponse));
            Assert.Equal(1, factory.PaidChatProvider.Calls);

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var reservation = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.UserId == auth.User.Id && row.Feature == UsageFeature.Chat);
            Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
            Assert.True(reservation.EstimatedProviderCostUsd > 0m);
            Assert.Equal(0m, reservation.ChargedAmount);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Paid_regeneration_uses_the_same_shared_user_cap_and_refuses_before_second_provider_call()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_chat_regen_cap_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            await using (var initialize = new TaslimDbContext(dbOptions)) await initialize.Database.EnsureCreatedAsync();

            using var factory = new HttpUserBudgetApiFactory(scoped, new TwoRequestGate(), gateDocumentRequests: false, userLimitUsd: 0.80m);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var conversation = await CreateConversationAsync(client, auth.PersonalWorkspace.Id);
            await SeedLongChatContextAsync(factory, conversation.Id);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            var csrfToken = csrf.GetProperty("token").GetString()!;
            using var send = CreateChatRequest(conversation.Id, csrfToken, "paid-chat-for-regen-001");
            using var sendResponse = await client.SendAsync(send);
            Assert.Equal(HttpStatusCode.OK, sendResponse.StatusCode);
            var sent = (await sendResponse.Content.ReadFromJsonAsync<SendMessageResponse>())!;
            Assert.Equal(1, factory.PaidChatProvider.Calls);

            using var regenerate = new HttpRequestMessage(HttpMethod.Post,
                $"/api/conversations/{conversation.Id}/messages/{sent.AssistantMessage.Id}/regenerate");
            regenerate.Headers.Add("X-CSRF-TOKEN", csrfToken);
            regenerate.Content = JsonContent.Create(new { requestId = "paid-chat-regeneration-001" });
            using var regenerateResponse = await client.SendAsync(regenerate);
            Assert.Equal(HttpStatusCode.BadRequest, regenerateResponse.StatusCode);
            Assert.Equal("USER_COST_CAP_EXCEEDED", await ReadErrorCodeAsync(regenerateResponse));
            Assert.Equal(1, factory.PaidChatProvider.Calls);

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Single(await db.UsageTransactions.AsNoTracking().Where(row => row.UserId == auth.User.Id && row.Feature == UsageFeature.Chat).ToListAsync());
            var failedRegeneration = await db.ChatMessages.AsNoTracking().SingleAsync(row => row.RequestId == "paid-chat-regeneration-001");
            Assert.Equal(ChatMessageStatus.Failed, failedRegeneration.Status);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Disabled_spending_controls_preserve_priced_chat_availability_and_record_the_estimate()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_chat_no_limits_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            await using (var initialize = new TaslimDbContext(dbOptions)) await initialize.Database.EnsureCreatedAsync();

            using var factory = new HttpUserBudgetApiFactory(scoped, new TwoRequestGate(), gateDocumentRequests: false,
                budgetControlsEnabled: false, userLimitUsd: 0m);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var conversation = await CreateConversationAsync(client, auth.PersonalWorkspace.Id);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var request = CreateChatRequest(conversation.Id, csrf.GetProperty("token").GetString()!, "no-limits-priced-request-001");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, factory.PaidChatProvider.Calls);

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var reservation = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.UserId == auth.User.Id && row.Feature == UsageFeature.Chat);
            Assert.Equal(UsageTransactionStatus.Completed, reservation.Status);
            Assert.True(reservation.EstimatedProviderCostUsd > 0m);
            Assert.True(reservation.ProviderCostKnown);
            Assert.Equal(0m, reservation.ChargedAmount);
            Assert.False(verification.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GenerationBudgetOptions>>().Value.Enabled);
            Assert.False(verification.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<UsageControlOptions>>().Value.GuardrailsEnabled);
            AssertSafetyFeaturesDisabled(verification.ServiceProvider);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    private async Task VerifyChatAndDocumentAdmissionOrderAsync(bool documentFirst)
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_chat_order_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped).Options;
            await using (var initialize = new TaslimDbContext(dbOptions)) await initialize.Database.EnsureCreatedAsync();

            using var factory = new HttpUserBudgetApiFactory(scoped, new TwoRequestGate(), gateDocumentRequests: false);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var secondWorkspace = await CreateSecondWorkspaceAsync(factory, auth.User.Id);
            var chatWorkspace = documentFirst ? secondWorkspace : auth.PersonalWorkspace.Id;
            var documentWorkspace = documentFirst ? auth.PersonalWorkspace.Id : secondWorkspace;
            var conversation = await CreateConversationAsync(client, chatWorkspace);
            await SeedLongChatContextAsync(factory, conversation.Id);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            var csrfToken = csrf.GetProperty("token").GetString()!;

            if (documentFirst)
            {
                using var document = await client.SendAsync(CreateDocumentRequest(documentWorkspace, csrfToken));
                Assert.Equal(HttpStatusCode.Accepted, document.StatusCode);
                using var chat = await client.SendAsync(CreateChatRequest(conversation.Id, csrfToken, "chat-after-document-001", stream: true));
                Assert.Equal(HttpStatusCode.BadRequest, chat.StatusCode);
                Assert.Equal("USER_COST_CAP_EXCEEDED", await ReadErrorCodeAsync(chat));
                Assert.Equal(0, factory.PaidChatProvider.Calls);
            }
            else
            {
                using var chat = await client.SendAsync(CreateChatRequest(conversation.Id, csrfToken, "chat-before-document-001"));
                Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
                Assert.Equal(1, factory.PaidChatProvider.Calls);
                using var document = await client.SendAsync(CreateDocumentRequest(documentWorkspace, csrfToken));
                Assert.Equal(HttpStatusCode.BadRequest, document.StatusCode);
                Assert.Equal("USER_COST_CAP_EXCEEDED", await ReadErrorCodeAsync(document));
            }

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var reservations = await db.UsageTransactions.AsNoTracking().Where(row => row.UserId == auth.User.Id).ToListAsync();
            Assert.Single(reservations);
            Assert.True(reservations[0].EstimatedProviderCostUsd > 0m);
            Assert.Equal(0m, reservations[0].ChargedAmount);
            if (!documentFirst)
            {
                Assert.Equal(UsageFeature.Chat, reservations[0].Feature);
                Assert.Equal(UsageTransactionStatus.Completed, reservations[0].Status);
                Assert.True(reservations[0].ProviderCostKnown);
                Assert.True(reservations[0].EstimatedProviderCostUsd > reservations[0].ProviderCostUsd);
                Assert.Equal(0.44096m, reservations[0].ProviderCostUsd);
            }
            AssertSafetyFeaturesDisabled(verification.ServiceProvider);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    private static async Task<ConversationDto> CreateConversationAsync(HttpClient client, Guid workspaceId)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{workspaceId}/conversations");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(new { });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ConversationDto>())!;
    }

    private static async Task SeedLongChatContextAsync(HttpUserBudgetApiFactory factory, Guid conversationId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var conversation = await db.Conversations.SingleAsync(item => item.Id == conversationId);
        var now = DateTime.UtcNow.AddMinutes(-1);
        db.ChatMessages.AddRange(Enumerable.Range(1, 5).Select(sequence => new ChatMessage
        {
            Id = Guid.NewGuid(),
            ConversationId = conversationId,
            Role = sequence % 2 == 0 ? ChatMessageRole.Assistant : ChatMessageRole.User,
            Content = new string('x', 20_000),
            Status = ChatMessageStatus.Completed,
            CreatedAt = now.AddTicks(sequence),
            Sequence = sequence,
        }));
        conversation.NextMessageSequence = 10;
        await db.SaveChangesAsync();
    }

    private static HttpRequestMessage CreateChatRequest(Guid conversationId, string csrfToken, string requestId, bool stream = false)
    {
        var suffix = stream ? "/stream" : string.Empty;
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/conversations/{conversationId}/messages{suffix}");
        request.Headers.Add("X-CSRF-TOKEN", csrfToken);
        request.Content = JsonContent.Create(new { content = "A fresh paid Chat request.", requestId });
        return request;
    }

    private static async Task<string?> ReadErrorCodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("error").GetProperty("code").GetString();
    }

    private static async Task<GenerationJob> SubmitPendingMovieAfterGateAsync(
        HttpUserBudgetApiFactory factory,
        TwoRequestGate requestGate,
        Guid userId,
        CreateGenerationJobRequest request,
        string idempotencyKey)
    {
        await requestGate.WaitAsync(CancellationToken.None);
        using var scope = factory.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IGenerationJobService>();
        return await jobs.CreatePendingMovieProductionAsync(
            userId, request, idempotencyKey,
            cancellationToken: CancellationToken.None, requestId: $"movie-replay:{Guid.NewGuid():N}");
    }

    private static async Task<ApprovedMovieFixture> SeedApprovedMovieAsync(
        HttpUserBudgetApiFactory factory,
        Guid userId,
        Guid workspaceId)
    {
        var fixture = new ApprovedMovieFixture(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var now = DateTime.UtcNow;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var project = new MovieProject
        {
            Id = fixture.MovieProjectId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            Title = "Atomic Movie budget test",
            Description = "Synthetic provider-free approved-render fixture.",
            DurationSeconds = 8,
            CreatedAt = now,
            UpdatedAt = now,
            Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now },
        };
        var scene = new MovieScene
        {
            Id = fixture.SceneId,
            MovieProjectId = fixture.MovieProjectId,
            Sequence = 1,
            Title = "Synthetic scene",
            Summary = "Budget admission fixture.",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var shot = new MovieShot
        {
            Id = fixture.ShotId,
            MovieSceneId = fixture.SceneId,
            Sequence = 1,
            Description = "Synthetic approved shot.",
            ProductionStage = MovieProductionStages.ShotPlan,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var source = new MovieProductionVersion
        {
            Id = fixture.SourceVersionId,
            MovieShotId = fixture.ShotId,
            VersionNumber = 1,
            Stage = MovieProductionStages.ApprovedKeyframe,
            Status = MovieProductionVersionStatuses.Approved,
            CompositionJson = "{}",
            CreatedByUserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var clip = new MovieClip
        {
            Id = fixture.ClipId,
            MovieProjectId = fixture.MovieProjectId,
            MovieSceneId = fixture.SceneId,
            MovieShotId = fixture.ShotId,
            Status = MovieClipStatuses.Queued,
            DurationSeconds = 8,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AddRange(project, scene, shot, source, clip);
        await db.SaveChangesAsync();
        return fixture;
    }

    private static CreateGenerationJobRequest CreateMovieRequest(
        Guid workspaceId,
        ApprovedMovieFixture movie,
        Guid clipId)
    {
        var movieEstimate = new MovieGenerationCostEstimate(
            MovieGenerationCostEstimateStates.Estimated,
            PerJobQuoteUsd,
            PerJobQuoteUsd,
            UsageCurrencies.Usd,
            null,
            null,
            null,
            []);
        var input = new MovieGenerationInput(
            MovieStudioOperations.SceneClip,
            movie.MovieProjectId,
            clipId,
            movie.SceneId,
            movie.ShotId,
            "Synthetic approved render",
            8,
            "16:9",
            "cinematic",
            "en",
            null,
            "{}",
            "{}",
            "{}",
            SourceProductionVersionId: movie.SourceVersionId);
        return new CreateGenerationJobRequest
        {
            WorkspaceId = workspaceId,
            JobType = GenerationJobTypes.MovieClipGenerate,
            Title = "Synthetic approved render",
            InputJson = JsonSerializer.Serialize(input),
            EstimatedProviderCostUsd = PerJobQuoteUsd,
            InternalCostEstimate = movieEstimate.ToGenerationCostEstimate(),
            InternalCostEstimateJson = movieEstimate.ToJson(),
            ConfirmationAccepted = true,
        };
    }

    private static async Task LinkDurableProductionRowsAsync(
        TaslimDbContext db,
        ApprovedMovieFixture movie,
        Guid jobId,
        Guid userId)
    {
        var now = DateTime.UtcNow;
        var clip = await db.MovieClips.SingleAsync(item => item.Id == movie.ClipId);
        var snapshotJson = JsonSerializer.Serialize(new { movie.MovieProjectId, movie.SceneId, movie.ShotId });
        var snapshot = new MovieCharacterContinuitySnapshot
        {
            Id = Guid.NewGuid(),
            MovieProjectId = movie.MovieProjectId,
            MovieSceneId = movie.SceneId,
            MovieShotId = movie.ShotId,
            Version = 1,
            SnapshotJson = snapshotJson,
            SnapshotHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson))).ToLowerInvariant(),
            CreatedAt = now,
        };
        db.MovieCharacterContinuitySnapshots.Add(snapshot);
        clip.ContinuitySnapshotId = snapshot.Id;
        clip.ContinuitySnapshotVersion = snapshot.Version;
        clip.ContinuitySnapshotHash = snapshot.SnapshotHash;
        clip.ContinuitySnapshotJson = snapshot.SnapshotJson;
        clip.GenerationJobId = jobId;
        clip.Status = MovieClipStatuses.Queued;
        clip.UpdatedAt = now;
        var version = new MovieProductionVersion
        {
            Id = Guid.NewGuid(),
            MovieShotId = movie.ShotId,
            ContinuitySnapshotId = snapshot.Id,
            ContinuitySnapshotVersion = snapshot.Version,
            ContinuitySnapshotHash = snapshot.SnapshotHash,
            VersionNumber = 2,
            Stage = MovieProductionStages.ProductionRender,
            Status = MovieProductionVersionStatuses.PendingApproval,
            CompositionJson = "{}",
            SourceVersionId = movie.SourceVersionId,
            GenerationJobId = jobId,
            CreatedByUserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MovieProductionVersions.Add(version);
        db.MovieProductionStageTransitions.Add(new MovieProductionStageTransition
        {
            Id = Guid.NewGuid(),
            MovieShotId = movie.ShotId,
            MovieProductionVersionId = version.Id,
            FromStage = MovieProductionStages.ShotPlan,
            ToStage = MovieProductionStages.ProductionRender,
            EventType = "created",
            SourceVersionId = movie.SourceVersionId,
            GenerationJobId = jobId,
            ActorUserId = userId,
            CreatedAt = now,
            MetadataJson = "{}",
        });
        await db.SaveChangesAsync();
    }

    private static void AssertSafetyFeaturesDisabled(IServiceProvider services)
    {
        var publicFree = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PublicFreeTierPolicyOptions>>().Value;
        Assert.False(publicFree.Enabled);
        var billing = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BillingOptions>>().Value;
        Assert.False(billing.CustomerChargingEnabled);
    }

    private sealed record PendingMovieAdmission(GenerationJob? Job, string? ErrorCode);
    private sealed record ApprovedMovieFixture(Guid MovieProjectId, Guid SceneId, Guid ShotId, Guid SourceVersionId, Guid ClipId);

    private static decimal ExposureUsd(UsageTransaction row) => row.Status == UsageTransactionStatus.Pending
        ? row.EstimatedProviderCostUsd ?? 0m
        : row.ProviderCostKnown && row.Status is UsageTransactionStatus.Completed or UsageTransactionStatus.Failed or UsageTransactionStatus.Refunded
            ? row.ProviderCostUsd
            : 0m;

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(new
        {
            displayName = "HTTP User Budget Test",
            email = $"http-user-budget-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<Guid> CreateSecondWorkspaceAsync(HttpUserBudgetApiFactory factory, Guid userId)
    {
        var workspaceId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId,
            Name = "HTTP budget second workspace",
            Slug = $"http-budget-{workspaceId:N}",
            Type = WorkspaceType.Business,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UserId = userId,
            Role = WorkspaceRole.Owner,
            JoinedAt = now,
        });
        await db.SaveChangesAsync();
        return workspaceId;
    }

    private static HttpRequestMessage CreateDocumentRequest(Guid workspaceId, string csrfToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/document-generation/jobs");
        request.Headers.Add("X-CSRF-TOKEN", csrfToken);
        request.Headers.Add("Idempotency-Key", $"http-budget-{Guid.NewGuid():N}");
        request.Content = JsonContent.Create(new
        {
            workspaceId,
            title = "Synthetic budget quote",
            description = "Create a short synthetic business report for budget admission testing.",
            documentType = "report",
            length = "standard",
            tone = "professional",
            language = "en",
            outputFormat = "pdf",
            attachmentIds = Array.Empty<Guid>(),
        });
        return request;
    }

    private static async Task CreateSchemaAsync(string connectionString, string schema)
    {
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA \"{schema}\"";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropSchemaAsync(string connectionString, string schema)
    {
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
        await command.ExecuteNonQueryAsync();
    }

    private sealed class HttpUserBudgetApiFactory(
        string connectionString,
        TwoRequestGate requestGate,
        bool gateDocumentRequests = true,
        bool gateChatRequests = false,
        bool invalidChatPrice = false,
        bool failChatWithoutReceipt = false,
        bool budgetControlsEnabled = true,
        decimal userLimitUsd = UserLimitUsd) : GenerationJobsApiFactory
    {
        public CountingDocumentProvider DocumentProvider { get; } = new();
        public CountingPaidChatProvider PaidChatProvider { get; } = new(failChatWithoutReceipt);
        protected override bool WorkerEnabled => false;
        protected override bool DocumentEnabled => true;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Database:ApplyMigrations", "false");
            builder.UseSetting("Billing:CustomerChargingEnabled", "false");
            builder.UseSetting("PublicFreeTier:Enabled", "false");
            builder.UseSetting("UsageControls:GuardrailsEnabled", budgetControlsEnabled.ToString());
            builder.UseSetting("UsageControls:RejectUnknownEstimates", "true");
            builder.UseSetting("GenerationBudget:Enabled", budgetControlsEnabled.ToString());
            builder.UseSetting("GenerationBudget:RejectUnknownEstimates", "true");
            builder.UseSetting("GenerationBudget:UserEstimatedCostCeilingUsd", userLimitUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Ai:OpenAI:Enabled", "true");
            builder.UseSetting("Ai:OpenAI:ApiKey", "synthetic-test-only-not-a-credential");
            builder.UseSetting("Ai:AllowMockProvider", "false");
            builder.UseSetting("Ai:DefaultChatTier", "Advanced");
            builder.UseSetting("Ai:ContextBudgetTokens", "30000");
            builder.UseSetting("Ai:MaxChatOutputTokens", "2048");
            if (invalidChatPrice)
                builder.UseSetting("Ai:Models:gpt-5.6-sol:InputPricePerMillion", "-1");
            builder.UseSetting("DocumentGeneration:MaxOutputTokens", "4000");
            // This trusted server option yields exactly $0.60 at the configured 4,000-token bound.
            // The client cannot provide or override this estimate.
            builder.UseSetting("DocumentGeneration:EstimatedOutputUsdPer1KTokens", "0.15");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options.UseNpgsql(connectionString));
                services.RemoveAll<IDocumentGenerationProvider>();
                services.AddSingleton<IDocumentGenerationProvider>(DocumentProvider);
                services.RemoveAll<IAiProvider>();
                services.AddSingleton<IAiProvider>(PaidChatProvider);
                if (gateDocumentRequests || gateChatRequests)
                    services.AddSingleton<IStartupFilter>(_ => new TwoRequestGateStartupFilter(requestGate, gateDocumentRequests, gateChatRequests));
            });
        }
    }

    private sealed class CountingPaidChatProvider(bool failWithoutReceipt) : IAiProvider
    {
        private int calls;
        public string Key => "openai";
        public int Calls => Volatile.Read(ref calls);

        public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
            AiChatRequest request,
            AiProviderSelection selection,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref calls);
            yield return new AiMessageDelta("Synthetic paid response.");
            await Task.Yield();
            if (failWithoutReceipt)
                throw new InvalidOperationException("Synthetic provider disconnect after dispatch without trusted usage evidence.");
            yield return new AiMessageCompleted(new AiUsageMetadata(
                selection.ProviderKey,
                selection.ModelKey,
                InputTokens: 100_000,
                CachedInputTokens: 0,
                OutputTokens: 2_048,
                EstimatedCost: null,
                ActualCost: null,
                LatencyMs: 1,
                FinishReason: "completed",
                IsTestResponse: false));
        }
    }

    private sealed class CountingDocumentProvider : IDocumentGenerationProvider
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public Task<DocumentProviderResult> GenerateAsync(
            DocumentGenerationPrompt prompt,
            DocumentGenerationOptions options,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref calls);
            var draft = new DocumentDraft
            {
                Title = "Synthetic document",
                Summary = "Provider-free admission fixture.",
                Sections = [new DocumentSection
                {
                    Heading = "Summary",
                    Blocks = [new DocumentBlock { Type = DocumentBlockTypes.Paragraph, Text = "Synthetic output." }],
                }],
            };
            var usage = new AiUsageMetadata("fixture", "fixture", 1, null, 1, 0m, 0m, 1, "completed", true);
            return Task.FromResult(new DocumentProviderResult(draft, usage));
        }
    }

    private sealed class TwoRequestGate
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref arrivals) == 2)
                released.TrySetResult();
            await released.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        }
    }

    private sealed class TwoRequestGateStartupFilter(TwoRequestGate gate, bool gateDocumentRequests, bool gateChatRequests) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                var path = context.Request.Path.Value ?? string.Empty;
                var isDocumentAdmission = gateDocumentRequests
                    && string.Equals(path, "/api/document-generation/jobs", StringComparison.OrdinalIgnoreCase);
                var isChatAdmission = gateChatRequests
                    && path.StartsWith("/api/conversations/", StringComparison.OrdinalIgnoreCase)
                    && (path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith("/messages/stream", StringComparison.OrdinalIgnoreCase));
                if (HttpMethods.IsPost(context.Request.Method) && (isDocumentAdmission || isChatAdmission))
                    await gate.WaitAsync(context.RequestAborted);
                await nextMiddleware();
            });
            next(app);
        };
    }
}
