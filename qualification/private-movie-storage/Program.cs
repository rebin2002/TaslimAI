using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using ApiFileOptions = Taslim.Api.Files.FileOptions;

var port = ReadPort(Environment.GetEnvironmentVariable("PORT"));
var readiness = new QualificationReadiness();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Services.AddSingleton(readiness);
var app = builder.Build();
app.MapGet("/qualification/ready", (HttpContext context, QualificationReadiness state) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.Pragma = "no-cache";
    return Results.Text(state.IsComplete && state.Passed ? "PASS" : state.IsComplete ? "FAIL" : "NOT_READY",
        contentType: "text/plain; charset=utf-8",
        statusCode: state.IsComplete && state.Passed ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
});
await app.StartAsync();

var result = await Qualification.RunAsync();
readiness.Complete(result.Passed);
Console.WriteLine($"Qualification: {(result.Passed ? "PASS" : "FAIL")}; checks={result.PassedChecks}/{result.TotalChecks}; synthetic_sha256={result.SyntheticSha256 ?? "unavailable"}");
await app.WaitForShutdownAsync();

static int ReadPort(string? text) =>
    int.TryParse(text, out var port) && port is > 0 and <= 65535 ? port : 8080;

sealed class QualificationReadiness
{
    private volatile bool complete;
    private volatile bool passed;

    public bool IsComplete => complete;
    public bool Passed => passed;

    public void Complete(bool success)
    {
        passed = success;
        complete = true;
    }
}

sealed record QualificationResult(bool Passed, int PassedChecks, int TotalChecks, string? SyntheticSha256);

sealed class CheckLedger
{
    private int total;
    private int passed;

    public int Total => total;
    public int Passed => passed;
    public bool AllPassed => total > 0 && total == passed;

    public void Check(bool result)
    {
        total++;
        if (result) passed++;
    }
}

static class Qualification
{
    private const string ApiBase = "http://127.0.0.1:5187";
    private const string Password = "Qualification!Test123";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    public static async Task<QualificationResult> RunAsync()
    {
        var checks = new CheckLedger();
        string? digest = null;
        string? objectKey = null;
        S3CompatibleFileStorageService? storage = null;

        try
        {
            var movieBytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "assets", "synthetic-movie-clip.mp4"));
            digest = Convert.ToHexString(SHA256.HashData(movieBytes)).ToLowerInvariant();
            checks.Check(IsMp4(movieBytes));
            objectKey = $"qualification/965-1073/{Guid.NewGuid():N}/synthetic-movie-clip.mp4";

            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            var fileOptions = configuration.GetSection("Files").Get<ApiFileOptions>() ?? new ApiFileOptions();
            var storageConfigured = string.Equals(fileOptions.StorageProvider, FileStorageProviders.S3Compatible, StringComparison.OrdinalIgnoreCase)
                && fileOptions.IsS3Configured;
            checks.Check(storageConfigured);
            if (!storageConfigured) throw new InvalidOperationException();

            using var loggerFactory = LoggerFactory.Create(logging => logging.ClearProviders());
            storage = new S3CompatibleFileStorageService(
                Options.Create(fileOptions),
                loggerFactory.CreateLogger<S3CompatibleFileStorageService>());

            try
            {
                await using var input = new MemoryStream(movieBytes, writable: false);
                await storage.StoreAsync(objectKey, input);
                checks.Check(true);
            }
            catch
            {
                checks.Check(false);
            }

            try
            {
                checks.Check(await storage.ExistsAsync(objectKey));
            }
            catch
            {
                checks.Check(false);
            }

            await RunApplicationAssertionsAsync(checks, movieBytes, digest, objectKey);
        }
        catch
        {
            checks.Check(false);
        }
        finally
        {
            if (storage is not null && objectKey is not null)
            {
                try
                {
                    // This check is deliberately performed after all assertions and directly
                    // before cleanup, including when any earlier assertion threw or failed.
                    checks.Check(await storage.ExistsAsync(objectKey));
                }
                catch
                {
                    checks.Check(false);
                }

                try
                {
                    await storage.DeleteAsync(objectKey);
                    checks.Check(true);
                }
                catch
                {
                    checks.Check(false);
                }

                try
                {
                    checks.Check(!await storage.ExistsAsync(objectKey));
                }
                catch
                {
                    checks.Check(false);
                }

                try
                {
                    storage.Dispose();
                }
                catch
                {
                    checks.Check(false);
                }
            }
        }

        return new QualificationResult(checks.AllPassed, checks.Passed, checks.Total, digest);
    }

    private static async Task RunApplicationAssertionsAsync(CheckLedger checks, byte[] movieBytes, string digest, string objectKey)
    {
        using var health = NewClient();
        checks.Check(await WaitForApiAsync(health));

        using var owner = NewClient();
        using var foreign = NewClient();
        var ownerAccount = await RegisterAsync(checks, owner, "Movie Owner");
        var foreignAccount = await RegisterAsync(checks, foreign, "Movie Guest");
        checks.Check(ownerAccount.UserId != foreignAccount.UserId && ownerAccount.WorkspaceId != foreignAccount.WorkspaceId);

        var movieProjectId = await CreateMovieProjectAsync(checks, owner, ownerAccount.WorkspaceId);
        var sceneId = await CreateSceneAsync(checks, owner, movieProjectId);
        var shotId = await CreateShotAsync(checks, owner, sceneId);
        var projectContext = await ReadProjectContextAsync(movieProjectId);
        var assetId = Guid.NewGuid();
        var storedFileId = Guid.NewGuid();
        await SeedMovieClipAsync(
            projectContext,
            ownerAccount,
            movieProjectId,
            sceneId,
            shotId,
            assetId,
            storedFileId,
            movieBytes,
            digest,
            objectKey);
        checks.Check(true);

        using (var movieResponse = await owner.GetAsync($"/api/movie-studio/projects/{movieProjectId}"))
        {
            checks.Check(movieResponse.StatusCode == HttpStatusCode.OK);
            var body = await movieResponse.Content.ReadAsStringAsync();
            checks.Check(!body.Contains(objectKey, StringComparison.Ordinal)
                && !body.Contains("storageKey", StringComparison.OrdinalIgnoreCase)
                && MovieResponseReferencesAsset(body, assetId));
        }

        using (var metadata = await owner.GetAsync($"/api/assets/{assetId}"))
        {
            checks.Check(metadata.StatusCode == HttpStatusCode.OK);
            var body = await metadata.Content.ReadAsStringAsync();
            checks.Check(!body.Contains(objectKey, StringComparison.Ordinal)
                && !body.Contains("storageKey", StringComparison.OrdinalIgnoreCase));
        }

        using (var download = await owner.GetAsync($"/api/assets/{assetId}/download?inline=true"))
        {
            checks.Check(download.StatusCode == HttpStatusCode.OK);
            checks.Check(string.Equals(download.Content.Headers.ContentType?.MediaType, "video/mp4", StringComparison.OrdinalIgnoreCase));
            checks.Check((await download.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(movieBytes));
        }

        using (var foreignMovie = await foreign.GetAsync($"/api/movie-studio/projects/{movieProjectId}"))
            await CheckDeniedAsync(checks, foreignMovie, HttpStatusCode.NotFound, objectKey, movieBytes);
        using (var foreignMetadata = await foreign.GetAsync($"/api/assets/{assetId}"))
            await CheckDeniedAsync(checks, foreignMetadata, HttpStatusCode.NotFound, objectKey, movieBytes);
        using (var foreignDownload = await foreign.GetAsync($"/api/assets/{assetId}/download?inline=true"))
            await CheckDeniedAsync(checks, foreignDownload, HttpStatusCode.NotFound, objectKey, movieBytes);

        using var anonymous = NewClient();
        using (var anonymousMovie = await anonymous.GetAsync($"/api/movie-studio/projects/{movieProjectId}"))
            await CheckDeniedAsync(checks, anonymousMovie, HttpStatusCode.Unauthorized, objectKey, movieBytes);
        using (var anonymousMetadata = await anonymous.GetAsync($"/api/assets/{assetId}"))
            await CheckDeniedAsync(checks, anonymousMetadata, HttpStatusCode.Unauthorized, objectKey, movieBytes);
        using (var anonymousDownload = await anonymous.GetAsync($"/api/assets/{assetId}/download?inline=true"))
            await CheckDeniedAsync(checks, anonymousDownload, HttpStatusCode.Unauthorized, objectKey, movieBytes);

        using var secondOwnerSession = NewClient();
        checks.Check(await LoginAsync(secondOwnerSession, ownerAccount.Email));
        checks.Check(await CurrentUserMatchesAsync(secondOwnerSession, ownerAccount.UserId));
        checks.Check(await PostWithCsrfAsync(owner, "/api/auth/sessions/revoke", payload: null));
        using (var revokedMe = await secondOwnerSession.GetAsync("/api/auth/me"))
            checks.Check(revokedMe.StatusCode == HttpStatusCode.Unauthorized);
        using (var revokedMovie = await secondOwnerSession.GetAsync($"/api/movie-studio/projects/{movieProjectId}"))
            await CheckDeniedAsync(checks, revokedMovie, HttpStatusCode.Unauthorized, objectKey, movieBytes);
        using (var revokedAsset = await secondOwnerSession.GetAsync($"/api/assets/{assetId}/download?inline=true"))
            await CheckDeniedAsync(checks, revokedAsset, HttpStatusCode.Unauthorized, objectKey, movieBytes);

        using (var currentMe = await owner.GetAsync("/api/auth/me"))
            checks.Check(currentMe.StatusCode == HttpStatusCode.OK);
        using (var currentMovie = await owner.GetAsync($"/api/movie-studio/projects/{movieProjectId}"))
            checks.Check(currentMovie.StatusCode == HttpStatusCode.OK);
        using (var currentDownload = await owner.GetAsync($"/api/assets/{assetId}/download?inline=true"))
        {
            checks.Check(currentDownload.StatusCode == HttpStatusCode.OK);
            checks.Check((await currentDownload.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(movieBytes));
        }

        checks.Check(await PostWithCsrfAsync(owner, "/api/auth/logout", payload: null));
        checks.Check(await LoginAsync(owner, foreignAccount.Email));
        checks.Check(await CurrentUserMatchesAsync(owner, foreignAccount.UserId));
        using (var switchedMovie = await owner.GetAsync($"/api/movie-studio/projects/{movieProjectId}"))
            await CheckDeniedAsync(checks, switchedMovie, HttpStatusCode.NotFound, objectKey, movieBytes);
        using (var switchedAsset = await owner.GetAsync($"/api/assets/{assetId}/download?inline=true"))
            await CheckDeniedAsync(checks, switchedAsset, HttpStatusCode.NotFound, objectKey, movieBytes);
    }

    private static async Task<Account> RegisterAsync(CheckLedger checks, HttpClient client, string displayName)
    {
        var email = $"qualification-{Guid.NewGuid():N}@example.invalid";
        using var response = await PostWithCsrfResponseAsync(client, "/api/auth/register", new
        {
            displayName,
            email,
            password = Password,
            preferredLanguage = "en",
        });
        checks.Check(response.StatusCode == HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var user = Property(document.RootElement, "user");
        var workspace = Property(document.RootElement, "personalWorkspace");
        return new Account(Property(user, "id").GetGuid(), Property(workspace, "id").GetGuid(), email);
    }

    private static async Task<bool> LoginAsync(HttpClient client, string email)
    {
        using var response = await PostWithCsrfResponseAsync(client, "/api/auth/login", new { email, password = Password });
        return response.StatusCode == HttpStatusCode.OK;
    }

    private static async Task<bool> CurrentUserMatchesAsync(HttpClient client, Guid expectedUserId)
    {
        using var response = await client.GetAsync("/api/auth/me");
        if (response.StatusCode != HttpStatusCode.OK) return false;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Property(Property(document.RootElement, "user"), "id").GetGuid() == expectedUserId;
    }

    private static async Task CheckDeniedAsync(
        CheckLedger checks,
        HttpResponseMessage response,
        HttpStatusCode expectedStatus,
        string objectKey,
        byte[] movieBytes)
    {
        checks.Check(response.StatusCode == expectedStatus);
        var bodyBytes = await response.Content.ReadAsByteArrayAsync();
        var headerText = string.Join("\n", response.Headers
            .SelectMany(header => header.Value.Select(value => $"{header.Key}: {value}"))
            .Concat(response.Content.Headers.SelectMany(header => header.Value.Select(value => $"{header.Key}: {value}"))));
        var searchableText = Encoding.UTF8.GetString(bodyBytes) + "\n" + headerText;
        checks.Check(!ContainsStorageKeyDisclosure(searchableText, objectKey));
        checks.Check(!ContainsMediaDisclosure(bodyBytes, searchableText, movieBytes));
    }

    private static bool ContainsStorageKeyDisclosure(string text, string objectKey)
    {
        var escapedKey = Uri.EscapeDataString(objectKey);
        var base64Key = Convert.ToBase64String(Encoding.UTF8.GetBytes(objectKey));
        var keyNameIsExposed = new[] { "storagekey", "storage_key", "storage-key" }
            .Any(name => text.Contains(name, StringComparison.OrdinalIgnoreCase));
        var keyValueIsExposed = new[]
        {
            objectKey,
            escapedKey,
            escapedKey.ToLowerInvariant(),
            objectKey.Replace("/", "\\/", StringComparison.Ordinal),
            base64Key,
            ToBase64Url(base64Key),
        }.Any(value => text.Contains(value, StringComparison.Ordinal));
        return keyNameIsExposed || keyValueIsExposed;
    }

    private static bool ContainsMediaDisclosure(byte[] bodyBytes, string searchableText, byte[] movieBytes)
    {
        const int probeLength = 24;
        if (ContainsRawMovieChunk(bodyBytes, movieBytes, probeLength)) return true;

        var fullBase64 = Convert.ToBase64String(movieBytes);
        if (searchableText.Contains(fullBase64, StringComparison.Ordinal)
            || searchableText.Contains(ToBase64Url(fullBase64), StringComparison.Ordinal)) return true;

        if (movieBytes.Length < probeLength) return false;
        for (var offset = 0; offset <= movieBytes.Length - probeLength; offset++)
        {
            var encodedChunk = Convert.ToBase64String(movieBytes.AsSpan(offset, probeLength));
            if (searchableText.Contains(encodedChunk, StringComparison.Ordinal)
                || searchableText.Contains(ToBase64Url(encodedChunk), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool ContainsRawMovieChunk(byte[] bodyBytes, byte[] movieBytes, int probeLength)
    {
        if (movieBytes.Length < probeLength) return bodyBytes.AsSpan().IndexOf(movieBytes) >= 0;
        for (var offset = 0; offset <= movieBytes.Length - probeLength; offset++)
            if (bodyBytes.AsSpan().IndexOf(movieBytes.AsSpan(offset, probeLength)) >= 0) return true;
        return false;
    }

    private static string ToBase64Url(string base64) => base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task<Guid> CreateMovieProjectAsync(CheckLedger checks, HttpClient client, Guid workspaceId)
    {
        using var response = await PostWithCsrfResponseAsync(client, "/api/movie-studio/projects", new
        {
            workspaceId,
            mode = "Full",
            title = "Synthetic qualification movie",
            description = "One synthetic clip used only for private storage qualification.",
            durationSeconds = 1,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        checks.Check(response.StatusCode == HttpStatusCode.Accepted);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Property(Property(document.RootElement, "project"), "id").GetGuid();
    }

    private static async Task<Guid> CreateSceneAsync(CheckLedger checks, HttpClient client, Guid movieProjectId)
    {
        using var response = await PostWithCsrfResponseAsync(client, $"/api/movie-studio/projects/{movieProjectId}/scenes", new
        {
            title = "Synthetic establishing shot",
            summary = "A single provider-neutral scene for the private movie clip fixture.",
            durationSeconds = 1,
            continuityNotes = (string?)null,
            narration = (string?)null,
            dialogue = (string?)null,
        });
        checks.Check(response.StatusCode == HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Property(document.RootElement, "id").GetGuid();
    }

    private static async Task<Guid> CreateShotAsync(CheckLedger checks, HttpClient client, Guid sceneId)
    {
        using var response = await PostWithCsrfResponseAsync(client, $"/api/movie-studio/scenes/{sceneId}/shots", new
        {
            description = "One synthetic, silent, static movie clip.",
            cameraAndFraming = "Locked wide shot",
            cameraMotion = "Static",
            durationSeconds = 1,
            narration = (string?)null,
            dialogue = (string?)null,
            visualContinuityNotes = "Synthetic qualification media only.",
            purpose = "Storage readback qualification",
            subjects = "Solid color test frame",
            locationSet = "Synthetic test scene",
            productionRequirements = (string?)null,
            continuityReferences = (string?)null,
            subjectCharacterIds = Array.Empty<Guid>(),
            narrativeImportance = "Supporting",
            continuitySensitivity = "Low",
            upscaleSuitability = "Preferred",
        });
        checks.Check(response.StatusCode == HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Property(document.RootElement, "id").GetGuid();
    }

    private static async Task<MovieProjectContext> ReadProjectContextAsync(Guid movieProjectId)
    {
        var options = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(DisposableConnectionString())
            .Options;
        await using var db = new TaslimDbContext(options);
        var movie = await db.MovieProjects.AsNoTracking().SingleAsync(item => item.Id == movieProjectId);
        if (!movie.ProjectId.HasValue) throw new InvalidOperationException();
        return new MovieProjectContext(movie.Id, movie.WorkspaceId, movie.ProjectId.Value);
    }

    private static async Task SeedMovieClipAsync(
        MovieProjectContext project,
        Account owner,
        Guid movieProjectId,
        Guid sceneId,
        Guid shotId,
        Guid assetId,
        Guid storedFileId,
        byte[] movieBytes,
        string digest,
        string objectKey)
    {
        var now = DateTime.UtcNow;
        var options = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(DisposableConnectionString())
            .Options;
        await using var db = new TaslimDbContext(options);
        db.StoredFiles.Add(new StoredFile
        {
            Id = storedFileId,
            WorkspaceId = project.WorkspaceId,
            UserId = owner.UserId,
            ProjectId = project.ProjectId,
            OriginalFileName = "synthetic-movie-clip.mp4",
            StoredFileName = "synthetic-movie-clip.mp4",
            ContentType = "video/mp4",
            Extension = ".mp4",
            SizeBytes = movieBytes.LongLength,
            StorageProvider = FileStorageProviders.S3Compatible,
            StorageKey = objectKey,
            Status = StoredFileStatus.Ready,
            TextExtractionStatus = FileExtractionStatus.NotApplicable,
            ContentHashSha256 = digest,
            ContainerFormat = "mp4",
            DurationSeconds = 1,
            CreatedAt = now,
            ProcessedAt = now,
        });
        db.Assets.Add(new Asset
        {
            Id = assetId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = project.ProjectId,
            CreatedByUserId = owner.UserId,
            StoredFileId = storedFileId,
            Name = "Synthetic private movie clip",
            Description = "A tiny real MP4 generated for isolated storage qualification.",
            AssetType = AssetTypes.Video,
            MimeType = "video/mp4",
            Status = AssetStatus.Active,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.MovieClips.Add(new MovieClip
        {
            Id = Guid.NewGuid(),
            MovieProjectId = movieProjectId,
            MovieSceneId = sceneId,
            MovieShotId = shotId,
            AssetId = assetId,
            StoredFileId = storedFileId,
            Status = MovieClipStatuses.Ready,
            DurationSeconds = 1,
            MetadataJson = "{\"qualification\":true,\"synthetic\":true}",
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<bool> PostWithCsrfAsync(HttpClient client, string path, object? payload)
    {
        using var response = await PostWithCsrfResponseAsync(client, path, payload);
        return response.StatusCode == HttpStatusCode.OK;
    }

    private static async Task<HttpResponseMessage> PostWithCsrfResponseAsync(HttpClient client, string path, object? payload)
    {
        using var csrfResponse = await client.GetAsync("/api/auth/csrf");
        if (csrfResponse.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException();
        using var csrfDocument = JsonDocument.Parse(await csrfResponse.Content.ReadAsStringAsync());
        var csrfToken = Property(csrfDocument.RootElement, "token").GetString();
        if (string.IsNullOrWhiteSpace(csrfToken)) throw new InvalidOperationException();

        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrfToken);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }

    private static HttpClient NewClient()
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            AllowAutoRedirect = false,
        };
        return new HttpClient(handler) { BaseAddress = new Uri(ApiBase), Timeout = RequestTimeout };
    }

    private static async Task<bool> WaitForApiAsync(HttpClient client)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            try
            {
                using var response = await client.GetAsync("/health/live");
                if (response.StatusCode == HttpStatusCode.OK) return true;
            }
            catch
            {
                // The loopback Kestrel process may still be applying migrations.
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }
        return false;
    }

    private static bool MovieResponseReferencesAsset(string body, Guid assetId)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (ClipsContainAsset(root, assetId)) return true;
        if (!TryProperty(root, "scenes", out var scenes) || scenes.ValueKind != JsonValueKind.Array) return false;
        foreach (var scene in scenes.EnumerateArray())
        {
            if (ClipsContainAsset(scene, assetId)) return true;
            if (!TryProperty(scene, "shots", out var shots) || shots.ValueKind != JsonValueKind.Array) continue;
            if (shots.EnumerateArray().Any(shot => ClipsContainAsset(shot, assetId))) return true;
        }
        return false;
    }

    private static bool ClipsContainAsset(JsonElement parent, Guid assetId) =>
        TryProperty(parent, "clips", out var clips)
        && clips.ValueKind == JsonValueKind.Array
        && clips.EnumerateArray().Any(clip => TryProperty(clip, "assetId", out var value)
            && value.ValueKind == JsonValueKind.String
            && value.TryGetGuid(out var actualId)
            && actualId == assetId);

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        throw new InvalidOperationException();
    }

    private static bool IsMp4(byte[] bytes) => bytes.Length > 12
        && bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8)
        && bytes.AsSpan().IndexOf("moov"u8) >= 0
        && bytes.AsSpan().IndexOf("mdat"u8) >= 0;

    private static string DisposableConnectionString() =>
        Environment.GetEnvironmentVariable("QUALIFICATION_DATABASE_CONNECTION")
        ?? "Host=127.0.0.1;Port=5432;Database=qualification;Username=qualification;Pooling=false;Timeout=5;Command Timeout=10";

    private sealed record Account(Guid UserId, Guid WorkspaceId, string Email);
    private sealed record MovieProjectContext(Guid MovieProjectId, Guid WorkspaceId, Guid ProjectId);
}
