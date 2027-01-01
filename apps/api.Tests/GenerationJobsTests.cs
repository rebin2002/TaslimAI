using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public class GenerationJobsApiFactory : WebApplicationFactory<Program>
{
    protected readonly string databasePath = Path.Combine(Path.GetTempPath(), $"taslim-generation-{Guid.NewGuid():N}.db");
    private readonly string? postgresConnectionString;
    private readonly string? postgresAdminConnectionString;
    private readonly string? postgresSchema;
    protected virtual bool WorkerEnabled => true;
    protected virtual SqliteCacheMode TestCacheMode => SqliteCacheMode.Shared;
    // Mirrors the shipped appsettings default, where Document Studio is off until
    // a deployment opts in. Tests that need to queue a document job through the
    // generic Generation Job route override this, so the kill-switch gate on that
    // route stays closed for every other fixture.
    protected virtual bool DocumentEnabled => false;
    public GenerationJobsApiFactory()
    {
        var configuredPostgres = Environment.GetEnvironmentVariable("TASLIM_GENERATION_JOBS_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(configuredPostgres))
        {
            using var connection = new SqliteConnection($"Data Source={databasePath}");
            connection.Open();
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=WAL;";
                pragma.ExecuteNonQuery();
            }
            var sqliteOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseSqlite(connection)
                .Options;
            using var sqliteDb = new TaslimDbContext(sqliteOptions);
            sqliteDb.Database.EnsureCreated();
            return;
        }

        var adminBuilder = new NpgsqlConnectionStringBuilder(configuredPostgres) { Pooling = false };
        postgresAdminConnectionString = adminBuilder.ConnectionString;
        postgresSchema = $"generation_jobs_{Guid.NewGuid():N}";
        using (var admin = new NpgsqlConnection(postgresAdminConnectionString))
        {
            admin.Open();
            using var createSchema = admin.CreateCommand();
            createSchema.CommandText = $"CREATE SCHEMA \"{postgresSchema}\"";
            createSchema.ExecuteNonQuery();
        }
        adminBuilder.SearchPath = postgresSchema;
        postgresConnectionString = adminBuilder.ConnectionString;
        var postgresOptions = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(postgresConnectionString)
            .Options;
        using var postgresDb = new TaslimDbContext(postgresOptions);
        postgresDb.Database.OpenConnection();
        using var createTables = postgresDb.Database.GetDbConnection().CreateCommand();
        createTables.CommandText = postgresDb.Database.GenerateCreateScript();
        createTables.ExecuteNonQuery();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("GenerationJobs:WorkerEnabled", WorkerEnabled.ToString());
        builder.UseSetting("DocumentGeneration:Enabled", DocumentEnabled.ToString());
        builder.UseSetting("GenerationJobs:PollIntervalMilliseconds", "50");
        builder.UseSetting("GenerationJobs:CancellationPollMilliseconds", "5");
        builder.UseSetting("GenerationJobs:ClaimRecoveryIntervalMilliseconds", "1000");
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, TestServerPeerStartupFilter>();
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddDbContext<TaslimDbContext>(options =>
            {
                if (postgresConnectionString is not null) options.UseNpgsql(postgresConnectionString);
                else options.UseSqlite($"Data Source={databasePath};Cache={TestCacheMode};Default Timeout=30");
            });
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && postgresSchema is not null && postgresAdminConnectionString is not null)
        {
            using var admin = new NpgsqlConnection(postgresAdminConnectionString);
            admin.Open();
            using var dropSchema = admin.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{postgresSchema}\" CASCADE";
            dropSchema.ExecuteNonQuery();
        }
        // Hosted workers can finish their final database observation after the
        // WebApplicationFactory begins disposal. Keep the unique ephemeral file
        // until the test process exits rather than allowing a late connection to
        // recreate an empty SQLite database.
    }
}

public sealed class GenerationJobsNoWorkerFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;
}

/// <summary>
/// Worker-less fixture that explicitly opts into Document Studio. The generic
/// Generation Job route rejects <c>document.generate</c> while the Document kill
/// switch is off, so any fixture that queues a document job through that route
/// must state the opt-in rather than rely on the disabled shipped default.
/// </summary>
public sealed class DocumentEnabledNoWorkerFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;
    protected override bool DocumentEnabled => true;
}

public sealed class GenerationJobsTests : IClassFixture<GenerationJobsApiFactory>
{
    private readonly GenerationJobsApiFactory factory;

    public GenerationJobsTests(GenerationJobsApiFactory factory)
    {
        this.factory = factory;
        Task.Delay(150).GetAwaiter().GetResult();
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
        Task.Delay(150).GetAwaiter().GetResult();
    }

    [Fact]
    public void Public_generation_json_cannot_supply_server_trusted_cost_fields()
    {
        var request = JsonSerializer.Deserialize<CreateGenerationJobRequest>("{\"workspaceId\":\"00000000-0000-0000-0000-000000000001\",\"jobType\":\"system.test\",\"inputJson\":\"{}\",\"estimatedProviderCostUsd\":999,\"internalCostEstimate\":{\"isKnown\":true,\"amountUsd\":999}}", new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(request);
        Assert.Null(request!.EstimatedProviderCostUsd);
        Assert.Null(request.InternalCostEstimate);
    }

    [Fact]
    public async Task System_test_job_reaches_success_with_progress_result_output_and_zero_usage()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-{Guid.NewGuid():N}@example.com");
        var created = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType = "system.test",
            title = "Foundation check",
            inputJson = "{}",
        });

        var completed = await WaitForTerminal(client, created.Id);
        Assert.True(completed.Status == "Succeeded", $"Status={completed.Status}; Code={completed.ErrorCode}; Message={completed.ErrorMessage}");
        Assert.Equal(100, completed.ProgressPercent);
        Assert.Contains("system.test", completed.ResultJson);
        Assert.Single(completed.Outputs);
        Assert.NotNull(completed.Outputs[0].StoredFileId);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{created.Id:N}");
        Assert.Equal(UsageFeature.Generation, usage.Feature);
        Assert.Equal(0m, usage.ProviderCostUsd);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.Equal(UsageTransactionStatus.Completed, usage.Status);
        var asset = await db.Assets.AsNoTracking().Include(item => item.StoredFile).SingleAsync(item => item.SourceGenerationJobId == created.Id);
        Assert.Equal(auth.PersonalWorkspace.Id, asset.WorkspaceId);
        Assert.Null(asset.ProjectId);
        Assert.Equal(AssetTypes.File, asset.AssetType);
        Assert.Equal(completed.Outputs[0].StoredFileId, asset.StoredFileId);
        Assert.Equal("application/json", asset.StoredFile!.ContentType);
        Assert.Equal(StoredFileStatus.Ready, asset.StoredFile.Status);
        var notifications = await client.GetFromJsonAsync<JsonElement>($"/api/notifications?workspaceId={auth.PersonalWorkspace.Id}");
        var notification = Assert.Single(notifications.GetProperty("items").EnumerateArray());
        Assert.Equal("generation.completed", notification.GetProperty("type").GetString());
        Assert.Contains("/assets", notification.GetProperty("destination").GetString());
    }

    [Fact]
    public async Task Jobs_are_workspace_isolated_and_project_must_belong_to_workspace()
    {
        using var first = factory.CreateClient();
        var firstAuth = await Register(first, $"jobs-first-{Guid.NewGuid():N}@example.com");
        using var second = factory.CreateClient();
        var secondAuth = await Register(second, $"jobs-second-{Guid.NewGuid():N}@example.com");

        var crossWorkspace = await SendWithCsrf(second, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = firstAuth.PersonalWorkspace.Id,
            jobType = "system.test",
            inputJson = "{}",
        });
        Assert.Equal(HttpStatusCode.Forbidden, crossWorkspace.StatusCode);

        var invalidProject = await SendWithCsrf(first, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = firstAuth.PersonalWorkspace.Id,
            projectId = secondAuth.PersonalWorkspace.Id,
            jobType = "system.test",
            inputJson = "{}",
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidProject.StatusCode);
        var body = await invalidProject.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PROJECT_NOT_IN_WORKSPACE", body.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Generic_image_route_rejects_before_queueing_or_usage_reservation()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-image-route-{Guid.NewGuid():N}@example.com");
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType = GenerationJobTypes.ImageGenerate,
            inputJson = "{}",
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GenerationJobErrorCodes.DedicatedRouteRequired, body.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("Use the Image Studio endpoint for image generation.", body.GetProperty("error").GetProperty("message").GetString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.JobType == GenerationJobTypes.ImageGenerate));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id && item.Feature == UsageFeature.Image));
    }

    [Fact]
    public async Task Repeated_generation_request_with_same_idempotency_key_returns_one_job()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-idempotency-{Guid.NewGuid():N}@example.com");
        const string key = "generation-retry-001";
        var payload = new { workspaceId = auth.PersonalWorkspace.Id, jobType = "system.test", inputJson = "{\"purpose\":\"retry\"}" };

        var first = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, "/api/generation/jobs", payload, key);
        var second = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, "/api/generation/jobs", payload, key);

        Assert.Equal(first.Id, second.Id);
        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<TaslimDbContext>().GenerationJobs.CountAsync(item => item.IdempotencyKey == key));

        var conflicting = await SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new { workspaceId = auth.PersonalWorkspace.Id, jobType = "system.test", inputJson = "{\"purpose\":\"different\"}" }, key);
        Assert.Equal(HttpStatusCode.BadRequest, conflicting.StatusCode);
        var error = await conflicting.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Terminal_retry_requires_idempotency_and_preserves_parent_lineage()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-retry-lineage-{Guid.NewGuid():N}@example.com");
        var sourceId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = sourceId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                JobType = GenerationJobTypes.SystemTest,
                Status = GenerationJobStatus.Failed,
                InputJson = "{}",
                ErrorCode = "synthetic_failure",
                ErrorMessage = "Deterministic test failure.",
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                FailedAt = DateTime.UtcNow.AddSeconds(-30),
                ConcurrencyToken = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        const string retryKey = "generation-retry-lineage-001";
        var first = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, $"/api/generation/jobs/{sourceId}/retry", null, retryKey);
        var second = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, $"/api/generation/jobs/{sourceId}/retry", null, retryKey);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(sourceId, first.RetryOfJobId);
        Assert.Equal(1, first.RetryCount);
        var terminal = await WaitForTerminal(client, first.Id);
        Assert.Equal("Succeeded", terminal.Status);
    }

    [Fact]
    public async Task Disabled_image_retry_rejects_before_creating_job_or_usage_reservation()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-image-retry-disabled-{Guid.NewGuid():N}@example.com");
        var sourceId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = sourceId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                JobType = GenerationJobTypes.ImageGenerate,
                Status = GenerationJobStatus.Failed,
                InputJson = "{\"description\":\"A disabled image retry\",\"style\":\"auto\",\"aspectRatio\":\"square\",\"quality\":\"standard\"}",
                ErrorCode = GenerationJobErrorCodes.ImageProviderUnavailable,
                ErrorMessage = "Image generation is temporarily unavailable.",
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                FailedAt = DateTime.UtcNow.AddSeconds(-30),
                ConcurrencyToken = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        const string retryKey = "image-disabled-retry-001";
        var response = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{sourceId}/retry", null, retryKey);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GenerationJobErrorCodes.ImageStudioUnavailable, body.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("Image generation is not available right now.", body.GetProperty("error").GetProperty("message").GetString());

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(1, await verifyDb.GenerationJobs.AsNoTracking().CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.False(await verifyDb.GenerationJobs.AsNoTracking().AnyAsync(item => item.IdempotencyKey == retryKey));
        Assert.False(await verifyDb.UsageTransactions.AsNoTracking().AnyAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
    }

    [Fact]
    public async Task Jobs_support_list_filter_pagination_and_terminal_conflict_cancellation()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-list-{Guid.NewGuid():N}@example.com");
        var first = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, "/api/generation/jobs", new { workspaceId = auth.PersonalWorkspace.Id, jobType = "system.test", inputJson = "{}" });
        var second = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, "/api/generation/jobs", new { workspaceId = auth.PersonalWorkspace.Id, jobType = "system.test", inputJson = "{}" });
        var list = await client.GetFromJsonAsync<GenerationJobListDto>($"/api/generation/jobs?workspaceId={auth.PersonalWorkspace.Id}&page=1&pageSize=1&jobType=system.test");
        Assert.NotNull(list);
        Assert.Equal(1, list.PageSize);
        Assert.True(list.TotalCount >= 2);

        var completed = await WaitForTerminal(client, first.Id);
        if (completed.Status != "Cancelled")
        {
            var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{first.Id}/cancel", null);
            Assert.Equal(HttpStatusCode.Conflict, cancel.StatusCode);
        }
        // The queue still has to drain after the terminal-conflict cancellation above, so the
        // bounded wait is the assertion: WaitForTerminal fails the test when a queued job stops
        // progressing. The 1-second wall-clock budget that used to sit here measured that
        // progress with an external Stopwatch whose only failure mode was machine load - the
        // wait granularity is 50ms and the same build overshoots 1s under `dotnet test`
        // contention while passing in isolation - so it is replaced by the observable outcome
        // the budget stood for: the job is claimed on its first pass and completes rather than
        // failing, poisoning, or being requeued.
        var drained = await WaitForTerminal(client, second.Id);
        Assert.Equal("Succeeded", drained.Status);
        Assert.Equal(0, drained.RetryCount);
    }

    [Fact]
    public async Task Jobs_bound_deep_page_values_without_offset_overflow()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-page-{Guid.NewGuid():N}@example.com");

        var response = await client.GetAsync($"/api/generation/jobs?workspaceId={auth.PersonalWorkspace.Id}&page={int.MaxValue}&pageSize={int.MaxValue}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = (await response.Content.ReadFromJsonAsync<GenerationJobListDto>())!;
        Assert.Equal(Taslim.Api.Infrastructure.ApiPagination.MaxPage, list.Page);
        Assert.Equal(Taslim.Api.Infrastructure.ApiPagination.MaxPageSize, list.PageSize);
        Assert.Empty(list.Items);
    }

    [Fact]
    public async Task Running_test_job_can_receive_cooperative_cancellation_request()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-cancel-running-{Guid.NewGuid():N}@example.com");
        var created = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, "/api/generation/jobs", new { workspaceId = auth.PersonalWorkspace.Id, jobType = "system.test", inputJson = "{}" });
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var current = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{created.Id}");
            if (current?.Status == "Running") break;
            await Task.Delay(10);
        }
        var cancel = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Id}/cancel", null);
        Assert.True(cancel.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted, await cancel.Content.ReadAsStringAsync());
        var terminal = await WaitForTerminal(client, created.Id);
        Assert.Equal("Cancelled", terminal.Status);
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Id));
    }

    [Fact]
    public async Task Expired_running_claim_is_requeued_and_processed()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-recovery-{Guid.NewGuid():N}@example.com");
        var id = Guid.NewGuid();
        var originalToken = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = id,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                JobType = GenerationJobTypes.SystemTest,
                Status = GenerationJobStatus.Running,
                InputJson = "{}",
                ProgressPercent = 40,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                StartedAt = DateTime.UtcNow.AddMinutes(-1),
                ClaimExpiresAt = DateTime.UtcNow.AddSeconds(-1),
                ConcurrencyToken = originalToken,
            });
            await db.SaveChangesAsync();
        }

        var terminal = await WaitForTerminal(client, id);
        Assert.Equal("Succeeded", terminal.Status);
        Assert.Equal(100, terminal.ProgressPercent);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var recovered = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == id);
            Assert.Equal(1, recovered.RetryCount);
            Assert.NotEqual(originalToken, recovered.ConcurrencyToken);
        }
    }

    [Fact]
    public async Task Expired_claim_at_retry_limit_becomes_poisoned_once_and_never_publishes()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-poison-{Guid.NewGuid():N}@example.com");
        var id = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = id,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                JobType = GenerationJobTypes.SystemTest,
                Status = GenerationJobStatus.Running,
                InputJson = "{}",
                RetryCount = 3,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                StartedAt = DateTime.UtcNow.AddMinutes(-1),
                ClaimExpiresAt = DateTime.UtcNow.AddSeconds(-1),
                ConcurrencyToken = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        var terminal = await WaitForTerminal(client, id);
        Assert.Equal("Failed", terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.Poisoned, terminal.ErrorCode);
        Assert.Equal("The generation could not be recovered safely. Please try again.", terminal.ErrorMessage);
        Assert.Empty(terminal.Outputs);
        await Task.Delay(100);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == id));
            Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == id));
            var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{id:N}");
            Assert.Equal(UsageTransactionStatus.Failed, usage.Status);
            Assert.Equal(GenerationJobErrorCodes.Poisoned, usage.FailureCode);
            Assert.Equal(0m, usage.ChargedAmount);
        }
    }

    [Fact]
    public async Task Expired_claim_with_cancellation_requested_is_cancelled_instead_of_requeued()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-recovery-cancel-{Guid.NewGuid():N}@example.com");
        var id = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = id,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                JobType = GenerationJobTypes.SystemTest,
                Status = GenerationJobStatus.Running,
                InputJson = "{}",
                CancellationRequested = true,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                StartedAt = DateTime.UtcNow.AddMinutes(-1),
                ClaimExpiresAt = DateTime.UtcNow.AddSeconds(-1),
                ConcurrencyToken = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        var terminal = await WaitForTerminal(client, id);
        Assert.Equal("Cancelled", terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.Cancelled, terminal.ErrorCode);
        using var finalScope = factory.Services.CreateScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await finalDb.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{id:N}");
        Assert.Equal(UsageTransactionStatus.Cancelled, usage.Status);
        Assert.Equal(0m, usage.ChargedAmount);
    }

    [Fact]
    public async Task Unsupported_job_type_returns_safe_error()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, $"jobs-type-{Guid.NewGuid():N}@example.com");
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/generation/jobs", new { workspaceId = auth.PersonalWorkspace.Id, jobType = "unsupported.generate", inputJson = "{}" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("JOB_TYPE_NOT_SUPPORTED", body.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("Provider", await response.Content.ReadAsStringAsync());
    }

    private async Task<AuthResponse> Register(HttpClient client, string email)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new { displayName = "Job Tester", email, password = "StrongPassword!123", preferredLanguage = "en" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 80; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
            Assert.NotNull(job);
            if (job.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Job {id} did not reach a terminal state.");
    }

    private static async Task<T> SendWithCsrf<T>(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        var response = await SendWithCsrf(client, method, path, payload, idempotencyKey);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}

public sealed class GenerationJobQueuedCancellationTests : IClassFixture<GenerationJobsNoWorkerFactory>
{
    private readonly GenerationJobsNoWorkerFactory factory;

    public GenerationJobQueuedCancellationTests(GenerationJobsNoWorkerFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Queued_job_can_be_cancelled_immediately()
    {
        using var client = factory.CreateClient();
        var authResponse = await Register(client);
        var auth = (await authResponse.Content.ReadFromJsonAsync<AuthResponse>())!;
        var created = await SendWithCsrf<GenerationJobDto>(client, HttpMethod.Post, "/api/generation/jobs", new { workspaceId = auth.PersonalWorkspace.Id, jobType = "system.test", inputJson = "{}" });
        var cancelled = await SendWithCsrf(client, HttpMethod.Post, $"/api/generation/jobs/{created.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{created.Id}");
        Assert.Equal("Cancelled", job!.Status);
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Id));
    }

    [Fact]
    public async Task Member_cannot_cancel_another_creators_queued_private_social_job()
    {
        using var creator = factory.CreateClient();
        using var member = factory.CreateClient();
        using var creatorRegistration = await Register(creator);
        using var memberRegistration = await Register(member);
        creatorRegistration.EnsureSuccessStatusCode();
        memberRegistration.EnsureSuccessStatusCode();
        var owner = (await creatorRegistration.Content.ReadFromJsonAsync<AuthResponse>())!;
        var peer = (await memberRegistration.Content.ReadFromJsonAsync<AuthResponse>())!;
        var jobId = Guid.NewGuid();
        const string privateResult = "private-queued-social-result";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(), WorkspaceId = owner.PersonalWorkspace.Id,
                UserId = peer.User.Id, Role = WorkspaceRole.Member, JoinedAt = DateTime.UtcNow,
            });
            db.GenerationJobs.Add(new GenerationJob
            {
                Id = jobId, WorkspaceId = owner.PersonalWorkspace.Id, CreatedByUserId = owner.User.Id,
                JobType = GenerationJobTypes.SocialGenerate, Status = GenerationJobStatus.Queued,
                CreatedAt = DateTime.UtcNow, QueuedAt = DateTime.UtcNow, InputJson = "{}",
                ResultJson = JsonSerializer.Serialize(new { posts = new[] { new { body = privateResult } } }),
            });
            await db.SaveChangesAsync();
        }

        using var response = await SendWithCsrf(member, HttpMethod.Post, $"/api/generation/jobs/{jobId}/cancel", null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(privateResult, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var verification = factory.Services.CreateScope();
        var stored = await verification.ServiceProvider.GetRequiredService<TaslimDbContext>()
            .GenerationJobs.AsNoTracking().SingleAsync(job => job.Id == jobId);
        Assert.Equal(GenerationJobStatus.Queued, stored.Status);
        Assert.False(stored.CancellationRequested);
    }

    private static async Task<HttpResponseMessage> Register(HttpClient client)
    {
        return await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new { displayName = "Queued Cancel", email = $"jobs-queued-{Guid.NewGuid():N}@example.com", password = "StrongPassword!123", preferredLanguage = "en" });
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
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}
