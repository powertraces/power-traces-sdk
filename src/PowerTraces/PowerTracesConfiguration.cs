using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using PowerTraces.Dashboard;

namespace PowerTraces;

/// <summary>Reads PowerTraces' settings from configuration (appsettings.json, environment
/// variables, user secrets, a key vault, ...), for the <c>IConfiguration</c> overloads of each
/// provider's <c>AddPowerTracesXxxExporter</c>/<c>AddPowerTracesXxxDashboard</c> and of
/// <c>MapPowerTracesDashboard</c>. Those call it for you; it's public so a custom provider can offer
/// the same overloads.</summary>
/// <remarks>
/// The section (default <c>"PowerTraces"</c>) looks like this; every key is optional except a
/// connection string:
/// <code>
/// "PowerTraces": {
///   "ConnectionString": "...",           // or ConnectionStrings:PowerTraces
///   "Schema": "powertraces",             // shared by the exporter and the dashboard
///   "Exporter":  { ...PowerTracesExporterOptions },
///   "Dashboard": {
///     "Prefix": "/otel",
///     "Store":    { ...PowerTracesDashboardOptions },
///     "Ui":       { ...PowerTracesDashboardUiOptions },
///     "Security": { ...PowerTracesDashboardSecurityOptions }
///   }
/// }
/// </code>
/// </remarks>
public static class PowerTracesConfiguration
{
    public const string DefaultSectionName = "PowerTraces";
    public const string DefaultDashboardPrefix = "/otel";

    /// <summary>The database the exporter writes to: <c>{section}:Exporter:ConnectionString</c>,
    /// else <c>{section}:ConnectionString</c>, else <c>ConnectionStrings:PowerTraces</c> (named
    /// after the section). Empty when none is set: the exporter is then skipped and the problem
    /// reported, not thrown.</summary>
    public static string GetExporterConnectionString(IConfiguration configuration, string sectionName = DefaultSectionName)
    {
        var section = configuration.GetSection(sectionName);
        return FirstSet(section["Exporter:ConnectionString"], section["ConnectionString"], configuration.GetConnectionString(section.Key))
            ?? "";   // reported where it's used (the exporter or store is skipped), not thrown
    }

    /// <summary>The database the dashboard reads: <c>{section}:Dashboard:Store:ConnectionString</c>,
    /// else <c>{section}:ConnectionString</c>, else <c>ConnectionStrings:PowerTraces</c> (named
    /// after the section). Empty when none is set: the store is then left out and the problem
    /// reported, not thrown.</summary>
    public static string GetDashboardConnectionString(IConfiguration configuration, string sectionName = DefaultSectionName)
    {
        var section = configuration.GetSection(sectionName);
        return FirstSet(section["Dashboard:Store:ConnectionString"], section["ConnectionString"], configuration.GetConnectionString(section.Key))
            ?? "";
    }

    /// <summary>The dashboard's mount path: <c>{section}:Dashboard:Prefix</c>, default
    /// <c>"/otel"</c>.</summary>
    public static string GetDashboardPrefix(IConfiguration configuration, string sectionName = DefaultSectionName) =>
        FirstSet(configuration.GetSection(sectionName)["Dashboard:Prefix"]) ?? DefaultDashboardPrefix;

    /// <summary>Applies <c>{section}:Schema</c> and <c>{section}:Exporter</c>, leaves out requests to
    /// the dashboard's own prefix (so browsing it doesn't fill the trace list), then runs
    /// <paramref name="configure"/> for whatever only code can set.</summary>
    public static Action<PowerTracesExporterOptions> ConfigureExporter(IConfiguration configuration, string sectionName = DefaultSectionName, Action<PowerTracesExporterOptions>? configure = null)
    {
        var section = configuration.GetSection(sectionName);
        return options =>
        {
            // The provider has already resolved (and, for SQLite, normalized) the connection string.
            var connectionString = options.ConnectionString;
            if (FirstSet(section["Schema"]) is { } schema)
            {
                options.Schema = schema;
            }

            section.GetSection("Exporter").Bind(options);
            options.ConnectionString = connectionString;

            var dashboardPattern = "^" + Regex.Escape(GetDashboardPrefix(configuration, sectionName).TrimEnd('/')) + "(/|$)";
            if (!options.ExcludePaths.Contains(dashboardPattern, StringComparer.OrdinalIgnoreCase))
            {
                options.ExcludePaths.Add(dashboardPattern);
            }

            configure?.Invoke(options);
        };
    }

    /// <summary>Applies <c>{section}:Schema</c> and <c>{section}:Dashboard:Store</c>, then runs
    /// <paramref name="configure"/>.</summary>
    public static Action<PowerTracesDashboardOptions> ConfigureDashboardStore(IConfiguration configuration, string sectionName = DefaultSectionName, Action<PowerTracesDashboardOptions>? configure = null)
    {
        var section = configuration.GetSection(sectionName);
        return options =>
        {
            var connectionString = options.ConnectionString;
            if (FirstSet(section["Schema"]) is { } schema)
            {
                options.Schema = schema;
            }

            section.GetSection("Dashboard:Store").Bind(options);
            options.ConnectionString = connectionString;
            configure?.Invoke(options);
        };
    }

    private static string? FirstSet(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
