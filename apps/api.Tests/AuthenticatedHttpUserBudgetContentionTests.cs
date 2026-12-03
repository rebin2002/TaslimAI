using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Documents;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Exercises ordinary authenticated Document Studio HTTP admission against the real API and
/// PostgreSQL. A server-owned configured estimate supplies the quote; a provider-free worker
/// fixture prevents any paid call. Neither request supplies a trusted cost field.
/// </summary>
public sealed class AuthenticatedHttpUserBudgetContentionTests
{
    private const decimal PerJobQuoteUsd = 0.60m;
    private const decimal UserLimitUsd = 1.00m;

    [DisposablePostgresFact]
    public async Task Concurrent_authenticated_jobs_in_two_workspaces_share_one_atomic_user_cap()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_user_budget_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString)
                .Options;
            await using (var initialize = new TaslimDbContext(dbOptions))
                await initialize.Database.EnsureCreatedAsync();

            var requestGate = new TwoRequestGate();
            using var factory = new HttpUserBudgetApiFactory(scopedConnectionString, requestGate);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var secondWorkspaceId = await CreateSecondWorkspaceAsync(factory, auth.User.Id);

            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var firstRequest = CreateDocumentRequest(auth.PersonalWorkspace.Id, csrf.GetProperty("token").GetString()!);
            using var secondRequest = CreateDocumentRequest(secondWorkspaceId, csrf.GetProperty("token").GetString()!);
            var responses = await Task.WhenAll(client.SendAsync(firstRequest), client.SendAsync(secondRequest));
            try
            {
                Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Accepted));
                var rejected = Assert.Single(responses.Where(response => response.StatusCode == HttpStatusCode.BadRequest));
                var error = await rejected.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("USER_COST_CAP_EXCEEDED", error.GetProperty("error").GetProperty("code").GetString());

                using var verification = factory.Services.CreateScope();
                var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var jobs = await db.GenerationJobs.AsNoTracking()
                    .Where(job => job.CreatedByUserId == auth.User.Id)
                    .ToListAsync();
                var reservations = await db.UsageTransactions.AsNoTracking()
                    .Where(row => row.UserId == auth.User.Id)
                    .ToListAsync();
                var providerAttempts = await db.GenerationProviderAttempts.AsNoTracking()
                    .Where(attempt => attempt.GenerationJob.CreatedByUserId == auth.User.Id)
                    .CountAsync();

                Assert.Single(jobs);
                Assert.Equal(GenerationJobStatus.Queued, jobs[0].Status);
                Assert.Equal(PerJobQuoteUsd, jobs[0].EstimatedProviderCostUsd);
                Assert.True(jobs[0].EstimatedProviderCostKnown);
                var reservation = Assert.Single(reservations);
                Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
                Assert.Equal(PerJobQuoteUsd, reservation.EstimatedProviderCostUsd);
                Assert.Equal(0m, reservation.ChargedAmount);
                Assert.Equal(PerJobQuoteUsd, reservations.Sum(ExposureUsd));
                Assert.True(reservations.Sum(ExposureUsd) <= UserLimitUsd);
                Assert.Equal(0, providerAttempts);
                Assert.Equal(0, factory.DocumentProvider.Calls);

                var publicFree = verification.ServiceProvider
                    .GetRequiredService<Microsoft.Extensions.Options.IOptions<Taslim.Api.Usage.PublicFreeTierPolicyOptions>>()
                    .Value;
                Assert.False(publicFree.Enabled);
                var charging = verification.ServiceProvider
                    .GetRequiredService<Microsoft.Extensions.Options.IOptions<BillingOptions>>()
                    .Value;
                Assert.False(charging.CustomerChargingEnabled);
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Pending_movie_and_ordinary_document_admission_share_one_cross_workspace_user_cap()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_movie_user_budget_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString)
                .Options;
            await using (var initialize = new TaslimDbContext(dbOptions))
                await initialize.Database.EnsureCreatedAsync();

            var requestGate = new TwoRequestGate();
            using var factory = new HttpUserBudgetApiFactory(scopedConnectionString, requestGate);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var documentWorkspaceId = await CreateSecondWorkspaceAsync(factory, auth.User.Id);
            var movie = await SeedApprovedMovieAsync(factory, auth.User.Id, auth.PersonalWorkspace.Id);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var documentRequest = CreateDocumentRequest(documentWorkspaceId, csrf.GetProperty("token").GetString()!);
            var movieRequest = CreateMovieRequest(auth.PersonalWorkspace.Id, movie, movie.ClipId);
            using var movieScope = factory.Services.CreateScope();
            var movieJobs = movieScope.ServiceProvider.GetRequiredService<IGenerationJobService>();

            var movieTask = Task.Run(async () =>
            {
                await requestGate.WaitAsync(CancellationToken.None);
                try
                {
                    var job = await movieJobs.CreatePendingMovieProductionAsync(
                        auth.User.Id, movieRequest, $"movie-budget-{Guid.NewGuid():N}",
                        cancellationToken: CancellationToken.None, requestId: $"movie-budget:{Guid.NewGuid():N}");
                    return new PendingMovieAdmission(job, null);
                }
                catch (GenerationJobValidationException exception)
                {
                    return new PendingMovieAdmission(null, exception.Code);
                }
            });
            var documentTask = client.SendAsync(documentRequest);
            await Task.WhenAll(movieTask, documentTask);
            var movieResult = await movieTask;
            using var documentResponse = await documentTask;

            string? documentErrorCode = null;
            if (documentResponse.StatusCode == HttpStatusCode.BadRequest)
            {
                var error = await documentResponse.Content.ReadFromJsonAsync<JsonElement>();
                documentErrorCode = error.GetProperty("error").GetProperty("code").GetString();
            }
            var documentAccepted = documentResponse.StatusCode == HttpStatusCode.Accepted;
            Assert.True(documentAccepted || documentErrorCode == "USER_COST_CAP_EXCEEDED");
            Assert.True(movieResult.Job is not null || movieResult.ErrorCode == "USER_COST_CAP_EXCEEDED");
            Assert.Equal(1, (documentAccepted ? 1 : 0) + (movieResult.Job is not null ? 1 : 0));

            if (movieResult.Job is not null)
            {
                using var links = factory.Services.CreateScope();
                await LinkDurableProductionRowsAsync(
                    links.ServiceProvider.GetRequiredService<TaslimDbContext>(), movie, movieResult.Job.Id, auth.User.Id);
                using var publisher = factory.Services.CreateScope();
                var published = await publisher.ServiceProvider.GetRequiredService<IGenerationJobService>()
                    .PublishPendingMovieProductionAsync(auth.User.Id, movieResult.Job.Id);
                Assert.NotNull(published);
                Assert.Equal(GenerationJobStatus.Queued, published!.Status);
            }

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var jobs = await db.GenerationJobs.AsNoTracking().Where(job => job.CreatedByUserId == auth.User.Id).ToListAsync();
            var reservations = await db.UsageTransactions.AsNoTracking().Where(row => row.UserId == auth.User.Id).ToListAsync();
            var providerAttempts = await db.GenerationProviderAttempts.AsNoTracking()
                .Where(attempt => attempt.GenerationJob.CreatedByUserId == auth.User.Id)
                .CountAsync();
            Assert.Single(jobs);
            Assert.Equal(GenerationJobStatus.Queued, jobs[0].Status);
            Assert.Equal(PerJobQuoteUsd, jobs[0].EstimatedProviderCostUsd);
            var reservation = Assert.Single(reservations);
            Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
            Assert.Equal(PerJobQuoteUsd, reservation.EstimatedProviderCostUsd);
            Assert.Equal(0m, reservation.ChargedAmount);
            Assert.Equal(PerJobQuoteUsd, reservations.Sum(ExposureUsd));
            Assert.True(reservations.Sum(ExposureUsd) <= UserLimitUsd);
            Assert.Equal(0, providerAttempts);
            Assert.Equal(0, factory.DocumentProvider.Calls);
            AssertSafetyFeaturesDisabled(verification.ServiceProvider);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    [DisposablePostgresFact]
    public async Task Concurrent_pending_movie_same_key_replay_keeps_one_reservation_through_publication()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"http_movie_replay_{Guid.NewGuid():N}";
        await CreateSchemaAsync(baseConnectionString, schema);
        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = schema,
                Pooling = false,
            }.ConnectionString;
            var dbOptions = new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString)
                .Options;
            await using (var initialize = new TaslimDbContext(dbOptions))
                await initialize.Database.EnsureCreatedAsync();

            var requestGate = new TwoRequestGate();
            using var factory = new HttpUserBudgetApiFactory(scopedConnectionString, requestGate);
            using var client = factory.CreateClient();
            var auth = await RegisterAsync(client);
            var movie = await SeedApprovedMovieAsync(factory, auth.User.Id, auth.PersonalWorkspace.Id);
            var request = CreateMovieRequest(auth.PersonalWorkspace.Id, movie, movie.ClipId);
            var idempotencyKey = $"movie-replay-{Guid.NewGuid():N}";

            Task<GenerationJob> SubmitAsync() => SubmitPendingMovieAfterGateAsync(
                factory, requestGate, auth.User.Id, request, idempotencyKey);
            var firstTask = SubmitAsync();
            var replayTask = SubmitAsync();
            await Task.WhenAll(firstTask, replayTask);
            var first = await firstTask;
            var replay = await replayTask;
            Assert.Equal(first.Id, replay.Id);
            Assert.Equal(GenerationJobStatus.Pending, first.Status);
            Assert.Equal(GenerationJobStatus.Pending, replay.Status);

            using (var beforePublish = factory.Services.CreateScope())
            {
                var db = beforePublish.ServiceProvider.GetRequiredService<TaslimDbContext>();
                Assert.Equal(1, await db.GenerationJobs.CountAsync(job => job.CreatedByUserId == auth.User.Id && job.IdempotencyKey == idempotencyKey));
                var reservation = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == first.Id);
                Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
                Assert.Equal(PerJobQuoteUsd, reservation.EstimatedProviderCostUsd);
                Assert.Equal(0m, reservation.ChargedAmount);
            }

            using (var links = factory.Services.CreateScope())
                await LinkDurableProductionRowsAsync(
                    links.ServiceProvider.GetRequiredService<TaslimDbContext>(), movie, first.Id, auth.User.Id);
            using (var publisher = factory.Services.CreateScope())
            {
                var published = await publisher.ServiceProvider.GetRequiredService<IGenerationJobService>()
                    .PublishPendingMovieProductionAsync(auth.User.Id, first.Id);
                Assert.NotNull(published);
                Assert.Equal(GenerationJobStatus.Queued, published!.Status);
            }

            using var verification = factory.Services.CreateScope();
            var verificationDb = verification.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.Equal(1, await verificationDb.GenerationJobs.CountAsync(job => job.CreatedByUserId == auth.User.Id));
            var durable = await verificationDb.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == first.Id);
            Assert.Equal(UsageTransactionStatus.Pending, durable.Status);
            Assert.Equal(PerJobQuoteUsd, durable.EstimatedProviderCostUsd);
            Assert.Equal(0m, durable.ChargedAmount);
            Assert.Equal(1, await verificationDb.UsageTransactions.CountAsync(row => row.UserId == auth.User.Id));
            Assert.Equal(0, await verificationDb.GenerationProviderAttempts.CountAsync(attempt => attempt.GenerationJob.CreatedByUserId == auth.User.Id));
            Assert.Equal(0, factory.DocumentProvider.Calls);
            AssertSafetyFeaturesDisabled(verification.ServiceProvider);
        }
        finally
        {
            await DropSchemaAsync(baseConnectionString, schema);
        }
    }

    private static async Task<GenerationJob> SubmitPendingMovieAfterGateAsync(
        HttpUserBudgetApiFactory factory,
        TwoRequestGate requestGate,
        Guid userId,
        CreateGenerationJobRequest request,
        string idempotencyKey)
    {
        await requestGate.WaitAsync(CancellationToken.None);
        using var scope = factory.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IGenerationJobService>();
        return await jobs.CreatePendingMovieProductionAsync(
            userId, request, idempotencyKey,
            cancellationToken: CancellationToken.None, requestId: $"movie-replay:{Guid.NewGuid():N}");
    }

    private static async Task<ApprovedMovieFixture> SeedApprovedMovieAsync(
        HttpUserBudgetApiFactory factory,
        Guid userId,
        Guid workspaceId)
    {
        var fixture = new ApprovedMovieFixture(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var now = DateTime.UtcNow;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var project = new MovieProject
        {
            Id = fixture.MovieProjectId,
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            Title = "Atomic Movie budget test",
            Description = "Synthetic provider-free approved-render fixture.",
            DurationSeconds = 8,
            CreatedAt = now,
            UpdatedAt = now,
            Guide = new MovieContinuityGuide { Id = Guid.NewGuid(), UpdatedAt = now },
        };
        var scene = new MovieScene
        {
            Id = fixture.SceneId,
            MovieProjectId = fixture.MovieProjectId,
            Sequence = 1,
            Title = "Synthetic scene",
            Summary = "Budget admission fixture.",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var shot = new MovieShot
        {
            Id = fixture.ShotId,
            MovieSceneId = fixture.SceneId,
            Sequence = 1,
            Description = "Synthetic approved shot.",
            ProductionStage = MovieProductionStages.ShotPlan,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var source = new MovieProductionVersion
        {
            Id = fixture.SourceVersionId,
            MovieShotId = fixture.ShotId,
            VersionNumber = 1,
            Stage = MovieProductionStages.ApprovedKeyframe,
            Status = MovieProductionVersionStatuses.Approved,
            CompositionJson = "{}",
            CreatedByUserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var clip = new MovieClip
        {
            Id = fixture.ClipId,
            MovieProjectId = fixture.MovieProjectId,
            MovieSceneId = fixture.SceneId,
            MovieShotId = fixture.ShotId,
            Status = MovieClipStatuses.Queued,
            DurationSeconds = 8,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AddRange(project, scene, shot, source, clip);
        await db.SaveChangesAsync();
        return fixture;
    }

    private static CreateGenerationJobRequest CreateMovieRequest(
        Guid workspaceId,
        ApprovedMovieFixture movie,
        Guid clipId)
    {
        var movieEstimate = new MovieGenerationCostEstimate(
            MovieGenerationCostEstimateStates.Estimated,
            PerJobQuoteUsd,
            PerJobQuoteUsd,
            UsageCurrencies.Usd,
            null,
            null,
            null,
            []);
        var input = new MovieGenerationInput(
            MovieStudioOperations.SceneClip,
            movie.MovieProjectId,
            clipId,
            movie.SceneId,
            movie.ShotId,
            "Synthetic approved render",
            8,
            "16:9",
            "cinematic",
            "en",
            null,
            "{}",
            "{}",
            "{}",
            SourceProductionVersionId: movie.SourceVersionId);
        return new CreateGenerationJobRequest
        {
            WorkspaceId = workspaceId,
            JobType = GenerationJobTypes.MovieClipGenerate,
            Title = "Synthetic approved render",
            InputJson = JsonSerializer.Serialize(input),
            EstimatedProviderCostUsd = PerJobQuoteUsd,
            InternalCostEstimate = movieEstimate.ToGenerationCostEstimate(),
            InternalCostEstimateJson = movieEstimate.ToJson(),
            ConfirmationAccepted = true,
        };
    }

    private static async Task LinkDurableProductionRowsAsync(
        TaslimDbContext db,
        ApprovedMovieFixture movie,
        Guid jobId,
        Guid userId)
    {
        var now = DateTime.UtcNow;
        var clip = await db.MovieClips.SingleAsync(item => item.Id == movie.ClipId);
        clip.GenerationJobId = jobId;
        clip.Status = MovieClipStatuses.Queued;
        clip.UpdatedAt = now;
        var version = new MovieProductionVersion
        {
            Id = Guid.NewGuid(),
            MovieShotId = movie.ShotId,
            VersionNumber = 2,
            Stage = MovieProductionStages.ProductionRender,
            Status = MovieProductionVersionStatuses.PendingApproval,
            CompositionJson = "{}",
            SourceVersionId = movie.SourceVersionId,
            GenerationJobId = jobId,
            CreatedByUserId = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MovieProductionVersions.Add(version);
        db.MovieProductionStageTransitions.Add(new MovieProductionStageTransition
        {
            Id = Guid.NewGuid(),
            MovieShotId = movie.ShotId,
            MovieProductionVersionId = version.Id,
            FromStage = MovieProductionStages.ShotPlan,
            ToStage = MovieProductionStages.ProductionRender,
            EventType = "created",
            SourceVersionId = movie.SourceVersionId,
            GenerationJobId = jobId,
            ActorUserId = userId,
            CreatedAt = now,
            MetadataJson = "{}",
        });
        await db.SaveChangesAsync();
    }

    private static void AssertSafetyFeaturesDisabled(IServiceProvider services)
    {
        var publicFree = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PublicFreeTierPolicyOptions>>().Value;
        Assert.False(publicFree.Enabled);
        var billing = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BillingOptions>>().Value;
        Assert.False(billing.CustomerChargingEnabled);
    }

    private sealed record PendingMovieAdmission(GenerationJob? Job, string? ErrorCode);
    private sealed record ApprovedMovieFixture(Guid MovieProjectId, Guid SceneId, Guid ShotId, Guid SourceVersionId, Guid ClipId);

    private static decimal ExposureUsd(UsageTransaction row) => row.Status == UsageTransactionStatus.Pending
        ? row.EstimatedProviderCostUsd ?? 0m
        : row.ProviderCostKnown && row.Status is UsageTransactionStatus.Completed or UsageTransactionStatus.Failed or UsageTransactionStatus.Refunded
            ? row.ProviderCostUsd
            : 0m;

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register");
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString()!);
        request.Content = JsonContent.Create(new
        {
            displayName = "HTTP User Budget Test",
            email = $"http-user-budget-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<Guid> CreateSecondWorkspaceAsync(HttpUserBudgetApiFactory factory, Guid userId)
    {
        var workspaceId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId,
            Name = "HTTP budget second workspace",
            Slug = $"http-budget-{workspaceId:N}",
            Type = WorkspaceType.Business,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.WorkspaceMembers.Add(new WorkspaceMember
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            UserId = userId,
            Role = WorkspaceRole.Owner,
            JoinedAt = now,
        });
        await db.SaveChangesAsync();
        return workspaceId;
    }

    private static HttpRequestMessage CreateDocumentRequest(Guid workspaceId, string csrfToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/document-generation/jobs");
        request.Headers.Add("X-CSRF-TOKEN", csrfToken);
        request.Headers.Add("Idempotency-Key", $"http-budget-{Guid.NewGuid():N}");
        request.Content = JsonContent.Create(new
        {
            workspaceId,
            title = "Synthetic budget quote",
            description = "Create a short synthetic business report for budget admission testing.",
            documentType = "report",
            length = "standard",
            tone = "professional",
            language = "en",
            outputFormat = "pdf",
            attachmentIds = Array.Empty<Guid>(),
        });
        return request;
    }

    private static async Task CreateSchemaAsync(string connectionString, string schema)
    {
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA \"{schema}\"";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropSchemaAsync(string connectionString, string schema)
    {
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
        await command.ExecuteNonQueryAsync();
    }

    private sealed class HttpUserBudgetApiFactory(string connectionString, TwoRequestGate requestGate) : GenerationJobsApiFactory
    {
        public CountingDocumentProvider DocumentProvider { get; } = new();
        protected override bool WorkerEnabled => false;
        protected override bool DocumentEnabled => true;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Database:ApplyMigrations", "false");
            builder.UseSetting("Billing:CustomerChargingEnabled", "false");
            builder.UseSetting("PublicFreeTier:Enabled", "false");
            builder.UseSetting("UsageControls:GuardrailsEnabled", "true");
            builder.UseSetting("UsageControls:RejectUnknownEstimates", "true");
            builder.UseSetting("GenerationBudget:Enabled", "true");
            builder.UseSetting("GenerationBudget:RejectUnknownEstimates", "true");
            builder.UseSetting("GenerationBudget:UserEstimatedCostCeilingUsd", UserLimitUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("DocumentGeneration:MaxOutputTokens", "4000");
            // This trusted server option yields exactly $0.60 at the configured 4,000-token bound.
            // The client cannot provide or override this estimate.
            builder.UseSetting("DocumentGeneration:EstimatedOutputUsdPer1KTokens", "0.15");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TaslimDbContext>>();
                services.AddDbContext<TaslimDbContext>(options => options.UseNpgsql(connectionString));
                services.RemoveAll<IDocumentGenerationProvider>();
                services.AddSingleton<IDocumentGenerationProvider>(DocumentProvider);
                services.AddSingleton(requestGate);
                services.AddSingleton<IStartupFilter, TwoRequestGateStartupFilter>();
            });
        }
    }

    private sealed class CountingDocumentProvider : IDocumentGenerationProvider
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public Task<DocumentProviderResult> GenerateAsync(
            DocumentGenerationPrompt prompt,
            DocumentGenerationOptions options,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref calls);
            var draft = new DocumentDraft
            {
                Title = "Synthetic document",
                Summary = "Provider-free admission fixture.",
                Sections = [new DocumentSection
                {
                    Heading = "Summary",
                    Blocks = [new DocumentBlock { Type = DocumentBlockTypes.Paragraph, Text = "Synthetic output." }],
                }],
            };
            var usage = new AiUsageMetadata("fixture", "fixture", 1, null, 1, 0m, 0m, 1, "completed", true);
            return Task.FromResult(new DocumentProviderResult(draft, usage));
        }
    }

    private sealed class TwoRequestGate
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref arrivals) == 2)
                released.TrySetResult();
            await released.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        }
    }

    private sealed class TwoRequestGateStartupFilter(TwoRequestGate gate) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (HttpMethods.IsPost(context.Request.Method)
                    && string.Equals(context.Request.Path, "/api/document-generation/jobs", StringComparison.OrdinalIgnoreCase))
                    await gate.WaitAsync(context.RequestAborted);
                await nextMiddleware();
            });
            next(app);
        };
    }
}
