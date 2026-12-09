# PowerTraces.Sqlite

SQLite provider for [PowerTraces](https://www.nuget.org/packages/PowerTraces) — exports
[OpenTelemetry](https://opentelemetry.io/) traces and logs to a local SQLite file. No database
server, no collector, no migrations: the file and its tables are created the first time you write.
Good for local development, single-server apps and small deployments.

Runs on .NET 5 and later (`netstandard2.1` and `net8.0` builds).

## Install

```
dotnet add package PowerTraces.Sqlite
```

## Export traces and logs

```csharp
using OpenTelemetry.Trace;
using PowerTraces;

builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation());   // the instrumentation you want

builder.Services.AddPowerTraces()
    .AddSqlite()          // the database: PowerTraces:Sqlite
    .AddExporter();       // this app's traces and logs, written there
```

```json
{
  "PowerTraces": {
    "Sqlite": "telemetry/traces.db",
    "Schema": "powertraces",
    "Exporter": {
      "CommandTimeoutSeconds": 30,
      "ExcludePaths": [ "^/health$", "\\.(css|js|png|ico)$" ]
    }
  }
}
```

A file path is enough for SQLite (`"telemetry/traces.db"`); a full connection string
(`"Data Source=telemetry/traces.db;Default Timeout=30"`) works too. With nothing configured,
`.AddSqlite()` uses `powertraces.db`; the file and its folder are created on first use.

- **`Schema`** is the table-name prefix (SQLite has no schemas) the tables live under. Default `powertraces`.
- **`ExcludePaths`** takes regular expressions, matched against the real path and the route; a
  match drops the whole trace.
- **The connection string** can also be `ConnectionStrings:PowerTraces`, when SQLite is the only
  kind of database added, or an environment variable (`PowerTraces__Sqlite=...`).
- **Without configuration:** `.AddSqlite("Main", connectionString)`, and
  `.AddExporter(o => { o.CommandTimeoutSeconds = 60; o.ExcludePaths.Add(@"^/health$"); })`.
- **Code-only settings:** `OnExportError` is a callback, so it goes in code:
  `.AddExporter(o => o.OnExportError = ex => logger.LogWarning(ex, "PowerTraces export failed"))`.

Several databases of this kind are listed by name, each a connection string or an object with its
own `ConnectionString`, `Schema` and `MaxConcurrentQueries`; the name is what the dashboard shows:

```json
{ "PowerTraces": { "Sqlite": { "Main": "telemetry/main.db", "Archive": "telemetry/archive.db" } } }
```

Other kinds sit beside it, each with its own `.AddXxx()`; see the
[main README](https://github.com/powertraces/power-traces-sdk#the-databases).

The older calls still work, for apps already using them: `AddPowerTracesSqliteExporter(connectionString)`
inside `WithTracing`/`WithLogging`, and `AddPowerTracesSqliteDashboard(connectionString)`.

## View what you collected

Add [`PowerTraces.Dashboard`](https://www.nuget.org/packages/PowerTraces.Dashboard):

```csharp
builder.Services.AddPowerTraces()
    .AddSqlite()
    .AddExporter()
    .AddDashboard();
// ...
app.MapPowerTraces();
```

To also receive telemetry from other apps over OTLP, add
[`PowerTraces.Collector`](https://www.nuget.org/packages/PowerTraces.Collector) and `.AddCollector()`.

## What gets created

Tables prefixed with `powertraces_` (configurable): `Resources`, `Spans`, `Logs`, `Traces`,
`AttributeKeys`, `IgnoreRules`, `Settings` and `PinnedTraces`, plus the indexes the dashboard's
queries need. The file is switched to WAL journaling, so the dashboard reads while the exporter
writes. Timestamps are stored as ISO-8601 text.

The trace list reads `Traces` (one summary row per trace, upserted as spans arrive). Attribute
filters read each row's attribute JSON with `json_extract`, scanning the rows the other filters
leave; `AttributeKeys` lists every key seen, for the dashboard's attribute picker.

## Trade-offs

- SQLite allows one writer at a time. Batches from several app instances sharing one file take
  turns (each waits up to `CommandTimeoutSeconds`). Keep the file on a local disk, not a network
  share.
- Case-insensitive matching (search, *contains* filters) folds ASCII letters only.

If you outgrow it, switch to [`PowerTraces.PostgreSQL`](https://www.nuget.org/packages/PowerTraces.PostgreSQL),
[`PowerTraces.MSSQL`](https://www.nuget.org/packages/PowerTraces.MSSQL),
[`PowerTraces.MySQL`](https://www.nuget.org/packages/PowerTraces.MySQL) or
[`PowerTraces.MongoDb`](https://www.nuget.org/packages/PowerTraces.MongoDb) — same contract, a
real database server.

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
