using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard.Query;
using PowerTraces.Storage;

namespace PowerTraces.Dashboard;

/// <summary>One registered store: what <c>MapPowerTracesDashboard</c> finds in DI and lists in
/// its source picker, and what <c>MapPowerTracesCollector</c> (PowerTraces.Collector) writes
/// received telemetry to. Registered by <see cref="PowerTracesDashboardSources.AddPowerTracesDashboardStore"/>.</summary>
public sealed record PowerTracesDashboardSource(string Name, PowerTracesDatabaseProvider Provider);

/// <summary>The app's databases, for the dashboard, the collector and the exporter: listed, and
/// their stores and writers looked up by name. Databases come from configuration
/// (<c>PowerTraces:SqlServer</c>, ...) and from code, and are found the first time something
/// asks.</summary>
public static class PowerTracesDashboardSources
{
    /// <summary>Registers a store set up in code, for the older <c>AddPowerTracesXxxDashboard(...)</c>
    /// methods and a custom <see cref="IDashboardStore"/>: it's listed with the others, under
    /// <see cref="PowerTracesDashboardOptions.Name"/> (default: the database's name). With
    /// <paramref name="createWriter"/>, the collector and the exporter can write to it too. A
    /// setting that's wrong leaves it out and is reported, when the databases are first listed.</summary>
    public static IServiceCollection AddPowerTracesDashboardStore(
        this IServiceCollection services, PowerTracesDatabaseProvider provider, PowerTracesDashboardOptions options,
        Func<PowerTracesDashboardOptions, IDashboardStore> create,
        Func<PowerTracesExporterOptions, IStorageWriter>? createWriter = null,
        Func<string, bool>? parsesConnectionString = null)
    {
        PowerTracesSettings.GetOrAdd(services, configuration: null, PowerTracesConfiguration.DefaultSectionName);
        var name = string.IsNullOrWhiteSpace(options.Name) ? DefaultName(provider) : options.Name!.Trim();
        var kind = new PowerTracesStoreProvider(provider, create,
            createWriter ?? (_ => throw new InvalidOperationException($"Store \"{name}\" was registered without a writer.")),
            ParsesConnectionString: parsesConnectionString);
        services.AddSingleton(new PowerTracesCodeStore(name, kind, options.ConnectionString, Configure: null, Finished: options)
        {
            CanWrite = createWriter is not null,
        });
        return services;
    }

    /// <summary>Every database that can be used, in order: those from configuration, by name,
    /// then those added in code, as added.</summary>
    public static IReadOnlyList<PowerTracesDashboardSource> GetSources(IServiceProvider services) =>
        Catalog(services)?.Entries.Select(e => e.Source).ToList() ?? [];

    /// <summary>The store the dashboard reads for the database named <paramref name="name"/>;
    /// <see langword="null"/> when there's none.</summary>
    public static IDashboardStore? GetStore(IServiceProvider services, string name) => Catalog(services)?.Find(name)?.Store;

    /// <summary>The store of the last database of <paramref name="provider"/>'s kind, for
    /// <c>MapPowerTracesDashboard(prefix, provider)</c>.</summary>
    public static IDashboardStore? GetStore(IServiceProvider services, PowerTracesDatabaseProvider provider) =>
        Catalog(services)?.Entries.LastOrDefault(e => e.Provider.Provider == provider)?.Store;

    /// <summary>The writer for the database named <paramref name="name"/>; <see langword="null"/>
    /// when there's none, or it can't be written to.</summary>
    public static IStorageWriter? GetWriter(IServiceProvider services, string name) =>
        Catalog(services)?.Find(name) is { CanWrite: true } entry ? entry.Writer : null;

    internal static PowerTracesStoreCatalog? Catalog(IServiceProvider services) => services.GetService<PowerTracesStoreCatalog>();

    /// <summary>"SQL Server", "PostgreSQL", "MongoDB", "MySQL", "SQLite" or "ClickHouse".</summary>
    public static string DefaultName(PowerTracesDatabaseProvider provider) => provider switch
    {
        PowerTracesDatabaseProvider.SqlServer => "SQL Server",
        PowerTracesDatabaseProvider.PostgreSql => "PostgreSQL",
        PowerTracesDatabaseProvider.MongoDb => "MongoDB",
        PowerTracesDatabaseProvider.MySql => "MySQL",
        PowerTracesDatabaseProvider.Sqlite => "SQLite",
        PowerTracesDatabaseProvider.ClickHouse => "ClickHouse",
        _ => provider.ToString(),
    };
}
