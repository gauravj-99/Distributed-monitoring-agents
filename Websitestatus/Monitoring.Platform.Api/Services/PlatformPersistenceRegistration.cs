using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Monitoring.Platform.Api.Services;

/// <summary>Registers a matching agent registry and telemetry store for the selected provider.</summary>
public static class PlatformPersistenceRegistration
{
    /// <summary>Registers SQL Server or optional local SQLite persistence.</summary>
    public static IServiceCollection AddPlatformPersistence(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        string provider = configuration["Platform:DatabaseProvider"] ?? "SqlServer";
        if (string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IAgentRegistry, SqlServerAgentRegistry>();
            services.AddSingleton<ITelemetryStore, SqlServerTelemetryStore>();
            return services;
        }

        if (string.Equals(provider, "Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IAgentRegistry, SqliteAgentRegistry>();
            services.AddSingleton<ITelemetryStore, SqliteTelemetryStore>();
            return services;
        }

        throw new InvalidOperationException(
            "Platform:DatabaseProvider must be either 'SqlServer' or 'Sqlite'.");
    }
}
