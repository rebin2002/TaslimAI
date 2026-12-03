using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Files;
using Taslim.Api.Generation;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

/// <summary>
/// Focused tests for the operations-dashboard usage projection. PostgreSQL cases use an
/// isolated schema and assert numeric(18, 8) precision; SQLite cases pin the exact-decimal fallback.
/// </summary>
public sealed class AdminOperationsUsageAggregationTests
{
    private static readonly DateTime WindowStart = new(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);
    private static readonly (DateTime FromUtc, DateTime ToUtc) Window = (WindowStart.AddDays(-1), WindowStart.AddDays(1));
    private static readonly MethodInfo BuildUsageMethod = typeof(AdminOperationsService).GetMethod(
        "BuildUsageAsync", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("BuildUsageAsync was not found.");

    [Fact]
    public async Task Sqlite_fallback_keeps_exact_signed_net_and_returns_zero_for_empty_window()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedAsync(db);

        var totals = await BuildUsageAsync(db, Window);
        AssertExactTotals(totals);
        var empty = await BuildUsageAsync(db, (new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2030, 1, 2, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Empty(empty.ByFeature);
        Assert.Equal(0, empty.RequestCount);
        Assert.Equal(0m, empty.ProviderCostUsd);
        Assert.Equal(0m, empty.CustomerChargesUsd);
        Assert.Equal(0, empty.OverReversedTransactionCount);
        Assert.Equal(0m, empty.ExcessReversedAmountUsd);
        Assert.Equal(0m, empty.PendingEstimatedProviderCostUsd);
    }

    [DisposablePostgresFact]
    public async Task PostgreSql_numeric_aggregates_preserve_eight_decimal_units_and_empty_ranges()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"ops_usage_exact_{Guid.NewGuid():N}";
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
            await SeedAsync(db);

            var totals = await BuildUsageAsync(db, Window);
            AssertExactTotals(totals);
            var empty = await BuildUsageAsync(db, (new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2030, 1, 2, 0, 0, 0, DateTimeKind.Utc)));
            Assert.Empty(empty.ByFeature);
            Assert.Equal(0, empty.RequestCount);
            Assert.Equal(0m, empty.ProviderCostUsd);
            Assert.Equal(0m, empty.CustomerChargesUsd);
            Assert.Equal(0, empty.OverReversedTransactionCount);
            Assert.Equal(0m, empty.ExcessReversedAmountUsd);
            Assert.Equal(0m, empty.PendingEstimatedProviderCostUsd);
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

    private static async Task SeedAsync(TaslimDbContext db)
    {
        var workspaceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId,
            Name = "Synthetic Operations Usage Workspace",
            Slug = $"ops-usage-{Guid.NewGuid():N}",
            Type = WorkspaceType.Business,
            CreatedAt = WindowStart,
            UpdatedAt = WindowStart,
        });
        db.Users.Add(new ApplicationUser
        {
            Id = userId,
            UserName = $"ops-usage-{Guid.NewGuid():N}@example.com",
            NormalizedUserName = $"OPS-USAGE-{Guid.NewGuid():N}@EXAMPLE.COM",
            Email = $"ops-usage-{Guid.NewGuid():N}@example.com",
            NormalizedEmail = $"OPS-USAGE-{Guid.NewGuid():N}@EXAMPLE.COM",
            DisplayName = "Synthetic Operations User",
            CreatedAt = WindowStart,
            UpdatedAt = WindowStart,
        });
        await db.SaveChangesAsync();
        db.UsageTransactions.AddRange(
            CreateTransaction(workspaceId, userId, UsageFeature.Chat, UsageTransactionStatus.Completed,
                1_000_000_000m, 1_000_000_000m, 0m, WindowStart.AddMinutes(1), 100, 10, 20, 2, 3),
            CreateTransaction(workspaceId, userId, UsageFeature.Chat, UsageTransactionStatus.Failed,
                0.00000001m, 0.00000002m, 0.00000001m, WindowStart.AddMinutes(2), 1, 1, 2, 1, 0),
            CreateTransaction(workspaceId, userId, UsageFeature.Image, UsageTransactionStatus.Refunded,
                0.25m, 1m, 2m, WindowStart.AddMinutes(3), 5, null, 1, 2, 2),
            CreateTransaction(workspaceId, userId, UsageFeature.Image, UsageTransactionStatus.Pending,
                0.125m, 0.25m, 0.25m, WindowStart.AddMinutes(4), null, 3, null, null, 1, 0.00000003m));
        await db.SaveChangesAsync();
    }

    private static UsageTransaction CreateTransaction(
        Guid workspaceId,
        Guid userId,
        UsageFeature feature,
        UsageTransactionStatus status,
        decimal providerCost,
        decimal charged,
        decimal reversed,
        DateTime createdAt,
        int? inputTokens,
        int? cachedInputTokens,
        int? outputTokens,
        int? imageInputTokens,
        int? imageOutputTokens,
        decimal? estimatedProviderCost = null) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        UserId = userId,
        RequestId = Guid.NewGuid().ToString("N"),
        Feature = feature,
        Provider = "synthetic",
        Model = "synthetic-model",
        Status = status,
        InputTokens = inputTokens,
        CachedInputTokens = cachedInputTokens,
        OutputTokens = outputTokens,
        ImageInputTokens = imageInputTokens,
        ImageOutputTokens = imageOutputTokens,
        ProviderCostUsd = providerCost,
        ChargedAmount = charged,
        ReversedAmount = reversed,
        EstimatedProviderCostUsd = estimatedProviderCost,
        ProviderCostKnown = true,
        CostBasis = "Actual",
        Currency = "USD",
        CreatedAt = createdAt,
    };

    private static async Task<AdminUsageOperationsDto> BuildUsageAsync(
        TaslimDbContext db,
        (DateTime FromUtc, DateTime ToUtc) range)
    {
        // Invoke only the private projection under test; unrelated dashboard services are not involved.
        var service = new AdminOperationsService(
            db,
            Options.Create(new BillingOptions()),
            Options.Create(new Taslim.Api.Files.FileOptions()),
            Options.Create(new GenerationJobOptions()),
            providerHealth: null!);
        var task = (Task<AdminUsageOperationsDto>)BuildUsageMethod.Invoke(
            service, new object?[] { range, CancellationToken.None })!;
        return await task;
    }

    private static void AssertExactTotals(AdminUsageOperationsDto totals)
    {
        Assert.Equal(4, totals.RequestCount);
        Assert.Equal(1, totals.CompletedRequestCount);
        Assert.Equal(1, totals.FailedRequestCount);
        Assert.Equal(1, totals.PendingRequestCount);
        Assert.Equal(106L, totals.InputTokens);
        Assert.Equal(14L, totals.CachedInputTokens);
        Assert.Equal(23L, totals.OutputTokens);
        Assert.Equal(5L, totals.ImageInputTokens);
        Assert.Equal(6L, totals.ImageOutputTokens);
        Assert.Equal(1_000_000_000.37500001m, totals.ProviderCostUsd);
        Assert.Equal(999_999_999.00000001m, totals.CustomerChargesUsd);
        Assert.Equal(1, totals.OverReversedTransactionCount);
        Assert.Equal(1m, totals.ExcessReversedAmountUsd);
        Assert.Equal(0.00000003m, totals.PendingEstimatedProviderCostUsd);
        Assert.Equal(new[] { "Chat", "Image" }, totals.ByFeature.Select(item => item.Feature));
        var chat = Assert.Single(totals.ByFeature, item => item.Feature == "Chat");
        Assert.Equal(1_000_000_000.00000001m, chat.ProviderCostUsd);
        Assert.Equal(1_000_000_000.00000001m, chat.CustomerChargesUsd);
        Assert.Equal(101L, chat.InputTokens);
        var image = Assert.Single(totals.ByFeature, item => item.Feature == "Image");
        Assert.Equal(0.375m, image.ProviderCostUsd);
        Assert.Equal(-1m, image.CustomerChargesUsd);
        Assert.Equal(1, image.PendingRequestCount);
    }
}
