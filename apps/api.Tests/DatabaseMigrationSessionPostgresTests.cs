using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class DatabaseMigrationSessionPostgresTests
{
    // The same session key serializes all API instances during database startup.
    private const string MigrationKey = "hashtextextended('taslim_ef_migrations', 0)";

    [DisposablePostgresFact]
    public async Task Interrupted_and_failed_migrations_release_the_lock_before_pool_reuse_and_can_restart()
    {
        var schema = $"migration_session_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Postgres"))
        {
            ApplicationName = schema,
            SearchPath = schema,
            Pooling = true,
            MaxPoolSize = 1,
        };
        var options = new DbContextOptionsBuilder<TaslimDbContext>()
            .UseNpgsql(settings.ConnectionString, provider => provider
                .MigrationsAssembly(typeof(DisposableSessionMigration).Assembly.GetName().Name)
                .MigrationsHistoryTable("__EFMigrationsHistory", schema))
            .Options;
        var observerSettings = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
        {
            ApplicationName = "migration-session-test-observer",
            Pooling = false,
        };
        await using var observer = new NpgsqlConnection(observerSettings.ConnectionString);
        await observer.OpenAsync();
        await QueryAsync(observer, $"CREATE SCHEMA {schema}");
        await using var unrelated = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            // The application's ordinary pool already has a healthy connector.
            await unrelated.OpenAsync();
            var originalPid = unrelated.ProcessID;
            await unrelated.CloseAsync();

            await QueryAsync(observer, "CREATE TABLE migration_session_gate (value integer); INSERT INTO migration_session_gate VALUES (0)");
            await using (var blocker = new NpgsqlConnection(observerSettings.ConnectionString))
            {
                await blocker.OpenAsync();
                await using var transaction = await blocker.BeginTransactionAsync();
                await QueryAsync(blocker, "SELECT value FROM migration_session_gate FOR UPDATE");
                using var stop = new CancellationTokenSource();
                await using var db = new TaslimDbContext(options);
                var startup = DatabaseMigrator.ApplyAsync(db, NullLogger.Instance, TimeSpan.FromSeconds(30), stop.Token);
                try
                {
                    await WaitUntilMigrationBlocksAsync(observer, schema, startup);
                    Assert.False((bool)(await QueryAsync(observer, $"SELECT pg_try_advisory_lock({MigrationKey})"))!);
                }
                finally
                {
                    stop.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup);
                }
                await transaction.RollbackAsync();
            }

            await AssertNextSessionCanMigrateAsync(observer);
            Assert.True((bool)(await QueryAsync(observer, "SELECT to_regclass('migration_session_changes') IS NULL"))!);
            await using (var db = new TaslimDbContext(options))
            {
                var failure = await Assert.ThrowsAsync<PostgresException>(() => DatabaseMigrator.ApplyAsync(db, NullLogger.Instance));
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            }
            await AssertNextSessionCanMigrateAsync(observer);
            Assert.True((bool)(await QueryAsync(observer, "SELECT to_regclass('migration_session_changes') IS NULL"))!);

            await QueryAsync(observer, "UPDATE migration_session_gate SET value = 1");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await using var db = new TaslimDbContext(options);
                await DatabaseMigrator.ApplyAsync(db, NullLogger.Instance);
            }
            Assert.Equal(1L, await QueryAsync(observer, "SELECT count(*) FROM migration_session_changes"));
            Assert.Equal(1L, await QueryAsync(observer, """SELECT count(*) FROM "__EFMigrationsHistory" """));
            await unrelated.OpenAsync();
            Assert.Equal(originalPid, unrelated.ProcessID);
        }
        finally
        {
            await unrelated.CloseAsync();
            NpgsqlConnection.ClearPool(unrelated);
            await QueryAsync(observer, $"DROP SCHEMA {schema} CASCADE");
        }
    }

    [DisposablePostgresFact]
    public Task Deployment_sigterm_releases_the_startup_lock_while_the_history_table_is_still_blocked() =>
        VerifyInterruptedProcessAsync("TERM", expectedExitCode: 0, migrationTimeoutSeconds: 60, lockWaitSeconds: 3);

    [DisposablePostgresFact]
    public Task Server_releases_the_startup_lock_after_the_deployer_kills_the_process() =>
        VerifyInterruptedProcessAsync("KILL", expectedExitCode: 137, migrationTimeoutSeconds: 10, lockWaitSeconds: 12);

    private static async Task VerifyInterruptedProcessAsync(
        string signalName, int expectedExitCode, int migrationTimeoutSeconds, int lockWaitSeconds)
    {
        // The Linux production container can receive graceful or forced termination.
        if (!OperatingSystem.IsLinux()) return;
        var databaseName = $"migration_signal_{Guid.NewGuid():N}";
        var source = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        var settings = new NpgsqlConnectionStringBuilder(source)
        {
            ApplicationName = databaseName,
            Database = databaseName,
        };
        var observerSettings = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
        {
            Pooling = false,
            ApplicationName = "migration-signal-test-observer",
        };
        // The real API uses the public EF history table. Give its child process
        // a private database, independently of the other tests' history.
        await using var admin = new NpgsqlConnection(source);
        await admin.OpenAsync();
        await QueryAsync(admin, $"CREATE DATABASE {databaseName}");
        try
        {
            await using var observer = new NpgsqlConnection(observerSettings.ConnectionString);
            await observer.OpenAsync();
            await QueryAsync(observer, """
                CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL)
                """);
            await using var blocker = new NpgsqlConnection(observerSettings.ConnectionString);
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await QueryAsync(blocker, """LOCK TABLE "__EFMigrationsHistory" IN ACCESS EXCLUSIVE MODE""");

            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            start.ArgumentList.Add(typeof(TaslimDbContext).Assembly.Location);
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["DOTNET_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
            start.Environment["ConnectionStrings__Postgres"] = settings.ConnectionString;
            start.Environment["Database__ApplyMigrations"] = "true";
            start.Environment["Database__MigrationTimeoutSeconds"] = migrationTimeoutSeconds.ToString();
            start.Environment["GenerationJobs__WorkerEnabled"] = "false";
            using var process = Process.Start(start)!;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await using var waiting = new NpgsqlCommand("""
                    SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE application_name = $1
                                   AND wait_event_type = 'Lock' AND query LIKE '%__EFMigrationsHistory%')
                    """, observer);
                waiting.Parameters.Add(new NpgsqlParameter { Value = databaseName });
                while (!(bool)(await waiting.ExecuteScalarAsync(deadline.Token))!)
                {
                    Assert.False(process.HasExited, "The API exited before reaching the migration gate.");
                    await Task.Delay(50, deadline.Token);
                }
                Assert.False((bool)(await QueryAsync(observer, $"SELECT pg_try_advisory_lock({MigrationKey})"))!);

                using var signal = Process.Start(new ProcessStartInfo("kill")
                {
                    UseShellExecute = false,
                    ArgumentList = { $"-{signalName}", process.Id.ToString() },
                })!;
                await signal.WaitForExitAsync(deadline.Token);
                Assert.Equal(0, signal.ExitCode);
                await process.WaitForExitAsync(deadline.Token);
                // Prove the old backend has released its session lock while its
                // DDL is still blocked; a subsequent pool checkout cannot help.
                await AssertNextSessionCanMigrateAsync(observer, lockWaitSeconds);
                Assert.Equal(expectedExitCode, process.ExitCode);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            await transaction.RollbackAsync();
            Assert.Equal(0L, await QueryAsync(observer, """SELECT count(*) FROM "__EFMigrationsHistory" """));
        }
        finally
        {
            await QueryAsync(admin, $"DROP DATABASE {databaseName} WITH (FORCE)");
        }
    }

    private static async Task AssertNextSessionCanMigrateAsync(NpgsqlConnection observer, int lockWaitSeconds = 3)
    {
        // The application pool has not been checked out again. Give the server time to
        // process a closed socket, while still failing promptly on an orphaned lock.
        await QueryAsync(observer, $"SET lock_timeout = '{lockWaitSeconds}s'");
        await QueryAsync(observer, $"SELECT pg_advisory_lock({MigrationKey})");
        Assert.True((bool)(await QueryAsync(observer, $"SELECT pg_advisory_unlock({MigrationKey})"))!);
    }

    private static async Task WaitUntilMigrationBlocksAsync(NpgsqlConnection observer, string applicationName, Task startup)
    {
        await using var status = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                           WHERE application_name = $1 AND wait_event_type = 'Lock'
                             AND query LIKE '%migration_session_gate%')
            """, observer);
        status.Parameters.Add(new NpgsqlParameter { Value = applicationName });
        var timer = Stopwatch.StartNew();
        while (!(bool)(await status.ExecuteScalarAsync())!)
        {
            if (startup.IsCompleted)
                await startup;
            Assert.True(!startup.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(15), "Migration did not reach the controlled row lock.");
            await Task.Delay(25);
        }
    }

    private static async Task<object?> QueryAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}

[DbContext(typeof(TaslimDbContext))]
[Migration("20261130000001_DisposableSession")]
public sealed class DisposableSessionMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("CREATE TABLE migration_session_changes (value integer CHECK (value > 0))");
        migrationBuilder.Sql("INSERT INTO migration_session_changes SELECT value FROM migration_session_gate FOR UPDATE");
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP TABLE migration_session_changes");
}
