using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Data.Common;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MovieDirectorScenePlanningTests : IClassFixture<ScenePlanApiFactory>
{
    private readonly ScenePlanApiFactory factory;

    public MovieDirectorScenePlanningTests(ScenePlanApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<Taslim.Api.Persistence.TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Grounded_thirty_second_scene_plan_is_reviewable_and_apply_is_explicit()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Scene Plan Owner");
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id);
        await CreateCharacter(client, movie.Project.Id);
        await CreateStory(client, movie.Project.Id);
        await LockGuide(client, movie.Project.Id);

        var proposal = await SendWithCsrf<DirectorProposalResponse>(client, HttpMethod.Post, $"/api/movie-director/projects/{movie.Project.Id}/proposals", new
        {
            scenePlanAction = DirectorScenePlanActionTypes.PlanScenes,
            requestedQuality = DirectorQualityLevels.Standard,
        });

        Assert.Equal(DirectorProposalStatuses.PendingApproval, proposal.Proposal.Status);
        Assert.Equal(DirectorActionTypes.ScenePlanning, proposal.Proposal.Actions.Single().ActionType);
        Assert.NotNull(proposal.Proposal.ScenePlan);
        Assert.Equal(30, proposal.Proposal.ScenePlan!.TargetDurationSeconds);
        Assert.Equal(30, proposal.Proposal.ScenePlan.TotalEstimatedDurationSeconds);
        Assert.InRange(proposal.Proposal.ScenePlan.Scenes.Count, 1, 6);
        Assert.Contains(proposal.Proposal.ScenePlan.Scenes, item => item.ParticipatingCharacters.Contains("Mara"));
        Assert.Empty((await client.GetFromJsonAsync<MovieStudioProjectDto>($"/api/movie-studio/projects/{movie.Project.Id}"))!.Scenes);

        var approved = await SendWithCsrf<DirectorProposalDto>(client, HttpMethod.Post, $"/api/movie-director/proposals/{proposal.Proposal.Id}/approve", null);
        Assert.Equal(DirectorProposalStatuses.Approved, approved.Status);
        Assert.Equal(DirectorActionStatuses.Ready, approved.Actions.Single().Status);
        Assert.Empty((await client.GetFromJsonAsync<MovieStudioProjectDto>($"/api/movie-studio/projects/{movie.Project.Id}"))!.Scenes);

        var applied = await SendWithCsrf<DirectorActionExecutionResponse>(client, HttpMethod.Post, $"/api/movie-director/actions/{approved.Actions.Single().Id}/execute", null);
        Assert.Equal(DirectorActionStatuses.Succeeded, applied.Action.Status);
        Assert.Contains("applied", applied.Result.SafeMessage, StringComparison.OrdinalIgnoreCase);

        var after = await client.GetFromJsonAsync<MovieStudioProjectDto>($"/api/movie-studio/projects/{movie.Project.Id}");
        Assert.NotNull(after);
        Assert.Equal(3, after.Scenes.Count);
        Assert.Equal(30, after.Scenes.Sum(item => item.DurationSeconds ?? 0));
        Assert.Contains(after.Scenes, item => item.Title == "Seed at Dawn");
    }

    [Fact]
    public async Task Scene_plan_requires_workspace_authorization()
    {
        using var owner = factory.CreateClient();
        var auth = await Register(owner, "Private Scene Plan Owner");
        var movie = await CreateMovie(owner, auth.PersonalWorkspace.Id);
        await CreateStory(owner, movie.Project.Id);
        await LockGuide(owner, movie.Project.Id);

        using var outsider = factory.CreateClient();
        await Register(outsider, "Scene Plan Outsider");
        var response = await SendWithCsrf(outsider, HttpMethod.Post, $"/api/movie-director/projects/{movie.Project.Id}/proposals", new { scenePlanAction = DirectorScenePlanActionTypes.PlanScenes });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Stale_scene_plan_is_rejected_at_apply_without_creating_scenes()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Stale Scene Plan Owner");
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id);
        await CreateCharacter(client, movie.Project.Id);
        await CreateStory(client, movie.Project.Id);
        await LockGuide(client, movie.Project.Id);
        var proposal = await SendWithCsrf<DirectorProposalResponse>(client, HttpMethod.Post, $"/api/movie-director/projects/{movie.Project.Id}/proposals", new { scenePlanAction = DirectorScenePlanActionTypes.PlanScenes });
        var approved = await SendWithCsrf<DirectorProposalDto>(client, HttpMethod.Post, $"/api/movie-director/proposals/{proposal.Proposal.Id}/approve", null);

        await SendWithCsrf<MovieStoryDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{movie.Project.Id}/story/revisions", new
        {
            premise = "The last seed waits under a changed sky.", logline = "Mara protects the last seed after the guide changes.", synopsis = "The last seed becomes a public choice.", treatment = "Mara carries the last seed through the changed riverbed.", authorship = MovieStoryAuthorship.Human, scenes = Array.Empty<object>(),
        });

        var applied = await SendWithCsrf<DirectorActionExecutionResponse>(client, HttpMethod.Post, $"/api/movie-director/actions/{approved.Actions.Single().Id}/execute", null);
        Assert.Equal(DirectorActionStatuses.Failed, applied.Action.Status);
        Assert.Equal("DIRECTOR_SCENE_PLAN_STALE", applied.Action.FailureCode);
        Assert.Empty((await client.GetFromJsonAsync<MovieStudioProjectDto>($"/api/movie-studio/projects/{movie.Project.Id}"))!.Scenes);
    }

    [DisposablePostgresFact]
    public async Task PostgreSql_claim_revalidates_current_context_and_authorization_in_one_transaction()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"director_claim_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(baseConnectionString);
        await admin.OpenAsync();
        await using (var create = admin.CreateCommand())
        {
            create.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await create.ExecuteNonQueryAsync();
        }

        var scopedConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            SearchPath = schema,
            Pooling = false,
        }.ConnectionString;
        try
        {
            await using (var bootstrap = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>()
                .UseNpgsql(scopedConnectionString).Options))
                await bootstrap.Database.EnsureCreatedAsync();

            var gate = new PostgreSqlDirectorClaimGate();
            using var postgresFactory = new PostgreSqlScenePlanApiFactory(scopedConnectionString, gate);
            using var client = postgresFactory.CreateClient();

            // Normal execution proves that the current authorization/context reads and the
            // action CAS run on the exact same open PostgreSQL transaction and connection.
            var (_, claimProjectId, claimActionId) = await CreateApprovedPostgresScenePlanAsync(client, "Atomic claim transaction");
            var successfulGate = gate.ArmNextTransactionalRead();
            var successfulExecutionTask = SendWithCsrf(client, HttpMethod.Post, $"/api/movie-director/actions/{claimActionId}/execute", null);
            await successfulGate.WaitUntilBlockedAsync(TimeSpan.FromSeconds(30));
            await using (var independent = new NpgsqlConnection(scopedConnectionString))
            {
                await independent.OpenAsync();
                Assert.NotSame(successfulGate.ValidationConnection, independent);
                successfulGate.Release();
                using var response = await successfulExecutionTask;
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var result = (await response.Content.ReadFromJsonAsync<DirectorActionExecutionResponse>())!;
                Assert.Equal(DirectorActionStatuses.Succeeded, result.Action.Status);
                Assert.True(successfulGate.ValidationAndClaimUsedSameOpenTransactionAndConnection);
            }

            // A synthetic Movie edit committed on an independent connection while the claim
            // transaction is paused must be visible to its in-transaction freshness check.
            var (_, staleProjectId, staleActionId) = await CreateApprovedPostgresScenePlanAsync(client, "Concurrent context change");
            var staleGate = gate.ArmNextTransactionalRead();
            var staleExecutionTask = SendWithCsrf(client, HttpMethod.Post, $"/api/movie-director/actions/{staleActionId}/execute", null);
            await staleGate.WaitUntilBlockedAsync(TimeSpan.FromSeconds(30));
            await using (var editor = new NpgsqlConnection(scopedConnectionString))
            {
                await editor.OpenAsync();
                Assert.NotSame(staleGate.ValidationConnection, editor);
                await using var mutation = await editor.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                await using var readsClaim = editor.CreateCommand();
                readsClaim.Transaction = mutation;
                readsClaim.CommandText = "SELECT \"Status\" FROM \"DirectorActions\" WHERE \"Id\" = @id";
                readsClaim.Parameters.AddWithValue("id", staleActionId);
                Assert.NotNull(await readsClaim.ExecuteScalarAsync());
                await using var update = editor.CreateCommand();
                update.Transaction = mutation;
                update.CommandText = "UPDATE \"MovieProjects\" SET \"Description\" = @description WHERE \"Id\" = @id";
                update.Parameters.AddWithValue("description", "A synthetic project-context mutation committed during claim validation.");
                update.Parameters.AddWithValue("id", staleProjectId);
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
                await mutation.CommitAsync();
                staleGate.Release();
                using var response = await staleExecutionTask;
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var result = (await response.Content.ReadFromJsonAsync<DirectorActionExecutionResponse>())!;
                Assert.Equal(DirectorActionStatuses.Failed, result.Action.Status);
                Assert.Equal("DIRECTOR_SCENE_PLAN_STALE", result.Action.FailureCode);
            }

            using (var verifyScope = postgresFactory.Services.CreateScope())
            {
                var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var stale = await verifyDb.DirectorActions.AsNoTracking().Include(item => item.Proposal)
                    .SingleAsync(item => item.Id == staleActionId);
                Assert.Equal(DirectorActionStatuses.Failed, stale.Status);
                Assert.Equal(DirectorProposalStatuses.Expired, stale.Proposal.Status);
                Assert.Equal(1, await verifyDb.DirectorActionResults.CountAsync(item => item.DirectorActionId == staleActionId));
                Assert.Equal(1, await verifyDb.DirectorHistoryEvents.CountAsync(item => item.DirectorActionId == staleActionId && item.EventType == DirectorHistoryEventTypes.ActionFailed));
                Assert.False(await verifyDb.DirectorHistoryEvents.AnyAsync(item => item.DirectorActionId == staleActionId && item.EventType == DirectorHistoryEventTypes.ActionStarted));
            }

            // Revoke current project permission on a second PostgreSQL connection while
            // the transaction is paused. Its earlier route check must not authorize a claim.
            var (revokedAuth, revokedProjectId, revokedActionId) = await CreateApprovedPostgresScenePlanAsync(client, "Concurrent authorization revocation");
            var revokeGate = gate.ArmNextTransactionalRead(pauseBeforeFirstRead: true);
            var revokedExecutionTask = SendWithCsrf(client, HttpMethod.Post, $"/api/movie-director/actions/{revokedActionId}/execute", null);
            await revokeGate.WaitUntilBlockedAsync(TimeSpan.FromSeconds(30));
            await using (var revoker = new NpgsqlConnection(scopedConnectionString))
            {
                await revoker.OpenAsync();
                Assert.NotSame(revokeGate.ValidationConnection, revoker);
                await using var mutation = await revoker.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                await using var readsClaim = revoker.CreateCommand();
                readsClaim.Transaction = mutation;
                readsClaim.CommandText = "SELECT \"Status\" FROM \"DirectorActions\" WHERE \"Id\" = @id";
                readsClaim.Parameters.AddWithValue("id", revokedActionId);
                Assert.NotNull(await readsClaim.ExecuteScalarAsync());
                await using var update = revoker.CreateCommand();
                update.Transaction = mutation;
                update.CommandText = "UPDATE \"MovieTeamMembers\" SET \"IsProjectOwner\" = FALSE, \"Role\" = 'Writer' WHERE \"MovieProjectId\" = @projectId AND \"UserId\" = @userId";
                update.Parameters.AddWithValue("projectId", revokedProjectId);
                update.Parameters.AddWithValue("userId", revokedAuth.User.Id);
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
                await mutation.CommitAsync();
                revokeGate.Release();
                using var response = await revokedExecutionTask;
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            using (var verifyScope = postgresFactory.Services.CreateScope())
            {
                var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
                var revoked = await verifyDb.DirectorActions.AsNoTracking().Include(item => item.Proposal)
                    .SingleAsync(item => item.Id == revokedActionId);
                Assert.Equal(DirectorActionStatuses.Ready, revoked.Status);
                Assert.Equal(DirectorProposalStatuses.Approved, revoked.Proposal.Status);
                Assert.False(await verifyDb.DirectorActionResults.AnyAsync(item => item.DirectorActionId == revokedActionId));
                Assert.False(await verifyDb.DirectorHistoryEvents.AnyAsync(item => item.DirectorActionId == revokedActionId && item.EventType == DirectorHistoryEventTypes.ActionStarted));
            }
        }
        finally
        {
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Concurrent_director_execution_claims_an_approved_action_only_once()
    {
        using var client = factory.CreateClient();
        var auth = await Register(client, "Concurrent Scene Plan Owner");
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id);
        await CreateCharacter(client, movie.Project.Id);
        await CreateStory(client, movie.Project.Id);
        await LockGuide(client, movie.Project.Id);
        var proposal = await SendWithCsrf<DirectorProposalResponse>(client, HttpMethod.Post, $"/api/movie-director/projects/{movie.Project.Id}/proposals", new { scenePlanAction = DirectorScenePlanActionTypes.PlanScenes });
        var approved = await SendWithCsrf<DirectorProposalDto>(client, HttpMethod.Post, $"/api/movie-director/proposals/{proposal.Proposal.Id}/approve", null);
        var actionId = approved.Actions.Single().Id;

        var claims = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            return await MovieDirectorService.TryClaimReadyActionAsync(db, actionId, DateTime.UtcNow, CancellationToken.None);
        }));

        Assert.Single(claims, claimed => claimed);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var storedAction = await verifyDb.DirectorActions.AsNoTracking().SingleAsync(item => item.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Running, storedAction.Status);
        Assert.NotNull(storedAction.StartedAt);
    }

    [Fact]
    public async Task An_orphaned_running_director_action_is_reconciled_to_a_terminal_failure_only_once()
    {
        using var client = factory.CreateClient();
        var actionId = await CreateApprovedScenePlanActionAsync(client, "Orphaned Claim Owner");
        var orphanedAt = DateTime.UtcNow - MovieDirectorService.RunningActionGrace - TimeSpan.FromMinutes(1);
        using (var claimScope = factory.Services.CreateScope())
            Assert.True(await MovieDirectorService.TryClaimReadyActionAsync(claimScope.ServiceProvider.GetRequiredService<TaslimDbContext>(), actionId, orphanedAt, CancellationToken.None));

        using (var recoverScope = factory.Services.CreateScope())
            Assert.True(await MovieDirectorService.TryRecoverStaleRunningActionAsync(recoverScope.ServiceProvider.GetRequiredService<TaslimDbContext>(), actionId, DateTime.UtcNow, CancellationToken.None));

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var stored = await db.DirectorActions.AsNoTracking().SingleAsync(item => item.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Failed, stored.Status);
        Assert.Equal(MovieDirectorService.InterruptedFailureCode, stored.FailureCode);
        Assert.NotNull(stored.CompletedAt);
        Assert.Equal(1, await db.DirectorActionResults.AsNoTracking().CountAsync(item => item.DirectorActionId == actionId));
        Assert.Equal(1, await db.DirectorHistoryEvents.AsNoTracking().CountAsync(item => item.DirectorActionId == actionId && item.EventType == DirectorHistoryEventTypes.ActionFailed));

        // Reconciling a second time must not settle the action again or duplicate its evidence trail.
        using (var repeatScope = factory.Services.CreateScope())
            Assert.False(await MovieDirectorService.TryRecoverStaleRunningActionAsync(repeatScope.ServiceProvider.GetRequiredService<TaslimDbContext>(), actionId, DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(1, await db.DirectorActionResults.AsNoTracking().CountAsync(item => item.DirectorActionId == actionId));
    }

    [Fact]
    public async Task A_late_executor_cannot_overwrite_the_recovery_result_or_add_a_second_terminal_event()
    {
        using var client = factory.CreateClient();
        var actionId = await CreateApprovedScenePlanActionAsync(client, "Late Director Executor");
        var now = DateTime.UtcNow;
        using var executorScope = factory.Services.CreateScope();
        var executorDb = executorScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.True(await MovieDirectorService.TryClaimReadyActionAsync(executorDb, actionId,
            now - MovieDirectorService.RunningActionGrace - TimeSpan.FromMinutes(1), CancellationToken.None));
        var runningAction = await executorDb.DirectorActions.SingleAsync(action => action.Id == actionId);

        using var recoveryScope = factory.Services.CreateScope();
        var recoveryDb = recoveryScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.True(await MovieDirectorService.TryRecoverStaleRunningActionAsync(recoveryDb, actionId, now, CancellationToken.None));
        var recovered = await recoveryDb.DirectorActionResults.AsNoTracking().SingleAsync(result => result.DirectorActionId == actionId);

        var late = new DirectorActionResult
        {
            Id = Guid.NewGuid(), DirectorActionId = actionId, Status = DirectorActionStatuses.Succeeded,
            SafeMessage = "Finished after recovery.", CreatedAt = now.AddSeconds(1),
        };
        Assert.False(await MovieDirectorService.TrySettleDirectorActionAsync(executorDb, runningAction,
            DirectorActionStatuses.Running, late, null, CancellationToken.None));
        await executorDb.SaveChangesAsync();

        var stored = await recoveryDb.DirectorActions.AsNoTracking().SingleAsync(action => action.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Failed, stored.Status);
        Assert.Equal(MovieDirectorService.InterruptedFailureCode, stored.FailureCode);
        Assert.Equal(now, stored.CompletedAt);
        var onlyResult = await recoveryDb.DirectorActionResults.AsNoTracking().SingleAsync(result => result.DirectorActionId == actionId);
        Assert.Equal(recovered.Id, onlyResult.Id);
        Assert.Equal(DirectorActionStatuses.Failed, onlyResult.Status);
        var terminal = await recoveryDb.DirectorHistoryEvents.AsNoTracking().SingleAsync(item => item.DirectorActionId == actionId &&
            (item.EventType == DirectorHistoryEventTypes.ActionFailed || item.EventType == DirectorHistoryEventTypes.ActionSucceeded));
        Assert.Equal(DirectorHistoryEventTypes.ActionFailed, terminal.EventType);
    }

    [Fact]
    public async Task A_stale_ready_validation_cannot_fail_another_executors_claim()
    {
        using var client = factory.CreateClient();
        var actionId = await CreateApprovedScenePlanActionAsync(client, "Concurrent Director Validator");
        using var validatorScope = factory.Services.CreateScope();
        var validatorDb = validatorScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var previouslyReady = await validatorDb.DirectorActions.Include(action => action.Proposal).SingleAsync(action => action.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Ready, previouslyReady.Status);

        using var executorScope = factory.Services.CreateScope();
        var executorDb = executorScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.True(await MovieDirectorService.TryClaimReadyActionAsync(executorDb, actionId, DateTime.UtcNow, CancellationToken.None));
        var stale = new DirectorActionResult
        {
            Id = Guid.NewGuid(), DirectorActionId = actionId, Status = DirectorActionStatuses.Failed,
            SafeMessage = "Stale pre-claim validation.", CreatedAt = DateTime.UtcNow,
        };
        Assert.False(await MovieDirectorService.TrySettleDirectorActionAsync(validatorDb, previouslyReady,
            DirectorActionStatuses.Ready, stale, "DIRECTOR_SCENE_PLAN_STALE", CancellationToken.None, expireProposal: true));
        await validatorDb.SaveChangesAsync();
        var proposalStatus = await executorDb.DirectorProposals.Where(item => item.Id == previouslyReady.DirectorProposalId)
            .Select(item => item.Status).SingleAsync();
        Assert.Equal(DirectorProposalStatuses.Approved, proposalStatus);
        Assert.False(await executorDb.DirectorHistoryEvents.AnyAsync(item => item.DirectorProposalId == previouslyReady.DirectorProposalId &&
            item.EventType == DirectorHistoryEventTypes.ProposalExpired));
        var claimed = await executorDb.DirectorActions.SingleAsync(action => action.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Running, claimed.Status);
        Assert.Null(claimed.FailureCode);
        Assert.Null(claimed.CompletedAt);
        Assert.False(await executorDb.DirectorActionResults.AnyAsync(result => result.DirectorActionId == actionId));

        var completed = new DirectorActionResult
        {
            Id = Guid.NewGuid(), DirectorActionId = actionId, Status = DirectorActionStatuses.Succeeded,
            SafeMessage = "Completed by the executor that claimed the action.", CreatedAt = DateTime.UtcNow,
        };
        Assert.True(await MovieDirectorService.TrySettleDirectorActionAsync(executorDb, claimed,
            DirectorActionStatuses.Running, completed, null, CancellationToken.None));

        var stored = await validatorDb.DirectorActions.AsNoTracking().SingleAsync(action => action.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Succeeded, stored.Status);
        Assert.Null(stored.FailureCode);
        var onlyResult = await validatorDb.DirectorActionResults.AsNoTracking().SingleAsync(result => result.DirectorActionId == actionId);
        Assert.Equal(completed.Id, onlyResult.Id);
        var terminal = await validatorDb.DirectorHistoryEvents.AsNoTracking().SingleAsync(item => item.DirectorActionId == actionId &&
            (item.EventType == DirectorHistoryEventTypes.ActionFailed || item.EventType == DirectorHistoryEventTypes.ActionSucceeded));
        Assert.Equal(DirectorHistoryEventTypes.ActionSucceeded, terminal.EventType);
    }

    [Fact]
    public async Task Interrupted_action_recovery_can_retry_after_its_history_write_fails()
    {
        using var client = factory.CreateClient();
        var actionId = await CreateApprovedScenePlanActionAsync(client, "Director Recovery History Owner");
        var now = DateTime.UtcNow;
        var startedAt = now - MovieDirectorService.RunningActionGrace - TimeSpan.FromMinutes(1);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            Assert.True(await MovieDirectorService.TryClaimReadyActionAsync(db, actionId, startedAt, CancellationToken.None));
            var writeFailure = new InvalidOperationException("Simulated failure persisting the recovery records.");
            db.SavingChanges += (_, _) => throw writeFailure;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                MovieDirectorService.TryRecoverStaleRunningActionAsync(db, actionId, now, CancellationToken.None));
            Assert.Same(writeFailure, error);
        }

        using var verifyScope = factory.Services.CreateScope();
        var verify = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var action = await verify.DirectorActions.AsNoTracking().SingleAsync(item => item.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Running, action.Status);
        Assert.Null(action.CompletedAt);
        Assert.Null(action.FailureCode);
        var results = verify.DirectorActionResults.Where(item => item.DirectorActionId == actionId);
        var failures = verify.DirectorHistoryEvents.Where(item => item.DirectorActionId == actionId && item.EventType == DirectorHistoryEventTypes.ActionFailed);
        Assert.False(await results.AnyAsync());
        Assert.False(await failures.AnyAsync());

        Assert.True(await MovieDirectorService.TryRecoverStaleRunningActionAsync(verify, actionId, now, CancellationToken.None));
        Assert.Equal(1, await results.CountAsync());
        Assert.Equal(1, await failures.CountAsync());
    }

    [Fact]
    public async Task A_running_director_action_owned_by_a_live_claim_is_never_reconciled()
    {
        using var client = factory.CreateClient();
        var actionId = await CreateApprovedScenePlanActionAsync(client, "Live Claim Owner");
        using (var claimScope = factory.Services.CreateScope())
            Assert.True(await MovieDirectorService.TryClaimReadyActionAsync(claimScope.ServiceProvider.GetRequiredService<TaslimDbContext>(), actionId, DateTime.UtcNow, CancellationToken.None));

        using (var recoverScope = factory.Services.CreateScope())
            Assert.False(await MovieDirectorService.TryRecoverStaleRunningActionAsync(recoverScope.ServiceProvider.GetRequiredService<TaslimDbContext>(), actionId, DateTime.UtcNow, CancellationToken.None));

        using var retry = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-director/actions/{actionId}/execute", null);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        var response = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("DIRECTOR_ACTION_ALREADY_RUNNING", response.GetProperty("error").GetProperty("code").GetString());

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var stored = await db.DirectorActions.AsNoTracking().SingleAsync(item => item.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Running, stored.Status);
        Assert.Null(stored.CompletedAt);
        Assert.Equal(0, await db.DirectorActionResults.AsNoTracking().CountAsync(item => item.DirectorActionId == actionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approving_a_legacy_pending_proposal_only_readies_its_pending_actions(bool recoverBeforeApproval)
    {
        using var client = factory.CreateClient();
        var actionId = await CreateApprovedScenePlanActionAsync(client, "Mixed Director Action Owner");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var now = DateTime.UtcNow;
        var startedAt = recoverBeforeApproval ? now - MovieDirectorService.RunningActionGrace - TimeSpan.FromMinutes(1) : now;
        Assert.True(await MovieDirectorService.TryClaimReadyActionAsync(db, actionId, startedAt, CancellationToken.None));
        if (recoverBeforeApproval)
            Assert.True(await MovieDirectorService.TryRecoverStaleRunningActionAsync(db, actionId, now, CancellationToken.None));

        var previous = await db.DirectorActions.AsNoTracking().SingleAsync(action => action.Id == actionId);
        var proposal = await db.DirectorProposals.SingleAsync(item => item.Id == previous.DirectorProposalId);
        proposal.Status = DirectorProposalStatuses.PendingApproval;
        proposal.ApprovedAt = null;
        var pending = new DirectorAction
        {
            Id = Guid.NewGuid(), WorkspaceId = previous.WorkspaceId, MovieProjectId = previous.MovieProjectId,
            DirectorProposalId = proposal.Id, ActionType = previous.ActionType, PayloadJson = previous.PayloadJson,
            Status = DirectorActionStatuses.PendingApproval, CreatedAt = now,
        };
        db.DirectorActions.Add(pending);
        await db.SaveChangesAsync();

        var approved = await SendWithCsrf<DirectorProposalDto>(client, HttpMethod.Post, $"/api/movie-director/proposals/{proposal.Id}/approve", null);
        Assert.Equal(DirectorProposalStatuses.Approved, approved.Status);
        Assert.Equal(previous.Status, approved.Actions.Single(action => action.Id == actionId).Status);
        Assert.Equal(DirectorActionStatuses.Ready, approved.Actions.Single(action => action.Id == pending.Id).Status);
        using var repeatExecution = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-director/actions/{actionId}/execute", null);
        Assert.Equal(HttpStatusCode.Conflict, repeatExecution.StatusCode);

        var stored = await db.DirectorActions.AsNoTracking().SingleAsync(action => action.Id == actionId);
        Assert.Equal(previous.Status, stored.Status);
        Assert.Equal(previous.StartedAt, stored.StartedAt);
        Assert.Equal(previous.ApprovedAt, stored.ApprovedAt);
        Assert.Equal(previous.CompletedAt, stored.CompletedAt);
        Assert.Equal(previous.FailureCode, stored.FailureCode);
        var readyEvents = db.DirectorHistoryEvents.Where(item => item.EventType == DirectorHistoryEventTypes.ActionReady);
        Assert.Equal(1, await readyEvents.CountAsync(item => item.DirectorActionId == actionId));
        Assert.Equal(1, await readyEvents.CountAsync(item => item.DirectorActionId == pending.Id));
        Assert.Equal(recoverBeforeApproval ? 1 : 0, await db.DirectorActionResults.CountAsync(result => result.DirectorActionId == actionId));
    }

    [Fact]
    public async Task A_running_director_action_without_a_start_timestamp_is_recoverable()
    {
        using var client = factory.CreateClient();
        var actionId = await CreateApprovedScenePlanActionAsync(client, "Timestampless Claim Owner");
        using (var strandScope = factory.Services.CreateScope())
        {
            var db = strandScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var stranded = await db.DirectorActions.SingleAsync(item => item.Id == actionId);
            stranded.Status = DirectorActionStatuses.Running;
            stranded.StartedAt = null;
            await db.SaveChangesAsync();
        }

        using (var recoverScope = factory.Services.CreateScope())
            Assert.True(await MovieDirectorService.TryRecoverStaleRunningActionAsync(recoverScope.ServiceProvider.GetRequiredService<TaslimDbContext>(), actionId, DateTime.UtcNow, CancellationToken.None));
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var stored = await verifyDb.DirectorActions.AsNoTracking().SingleAsync(item => item.Id == actionId);
        Assert.Equal(DirectorActionStatuses.Failed, stored.Status);
        Assert.Equal(MovieDirectorService.InterruptedFailureCode, stored.FailureCode);
    }

    [Fact]
    public async Task Executing_an_orphaned_director_action_recovers_it_instead_of_leaving_it_permanently_running()
    {
        using var client = factory.CreateClient();
        var actionId = await CreateApprovedScenePlanActionAsync(client, "Interrupted Director Owner");
        // Reproduce the crash window: the claim committed, then the process died before the executor settled.
        var orphanedAt = DateTime.UtcNow - MovieDirectorService.RunningActionGrace - TimeSpan.FromMinutes(1);
        using (var claimScope = factory.Services.CreateScope())
            Assert.True(await MovieDirectorService.TryClaimReadyActionAsync(claimScope.ServiceProvider.GetRequiredService<TaslimDbContext>(), actionId, orphanedAt, CancellationToken.None));

        using var interrupted = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-director/actions/{actionId}/execute", null);
        Assert.Equal(HttpStatusCode.Conflict, interrupted.StatusCode);
        var interruptedBody = await interrupted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(MovieDirectorService.InterruptedFailureCode, interruptedBody.GetProperty("error").GetProperty("code").GetString());

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var stored = await db.DirectorActions.AsNoTracking().SingleAsync(item => item.Id == actionId);
            Assert.Equal(DirectorActionStatuses.Failed, stored.Status);
            Assert.Equal(MovieDirectorService.InterruptedFailureCode, stored.FailureCode);
            Assert.NotNull(stored.CompletedAt);
        }

        // The recovered action is terminal: a later attempt never re-drives the interrupted provider work.
        using var repeat = await SendWithCsrf(client, HttpMethod.Post, $"/api/movie-director/actions/{actionId}/execute", null);
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        var repeatBody = await repeat.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("DIRECTOR_APPROVAL_REQUIRED", repeatBody.GetProperty("error").GetProperty("code").GetString());
    }

    private async Task<Guid> CreateApprovedScenePlanActionAsync(HttpClient client, string ownerDisplayName)
    {
        var auth = await Register(client, ownerDisplayName);
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id);
        await CreateCharacter(client, movie.Project.Id);
        await CreateStory(client, movie.Project.Id);
        await LockGuide(client, movie.Project.Id);
        var proposal = await SendWithCsrf<DirectorProposalResponse>(client, HttpMethod.Post, $"/api/movie-director/projects/{movie.Project.Id}/proposals", new { scenePlanAction = DirectorScenePlanActionTypes.PlanScenes });
        var approved = await SendWithCsrf<DirectorProposalDto>(client, HttpMethod.Post, $"/api/movie-director/proposals/{proposal.Proposal.Id}/approve", null);
        var action = approved.Actions.Single();
        Assert.Equal(DirectorActionStatuses.Ready, action.Status);
        return action.Id;
    }

    private static async Task<(AuthResponse Auth, Guid MovieProjectId, Guid ActionId)> CreateApprovedPostgresScenePlanAsync(HttpClient client, string ownerDisplayName)
    {
        var auth = await Register(client, ownerDisplayName);
        var movie = await CreateMovie(client, auth.PersonalWorkspace.Id);
        await CreateCharacter(client, movie.Project.Id);
        await CreateStory(client, movie.Project.Id);
        await LockGuide(client, movie.Project.Id);
        var proposal = await SendWithCsrf<DirectorProposalResponse>(client, HttpMethod.Post,
            $"/api/movie-director/projects/{movie.Project.Id}/proposals", new { scenePlanAction = DirectorScenePlanActionTypes.PlanScenes });
        var approved = await SendWithCsrf<DirectorProposalDto>(client, HttpMethod.Post,
            $"/api/movie-director/proposals/{proposal.Proposal.Id}/approve", null);
        return (auth, movie.Project.Id, approved.Actions.Single().Id);
    }

    private static async Task<AuthResponse> Register(HttpClient client, string displayName)
    {
        var response = await SendWithCsrf(client, HttpMethod.Post, "/api/auth/register", new { displayName, email = $"scene-plan-{Guid.NewGuid():N}@example.com", password = "StrongPassword!123", preferredLanguage = "en" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<MovieStudioProjectResponse> CreateMovie(HttpClient client, Guid workspaceId) => await SendWithCsrf<MovieStudioProjectResponse>(client, HttpMethod.Post, "/api/movie-studio/projects", new
    {
        workspaceId, mode = MovieProjectModes.Full, title = $"Last Seed {Guid.NewGuid():N}", description = "Mara protects the last seed at the dry riverbed.", durationSeconds = 30, aspectRatio = "16:9", style = "cinematic", language = "en",
        visualLanguage = "blue hour naturalism", cameraLanguage = "slow observational movement", colorAndLighting = "blue hour light", soundAndNarration = "wind and restrained silence", continuityRules = "The last seed remains in Mara's left hand.",
    });

    private static async Task CreateCharacter(HttpClient client, Guid projectId) => await SendWithCsrf<MovieCharacterDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{projectId}/characters", new { name = "Mara", description = "A careful seed keeper.", appearance = "Dust-marked jacket." });

    private static async Task<MovieStoryDto> CreateStory(HttpClient client, Guid projectId) =>
        await SendWithCsrf<MovieStoryDto>(client, HttpMethod.Post, $"/api/movie-studio/projects/{projectId}/story/revisions", new
        {
            premise = "Mara protects the last seed at the dry riverbed before the drought closes the valley.",
            logline = "Mara must carry the last seed through the dry riverbed before dawn.",
            synopsis = "Mara discovers the last seed, crosses the dry riverbed, and chooses to share its future with the valley.",
            treatment = "Mara moves from guarded protection to a public act of renewal around the last seed.",
            authorship = MovieStoryAuthorship.Human,
            scenes = Array.Empty<object>(),
        });

    private static async Task LockGuide(HttpClient client, Guid projectId) => await SendWithCsrf<MovieGuideRevisionResponse>(client, HttpMethod.Post, $"/api/movie-studio/projects/{projectId}/guide/lock", new { });

    private static async Task<T> SendWithCsrf<T>(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var response = await SendWithCsrf(client, method, path, payload);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrf(HttpClient client, HttpMethod method, string path, object? payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}

public sealed class ScenePlanApiFactory : TaslimApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IChatCompletionService>();
            services.AddSingleton<IChatCompletionService, ValidScenePlanCompletionService>();
        });
    }
}

internal sealed class PostgreSqlScenePlanApiFactory(string connectionString, PostgreSqlDirectorClaimGate gate) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<TaslimDbContext>>();
            services.AddDbContext<TaslimDbContext>(options => options.UseNpgsql(connectionString).AddInterceptors(gate));
            services.RemoveAll<IChatCompletionService>();
            services.AddSingleton<IChatCompletionService, ValidScenePlanCompletionService>();
        });
    }
}

internal sealed class PostgreSqlDirectorClaimGate : DbCommandInterceptor
{
    private readonly ConcurrentQueue<ValidationRun> armed = new();
    private ValidationRun? current;

    public ValidationRun ArmNextTransactionalRead(bool pauseBeforeFirstRead = false)
    {
        var run = new ValidationRun(pauseBeforeFirstRead);
        armed.Enqueue(run);
        return run;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (command.Transaction is not null && armed.TryDequeue(out var run))
        {
            current = run;
            run.ObserveValidationRead(command.Connection!, command.Transaction);
            if (run.PauseBeforeFirstRead)
            {
                run.SignalPaused();
                await run.ReleaseClaim.Task.WaitAsync(cancellationToken);
            }
        }
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        var run = current;
        if (run is not null && command.Transaction is not null
            && command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && command.CommandText.Contains("DirectorActions", StringComparison.Ordinal)
            && command.CommandText.Contains("StartedAt", StringComparison.Ordinal))
        {
            run.ObserveClaim(command.Connection!, command.Transaction);
            await run.ReleaseClaim.Task.WaitAsync(cancellationToken);
        }
        return result;
    }

    internal sealed class ValidationRun
    {
        public ValidationRun(bool pauseBeforeFirstRead) => PauseBeforeFirstRead = pauseBeforeFirstRead;

        private readonly TaskCompletionSource<bool> claimReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DbConnection? validationConnection;
        private DbTransaction? validationTransaction;
        private bool validationConnectionWasOpen;
        private bool claimConnectionWasOpen;
        private bool sameClaimConnection;
        private bool sameClaimTransaction;
        private int claimObserved;

        public bool PauseBeforeFirstRead { get; }
        public DbConnection? ValidationConnection => validationConnection;
        public TaskCompletionSource<bool> ReleaseClaim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ValidationAndClaimUsedSameOpenTransactionAndConnection => validationConnectionWasOpen
            && claimConnectionWasOpen && sameClaimConnection && sameClaimTransaction;

        public Task WaitUntilBlockedAsync(TimeSpan timeout) => claimReached.Task.WaitAsync(timeout);
        public void Release() => ReleaseClaim.TrySetResult(true);
        public void SignalPaused() => claimReached.TrySetResult(true);

        public void ObserveValidationRead(DbConnection connection, DbTransaction transaction)
        {
            validationConnection = connection;
            validationTransaction = transaction;
            validationConnectionWasOpen = connection.State == System.Data.ConnectionState.Open
                && ReferenceEquals(transaction.Connection, connection);
        }

        public void ObserveClaim(DbConnection connection, DbTransaction transaction)
        {
            if (Interlocked.Exchange(ref claimObserved, 1) != 0) return;
            claimConnectionWasOpen = connection.State == System.Data.ConnectionState.Open
                && ReferenceEquals(transaction.Connection, connection);
            sameClaimConnection = ReferenceEquals(validationConnection, connection);
            sameClaimTransaction = ReferenceEquals(validationTransaction, transaction);
            claimReached.TrySetResult(true);
        }
    }
}

internal sealed class ValidScenePlanCompletionService : IChatCompletionService
{
    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        yield break;
    }

    public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default)
    {
        var content = JsonSerializer.Serialize(new
        {
            language = "en",
            aspectRatio = "16:9",
            targetDurationSeconds = 30,
            scenes = new[]
            {
                new { sequence = 1, title = "Seed at Dawn", narrativePurpose = "Mara protects the last seed.", storyBeat = "Mara discovers the last seed at the dry riverbed.", locationEnvironment = "Dry riverbed", timeOfDay = "Dawn", participatingCharacters = new[] { "Mara" }, emotionalObjective = "Move from fear to responsibility.", estimatedDurationSeconds = 8, transitionRelationship = "Open from silence into wind.", continuityRequirements = new[] { "The last seed remains in Mara's left hand." }, productionIntent = "A restrained close beginning with blue hour light.", sourceScreenplaySceneId = (Guid?)null, existingMovieSceneId = (Guid?)null },
                new { sequence = 2, title = "Crossing", narrativePurpose = "Mara carries the last seed through danger.", storyBeat = "Mara crosses the dry riverbed before dawn.", locationEnvironment = "Dry riverbed", timeOfDay = "Early morning", participatingCharacters = new[] { "Mara" }, emotionalObjective = "Make the choice costly.", estimatedDurationSeconds = 12, transitionRelationship = "Wind carries the movement forward.", continuityRequirements = new[] { "The last seed stays protected in Mara's left hand." }, productionIntent = "A measured tracking passage with observational movement.", sourceScreenplaySceneId = (Guid?)null, existingMovieSceneId = (Guid?)null },
                new { sequence = 3, title = "Shared Future", narrativePurpose = "Mara chooses renewal for the valley.", storyBeat = "Mara shares the last seed's future with the valley.", locationEnvironment = "Dry riverbed", timeOfDay = "Morning", participatingCharacters = new[] { "Mara" }, emotionalObjective = "Resolve fear as collective hope.", estimatedDurationSeconds = 10, transitionRelationship = "Resolve on the sound of wind.", continuityRequirements = new[] { "The seed is still accounted for before the final choice." }, productionIntent = "Hold the final image in blue hour naturalism without spectacle.", sourceScreenplaySceneId = (Guid?)null, existingMovieSceneId = (Guid?)null },
            },
        });
        return Task.FromResult(new AiGenerationResult(content, new AiUsageMetadata("scene-plan-test", "scene-plan-test", 100, null, 200, 0m, 0m, 1, "test-complete", true)));
    }
}
