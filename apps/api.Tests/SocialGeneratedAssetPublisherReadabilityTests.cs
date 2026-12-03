using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class SocialGeneratedAssetPublisherReadabilityTests : IClassFixture<SocialGenerationApiFactory>
{
    private readonly SocialGenerationApiFactory factory;

    public SocialGeneratedAssetPublisherReadabilityTests(SocialGenerationApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Social_publication_accepts_the_creator_readable_personal_file_without_changing_its_scope()
    {
        using var client = factory.CreateClient();
        var owner = await Register(client, "social-publication-owner");
        var file = NewFile(owner.PersonalWorkspace.Id, owner.User.Id, projectId: null);
        var job = NewJob(owner.PersonalWorkspace.Id, owner.User.Id, projectId: null);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.StoredFiles.Add(file);
        await db.SaveChangesAsync();
        var publisher = scope.ServiceProvider.GetRequiredService<IGeneratedAssetPublisher>();

        var prepared = await publisher.PrepareAsync(job, SocialOutput(file.Id));

        Assert.Equal(file.Id, prepared.Output.StoredFileId);
        Assert.Equal(file.Id, prepared.Asset!.StoredFileId);
        await AssertFileScope(db, file.Id, owner.User.Id, projectId: null, conversationId: null);
    }

    [Fact]
    public async Task Social_publication_accepts_a_project_file_readable_by_the_creator_without_reassigning_ownership()
    {
        using var ownerClient = factory.CreateClient();
        var owner = await Register(ownerClient, "social-publication-project-owner");
        using var memberClient = factory.CreateClient();
        var member = await Register(memberClient, "social-publication-project-file-owner");
        var projectId = Guid.NewGuid();
        var file = NewFile(owner.PersonalWorkspace.Id, member.User.Id, projectId);
        var job = NewJob(owner.PersonalWorkspace.Id, owner.User.Id, projectId);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.Projects.Add(new Project
        {
            Id = projectId,
            WorkspaceId = owner.PersonalWorkspace.Id,
            Name = "Synthetic Social publication project",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(),
            WorkspaceId = owner.PersonalWorkspace.Id,
            UserId = member.User.Id,
            Role = WorkspaceRole.Member,
            JoinedAt = DateTime.UtcNow,
        });
        db.StoredFiles.Add(file);
        await db.SaveChangesAsync();
        var publisher = scope.ServiceProvider.GetRequiredService<IGeneratedAssetPublisher>();

        var prepared = await publisher.PrepareAsync(job, SocialOutput(file.Id));

        Assert.Equal(file.Id, prepared.Asset!.StoredFileId);
        Assert.Equal(projectId, prepared.Asset.ProjectId);
        await AssertFileScope(db, file.Id, member.User.Id, projectId, conversationId: null);
    }

    [Fact]
    public async Task Social_publication_refuses_another_members_private_file_without_widening_its_scope()
    {
        using var ownerClient = factory.CreateClient();
        var owner = await Register(ownerClient, "social-publication-private-job-owner");
        using var fileOwnerClient = factory.CreateClient();
        var fileOwner = await Register(fileOwnerClient, "social-publication-private-file-owner");
        var file = NewFile(owner.PersonalWorkspace.Id, fileOwner.User.Id, projectId: null);
        var job = NewJob(owner.PersonalWorkspace.Id, owner.User.Id, projectId: null);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(),
            WorkspaceId = owner.PersonalWorkspace.Id,
            UserId = fileOwner.User.Id,
            Role = WorkspaceRole.Member,
            JoinedAt = DateTime.UtcNow,
        });
        db.StoredFiles.Add(file);
        await db.SaveChangesAsync();
        var publisher = scope.ServiceProvider.GetRequiredService<IGeneratedAssetPublisher>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PrepareAsync(job, SocialOutput(file.Id)));

        Assert.Equal("Generated output file is not available in the job scope.", exception.Message);
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(asset => asset.SourceGenerationJobId == job.Id));
        await AssertFileScope(db, file.Id, fileOwner.User.Id, projectId: null, conversationId: null);
    }

    private static GenerationJob NewJob(Guid workspaceId, Guid userId, Guid? projectId) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        ProjectId = projectId,
        CreatedByUserId = userId,
        JobType = GenerationJobTypes.SocialGenerate,
        InputJson = "{}",
        CreatedAt = DateTime.UtcNow,
    };

    private static StoredFile NewFile(Guid workspaceId, Guid ownerId, Guid? projectId) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        UserId = ownerId,
        ProjectId = projectId,
        OriginalFileName = "synthetic-social-output.json",
        StoredFileName = "synthetic-social-output.json",
        ContentType = "application/json",
        Extension = ".json",
        SizeBytes = 2,
        StorageProvider = FileStorageProviders.Local,
        StorageKey = $"synthetic-social-publication/{Guid.NewGuid():N}.json",
        Status = StoredFileStatus.Ready,
        CreatedAt = DateTime.UtcNow,
        ProcessedAt = DateTime.UtcNow,
        TextExtractionStatus = FileExtractionStatus.NotApplicable,
    };

    private static GenerationHandlerOutput SocialOutput(Guid storedFileId) => new(
        GenerationJobOutputTypes.StoredFile,
        storedFileId,
        null,
        Asset: new GeneratedAssetDescriptor("Synthetic Social output", "Synthetic publication fixture.", AssetTypes.Social));

    private static async Task AssertFileScope(TaslimDbContext db, Guid fileId, Guid userId, Guid? projectId, Guid? conversationId)
    {
        var persisted = await db.StoredFiles.AsNoTracking().SingleAsync(file => file.Id == fileId);
        Assert.Equal(userId, persisted.UserId);
        Assert.Equal(projectId, persisted.ProjectId);
        Assert.Equal(conversationId, persisted.ConversationId);
        Assert.Equal(StoredFileStatus.Ready, persisted.Status);
    }

    private static async Task<AuthResponse> Register(HttpClient client, string prefix)
    {
        var csrf = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = System.Net.Http.Json.JsonContent.Create(new
        {
            displayName = "Social publication tester",
            email = $"{prefix}-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }
}
