using PowerTraces.Dashboard;
using PowerTraces.Sqlite;

namespace PowerTraces;

public static class PowerTracesBuilderSqliteExtensions
{
    private static readonly PowerTracesStoreProvider Provider = new(
        PowerTracesDatabaseProvider.Sqlite,
        o => new SqliteDashboardStore(o),
        o => new SqliteStorageWriter(o),
        NormalizeConnectionString: SqliteConnections.Normalize,
        DefaultConnectionString: PowerTracesSqliteExtensions.DefaultPath);

    /// <summary>Adds the Sqlite databases listed under <c>PowerTraces:Sqlite</c>: one connection
    /// string (<c>"Sqlite": "..."</c>), or several by name (<c>"Sqlite": { "Main": "...", "Staging": "..." }</c>).
    /// Each name is what the dashboard shows. Without that section, and when it's the only kind
    /// added, <c>ConnectionStrings:PowerTraces</c> is used, and without that a local file, <c>powertraces.db</c>. The
    /// dashboard, the collector and <c>.AddExporter()</c> all use these databases.</summary>
    public static PowerTracesBuilder AddSqlite(this PowerTracesBuilder builder) =>
        builder.UseStoreProvider(Provider);

    /// <summary>Adds one SQLite store set up in code, named <paramref name="name"/> (the name the
    /// dashboard shows, and that <c>Exporter:Databases</c> and <c>Collector:Databases</c> refer to).</summary>
    /// <param name="builder">What <c>AddPowerTraces(...)</c> returned.</param>
    /// <param name="name">The store's name, unique among the app's stores.</param>
    /// <param name="connectionString">The database's connection string or file path.</param>
    /// <param name="configure">Schema, the dashboard's query limit, ...</param>
    public static PowerTracesBuilder AddSqlite(this PowerTracesBuilder builder, string name, string connectionString, Action<PowerTracesDashboardOptions>? configure = null) =>
        builder.AddStore(Provider, name, connectionString, configure);
}
