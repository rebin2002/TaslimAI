using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class SocialGenericAdmissionParityTests : IClassFixture<SocialGenerationApiFactory>
{
    private readonly SocialGenerationApiFactory factory;

    public SocialGenericAdmissionParityTests(SocialGenerationApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generic_social_job_rejects_zero_guid_selection_before_job_or_usage_reservation(bool attachment)
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "generic-social-zero-selection");
        var input = Input(
            auth.PersonalWorkspace.Id,
            assetIds: attachment ? [] : [Guid.Empty],
            attachmentIds: attachment ? [Guid.Empty] : []);

        using var response = await SendGeneric(client, auth.PersonalWorkspace.Id, null, SocialGenerationContractMapper.SerializeInput(input));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GenerationJobErrorCodes.SocialContextUnavailable, error.GetProperty("error").GetProperty("code").GetString());
        await AssertNoAdmission(auth.PersonalWorkspace.Id);
    }

    [Fact]
    public async Task Generic_social_job_rejects_unsupported_settings_and_over_limit_selection_before_admission()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "generic-social-invalid-settings");
        var input = Input(auth.PersonalWorkspace.Id, platform: "unknown-platform");

        using var response = await SendGeneric(client, auth.PersonalWorkspace.Id, null, SocialGenerationContractMapper.SerializeInput(input));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GenerationJobErrorCodes.SocialRequestInvalid, error.GetProperty("error").GetProperty("code").GetString());
        await AssertNoAdmission(auth.PersonalWorkspace.Id);

        var tooMany = Input(auth.PersonalWorkspace.Id, assetIds: Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray());
        using var selectionResponse = await SendGeneric(client, auth.PersonalWorkspace.Id, null, SocialGenerationContractMapper.SerializeInput(tooMany));
        Assert.Equal(HttpStatusCode.BadRequest, selectionResponse.StatusCode);
        var selectionError = await selectionResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GenerationJobErrorCodes.SocialRequestInvalid, selectionError.GetProperty("error").GetProperty("code").GetString());
        await AssertNoAdmission(auth.PersonalWorkspace.Id);
    }

    [Fact]
    public async Task Generic_social_job_rejects_malformed_input_before_admission()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "generic-social-malformed");

        using var response = await SendGeneric(client, auth.PersonalWorkspace.Id, null, "not-json");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GenerationJobErrorCodes.SocialRequestInvalid, error.GetProperty("error").GetProperty("code").GetString());
        await AssertNoAdmission(auth.PersonalWorkspace.Id);
    }

    [Fact]
    public async Task Generic_social_job_rejects_embedded_project_scope_different_from_outer_job_scope()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "generic-social-project-scope");
        var input = Input(auth.PersonalWorkspace.Id, projectId: Guid.NewGuid());

        using var response = await SendGeneric(client, auth.PersonalWorkspace.Id, null, SocialGenerationContractMapper.SerializeInput(input));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GenerationJobErrorCodes.SocialRequestInvalid, error.GetProperty("error").GetProperty("code").GetString());
        await AssertNoAdmission(auth.PersonalWorkspace.Id);
    }

    [Fact]
    public async Task Generic_social_job_accepts_valid_empty_selection_and_keeps_created_response_semantics()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "generic-social-valid");
        var input = Input(auth.PersonalWorkspace.Id);

        using var response = await SendGeneric(client, auth.PersonalWorkspace.Id, null, SocialGenerationContractMapper.SerializeInput(input));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(created);
        var terminal = await WaitForTerminal(client, created!.Id);
        Assert.Equal("Succeeded", terminal.Status);
        Assert.Equal(1, await CountJobs(auth.PersonalWorkspace.Id));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.True(await db.UsageTransactions.AsNoTracking().AnyAsync(item => item.GenerationJobId == created.Id));
    }

    private static SocialGenerationInput Input(
        Guid workspaceId,
        Guid? projectId = null,
        IReadOnlyList<Guid>? assetIds = null,
        IReadOnlyList<Guid>? attachmentIds = null,
        string platform = "linkedin") =>
        SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
        {
            WorkspaceId = workspaceId,
            ProjectId = projectId,
            Prompt = "Announce our new customer workshop to local business owners.",
            SocialType = "announcement",
            Platform = platform,
            Tone = "professional",
            Language = "en",
            AssetIds = assetIds ?? [],
            AttachmentIds = attachmentIds ?? [],
        });

    private static async Task<HttpResponseMessage> SendGeneric(HttpClient client, Guid workspaceId, Guid? projectId, string inputJson)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/generation/jobs");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Headers.Add("Idempotency-Key", $"generic-social-{Guid.NewGuid():N}");
        request.Content = JsonContent.Create(new
        {
            workspaceId,
            projectId,
            jobType = GenerationJobTypes.SocialGenerate,
            inputJson,
        });
        return await client.SendAsync(request);
    }

    private async Task AssertNoAdmission(Guid workspaceId)
    {
        Assert.Equal(0, await CountJobs(workspaceId));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(0, await db.UsageTransactions.AsNoTracking().CountAsync(item => item.WorkspaceId == workspaceId));
    }

    private async Task<int> CountJobs(Guid workspaceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        return await db.GenerationJobs.AsNoTracking().CountAsync(item => item.WorkspaceId == workspaceId);
    }

    private static async Task<AuthResponse> Register(HttpClient client, string prefix)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(new
        {
            displayName = "Generic Social Admission Tester",
            email = $"{prefix}-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 240; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
            Assert.NotNull(job);
            if (job!.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException("Generic Social job did not reach a terminal state.");
    }
}
