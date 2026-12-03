using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class StrictGenericGenerationUsageControlApiFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;
    protected override bool DocumentEnabled => true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("UsageControls:GuardrailsEnabled", "true");
        builder.UseSetting("UsageControls:RejectUnknownEstimates", "true");
        builder.UseSetting("UsageControls:MonthlyWorkspaceProviderCostCeilingUsd", "1.00");
    }
}

public sealed class DisabledGenericGenerationUsageControlApiFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;
    protected override bool DocumentEnabled => true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("UsageControls:GuardrailsEnabled", "false");
        builder.UseSetting("UsageControls:RejectUnknownEstimates", "true");
    }
}

public sealed class GenericGenerationStrictUsageControlAdmissionTests : IClassFixture<StrictGenericGenerationUsageControlApiFactory>
{
    private readonly StrictGenericGenerationUsageControlApiFactory factory;

    public GenericGenerationStrictUsageControlAdmissionTests(StrictGenericGenerationUsageControlApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Generic_document_job_with_spoofed_client_estimate_is_rejected_as_unknown_before_admission()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "strict-generic-document");

        using var response = await SendGenericAsync(
            client, auth.PersonalWorkspace.Id, GenerationJobTypes.DocumentGenerate, estimatedProviderCostUsd: 0.000001m);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("COST_ESTIMATE_UNKNOWN", body.GetProperty("error").GetProperty("code").GetString());
        await AssertNoAdmissionAsync(auth.PersonalWorkspace.Id);
    }

    [Fact]
    public async Task Strict_shared_limit_does_not_block_non_provider_generic_system_test_jobs()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "strict-generic-system-test");

        using var response = await SendGenericAsync(
            client, auth.PersonalWorkspace.Id, GenerationJobTypes.SystemTest, estimatedProviderCostUsd: 999m);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(created);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == created!.Id);
        Assert.Null(job.EstimatedProviderCostUsd);
        Assert.False(job.EstimatedProviderCostKnown);
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == created.Id);
        Assert.Null(usage.EstimatedProviderCostUsd);
    }

    private async Task AssertNoAdmissionAsync(Guid workspaceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(row => row.WorkspaceId == workspaceId));
        Assert.False(await db.UsageTransactions.AsNoTracking().AnyAsync(row => row.WorkspaceId == workspaceId));
    }

    internal static async Task<AuthResponse> RegisterAsync(HttpClient client, string prefix)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(new
        {
            displayName = "Generic Usage Control Tester",
            email = $"{prefix}-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    internal static async Task<HttpResponseMessage> SendGenericAsync(
        HttpClient client, Guid workspaceId, string jobType, decimal estimatedProviderCostUsd)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/generation/jobs");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Headers.Add("Idempotency-Key", $"strict-generic-{Guid.NewGuid():N}");
        request.Content = JsonContent.Create(new
        {
            workspaceId,
            jobType,
            inputJson = "{}",
            estimatedProviderCostUsd,
            internalCostEstimate = new { isKnown = true, amountUsd = estimatedProviderCostUsd },
        });
        return await client.SendAsync(request);
    }
}

public sealed class GenericGenerationDisabledUsageControlAdmissionTests : IClassFixture<DisabledGenericGenerationUsageControlApiFactory>
{
    private readonly DisabledGenericGenerationUsageControlApiFactory factory;

    public GenericGenerationDisabledUsageControlAdmissionTests(DisabledGenericGenerationUsageControlApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Disabled_usage_control_policy_preserves_generic_provider_route_without_a_trusted_estimate()
    {
        using var client = factory.CreateClient();
        var auth = await GenericGenerationStrictUsageControlAdmissionTests.RegisterAsync(client, "disabled-generic-document");

        using var response = await GenericGenerationStrictUsageControlAdmissionTests.SendGenericAsync(
            client, auth.PersonalWorkspace.Id, GenerationJobTypes.DocumentGenerate, estimatedProviderCostUsd: 0.000001m);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(created);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(row => row.Id == created!.Id);
        Assert.Null(job.EstimatedProviderCostUsd);
        Assert.False(job.EstimatedProviderCostKnown);
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == created.Id);
        Assert.Null(usage.EstimatedProviderCostUsd);
    }
}
