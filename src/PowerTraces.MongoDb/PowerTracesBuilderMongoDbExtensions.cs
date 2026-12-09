using MongoDB.Driver;
using PowerTraces.Dashboard;
using PowerTraces.MongoDb;

namespace PowerTraces;

public static class PowerTracesBuilderMongoDbExtensions
{
    private static readonly PowerTracesStoreProvider Provider = new(
        PowerTracesDatabaseProvider.MongoDb,
        o => new MongoDashboardStore(o),
        o => new MongoStorageWriter(o),
        ParsesConnectionString: Parses);

    /// <summary>Whether the MongoDB.Driver driver can read <paramref name="cs"/>.</summary>
    internal static bool Parses(string cs)
    {
        try
        {
            _ = MongoUrl.Create(cs);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Adds the MongoDb databases listed under <c>PowerTraces:MongoDb</c>: one connection
    /// string (<c>"MongoDb": "..."</c>), or several by name (<c>"MongoDb": { "Main": "...", "Staging": "..." }</c>).
    /// Each name is what the dashboard shows. Without that section, and when it's the only kind
    /// added, <c>ConnectionStrings:PowerTraces</c> is used. The
    /// dashboard, the collector and <c>.AddExporter()</c> all use these databases.</summary>
    public static PowerTracesBuilder AddMongoDb(this PowerTracesBuilder builder) =>
        builder.UseStoreProvider(Provider);

    /// <summary>Adds one MongoDB store set up in code, named <paramref name="name"/> (the name the
    /// dashboard shows, and that <c>Exporter:Databases</c> and <c>Collector:Databases</c> refer to).</summary>
    /// <param name="builder">What <c>AddPowerTraces(...)</c> returned.</param>
    /// <param name="name">The store's name, unique among the app's stores.</param>
    /// <param name="connectionString">The database's connection string.</param>
    /// <param name="configure">Schema, the dashboard's query limit, ...</param>
    public static PowerTracesBuilder AddMongoDb(this PowerTracesBuilder builder, string name, string connectionString, Action<PowerTracesDashboardOptions>? configure = null) =>
        builder.AddStore(Provider, name, connectionString, configure);
}
