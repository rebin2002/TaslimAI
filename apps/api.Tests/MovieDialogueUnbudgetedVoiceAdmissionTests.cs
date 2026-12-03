using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieDialogueUnbudgetedVoiceApiFactory : MovieOperationalApiFactory
{
    private readonly bool enabled;

    public MovieDialogueUnbudgetedVoiceApiFactory(bool enabled = true)
    {
        this.enabled = enabled;
    }

    public CountingSyntheticMovieDialogueVoiceProvider DialogueVoiceProvider { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("MovieDialogueVoice:Enabled", enabled ? "true" : "false");
        builder.UseSetting("MovieDialogueVoice:ProviderKey", CountingSyntheticMovieDialogueVoiceProvider.ProviderKey);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieDialogueVoiceProvider>();
            services.AddSingleton<IMovieDialogueVoiceProvider>(DialogueVoiceProvider);
        });
    }
}

/// <summary>
/// This fake is deliberately incapable of network access. If worker admission
/// regresses and dispatches without a durable quote, the counter exposes it and
/// the exception prevents this test from generating or publishing media.
/// </summary>
public sealed class CountingSyntheticMovieDialogueVoiceProvider : IMovieDialogueVoiceProvider
{
    public const string ProviderKey = "unbudgeted-dialogue-test";
    private int callCount;

    public string Key => ProviderKey;
    public int CallCount => Volatile.Read(ref callCount);

    public Task<MovieDialogueVoiceProviderResult> GenerateAsync(
        MovieDialogueVoiceProviderRequest request,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref callCount);
        return Task.FromException<MovieDialogueVoiceProviderResult>(
            new InvalidOperationException("The unbudgeted dialogue test fake must never be dispatched."));
    }
}

public sealed class MovieDialogueUnbudgetedVoiceAdmissionTests
{
    [Fact]
    public async Task Controller_created_dialogue_take_without_durable_quote_fails_before_dispatch_or_actual_cost()
    {
        await AssertAdmissionScenarioAsync(
            enabled: true,
            expectedErrorCode: "GENERATION_RESERVATION_REQUIRED");
    }

    [Fact]
    public async Task Disabled_movie_dialogue_voice_retains_explicit_unavailable_reason_without_dispatch()
    {
        await AssertAdmissionScenarioAsync(
            enabled: false,
            expectedErrorCode: GenerationJobErrorCodes.MovieDialogueVoiceProviderUnavailable);
    }

    private static async Task AssertAdmissionScenarioAsync(bool enabled, string expectedErrorCode)
    {
        using var factory = new MovieDialogueUnbudgetedVoiceApiFactory(enabled);
        using (var startupScope = factory.Services.CreateScope())
        {
            await startupScope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreatedAsync();
            var options = startupScope.ServiceProvider.GetRequiredService<IOptions<MovieDialogueVoiceOptions>>().Value;
            Assert.Equal(enabled, options.Enabled);
            Assert.Equal(CountingSyntheticMovieDialogueVoiceProvider.ProviderKey, options.ProviderKey);
            Assert.Contains(factory.DialogueVoiceProvider,
                startupScope.ServiceProvider.GetRequiredService<IEnumerable<IMovieDialogueVoiceProvider>>());
        }

        using var client = factory.CreateClient();

        // Create a distinct authenticated project through the API fixture. Movie Studio
        // has no planning-only clip route, so seed a local ready clip row rather than
        // queueing video generation or fabricating a quote for an unrelated provider.
        var fixture = await MovieOperationalFixtures.CreateFullMovieAsync(
            client,
            title: $"Unbudgeted dialogue admission {Guid.NewGuid():N}");
        var clipId = Guid.NewGuid();
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var now = DateTime.UtcNow;
            seedDb.MovieClips.Add(new MovieClip
            {
                Id = clipId,
                MovieProjectId = fixture.Project.Project.Id,
                MovieSceneId = fixture.Scene.Id,
                MovieShotId = fixture.Shot.Id,
                Status = MovieClipStatuses.Ready,
                DurationSeconds = 5,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await seedDb.SaveChangesAsync();
        }

        var line = await MovieOperationalFixtures.PostAsync<MovieDialogueLineDto>(
            client,
            $"/api/movie-studio/clips/{clipId}/dialogue",
            new
            {
                movieCharacterId = fixture.Character.Id,
                speakerName = "Mara",
                language = MovieDialogueLanguages.English,
                text = "There is no trustworthy quote for this voice take.",
                startMilliseconds = 0,
                endMilliseconds = 900,
                deliveryNotes = "Calm, then decisive.",
            });

        // This is the ordinary controller route: it must create and enqueue the
        // dialogue job itself rather than a test-created GenerationJob.
        var queued = await MovieOperationalFixtures.PostAsync<MovieDialogueTakeResponse>(
            client,
            $"/api/movie-studio/dialogue/{line.Id}/takes",
            new { label = "Unbudgeted voice take" },
            idempotencyKey: $"unbudgeted-dialogue-{Guid.NewGuid():N}");
        Assert.NotEqual(Guid.Empty, queued.Job.Id);
        Assert.Equal(queued.Job.Id, queued.Take.GenerationJobId);

        var terminal = await WaitForTerminalAsync(client, queued.Job.Id);
        Assert.Equal("Failed", terminal.Status);
        Assert.Equal(expectedErrorCode, terminal.ErrorCode);
        Assert.Equal(0, factory.DialogueVoiceProvider.CallCount);

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == queued.Job.Id);
        Assert.Equal(GenerationJobTypes.MovieDialogueVoiceGenerate, job.JobType);
        Assert.Equal(fixture.Owner.User.Id, job.CreatedByUserId);
        Assert.Null(job.EstimatedProviderCostUsd);
        Assert.False(job.EstimatedProviderCostKnown.GetValueOrDefault());
        Assert.Null(job.CostEstimateJson);
        Assert.Equal(expectedErrorCode, job.ErrorCode);

        var take = await db.MovieDialogueTakes.AsNoTracking().SingleAsync(item => item.Id == queued.Take.Id);
        Assert.Equal(MovieDialogueTakeStatuses.Failed, take.Status);
        Assert.Equal(job.Id, take.GenerationJobId);
        Assert.Null(take.AssetId);
        Assert.Null(take.StoredFileId);

        var usage = await db.UsageTransactions.AsNoTracking()
            .SingleAsync(item => item.GenerationJobId == job.Id);
        Assert.Equal(UsageTransactionStatus.Failed, usage.Status);
        Assert.Equal(UsageFeature.Voice, usage.Feature);
        Assert.Equal(UsageCurrencies.Usd, usage.Currency);
        Assert.Equal(UsageChargeUnit.Usd, usage.ChargedUnit);
        Assert.Null(usage.EstimatedProviderCostUsd);
        Assert.Null(usage.CostEstimateJson);
        Assert.Null(usage.PricingVersion);
        Assert.Null(usage.PricingSnapshotJson);
        Assert.Equal(0m, usage.ProviderCostUsd);
        Assert.False(usage.ProviderCostKnown);
        Assert.Equal(UsageCostBasis.Unknown, usage.CostBasis);
        Assert.Null(usage.ActualRecordedAt);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.False(usage.IsBillable);

        Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == job.Id)
            .ToListAsync());
        Assert.Empty(await db.CreditLedgerEntries.AsNoTracking()
            .Where(item => item.UsageTransactionId == usage.Id && item.Type == CreditLedgerEntryType.Debit)
            .ToListAsync());
        Assert.Equal(0, factory.DialogueVoiceProvider.CallCount);
    }

    private static async Task<GenerationJobDto> WaitForTerminalAsync(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 160; attempt++)
        {
            var current = await MovieOperationalFixtures.GetAsync<GenerationJobDto>(client, $"/api/generation/jobs/{jobId}");
            if (current.Status is "Succeeded" or "Failed" or "Cancelled") return current;
            await Task.Delay(25);
        }

        throw new TimeoutException($"Generation job {jobId} did not reach a terminal state.");
    }
}
