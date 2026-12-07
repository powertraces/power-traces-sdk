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

    /// <summary>Adds MySQL/MariaDB stores: every store under <c>PowerTraces:Stores</c> with
    /// <c>"Provider": "MySql"</c>, or, without a <c>Stores</c> section, one store from
    /// <c>PowerTraces:ConnectionString</c> (or <c>ConnectionStrings:PowerTraces</c>). The
    /// dashboard, the collector and <c>.AddExporter()</c> all use these stores.</summary>
    public static PowerTracesBuilder AddMySql(this PowerTracesBuilder builder) =>
        builder.UseStoreProvider(Provider, useDefaultConnectionString: true);

    /// <summary>Adds one MySQL/MariaDB store set up in code, named <paramref name="name"/> (the name the
    /// dashboard's source picker shows and <c>Stores</c> settings refer to).</summary>
    /// <param name="builder">What <c>AddPowerTraces(...)</c> returned.</param>
    /// <param name="name">The store's name, unique among the app's stores.</param>
    /// <param name="connectionString">The database's connection string.</param>
    /// <param name="configure">Schema, the dashboard's query limit, ...</param>
    public static PowerTracesBuilder AddMySql(this PowerTracesBuilder builder, string name, string connectionString, Action<PowerTracesDashboardOptions>? configure = null) =>
        builder.AddStore(Provider, name, connectionString, configure);
}
