namespace PowerTraces.Dashboard;

/// <summary>Which storage backend a dashboard store reads from. Each provider package's
/// <c>AddPowerTracesXxxDashboard(...)</c> registers its <see cref="Query.IDashboardStore"/> with it
/// (see <see cref="PowerTracesDashboardSources"/>), and <c>MapPowerTracesDashboard(prefix, provider)</c>
/// can still pick one store by it. SQL Server, PostgreSQL, MongoDB, MySQL, SQLite and ClickHouse ship built in;
/// support another backend by implementing <see cref="Query.IDashboardStore"/> yourself and
/// registering it with <see cref="PowerTracesDashboardSources.AddPowerTracesDashboardStore"/>.</summary>
public enum PowerTracesDatabaseProvider
{
    SqlServer,
    PostgreSql,
    MongoDb,
    MySql,
    Sqlite,
    ClickHouse,
}
