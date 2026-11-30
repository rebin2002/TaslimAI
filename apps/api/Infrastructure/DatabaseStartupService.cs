using Taslim.Api.Authorization;
using Taslim.Api.Persistence;

namespace Taslim.Api.Infrastructure;

public sealed class DatabaseStartupService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILoggerFactory loggerFactory) : IHostedLifecycleService
{
    // The host has installed its shutdown handlers when this phase begins. All
    // lifecycle starting hooks complete before Kestrel or a worker starts.
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var timeout = configuration.GetValue("Database:MigrationTimeoutSeconds", DatabaseMigrator.DefaultTimeoutSeconds);
            await DatabaseMigrator.ApplyAsync(db, loggerFactory.CreateLogger("Taslim.DatabaseMigration"),
                TimeSpan.FromSeconds(timeout), cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await using var roleScope = scopeFactory.CreateAsyncScope();
        await AdminRoleBootstrapper.EnsureConfiguredAdministratorsAsync(roleScope.ServiceProvider, configuration,
            loggerFactory.CreateLogger("Taslim.AdminBootstrap"));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
