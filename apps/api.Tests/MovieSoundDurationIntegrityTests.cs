using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieSoundDurationIntegrityTests
{
    private const int RequestedDurationMilliseconds = 750;

    [Theory]
    [InlineData(0, RequestedDurationMilliseconds)]
    [InlineData(-1, RequestedDurationMilliseconds)]
    [InlineData(RequestedDurationMilliseconds + 1, RequestedDurationMilliseconds)]
    public async Task Invalid_provider_reported_duration_is_rejected_before_publication(int reportedDurationMilliseconds, int maximumDurationMilliseconds)
    {
        var request = CreateRequest();
        var validOutput = await new FakeMovieSoundProvider().GenerateAsync(request);
        var provider = new FixedMovieSoundProvider(validOutput with { DurationMilliseconds = reportedDurationMilliseconds });
        var handler = CreateHandler(provider, maximumDurationMilliseconds);

        await Assert.ThrowsAsync<MovieSoundOutputInvalidException>(() => handler.ExecuteAsync(
            CreateJob(request), new Progress<int>(), CancellationToken.None));
    }

    [Fact]
    public async Task Provider_reported_duration_above_absolute_ceiling_is_rejected_before_publication()
    {
        var request = CreateRequest();
        var validOutput = await new FakeMovieSoundProvider().GenerateAsync(request);
        var provider = new FixedMovieSoundProvider(validOutput with { DurationMilliseconds = 86_400_001 });
        var handler = CreateHandler(provider, int.MaxValue);

        await Assert.ThrowsAsync<MovieSoundOutputInvalidException>(() => handler.ExecuteAsync(
            CreateJob(request), new Progress<int>(), CancellationToken.None));
    }

    [Fact]
    public async Task Provider_reported_duration_at_configured_maximum_is_accepted()
    {
        var request = CreateRequest();
        var validOutput = await new FakeMovieSoundProvider().GenerateAsync(request);
        var provider = new FixedMovieSoundProvider(validOutput with { DurationMilliseconds = RequestedDurationMilliseconds });
        var handler = CreateHandler(provider, RequestedDurationMilliseconds);

        var result = await handler.ExecuteAsync(CreateJob(request), new Progress<int>(), CancellationToken.None);

        AssertPublishedDuration(result, RequestedDurationMilliseconds);
    }

    [Fact]
    public async Task Missing_provider_duration_uses_valid_requested_duration_before_publication()
    {
        var request = CreateRequest();
        var validOutput = await new FakeMovieSoundProvider().GenerateAsync(request);
        var provider = new FixedMovieSoundProvider(validOutput with { DurationMilliseconds = null });
        var handler = CreateHandler(provider, RequestedDurationMilliseconds);

        var result = await handler.ExecuteAsync(CreateJob(request), new Progress<int>(), CancellationToken.None);

        AssertPublishedDuration(result, request.DurationMilliseconds);
    }

    private static MovieSoundGenerationInput CreateRequest(int durationMilliseconds = RequestedDurationMilliseconds) => new(
        Guid.NewGuid(), Guid.NewGuid(), null, null,
        MovieSoundKinds.SoundEffect, MovieSoundLayers.Foreground,
        "A soft latch", durationMilliseconds, null);

    private static GenerationJob CreateJob(MovieSoundGenerationInput request) => new()
    {
        Id = Guid.NewGuid(),
        InputJson = JsonSerializer.Serialize(request),
    };

    private static MovieSoundGenerationJobHandler CreateHandler(FixedMovieSoundProvider provider, int maximumDurationMilliseconds) => new(
        [provider],
        Options.Create(new MovieSoundOptions
        {
            Enabled = true,
            ProviderKey = provider.Key,
            MaxDurationMilliseconds = maximumDurationMilliseconds,
        }),
        NullLogger<MovieSoundGenerationJobHandler>.Instance);

    private static void AssertPublishedDuration(GenerationHandlerResult result, int expectedDurationMilliseconds)
    {
        using var resultDocument = JsonDocument.Parse(result.ResultJson);
        Assert.Equal(expectedDurationMilliseconds, resultDocument.RootElement.GetProperty("durationMilliseconds").GetInt32());

        var output = Assert.Single(result.Outputs);
        Assert.NotNull(output.FileArtifact);
        using var metadataDocument = JsonDocument.Parse(output.MetadataJson!);
        Assert.Equal(expectedDurationMilliseconds, metadataDocument.RootElement.GetProperty("durationMilliseconds").GetInt32());
    }

    private sealed class FixedMovieSoundProvider(MovieSoundProviderResult result) : IMovieSoundProvider
    {
        public string Key => "fixed";

        public Task<MovieSoundProviderResult> GenerateAsync(MovieSoundGenerationInput request, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }
}

public sealed class ProviderSpendReceiptExecutionIdValidationTests
{
    [Fact]
    public void Direct_response_can_be_bound_to_exact_attempt_without_a_readback_execution_id()
    {
        var attempt = CreateAttempt();
        var receipt = CreateReceipt(attempt, null, ProviderSpendReceiptSource.AuthenticatedProviderResponse);

        Assert.True(ProviderSpendReceiptValidation.Matches(attempt, receipt));
    }

    [Fact]
    public void Authenticated_readback_requires_a_concrete_exact_attempt_execution_id()
    {
        var attempt = CreateAttempt();
        var receipt = CreateReceipt(attempt, null, ProviderSpendReceiptSource.AuthenticatedReadback);

        Assert.False(ProviderSpendReceiptValidation.Matches(attempt, receipt));
        Assert.False(ProviderSpendReceiptValidation.IsPersistedAndValid(CreatePersistedAttempt(null)));

        attempt.ProviderExecutionId = "provider-execution-123";
        Assert.False(ProviderSpendReceiptValidation.Matches(attempt, receipt));
        Assert.False(ProviderSpendReceiptValidation.Matches(
            attempt,
            receipt with { ProviderExecutionId = "foreign-execution" }));
        Assert.True(ProviderSpendReceiptValidation.Matches(
            attempt,
            receipt with { ProviderExecutionId = attempt.ProviderExecutionId }));
        Assert.True(ProviderSpendReceiptValidation.IsPersistedAndValid(CreatePersistedAttempt(attempt.ProviderExecutionId)));
    }

    private static GenerationProviderAttempt CreateAttempt() => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = Guid.NewGuid(),
        JobConcurrencyToken = Guid.NewGuid(),
        Provider = "synthetic-readback-provider",
        ProviderAccountKey = "synthetic-account-scope",
        Status = GenerationProviderAttemptStatus.Started,
    };

    private static VerifiedProviderSpendReceipt CreateReceipt(
        GenerationProviderAttempt attempt,
        string? providerExecutionId,
        ProviderSpendReceiptSource source) => new(
            attempt.GenerationJobId,
            attempt.Id,
            attempt.JobConcurrencyToken,
            attempt.Provider,
            attempt.ProviderAccountKey!,
            providerExecutionId,
            "synthetic-receipt",
            UsageCurrencies.Usd,
            ProviderSpendReceiptKind.FinalCost,
            0.037m,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-authenticated-receipt"))),
            source);

    private static GenerationProviderAttempt CreatePersistedAttempt(string? providerExecutionId) => new()
    {
        ProviderExecutionId = providerExecutionId,
        ProviderAccountKey = "synthetic-account-scope",
        ProviderSpendReceiptVerified = true,
        ActualProviderCostKnown = true,
        ActualProviderCostUsd = 0.037m,
        ProviderSpendReceiptId = "synthetic-receipt",
        ProviderSpendReceiptDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-authenticated-receipt"))),
        ProviderSpendReceiptKind = ProviderSpendReceiptKind.FinalCost.ToString(),
        ProviderSpendReceiptCurrency = UsageCurrencies.Usd,
        ProviderSpendReceiptSource = ProviderSpendReceiptSource.AuthenticatedReadback.ToString(),
        ProviderSpendReceiptVerifiedAt = DateTime.UtcNow,
    };
}

public sealed class MovieSoundFailureSettlementTests
{
    [Theory]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "authenticated")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "unconfigured")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "missing")]
    [InlineData("EUR", 0.037, 0.05, UsageCostBasis.Actual, "missing")]
    [InlineData("USD", -0.037, 0.05, UsageCostBasis.Actual, "missing")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Estimated, "missing")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Unknown, "missing")]
    [InlineData("USD", 0.037, -0.05, UsageCostBasis.Estimated, "missing")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "authenticated-no-spend")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "foreign-job")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "foreign-attempt")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "foreign-token")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "foreign-provider")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "foreign-account")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "foreign-execution")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "wrong-currency")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "negative-cost")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "bad-kind")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "bad-receipt-id")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "bad-digest")]
    [InlineData("USD", 0.037, 0.05, UsageCostBasis.Actual, "timeout")]
    public async Task Invalid_reported_duration_settles_only_matching_authenticated_cost_and_holds_other_spend(
        string currency, double reportedCost, double estimatedCost, string basis, string receiptMode)
    {
        using var factory = new MovieSoundFailureSettlementFactory(currency, (decimal)reportedCost, (decimal)estimatedCost, basis, receiptMode);
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var (jobId, trackId) = await CreateRejectedMovieSoundJobAsync(client, auth.PersonalWorkspace.Id);

        var terminal = await WaitForTerminalAsync(client, jobId);

        Assert.Equal("Failed", terminal.Status);
        var expectedFailure = GenerationJobErrorCodes.MovieSoundOutputInvalid;
        Assert.Equal(expectedFailure, terminal.ErrorCode);
        Assert.Equal(1, factory.Provider.CallCount);
        if (factory.ReceiptVerifier is null)
            Assert.Empty(factory.Services.GetServices<IProviderSpendReceiptVerifier>());
        else
            Assert.Equal(1, factory.ReceiptVerifier.CallCount);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var trackRecord = await db.MovieSoundTracks.AsNoTracking().SingleAsync(item => item.Id == trackId);
        Assert.Equal(MovieSoundStatuses.Failed, trackRecord.Status);
        Assert.Equal(jobId, trackRecord.GenerationJobId);
        Assert.Null(trackRecord.AssetId);
        Assert.Empty(await db.GenerationJobOutputs.AsNoTracking().Where(item => item.GenerationJobId == jobId).ToListAsync());
        Assert.Empty(await db.Assets.AsNoTracking().Where(item => item.SourceGenerationJobId == jobId).ToListAsync());

        Assert.Equal(1, await db.UsageTransactions.AsNoTracking().CountAsync(item => item.GenerationJobId == jobId));
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == jobId);
        var proofSettled = receiptMode is "authenticated" or "authenticated-no-spend";
        var receiptCost = receiptMode == "authenticated-no-spend" ? 0m : (decimal)reportedCost;
        var expectedUsageStatus = proofSettled ? UsageTransactionStatus.Failed : UsageTransactionStatus.Pending;
        Assert.Equal(expectedUsageStatus, usage.Status);
        Assert.Equal(expectedFailure, usage.FailureCode);
        Assert.Equal(proofSettled ? receiptCost : 0m, usage.ProviderCostUsd);
        Assert.Equal(proofSettled, usage.ProviderCostKnown);
        Assert.Equal(proofSettled ? UsageCostBasis.Actual : null, usage.CostBasis);
        Assert.Equal(proofSettled ? "synthetic-settlement-model" : "pending", usage.Model);
        Assert.Equal(proofSettled ? 23 : null, usage.LatencyMs);
        Assert.Equal(proofSettled, usage.ActualRecordedAt.HasValue);
        Assert.False(usage.IsBillable);
        Assert.Null(usage.BillableAt);
        Assert.Equal(0m, usage.ChargedAmount);
        Assert.Equal(0m, usage.ReversedAmount);
        Assert.Equal(proofSettled ? "{\"synthetic\":true}" : null, usage.SafeMetadataJson);

        var providerAttempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == jobId).ToListAsync());
        Assert.Equal(proofSettled ? GenerationProviderAttemptStatus.Failed : GenerationProviderAttemptStatus.SpendPending, providerAttempt.Status);
        Assert.Equal(GenerationJobErrorCodes.MovieSoundOutputInvalid, providerAttempt.FailureCode);
        Assert.Equal(0.05m, usage.EstimatedProviderCostUsd);
        Assert.Equal(0.05m, providerAttempt.EstimatedProviderCostUsd);
        Assert.Equal(proofSettled ? receiptCost : null, providerAttempt.ActualProviderCostUsd);
        Assert.Equal(proofSettled, providerAttempt.ActualProviderCostKnown);
        Assert.Equal(proofSettled, providerAttempt.ProviderSpendReceiptVerified);
        if (proofSettled)
        {
            Assert.Equal("synthetic-provider-account", providerAttempt.ProviderAccountKey);
            Assert.NotNull(providerAttempt.ProviderSpendReceiptId);
            Assert.Equal(64, providerAttempt.ProviderSpendReceiptDigest?.Length);
            Assert.Equal("USD", providerAttempt.ProviderSpendReceiptCurrency);
            Assert.Equal(ProviderSpendReceiptSource.AuthenticatedProviderResponse.ToString(), providerAttempt.ProviderSpendReceiptSource);
            Assert.Null(providerAttempt.ProviderExecutionId);
        }
    }

    [Fact]
    public async Task Disabled_movie_sound_provider_is_marked_not_dispatched_without_a_spend_hold()
    {
        using var factory = new MovieSoundFailureSettlementFactory(
            "USD", 0.037m, 0.05m, UsageCostBasis.Actual, "authenticated", enabled: false);
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var (jobId, _) = await CreateRejectedMovieSoundJobAsync(client, auth.PersonalWorkspace.Id);

        var terminal = await WaitForTerminalAsync(client, jobId);

        Assert.Equal("Failed", terminal.Status);
        Assert.Equal(GenerationJobErrorCodes.MovieSoundProviderUnavailable, terminal.ErrorCode);
        Assert.Equal(0, factory.Provider.CallCount);
        Assert.Equal(0, factory.ReceiptVerifier!.CallCount);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var attempt = Assert.Single(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == jobId).ToListAsync());
        Assert.Equal(GenerationProviderAttemptStatus.NotDispatched, attempt.Status);
        Assert.False(attempt.ProviderSpendReceiptVerified);
        Assert.Null(attempt.ActualProviderCostUsd);
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == jobId);
        Assert.Equal(UsageTransactionStatus.Failed, usage.Status);
        Assert.False(usage.ProviderCostKnown);
        Assert.False(usage.IsBillable);
        Assert.Equal(0m, usage.ChargedAmount);
    }

    [Fact]
    public async Task Retry_without_authenticated_readback_remains_blocked_and_does_not_dispatch_again()
    {
        using var factory = new MovieSoundFailureSettlementFactory("USD", 0.037m, 0.05m, UsageCostBasis.Actual, "missing");
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var (jobId, _) = await CreateRejectedMovieSoundJobAsync(client, auth.PersonalWorkspace.Id);
        var terminal = await WaitForTerminalAsync(client, jobId);
        Assert.Equal(GenerationJobErrorCodes.MovieSoundOutputInvalid, terminal.ErrorCode);
        Assert.Equal(1, factory.Provider.CallCount);
        Assert.Equal(1, factory.ReceiptVerifier!.CallCount);

        using var retryResponse = await PostRetryAsync(client, jobId, $"retry-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, retryResponse.StatusCode);
        using var error = JsonDocument.Parse(await retryResponse.Content.ReadAsStringAsync());
        Assert.Equal(GenerationJobErrorCodes.ProviderSpendReceiptRequired,
            error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(1, factory.Provider.CallCount);
        Assert.Equal(2, factory.ReceiptVerifier!.CallCount);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var held = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == jobId);
        Assert.Equal(UsageTransactionStatus.Pending, held.Status);
        Assert.False(held.ProviderCostKnown);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending,
            (await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == jobId)).Status);
    }

    [Fact]
    public async Task Authenticated_late_readback_settles_prior_cost_before_retry_and_is_idempotent()
    {
        using var factory = new MovieSoundFailureSettlementFactory("USD", 0.037m, 0.05m, UsageCostBasis.Actual, "missing");
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var (sourceJobId, trackId) = await CreateRejectedMovieSoundJobAsync(client, auth.PersonalWorkspace.Id);
        Assert.Equal(GenerationJobErrorCodes.MovieSoundOutputInvalid,
            (await WaitForTerminalAsync(client, sourceJobId)).ErrorCode);
        Assert.Equal(1, factory.Provider.CallCount);

        using var seedScope = factory.Services.CreateScope();
        var seedDb = seedScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var sourceAttemptId = await seedDb.GenerationProviderAttempts.AsNoTracking()
            .Where(item => item.GenerationJobId == sourceJobId)
            .Select(item => item.Id)
            .SingleAsync();
        // Test-only simulation of an upstream ID captured from the synthetic dispatch. Production
        // provider adapters do not currently assign this field on GenerationProviderAttempt.
        var syntheticExecutionId = $"synthetic-provider-execution:{sourceAttemptId:N}";
        await seedDb.GenerationProviderAttempts
            .Where(item => item.Id == sourceAttemptId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ProviderExecutionId, syntheticExecutionId));

        factory.ReceiptVerifier!.Mode = "authenticated-readback";
        var retryKey = $"retry-{Guid.NewGuid():N}";
        using var retryResponse = await PostRetryAsync(client, sourceJobId, retryKey);
        Assert.True(retryResponse.StatusCode == HttpStatusCode.Accepted,
            $"Retry returned {(int)retryResponse.StatusCode}: {await retryResponse.Content.ReadAsStringAsync()}");
        using var retryBody = JsonDocument.Parse(await retryResponse.Content.ReadAsStringAsync());
        var retryJobId = retryBody.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(GenerationJobErrorCodes.MovieSoundOutputInvalid,
            (await WaitForTerminalAsync(client, retryJobId)).ErrorCode);

        var nextRetryKey = $"retry-{Guid.NewGuid():N}";
        using var nextRetryResponse = await PostRetryAsync(client, retryJobId, nextRetryKey);
        Assert.Equal(HttpStatusCode.Accepted, nextRetryResponse.StatusCode);
        using var nextRetryBody = JsonDocument.Parse(await nextRetryResponse.Content.ReadAsStringAsync());
        var nextRetryJobId = nextRetryBody.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(GenerationJobErrorCodes.MovieSoundOutputInvalid,
            (await WaitForTerminalAsync(client, nextRetryJobId)).ErrorCode);

        using var replayResponse = await PostRetryAsync(client, sourceJobId, retryKey);
        Assert.Equal(HttpStatusCode.Accepted, replayResponse.StatusCode);
        using var replayBody = JsonDocument.Parse(await replayResponse.Content.ReadAsStringAsync());
        Assert.Equal(retryJobId, replayBody.RootElement.GetProperty("id").GetGuid());
        Assert.Equal(3, factory.Provider.CallCount);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var sourceUsage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == sourceJobId);
        Assert.Equal(UsageTransactionStatus.Failed, sourceUsage.Status);
        Assert.Equal(0.037m, sourceUsage.ProviderCostUsd);
        Assert.True(sourceUsage.ProviderCostKnown);
        Assert.False(sourceUsage.IsBillable);
        Assert.Equal(0m, sourceUsage.ChargedAmount);
        var sourceAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == sourceJobId);
        Assert.Equal(syntheticExecutionId, sourceAttempt.ProviderExecutionId);
        Assert.Equal(ProviderSpendReceiptSource.AuthenticatedReadback.ToString(), sourceAttempt.ProviderSpendReceiptSource);
        var track = await db.MovieSoundTracks.AsNoTracking().SingleAsync(item => item.Id == trackId);
        Assert.Equal(nextRetryJobId, track.GenerationJobId);
        Assert.True(sourceAttempt.ProviderSpendReceiptVerified);
        Assert.Equal(GenerationProviderAttemptStatus.Failed, sourceAttempt.Status);
        Assert.Equal(3, factory.Provider.CallCount);
        Assert.Equal(3, await db.GenerationProviderAttempts.CountAsync(item => item.GenerationJobId == sourceJobId || item.GenerationJobId == retryJobId || item.GenerationJobId == nextRetryJobId));
        Assert.All(await db.GenerationProviderAttempts.AsNoTracking()
                .Where(item => item.GenerationJobId == sourceJobId || item.GenerationJobId == retryJobId || item.GenerationJobId == nextRetryJobId)
                .ToListAsync(), attempt => Assert.True(attempt.ProviderSpendReceiptVerified));
    }

    [Fact]
    public async Task Reused_provider_receipt_id_cannot_settle_a_different_retry_attempt()
    {
        using var factory = new MovieSoundFailureSettlementFactory("USD", 0.037m, 0.05m, UsageCostBasis.Actual, "missing");
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client);
        var (sourceJobId, trackId) = await CreateRejectedMovieSoundJobAsync(client, auth.PersonalWorkspace.Id);
        Assert.Equal(GenerationJobErrorCodes.MovieSoundOutputInvalid,
            (await WaitForTerminalAsync(client, sourceJobId)).ErrorCode);

        factory.ReceiptVerifier!.Mode = "reused-receipt-id";
        var retryKey = $"retry-{Guid.NewGuid():N}";
        using var retryResponse = await PostRetryAsync(client, sourceJobId, retryKey);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);
        using var retryBody = JsonDocument.Parse(await retryResponse.Content.ReadAsStringAsync());
        var retryJobId = retryBody.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(GenerationJobErrorCodes.MovieSoundOutputInvalid,
            (await WaitForTerminalAsync(client, retryJobId)).ErrorCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var sourceAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == sourceJobId);
        var retryAttempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == retryJobId);
        Assert.True(sourceAttempt.ProviderSpendReceiptVerified);
        Assert.Equal("synthetic-reused-receipt", sourceAttempt.ProviderSpendReceiptId);
        Assert.Equal(GenerationProviderAttemptStatus.Failed, sourceAttempt.Status);
        Assert.False(retryAttempt.ProviderSpendReceiptVerified);
        Assert.Null(retryAttempt.ProviderSpendReceiptId);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, retryAttempt.Status);
        Assert.Equal(2, factory.Provider.CallCount);

        var track = await db.MovieSoundTracks.AsNoTracking().SingleAsync(item => item.Id == trackId);
        Assert.Equal(retryJobId, track.GenerationJobId);
        var sourceUsage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == sourceJobId);
        var retryUsage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == retryJobId);
        Assert.Equal(UsageTransactionStatus.Failed, sourceUsage.Status);
        Assert.Equal(0.037m, sourceUsage.ProviderCostUsd);
        Assert.Equal(UsageTransactionStatus.Pending, retryUsage.Status);
        Assert.False(retryUsage.ProviderCostKnown);
        Assert.Equal(1, await db.GenerationProviderAttempts.AsNoTracking()
            .CountAsync(item => item.ProviderSpendReceiptId == "synthetic-reused-receipt"));
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        var response = await PostAsync(client, "/api/auth/register", new
        {
            displayName = "Sound settlement test",
            email = $"sound-settlement-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        return response.Deserialize<AuthResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static async Task<(Guid JobId, Guid TrackId)> CreateRejectedMovieSoundJobAsync(HttpClient client, Guid workspaceId)
    {
        var project = await PostAsync(client, "/api/movie-studio/projects", new
        {
            workspaceId,
            mode = MovieProjectModes.Full,
            title = "Synthetic usage settlement",
            description = "Integration coverage for a rejected provider result.",
            durationSeconds = 12,
            aspectRatio = "16:9",
            style = "cinematic",
            language = "en",
        });
        var projectId = project.GetProperty("project").GetProperty("id").GetGuid();
        var scene = await PostAsync(client, $"/api/movie-studio/projects/{projectId}/scenes", new
        {
            title = "Quiet room",
            summary = "A test scene for a synthetic sound cue.",
            durationSeconds = 12,
        });
        var sceneId = scene.GetProperty("id").GetGuid();
        var track = await PostAsync(client, $"/api/movie-sound/scenes/{sceneId}/tracks", new
        {
            kind = MovieSoundKinds.SoundEffect,
            layer = MovieSoundLayers.Foreground,
            name = "Synthetic rejected cue",
            description = "A short synthetic cue used only for accounting regression coverage.",
            startMilliseconds = 0,
            endMilliseconds = 750,
            generate = true,
        });
        return (track.GetProperty("generationJobId").GetGuid(), track.GetProperty("id").GetGuid());
    }

    private static async Task<HttpResponseMessage> PostRetryAsync(HttpClient client, Guid jobId, string idempotencyKey)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/generation/jobs/{jobId}/retry");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Content = JsonContent.Create(payload);
        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<GenerationJobDto> WaitForTerminalAsync(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var job = await client.GetFromJsonAsync<GenerationJobDto>($"/api/generation/jobs/{jobId}");
            Assert.NotNull(job);
            if (job.Status is "Succeeded" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Generation job {jobId} did not reach a terminal state.");
    }
}

public sealed class MovieSoundFailureSettlementFactory(string currency, decimal reportedCost, decimal estimatedCost, string basis, string receiptMode, bool enabled = true) : GenerationJobsApiFactory
{
    public BillableInvalidDurationMovieSoundProvider Provider { get; } = new(reportedCost, estimatedCost, basis);
    public string ReceiptMode { get; } = receiptMode;
    public SyntheticMovieSoundSpendReceiptVerifier? ReceiptVerifier { get; } = receiptMode == "unconfigured"
        ? null
        : new SyntheticMovieSoundSpendReceiptVerifier("synthetic-settlement-provider", receiptMode);
    private readonly string? postgresConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
    private readonly string postgresSchema = $"movie_sound_settlement_{Guid.NewGuid():N}";
    private bool postgresSchemaCreated;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Database:ApplyMigrations", "false");
        builder.UseSetting("MovieSoundGeneration:Enabled", enabled ? "true" : "false");
        builder.UseSetting("MovieSoundGeneration:ProviderKey", Provider.Key);
        builder.UseSetting("MovieSoundGeneration:Model", "synthetic-settlement-model");
        builder.UseSetting("MovieSoundGeneration:Currency", currency);
        builder.UseSetting("MovieSoundGeneration:MaxDurationMilliseconds", "750");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMovieSoundProvider>();
            services.AddSingleton<IMovieSoundProvider>(Provider);
            if (ReceiptMode != "unconfigured")
            {
                services.AddSingleton<IProviderAccountScopeResolver, SyntheticProviderAccountScopeResolver>();
                services.AddSingleton<IProviderSpendReceiptVerifier>(ReceiptVerifier!);
            }
            services.RemoveAll<IGenerationJobQueue>();
            services.AddScoped<IGenerationJobQueue>(provider => new SyntheticMovieSoundReservationQueue(
                provider.GetRequiredService<TaslimDbContext>(), enabled ? 0.05m : null));
            if (string.IsNullOrWhiteSpace(postgresConnectionString)) return;

            using (var connection = new NpgsqlConnection(postgresConnectionString))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = $"CREATE SCHEMA \"{postgresSchema}\"";
                command.ExecuteNonQuery();
                postgresSchemaCreated = true;
            }

            var scopedConnectionString = new NpgsqlConnectionStringBuilder(postgresConnectionString)
            {
                SearchPath = postgresSchema,
                Pooling = false,
            }.ConnectionString;
            // WebApplicationFactory.Services starts the host (and hosted workers), so the
            // schema must have its complete test-only model before the provider is resolved.
            var isolatedOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString)
                .Options;
            using (var isolatedDb = new TaslimDbContext(isolatedOptions))
                isolatedDb.Database.ExecuteSqlRaw(isolatedDb.Database.GenerateCreateScript());
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddDbContext<TaslimDbContext>(options => options.UseNpgsql(scopedConnectionString));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing || !postgresSchemaCreated || string.IsNullOrWhiteSpace(postgresConnectionString)) return;
        using var connection = new NpgsqlConnection(postgresConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{postgresSchema}\" CASCADE";
        command.ExecuteNonQuery();
        postgresSchemaCreated = false;
    }
}

public sealed class SyntheticMovieSoundReservationQueue(TaslimDbContext db, decimal? reservedCostUsd) : IGenerationJobQueue
{
    public async Task EnqueueAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (reservedCostUsd.HasValue)
        {
            var job = await db.GenerationJobs.SingleAsync(item => item.Id == jobId, cancellationToken);
            if (string.Equals(job.JobType, GenerationJobTypes.MovieSoundGenerate, StringComparison.OrdinalIgnoreCase))
            {
                var reservation = await db.UsageTransactions.SingleAsync(item => item.GenerationJobId == jobId, cancellationToken);
                var estimateJson = JsonSerializer.Serialize(new
                {
                    source = "synthetic-test-reservation",
                    amountUsd = reservedCostUsd.Value,
                    currency = UsageCurrencies.Usd,
                });
                job.EstimatedProviderCostUsd = reservedCostUsd.Value;
                job.EstimatedProviderCostKnown = true;
                job.CostEstimateJson = estimateJson;
                reservation.EstimatedProviderCostUsd = reservedCostUsd.Value;
                reservation.CostEstimateJson = estimateJson;
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        await new DatabaseGenerationJobQueue(db).EnqueueAsync(jobId, cancellationToken);
    }
}

public sealed class BillableInvalidDurationMovieSoundProvider(decimal reportedCost, decimal estimatedCost, string basis) : IMovieSoundProvider
{
    private int calls;

    public string Key => "synthetic-settlement-provider";
    public int CallCount => Volatile.Read(ref calls);

    public Task<MovieSoundProviderResult> GenerateAsync(MovieSoundGenerationInput request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls);
        var content = new byte[44];
        "RIFF"u8.CopyTo(content);
        "WAVE"u8.CopyTo(content.AsSpan(8));
        return Task.FromResult(new MovieSoundProviderResult(
            content,
            "audio/wav",
            "wav",
            request.DurationMilliseconds + 1,
            new MovieSoundProviderUsage(23, estimatedCost, reportedCost, "completed", basis, "{\"synthetic\":true}")));
    }
}

public sealed class SyntheticProviderAccountScopeResolver : IProviderAccountScopeResolver
{
    public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) =>
        providerKey == "synthetic-settlement-provider" ? "synthetic-provider-account" : null;
}

public sealed class SyntheticMovieSoundSpendReceiptVerifier(string providerKey, string mode) : IProviderSpendReceiptVerifier
{
    private int calls;
    public string Mode { get; set; } = mode;
    public int CallCount => Volatile.Read(ref calls);

    public bool CanVerify(string requestedProviderKey) => string.Equals(providerKey, requestedProviderKey, StringComparison.Ordinal);

    public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
        ProviderSpendReceiptVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls);
        if (Mode == "timeout") throw new TimeoutException("Synthetic provider readback timed out.");
        if (Mode == "missing") return Task.FromResult<VerifiedProviderSpendReceipt?>(null);

        var receipt = new VerifiedProviderSpendReceipt(
            request.GenerationJobId,
            request.ProviderAttemptId,
            request.JobConcurrencyToken,
            request.ProviderKey,
            request.ProviderAccountKey ?? "",
            request.ProviderExecutionId,
            Mode == "reused-receipt-id" ? "synthetic-reused-receipt" : $"synthetic-receipt:{request.ProviderAttemptId:N}",
            UsageCurrencies.Usd,
            ProviderSpendReceiptKind.FinalCost,
            0.037m,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"synthetic-provider-receipt|{request.GenerationJobId:N}|{request.ProviderAttemptId:N}|{request.JobConcurrencyToken:N}|0.037|USD"))),
            Mode == "authenticated-readback" && !string.IsNullOrWhiteSpace(request.ProviderExecutionId)
                ? ProviderSpendReceiptSource.AuthenticatedReadback
                : ProviderSpendReceiptSource.AuthenticatedProviderResponse);

        receipt = Mode switch
        {
            "authenticated-no-spend" => receipt with { Kind = ProviderSpendReceiptKind.ExplicitNoSpend, FinalCostUsd = 0m },
            "foreign-job" => receipt with { GenerationJobId = Guid.NewGuid() },
            "foreign-attempt" => receipt with { ProviderAttemptId = Guid.NewGuid() },
            "foreign-token" => receipt with { JobConcurrencyToken = Guid.NewGuid() },
            "foreign-provider" => receipt with { ProviderKey = "other-provider" },
            "foreign-account" => receipt with { ProviderAccountKey = "other-account" },
            "foreign-execution" => receipt with { ProviderExecutionId = "foreign-execution" },
            "wrong-currency" => receipt with { Currency = "EUR" },
            "negative-cost" => receipt with { FinalCostUsd = -0.037m },
            "bad-kind" => receipt with { Kind = ProviderSpendReceiptKind.ExplicitNoSpend },
            "bad-receipt-id" => receipt with { ReceiptId = "" },
            "bad-digest" => receipt with { EvidenceDigest = "not-a-sha256" },
            _ => receipt,
        };
        return Task.FromResult<VerifiedProviderSpendReceipt?>(receipt);
    }
}
