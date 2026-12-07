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

    /// <summary>Adds SQLite stores: every store under <c>PowerTraces:Stores</c> with
    /// <c>"Provider": "Sqlite"</c>, or, without a <c>Stores</c> section, one store from
    /// <c>PowerTraces:ConnectionString</c> (or <c>ConnectionStrings:PowerTraces</c>). Without any, it uses a local file, <c>powertraces.db</c>. The
    /// dashboard, the collector and <c>.AddExporter()</c> all use these stores.</summary>
    public static PowerTracesBuilder AddSqlite(this PowerTracesBuilder builder) =>
        builder.UseStoreProvider(Provider, useDefaultConnectionString: true);

    /// <summary>Adds one SQLite store set up in code, named <paramref name="name"/> (the name the
    /// dashboard's source picker shows and <c>Stores</c> settings refer to).</summary>
    /// <param name="builder">What <c>AddPowerTraces(...)</c> returned.</param>
    /// <param name="name">The store's name, unique among the app's stores.</param>
    /// <param name="connectionString">The database's connection string or file path.</param>
    /// <param name="configure">Schema, the dashboard's query limit, ...</param>
    public static PowerTracesBuilder AddSqlite(this PowerTracesBuilder builder, string name, string connectionString, Action<PowerTracesDashboardOptions>? configure = null) =>
        builder.AddStore(Provider, name, connectionString, configure);
}
