using MySqlConnector;
using PowerTraces.Dashboard;
using PowerTraces.MySQL;

namespace PowerTraces;

public static class PowerTracesBuilderMySqlExtensions
{
    private static readonly PowerTracesStoreProvider Provider = new(
        PowerTracesDatabaseProvider.MySql,
        o => new MySqlDashboardStore(o),
        o => new MySqlStorageWriter(o),
        ParsesConnectionString: Parses);

    /// <summary>Whether the MySqlConnector driver can read <paramref name="cs"/>.</summary>
    internal static bool Parses(string cs)
    {
        try
        {
            _ = new MySqlConnectionStringBuilder(cs);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Adds the MySql databases listed under <c>PowerTraces:MySql</c>: one connection
    /// string (<c>"MySql": "..."</c>), or several by name (<c>"MySql": { "Main": "...", "Staging": "..." }</c>).
    /// Each name is what the dashboard shows. Without that section, and when it's the only kind
    /// added, <c>ConnectionStrings:PowerTraces</c> is used. The
    /// dashboard, the collector and <c>.AddExporter()</c> all use these databases.</summary>
    public static PowerTracesBuilder AddMySql(this PowerTracesBuilder builder) =>
        builder.UseStoreProvider(Provider);

    /// <summary>Adds one MySQL/MariaDB store set up in code, named <paramref name="name"/> (the name the
    /// dashboard shows, and that <c>Exporter:Databases</c> and <c>Collector:Databases</c> refer to).</summary>
    /// <param name="builder">What <c>AddPowerTraces(...)</c> returned.</param>
    /// <param name="name">The store's name, unique among the app's stores.</param>
    /// <param name="connectionString">The database's connection string.</param>
    /// <param name="configure">Schema, the dashboard's query limit, ...</param>
    public static PowerTracesBuilder AddMySql(this PowerTracesBuilder builder, string name, string connectionString, Action<PowerTracesDashboardOptions>? configure = null) =>
        builder.AddStore(Provider, name, connectionString, configure);
}
