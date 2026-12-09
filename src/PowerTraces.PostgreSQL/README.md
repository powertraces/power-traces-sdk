# PowerTraces.PostgreSQL

PostgreSQL provider for [PowerTraces](https://www.nuget.org/packages/PowerTraces) — exports
[OpenTelemetry](https://opentelemetry.io/) traces and logs straight to PostgreSQL via a connection
string (using [Npgsql](https://www.npgsql.org/)). No collector, no EF Core, no migrations project:
tables are created automatically the first time you write.

Runs on .NET 5 and later (`netstandard2.1` and `net8.0` builds).

## Install

```
dotnet add package PowerTraces.PostgreSQL
```

## Export traces and logs

```csharp
using OpenTelemetry.Trace;
using PowerTraces;

builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation());   // the instrumentation you want

builder.Services.AddPowerTraces()
    .AddPostgreSql()          // the database: PowerTraces:PostgreSql
    .AddExporter();       // this app's traces and logs, written there
```

```json
{
  "PowerTraces": {
    "PostgreSql": "Host=localhost;Database=telemetry;Username=app",
    "Schema": "powertraces",
    "Exporter": {
      "CommandTimeoutSeconds": 30,
      "ExcludePaths": [ "^/health$", "\\.(css|js|png|ico)$" ]
    }
  }
}
```

- **`Schema`** is the schema the tables live under. Default `powertraces`.
- **`ExcludePaths`** takes regular expressions, matched against the real path and the route; a
  match drops the whole trace.
- **The connection string** can also be `ConnectionStrings:PowerTraces`, when PostgreSql is the only
  kind of database added. Keep passwords out of the file: user secrets, or an environment variable
  (`PowerTraces__PostgreSql=...`).
- **Without configuration:** `.AddPostgreSql("Main", connectionString)`, and
  `.AddExporter(o => { o.CommandTimeoutSeconds = 60; o.ExcludePaths.Add(@"^/health$"); })`.
- **Code-only settings:** `OnExportError` is a callback, so it goes in code:
  `.AddExporter(o => o.OnExportError = ex => logger.LogWarning(ex, "PowerTraces export failed"))`.

Several databases of this kind are listed by name, each a connection string or an object with its
own `ConnectionString`, `Schema` and `MaxConcurrentQueries`; the name is what the dashboard shows:

```json
{ "PowerTraces": { "PostgreSql": { "Production": "...", "Staging": "..." } } }
```

Other kinds sit beside it, each with its own `.AddXxx()`; see the
[main README](https://github.com/powertraces/power-traces-sdk#the-databases).

The older calls still work, for apps already using them: `AddPowerTracesPostgreSqlExporter(connectionString)`
inside `WithTracing`/`WithLogging`, and `AddPowerTracesPostgreSqlDashboard(connectionString)`.

## View what you collected

Add [`PowerTraces.Dashboard`](https://www.nuget.org/packages/PowerTraces.Dashboard):

```csharp
builder.Services.AddPowerTraces()
    .AddPostgreSql()
    .AddExporter()
    .AddDashboard();
// ...
app.MapPowerTraces();
```

To also receive telemetry from other apps over OTLP, add
[`PowerTraces.Collector`](https://www.nuget.org/packages/PowerTraces.Collector) and `.AddCollector()`.

## What gets created

Tables under the `powertraces` Postgres schema (configurable): `Resources`, `Spans`, `Logs`,
`Traces`, `AttributeKeys`, `IgnoreRules`, `Settings` and `PinnedTraces` — plus the indexes the
dashboard's queries need. Creation is idempotent and lock-guarded (`pg_advisory_xact_lock`), so it's
safe for multiple instances to start at once. Rows are written with binary `COPY`.

The trace list reads `Traces` (one summary row per trace, upserted as spans arrive) rather than
grouping `Spans` on every request, so it stays in the milliseconds as the tables grow; list totals
stop counting at 10,000 (shown as "10,000+"). Attribute values live only in each row's attribute
JSON, which attribute filters read — there's no per-attribute index, so a filter scans the rows
the other filters (time range, service, errors) leave. `AttributeKeys` lists every attribute key
seen, for the dashboard's attribute picker.

**Upgrading a database written by an earlier version:** missing tables are created (and the trace
summaries backfilled from existing spans) once, the first time the new version starts. The
`SpanAttributes`/`LogAttributes` index tables earlier versions wrote are dropped after their keys
are copied into `AttributeKeys`.

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
