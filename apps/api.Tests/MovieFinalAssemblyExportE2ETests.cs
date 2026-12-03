using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Provider-safe acceptance for the final movie export path. The real controllers,
/// authorization, persistence, generation worker, output validation, private asset
/// publication and download path are exercised; only the video provider and the
/// FFmpeg assembly executor are replaced with deterministic in-memory doubles.
/// </summary>
public sealed class MovieFinalAssemblyApiFactory : MovieOperationalApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("MovieFinalAssembly:Enabled", "true");
        builder.UseSetting("MovieFinalAssembly:FfmpegPath", "unused-deterministic-executor");
        builder.UseSetting("GenerationJobs:PollIntervalMilliseconds", "25");
        builder.UseSetting("GenerationBudget:Enabled", "true");
        builder.UseSetting("GenerationBudget:RejectUnknownEstimates", "true");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieFinalAssemblyExecutor>();
            services.AddSingleton<IMovieFinalAssemblyExecutor, DeterministicMovieFinalAssemblyExecutor>();
        });
    }
}

/// <summary>
/// Deterministic replacement for the local FFmpeg executor. It never spawns a
/// process and never touches the network, but it produces a real byte stream that
/// the normal StoredFile/Asset publication path persists and serves.
/// </summary>
internal sealed class DeterministicMovieFinalAssemblyExecutor : IMovieFinalAssemblyExecutor
{
    public ConcurrentDictionary<Guid, Task> OutputGates { get; } = new();
    public string Key => "deterministic-test";
    public bool IsAvailable => true;

    public async Task<MovieFinalAssemblyExecutionResult> ExecuteAsync(
        MovieFinalAssemblyExecutionRequest request,
        IProgress<int> progress,
        CancellationToken cancellationToken)
    {
        progress.Report(50);
        if (OutputGates.TryGetValue(request.Contract.MovieProjectId, out var gate))
            await gate.WaitAsync(cancellationToken);
        // A real, minimal ISO base media file header so the production
        // deterministic output quality control accepts the artifact.
        var payload = new byte[4096];
        payload[3] = 0x18;                                  // ftyp box size (24)
        "ftyp"u8.CopyTo(payload.AsSpan(4));                  // box type
        "isom"u8.CopyTo(payload.AsSpan(8));                  // major brand
        payload[15] = 0x02;                                  // minor version
        "isom"u8.CopyTo(payload.AsSpan(16));                 // compatible brand
        "mp42"u8.CopyTo(payload.AsSpan(20));                 // compatible brand
        var duration = Math.Max(1, request.Contract.ExpectedDurationSeconds);
        return new MovieFinalAssemblyExecutionResult(
            "master.mp4",
            "video/mp4",
            payload.Length,
            _ => Task.FromResult<Stream>(new MemoryStream(payload, writable: false)),
            new MovieResolution(request.Contract.Profile.Width, request.Contract.Profile.Height),
            duration,
            "deterministic-final-assembly-sha256",
            "{\"assetType\":\"video\",\"contentType\":\"video/mp4\",\"executor\":\"deterministic-test\"}");
    }
}

[CollectionDefinition("MovieFinalAssemblyAcceptance", DisableParallelization = true)]
public sealed class MovieFinalAssemblyAcceptanceCollectionDefinition { }

[Collection("MovieFinalAssemblyAcceptance")]
public sealed class MovieFinalAssemblyExportE2ETests : IClassFixture<MovieFinalAssemblyApiFactory>
{
    private readonly MovieFinalAssemblyApiFactory factory;

    public MovieFinalAssemblyExportE2ETests(MovieFinalAssemblyApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var provider = scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>();
        var modelKey = Assert.IsType<string>(provider.SceneClipPricingModelKey);
        db.Database.EnsureCreated();
        // The fake provider is covered through the real Movie controller and quote
        // estimator, with only this isolated test catalog row funding its attempts.
        if (!db.ProviderCapabilityPricings.Any(item => item.PricingVersion == "pr1077-movie-e2e-v1"))
        {
            db.ProviderCapabilityPricings.Add(new ProviderCapabilityPricing
            {
                Id = Guid.NewGuid(),
                CapabilityKey = "movie.video",
                ProviderKey = "fake-movie",
                ModelKey = modelKey,
                SourceResolution = "1080p",
                TargetResolution = "1080p",
                QualityTier = MovieQualityLevels.Standard,
                ProcessingPath = "native",
                SupportsUpscaling = false,
                MaxDurationSeconds = 3_600,
                MaxRetryAttempts = 8,
                MaxUpscalePasses = 3,
                BasePriceUsdPerSecondMin = 0.0001m,
                BasePriceUsdPerSecondMax = 0.0002m,
                Currency = "USD",
                PricingVersion = "pr1077-movie-e2e-v1",
                EffectiveAtUtc = DateTime.UtcNow,
                Source = "test-fixture",
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }
    }

    [Fact]
    public async Task Approved_selected_take_exports_a_durable_private_master_that_downloads()
    {
        using var client = factory.CreateClient();
        factory.Scenarios[FakeProviderKind.Movie] = FakeProviderScenario.ImmediateSuccess;
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "Final assembly export acceptance");
        var projectId = fixture.Project.Project.Id;
        var shotId = fixture.Shot.Id;

        var takeId = await CreateFinalizedTakeAsync(client, projectId, shotId, "final-assembly-export");

        // A finalized take with a ready private video asset is the only accepted source.
        var assembly = await MovieOperationalFixtures.PostAsync<MovieFinalAssemblyDto>(
            client,
            $"/api/movie-studio/projects/{projectId}/final-assembly",
            new
            {
                resolutionProfile = MovieFinalAssemblyProfiles.Hd1080p,
                timeline = new[] { new { takeId, inPointSeconds = 0m } },
            },
            idempotencyKey: "final-assembly-export-1");

        Assert.Contains(assembly.Status,
            new[] { MovieAssemblyStatuses.Queued, MovieAssemblyStatuses.Assembling, MovieAssemblyStatuses.Ready });
        Assert.NotNull(assembly.GenerationJobId);
        Assert.Equal(MovieFinalAssemblyProfiles.Hd1080p, assembly.ResolutionProfile);
        Assert.Equal(1_920, assembly.OutputWidth);
        Assert.Equal(1_080, assembly.OutputHeight);
        Assert.Contains(takeId, assembly.SourceTakeIds);

        var ready = await WaitForAssemblyAsync(client, assembly.Id);
        if (ready.Status != MovieAssemblyStatuses.Ready)
        {
            using var diagScope = factory.Services.CreateScope();
            var diagDb = diagScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var stored = await diagDb.MovieAssemblies.AsNoTracking().FirstAsync(item => item.Id == assembly.Id);
            var jobCode = ready.GenerationJobId is Guid gj
                ? (await diagDb.GenerationJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == gj))?.ErrorCode
                : null;
            Assert.Fail($"Final assembly ended '{ready.Status}'. Assembly error: {stored.LastErrorCode ?? "none"}. Job error: {jobCode ?? "none"}.");
        }
        Assert.True(ready.Status == MovieAssemblyStatuses.Ready,
            $"Final assembly ended '{ready.Status}' (job error: {ready.Job?.ErrorCode ?? "none"}).");
        Assert.Equal(100, ready.ProgressPercent);
        Assert.Equal(MovieFinalAssemblyQcStatuses.Passed, ready.QcStatus);
        Assert.NotNull(ready.OutputAssetId);
        Assert.NotNull(ready.CompletedAt);

        // The published master is a private asset served through the movie-scoped
        // download endpoint; no provider URL or storage key is exposed.
        using var download = await client.GetAsync($"/api/movie-studio/final-assemblies/{assembly.Id}/download");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("video/mp4", download.Content.Headers.ContentType?.MediaType);
        var bytes = await download.Content.ReadAsByteArrayAsync();
        Assert.Equal(4_096, bytes.Length);

        // The durable asset really exists in private storage and is workspace-scoped.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var asset = await db.Assets.AsNoTracking().Include(item => item.StoredFile)
                .FirstOrDefaultAsync(item => item.Id == ready.OutputAssetId!.Value);
            Assert.NotNull(asset);
            Assert.Equal(AssetTypes.Video, asset!.AssetType);
            Assert.Equal(fixture.Owner.PersonalWorkspace.Id, asset.WorkspaceId);
            Assert.NotNull(asset.StoredFile);
            Assert.Equal(StoredFileStatus.Ready, asset.StoredFile!.Status);
            // Full Movie assets are scoped to the movie's root Project record.
            Assert.Equal(fixture.Project.Project.ProjectId, asset.ProjectId);
        }

        // Idempotency: replaying the identical request returns the same assembly.
        var replay = await MovieOperationalFixtures.PostAsync<MovieFinalAssemblyDto>(
            client,
            $"/api/movie-studio/projects/{projectId}/final-assembly",
            new
            {
                resolutionProfile = MovieFinalAssemblyProfiles.Hd1080p,
                timeline = new[] { new { takeId, inPointSeconds = 0m } },
            },
            idempotencyKey: "final-assembly-export-1");
        Assert.Equal(assembly.Id, replay.Id);
    }

    [Fact]
    public async Task Assembly_without_any_selected_take_is_rejected_before_any_job_is_created()
    {
        using var client = factory.CreateClient();
        factory.Scenarios[FakeProviderKind.Movie] = FakeProviderScenario.ImmediateSuccess;
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "Final assembly empty project");
        var projectId = fixture.Project.Project.Id;

        using var response = await MovieOperationalFixtures.SendWithCsrfAsync(
            client,
            HttpMethod.Post,
            $"/api/movie-studio/projects/{projectId}/final-assembly",
            new { resolutionProfile = MovieFinalAssemblyProfiles.Hd1080p },
            idempotencyKey: "final-assembly-empty-1");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ASSEMBLY_TIMELINE_INVALID", body.GetProperty("error").GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.MovieAssemblies.AsNoTracking().AnyAsync(item => item.MovieProjectId == projectId));
    }

    [Fact]
    public async Task Unfinished_assembly_has_no_downloadable_output()
    {
        using var client = factory.CreateClient();
        factory.Scenarios[FakeProviderKind.Movie] = FakeProviderScenario.ImmediateSuccess;
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "Final assembly not ready");
        var projectId = fixture.Project.Project.Id;
        var shotId = fixture.Shot.Id;

        var takeId = await CreateFinalizedTakeAsync(client, projectId, shotId, "final-assembly-pending");
        var executor = Assert.IsType<DeterministicMovieFinalAssemblyExecutor>(
            factory.Services.GetRequiredService<IMovieFinalAssemblyExecutor>());
        var allowOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(executor.OutputGates.TryAdd(projectId, allowOutput.Task));
        try
        {
            var assembly = await MovieOperationalFixtures.PostAsync<MovieFinalAssemblyDto>(
                client,
                $"/api/movie-studio/projects/{projectId}/final-assembly",
                new
                {
                    resolutionProfile = MovieFinalAssemblyProfiles.Hd1080p,
                    timeline = new[] { new { takeId, inPointSeconds = 0m } },
                },
                idempotencyKey: "final-assembly-pending-1");

            using var download = await client.GetAsync($"/api/movie-studio/final-assemblies/{assembly.Id}/download");
            Assert.Equal(HttpStatusCode.Conflict, download.StatusCode);
            var body = await download.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("MOVIE_FINAL_ASSEMBLY_NOT_READY", body.GetProperty("error").GetProperty("code").GetString());
        }
        finally
        {
            allowOutput.TrySetResult();
            executor.OutputGates.TryRemove(projectId, out _);
        }
    }

    [Fact]
    public async Task Reading_an_assembly_repairs_a_stale_sidecar_after_the_job_succeeds()
    {
        using var client = factory.CreateClient();
        factory.Scenarios[FakeProviderKind.Movie] = FakeProviderScenario.ImmediateSuccess;
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "Final assembly stale sidecar");
        var projectId = fixture.Project.Project.Id;
        var takeId = await CreateFinalizedTakeAsync(client, projectId, fixture.Shot.Id, "final-assembly-stale");
        var created = await MovieOperationalFixtures.PostAsync<MovieFinalAssemblyDto>(
            client,
            $"/api/movie-studio/projects/{projectId}/final-assembly",
            new
            {
                resolutionProfile = MovieFinalAssemblyProfiles.Hd1080p,
                timeline = new[] { new { takeId, inPointSeconds = 0m } },
            },
            idempotencyKey: "final-assembly-stale-1");

        var completed = await WaitForAssemblyAsync(client, created.Id);
        Assert.Equal(MovieAssemblyStatuses.Ready, completed.Status);
        Assert.NotNull(completed.OutputAssetId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var assemblyJobId = await db.MovieAssemblies.AsNoTracking()
                .Where(item => item.Id == created.Id)
                .Select(item => item.GenerationJobId)
                .SingleAsync();
            Assert.NotNull(assemblyJobId);
            Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == assemblyJobId)
                .ToListAsync());
            var usage = await db.UsageTransactions.AsNoTracking()
                .SingleAsync(item => item.GenerationJobId == assemblyJobId);
            Assert.Equal(UsageTransactionStatus.Completed, usage.Status);
            Assert.True(usage.ProviderCostKnown);
            Assert.Equal(0m, usage.ProviderCostUsd);
            Assert.Equal(0m, usage.EstimatedProviderCostUsd);
            Assert.Equal(0m, usage.ChargedAmount);
        }

        // Simulate a lost sidecar finalization after the canonical generation
        // job and asset publication have already committed.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await db.MovieAssemblies.Where(item => item.Id == created.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, MovieAssemblyStatuses.Assembling)
                    .SetProperty(item => item.QcStatus, MovieFinalAssemblyQcStatuses.NotRun)
                    .SetProperty(item => item.ProgressPercent, 50)
                    .SetProperty(item => item.CompletedAt, (DateTime?)null));
        }

        var reconciled = await client.GetFromJsonAsync<MovieFinalAssemblyDto>(
            $"/api/movie-studio/final-assemblies/{created.Id}");
        Assert.NotNull(reconciled);
        Assert.Equal(MovieAssemblyStatuses.Ready, reconciled!.Status);
        Assert.Equal(MovieFinalAssemblyQcStatuses.Passed, reconciled.QcStatus);
        Assert.Equal(100, reconciled.ProgressPercent);
        Assert.Equal(completed.OutputAssetId, reconciled.OutputAssetId);
        Assert.NotNull(reconciled.CompletedAt);
    }

    private async Task<Guid> CreateFinalizedTakeAsync(HttpClient client, Guid projectId, Guid shotId, string keyPrefix)
    {
        var generated = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(
            factory, client,
            $"/api/movie-studio/shots/{shotId}/generate",
            new { title = $"{keyPrefix} source take" },
            idempotencyKey: $"{keyPrefix}-generate");
        var terminal = await WaitForJobAsync(client, generated.Job.Id);
        Assert.True(terminal.Status == GenerationJobStatus.Succeeded.ToString(),
            $"Source movie job ended {terminal.Status} ({terminal.ErrorCode}): {terminal.ErrorMessage}");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Empty(factory.Services.GetServices<IProviderSpendReceiptVerifier>());
            Assert.IsType<ConfiguredProviderAccountScopeResolver>(factory.Services.GetService<IProviderAccountScopeResolver>());
            var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == generated.Job.Id);
            Assert.True(job.EstimatedProviderCostKnown);
            Assert.True(job.EstimatedProviderCostUsd > 0m);
            Assert.NotNull(job.CostEstimateJson);
            var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == generated.Job.Id);
            Assert.Equal(UsageFeature.Movie, usage.Feature);
            Assert.Equal(job.EstimatedProviderCostUsd, usage.EstimatedProviderCostUsd);
            Assert.NotNull(usage.CostEstimateJson);
            ProviderSpendPendingAssertions.AssertUsageHeld(usage);
            await ProviderSpendPendingAssertions.AssertSpendPendingAttempts(db, generated.Job.Id);
            var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == generated.Job.Id);
            Assert.Equal(job.EstimatedProviderCostUsd, attempt.EstimatedProviderCostUsd);
            Assert.True(attempt.EstimatedProviderCostKnown);
            Assert.False(attempt.ProviderSpendReceiptVerified);
            Assert.Null(attempt.ActualProviderCostUsd);
        }

        var assetId = await WaitForClipAssetAsync(generated.ClipId);
        var take = await MovieOperationalFixtures.PostAsync<MovieV2TakeDto>(
            client,
            $"/api/movie-studio/shots/{shotId}/takes",
            new
            {
                label = $"{keyPrefix} raw take",
                qualityLevel = MovieQualityLevels.Standard,
                autoDirectorEnabled = false,
                movieClipId = generated.ClipId,
                generationJobId = generated.Job.Id,
                assetId,
                notes = "Raw footage candidate retained for the export acceptance.",
            });
        var approved = await MovieOperationalFixtures.PostAsync<MovieV2TakeDto>(
            client,
            $"/api/movie-studio/takes/{take.Id}/approvals",
            new { decision = MovieApprovalDecisions.Approved, comment = "Reviewable take." });
        Assert.Equal(MovieTakeStatuses.Approved, approved.Status);

        using (var select = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post,
                   $"/api/movie-studio/takes/{take.Id}/select", null))
            Assert.Equal(HttpStatusCode.NoContent, select.StatusCode);
        using (var finalize = await MovieOperationalFixtures.SendWithCsrfAsync(client, HttpMethod.Post,
                   $"/api/movie-studio/takes/{take.Id}/finalize", null))
            Assert.Equal(HttpStatusCode.NoContent, finalize.StatusCode);
        return take.Id;
    }

    private async Task<Guid> WaitForClipAssetAsync(Guid clipId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        for (var attempt = 0; attempt < 160; attempt++)
        {
            var assetId = await db.MovieClips.AsNoTracking()
                .Where(item => item.Id == clipId)
                .Select(item => item.AssetId)
                .FirstOrDefaultAsync();
            if (assetId.HasValue) return assetId.Value;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Movie clip {clipId} never received a private asset.");
    }

    private static async Task<GenerationJobDto> WaitForJobAsync(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var current = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
            if (current?.Status is "Succeeded" or "Failed" or "Cancelled") return current;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Generation job {jobId} did not reach a terminal state.");
    }

    private static async Task<MovieFinalAssemblyDto> WaitForAssemblyAsync(HttpClient client, Guid assemblyId)
    {
        MovieFinalAssemblyDto? current = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            current = await client.GetFromJsonAsync<MovieFinalAssemblyDto>($"/api/movie-studio/final-assemblies/{assemblyId}");
            if (current?.Status is MovieAssemblyStatuses.Ready or MovieAssemblyStatuses.Failed or MovieAssemblyStatuses.Cancelled) return current;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Final assembly {assemblyId} did not reach a terminal state. Last status: {current?.Status}.");
    }
}
