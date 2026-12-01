using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Persistence;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;
using FileSettings = Taslim.Api.Files.FileOptions;

namespace Taslim.Api.Tests.AcademicIntegration;

public partial class AcademicProjectsApiTests
{
    [Fact]
    public async Task Reviewed_upload_is_bound_to_the_owning_project_and_physical_page()
    {
        using var directory = new TemporaryPdfStorage();
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IAcademicStageHandler, AcademicScreenStageHandler>();
            services.Configure<FileSettings>(options => options.LocalRootPath = directory.Path);
        }));
        using var client = factory.CreateClient();
        var (_, workspaceId) = await RegisterAsync(client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var owner = await db.WorkspaceMembers.Where(m => m.WorkspaceId == workspaceId).Select(m => m.UserId).SingleAsync();
        var store = scope.ServiceProvider.GetRequiredService<IAcademicWorkflowStateStore>();
        var first = SourceReviewFixture(workspaceId, owner);
        var second = SourceReviewFixture(workspaceId, owner);
        Assert.True(await store.TryCreateAsync(first, default));
        Assert.True(await store.TryCreateAsync(second, default));
        var firstPath = $"/api/academic-projects/{first.ProjectId}/sources";
        var secondPath = $"/api/academic-projects/{second.ProjectId}/sources";
        using var reopened = await PostJsonAsync(client, firstPath + "/review", new { expectedRevision = first.Revision });
        Assert.True(reopened.IsSuccessStatusCode, await reopened.Content.ReadAsStringAsync());
        var openedRevision = (await store.LoadAsync(first.ProjectId, default))!.Revision;
        using var removed = await PostJsonAsync(client, firstPath + "/review",
            new { expectedRevision = openedRevision, removeSourceId = first.Sources.Single().SourceId });
        Assert.True(removed.IsSuccessStatusCode, await removed.Content.ReadAsStringAsync());
        var revision = (await store.LoadAsync(first.ProjectId, default))!.Revision;

        const string passage = "The team reviewed market access.";
        var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        pdf.AddPage(300, 120).AddText("Cover", 10, new PdfPoint(10, 80), font);
        // Visual word gaps in many publisher PDFs come from independently positioned
        // text runs. The page can be quoted normally even though it encodes no space glyphs.
        var page = pdf.AddPage(300, 120);
        page.AddText("The", 10, new PdfPoint(10, 80), font);
        page.AddText("team", 10, new PdfPoint(32, 80), font);
        page.AddText("reviewed", 10, new PdfPoint(60, 80), font);
        page.AddText("market", 10, new PdfPoint(105, 80), font);
        page.AddText("access.", 10, new PdfPoint(145, 80), font);
        using var form = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(pdf.Build());
        bytes.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(bytes, "file", "research.pdf");
        form.Add(new StringContent(revision.ToString(System.Globalization.CultureInfo.InvariantCulture)), "expectedRevision");
        using var request = new HttpRequestMessage(HttpMethod.Post, firstPath + "/pdf/preview") { Content = form };
        using var preview = await SendWithCsrfAsync(client, request);
        Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var view = await preview.Content.ReadFromJsonAsync<JsonElement>();
        var fileId = view.GetProperty("fileId").GetGuid();
        Assert.Equal(2, view.GetProperty("pages").GetArrayLength());
        var stored = await db.StoredFiles.AsNoTracking().SingleAsync(f => f.Id == fileId);
        Assert.Equal(owner, stored.UserId);
        Assert.Null(stored.ProjectId);
        Assert.Null(stored.ConversationId);

        object Selection(long expectedRevision, int pageNumber) => new
        {
            fileId, expectedRevision, pageNumber, passage, title = "Test research source",
            authors = new[] { "Fernández Montero, María Cristina", "de Munnik, Hannie", "Sondej, Agnieszka", "Pérez Domínguez, Ana" },
        };
        using var otherProject = await PostJsonAsync(client, secondPath + "/pdf", Selection(second.Revision, 2));
        Assert.Equal(HttpStatusCode.NotFound, otherProject.StatusCode);
        using var incorrectPage = await PostJsonAsync(client, firstPath + "/pdf", Selection(revision, 1));
        Assert.Equal(HttpStatusCode.BadRequest, incorrectPage.StatusCode);
        using var attached = await PostJsonAsync(client, firstPath + "/pdf", Selection(revision, 2));
        Assert.True(attached.IsSuccessStatusCode, await attached.Content.ReadAsStringAsync());
        var source = Assert.Single((await store.LoadAsync(first.ProjectId, default))!.Sources);
        Assert.Equal("Fernández Montero", source.AuthorByline![0].Family);
        Assert.Equal("María Cristina Fernández Montero", source.Authors[0]);
        Assert.Equal("Pérez Domínguez", source.AuthorByline[^1].Family);
        Assert.Null(source.AbstractText);
        Assert.Equal(passage, source.ReviewedPdf!.Passage);
        Assert.Equal(2, source.ReviewedPdf.PageNumber);
    }

    private sealed class TemporaryPdfStorage : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("academy-pdf-review-");
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }
}
