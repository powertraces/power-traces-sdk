using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Query;
using PowerTraces.Extensions;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace PowerTraces.PostgreSQL;

public static class PowerTracesPostgreSqlExtensions
{
    /// <summary>Registers a PostgreSQL-backed <see cref="IDashboardStore"/> for the PowerTraces.Dashboard
    /// package: <c>app.MapPowerTracesDashboard("/otel")</c> finds it by itself. Set
    /// <see cref="PowerTracesDashboardOptions.Name"/> when registering more than one store.</summary>
    public static IServiceCollection AddPowerTracesPostgreSqlDashboard(this IServiceCollection services, string connectionString, Action<PowerTracesDashboardOptions>? configure = null)
    {
        var options = new PowerTracesDashboardOptions { ConnectionString = connectionString };
        configure?.Invoke(options);
        return services.AddPowerTracesDashboardStore(PowerTracesDatabaseProvider.PostgreSql, options, o => new PostgreSqlDashboardStore(o), o => new PostgreSqlStorageWriter(o), PowerTracesBuilderPostgreSqlExtensions.Parses);
    }

    /// <summary>Exports spans straight to PostgreSQL via connection string — no collector, no EF
    /// Core, tables created automatically.</summary>
    public static TracerProviderBuilder AddPowerTracesPostgreSqlExporter(this TracerProviderBuilder builder, string connectionString, Action<PowerTracesExporterOptions>? configure = null)
    {
        var options = BuildOptions(connectionString, configure);
        return builder.AddPowerTracesExporter(new PostgreSqlStorageWriter(options), options);
    }

    /// <summary>Exports log records straight to PostgreSQL via connection string — no collector,
    /// no EF Core, tables created automatically.</summary>
    public static LoggerProviderBuilder AddPowerTracesPostgreSqlExporter(this LoggerProviderBuilder builder, string connectionString, Action<PowerTracesExporterOptions>? configure = null)
    {
        var options = BuildOptions(connectionString, configure);
        return builder.AddPowerTracesExporter(new PostgreSqlStorageWriter(options), options);
    }

    private static PowerTracesExporterOptions BuildOptions(string connectionString, Action<PowerTracesExporterOptions>? configure)
    {
        var options = new PowerTracesExporterOptions { ConnectionString = connectionString };
        configure?.Invoke(options);
        return options;
    }
}
