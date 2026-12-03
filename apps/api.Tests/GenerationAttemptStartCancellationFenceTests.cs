using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class GenerationAttemptStartCancellationFenceTests
{
    [Fact]
    public async Task BeginAttempt_rejects_a_running_job_cancelled_before_the_attempt_starts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new TaslimDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var job = new GenerationJob
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            CreatedByUserId = userId,
            JobType = GenerationJobTypes.SystemTest,
            Status = GenerationJobStatus.Running,
            ConcurrencyToken = Guid.NewGuid(),
            CancellationRequested = true,
            InputJson = "{}",
            CreatedAt = now,
        };
        db.AddRange(
            new ApplicationUser
            {
                Id = userId,
                UserName = $"cancel-before-attempt-{userId:N}@example.test",
                NormalizedUserName = $"CANCEL-BEFORE-ATTEMPT-{userId:N}@EXAMPLE.TEST",
                Email = $"cancel-before-attempt-{userId:N}@example.test",
                NormalizedEmail = $"CANCEL-BEFORE-ATTEMPT-{userId:N}@EXAMPLE.TEST",
                SecurityStamp = Guid.NewGuid().ToString("N"),
                ConcurrencyStamp = Guid.NewGuid().ToString("N"),
                DisplayName = "Cancellation fence tester",
                CreatedAt = now,
                UpdatedAt = now,
            },
            new Workspace
            {
                Id = workspaceId,
                Name = "Cancellation fence workspace",
                Slug = $"cancel-before-attempt-{workspaceId:N}",
                Type = WorkspaceType.Personal,
                CreatedAt = now,
                UpdatedAt = now,
            },
            job);
        await db.SaveChangesAsync();

        var budget = new GenerationBudgetService(
            db,
            Options.Create(new GenerationBudgetOptions()),
            NullLogger<GenerationBudgetService>.Instance);
        var estimate = new GenerationCostEstimate(true, 0m, UsageCurrencies.Usd, "test", now, "provider-free-test", []);

        await Assert.ThrowsAsync<GenerationAttemptStartRejectedException>(
            () => budget.BeginAttemptAsync(job, "synthetic-provider", "test-model", estimate, CancellationToken.None));

        Assert.Empty(await db.GenerationProviderAttempts.AsNoTracking()
            .Where(attempt => attempt.GenerationJobId == job.Id)
            .ToListAsync());
    }
}
