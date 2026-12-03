using System.Data.Common;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProductionRenderVersionInsertFailure : DbCommandInterceptor
{
    private int armed;
    private int injectedCount;

    public int InjectedCount => Volatile.Read(ref injectedCount);

    public void Arm() => Interlocked.Exchange(ref armed, 1);

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        ThrowIfArmedForProductionRender(command);
        return result;
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        ThrowIfArmedForProductionRender(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfArmedForProductionRender(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfArmedForProductionRender(command);
        return ValueTask.FromResult(result);
    }

    private void ThrowIfArmedForProductionRender(DbCommand command)
    {
        if (Volatile.Read(ref armed) == 0) return;
        if (!command.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
            || !command.CommandText.Contains("MovieProductionVersions", StringComparison.OrdinalIgnoreCase))
            return;

        Interlocked.Exchange(ref armed, 0);
        Interlocked.Increment(ref injectedCount);
        throw new SqliteException("SQLite Error 19: 'Injected ProductionRender version persistence failure.'", 19, 19);
    }
}

public sealed class MovieProductionPersistenceFailureFactory : MovieOperationalApiFactory
{
    public ProductionRenderVersionInsertFailure VersionInsertFailure { get; } = new();

    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddDbContext<TaslimDbContext>(options => options
                .UseSqlite($"Data Source={databasePath};Cache=Shared;Default Timeout=30")
                .AddInterceptors(VersionInsertFailure));
        });
    }
}

public sealed class MovieProductionPersistenceFailureTests : IClassFixture<MovieProductionPersistenceFailureFactory>
{
    private readonly MovieProductionPersistenceFailureFactory factory;

    public MovieProductionPersistenceFailureTests(MovieProductionPersistenceFailureFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Production_render_version_insert_failure_leaves_no_job_clip_charge_or_provider_work()
    {
        using var client = factory.CreateClient();
        var auth = await MovieOperationalFixtures.RegisterAsync(client, "Production persistence failure tester");
        var project = await MovieOperationalFixtures.PostAsync<MovieStudioProjectResponse>(client, "/api/movie-studio/projects", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            mode = MovieProjectModes.Quick,
            title = "Persistence failure",
            description = "A provider-free render admission regression.",
            durationSeconds = 24,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var scene = await MovieOperationalFixtures.PostAsync<MovieSceneDto>(client,
            $"/api/movie-studio/projects/{project.Project.Id}/scenes", new { title = "Opening", summary = "A deterministic test scene." });
        var shot = await MovieOperationalFixtures.PostAsync<MovieShotDto>(client,
            $"/api/movie-studio/scenes/{scene.Id}/shots", new { description = "A quiet, locked-off opening frame." });
        var storyboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/versions",
            new { stage = MovieProductionStages.StoryboardCandidate, compositionJson = "{\"frame\":\"wide\"}" });
        var approvedStoryboard = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{storyboard.Id}/review", new { approve = true });

        var storedFileId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var now = DateTime.UtcNow;
            db.StoredFiles.Add(new StoredFile
            {
                Id = storedFileId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                UserId = auth.User.Id,
                OriginalFileName = "keyframe.png",
                StoredFileName = "keyframe.png",
                ContentType = "image/png",
                Extension = ".png",
                SizeBytes = 128,
                StorageProvider = FileStorageProviders.Local,
                StorageKey = $"test/{storedFileId:N}",
                Status = StoredFileStatus.Ready,
                CreatedAt = now,
                ProcessedAt = now,
                TextExtractionStatus = FileExtractionStatus.NotApplicable,
            });
            db.Assets.Add(new Asset
            {
                Id = assetId,
                WorkspaceId = auth.PersonalWorkspace.Id,
                CreatedByUserId = auth.User.Id,
                StoredFileId = storedFileId,
                Name = "Approved keyframe reference",
                AssetType = AssetTypes.Image,
                MimeType = "image/png",
                Status = AssetStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var keyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/versions",
            new { stage = MovieProductionStages.ProductionKeyframe, sourceVersionId = approvedStoryboard.Id, compositionJson = "{\"frame\":\"keyframe\"}", assetId });
        var approvedKeyframe = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{keyframe.Id}/review", new { approve = true });
        var motion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/shots/{shot.Id}/production/motion-preview", new { sourceVersionId = approvedKeyframe.Id });
        var approvedMotion = await MovieOperationalFixtures.PostAsync<MovieProductionVersionDto>(client,
            $"/api/movie-studio/production/versions/{motion.Id}/review", new { approve = true });

        using (var pricingScope = factory.Services.CreateScope())
        {
            var pricingDb = pricingScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            await MovieOperationalFixtures.AddMoviePricingRouteAsync(
                pricingDb, "fake-movie", "fake-model", 0.01m, 0.02m, 0.01m, 0.02m);
        }
        var preflight = await client.GetFromJsonAsync<MovieProductionPreflightDto>(
            $"/api/movie-studio/shots/{shot.Id}/production/preflight?sourceVersionId={approvedMotion.Id}&targetResolution=1080p&qualityTier=Standard");
        Assert.NotNull(preflight);
        var priceIntent = Assert.IsType<MovieProductionPriceIntentDto>(preflight!.PriceIntent);
        var expectedMaximumAmountUsd = priceIntent.ExpectedMaximumAmountUsd;
        var quoteFingerprint = priceIntent.QuoteFingerprint;
        Assert.False(string.IsNullOrWhiteSpace(quoteFingerprint));
        Assert.Equal(quoteFingerprint, preflight.QuoteFingerprint);

        var provider = (FakeMovieVideoProvider)factory.Services.GetRequiredService<IMovieVideoProvider>();
        Assert.Equal("fake-movie", provider.Key);
        Assert.Equal("fake-model", provider.SceneClipPricingModelKey);
        using var beforeScope = factory.Services.CreateScope();
        var beforeDb = beforeScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var jobsBefore = await beforeDb.GenerationJobs.AsNoTracking().CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
        var movieJobsBefore = await beforeDb.GenerationJobs.AsNoTracking().CountAsync(item =>
            item.WorkspaceId == auth.PersonalWorkspace.Id && item.JobType == GenerationJobTypes.MovieClipGenerate);
        var clipsBefore = await beforeDb.MovieClips.AsNoTracking().CountAsync(item => item.MovieProjectId == project.Project.Id);
        var snapshotsBefore = await beforeDb.MovieCharacterContinuitySnapshots.AsNoTracking()
            .CountAsync(item => item.MovieShotId == shot.Id);
        var usagesBefore = await beforeDb.UsageTransactions.AsNoTracking().CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
        var ledgerBefore = await beforeDb.CreditLedgerEntries.AsNoTracking().CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id);
        var usageAmountsBefore = await beforeDb.UsageTransactions.AsNoTracking()
            .Where(item => item.WorkspaceId == auth.PersonalWorkspace.Id)
            .Select(item => new { item.ChargedAmount, item.ReversedAmount })
            .ToListAsync();
        var chargesBefore = usageAmountsBefore.Sum(item => item.ChargedAmount - item.ReversedAmount);
        var versionsBefore = await beforeDb.MovieProductionVersions.AsNoTracking().CountAsync(item => item.MovieShotId == shot.Id);
        var transitionsBefore = await beforeDb.MovieProductionStageTransitions.AsNoTracking().CountAsync(item => item.MovieShotId == shot.Id);
        var executionsBefore = await beforeDb.MovieVideoProviderExecutions.AsNoTracking().CountAsync();

        factory.VersionInsertFailure.Arm();
        using var orchestrationScope = factory.Services.CreateScope();
        var orchestrator = orchestrationScope.ServiceProvider.GetRequiredService<IMovieProductionGenerationOrchestrator>();
        var persistenceException = await Record.ExceptionAsync(async () =>
            await orchestrator.QueueApprovedAsync(auth.User.Id, new MovieProductionGenerationRequest(
                shot.Id,
                approvedMotion.Id,
                "Must not publish",
                null,
                "1080p",
                "Standard",
                ConfirmationAccepted: true,
                IdempotencyKey: $"persistence-failure-{Guid.NewGuid():N}",
                ExpectedMaximumAmountUsd: expectedMaximumAmountUsd,
                ExpectedQuoteFingerprint: quoteFingerprint)));
        Assert.NotNull(persistenceException);
        var exceptionDetails = persistenceException.ToString();
        Assert.True(exceptionDetails.Contains("Injected ProductionRender version persistence failure", StringComparison.Ordinal), exceptionDetails);
        Assert.Equal(1, factory.VersionInsertFailure.InjectedCount);
        Assert.Equal(0, provider.SubmitCalls);

        using var afterScope = factory.Services.CreateScope();
        var afterDb = afterScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.Equal(jobsBefore, await afterDb.GenerationJobs.AsNoTracking().CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(movieJobsBefore, await afterDb.GenerationJobs.AsNoTracking().CountAsync(item =>
            item.WorkspaceId == auth.PersonalWorkspace.Id && item.JobType == GenerationJobTypes.MovieClipGenerate));
        Assert.Equal(clipsBefore, await afterDb.MovieClips.AsNoTracking().CountAsync(item => item.MovieProjectId == project.Project.Id));
        Assert.Equal(snapshotsBefore, await afterDb.MovieCharacterContinuitySnapshots.AsNoTracking()
            .CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(usagesBefore, await afterDb.UsageTransactions.AsNoTracking().CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        Assert.Equal(ledgerBefore, await afterDb.CreditLedgerEntries.AsNoTracking().CountAsync(item => item.WorkspaceId == auth.PersonalWorkspace.Id));
        var usageAmountsAfter = await afterDb.UsageTransactions.AsNoTracking()
            .Where(item => item.WorkspaceId == auth.PersonalWorkspace.Id)
            .Select(item => new { item.ChargedAmount, item.ReversedAmount })
            .ToListAsync();
        Assert.Equal(chargesBefore, usageAmountsAfter.Sum(item => item.ChargedAmount - item.ReversedAmount));
        Assert.Equal(versionsBefore, await afterDb.MovieProductionVersions.AsNoTracking().CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(transitionsBefore, await afterDb.MovieProductionStageTransitions.AsNoTracking().CountAsync(item => item.MovieShotId == shot.Id));
        Assert.Equal(executionsBefore, await afterDb.MovieVideoProviderExecutions.AsNoTracking().CountAsync());
        Assert.False(await afterDb.MovieProductionVersions.AsNoTracking().AnyAsync(item =>
            item.MovieShotId == shot.Id && item.Stage == MovieProductionStages.ProductionRender));
    }
}
