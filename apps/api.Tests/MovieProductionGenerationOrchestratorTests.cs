using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Movies;
using Taslim.Api.Domain;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieProductionGenerationOrchestratorTests
{
    [Fact]
    public void State_machine_allows_only_the_canonical_happy_path()
    {
        var path = new[]
        {
            MovieProductionOrchestrationState.Requested,
            MovieProductionOrchestrationState.Validated,
            MovieProductionOrchestrationState.Queued,
            MovieProductionOrchestrationState.Running,
            MovieProductionOrchestrationState.QualityControlPending,
            MovieProductionOrchestrationState.Succeeded,
        };

        for (var index = 1; index < path.Length; index++)
            Assert.True(MovieProductionOrchestrationStateMachine.CanTransition(path[index - 1], path[index]));

        Assert.False(MovieProductionOrchestrationStateMachine.CanTransition(
            MovieProductionOrchestrationState.Succeeded,
            MovieProductionOrchestrationState.Queued));
        Assert.False(MovieProductionOrchestrationStateMachine.CanTransition(
            MovieProductionOrchestrationState.Failed,
            MovieProductionOrchestrationState.Running));
    }

    [Fact]
    public void Cancellation_is_terminal_and_does_not_reopen_execution()
    {
        Assert.True(MovieProductionOrchestrationStateMachine.CanTransition(
            MovieProductionOrchestrationState.Running,
            MovieProductionOrchestrationState.CancellationRequested));
        Assert.True(MovieProductionOrchestrationStateMachine.CanTransition(
            MovieProductionOrchestrationState.CancellationRequested,
            MovieProductionOrchestrationState.Cancelled));
        Assert.False(MovieProductionOrchestrationStateMachine.CanTransition(
            MovieProductionOrchestrationState.Cancelled,
            MovieProductionOrchestrationState.Running));
    }

    [Theory]
    [InlineData(GenerationJobStatus.Pending, MovieProductionOrchestrationState.Requested)]
    [InlineData(GenerationJobStatus.Queued, MovieProductionOrchestrationState.Queued)]
    [InlineData(GenerationJobStatus.Running, MovieProductionOrchestrationState.Running)]
    [InlineData(GenerationJobStatus.Succeeded, MovieProductionOrchestrationState.Succeeded)]
    [InlineData(GenerationJobStatus.Failed, MovieProductionOrchestrationState.Failed)]
    [InlineData(GenerationJobStatus.Cancelled, MovieProductionOrchestrationState.Cancelled)]
    public void State_is_derived_from_the_canonical_generation_job_status(
        GenerationJobStatus status,
        MovieProductionOrchestrationState expected)
    {
        Assert.Equal(expected, MovieProductionOrchestrationStateMachine.From(status));
    }

    [Fact]
    public void Approved_production_replay_key_requires_nonempty_value_and_is_trimmed_and_bounded_before_speculative_writes()
    {
        foreach (var value in new string?[] { null, "", " \t " })
        {
            var missing = Assert.Throws<MovieProductionValidationException>(() =>
                MovieProductionGenerationOrchestrator.NormalizeIdempotencyKey(value));
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", missing.Code);
        }

        var accepted = new string('x', 80);
        Assert.Equal(accepted,
            MovieProductionGenerationOrchestrator.NormalizeIdempotencyKey($"  {accepted}  "));

        var error = Assert.Throws<MovieProductionValidationException>(() =>
            MovieProductionGenerationOrchestrator.NormalizeIdempotencyKey(new string('x', 81)));
        Assert.Equal("IDEMPOTENCY_KEY_INVALID", error.Code);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    public void Approved_production_admission_accepts_only_declared_single_clip_boundaries(int durationSeconds)
    {
        var calls = new FakeProviderCallLog();
        var provider = new FakeMovieVideoProvider(new FakeProviderScenarioCatalog(), calls)
        {
            SceneClipDurationRange = new MovieClipDurationRange(2, 10),
        };

        MovieProductionGenerationOrchestrator.ValidateProductionClipAdmission(
            provider, durationSeconds, "720p", "720p", DirectorQualityLevels.Standard,
            "native", "16:9");
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(11)]
    [InlineData(60)]
    public void Approved_production_admission_rejects_out_of_range_clip_without_provider_submission(int durationSeconds)
    {
        var calls = new FakeProviderCallLog();
        var provider = new FakeMovieVideoProvider(new FakeProviderScenarioCatalog(), calls)
        {
            SceneClipDurationRange = new MovieClipDurationRange(2, 10),
        };

        var error = Assert.Throws<MovieProductionValidationException>(() =>
            MovieProductionGenerationOrchestrator.ValidateProductionClipAdmission(
                provider, durationSeconds, "720p", "720p", DirectorQualityLevels.Standard,
                "native", "16:9"));

        Assert.Equal("MOVIE_CLIP_DURATION_UNSUPPORTED", error.Code);
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public void Approved_production_admission_rejects_unavailable_provider()
    {
        var scenarios = new FakeProviderScenarioCatalog();
        scenarios[FakeProviderKind.Movie] = FakeProviderScenario.AllProvidersUnavailable;
        var calls = new FakeProviderCallLog();
        var provider = new FakeMovieVideoProvider(scenarios, calls);

        var error = Assert.Throws<MovieProductionValidationException>(() =>
            MovieProductionGenerationOrchestrator.ValidateProductionClipAdmission(
                provider, 5, "720p", "720p", DirectorQualityLevels.Standard, "native", "16:9"));

        Assert.Equal("MOVIE_PROVIDER_UNAVAILABLE", error.Code);
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public void Approved_production_admission_rejects_unpriced_or_unsupported_execution_intent()
    {
        var calls = new FakeProviderCallLog();
        var provider = new FakeMovieVideoProvider(new FakeProviderScenarioCatalog(), calls)
        {
            SceneClipDurationRange = new MovieClipDurationRange(2, 10),
            SceneClipCostIntentSupported = false,
        };

        var error = Assert.Throws<MovieProductionValidationException>(() =>
            MovieProductionGenerationOrchestrator.ValidateProductionClipAdmission(
                provider, 5, "1080p", "1080p", DirectorQualityLevels.Cinematic,
                "upscale", "16:9"));

        Assert.Equal("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED", error.Code);
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public void Approved_production_admission_rejects_adapters_with_no_declared_duration_contract()
    {
        var calls = new FakeProviderCallLog();
        var provider = new FakeMovieVideoProvider(new FakeProviderScenarioCatalog(), calls)
        {
            SceneClipDurationRange = null,
        };

        var error = Assert.Throws<MovieProductionValidationException>(() =>
            MovieProductionGenerationOrchestrator.ValidateProductionClipAdmission(
                provider, 5, "720p", "720p", DirectorQualityLevels.Standard,
                "native", "16:9"));

        Assert.Equal("MOVIE_CLIP_DURATION_UNSUPPORTED", error.Code);
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public void Read_only_production_admission_matches_queue_for_every_declared_provider_gate()
    {
        // This pure decision is intended for read-only preflight and is also
        // consumed by the queue's throwing validator. Neither path invokes a
        // paid provider; preflight must never promise an unsupported clip.
        var scenarios = new FakeProviderScenarioCatalog();
        var calls = new FakeProviderCallLog();
        var provider = new FakeMovieVideoProvider(scenarios, calls)
        {
            SceneClipDurationRange = new MovieClipDurationRange(2, 10),
        };

        MovieProductionValidationException? Preview(int seconds = 5) =>
            MovieProductionGenerationOrchestrator.EvaluateProductionClipAdmission(
                provider, seconds, "720p", "720p", DirectorQualityLevels.Standard,
                "native", "16:9");

        void AssertSameRejection(string expectedCode, int seconds = 5)
        {
            var decision = Assert.IsType<MovieProductionValidationException>(Preview(seconds));
            Assert.Equal(expectedCode, decision.Code);
            var queueError = Assert.Throws<MovieProductionValidationException>(() =>
                MovieProductionGenerationOrchestrator.ValidateProductionClipAdmission(
                    provider, seconds, "720p", "720p", DirectorQualityLevels.Standard,
                    "native", "16:9"));
            Assert.Equal(decision.Code, queueError.Code);
            Assert.Equal(decision.Message, queueError.Message);
        }

        Assert.Null(Preview(2));
        Assert.Null(Preview(10));
        MovieProductionGenerationOrchestrator.ValidateProductionClipAdmission(
            provider, 5, "720p", "720p", DirectorQualityLevels.Standard,
            "native", "16:9");

        AssertSameRejection("MOVIE_CLIP_DURATION_UNSUPPORTED", 1);
        AssertSameRejection("MOVIE_CLIP_DURATION_UNSUPPORTED", 11);
        provider.SceneClipCostIntentSupported = false;
        AssertSameRejection("MOVIE_CLIP_EXECUTION_INTENT_UNSUPPORTED");
        provider.SceneClipCostIntentSupported = true;
        provider.SceneClipDurationRange = null;
        AssertSameRejection("MOVIE_CLIP_DURATION_UNSUPPORTED");
        scenarios[FakeProviderKind.Movie] = FakeProviderScenario.AllProvidersUnavailable;
        AssertSameRejection("MOVIE_PROVIDER_UNAVAILABLE");
        Assert.Equal(0, calls.Calls(FakeProviderKind.Movie));
    }

    [Fact]
    public void Production_request_has_no_provider_or_model_fields()
    {
        var request = new MovieProductionGenerationRequest(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Take A",
            "Shot render",
            MovieResolutionTiers.P1080,
            DirectorQualityLevels.Cinematic,
            false,
            "production-001");

        var json = JsonSerializer.Serialize(request);
        Assert.DoesNotContain("provider", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("model", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("prompt", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Single_clip_resolver_preserves_the_renderable_boundary_and_uses_a_short_project_fallback()
    {
        Assert.Equal(MovieDurationBudgetPolicy.MaxShotDurationSeconds,
            MovieProductionGenerationOrchestrator.ResolveSingleClipDuration(
                MovieDurationBudgetPolicy.MaxShotDurationSeconds, null, MovieDurationBudgetPolicy.MaxMovieDurationSeconds));
        Assert.Equal(60, MovieProductionGenerationOrchestrator.ResolveSingleClipDuration(
            null, null, MovieDurationBudgetPolicy.MaxMovieDurationSeconds));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3_601)]
    [InlineData(7_200)]
    public void Single_clip_resolver_rejects_invalid_or_whole_film_durations_without_truncating(int requestedDurationSeconds)
    {
        var exception = Assert.Throws<MovieProductionValidationException>(() =>
            MovieProductionGenerationOrchestrator.ResolveSingleClipDuration(
                requestedDurationSeconds, null, MovieDurationBudgetPolicy.MaxMovieDurationSeconds));

        Assert.Equal(MovieDurationBudgetPolicy.SingleClipDurationUnsupportedCode, exception.Code);
        Assert.Contains("one production clip", exception.Message, StringComparison.Ordinal);
        Assert.Contains("shorter shots", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Canonical_job_ownership_is_bound_to_the_persisted_clip_target()
    {
        var canonicalClipId = Guid.NewGuid();
        var job = new GenerationJob
        {
            InputJson = JsonSerializer.Serialize(new { MovieClipId = canonicalClipId }),
        };

        Assert.True(MovieProductionGenerationOrchestrator.JobTargetsClip(job, canonicalClipId));
        Assert.False(MovieProductionGenerationOrchestrator.JobTargetsClip(job, Guid.NewGuid()));
        Assert.False(MovieProductionGenerationOrchestrator.JobTargetsClip(new GenerationJob { InputJson = "not-json" }, canonicalClipId));
    }

    [Fact]
    public async Task Duplicate_version_number_retries_with_the_next_database_owned_number()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = OFF";
        await pragma.ExecuteNonQueryAsync();

        var options = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var shotId = Guid.NewGuid();
        db.MovieProductionVersions.Add(new MovieProductionVersion
        {
            Id = Guid.NewGuid(),
            MovieShotId = shotId,
            VersionNumber = 1,
            CreatedByUserId = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var candidate = new MovieProductionVersion
        {
            Id = Guid.NewGuid(),
            MovieShotId = shotId,
            VersionNumber = 1,
            CreatedByUserId = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.MovieProductionVersions.Add(candidate);

        await MovieProductionGenerationOrchestrator.PersistProductionVersionWithRetryAsync(db, candidate, CancellationToken.None);

        Assert.Equal(2, candidate.VersionNumber);
        Assert.Equal(new[] { 1, 2 }, await db.MovieProductionVersions
            .AsNoTracking()
            .Where(item => item.MovieShotId == shotId)
            .OrderBy(item => item.VersionNumber)
            .Select(item => item.VersionNumber)
            .ToArrayAsync());
    }
}
