using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

internal static class SyntheticMovieDurationCapability
{
    // Deliberate test-only model boundary: these provider-free accounting fixtures need to
    // admit their 24-second movie shots, while retaining a finite declared capability.
    public const int MaximumSupportedSeconds = 60;
    public static bool Supports(int durationSeconds) => durationSeconds is > 0 and <= MaximumSupportedSeconds;
}

public sealed class SyntheticMovieDurationCapabilityTests
{
    [Theory]
    [InlineData(24, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void Synthetic_accounting_model_has_an_explicit_test_only_duration_boundary(
        int durationSeconds, bool supported) =>
        Assert.Equal(supported, SyntheticMovieDurationCapability.Supports(durationSeconds));
}

// End-to-end, provider-free regression for failed measured-duration publication.
// Real FFmpeg-created media is returned by a deterministic adapter; the real worker,
// private-file publisher, SQLite store, and usage ledger execute normally.
public sealed class MissingMeasuredDurationMovieFactory : MovieOperationalApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieVideoProvider>();
            services.AddSingleton<IMovieVideoProvider, MissingMeasuredDurationMovieProvider>();
        });
    }
}

public sealed class MovieDurationFailureAccountingTests : IClassFixture<MissingMeasuredDurationMovieFactory>
{
    private readonly MissingMeasuredDurationMovieFactory factory;

    public MovieDurationFailureAccountingTests(MissingMeasuredDurationMovieFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.Database.EnsureCreated();
        SyntheticProviderBudgetQuotes.EnsureMovieVideoQuote(db);
    }

    [Fact]
    public async Task Missing_provider_duration_fails_before_clip_publication_and_holds_provider_spend_unknown()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie measured duration failure fixture");
        var generated = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(
            factory,
            client,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/generate",
            new { title = "Synthetic FFmpeg output without provider duration" },
            idempotencyKey: $"missing-measured-duration-{Guid.NewGuid():N}");
        var terminal = await MovieDurationTestHelpers.WaitForTerminalAsync(client, generated.Job.Id);
        Assert.Equal("Failed", terminal.Status);
        Assert.Empty(terminal.Outputs);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        Assert.Equal(1, await db.UsageTransactions.CountAsync(item => item.GenerationJobId == generated.Job.Id));
        Assert.Equal($"generation:{generated.Job.Id:N}", usage.RequestId);
        var attempt = await db.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        MovieDurationTestHelpers.AssertPendingProviderSpend(usage, attempt);

        var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == generated.ClipId);
        Assert.Equal(MovieClipStatuses.Failed, clip.Status);
        Assert.Null(clip.AssetId);
        Assert.False(await db.Assets.AsNoTracking()
            .AnyAsync(item => item.SourceGenerationJobId == generated.Job.Id));
        Assert.False(await db.GenerationJobOutputs.AsNoTracking()
            .AnyAsync(item => item.GenerationJobId == generated.Job.Id));
        Assert.Empty(await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.Type == CreditLedgerEntryType.Debit).ToListAsync());
    }
}

public sealed class MissingMeasuredDurationMovieProvider : IMovieVideoProvider
{
    public string Key => "fake-movie";
    public bool IsAvailable => true;
    public IReadOnlyCollection<string> SupportedOperations { get; } =
        [MovieStudioOperations.QuickMovie, MovieStudioOperations.SceneClip];
    public MovieClipDurationRange? SceneClipDurationRange =>
        new(1, SyntheticMovieDurationCapability.MaximumSupportedSeconds);
    public string? SceneClipPricingModelKey => "fake-model";
    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        string aspectRatio) =>
        string.Equals(sourceResolution, "1080p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(targetResolution, "1080p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(qualityTier, "standard", StringComparison.OrdinalIgnoreCase)
        && string.Equals(processingPath, "native", StringComparison.OrdinalIgnoreCase);

    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        int durationSeconds,
        string aspectRatio) => SyntheticMovieDurationCapability.Supports(durationSeconds)
        && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);

    public Task<MovieVideoSubmission> SubmitAsync(
        MovieVideoGenerationRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new MovieVideoSubmission("missing-duration-provider-job"));

    public Task<MovieVideoProviderStatus> GetStatusAsync(
        string providerJobId, CancellationToken cancellationToken) =>
        Task.FromResult(new MovieVideoProviderStatus(MovieVideoProviderJobStatus.Succeeded, 100));

    public async Task<MovieVideoProviderOutput> RetrieveAsync(
        string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken)
    {
        var media = await SyntheticMovieMedia.GetAsync();
        // The fixture is a decodable one-second MP4; the only missing evidence is
        // the provider-reported measured duration needed to mark the clip ready.
        return new MovieVideoProviderOutput(
            "video/mp4",
            "synthetic-ffmpeg.mp4",
            media.Bytes.LongLength,
            _ => Task.FromResult<Stream>(new MemoryStream(media.Bytes, writable: false)),
            null,
            null,
            0.05m,
            0.037m,
            "USD",
            UsageCostBasis.Actual,
            "{\"mediaFixture\":\"local-ffmpeg\",\"providerUsage\":\"known-actual\"}");
    }

    public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class MovieProviderUnavailableAfterSubmitFactory : MovieOperationalApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieVideoProvider>();
            services.AddSingleton<IMovieVideoProvider, MovieProviderUnavailableAfterSubmit>();
        });
    }
}

public sealed class MovieWorkerProviderFailureAccountingTests : IClassFixture<MovieProviderUnavailableAfterSubmitFactory>
{
    private readonly MovieProviderUnavailableAfterSubmitFactory factory;

    public MovieWorkerProviderFailureAccountingTests(MovieProviderUnavailableAfterSubmitFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Provider_status_failure_after_quoted_admission_keeps_spend_held_without_asset_or_customer_charge()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie provider failure after admission");
        var generated = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(
            factory,
            client,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/generate",
            new { title = "Provider becomes unavailable after admission" },
            idempotencyKey: $"provider-worker-failure-{Guid.NewGuid():N}");
        var terminal = await MovieDurationTestHelpers.WaitForTerminalAsync(client, generated.Job.Id, maxAttempts: 600);
        Assert.Equal("Failed", terminal.Status);
        Assert.Empty(terminal.Outputs);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(0m, usage.ProviderCostUsd);
        Assert.False(usage.ProviderCostKnown);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);
        Assert.Null(usage.ActualRecordedAt);
        Assert.Empty(await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.UsageTransactionId == usage.Id && item.Type == CreditLedgerEntryType.Debit)
            .ToListAsync());

        var attempt = await db.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        var job = await db.GenerationJobs.AsNoTracking()
            .SingleAsync(item => item.Id == generated.Job.Id);
        Assert.Equal(GenerationJobStatus.Failed, job.Status);
        Assert.True(job.EstimatedProviderCostKnown);
        var heldEstimate = Assert.IsType<decimal>(job.EstimatedProviderCostUsd);
        Assert.True(heldEstimate >= 0m);
        Assert.True(attempt.EstimatedProviderCostKnown);
        Assert.Equal(heldEstimate, attempt.EstimatedProviderCostUsd);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.Equal("provider-unavailable-after-submit", attempt.ProviderExecutionId);
        Assert.Null(attempt.ProviderAccountKey);
        Assert.False(attempt.ProviderSpendReceiptVerified);
        Assert.Null(attempt.ActualProviderCostUsd);
        Assert.False(attempt.ActualProviderCostKnown);

        var execution = await db.MovieVideoProviderExecutions.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        Assert.Equal(attempt.ProviderExecutionId, execution.ProviderJobId);
        Assert.Equal(1, execution.AttemptCount);
        Assert.Equal(0, execution.PollCount);
        Assert.Equal(MovieVideoExecutionStatuses.ProviderUnavailable, execution.Status);
        var provider = Assert.IsType<MovieProviderUnavailableAfterSubmit>(
            scope.ServiceProvider.GetRequiredService<IMovieVideoProvider>());
        Assert.Equal(1, provider.SubmitCalls);

        var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == generated.ClipId);
        Assert.Equal(MovieClipStatuses.Failed, clip.Status);
        Assert.Null(clip.AssetId);
        Assert.False(await db.Assets.AsNoTracking()
            .AnyAsync(item => item.SourceGenerationJobId == generated.Job.Id));
        Assert.False(await db.GenerationJobOutputs.AsNoTracking()
            .AnyAsync(item => item.GenerationJobId == generated.Job.Id));
        var summary = await client.GetFromJsonAsync<UsageSummaryDto>(
            $"/api/workspaces/{fixture.Owner.PersonalWorkspace.Id}/usage/summary");
        Assert.Equal(0m, summary!.CustomerChargedAmount);
    }
}

public sealed class MovieProviderUnavailableAfterSubmit : IMovieVideoProvider
{
    private int submitCalls;
    public string Key => "fake-movie";
    public int SubmitCalls => Volatile.Read(ref submitCalls);
    public bool IsAvailable => true;
    public IReadOnlyCollection<string> SupportedOperations { get; } =
        [MovieStudioOperations.QuickMovie, MovieStudioOperations.SceneClip];
    public MovieClipDurationRange? SceneClipDurationRange =>
        new(1, SyntheticMovieDurationCapability.MaximumSupportedSeconds);
    public string? SceneClipPricingModelKey => "fake-model";
    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        string aspectRatio) =>
        string.Equals(sourceResolution, "1080p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(targetResolution, "1080p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(qualityTier, "standard", StringComparison.OrdinalIgnoreCase)
        && string.Equals(processingPath, "native", StringComparison.OrdinalIgnoreCase);

    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        int durationSeconds,
        string aspectRatio) => SyntheticMovieDurationCapability.Supports(durationSeconds)
        && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);

    public Task<MovieVideoSubmission> SubmitAsync(
        MovieVideoGenerationRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref submitCalls);
        return Task.FromResult(new MovieVideoSubmission("provider-unavailable-after-submit"));
    }

    public Task<MovieVideoProviderStatus> GetStatusAsync(
        string providerJobId, CancellationToken cancellationToken) =>
        Task.FromException<MovieVideoProviderStatus>(
            new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnavailable, false));

    public Task<MovieVideoProviderOutput> RetrieveAsync(
        string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
        Task.FromException<MovieVideoProviderOutput>(
            new InvalidOperationException("Retrieve must not run after provider failure."));

    public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class MovieFailureCostFactory(string currency, decimal? actual, decimal? estimate, string basis)
    : MovieOperationalApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieVideoProvider>();
            services.AddSingleton<IMovieVideoProvider>(
                new MovieFailureCostProvider(currency, actual, estimate, basis));
        });
    }
}

public sealed class MovieFailureCostProvider(string currency, decimal? actual, decimal? estimate, string basis)
    : IMovieVideoProvider
{
    public string Key => "fake-movie";
    public bool IsAvailable => true;
    public IReadOnlyCollection<string> SupportedOperations { get; } =
        [MovieStudioOperations.QuickMovie, MovieStudioOperations.SceneClip];
    public MovieClipDurationRange? SceneClipDurationRange =>
        new(1, SyntheticMovieDurationCapability.MaximumSupportedSeconds);
    public string? SceneClipPricingModelKey => "fake-model";
    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        string aspectRatio) =>
        string.Equals(sourceResolution, "1080p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(targetResolution, "1080p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(qualityTier, "standard", StringComparison.OrdinalIgnoreCase)
        && string.Equals(processingPath, "native", StringComparison.OrdinalIgnoreCase);

    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        int durationSeconds,
        string aspectRatio) => SyntheticMovieDurationCapability.Supports(durationSeconds)
        && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);

    public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new MovieVideoSubmission("failure-cost-synthetic"));
    public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
        Task.FromResult(new MovieVideoProviderStatus(MovieVideoProviderJobStatus.Succeeded, 100));
    public async Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken)
    {
        var media = await SyntheticMovieMedia.GetAsync();
        return new MovieVideoProviderOutput("video/mp4", "synthetic.mp4", media.Bytes.LongLength,
            _ => Task.FromResult<Stream>(new MemoryStream(media.Bytes, writable: false)),
            null, null, estimate, actual, currency, basis, null);
    }
    public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class MovieInvalidOutputCostAccountingTests
{
    [Theory]
    [InlineData("EUR", 0.037, 0.05, "Actual")]
    [InlineData("USD", -0.01, 0.05, "Actual")]
    [InlineData("USD", null, 0.05, "Estimated")]
    [InlineData("USD", 0.037, 0.05, "Estimated")]
    public async Task Invalid_output_holds_usage_reservation_without_customer_charge(
        string currency, double? actual, double? estimate, string basis)
    {
        using var factory = new MovieFailureCostFactory(currency, (decimal?)actual, (decimal?)estimate, basis);
        using (var setup = factory.Services.CreateScope())
        {
            var setupDb = setup.ServiceProvider.GetRequiredService<TaslimDbContext>();
            setupDb.Database.EnsureCreated();
            SyntheticProviderBudgetQuotes.EnsureMovieVideoQuote(setupDb);
        }
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "Movie failure cost fixture");
        var generated = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(
            factory, client, $"/api/movie-studio/shots/{fixture.Shot.Id}/generate",
            new { title = "Synthetic invalid duration" }, idempotencyKey: $"invalid-cost-{Guid.NewGuid():N}");
        var terminal = await MovieDurationTestHelpers.WaitForTerminalAsync(client, generated.Job.Id);
        Assert.Equal("Failed", terminal.Status);
        Assert.Empty(terminal.Outputs);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        MovieDurationTestHelpers.AssertPendingProviderSpend(usage, attempt);
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == generated.Job.Id));
    }
}

public sealed class MalformedMetadataMovieFactory : MovieOperationalApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieVideoProvider>();
            services.AddSingleton<IMovieVideoProvider, MeasuredDurationMovieProvider>();
            var registration = services.Single(item =>
                item.ServiceType == typeof(IGenerationJobHandler)
                && item.ImplementationType == typeof(MovieVideoGenerationJobHandler));
            services.Remove(registration);
            services.AddScoped<IGenerationJobHandler>(provider =>
                new MalformedMetadataMovieHandler(ActivatorUtilities.CreateInstance<MovieVideoGenerationJobHandler>(provider)));
        });
    }
}

public sealed class MalformedMetadataMovieHandler(MovieVideoGenerationJobHandler inner) : IGenerationJobHandler
{
    public bool CanHandle(string jobType) => inner.CanHandle(jobType);

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        var result = await inner.ExecuteAsync(job, progress, cancellationToken);
        return result with
        {
            Outputs = result.Outputs.Select(output => output.Asset is null
                ? output
                : output with { MetadataJson = "[]" }).ToArray(),
        };
    }
}

public sealed class MalformedMetadataMovieTests : IClassFixture<MalformedMetadataMovieFactory>
{
    private readonly MalformedMetadataMovieFactory factory;

    public MalformedMetadataMovieTests(MalformedMetadataMovieFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.Database.EnsureCreated();
        SyntheticProviderBudgetQuotes.EnsureMovieVideoQuote(db);
    }

    [Fact]
    public async Task Invalid_publication_metadata_fails_without_outputs_or_customer_charge_and_holds_provider_spend_unknown()
    {
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(client, title: "Movie malformed publication metadata");
        var generated = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(
            factory, client, $"/api/movie-studio/shots/{fixture.Shot.Id}/generate",
            new { title = "Synthetic output with invalid metadata" },
            idempotencyKey: $"invalid-metadata-{Guid.NewGuid():N}");
        var terminal = await MovieDurationTestHelpers.WaitForTerminalAsync(client, generated.Job.Id);
        Assert.Equal("Failed", terminal.Status);
        Assert.Empty(terminal.Outputs);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        var attempt = await db.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        MovieDurationTestHelpers.AssertPendingProviderSpend(usage, attempt);
        var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == generated.ClipId);
        Assert.Equal(MovieClipStatuses.Failed, clip.Status);
        Assert.Null(clip.AssetId);
        Assert.False(await db.Assets.AsNoTracking().AnyAsync(item => item.SourceGenerationJobId == generated.Job.Id));
        Assert.False(await db.GenerationJobOutputs.AsNoTracking().AnyAsync(item => item.GenerationJobId == generated.Job.Id));
        Assert.Empty(await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.UsageTransactionId == usage.Id && item.Type == CreditLedgerEntryType.Debit).ToListAsync());
    }
}

public sealed class MeasuredDurationMovieFactory : MovieOperationalApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieVideoProvider>();
            services.AddSingleton<IMovieVideoProvider, MeasuredDurationMovieProvider>();
        });
    }
}

public sealed class MovieMeasuredDurationSuccessAccountingTests : IClassFixture<MeasuredDurationMovieFactory>
{
    private readonly MeasuredDurationMovieFactory factory;

    public MovieMeasuredDurationSuccessAccountingTests(MeasuredDurationMovieFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.Database.EnsureCreated();
        SyntheticProviderBudgetQuotes.EnsureMovieVideoQuote(db);
    }

    [Fact]
    public async Task Ready_clip_uses_ffprobe_runtime_while_provider_spend_remains_pending()
    {
        var media = await SyntheticMovieMedia.GetAsync();
        using var client = factory.CreateClient();
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client, title: "Movie measured duration success fixture");
        var generated = await MovieOperationalFixtures.PostWithConfirmedMovieQuoteAsync<MovieStudioGenerationResponse>(
            factory,
            client,
            $"/api/movie-studio/shots/{fixture.Shot.Id}/generate",
            new { title = "Synthetic FFmpeg output with measured duration" },
            idempotencyKey: $"measured-duration-success-{Guid.NewGuid():N}");
        var terminal = await MovieDurationTestHelpers.WaitForTerminalAsync(client, generated.Job.Id);
        Assert.Equal("Succeeded", terminal.Status);
        Assert.Single(terminal.Outputs);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var clip = await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == generated.ClipId);
        Assert.Equal(MovieClipStatuses.Ready, clip.Status);
        Assert.Equal(media.MeasuredDurationSeconds, clip.DurationSeconds);
        Assert.NotNull(clip.AssetId);

        var asset = await db.Assets.AsNoTracking()
            .SingleAsync(item => item.Id == clip.AssetId && item.SourceGenerationJobId == generated.Job.Id);
        var output = await db.GenerationJobOutputs.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        Assert.Equal(1, await db.GenerationJobOutputs.CountAsync(item => item.GenerationJobId == generated.Job.Id));
        Assert.NotNull(output.StoredFileId);
        var storedFileId = output.StoredFileId!.Value;
        var storedFile = await db.StoredFiles.AsNoTracking()
            .SingleAsync(item => item.Id == storedFileId);
        Assert.Equal(StoredFileStatus.Ready, storedFile.Status);
        Assert.Equal(asset.Id, clip.AssetId);

        var usage = await db.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        Assert.Equal(1, await db.UsageTransactions.CountAsync(item => item.GenerationJobId == generated.Job.Id));
        Assert.Equal($"generation:{generated.Job.Id:N}", usage.RequestId);
        var attempt = await db.GenerationProviderAttempts.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == generated.Job.Id);
        MovieDurationTestHelpers.AssertPendingProviderSpend(usage, attempt);
        Assert.Empty(await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.UsageTransactionId == usage.Id && item.Type == CreditLedgerEntryType.Debit).ToListAsync());
    }
}

public sealed class MeasuredDurationMovieProvider : IMovieVideoProvider
{
    public string Key => "fake-movie";
    public bool IsAvailable => true;
    public IReadOnlyCollection<string> SupportedOperations { get; } =
        [MovieStudioOperations.QuickMovie, MovieStudioOperations.SceneClip];
    public MovieClipDurationRange? SceneClipDurationRange =>
        new(1, SyntheticMovieDurationCapability.MaximumSupportedSeconds);
    public string? SceneClipPricingModelKey => "fake-model";
    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        string aspectRatio) =>
        string.Equals(sourceResolution, "1080p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(targetResolution, "1080p", StringComparison.OrdinalIgnoreCase)
        && string.Equals(qualityTier, "standard", StringComparison.OrdinalIgnoreCase)
        && string.Equals(processingPath, "native", StringComparison.OrdinalIgnoreCase);

    public bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        int durationSeconds,
        string aspectRatio) => SyntheticMovieDurationCapability.Supports(durationSeconds)
        && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);

    public Task<MovieVideoSubmission> SubmitAsync(
        MovieVideoGenerationRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new MovieVideoSubmission("measured-duration-provider-job"));

    public Task<MovieVideoProviderStatus> GetStatusAsync(
        string providerJobId, CancellationToken cancellationToken) =>
        Task.FromResult(new MovieVideoProviderStatus(MovieVideoProviderJobStatus.Succeeded, 100));

    public async Task<MovieVideoProviderOutput> RetrieveAsync(
        string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken)
    {
        var media = await SyntheticMovieMedia.GetAsync();
        return new MovieVideoProviderOutput(
            "video/mp4",
            "synthetic-ffmpeg.mp4",
            media.Bytes.LongLength,
            _ => Task.FromResult<Stream>(new MemoryStream(media.Bytes, writable: false)),
            media.MeasuredDurationSeconds,
            null,
            0.05m,
            0.037m,
            "USD",
            UsageCostBasis.Actual,
            "{\"mediaFixture\":\"local-ffmpeg\",\"durationSource\":\"ffprobe\",\"providerUsage\":\"known-actual\"}");
    }

    public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class MovieDurationTestHelpers
{
    public static void AssertPendingProviderSpend(UsageTransaction usage, GenerationProviderAttempt attempt)
    {
        Assert.Equal(UsageTransactionStatus.Pending, usage.Status);
        Assert.Equal(0m, usage.ProviderCostUsd);
        Assert.False(usage.ProviderCostKnown);
        Assert.Null(usage.CostBasis);
        Assert.Null(usage.ActualRecordedAt);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);

        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.Null(attempt.ActualProviderCostUsd);
        Assert.False(attempt.ActualProviderCostKnown);
    }

    public static async Task<GenerationJobDto> WaitForTerminalAsync(HttpClient client, Guid jobId, int maxAttempts = 120)
    {
        GenerationJobDto? terminal = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            terminal = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
            Assert.NotNull(terminal);
            if (terminal!.Status is "Succeeded" or "Failed" or "Cancelled") return terminal;
            await Task.Delay(50);
        }

        Assert.NotNull(terminal);
        Assert.True(terminal!.Status is "Succeeded" or "Failed" or "Cancelled",
            $"Movie generation job did not reach a terminal state; last status was {terminal.Status}.");
        return terminal;
    }
}

internal sealed record SyntheticMovieMedia(byte[] Bytes, int MeasuredDurationSeconds)
{
    private static readonly Lazy<Task<SyntheticMovieMedia>> Cached = new(CreateAsync);

    public static Task<SyntheticMovieMedia> GetAsync() => Cached.Value;

    private static async Task<SyntheticMovieMedia> CreateAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"taslim-movie-duration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "synthetic.mp4");
        try
        {
            await RunAsync("ffmpeg",
                "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=32x32:r=25",
                "-t", "1", "-an", "-c:v", "mpeg4", "-q:v", "5",
                "-movflags", "+faststart", "-y", path);
            var measured = await RunAsync("ffprobe",
                "-v", "error", "-show_entries", "format=duration",
                "-of", "default=noprint_wrappers=1:nokey=1", path);
            if (!decimal.TryParse(measured, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
                || seconds is <= 0 or > 3_600)
                throw new InvalidOperationException($"ffprobe returned an invalid synthetic media duration: '{measured}'.");
            var roundedDuration = checked((int)Math.Round(seconds, MidpointRounding.AwayFromZero));
            if (roundedDuration != 1 || Math.Abs(seconds - roundedDuration) > 0.001m)
                throw new InvalidOperationException($"Expected one second of synthetic media, but ffprobe measured {seconds.ToString(CultureInfo.InvariantCulture)} seconds.");
            var bytes = await File.ReadAllBytesAsync(path);
            if (bytes.Length == 0) throw new InvalidOperationException("FFmpeg generated an empty synthetic MP4.");
            return new SyntheticMovieMedia(bytes, roundedDuration);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<string> RunAsync(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Could not start {executable} for the synthetic Movie media fixture.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{executable} failed while building the synthetic Movie fixture (exit {process.ExitCode}): {error}");
        return output.Trim();
    }
}
