using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Controllers;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Documents;
using Taslim.Api.Files;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public class DocumentGenerationApiFactory : GenerationJobsApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("DocumentGeneration:Enabled", "true");
        builder.UseSetting("DocumentGeneration:RequestedTier", "Smart");
        builder.ConfigureServices(services =>
        {
            SyntheticProviderSpendReceiptTestRegistration.AddNullReceiptVerifierForUnknownProvider(services);
            services.RemoveAll<IDocumentGenerationProvider>();
            services.AddSingleton<IDocumentGenerationProvider, DeterministicDocumentProvider>();
        });
    }
}

public sealed class DocumentRenderFailureApiFactory : DocumentGenerationApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDocumentRenderer>();
            services.AddSingleton<IDocumentRenderer, FailingPdfDocumentRenderer>();
        });
    }
}

public sealed class DocumentGenerationTests : IClassFixture<DocumentGenerationApiFactory>
{
    private readonly DocumentGenerationApiFactory factory;

    public DocumentGenerationTests(DocumentGenerationApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Document_job_renders_both_formats_under_one_asset_and_records_zero_customer_charge()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var upload = await Upload(client, auth.PersonalWorkspace.Id, "brief.txt", "Taslim is a calm workspace. The launch goal is clarity.");
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var source = (await upload.Content.ReadFromJsonAsync<StoredFileDto>())!;
        Assert.Equal("Ready", source.TextExtractionStatus);
        var documentOptions = factory.Services.GetRequiredService<IOptions<DocumentGenerationOptions>>().Value;
        var expectedQuote = DocumentGenerationCostEstimator.Estimate(documentOptions);
        Assert.NotNull(expectedQuote);

        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            title = "Launch brief",
            prompt = "Create a concise professional brief for the launch team.",
            attachmentIds = new[] { source.Id },
            language = "en",
            outputFormat = "both",
            tone = "professional",
            includeTableOfContents = true,
        }, DocumentTestRequests.NewKey());
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>();
        Assert.NotNull(body);
        var job = await WaitForTerminal(client, body!.Job.Id);
        Assert.True(job.Status == GenerationJobStatus.Succeeded.ToString(), $"Status={job.Status}; Code={job.ErrorCode}; Message={job.ErrorMessage}");
        Assert.Equal(100, job.ProgressPercent);
        Assert.Contains("assetId", job.ResultJson);
        Assert.Equal(2, job.Outputs.Count);
        Assert.All(job.Outputs, output => Assert.NotNull(output.StoredFileId));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var persistedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == body.Job.Id);
        Assert.Equal(expectedQuote, persistedJob.EstimatedProviderCostUsd);
        Assert.True(persistedJob.EstimatedProviderCostKnown);
        var asset = await db.Assets.Include(item => item.Representations).ThenInclude(item => item.StoredFile).SingleAsync(item => item.SourceGenerationJobId == body.Job.Id);
        Assert.Equal(AssetTypes.Document, asset.AssetType);
        Assert.Equal(2, asset.Representations.Count);
        Assert.Contains(asset.Representations, item => item.RepresentationType == AssetRepresentationTypes.Docx && item.StoredFile.ContentType.Contains("wordprocessingml"));
        Assert.Contains(asset.Representations, item => item.RepresentationType == AssetRepresentationTypes.Pdf && item.StoredFile.ContentType == "application/pdf");
        Assert.All(asset.Representations, item => Assert.Equal(StoredFileStatus.Ready, item.StoredFile.Status));

        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.RequestId == $"generation:{body.Job.Id:N}");
        Assert.Equal(UsageFeature.Document, usage.Feature);
        Assert.Equal(expectedQuote, usage.EstimatedProviderCostUsd);
        ProviderSpendPendingAssertions.AssertUsageHeld(usage);
        await ProviderSpendPendingAssertions.AssertSpendPendingAttempts(db, body.Job.Id);
        var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == body.Job.Id);
        Assert.Equal(expectedQuote, attempt.EstimatedProviderCostUsd);
        Assert.True(attempt.EstimatedProviderCostKnown);
    }

    [Fact]
    public async Task Document_job_without_attachments_renders_both_formats_and_publishes_one_asset()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            description = "Create a concise professional report about a clear product launch plan.",
            documentType = "report",
            length = "standard",
            tone = "professional",
            language = "en",
            attachmentIds = Array.Empty<Guid>(),
            outputFormat = "both",
        }, DocumentTestRequests.NewKey());
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>())!;
        var job = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), job.Status);
        Assert.Equal(2, job.Outputs.Count);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var asset = await db.Assets.Include(item => item.Representations).SingleAsync(item => item.SourceGenerationJobId == created.Job.Id);
        Assert.Equal(AssetTypes.Document, asset.AssetType);
        Assert.Equal(2, asset.Representations.Count);
    }

    [Fact]
    public async Task Document_job_honors_docx_only_output_format()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            description = "Create a concise professional report as an editable document.",
            documentType = "report",
            length = "standard",
            tone = "professional",
            language = "en",
            attachmentIds = Array.Empty<Guid>(),
            outputFormat = "docx",
        }, DocumentTestRequests.NewKey());
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>())!;
        var job = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), job.Status);
        var output = Assert.Single(job.Outputs);
        Assert.NotNull(output.StoredFileId);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var asset = await db.Assets.Include(item => item.Representations).ThenInclude(item => item.StoredFile).SingleAsync(item => item.SourceGenerationJobId == created.Job.Id);
        var representation = Assert.Single(asset.Representations);
        Assert.Equal(AssetRepresentationTypes.Docx, representation.RepresentationType);
        Assert.Contains("wordprocessingml", representation.StoredFile.ContentType, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Document_request_rejects_unsupported_format_and_missing_source_before_queueing()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var unsupported = await SendWithCsrf(client, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            title = "Invalid",
            prompt = "Create a useful brief.",
            attachmentIds = new[] { Guid.NewGuid() },
            outputFormat = "html",
        }, DocumentTestRequests.NewKey());
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(GenerationJobErrorCodes.DocumentRequestInvalid, (await unsupported.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Document_request_with_null_attachment_ids_defaults_to_no_sources()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client);
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            description = "Create a concise professional report.",
            documentType = "report",
            length = "standard",
            tone = "professional",
            language = "en",
            outputFormat = "pdf",
            attachmentIds = (Guid[]?)null,
        }, DocumentTestRequests.NewKey());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>())!;
        var terminal = await WaitForTerminal(client, created.Job.Id);
        Assert.Equal(GenerationJobStatus.Succeeded.ToString(), terminal.Status);
    }

    [Fact]
    public async Task Document_job_cannot_process_another_workspace_members_private_file()
    {
        using var owner = factory.CreateClient();
        var ownerAuth = await Register(owner);
        var upload = await Upload(owner, ownerAuth.PersonalWorkspace.Id, "private-notes.txt", "Private source content.");
        var source = (await upload.Content.ReadFromJsonAsync<StoredFileDto>())!;

        using var member = factory.CreateClient();
        var memberAuth = await Register(member);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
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

        var response = await SendWithCsrf(member, HttpMethod.Post, "/api/document-generation/jobs", new
        {
            workspaceId = ownerAuth.PersonalWorkspace.Id,
            title = "Unauthorized source attempt",
            prompt = "Create a short document.",
            attachmentIds = new[] { source.Id },
            outputFormat = "pdf",
        }, DocumentTestRequests.NewKey());
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>())!;
        var terminal = await WaitForTerminal(member, created.Job.Id);

        Assert.Equal(GenerationJobStatus.Failed.ToString(), terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentAttachmentUnavailable, terminal.ErrorCode);
        using var verification = factory.Services.CreateScope();
        var verificationDb = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await verificationDb.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
    }

    [Fact]
    public async Task Document_representation_download_is_authenticated_and_safe()
    {
        using var owner = factory.CreateClient();
        var auth = await Register(owner);
        var upload = await Upload(owner, auth.PersonalWorkspace.Id, "notes.txt", "A short source note.");
        var source = (await upload.Content.ReadFromJsonAsync<StoredFileDto>())!;
        var response = await SendWithCsrf(owner, HttpMethod.Post, "/api/document-generation/jobs", new { workspaceId = auth.PersonalWorkspace.Id, title = "Notes", prompt = "Create a short document.", attachmentIds = new[] { source.Id }, outputFormat = "pdf" }, DocumentTestRequests.NewKey());
        var created = await response.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>();
        var job = await WaitForTerminal(owner, created!.Job.Id);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var asset = await db.Assets.Include(item => item.Representations).SingleAsync(item => item.SourceGenerationJobId == created.Job.Id);
        var representation = Assert.Single(asset.Representations);
        var download = await owner.GetAsync($"/api/assets/{asset.Id}/representations/{representation.Id}/download");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        Assert.True((await download.Content.ReadAsByteArrayAsync()).Length > 100);

        using var other = factory.CreateClient();
        await Register(other);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/assets/{asset.Id}/representations/{representation.Id}/download")).StatusCode);
    }

    private static async Task<AuthResponse> Register(HttpClient client)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new { displayName = "Document Tester", email = $"document-{Guid.NewGuid():N}@example.com", password = "StrongPassword!123", preferredLanguage = "en" });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, Guid workspaceId, string name, string content)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", name);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{workspaceId}/files") { Content = form };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        return await client.SendAsync(request);
    }

    private static async Task<GenerationJobDto> WaitForTerminal(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
            Assert.NotNull(job);
            if (job.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        var final = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{id}");
        throw new TimeoutException($"Document job {id} did not reach a terminal state. Status={final?.Status}; Progress={final?.ProgressPercent}; Code={final?.ErrorCode}; Message={final?.ErrorMessage}");
    }

    // Callers that are not exercising the create route's retry-safety boundary still have to send a
    // unique key, exactly like apps/web/src/lib/api.ts does for every browser submission
    // (createDocumentGenerationJob(..., idempotencyKey = requestId())).
    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload, string? idempotencyKey = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}

public sealed class DocumentGenerationFailureTests : IClassFixture<DocumentRenderFailureApiFactory>
{
    private readonly DocumentRenderFailureApiFactory factory;

    public DocumentGenerationFailureTests(DocumentRenderFailureApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Provider_usage_is_retained_when_pdf_rendering_fails()
    {
        using var client = factory.CreateClient();
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var register = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        register.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        register.Content = JsonContent.Create(new { displayName = "Render Failure Tester", email = $"document-render-{Guid.NewGuid():N}@example.com", password = "StrongPassword!123", preferredLanguage = "en" });
        var authResponse = await client.SendAsync(register);
        Assert.Equal(HttpStatusCode.OK, authResponse.StatusCode);
        var auth = (await authResponse.Content.ReadFromJsonAsync<AuthResponse>())!;

        csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/document-generation/jobs");
        create.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        create.Headers.Add("Idempotency-Key", DocumentTestRequests.NewKey());
        create.Content = JsonContent.Create(new { workspaceId = auth.PersonalWorkspace.Id, description = "Create a concise report.", documentType = "report", length = "standard", tone = "professional", language = "en", outputFormat = "both", attachmentIds = Array.Empty<Guid>() });
        var createdResponse = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Accepted, createdResponse.StatusCode);
        var created = (await createdResponse.Content.ReadFromJsonAsync<CreateDocumentGenerationResponse>())!;

        GenerationJobDto? terminal = null;
        for (var attempt = 0; attempt < 120; attempt++)
        {
            terminal = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{created.Job.Id}");
            if (terminal?.Status is "Succeeded" or "Failed" or "Cancelled") break;
            await Task.Delay(50);
        }

        Assert.Equal("Failed", terminal?.Status);
        Assert.Equal(GenerationJobErrorCodes.DocumentRenderFailed, terminal?.ErrorCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == created.Job.Id);
        ProviderSpendPendingAssertions.AssertUsageHeld(usage);
        await ProviderSpendPendingAssertions.AssertSpendPendingAttempts(db, created.Job.Id);
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == created.Job.Id));
    }
}

internal sealed class DeterministicDocumentProvider : IDocumentGenerationProvider
{
    public Task<DocumentProviderResult> GenerateAsync(DocumentGenerationPrompt prompt, DocumentGenerationOptions options, CancellationToken cancellationToken = default)
    {
        var draft = new DocumentDraft
        {
            Title = "Generated launch brief",
            Summary = "A concise brief generated from the selected source.",
            Sections = [new DocumentSection { Heading = "Key points", Blocks = [new DocumentBlock { Type = DocumentBlockTypes.BulletList, Items = ["Clarity is the launch goal.", "Taslim supports a calm workspace."] }] }],
        };
        var usage = new AiUsageMetadata("document-test", "document-test", 80, null, 120, 0.0012m, 0.0012m, 8, "completed", false, PricingVersion: "document-test-v1", Currency: "USD", CostBasis: UsageCostBasis.Actual);
        return Task.FromResult(new DocumentProviderResult(draft, usage));
    }
}

internal sealed class FailingPdfDocumentRenderer : IDocumentRenderer
{
    public RenderedDocument RenderDocx(DocumentDraft draft, DocumentGenerationInput input, DocumentGenerationOptions options) =>
        new(AssetRepresentationTypes.Docx, "draft.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", [1, 2, 3]);

    public RenderedDocument RenderPdf(DocumentDraft draft, DocumentGenerationInput input, DocumentGenerationOptions options) =>
        throw new InvalidOperationException("intentional renderer test failure");
}

/// <summary>
/// Shared request plumbing for the Document Studio HTTP facts.
/// </summary>
/// <remarks>
/// <c>POST /api/document-generation/jobs</c> is an expensive AI route, so admission requires a unique
/// <c>Idempotency-Key</c> header - the retry-safe boundary docs/DOCUMENT_STUDIO_ARCHITECTURE.md
/// describes for document retries and the boundary the Presentation and Social creation routes already
/// enforce. Facts that are not testing that boundary still have to present a valid request, and the
/// shipped browser client always sends a fresh key (apps/web/src/lib/api.ts
/// createDocumentGenerationJob(..., idempotencyKey = requestId())), which is what this helper mirrors.
/// Keys must stay under the 80-character ceiling enforced by the job service.
/// </remarks>
internal static class DocumentTestRequests
{
    public const string IdempotencyHeader = "Idempotency-Key";

    public static string NewKey() => $"document-test-{Guid.NewGuid():N}";
}
