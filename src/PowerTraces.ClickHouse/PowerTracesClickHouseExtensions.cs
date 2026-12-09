using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Query;
using PowerTraces.Extensions;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace PowerTraces.ClickHouse;

public static class PowerTracesClickHouseExtensions
{
    /// <summary>Registers a ClickHouse-backed <see cref="IDashboardStore"/> for the PowerTraces.Dashboard
    /// package: <c>app.MapPowerTracesDashboard("/otel")</c> finds it by itself. Set
    /// <see cref="PowerTracesDashboardOptions.Name"/> when registering more than one store.</summary>
    public static IServiceCollection AddPowerTracesClickHouseDashboard(this IServiceCollection services, string connectionString, Action<PowerTracesDashboardOptions>? configure = null)
    {
        var options = new PowerTracesDashboardOptions { ConnectionString = connectionString };
        configure?.Invoke(options);
        return services.AddPowerTracesDashboardStore(PowerTracesDatabaseProvider.ClickHouse, options, o => new ClickHouseDashboardStore(o), o => new ClickHouseStorageWriter(o), PowerTracesBuilderClickHouseExtensions.Parses);
    }

    /// <summary>Exports spans straight to ClickHouse via connection string — no collector, no EF
    /// Core, tables created automatically.</summary>
    public static TracerProviderBuilder AddPowerTracesClickHouseExporter(this TracerProviderBuilder builder, string connectionString, Action<PowerTracesExporterOptions>? configure = null)
    {
        var options = BuildOptions(connectionString, configure);
        return builder.AddPowerTracesExporter(new ClickHouseStorageWriter(options), options);
    }

    /// <summary>Exports log records straight to ClickHouse via connection string — no collector, no
    /// EF Core, tables created automatically.</summary>
    public static LoggerProviderBuilder AddPowerTracesClickHouseExporter(this LoggerProviderBuilder builder, string connectionString, Action<PowerTracesExporterOptions>? configure = null)
    {
        var options = BuildOptions(connectionString, configure);
        return builder.AddPowerTracesExporter(new ClickHouseStorageWriter(options), options);
    }

    private static PowerTracesExporterOptions BuildOptions(string connectionString, Action<PowerTracesExporterOptions>? configure)
    {
        var options = new PowerTracesExporterOptions { ConnectionString = connectionString };
        configure?.Invoke(options);
        return options;
    }
}
