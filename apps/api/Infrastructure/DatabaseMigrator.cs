using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Taslim.Api.Persistence;

namespace Taslim.Api.Infrastructure;

public static class DatabaseMigrator
{
    public const int DefaultTimeoutSeconds = 120;
    public const int MinimumTimeoutSeconds = 10;
    public const int MaximumTimeoutSeconds = 900;

    public static async Task ApplyAsync(
        TaslimDbContext db,
        ILogger logger,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var migrationTimeout = timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds);
        if (migrationTimeout <= TimeSpan.Zero || migrationTimeout.TotalSeconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Database migration timeout must be positive and fit the database command timeout.");

        var commandTimeoutSeconds = Math.Max(1, (int)Math.Ceiling(migrationTimeout.TotalSeconds));
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(migrationTimeout);
        var migrationCancellation = timeoutSource.Token;

        // Npgsql defers pooled session reset until the next checkout. A startup session must
        // release its advisory lock even if cancellation prevents an explicit unlock.
        var migrationSettings = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Pooling = false,
            Multiplexing = false,
        };
        var applicationOptions = (DbContextOptions<TaslimDbContext>)db.GetService<IDbContextOptions>();
        var migrationOptions = new DbContextOptionsBuilder<TaslimDbContext>(applicationOptions)
            .UseNpgsql(migrationSettings.ConnectionString).Options;
        await using var migrationDb = new TaslimDbContext(migrationOptions);

        // Apply the same finite bound to EF migration commands and the raw
        // advisory-lock commands. A blocked lock must not hold a Railway
        // rollout open until the platform's deployment timeout.
        migrationDb.Database.SetCommandTimeout(commandTimeoutSeconds);

        try
        {
            await migrationDb.Database.OpenConnectionAsync(migrationCancellation);
            // A killed process cannot send Npgsql's client-side cancellation. The server
            // must also stop an abandoned statement, without widening a stricter DBA limit.
            using (var budget = migrationDb.Database.GetDbConnection().CreateCommand())
            {
                budget.CommandTimeout = commandTimeoutSeconds;
                budget.CommandText = """
                    SELECT set_config('statement_timeout', LEAST(COALESCE(NULLIF(setting::integer, 0), @limit_ms), @limit_ms)::text, false)
                    FROM pg_settings WHERE name = 'statement_timeout'
                    """;
                var limit = budget.CreateParameter();
                limit.ParameterName = "limit_ms";
                limit.Value = (int)Math.Clamp(Math.Ceiling(migrationTimeout.TotalMilliseconds), 1, int.MaxValue);
                budget.Parameters.Add(limit);
                await budget.ExecuteScalarAsync(migrationCancellation);
            }

            var lockAcquired = false;
            try
            {
                await using (var lockCommand = migrationDb.Database.GetDbConnection().CreateCommand())
                {
                    lockCommand.CommandTimeout = commandTimeoutSeconds;
                    lockCommand.CommandText = "SELECT pg_advisory_lock(hashtextextended('taslim_ef_migrations', 0));";
                    await lockCommand.ExecuteScalarAsync(migrationCancellation);
                    lockAcquired = true;
                }

                logger.LogInformation("Applying pending Taslim database migrations. TimeoutSeconds={TimeoutSeconds}", commandTimeoutSeconds);
                await migrationDb.Database.MigrateAsync(migrationCancellation);
            }
            finally
            {
                // Cancellation of the migration must not cancel cleanup. The dedicated session
                // closes physically even if the server never acknowledges acquisition or release.
                if (lockAcquired)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try
                    {
                        await using var unlock = migrationDb.Database.GetDbConnection().CreateCommand();
                        unlock.CommandTimeout = 3;
                        unlock.CommandText = "SELECT pg_advisory_unlock(hashtextextended('taslim_ef_migrations', 0));";
                        await unlock.ExecuteScalarAsync(cleanup.Token);
                    }
                    catch (Exception exception) when (exception is NpgsqlException or OperationCanceledException or InvalidOperationException or TimeoutException)
                    {
                        logger.LogWarning(exception, "Could not confirm migration lock release. Closing the dedicated PostgreSQL session.");
                    }
                }
                await migrationDb.Database.CloseConnectionAsync();
            }
        }
        catch (OperationCanceledException exception) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogCritical(exception, "Taslim database migration timed out. API startup is stopping to avoid an invalid schema. TimeoutSeconds={TimeoutSeconds}", commandTimeoutSeconds);
            throw new TimeoutException($"Database migration did not complete within {commandTimeoutSeconds} seconds.", exception);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("The host is stopping the Taslim database migration.");
            throw;
        }
        catch (Exception exception)
        {
            logger.LogCritical(exception, "Taslim database migration failed. API startup is stopping to avoid an invalid schema.");
            throw;
        }
    }
}
