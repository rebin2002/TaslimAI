using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Taslim.Api.Infrastructure;

namespace Taslim.Api.Tests;

/// <summary>
/// Keeps in-memory SQLite test hosts from invoking the production PostgreSQL
/// migration service. Only the migration service is removed; other hosted services
/// and all production startup behavior remain unchanged.
/// </summary>
internal static class TestHostServiceOverrides
{
    public static void RemoveDatabaseStartupService(IServiceCollection services)
    {
        var registrations = services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(DatabaseStartupService))
            .ToArray();

        foreach (var registration in registrations)
            services.Remove(registration);
    }
}
