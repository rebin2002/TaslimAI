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

public sealed class SocialExpectedUserBindingTests : IClassFixture<SocialGenerationApiFactory>
{
    private readonly SocialGenerationApiFactory factory;

    public SocialExpectedUserBindingTests(SocialGenerationApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Shared_workspace_rejects_a_stale_user_binding_before_job_or_usage_creation()
    {
        using var owner = factory.CreateClient();
        using var member = factory.CreateClient();
        var ownerAuth = await Register(owner);
        var memberAuth = await Register(member);
        using (var setup = factory.Services.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<TaslimDbContext>();
            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = ownerAuth.PersonalWorkspace.Id,
                UserId = memberAuth.User.Id,
                Role = WorkspaceRole.Member,
                JoinedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using var stale = await Create(member, ownerAuth.PersonalWorkspace.Id, ownerAuth.User.Id.ToString());
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.False(await db.GenerationJobs.AnyAsync(job =>
                job.WorkspaceId == ownerAuth.PersonalWorkspace.Id && job.CreatedByUserId == memberAuth.User.Id));
            Assert.False(await db.UsageTransactions.AnyAsync(usage =>
                usage.WorkspaceId == ownerAuth.PersonalWorkspace.Id && usage.UserId == memberAuth.User.Id));
        }

        using var matching = await Create(member, ownerAuth.PersonalWorkspace.Id, memberAuth.User.Id.ToString());
        Assert.Equal(HttpStatusCode.Accepted, matching.StatusCode);
        using var legacy = await Create(member, ownerAuth.PersonalWorkspace.Id, null);
        Assert.Equal(HttpStatusCode.Accepted, legacy.StatusCode);
    }

    private static async Task<AuthResponse> Register(HttpClient client)
    {
        using var response = await Post(client, "/api/auth/register", new
        {
            displayName = "Social test user",
            email = $"social-binding-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        }, null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static Task<HttpResponseMessage> Create(HttpClient client, Guid workspaceId, string? expectedUser) =>
        Post(client, "/api/social-generation/jobs", new
        {
            workspaceId,
            prompt = "Synthetic private draft",
            socialType = "announcement",
            platform = "linkedin",
            tone = "professional",
            language = "en",
            assetIds = Array.Empty<Guid>(),
            attachmentIds = Array.Empty<Guid>(),
        }, expectedUser);

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, object payload, string? expectedUser)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Headers.Add("Idempotency-Key", $"social-binding-{Guid.NewGuid():N}");
        if (expectedUser is not null) request.Headers.Add("X-Taslim-Expected-User", expectedUser);
        return await client.SendAsync(request);
    }
}
