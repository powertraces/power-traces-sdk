# PowerTraces.ClickHouse

ClickHouse provider for [PowerTraces](https://www.nuget.org/packages/PowerTraces): exports
[OpenTelemetry](https://opentelemetry.io/) traces and logs straight to ClickHouse through a
connection string (using [ClickHouse.Driver](https://www.nuget.org/packages/ClickHouse.Driver)).
There's no collector, no EF Core and no migrations project: the tables are created automatically
the first time you write.

Choose it for large volumes. Writes are plain bulk inserts, the tables are compressed column
stores, and retention is ClickHouse's own TTL, so nothing has to sweep old rows.

It runs on .NET 8 and later (a `net8.0` build), against ClickHouse 24.8 or later, self-hosted or
ClickHouse Cloud.

## Install

```
dotnet add package PowerTraces.ClickHouse
```

## Export traces and logs

```csharp
using OpenTelemetry.Trace;
using PowerTraces;

builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation());   // the instrumentation you want

builder.Services.AddPowerTraces()
    .AddClickHouse()     // the database: PowerTraces:ClickHouse
    .AddExporter();      // this app's traces and logs, written there
```

```json
{
  "PowerTraces": {
    "ClickHouse": "Host=localhost;Port=8123;Username=default;Password=...",
    "Schema": "powertraces",
    "Exporter": {
      "CommandTimeoutSeconds": 30,
      "ExcludePaths": [ "^/health$", "\\.(css|js|png|ico)$" ]
    }
  }
}
```

- **`Schema`** is the ClickHouse database the tables live in, created if it's missing. Default
  `powertraces`.
- **The connection string** is ClickHouse.Driver's (`Host`, `Port`, `Username`, `Password`, and
  `Protocol=https` with port 8443 for ClickHouse Cloud). It can also be `ConnectionStrings:PowerTraces`,
  when ClickHouse is the only kind of database added. Keep passwords out of the file: use user
  secrets, or an environment variable (`PowerTraces__ClickHouse=...`).
- **Without configuration:** `.AddClickHouse("Main", connectionString)`.

Several databases of this kind are listed by name, each a connection string or an object with its
own `ConnectionString`, `Schema` and `MaxConcurrentQueries`; the name is what the dashboard shows:

```json
{ "PowerTraces": { "ClickHouse": { "Analytics": "Host=...", "Archive": { "ConnectionString": "Host=...", "Schema": "archive" } } } }
```

Other kinds sit beside it, each with its own `.AddXxx()`; see the
[main README](https://github.com/powertraces/power-traces-sdk#the-databases).

`AddPowerTracesClickHouseExporter(connectionString)` inside `WithTracing`/`WithLogging`, and
`AddPowerTracesClickHouseDashboard(connectionString)`, work too.

## View what you collected

Add [`PowerTraces.Dashboard`](https://www.nuget.org/packages/PowerTraces.Dashboard):

```csharp
builder.Services.AddPowerTraces()
    .AddClickHouse()
    .AddExporter()
    .AddDashboard();
// ...
app.MapPowerTraces();
```

Everything the dashboard offers works as on the other databases: the trace list and search, field
filters, facets, the overview charts, logs, ignore rules, retention and pinned traces.

## What gets created

| Table | Engine | What it holds |
|---|---|---|
| `Spans` | MergeTree, by trace id, weekly partitions | every span |
| `Logs` | MergeTree, by time, weekly partitions | every log, with indexes on the trace id, the lowercased body (n-grams) and the attribute keys and values |
| `Traces` | AggregatingMergeTree, by trace id | one row per trace and batch, which ClickHouse folds into the trace's summary (start, end, error, span count, root span) |
| `TraceTimes` | MergeTree, by time | when each trace started, so the trace list finds a time range without reading every summary |
| `SearchTerms` | MergeTree, by term | the search index, built the same way as on every other database |
| `Resources`, `AttributeKeys` | ReplacingMergeTree | the services and attribute keys seen, for the filters and the attribute picker |
| `Settings`, `IgnoreRules`, `PinnedTraces` | ReplacingMergeTree with a version and a deleted flag | a change or a delete inserts a newer version, and reads use `FINAL` |

Partitions are weekly, never daily, so the number of parts stays low. Every statement is
`IF NOT EXISTS`, so several instances can start at once. List totals stop counting at 10,000 (shown
as "10,000+").

Log ids are made from the time when the log is written (milliseconds, a random number for the
process and a counter), so writing a log never waits on the database for an id.

## Retention

Set the policy on the dashboard's **Retention** page, as with every database. ClickHouse applies it
differently:

- **Each row is written with the time it expires** (`ExpiresAt`), worked out from the policy: a
  span from its trace's start, a log from its own time. Each table's TTL deletes rows when that time
  comes, in ClickHouse's background merges. There's no sweep to run, and **Run cleanup now** has
  nothing to delete.
- **Changing the policy** applies to everything already stored as well: saving it updates
  `ExpiresAt` on every table, as ClickHouse mutations that run in the background. On large tables
  that rewrites the column once, so change the policy now and then, not in a loop.
- **Pinning a trace** updates `ExpiresAt` on that trace's rows and its logs, so they never expire.
  Unpinning gives them back the expiry the policy gives them.
- **Keeping failed traces:** a span batch that holds a trace's error is kept with the trace's
  summary; spans of the same trace written in an earlier batch, without the error, are kept from
  the next time the policy is saved. Error logs are kept one by one, exactly.

Writers read the policy and the pinned traces at most every 30 seconds, so a change reaches new
rows within about 30 seconds.

## Deleting traces

When an ignore rule or an excluded path drops a trace whose first spans were already written,
those spans are deleted with ClickHouse's lightweight `DELETE`. They disappear from every query at
once, and from disk at the next merge.

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
