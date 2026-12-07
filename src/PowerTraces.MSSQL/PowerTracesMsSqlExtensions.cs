using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Query;
using PowerTraces.Extensions;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace PowerTraces.MSSQL;

public static class PowerTracesMsSqlExtensions
{
    /// <summary>Registers a SQL Server-backed <see cref="IDashboardStore"/> for the PowerTraces.Dashboard
    /// package: <c>app.MapPowerTracesDashboard("/otel")</c> finds it by itself. Set
    /// <see cref="PowerTracesDashboardOptions.Name"/> when registering more than one store.</summary>
    public static IServiceCollection AddPowerTracesMsSqlDashboard(this IServiceCollection services, string connectionString, Action<PowerTracesDashboardOptions>? configure = null)
    {
        var options = new PowerTracesDashboardOptions { ConnectionString = connectionString };
        configure?.Invoke(options);
        return services.AddPowerTracesDashboardStore(PowerTracesDatabaseProvider.SqlServer, options, o => new SqlServerDashboardStore(o), o => new SqlServerStorageWriter(o), PowerTracesBuilderSqlServerExtensions.Parses);
    }

    /// <summary>Exports spans straight to SQL Server via connection string — no collector, no EF
    /// Core, tables created automatically.</summary>
    public static TracerProviderBuilder AddPowerTracesMsSqlExporter(this TracerProviderBuilder builder, string connectionString, Action<PowerTracesExporterOptions>? configure = null)
    {
        var options = BuildOptions(connectionString, configure);
        return builder.AddPowerTracesExporter(new SqlServerStorageWriter(options), options);
    }

    /// <summary>Exports log records straight to SQL Server via connection string — no collector,
    /// no EF Core, tables created automatically.</summary>
    public static LoggerProviderBuilder AddPowerTracesMsSqlExporter(this LoggerProviderBuilder builder, string connectionString, Action<PowerTracesExporterOptions>? configure = null)
    {
        var options = BuildOptions(connectionString, configure);
        return builder.AddPowerTracesExporter(new SqlServerStorageWriter(options), options);
    }

    /// <summary>Same as the connection-string overload, with every setting read from the
    /// <paramref name="sectionName"/> section of <paramref name="configuration"/> (connection string,
    /// <c>Schema</c>, <c>Dashboard:Store</c>); see <see cref="PowerTracesConfiguration"/>.
    /// <paramref name="configure"/> runs afterwards, for anything set in code.</summary>
    public static IServiceCollection AddPowerTracesMsSqlDashboard(this IServiceCollection services, IConfiguration configuration, string sectionName = PowerTracesConfiguration.DefaultSectionName, Action<PowerTracesDashboardOptions>? configure = null) =>
        services.AddPowerTracesMsSqlDashboard(
            PowerTracesConfiguration.GetDashboardConnectionString(configuration, sectionName),
            PowerTracesConfiguration.ConfigureDashboardStore(configuration, sectionName, configure));

    /// <summary>Same as the connection-string overload, with every setting read from the
    /// <paramref name="sectionName"/> section of <paramref name="configuration"/> (connection string,
    /// <c>Schema</c>, <c>Exporter</c>; the dashboard's own prefix is left out of export); see
    /// <see cref="PowerTracesConfiguration"/>. <paramref name="configure"/> runs afterwards, for
    /// anything set in code such as <c>OnExportError</c>.</summary>
    public static TracerProviderBuilder AddPowerTracesMsSqlExporter(this TracerProviderBuilder builder, IConfiguration configuration, string sectionName = PowerTracesConfiguration.DefaultSectionName, Action<PowerTracesExporterOptions>? configure = null) =>
        builder.AddPowerTracesMsSqlExporter(
            PowerTracesConfiguration.GetExporterConnectionString(configuration, sectionName),
            PowerTracesConfiguration.ConfigureExporter(configuration, sectionName, configure));

    /// <summary>Same as the connection-string overload, with every setting read from
    /// configuration; see the <see cref="TracerProviderBuilder"/> overload.</summary>
    public static LoggerProviderBuilder AddPowerTracesMsSqlExporter(this LoggerProviderBuilder builder, IConfiguration configuration, string sectionName = PowerTracesConfiguration.DefaultSectionName, Action<PowerTracesExporterOptions>? configure = null) =>
        builder.AddPowerTracesMsSqlExporter(
            PowerTracesConfiguration.GetExporterConnectionString(configuration, sectionName),
            PowerTracesConfiguration.ConfigureExporter(configuration, sectionName, configure));

    private static PowerTracesExporterOptions BuildOptions(string connectionString, Action<PowerTracesExporterOptions>? configure)
    {
        var options = new PowerTracesExporterOptions { ConnectionString = connectionString };
        configure?.Invoke(options);
        return options;
    }
}
