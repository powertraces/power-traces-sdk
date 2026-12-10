using Microsoft.Extensions.Configuration;

namespace PowerTraces;

/// <summary>The configuration section PowerTraces reads (appsettings.json, environment variables,
/// user secrets, a key vault, ...). <c>services.AddPowerTraces()</c> reads it from the app's
/// <c>IConfiguration</c> when first needed; nothing is checked at startup.</summary>
/// <remarks>
/// Every key is optional. Each database package added in code (<c>.AddSqlServer()</c>,
/// <c>.AddClickHouse()</c>, ...) reads the section named after it:
/// <code>
/// "PowerTraces": {
///   "SqlServer": "Server=...",                          // one database, named "SqlServer"
///   "ClickHouse": {                                     // or several, named by their key
///     "Analytics": "Host=...",
///     "Archive":   { "ConnectionString": "Host=...", "MaxConcurrentQueries": 4 }
///   },
///   "Schema": "powertraces",                            // shared by every database
///   "RetentionSweepInterval": "01:00:00",               // the cleanup, in apps with the dashboard or the collector
///   "Exporter":  { "Databases": ["Analytics"], ...PowerTracesExporterOptions },
///   "Security":  { "Admins": { "admin": "..." }, "SigningKey": "...", ... },
///   "Dashboard": { "Disabled": false, "Path": "/otel", "Title": "...", "AllowedNetworks": [...], ... },
///   "Collector": { "Disabled": false, "Databases": ["Archive"], ...PowerTracesCollectorOptions }
/// }
/// </code>
/// With a single database package, <c>ConnectionStrings:PowerTraces</c> works too.
/// </remarks>
public static class PowerTracesConfiguration
{
    public const string DefaultSectionName = "PowerTraces";
    public const string DefaultDashboardPath = "/otel";

    /// <summary>The dashboard's path: <c>{section}:Dashboard:Path</c>, default <c>"/otel"</c>.</summary>
    public static string GetDashboardPath(IConfiguration configuration, string sectionName = DefaultSectionName) =>
        configuration.GetSection(sectionName)["Dashboard:Path"] is { Length: > 0 } path && !string.IsNullOrWhiteSpace(path)
            ? path
            : DefaultDashboardPath;
}
