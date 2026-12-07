using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Query;
using PowerTraces.Extensions;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace PowerTraces.Sqlite;

/// <summary><c>connectionStringOrPath</c> is either a SQLite connection string
/// (<c>"Data Source=telemetry/traces.db;Default Timeout=30"</c>) or just the database file's path
/// (<c>"telemetry/traces.db"</c>); the file and its folder are created on first use.</summary>
public static class PowerTracesSqliteExtensions
{
    public const string DefaultPath = "powertraces.db";

    /// <summary>Registers a SQLite-backed <see cref="IDashboardStore"/> for the PowerTraces.Dashboard
    /// package: <c>app.MapPowerTracesDashboard("/otel")</c> finds it by itself. Set
    /// <see cref="PowerTracesDashboardOptions.Name"/> when registering more than one store.</summary>
    public static IServiceCollection AddPowerTracesSqliteDashboard(this IServiceCollection services, string connectionStringOrPath = DefaultPath, Action<PowerTracesDashboardOptions>? configure = null)
    {
        var options = new PowerTracesDashboardOptions { ConnectionString = SqliteConnections.Normalize(connectionStringOrPath) };
        configure?.Invoke(options);
        return services.AddPowerTracesDashboardStore(PowerTracesDatabaseProvider.Sqlite, options, o => new SqliteDashboardStore(o), o => new SqliteStorageWriter(o));
    }

    /// <summary>Exports spans to a local SQLite file — no database server, no collector, tables
    /// created automatically.</summary>
    public static TracerProviderBuilder AddPowerTracesSqliteExporter(this TracerProviderBuilder builder, string connectionStringOrPath = DefaultPath, Action<PowerTracesExporterOptions>? configure = null)
    {
        var options = BuildOptions(connectionStringOrPath, configure);
        return builder.AddPowerTracesExporter(new SqliteStorageWriter(options), options);
    }

    /// <summary>Exports log records to a local SQLite file — no database server, no collector,
    /// tables created automatically.</summary>
    public static LoggerProviderBuilder AddPowerTracesSqliteExporter(this LoggerProviderBuilder builder, string connectionStringOrPath = DefaultPath, Action<PowerTracesExporterOptions>? configure = null)
    {
        var options = BuildOptions(connectionStringOrPath, configure);
        return builder.AddPowerTracesExporter(new SqliteStorageWriter(options), options);
    }

    /// <summary>Same as the connection-string overload, with every setting read from the
    /// <paramref name="sectionName"/> section of <paramref name="configuration"/> (connection string,
    /// <c>Schema</c>, <c>Dashboard:Store</c>); see <see cref="PowerTracesConfiguration"/>.
    /// <paramref name="configure"/> runs afterwards, for anything set in code.</summary>
    public static IServiceCollection AddPowerTracesSqliteDashboard(this IServiceCollection services, IConfiguration configuration, string sectionName = PowerTracesConfiguration.DefaultSectionName, Action<PowerTracesDashboardOptions>? configure = null) =>
        services.AddPowerTracesSqliteDashboard(
            PowerTracesConfiguration.GetDashboardConnectionString(configuration, sectionName),
            PowerTracesConfiguration.ConfigureDashboardStore(configuration, sectionName, configure));

    /// <summary>Same as the connection-string overload, with every setting read from the
    /// <paramref name="sectionName"/> section of <paramref name="configuration"/> (connection string,
    /// <c>Schema</c>, <c>Exporter</c>; the dashboard's own prefix is left out of export); see
    /// <see cref="PowerTracesConfiguration"/>. <paramref name="configure"/> runs afterwards, for
    /// anything set in code such as <c>OnExportError</c>.</summary>
    public static TracerProviderBuilder AddPowerTracesSqliteExporter(this TracerProviderBuilder builder, IConfiguration configuration, string sectionName = PowerTracesConfiguration.DefaultSectionName, Action<PowerTracesExporterOptions>? configure = null) =>
        builder.AddPowerTracesSqliteExporter(
            PowerTracesConfiguration.GetExporterConnectionString(configuration, sectionName),
            PowerTracesConfiguration.ConfigureExporter(configuration, sectionName, configure));

    /// <summary>Same as the connection-string overload, with every setting read from
    /// configuration; see the <see cref="TracerProviderBuilder"/> overload.</summary>
    public static LoggerProviderBuilder AddPowerTracesSqliteExporter(this LoggerProviderBuilder builder, IConfiguration configuration, string sectionName = PowerTracesConfiguration.DefaultSectionName, Action<PowerTracesExporterOptions>? configure = null) =>
        builder.AddPowerTracesSqliteExporter(
            PowerTracesConfiguration.GetExporterConnectionString(configuration, sectionName),
            PowerTracesConfiguration.ConfigureExporter(configuration, sectionName, configure));

    private static PowerTracesExporterOptions BuildOptions(string connectionStringOrPath, Action<PowerTracesExporterOptions>? configure)
    {
        var options = new PowerTracesExporterOptions { ConnectionString = SqliteConnections.Normalize(connectionStringOrPath) };
        configure?.Invoke(options);
        return options;
    }
}
