# PowerTraces.MongoDb

MongoDB provider for [PowerTraces](https://www.nuget.org/packages/PowerTraces) — exports
[OpenTelemetry](https://opentelemetry.io/) traces and logs straight to MongoDB via a connection
string (using the official `MongoDB.Driver`). No collector, no EF Core: collections and indexes
are created automatically the first time you write.

Runs on .NET 5 and later (`netstandard2.1` and `net8.0` builds).

## Install

```
dotnet add package PowerTraces.MongoDb
```

## Export traces and logs

```csharp
using OpenTelemetry.Trace;
using PowerTraces;

builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation());   // the instrumentation you want

builder.Services.AddPowerTraces()
    .AddMongoDb()          // the database: PowerTraces:MongoDb
    .AddExporter();       // this app's traces and logs, written there
```

```json
{
  "PowerTraces": {
    "MongoDb": "mongodb://localhost:27017/telemetry",
    "Schema": "powertraces",
    "Exporter": {
      "CommandTimeoutSeconds": 30,
      "ExcludePaths": [ "^/health$", "\\.(css|js|png|ico)$" ]
    }
  }
}
```

- **`Schema`** is the collection-name prefix the tables live under. Default `powertraces`.
- **`ExcludePaths`** takes regular expressions, matched against the real path and the route; a
  match drops the whole trace.
- **The connection string** can also be `ConnectionStrings:PowerTraces`, when MongoDb is the only
  kind of database added. Keep passwords out of the file: user secrets, or an environment variable
  (`PowerTraces__MongoDb=...`).
- **Without configuration:** `.AddMongoDb("Main", connectionString)`, and
  `.AddExporter(o => { o.CommandTimeoutSeconds = 60; o.ExcludePaths.Add(@"^/health$"); })`.
- **Code-only settings:** `OnExportError` is a callback, so it goes in code:
  `.AddExporter(o => o.OnExportError = ex => logger.LogWarning(ex, "PowerTraces export failed"))`.

Several databases of this kind are listed by name, each a connection string or an object with its
own `ConnectionString`, `Schema` and `MaxConcurrentQueries`; the name is what the dashboard shows:

```json
{ "PowerTraces": { "MongoDb": { "Production": "...", "Staging": "..." } } }
```

Other kinds sit beside it, each with its own `.AddXxx()`; see the
[main README](https://github.com/powertraces/power-traces-sdk#the-databases).

The older calls still work, for apps already using them: `AddPowerTracesMongoDbExporter(connectionString)`
inside `WithTracing`/`WithLogging`, and `AddPowerTracesMongoDbDashboard(connectionString)`.

## View what you collected

Add [`PowerTraces.Dashboard`](https://www.nuget.org/packages/PowerTraces.Dashboard):

```csharp
builder.Services.AddPowerTraces()
    .AddMongoDb()
    .AddExporter()
    .AddDashboard();
// ...
app.MapPowerTraces();
```

To also receive telemetry from other apps over OTLP, add
[`PowerTraces.Collector`](https://www.nuget.org/packages/PowerTraces.Collector) and `.AddCollector()`.

## What gets created

Collections prefixed with `powertraces_` (configurable): `Resources`, `Spans`, `Logs`, `Traces`,
`IgnoreRules`, `AttributeKeys` (every attribute key seen, for the dashboard's attribute picker),
`Settings`, `PinnedTraces` and `Counters` (backs sequential log ids, so log records look identical across every
provider). Search uses escaped regex filters; resource deduplication is a single atomic upsert.

Each `Traces` document is upserted as spans arrive and carries the trace's summary plus the distinct
span names, resource ids and attribute key/value pairs of all its spans, so every trace-list filter
is one indexed query on one collection; log documents carry an indexed attribute array the same way.
Data written by an earlier version is migrated once, on first start (recorded in `Counters`).

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
