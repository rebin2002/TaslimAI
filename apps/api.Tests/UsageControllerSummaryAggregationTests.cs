using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Taslim.Api.Authorization;
using Taslim.Api.Controllers;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Focused customer-summary coverage across the exact SQLite streaming fallback and
/// PostgreSQL's native numeric aggregation path.
/// </summary>
public sealed class UsageControllerSummaryAggregationTests
{
    private static readonly DateTime WindowStart = new(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Sqlite_fallback_preserves_exact_net_credit_and_workspace_scope()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var (userId, workspaceId, emptyWorkspaceId) = await SeedAsync(db);
        await AssertSummaryContractsAsync(db, userId, workspaceId, emptyWorkspaceId);
    }

    [DisposablePostgresFact]
    public async Task PostgreSql_summary_uses_exact_numeric_aggregates_and_returns_zero_for_empty_workspace()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"usage_summary_exact_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await using var createSchema = admin.CreateCommand();
            createSchema.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await createSchema.ExecuteNonQueryAsync();
        }

        try
        {
            var scopedConnection = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scopedConnection).Options;
            await using var db = new TaslimDbContext(options);
            Assert.Contains("Npgsql", db.Database.ProviderName, StringComparison.Ordinal);
            await db.Database.EnsureCreatedAsync();
            var (userId, workspaceId, emptyWorkspaceId) = await SeedAsync(db);
            await AssertSummaryContractsAsync(db, userId, workspaceId, emptyWorkspaceId);
        }
        finally
        {
            await using var admin = new NpgsqlConnection(connectionString);
            await admin.OpenAsync();
            await using var dropSchema = admin.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private static async Task<(Guid UserId, Guid WorkspaceId, Guid EmptyWorkspaceId)> SeedAsync(TaslimDbContext db)
    {
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var emptyWorkspaceId = Guid.NewGuid();
        var otherWorkspaceId = Guid.NewGuid();
        var suffix = Guid.NewGuid().ToString("N");
        var user = new ApplicationUser
        {
            Id = userId,
            UserName = $"summary-{suffix}@example.com",
            NormalizedUserName = $"SUMMARY-{suffix}@EXAMPLE.COM",
            Email = $"summary-{suffix}@example.com",
            NormalizedEmail = $"SUMMARY-{suffix}@EXAMPLE.COM",
            DisplayName = "Synthetic Usage Member",
            CreatedAt = WindowStart,
            UpdatedAt = WindowStart,
        };
        db.Users.Add(user);
        db.Workspaces.AddRange(
            CreateWorkspace(workspaceId, $"summary-primary-{suffix}"),
            CreateWorkspace(emptyWorkspaceId, $"summary-empty-{suffix}"),
            CreateWorkspace(otherWorkspaceId, $"summary-other-{suffix}"));
        db.WorkspaceMembers.AddRange(
            CreateMembership(workspaceId, userId),
            CreateMembership(emptyWorkspaceId, userId));
        await db.SaveChangesAsync();

        db.UsageTransactions.AddRange(
            CreateTransaction(workspaceId, userId, UsageTransactionStatus.Completed,
                1_000_000_000m, 0m, WindowStart.AddMinutes(1), 10, 2, 3),
            CreateTransaction(workspaceId, userId, UsageTransactionStatus.Refunded,
                1m, 2m, WindowStart.AddMinutes(2), 20, 3, 4),
            CreateTransaction(workspaceId, userId, UsageTransactionStatus.Cancelled,
                0.00000001m, 0m, WindowStart.AddMinutes(3), null, null, null),
            CreateTransaction(otherWorkspaceId, userId, UsageTransactionStatus.Completed,
                987_654_321.12345678m, 0m, WindowStart.AddMinutes(4), 500, 50, 80));
        await db.SaveChangesAsync();
        return (userId, workspaceId, emptyWorkspaceId);
    }

    private static Workspace CreateWorkspace(Guid id, string slug) => new()
    {
        Id = id,
        Name = slug,
        Slug = slug,
        Type = WorkspaceType.Business,
        CreatedAt = WindowStart,
        UpdatedAt = WindowStart,
    };

    private static WorkspaceMember CreateMembership(Guid workspaceId, Guid userId) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        UserId = userId,
        Role = WorkspaceRole.Owner,
        JoinedAt = WindowStart,
    };

    private static UsageTransaction CreateTransaction(
        Guid workspaceId,
        Guid userId,
        UsageTransactionStatus status,
        decimal charged,
        decimal reversed,
        DateTime createdAt,
        int? inputTokens,
        int? cachedInputTokens,
        int? outputTokens) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        UserId = userId,
        RequestId = Guid.NewGuid().ToString("N"),
        Feature = UsageFeature.Chat,
        Provider = "synthetic",
        Model = "synthetic-model",
        Status = status,
        InputTokens = inputTokens,
        CachedInputTokens = cachedInputTokens,
        OutputTokens = outputTokens,
        ProviderCostUsd = 0m,
        ChargedAmount = charged,
        ReversedAmount = reversed,
        ProviderCostKnown = true,
        CostBasis = "Actual",
        Currency = "USD",
        CreatedAt = createdAt,
    };

    private static async Task AssertSummaryContractsAsync(
        TaslimDbContext db,
        Guid memberId,
        Guid workspaceId,
        Guid emptyWorkspaceId)
    {
        var summary = await ReadSummaryAsync(db, memberId, workspaceId);
        Assert.Equal(3, summary.TotalRequests);
        Assert.Equal(1, summary.CompletedRequests);
        Assert.Equal(0, summary.FailedRequests);
        Assert.Equal(1, summary.CancelledRequests);
        Assert.Equal(1, summary.RefundedRequests);
        Assert.Equal(30L, summary.InputTokens);
        Assert.Equal(5L, summary.CachedInputTokens);
        Assert.Equal(7L, summary.OutputTokens);
        Assert.Equal(999_999_999.00000001m, summary.CustomerChargedAmount);
        Assert.Equal(1m, summary.ReversalCreditAmount);

        var empty = await ReadSummaryAsync(db, memberId, emptyWorkspaceId);
        Assert.Equal(0, empty.TotalRequests);
        Assert.Equal(0, empty.CompletedRequests);
        Assert.Equal(0, empty.FailedRequests);
        Assert.Equal(0, empty.CancelledRequests);
        Assert.Equal(0, empty.RefundedRequests);
        Assert.Equal(0L, empty.InputTokens);
        Assert.Equal(0L, empty.CachedInputTokens);
        Assert.Equal(0L, empty.OutputTokens);
        Assert.Equal(0m, empty.CustomerChargedAmount);
        Assert.Equal(0m, empty.ReversalCreditAmount);

        var outsider = await NewController(db, Guid.NewGuid()).Summary(workspaceId, CancellationToken.None);
        Assert.IsType<ForbidResult>(outsider);
    }

    private static async Task<UsageSummaryDto> ReadSummaryAsync(TaslimDbContext db, Guid userId, Guid workspaceId)
    {
        var result = await NewController(db, userId).Summary(workspaceId, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        return Assert.IsType<UsageSummaryDto>(ok.Value);
    }

    private static UsageController NewController(TaslimDbContext db, Guid userId)
    {
        var controller = new UsageController(db, new WorkspaceAccessService(db));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "focused-summary-test")),
            },
        };
        return controller;
    }
}
