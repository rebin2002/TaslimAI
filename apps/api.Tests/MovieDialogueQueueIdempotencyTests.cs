using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Tests.ProviderTesting;
using Taslim.Api.Usage;
using Taslim.Api.Voice;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieDialogueQueueIdempotencyTests
{
    [Fact]
    public async Task Replaying_the_same_idempotency_key_reuses_one_dialogue_take_and_job()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        var fixture = await SeedAsync(db);
        var job = await db.GenerationJobs.SingleAsync(item => item.Id == fixture.JobId);
        var service = new MovieDialogueProductionService(
            db,
            new MovieAuthorizationService(new MovieCollaborationAccess(db, new WorkspaceAccessService(db))),
            new ReplayJobService(job), Options.Create(new MovieDialogueVoiceOptions()), [], new CountingUsageCostControl());

        var first = await service.QueueTakeAsync(fixture.UserId, fixture.LineId, new MovieDialogueTakeRequest { Label = "Retry-safe take" }, "dialogue-retry-key", CancellationToken.None);
        var replay = await service.QueueTakeAsync(fixture.UserId, fixture.LineId, new MovieDialogueTakeRequest { Label = "Retry-safe take" }, "dialogue-retry-key", CancellationToken.None);

        Assert.NotNull(first);
        Assert.NotNull(replay);
        Assert.Equal(first!.Take.Id, replay!.Take.Id);
        Assert.Equal(first.Job.Id, replay.Job.Id);
        Assert.Single(await db.MovieDialogueTakes.Where(item => item.MovieDialogueLineId == fixture.LineId).ToListAsync());
        Assert.Equal(1, await db.MovieDialogueTakes.CountAsync(item => item.GenerationJobId == fixture.JobId));
    }

    [Fact]
    public async Task A_voice_quote_over_the_limit_is_refused_before_the_take_is_saved()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        var fixture = await SeedAsync(db);
        var voiceCalls = new FakeProviderCallLog();
        var voice = new FakeVoiceGenerationProvider(new FakeProviderScenarioCatalog(), voiceCalls);
        var movieSettings = Options.Create(new MovieDialogueVoiceOptions { Enabled = true, ProviderKey = voice.Key });
        var adapter = new MovieDialogueVoiceProviderAdapter(voice, movieSettings, Options.Create(new VoiceGenerationOptions
        {
            Enabled = true, ProviderKey = voice.Key, Model = "test", PricingUsdPerMillionCharacters = 100m,
        }));
        var control = new UsageCostControl(db, Options.Create(new UsageControlOptions
        {
            GuardrailsEnabled = true, MaxEstimatedProviderCostPerGenerationUsd = 0.0001m,
        }), NullLogger<UsageCostControl>.Instance);
        var service = new MovieDialogueProductionService(db,
            new MovieAuthorizationService(new MovieCollaborationAccess(db, new WorkspaceAccessService(db))),
            new ReplayJobService(await db.GenerationJobs.SingleAsync()), movieSettings, [adapter], control);

        var refusal = await Assert.ThrowsAsync<UsageGuardrailRejectedException>(() => service.QueueTakeAsync(
            fixture.UserId, fixture.LineId, new MovieDialogueTakeRequest(), "limited", CancellationToken.None));

        Assert.Equal("COST_ESTIMATE_EXCEEDS_LIMIT", refusal.Code);
        Assert.Empty(await db.MovieDialogueTakes.ToListAsync());
        Assert.Equal(0, voiceCalls.Calls(FakeProviderKind.Voice));
    }

    [Fact]
    public async Task Queue_failure_after_job_write_rolls_back_the_dialogue_take_and_job_together()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        var fixture = await SeedAsync(db);
        var job = await db.GenerationJobs.SingleAsync();
        var jobs = new ReplayJobService(job, async () =>
        {
            await db.GenerationJobs.Where(item => item.Id == job.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, GenerationJobStatus.Queued));
            throw new InvalidOperationException("Synthetic queue acknowledgement failure.");
        });
        var service = new MovieDialogueProductionService(db,
            new MovieAuthorizationService(new MovieCollaborationAccess(db, new WorkspaceAccessService(db))),
            jobs, Options.Create(new MovieDialogueVoiceOptions()), [], new CountingUsageCostControl());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.QueueTakeAsync(
            fixture.UserId, fixture.LineId, new MovieDialogueTakeRequest(), "failed-ack", CancellationToken.None));

        db.ChangeTracker.Clear();
        Assert.Empty(await db.MovieDialogueTakes.ToListAsync());
        Assert.Equal(GenerationJobStatus.Pending, (await db.GenerationJobs.SingleAsync()).Status);
    }

    [Fact]
    public async Task A_competing_job_key_conflict_rolls_back_the_new_take()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        var fixture = await SeedAsync(db);
        var job = await db.GenerationJobs.SingleAsync();
        var jobs = new ReplayJobService(job, async () =>
        {
            var competing = new GenerationJob();
            db.Entry(competing).CurrentValues.SetValues(job);
            competing.Id = Guid.NewGuid();
            db.GenerationJobs.Add(competing);
            await db.SaveChangesAsync();
        });
        var service = new MovieDialogueProductionService(db,
            new MovieAuthorizationService(new MovieCollaborationAccess(db, new WorkspaceAccessService(db))),
            jobs, Options.Create(new MovieDialogueVoiceOptions()), [], new CountingUsageCostControl());

        var refusal = await Assert.ThrowsAsync<GenerationJobValidationException>(() =>
            service.QueueTakeAsync(fixture.UserId, fixture.LineId, new MovieDialogueTakeRequest(), job.IdempotencyKey, CancellationToken.None));

        Assert.Equal("IDEMPOTENCY_KEY_REUSED", refusal.Code);
        db.ChangeTracker.Clear();
        Assert.Empty(await db.MovieDialogueTakes.ToListAsync());
        Assert.Single(await db.GenerationJobs.ToListAsync());
    }

    [Fact]
    public async Task Character_dialogue_is_available_before_footage_in_both_the_opening_and_closing_scene()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        var f = await SeedAsync(db);
        var movie = await db.MovieProjects.SingleAsync();
        movie.DurationSeconds = 7200;
        var actor = new MovieCharacter { Id = Guid.NewGuid(), MovieProjectId = movie.Id, Name = "Actor", CastVoiceId = "runway:v4:Maya" };
        db.MovieCharacters.Add(actor);
        var shots = Enumerable.Range(1, 70).Select(i => new MovieShot { Id = Guid.NewGuid(), Sequence = 1, DurationSeconds = 8,
            Scene = new MovieScene { Id = Guid.NewGuid(), MovieProjectId = movie.Id, Sequence = i, Title = $"Scene {i}" } }).ToArray();
        db.MovieShots.AddRange(shots);
        await db.SaveChangesAsync();
        var service = new MovieDialogueProductionService(db, new MovieAuthorizationService(new MovieCollaborationAccess(db, new WorkspaceAccessService(db))),
            null!, Options.Create(new MovieDialogueVoiceOptions()), [], new CountingUsageCostControl());
        foreach (var shot in shots)
        {
            var line = new MovieDialogueLineRequest { LineId = Guid.NewGuid(), MovieCharacterId = actor.Id, Language = "ar", Text = "أهلاً", EndMilliseconds = 3500 };
            var saved = await service.AddShotLineAsync(f.UserId, shot.Id, line, default);
            Assert.Equal(actor.Id, saved!.MovieCharacterId);
            Assert.Null(saved.MovieClipId);
            Assert.Equal(saved.Id, (await service.AddShotLineAsync(f.UserId, shot.Id, line, default))!.Id);
        }
        db.ChangeTracker.Clear();
        var last = Assert.Single((await service.GetShotAsync(f.UserId, shots[^1].Id, default))!);
        Assert.Equal("runway:v4:Maya", await db.MovieCharacters.Where(c => c.Id == last.MovieCharacterId).Select(c => c.CastVoiceId).SingleAsync());
        Assert.Null(await service.GetShotAsync(Guid.NewGuid(), shots[^1].Id, default));
        Assert.Equal(70, await db.MovieDialogueLines.CountAsync(l => l.MovieShotId.HasValue));
    }

    [Fact]
    public async Task Speech_submission_uses_the_cast_performer_and_resumes_without_another_paid_request()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        var f = await SeedAsync(db);
        var line = await db.MovieDialogueLines.SingleAsync(l => l.Id == f.LineId);
        var take = new MovieDialogueTake { Id = Guid.NewGuid(), MovieDialogueLineId = line.Id, MovieClipId = line.MovieClipId, VersionNumber = 1 };
        db.MovieDialogueTakes.Add(take);
        await db.SaveChangesAsync();
        var http = new SpeechHandler();
        var videoSettings = Options.Create(new MovieVideoOptions { Enabled = true, ProviderKey = "runway", ApiKey = "fixture", MaxTransientRetries = 0 });
        var runway = new RunwayMovieVideoProvider(new HttpClient(http), videoSettings, NullLogger<RunwayMovieVideoProvider>.Instance, new FixtureOutputPolicy());
        var provider = new RunwayMovieDialogueProvider(runway, db, Options.Create(new MovieDialogueVoiceOptions { Enabled = true, ProviderKey = "runway" }), videoSettings);
        var request = new MovieDialogueVoiceProviderRequest(line.Id, line.MovieClipId, Guid.NewGuid(), "Speaker", "أهلاً", "ar", 0, 1500, "Off camera",
            CastVoiceId: "runway:v4:Maya", TakeId: take.Id);
        Assert.Equal(0.01m, provider.EstimateCost(request.Text.Length).AmountUsd);
        var first = await provider.GenerateAsync(request);
        var resumed = await provider.GenerateAsync(request);
        Assert.Equal(250, first.DurationMilliseconds);
        Assert.Equal(first.Content.ToArray(), resumed.Content.ToArray());
        Assert.Equal(1, http.Submits);
    }

    private sealed class FixtureOutputPolicy : Taslim.Api.Files.IProviderUrlPolicy
    {
        public Task EnsureSafeAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            Assert.Equal("audio.example", uri.Host);
            return Task.CompletedTask;
        }
    }

    private sealed class SpeechHandler : HttpMessageHandler
    {
        private readonly Guid taskId = Guid.NewGuid();
        public int Submits { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                Submits++;
                using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal("/v1/text_to_speech", request.RequestUri!.AbsolutePath);
                Assert.Equal("Maya", body.RootElement.GetProperty("voice").GetProperty("presetId").GetString());
                Assert.Equal("ar", body.RootElement.GetProperty("languageCode").GetString());
                Assert.Equal("أهلاً", body.RootElement.GetProperty("promptText").GetString());
                return new(System.Net.HttpStatusCode.OK) { Content = JsonContent.Create(new { id = taskId }) };
            }
            if (request.RequestUri!.Host == "audio.example")
            {
                Assert.Null(request.Headers.Authorization);
                using var file = new MemoryStream();
                using var wav = new BinaryWriter(file);
                wav.Write("RIFF"u8.ToArray()); wav.Write(8036); wav.Write("WAVEfmt "u8.ToArray()); wav.Write(16);
                wav.Write((short)1); wav.Write((short)1); wav.Write(16000); wav.Write(32000);
                wav.Write((short)2); wav.Write((short)16); wav.Write("data"u8.ToArray()); wav.Write(8000); wav.Write(new byte[8000]);
                return new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(file.ToArray()) };
            }
            Assert.Equal($"/v1/tasks/{taskId}", request.RequestUri.AbsolutePath);
            return new(System.Net.HttpStatusCode.OK) { Content = JsonContent.Create(new { id = taskId, status = "SUCCEEDED", output = new[] { "https://audio.example/line.wav" } }) };
        }
    }

    private static async Task<Fixture> SeedAsync(TaslimDbContext db)
    {
        db.Database.EnsureCreated();
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var clipId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        db.Users.Add(new ApplicationUser { Id = userId, UserName = "dialogue-idempotency-owner", NormalizedUserName = "DIALOGUE-IDEMPOTENCY-OWNER", DisplayName = "Dialogue Idempotency Owner", CreatedAt = now, UpdatedAt = now });
        db.Workspaces.Add(new Workspace { Id = workspaceId, Name = "Dialogue Idempotency Workspace", Slug = $"dialogue-idempotency-{Guid.NewGuid():N}", Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now });
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = workspaceId, UserId = userId, Role = WorkspaceRole.Owner, JoinedAt = now });
        db.MovieProjects.Add(new MovieProject { Id = movieId, WorkspaceId = workspaceId, CreatedByUserId = userId, Title = "Dialogue Idempotency Movie", Description = "Retry fixture.", DurationSeconds = 30, CreatedAt = now, UpdatedAt = now, Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now } });
        db.MovieTeamMembers.Add(new MovieTeamMember
        {
            Id = Guid.NewGuid(), MovieProjectId = movieId, UserId = userId, Role = MovieTeamRoles.Producer, IsProjectOwner = true,
            PermissionOverrides = [new MovieTeamMemberPermission { Id = Guid.NewGuid(), Permission = MoviePermissions.Generate, Granted = true }],
            CreatedAt = now, UpdatedAt = now,
        });
        db.MovieClips.Add(new MovieClip { Id = clipId, MovieProjectId = movieId, Status = MovieClipStatuses.Ready, CreatedAt = now, UpdatedAt = now });
        db.MovieDialogueLines.Add(new MovieDialogueLine
        {
            Id = lineId, MovieClipId = clipId, Sequence = 1, SpeakerName = "Mara", Language = MovieDialogueLanguages.English,
            Text = "The retry must not duplicate the take.", StartMilliseconds = 0, EndMilliseconds = 1_000, Status = MovieDialogueLineStatuses.Draft,
            CreatedByUserId = userId, CreatedAt = now, UpdatedAt = now,
        });
        db.GenerationJobs.Add(new GenerationJob
        {
            Id = jobId, WorkspaceId = workspaceId, CreatedByUserId = userId, JobType = GenerationJobTypes.MovieDialogueVoiceGenerate,
            Status = GenerationJobStatus.Pending, Title = "Retry-safe take", InputJson = "{}", IdempotencyKey = "dialogue-retry-key",
            RequestFingerprint = "fixture", CreatedAt = now,
        });
        await db.SaveChangesAsync();
        return new(userId, lineId, jobId);
    }

    private sealed record Fixture(Guid UserId, Guid LineId, Guid JobId);

    private sealed class ReplayJobService(GenerationJob job, Func<Task>? beforeReturn = null) : IGenerationJobService
    {
        public async Task<GenerationJob> CreateAsync(Guid userId, CreateGenerationJobRequest request, CancellationToken cancellationToken = default,
            string? idempotencyKey = null, string? requestId = null, Guid? retryOfJobId = null)
        {
            if (beforeReturn is not null) await beforeReturn();
            return job;
        }
       public Task<GenerationJob?> RetryAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default, string? idempotencyKey = null, string? requestId = null) => throw new NotSupportedException();
        public Task<GenerationJob> CreatePendingMovieProductionAsync(Guid userId, CreateGenerationJobRequest request, string idempotencyKey, CancellationToken cancellationToken = default, string? requestId = null) => throw new NotSupportedException();
        public Task<GenerationJob?> PublishPendingMovieProductionAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> AbortPendingMovieProductionAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
       public Task<GenerationJob?> GetAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
       public Task<GenerationJobListDto?> ListAsync(Guid userId, GenerationJobFilter filter, CancellationToken cancellationToken = default) => throw new NotSupportedException();
       public Task<GenerationJobCancelResult> CancelAsync(Guid userId, Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
