using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieVideoExecutionTests
{
    [Fact]
    public void Profile_only_video_provider_fails_closed_for_duration_aware_admission()
    {
        IMovieVideoProvider provider = new LegacyProfileOnlyMovieVideoProvider();

        Assert.True(provider.SupportsSceneClipCostIntent("1080p", "1080p", "Standard", "native", "16:9"));
        Assert.False(provider.SupportsSceneClipCostIntent("1080p", "1080p", "Standard", "native", 24, "16:9"));
    }

    [Fact]
    public async Task Polling_timeout_cancels_remote_operation_and_marks_local_execution_timed_out()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new TaslimDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var workspace = new Workspace
        {
            Id = Guid.NewGuid(),
            Name = "Movie timeout test",
            Slug = $"movie-timeout-{Guid.NewGuid():N}",
            Type = WorkspaceType.Personal,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"movie-timeout-{Guid.NewGuid():N}@example.test",
            NormalizedUserName = $"MOVIE-TIMEOUT-{Guid.NewGuid():N}",
            Email = "movie-timeout@example.test",
            NormalizedEmail = "MOVIE-TIMEOUT@EXAMPLE.TEST",
            DisplayName = "Movie timeout",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var movie = new MovieProject
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            CreatedByUserId = user.Id,
            Title = "Timeout movie",
            Description = "A deterministic timeout fixture.",
            DurationSeconds = 5,
            CreatedAt = now,
            UpdatedAt = now,
            Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), MovieProjectId = Guid.Empty, UpdatedAt = now },
        };
        movie.Guide.MovieProjectId = movie.Id;
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            CreatedByUserId = user.Id,
            JobType = GenerationJobTypes.MovieClipGenerate,
            Status = GenerationJobStatus.Running,
            InputJson = "{}",
            ConcurrencyToken = Guid.NewGuid(),
            CreatedAt = now,
        };
        var clip = new MovieClip
        {
            Id = Guid.NewGuid(),
            MovieProjectId = movie.Id,
            GenerationJobId = job.Id,
            Status = MovieClipStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var input = new MovieGenerationInput(
            MovieStudioOperations.SceneClip,
            movie.Id,
            clip.Id,
            null,
            null,
            "A slow camera move.",
            5,
            "16:9",
            "cinematic",
            "en",
            null,
            null,
            null,
            null) with
        {
            // Preserve the explicit scene planning profile without quote-bound
            // provider/model identity while exercising timeout cleanup.
            SourceResolution = "720p",
            TargetResolution = "1080p",
            ProcessingPath = "native",
            QualityTier = "cinema",
        };
        job.InputJson = System.Text.Json.JsonSerializer.Serialize(input);

        db.AddRange(
            workspace,
            user,
            new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UserId = user.Id,
                Role = WorkspaceRole.Owner,
                JoinedAt = now,
            },
            movie,
            job,
            clip);
        await db.SaveChangesAsync();

        var provider = new TimeoutMovieVideoProvider();
        BindTestJobToProvider(job, provider);
        await db.SaveChangesAsync();
        var options = new MovieVideoOptions
        {
            Enabled = true,
            ProviderKey = provider.Key,
            MaxStatusPolls = 1,
            StatusPollIntervalSeconds = 1,
            MaxTransientRetries = 0,
        };
        var handler = new MovieVideoGenerationJobHandler(
            db,
            provider,
            new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options),
            NullLogger<MovieVideoGenerationJobHandler>.Instance);

        await Assert.ThrowsAsync<MovieVideoProviderTimeoutException>(() => handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.CancelCalls);
        Assert.NotNull(provider.SubmittedRequest);
        Assert.Equal("720p", provider.SubmittedRequest.SourceResolution);
        Assert.Equal("1080p", provider.SubmittedRequest.TargetResolution);
        Assert.Equal("cinema", provider.SubmittedRequest.QualityTier);
        Assert.Null(provider.SubmittedRequest.MasterResolution);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal("provider-job", execution.ProviderJobId);
        Assert.Equal(MovieVideoExecutionStatuses.TimedOut, execution.Status);
        Assert.Equal(GenerationJobErrorCodes.MovieProviderTimeout, execution.LastErrorCode);
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Stale_submission_cancels_remote_operation_before_rethrowing_ownership_loss()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new TaslimDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();
        var now = DateTime.UtcNow;
        var workspace = new Workspace
        {
            Id = Guid.NewGuid(),
            Name = "Movie stale submission test",
            Slug = $"movie-stale-submission-{Guid.NewGuid():N}",
            Type = WorkspaceType.Personal,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"movie-stale-submission-{Guid.NewGuid():N}@example.test",
            NormalizedUserName = $"MOVIE-STALE-SUBMISSION-{Guid.NewGuid():N}",
            Email = "movie-stale-submission@example.test",
            NormalizedEmail = "MOVIE-STALE-SUBMISSION@EXAMPLE.TEST",
            DisplayName = "Movie stale submission",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var movie = new MovieProject
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            CreatedByUserId = user.Id,
            Title = "Stale submission movie",
            Description = "A deterministic stale-worker fixture.",
            DurationSeconds = 5,
            CreatedAt = now,
            UpdatedAt = now,
            Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), MovieProjectId = Guid.Empty, UpdatedAt = now },
        };
        movie.Guide.MovieProjectId = movie.Id;
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            CreatedByUserId = user.Id,
            JobType = GenerationJobTypes.MovieClipGenerate,
            Status = GenerationJobStatus.Running,
            InputJson = "{}",
            ConcurrencyToken = Guid.NewGuid(),
            CreatedAt = now,
        };
        var clip = new MovieClip
        {
            Id = Guid.NewGuid(),
            MovieProjectId = movie.Id,
            GenerationJobId = job.Id,
            Status = MovieClipStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        };
        job.InputJson = System.Text.Json.JsonSerializer.Serialize(new MovieGenerationInput(
            MovieStudioOperations.SceneClip,
            movie.Id,
            clip.Id,
            null,
            null,
            "A slow camera move.",
            5,
            "16:9",
            "cinematic",
            "en",
            null,
            null,
            null,
            null));
        db.AddRange(
            workspace,
            user,
            new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UserId = user.Id,
                Role = WorkspaceRole.Owner,
                JoinedAt = now,
            },
            movie,
            job,
            clip);
        await db.SaveChangesAsync();

        var provider = new StaleSubmissionMovieVideoProvider(db, job.Id);
        BindTestJobToProvider(job, provider);
        await db.SaveChangesAsync();
        var options = new MovieVideoOptions
        {
            Enabled = true,
            ProviderKey = provider.Key,
            MaxTransientRetries = 0,
        };
        var handler = new MovieVideoGenerationJobHandler(
            db,
            provider,
            new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options),
            NullLogger<MovieVideoGenerationJobHandler>.Instance);

        await Assert.ThrowsAsync<MovieVideoStaleWorkerException>(() => handler.ExecuteAsync(job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.CancelCalls);
        Assert.Equal("provider-job", provider.CancelledProviderJobId);
        Assert.False(provider.CancelCancellationWasRequested);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Null(execution.ProviderJobId);
        Assert.Equal(MovieVideoExecutionStatuses.SubmissionInFlight, execution.Status);
        var persistedJob = await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == job.Id);
        Assert.Equal(GenerationJobStatus.Running, persistedJob.Status);
        Assert.NotEqual(job.ConcurrencyToken, persistedJob.ConcurrencyToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saving_other_work_preserves_the_confirmed_movie_provider_failure(bool reopenExecution)
    {
        var fixture = await CreateRunningMovieJobAsync("Movie provider status", "Preserve the recorded provider result.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var job = fixture.Job;
        var clipId = await db.MovieClips.Select(clip => clip.Id).SingleAsync();
        var store = new MovieVideoExecutionStore(db, Options.Create(new MovieVideoOptions()));
        var execution = await store.GetOrCreateAsync(job, clipId, "fixture-provider", CancellationToken.None);
        if (reopenExecution)
        {
            db.ChangeTracker.Clear();
            execution = await store.GetOrCreateAsync(job, clipId, "fixture-provider", CancellationToken.None);
        }

        await store.BeginSubmissionAttemptAsync(execution, job.ConcurrencyToken, CancellationToken.None);
        await store.PersistSubmittedAsync(execution, job.ConcurrencyToken, "offline-provider-job", CancellationToken.None);
        await store.MarkFailedAsync(job.Id, job.ConcurrencyToken, GenerationJobErrorCodes.MovieProviderUnavailable, CancellationToken.None);
        await db.SaveChangesAsync();

        var persisted = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal(MovieVideoExecutionStatuses.ProviderUnavailable, persisted.Status);
        Assert.Equal("offline-provider-job", persisted.ProviderJobId);
        Assert.Equal(1, persisted.AttemptCount);
    }

    [Fact]
    public async Task Ambiguous_billable_submission_is_not_retried_after_acceptance_response_is_lost()
    {
        var fixture = await CreateRunningMovieJobAsync("Movie ambiguous submission test", "A deterministic ambiguous-submit fixture.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var provider = new AmbiguousAcceptanceMovieVideoProvider();
        BindTestJobToProvider(fixture.Job, provider);
        await db.SaveChangesAsync();
        var options = new MovieVideoOptions
        {
            Enabled = true,
            ProviderKey = provider.Key,
            MaxTransientRetries = 3,
        };
        var handler = new MovieVideoGenerationJobHandler(
            db,
            provider,
            new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options),
            NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var first = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));
        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnavailable, first.Code);
        Assert.Equal(1, provider.SubmitCalls);

        var replay = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));
        Assert.Equal(GenerationJobErrorCodes.ProviderSpendReceiptRequired, replay.Code);
        Assert.Equal(1, provider.SubmitCalls);
        Assert.Equal(0, provider.PollCalls);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Null(execution.ProviderJobId);
        Assert.Equal(1, execution.AttemptCount);
    }

    [Fact]
    public async Task Provider_failure_after_submission_cancels_active_remote_operation()
    {
        var fixture = await CreateRunningMovieJobAsync("Movie provider failure test", "A deterministic provider-failure fixture.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var provider = new ProviderFailureMovieVideoProvider();
        BindTestJobToProvider(fixture.Job, provider);
        await db.SaveChangesAsync();
        var options = new MovieVideoOptions
        {
            Enabled = true,
            ProviderKey = provider.Key,
            MaxTransientRetries = 0,
        };
        var handler = new MovieVideoGenerationJobHandler(
            db,
            provider,
            new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options),
            NullLogger<MovieVideoGenerationJobHandler>.Instance);

        await Assert.ThrowsAsync<MovieVideoProviderException>(() => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.CancelCalls);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal("provider-job", execution.ProviderJobId);
        Assert.Equal(MovieVideoExecutionStatuses.ProviderUnavailable, execution.Status);
        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnavailable, execution.LastErrorCode);
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData("1080p", "720p", "Standard", "native", 5, false)]
    [InlineData("720p", "1080p", "Standard", "native", 5, false)]
    [InlineData("720p", "720p", "Studio", "native", 5, false)]
    [InlineData("720p", "720p", "Standard", "upscale", 5, false)]
    [InlineData("720p", "720p", "Standard", "native", 11, false)]
    [InlineData("720p", "720p", "Standard", "native", 5, true)]
    // Older selective-regeneration jobs omit the priced execution profile.
    // Missing metadata must never be treated as permission to submit paid work.
    [InlineData(null, null, null, null, 5, false)]
    [InlineData("720p", "720p", "Standard", null, 5, false)]
    [InlineData("720p", "720p", null, "native", 5, false)]
    public async Task Worker_rejects_unsupported_priced_scene_intent_before_provider_submission(
        string? sourceResolution, string? targetResolution, string? qualityTier, string? processingPath,
        int durationSeconds, bool upscalingRequested)
    {
        var fixture = await CreateRunningMovieJobAsync("Movie execution capability test", "No paid provider submission allowed.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SourceResolution = sourceResolution,
            TargetResolution = targetResolution,
            QualityTier = qualityTier,
            ProcessingPath = processingPath,
            DurationSeconds = durationSeconds,
            UpscalingRequested = upscalingRequested,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(GenerationJobStatus.Running, (await db.GenerationJobs.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_rejects_oversized_queued_scene_description_before_execution_or_submission()
    {
        // Even an older queued job must not create an execution record or
        // submit paid work when its description exceeds the adapter's entire
        // declared prompt budget. This fake provider makes no outbound calls.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie prompt-capacity contract", "Reject an oversized legacy description.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            Description = new string('x', 48),
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            UpscalingRequested = false,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider(promptLimit: 32);
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_rejects_queued_combined_creative_prompt_overflow_without_provider_execution()
    {
        // A legacy queued job may contain individually short creative sections
        // that cannot fit together in the selected adapter's prompt capacity.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie assembled-prompt bound", "Short description and longer creative direction.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            Description = "Short scene",
            Style = "cinematic",
            AdditionalInstructions = new string('x', 20),
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            UpscalingRequested = false,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider(promptLimit: 32);
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_rejects_queued_structured_prompt_overflow_before_execution_record()
    {
        // A legacy queued job may have a short description yet contain scene
        // and shot JSON that cannot fit the selected adapter's prompt budget.
        // No actual provider API is contacted by this test.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie structured prompt capacity", "Short direction with oversized scene JSON.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            Description = "Short shot",
            Style = null,
            AdditionalInstructions = null,
            ContinuityGuideJson = null,
            SceneJson = new string('S', 80),
            ShotJson = null,
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            UpscalingRequested = false,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider(promptLimit: 64);
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(GenerationJobStatus.Running, (await db.GenerationJobs.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_rejects_oversized_Manus_style_world_context_without_provider_submission()
    {
        // Only adapters that actually embed WorldContextJson in their prompt
        // should count it against the declared capacity. An older queued job
        // can contain this field even if the original admission missed it.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie world prompt capacity", "Small shot with a large world snapshot.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var original = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(original with
        {
            Description = "Small shot",
            Style = null,
            AdditionalInstructions = null,
            ContinuityGuideJson = null,
            SceneJson = null,
            ShotJson = null,
            WorldContextJson = new string('W', 96),
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            UpscalingRequested = false,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider(promptLimit: 64, includesWorldContext: true);
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_does_not_count_world_context_for_adapter_that_does_not_send_it()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie world context adapter contract", "The adapter does not send world context.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var original = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(original with
        {
            Description = "Small shot",
            Style = null,
            AdditionalInstructions = null,
            ContinuityGuideJson = null,
            SceneJson = null,
            ShotJson = null,
            WorldContextJson = new string('W', 96),
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            UpscalingRequested = false,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider(promptLimit: 64);
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        // The fake stops execution at SubmitAsync, and never makes an external
        // request. Reaching it proves the optional world field was not counted.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.SubmitCalls);
        Assert.Equal(new string('W', 96), provider.LastSubmittedRequest!.WorldContextJson);
    }

    [Theory]
    [InlineData("first-frame")]
    [InlineData("last-frame")]
    [InlineData("reference-images")]
    public async Task Worker_rejects_unimplemented_frame_reference_inputs_before_paid_submission(string inputKind)
    {
        // Current scene-clip adapters cannot faithfully submit separate
        // first/last frames or a multi-reference array. A legacy queued job
        // must fail before an execution record or irreversible provider call.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie frame reference admission", "Reject unmapped frame inputs.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            DurationSeconds = 5,
            FirstFrameImageUri = inputKind == "first-frame" ? "https://example.invalid/first.png" : null,
            LastFrameImageUri = inputKind == "last-frame" ? "https://example.invalid/last.png" : null,
            ReferenceImages = inputKind == "reference-images"
                ? [new MovieVideoReferenceImage("https://example.invalid/reference.png")]
                : null,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(GenerationJobStatus.Running, (await db.GenerationJobs.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_preserves_frame_reference_inputs_for_explicitly_capable_provider()
    {
        // This capturing provider opts in to a future verified capability.
        // No external API call is made; execution stops at the fake submit.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie reference-capable adapter", "Preserve both frame inputs and references.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            FirstFrameImageUri = "https://example.invalid/first.png",
            LastFrameImageUri = "https://example.invalid/last.png",
            ReferenceImages = [new MovieVideoReferenceImage("https://example.invalid/reference.png", "character")],
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider(supportsFrameReferences: true);
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.SubmitCalls);
        var submitted = Assert.IsType<MovieVideoGenerationRequest>(provider.LastSubmittedRequest);
        Assert.Equal("https://example.invalid/first.png", submitted.FirstFrameImageUri);
        Assert.Equal("https://example.invalid/last.png", submitted.LastFrameImageUri);
        var reference = Assert.Single(submitted.ReferenceImages!);
        Assert.Equal("https://example.invalid/reference.png", reference.Uri);
        Assert.Equal("character", reference.Role);
    }

    [Fact]
    public async Task Worker_preserves_supported_priced_intent_at_provider_boundary()
    {
        // The provider is a deterministic fake that records the request and throws.
        // No external provider call or paid generation occurs.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie provider intent contract", "Preserve the confirmed 720p output.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var original = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(original with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            UpscalingRequested = false,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.SubmitCalls);
        var submitted = Assert.IsType<MovieVideoGenerationRequest>(provider.LastSubmittedRequest);
        Assert.Equal("720p", submitted.SourceResolution);
        Assert.Equal("720p", submitted.TargetResolution);
        Assert.Equal(DirectorQualityLevels.Standard, submitted.QualityTier);
        Assert.Equal("native", submitted.ProcessingPath);
        Assert.Equal(5, submitted.DurationSeconds);
        Assert.Null(submitted.MasterResolution);
        Assert.False(submitted.UpscalingRequested);
    }

    [Fact]
    public async Task Worker_rejects_changed_pricing_model_before_provider_execution_or_submission()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie quoted model drift", "Do not submit under a model different from the quote.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var original = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(original with
        {
            SelectedProviderKey = "guarded-scene-test",
            SelectedProviderModelKey = "quoted-model",
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider { SceneClipPricingModelKey = "current-model" };
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed,
            await db.MovieClips.AsNoTracking().Select(item => item.Status).SingleAsync());
    }

    [Fact]
    public async Task Worker_accepts_unchanged_model_key_with_surrounding_whitespace()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie quoted model normalization", "Equivalent adapter model keys remain stable.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var original = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(original with
        {
            SelectedProviderKey = "guarded-scene-test",
            SelectedProviderModelKey = "quoted-model",
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider { SceneClipPricingModelKey = " quoted-model " };
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        _ = await Record.ExceptionAsync(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.SubmitCalls);
        Assert.NotNull(provider.LastSubmittedRequest);
        Assert.Single(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Worker_keeps_source_version_jobs_without_shot_take_on_their_existing_path()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie source version without shot take", "Preserve the production-render input path.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var provider = new GuardedSceneMovieVideoProvider(supportsReferencePackageCostIntent: true);
        var original = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(original with
        {
            SourceProductionVersionId = Guid.NewGuid(),
            ReferencePackageJson = "{\"schemaVersion\":1}",
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            UpscalingRequested = false,
            TakeNumber = null,
            TakeCount = null,
            SelectedProviderKey = provider.Key,
        });
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.SubmitCalls);
        Assert.Single(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Worker_repairs_exact_unlinked_shot_take_before_provider_submission()
    {
        // Simulate a process stopping after the generation job commits but
        // before the API persists the clip/take job links. The durable take
        // fingerprint must allow only this exact job to repair those links.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie shot link recovery", "Repair the canonical take before any provider submission.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var provider = new GuardedSceneMovieVideoProvider(supportsReferencePackageCostIntent: true);
        var now = DateTime.UtcNow;
        var movie = await db.MovieProjects.SingleAsync();
        var clip = await db.MovieClips.SingleAsync();
        var scene = new MovieScene
        {
            Id = Guid.NewGuid(),
            MovieProjectId = movie.Id,
            Sequence = 1,
            Title = "Link recovery scene",
            Summary = "Synthetic worker fixture.",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var shot = new MovieShot
        {
            Id = Guid.NewGuid(),
            MovieSceneId = scene.Id,
            Sequence = 1,
            Description = "A deterministic keyframe shot.",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AddRange(scene, shot);
        clip.MovieSceneId = scene.Id;
        clip.MovieShotId = shot.Id;
        clip.GenerationJobId = null;
        clip.DurationSeconds = 5;

        const string idempotencyKey = "worker-shot-link-recovery";
        var sourceProductionVersionId = Guid.NewGuid();
        var original = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.IdempotencyKey = idempotencyKey;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(original with
        {
            MovieSceneId = scene.Id,
            MovieShotId = shot.Id,
            SourceProductionVersionId = sourceProductionVersionId,
            ReferencePackageJson = "{\"schemaVersion\":1}",
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            TakeNumber = 1,
            TakeCount = 1,
            SelectedProviderKey = provider.Key,
        });
        var inputFingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(fixture.Job.InputJson)));
        var take = new MovieTake
        {
            Id = Guid.NewGuid(),
            MovieShotId = shot.Id,
            VersionNumber = 1,
            Label = "Take 1",
            Status = MovieTakeStatuses.Queued,
            QualityLevel = DirectorQualityLevels.Standard,
            MovieClipId = clip.Id,
            GenerationJobId = null,
            MetadataJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                execution = MovieShotExecutionOperations.ImageToVideo,
                sourceProductionVersionId,
                takeNumber = 1,
                takeCount = 1,
                idempotencyKey,
                queuedInputFingerprint = "mismatched-fingerprint",
            }),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MovieTakes.Add(take);
        await db.SaveChangesAsync();

        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var rejected = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));
        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, rejected.Code);
        Assert.False(rejected.IsTransient);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Null((await db.MovieClips.AsNoTracking().SingleAsync()).GenerationJobId);
        Assert.Null((await db.MovieTakes.AsNoTracking().SingleAsync()).GenerationJobId);

        take.MetadataJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            execution = MovieShotExecutionOperations.ImageToVideo,
            sourceProductionVersionId,
            takeNumber = 1,
            takeCount = 1,
            idempotencyKey,
            queuedInputFingerprint = inputFingerprint,
        });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(1, provider.SubmitCalls);
        Assert.Equal(fixture.Job.Id, (await db.MovieClips.AsNoTracking().SingleAsync()).GenerationJobId);
        var persistedTake = await db.MovieTakes.AsNoTracking().SingleAsync();
        Assert.Equal(fixture.Job.Id, persistedTake.GenerationJobId);
        Assert.Equal(MovieTakeStatuses.Failed, persistedTake.Status);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal(1, execution.AttemptCount);
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData("source-image")]
    [InlineData("reference-package")]
    public async Task Worker_rejects_unpriced_scene_reference_modes_before_execution_record_or_submission(string referenceMode)
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie reference price intent", "Extra image-to-video inputs are not covered by the scene-clip quote.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SourceImageUri = referenceMode == "source-image" ? "https://example.invalid/frame.png" : null,
            ReferencePackageJson = referenceMode == "reference-package" ? "{\"schemaVersion\":1}" : null,
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            UpscalingRequested = false,
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_rejects_unimplemented_scene_clip_mastering_before_provider_submission()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie mastering intent safety", "An older queued clip with a priced master output.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = "1080p",
        });
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var error = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, error.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_rejects_prompt_exceeding_capacity_only_after_provider_formatting()
    {
        // Provider-specific labels and separators consume prompt capacity too.
        // This synthetic adapter stops before any potentially billable call.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie prompt format safety", "A nearly full prompt.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            Description = new string('D', 45),
            Style = null,
            AdditionalInstructions = null,
            ContinuityGuideJson = null,
            CharacterContinuityJson = null,
            SceneJson = null,
            ShotJson = null,
            WorldContextJson = null,
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            MasterResolution = null,
            DurationSeconds = 5,
            UpscalingRequested = false,
        });
        await db.SaveChangesAsync();

        // Creative text alone fits (45 <= 48); four adapter format characters
        // make the actual prompt length 49 and must fail before execution.
        var provider = new GuardedSceneMovieVideoProvider(
            promptLimit: 48, promptFormattingOverhead: 4);
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Transient_submission_failure_is_not_retried_without_provider_idempotency()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie submit ambiguity test", "A synthetic transient submission response.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var provider = new TransientSubmissionMovieVideoProvider();
        BindTestJobToProvider(fixture.Job, provider);
        await db.SaveChangesAsync();
        var options = new MovieVideoOptions
        {
            Enabled = true,
            ProviderKey = provider.Key,
            MaxTransientRetries = 3,
            RetryBaseDelaySeconds = 1,
        };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnavailable, failure.Code);
        Assert.False(failure.IsTransient);
        Assert.Equal(1, provider.SubmitCalls);
        Assert.Equal(0, provider.CancelCalls);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Null(execution.ProviderJobId);
        Assert.Equal(1, execution.AttemptCount);
        Assert.Equal(MovieVideoExecutionStatuses.ProviderUnavailable, execution.Status);
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);

        // A later worker may reclaim the durable job, but must not send a
        // second potentially billable request after an ambiguous submission.
        db.ChangeTracker.Clear();
        var newToken = Guid.NewGuid();
        await db.GenerationJobs.Where(item => item.Id == fixture.Job.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ConcurrencyToken, newToken));
        var reclaimedJob = await db.GenerationJobs.SingleAsync(item => item.Id == fixture.Job.Id);
        var reclaimedHandler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);
        var refused = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => reclaimedHandler.ExecuteAsync(reclaimedJob, new Progress<int>(), CancellationToken.None));
        Assert.Equal(GenerationJobErrorCodes.ProviderSpendReceiptRequired, refused.Code);
        Assert.False(refused.IsTransient);
        Assert.Equal(1, provider.SubmitCalls);
        Assert.Equal(1, (await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync()).AttemptCount);
    }

    [Fact]
    public async Task Provider_output_without_duration_is_failed_before_it_can_be_published()
    {
        var fixture = await CreateRunningMovieJobAsync("Movie missing duration test", "A deterministic missing-duration fixture.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var provider = new MissingDurationOutputMovieVideoProvider();
        BindTestJobToProvider(fixture.Job, provider);
        await db.SaveChangesAsync();
        var options = new MovieVideoOptions
        {
            Enabled = true,
            ProviderKey = provider.Key,
            MaxTransientRetries = 0,
        };
        var handler = new MovieVideoGenerationJobHandler(
            db,
            provider,
            new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options),
            NullLogger<MovieVideoGenerationJobHandler>.Instance);

        await Assert.ThrowsAsync<MovieVideoProviderOutputException>(() => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal(MovieVideoExecutionStatuses.Failed, execution.Status);
        Assert.Equal(MovieClipStatuses.Failed, (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_rejects_fresh_movie_job_without_trusted_usd_estimate()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie missing trusted estimate", "Provider/model alone cannot authorize paid work.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        fixture.Job.EstimatedProviderCostUsd = null;
        fixture.Job.EstimatedProviderCostKnown = false;
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnsupportedRequest, failure.Code);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(MovieClipStatuses.Failed,
            (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Submitted_prequote_job_polls_only_through_its_recorded_provider()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie prequote recovery", "A persisted provider task is recovered read-only.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SelectedProviderKey = null,
            SelectedProviderModelKey = null,
            ExpectedPriceIntent = null,
            QuoteFingerprint = null,
        });
        fixture.Job.EstimatedProviderCostUsd = null;
        fixture.Job.EstimatedProviderCostKnown = false;

        var now = DateTime.UtcNow;
        var originalProvider = new ReadOnlyRecoveryMovieVideoProvider("original-video-provider");
        var replacementProvider = new ReadOnlyRecoveryMovieVideoProvider("replacement-video-provider");
        db.MovieVideoProviderExecutions.Add(new MovieVideoProviderExecution
        {
            Id = Guid.NewGuid(),
            GenerationJobId = fixture.Job.Id,
            MovieClipId = input.MovieClipId,
            ProviderKey = originalProvider.Key,
            ProviderJobId = "persisted-provider-job",
            AttemptCount = 1,
            Status = MovieVideoExecutionStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();

        var options = new MovieVideoOptions { Enabled = true, ProviderKey = replacementProvider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, replacementProvider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance,
            new MovieVideoProviderRegistry([originalProvider, replacementProvider]));

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieGenerationFailed, failure.Code);
        Assert.Equal(1, originalProvider.StatusCalls);
        Assert.Equal(0, originalProvider.SubmitCalls);
        Assert.Equal(0, replacementProvider.StatusCalls);
        Assert.Equal(0, replacementProvider.SubmitCalls);
        var persisted = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal(originalProvider.Key, persisted.ProviderKey);
        Assert.Equal("persisted-provider-job", persisted.ProviderJobId);
        Assert.Equal(1, persisted.AttemptCount);
    }

    [Fact]
    public async Task Queued_movie_job_cannot_switch_priced_provider_before_first_execution()
    {
        // Unlike recovered jobs with an execution record, this job has never
        // contacted a provider. Its admission-time provider still owns the
        // priced contract; runtime routing must not silently replace it.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie original provider binding", "Do not substitute providers before submission.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SelectedProviderKey = "original-provider",
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
        });
        await db.SaveChangesAsync();

        var replacementProvider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = replacementProvider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, replacementProvider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnavailable, failure.Code);
        Assert.False(failure.IsTransient);
        Assert.Equal(0, replacementProvider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(GenerationJobStatus.Running,
            (await db.GenerationJobs.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(MovieClipStatuses.Queued,
            (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("original-provider-job", 1)]
    public async Task Reclaimed_movie_job_never_switches_video_provider(
        string? existingProviderJobId, int attemptCount)
    {
        // Provider configuration can change while an existing job remains
        // queued or while a remote paid operation is being polled. Neither
        // state may be adopted by a different adapter.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie provider ownership recovery", "Do not switch adapters across retries.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
        });

        var originalClip = await db.MovieClips.SingleAsync();
        db.MovieVideoProviderExecutions.Add(new MovieVideoProviderExecution
        {
            Id = Guid.NewGuid(),
            GenerationJobId = fixture.Job.Id,
            MovieClipId = originalClip.Id,
            ProviderKey = "original-provider",
            ProviderJobId = existingProviderJobId,
            AttemptCount = attemptCount,
            Status = MovieVideoExecutionStatuses.Queued,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var replacementProvider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = replacementProvider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, replacementProvider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieProviderUnavailable, failure.Code);
        Assert.False(failure.IsTransient);
        Assert.Equal(0, replacementProvider.SubmitCalls);
        var retained = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal("original-provider", retained.ProviderKey);
        Assert.Equal(existingProviderJobId, retained.ProviderJobId);
        Assert.Equal(attemptCount, retained.AttemptCount);
        Assert.Equal(GenerationJobStatus.Running,
            (await db.GenerationJobs.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(MovieClipStatuses.Queued,
            (await db.MovieClips.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("existing-provider-task")]
    public async Task Reclaimed_execution_rejects_a_different_clip_without_submitting_or_polling(string? providerJobId)
    {
        // A recovery worker must not adopt a persisted provider operation
        // whose canonical clip differs from the clip named in the job input.
        // The synthetic adapter cannot make external or billable requests.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie clip execution binding", "Do not attach another clip's provider task.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var originalInput = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(originalInput with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
        });

        var canonicalClip = await db.MovieClips.SingleAsync();
        var now = DateTime.UtcNow;
        var unrelatedClip = new MovieClip
        {
            Id = Guid.NewGuid(),
            MovieProjectId = canonicalClip.MovieProjectId,
            Status = MovieClipStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MovieClips.Add(unrelatedClip);
        var provider = new GuardedSceneMovieVideoProvider();
        db.MovieVideoProviderExecutions.Add(new MovieVideoProviderExecution
        {
            Id = Guid.NewGuid(),
            GenerationJobId = fixture.Job.Id,
            MovieClipId = unrelatedClip.Id,
            ProviderKey = provider.Key,
            ProviderJobId = providerJobId,
            AttemptCount = providerJobId is null ? 0 : 1,
            Status = MovieVideoExecutionStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();

        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieGenerationFailed, failure.Code);
        Assert.False(failure.IsTransient);
        Assert.Equal(0, provider.SubmitCalls);
        var execution = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal(unrelatedClip.Id, execution.MovieClipId);
        Assert.Equal(providerJobId, execution.ProviderJobId);
        Assert.Equal(providerJobId is null ? 0 : 1, execution.AttemptCount);
        Assert.Equal(GenerationJobStatus.Running,
            (await db.GenerationJobs.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(MovieClipStatuses.Queued,
            (await db.MovieClips.AsNoTracking().SingleAsync(item => item.Id == canonicalClip.Id)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_rejects_foreign_clip_job_or_workspace_before_provider_execution(bool foreignWorkspace)
    {
        // Even with no previous provider execution, a recovered job must not
        // submit billable work for a clip linked to another job or workspace.
        // This in-memory provider has no network implementation.
        var fixture = await CreateRunningMovieJobAsync(
            "Movie ownership integrity", "Reject cross-job or cross-workspace execution.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        fixture.Job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
        });

        if (foreignWorkspace)
        {
            var now = DateTime.UtcNow;
            var otherWorkspace = new Workspace
            {
                Id = Guid.NewGuid(),
                Name = "Unrelated movie workspace",
                Slug = $"unrelated-movie-workspace-{Guid.NewGuid():N}",
                Type = WorkspaceType.Personal,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Add(otherWorkspace);
            fixture.Job.WorkspaceId = otherWorkspace.Id;
        }
        else
        {
            var otherJob = new GenerationJob
            {
                Id = Guid.NewGuid(),
                WorkspaceId = fixture.Job.WorkspaceId,
                CreatedByUserId = fixture.Job.CreatedByUserId,
                JobType = GenerationJobTypes.MovieClipGenerate,
                Status = GenerationJobStatus.Queued,
                InputJson = "{}",
                ConcurrencyToken = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
            };
            db.Add(otherJob);
            var clip = await db.MovieClips.SingleAsync();
            clip.GenerationJobId = otherJob.Id;
        }
        await db.SaveChangesAsync();

        var provider = new GuardedSceneMovieVideoProvider();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var handler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);

        var failure = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => handler.ExecuteAsync(fixture.Job, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.MovieGenerationFailed, failure.Code);
        Assert.False(failure.IsTransient);
        Assert.Equal(0, provider.SubmitCalls);
        Assert.Empty(await db.MovieVideoProviderExecutions.AsNoTracking().ToListAsync());
        Assert.Equal(GenerationJobStatus.Running,
            (await db.GenerationJobs.AsNoTracking().SingleAsync(item => item.Id == fixture.Job.Id)).Status);
    }

    [Fact]
    public async Task Crash_after_durable_submit_marker_does_not_issue_a_second_provider_request()
    {
        var fixture = await CreateRunningMovieJobAsync(
            "Movie crash recovery test", "No new submit after an unknown remote outcome.");
        await using var connection = fixture.Connection;
        await using var db = fixture.Db;
        var provider = new TransientSubmissionMovieVideoProvider();
        BindTestJobToProvider(fixture.Job, provider);
        await db.SaveChangesAsync();
        var options = new MovieVideoOptions { Enabled = true, ProviderKey = provider.Key };
        var store = new MovieVideoExecutionStore(db, Options.Create(options));

        // Simulate process death after reserving the submission attempt but
        // before its HTTP response or provider job id is durably recorded.
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(fixture.Job.InputJson)!;
        var execution = await store.GetOrCreateAsync(fixture.Job, input.MovieClipId, provider.Key, CancellationToken.None);
        await store.MarkSubmissionAttemptAsync(execution, fixture.Job.ConcurrencyToken, CancellationToken.None);
        Assert.Equal(1, (await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync()).AttemptCount);
        Assert.Equal(0, provider.SubmitCalls);

        db.ChangeTracker.Clear();
        var newToken = Guid.NewGuid();
        await db.GenerationJobs.Where(item => item.Id == fixture.Job.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ConcurrencyToken, newToken));
        var reclaimedJob = await db.GenerationJobs.SingleAsync(item => item.Id == fixture.Job.Id);
        var reclaimedHandler = new MovieVideoGenerationJobHandler(
            db, provider, new MovieVideoExecutionStore(db, Options.Create(options)),
            Options.Create(options), NullLogger<MovieVideoGenerationJobHandler>.Instance);
        var refused = await Assert.ThrowsAsync<MovieVideoProviderException>(
            () => reclaimedHandler.ExecuteAsync(reclaimedJob, new Progress<int>(), CancellationToken.None));

        Assert.Equal(GenerationJobErrorCodes.ProviderSpendReceiptRequired, refused.Code);
        Assert.False(refused.IsTransient);
        Assert.Equal(0, provider.SubmitCalls);
        var persisted = await db.MovieVideoProviderExecutions.AsNoTracking().SingleAsync();
        Assert.Equal(1, persisted.AttemptCount);
        Assert.Null(persisted.ProviderJobId);
    }

    private static void BindTestJobToProvider(GenerationJob job, IMovieVideoProvider provider)
    {
        job.EstimatedProviderCostUsd = 0.05m;
        job.EstimatedProviderCostKnown = true;
        var input = System.Text.Json.JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson)!;
        job.InputJson = System.Text.Json.JsonSerializer.Serialize(input with
        {
            SourceResolution = input.SourceResolution ?? "720p",
            TargetResolution = input.TargetResolution ?? "720p",
            QualityTier = input.QualityTier ?? DirectorQualityLevels.Standard,
            ProcessingPath = input.ProcessingPath ?? "native",
            SelectedProviderKey = provider.Key,
            SelectedProviderModelKey = provider.SceneClipPricingModelKey,
        });
    }

    private static async Task<(SqliteConnection Connection, TaslimDbContext Db, GenerationJob Job)> CreateRunningMovieJobAsync(string title, string description)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new TaslimDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();
        var now = DateTime.UtcNow;
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"movie-provider-failure-{Guid.NewGuid():N}@example.test",
            NormalizedUserName = $"MOVIE-PROVIDER-FAILURE-{Guid.NewGuid():N}",
            Email = "movie-provider-failure@example.test",
            NormalizedEmail = "MOVIE-PROVIDER-FAILURE@EXAMPLE.TEST",
            DisplayName = "Movie provider failure",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var workspace = new Workspace
        {
            Id = Guid.NewGuid(),
            Name = title,
            Slug = $"movie-provider-failure-{Guid.NewGuid():N}",
            Type = WorkspaceType.Personal,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var movie = new MovieProject
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            CreatedByUserId = user.Id,
            Title = title,
            Description = description,
            DurationSeconds = 5,
            CreatedAt = now,
            UpdatedAt = now,
            Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), MovieProjectId = Guid.Empty, UpdatedAt = now },
        };
        movie.Guide.MovieProjectId = movie.Id;
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            CreatedByUserId = user.Id,
            JobType = GenerationJobTypes.MovieClipGenerate,
            Status = GenerationJobStatus.Running,
            EstimatedProviderCostUsd = 0.05m,
            EstimatedProviderCostKnown = true,
            InputJson = "{}",
            ConcurrencyToken = Guid.NewGuid(),
            CreatedAt = now,
        };
        var clip = new MovieClip
        {
            Id = Guid.NewGuid(),
            MovieProjectId = movie.Id,
            GenerationJobId = job.Id,
            Status = MovieClipStatuses.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        };
        job.InputJson = System.Text.Json.JsonSerializer.Serialize(new MovieGenerationInput(
            MovieStudioOperations.SceneClip,
            movie.Id,
            clip.Id,
            null,
            null,
            "A provider failure camera move.",
            5,
            "16:9",
            "cinematic",
            "en",
            null,
            null,
            null,
            null) with
        {
            SourceResolution = "720p",
            TargetResolution = "720p",
            QualityTier = DirectorQualityLevels.Standard,
            ProcessingPath = "native",
            SelectedProviderKey = "guarded-scene-test",
            SelectedProviderModelKey = "guarded-model-test",
        });
        db.AddRange(
            workspace,
            user,
            new WorkspaceMember
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace.Id,
                UserId = user.Id,
                Role = WorkspaceRole.Owner,
                JoinedAt = now,
            },
            movie,
            job,
            clip);
        await db.SaveChangesAsync();
        return (connection, db, job);
    }

    private sealed class ReadOnlyRecoveryMovieVideoProvider(string key) : IMovieVideoProvider
    {
        public string Key => key;
        public string? SceneClipPricingModelKey => "recovery-model-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];
        public MovieClipDurationRange? SceneClipDurationRange => new(1, 30);
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, string aspectRatio) => true;
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, int durationSeconds, string aspectRatio) =>
            durationSeconds is >= 1 and <= 30;
        public int SubmitCalls { get; private set; }
        public int StatusCalls { get; private set; }

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken)
        {
            SubmitCalls++;
            return Task.FromException<MovieVideoSubmission>(new InvalidOperationException("read-only recovery must not submit"));
        }

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken)
        {
            StatusCalls++;
            return Task.FromResult(new MovieVideoProviderStatus(MovieVideoProviderJobStatus.Failed, 100));
        }

        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderOutput>(new InvalidOperationException("failed tasks are not retrieved"));

        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TimeoutMovieVideoProvider : IMovieVideoProvider
    {
        public string Key => "timeout-test";
        public string? SceneClipPricingModelKey => "timeout-model-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];
        // Test double intentionally supports the fixture's arbitrary intent;
        // execution forwarding, timeout and cancellation remain under test.
        public MovieClipDurationRange? SceneClipDurationRange => new(1, 3600);
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, string aspectRatio) => true;
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, int durationSeconds, string aspectRatio) =>
            durationSeconds is >= 1 and <= 3600
            && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);
        public int CancelCalls { get; private set; }
        public MovieVideoGenerationRequest? SubmittedRequest { get; private set; }

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken)
        {
            SubmittedRequest = request;
            return Task.FromResult(new MovieVideoSubmission("provider-job"));
        }

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
            Task.FromResult(new MovieVideoProviderStatus(MovieVideoProviderJobStatus.Running, 40));

        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderOutput>(new InvalidOperationException("retrieve should not run after timeout"));

        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.IsCancellationRequested);
            CancelCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class AmbiguousAcceptanceMovieVideoProvider : IMovieVideoProvider
    {
        public string Key => "ambiguous-acceptance-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];
        public string? SceneClipPricingModelKey => "ambiguous-acceptance-model-test";
        public MovieClipDurationRange? SceneClipDurationRange => new(1, 3600);
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, string aspectRatio) => true;
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, int durationSeconds, string aspectRatio) =>
            durationSeconds is >= 1 and <= 3600
            && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);
        public int SubmitCalls { get; private set; }
        public int PollCalls { get; private set; }

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken)
        {
            SubmitCalls++;
            // Model an upstream that accepted the billable POST but lost its response.
            return Task.FromException<MovieVideoSubmission>(new MovieVideoProviderException(
                GenerationJobErrorCodes.MovieProviderUnavailable,
                true,
                "The synthetic acceptance response was lost."));
        }

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken)
        {
            PollCalls++;
            return Task.FromException<MovieVideoProviderStatus>(new InvalidOperationException("No execution ID is available to poll."));
        }

        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderOutput>(new InvalidOperationException("No execution ID is available to retrieve."));

        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StaleSubmissionMovieVideoProvider(TaslimDbContext db, Guid jobId) : IMovieVideoProvider
    {
        public string Key => "stale-submission-test";
        public string? SceneClipPricingModelKey => "stale-submission-model-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];
        // Test double intentionally supports the fixture's arbitrary intent;
        // execution forwarding, timeout and cancellation remain under test.
        public MovieClipDurationRange? SceneClipDurationRange => new(1, 3600);
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, string aspectRatio) => true;
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, int durationSeconds, string aspectRatio) =>
            durationSeconds is >= 1 and <= 3600
            && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);
        public int CancelCalls { get; private set; }
        public string? CancelledProviderJobId { get; private set; }
        public bool CancelCancellationWasRequested { get; private set; }

        public async Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken)
        {
            var staleToken = Guid.NewGuid();
            await db.GenerationJobs
                .Where(item => item.Id == jobId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ConcurrencyToken, staleToken), cancellationToken);
            return new MovieVideoSubmission("provider-job");
        }

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderStatus>(new InvalidOperationException("status should not run after stale submission"));

        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderOutput>(new InvalidOperationException("retrieve should not run after stale submission"));

        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken)
        {
            CancelCalls++;
            CancelledProviderJobId = providerJobId;
            CancelCancellationWasRequested = cancellationToken.IsCancellationRequested;
            return Task.CompletedTask;
        }
    }

    private sealed class GuardedSceneMovieVideoProvider : IMovieVideoProvider
    {
        public GuardedSceneMovieVideoProvider(int? promptLimit = null, bool supportsFrameReferences = false, bool includesWorldContext = false, int promptFormattingOverhead = 0, bool supportsReferencePackageCostIntent = false)
        {
            SceneClipPromptMaxCharacters = promptLimit;
            SupportsSceneClipFrameReferences = supportsFrameReferences;
            SceneClipWorldContextInPrompt = includesWorldContext;
            SceneClipPromptFormattingOverheadCharacters = promptFormattingOverhead;
            SupportsReferencePackageCostIntent = supportsReferencePackageCostIntent;
        }
        public int? SceneClipPromptMaxCharacters { get; }
        public string? SceneClipPricingModelKey { get; set; } = "guarded-model-test";
        public bool SceneClipWorldContextInPrompt { get; }
        public int SceneClipPromptFormattingOverheadCharacters { get; }
        public bool SupportsSceneClipFrameReferences { get; }
        public bool SupportsReferencePackageCostIntent { get; }
        public string Key => "guarded-scene-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];
        public MovieClipDurationRange? SceneClipDurationRange => new(2, 10);
        public int SubmitCalls { get; private set; }
        public MovieVideoGenerationRequest? LastSubmittedRequest { get; private set; }

        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, string aspectRatio) =>
            string.Equals(sourceResolution, "720p", StringComparison.OrdinalIgnoreCase)
            && string.Equals(targetResolution, "720p", StringComparison.OrdinalIgnoreCase)
            && string.Equals(qualityTier, DirectorQualityLevels.Standard, StringComparison.OrdinalIgnoreCase)
            && string.Equals(processingPath, "native", StringComparison.OrdinalIgnoreCase)
            && aspectRatio == "16:9";

        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, int durationSeconds, string aspectRatio) =>
            durationSeconds is >= 2 and <= 10
            && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken)
        {
            SubmitCalls++;
            LastSubmittedRequest = request;
            throw new InvalidOperationException("Synthetic submission stops here; no outbound provider call.");
        }

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderStatus>(new InvalidOperationException("No status polling is expected."));
        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderOutput>(new InvalidOperationException("No output retrieval is expected."));
        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TransientSubmissionMovieVideoProvider : IMovieVideoProvider
    {
        public string Key => "ambiguous-submit-test";
        public string? SceneClipPricingModelKey => "ambiguous-submit-model-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];
        public MovieClipDurationRange? SceneClipDurationRange => new(1, 3600);
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, string aspectRatio) => true;
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, int durationSeconds, string aspectRatio) =>
            durationSeconds is >= 1 and <= 3600
            && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);
        public int SubmitCalls { get; private set; }
        public int CancelCalls { get; private set; }

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken)
        {
            SubmitCalls++;
            return Task.FromException<MovieVideoSubmission>(
                new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnavailable, true));
        }

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderStatus>(new InvalidOperationException("Status must not be polled after an ambiguous submit."));
        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderOutput>(new InvalidOperationException("No output should be retrieved."));
        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken)
        {
            CancelCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class ProviderFailureMovieVideoProvider : IMovieVideoProvider
    {
        public string Key => "provider-failure-test";
        public string? SceneClipPricingModelKey => "provider-failure-model-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];
        // Test double intentionally supports the fixture's arbitrary intent;
        // execution forwarding, timeout and cancellation remain under test.
        public MovieClipDurationRange? SceneClipDurationRange => new(1, 3600);
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, string aspectRatio) => true;
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, int durationSeconds, string aspectRatio) =>
            durationSeconds is >= 1 and <= 3600
            && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);
        public int CancelCalls { get; private set; }

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new MovieVideoSubmission("provider-job"));

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderStatus>(new MovieVideoProviderException(GenerationJobErrorCodes.MovieProviderUnavailable, false));

        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderOutput>(new InvalidOperationException("retrieve should not run after provider failure"));

        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.IsCancellationRequested);
            CancelCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class MissingDurationMovieVideoProvider : IMovieVideoProvider
    {
        public string Key => "missing-duration-test";
        public string? SceneClipPricingModelKey => "missing-duration-model-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new MovieVideoSubmission("provider-job"));

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
            Task.FromResult(new MovieVideoProviderStatus(MovieVideoProviderJobStatus.Succeeded, 100));

        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromResult(new MovieVideoProviderOutput(
                "video/mp4",
                "movie.mp4",
                4,
                _ => Task.FromResult<Stream>(new MemoryStream([0, 1, 2, 3])),
                null,
                null,
                null,
                null,
                null,
                null,
                null));

        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class MissingDurationOutputMovieVideoProvider : IMovieVideoProvider
    {
        public string Key => "missing-duration-output-test";
        public string? SceneClipPricingModelKey => "missing-duration-output-model-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];
        public MovieClipDurationRange? SceneClipDurationRange => new(1, 3600);
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, string aspectRatio) => true;
        public bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
            string qualityTier, string processingPath, int durationSeconds, string aspectRatio) =>
            durationSeconds is >= 1 and <= 3600
            && SupportsSceneClipCostIntent(sourceResolution, targetResolution, qualityTier, processingPath, aspectRatio);

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new MovieVideoSubmission("provider-job"));

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
            Task.FromResult(new MovieVideoProviderStatus(MovieVideoProviderJobStatus.Succeeded, 100));

        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromResult(new MovieVideoProviderOutput(
                "video/mp4",
                "movie.mp4",
                4,
                _ => Task.FromResult<Stream>(new MemoryStream([0, 1, 2, 3])),
                null,
                null,
                null,
                null,
                null,
                null,
                null));

        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class LegacyProfileOnlyMovieVideoProvider : IMovieVideoProvider
    {
        public string Key => "legacy-profile-only-test";
        public bool IsAvailable => true;
        public IReadOnlyCollection<string> SupportedOperations { get; } = [MovieStudioOperations.SceneClip];

        public bool SupportsSceneClipCostIntent(
            string sourceResolution,
            string targetResolution,
            string qualityTier,
            string processingPath,
            string aspectRatio) => true;

        public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoSubmission>(new InvalidOperationException("The profile-only test provider must not submit work."));

        public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderStatus>(new InvalidOperationException("The profile-only test provider must not poll."));

        public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) =>
            Task.FromException<MovieVideoProviderOutput>(new InvalidOperationException("The profile-only test provider must not retrieve output."));

        public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
