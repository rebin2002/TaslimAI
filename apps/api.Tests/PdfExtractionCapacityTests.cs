using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Persistence;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;
using FileSettings = Taslim.Api.Files.FileOptions;

namespace Taslim.Api.Tests;

public sealed class PdfExtractionCapacityTests
{
    private const string DocumentText = "PDF capacity check";

    [Fact]
    public async Task Busy_upload_can_retry_while_an_ordinary_pdf_is_still_processing()
    {
        var directory = Directory.CreateTempSubdirectory("taslim-pdf-capacity-");
        using var worker = new ControlledWorker();
        try
        {
            using var parent = new TaslimApiFactory();
            using var app = parent.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.Configure<FileSettings>(options => options.LocalRootPath = directory.FullName);
                services.RemoveAll<IFileStorageService>();
                services.AddSingleton<IFileStorageService, LocalFileStorageService>();
                services.Configure<PdfExtractionWorkerOptions>(options =>
                {
                    options.Enabled = true;
                    options.BaseAddress = "http://pdf-worker.test";
                });
                services.AddHttpClient(PdfExtractionWorkerClient.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => worker);
            }));

            using var client = app.CreateClient();
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.Database.EnsureCreatedAsync();
            await SetCsrfAsync(client);
            using var registration = await client.PostAsJsonAsync("/api/auth/register", new
            {
                displayName = "PDF Capacity",
                email = $"pdf-capacity-{Guid.NewGuid():N}@example.test",
                password = "StrongPassword!123",
                preferredLanguage = "en",
            });
            registration.EnsureSuccessStatusCode();
            var auth = (await registration.Content.ReadFromJsonAsync<AuthResponse>())!;
            await SetCsrfAsync(client);
            var workspace = auth.PersonalWorkspace.Id;
            var route = $"/api/workspaces/{workspace}/files";
            var builder = new PdfDocumentBuilder();
            var page = builder.AddPage(200, 100);
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);
            page.AddText(DocumentText, 10, new PdfPoint(10, 75), font);
            var pdf = builder.Build();

            var firstUpload = UploadAsync(client, route, "first.pdf", pdf);
            try
            {
                await worker.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
                using var busy = await UploadAsync(client, route, "retry.pdf", pdf);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(1), busy.Headers.RetryAfter?.Delta);
                Assert.Equal("PDF_EXTRACTION_BUSY", (await busy.Content.ReadFromJsonAsync<ErrorEnvelope>())!.Error.Code);
                var visible = (await client.GetFromJsonAsync<StoredFileDto[]>(route))!;
                Assert.DoesNotContain(visible, row => row.OriginalFileName == "retry.pdf");

                var rejected = await db.StoredFiles.AsNoTracking().SingleAsync(row =>
                    row.WorkspaceId == workspace && row.OriginalFileName == "retry.pdf");
                Assert.Equal(StoredFileStatus.Deleted, rejected.Status);
                Assert.Equal(FileExtractionStatus.NotStarted, rejected.TextExtractionStatus);
                var storage = scope.ServiceProvider.GetRequiredService<IFileStorageService>();
                Assert.False(await storage.ExistsAsync(rejected.StorageKey));

                using var accepted = await UploadAsync(client, route, "retry.pdf", pdf);
                Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
                Assert.Equal("Ready", (await accepted.Content.ReadFromJsonAsync<StoredFileDto>())!.Status);
            }
            finally
            {
                worker.ReleaseFirst.TrySetResult();
                using var first = await firstUpload;
                Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            }

            var files = (await client.GetFromJsonAsync<StoredFileDto[]>(route))!;
            Assert.Equal(new[] { "first.pdf", "retry.pdf" }, files.Select(row => row.OriginalFileName).Order().ToArray());
            Assert.All(files, row =>
            {
                Assert.Equal("Ready", row.Status);
                Assert.Equal(DocumentText.Length, row.ExtractedTextLength);
            });
            Assert.Equal(3, worker.RequestCount);
            Assert.Equal(2, Directory.EnumerateFiles(directory.FullName, "*", SearchOption.AllDirectories).Count());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task SetCsrfAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string route, string name, byte[] pdf)
    {
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(pdf);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(content, "file", name);
        return await client.PostAsync(route, form);
    }

    private sealed class ControlledWorker : HttpMessageHandler
    {
        private int requests;
        public int RequestCount => Volatile.Read(ref requests);
        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var number = Interlocked.Increment(ref requests);
            if (number == 1)
            {
                FirstRequest.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(cancellationToken);
            }
            if (number == 2) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    status = "Ready", extractedText = DocumentText, extractedTextLength = DocumentText.Length,
                    metadataJson = "{\"kind\":\"pdf\",\"bounded\":false}", failureCode = (string?)null,
                }),
            };
        }
    }
}
