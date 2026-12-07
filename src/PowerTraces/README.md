# PowerTraces

The base package for exporting [OpenTelemetry](https://opentelemetry.io/) traces and logs straight
to a database via a connection string — no collector, no EF Core. Tables/collections are created
automatically on first use.

Runs on .NET 5 and later (`netstandard2.1` and `net8.0` builds).

This package is database-agnostic on its own — it defines the shapes (`IStorageWriter`,
`IDashboardStore`) and the shared exporter plumbing. To actually write anywhere, add **one** of the
provider packages:

| Package | Database |
|---|---|
| [`PowerTraces.MSSQL`](https://www.nuget.org/packages/PowerTraces.MSSQL) | SQL Server |
| [`PowerTraces.PostgreSQL`](https://www.nuget.org/packages/PowerTraces.PostgreSQL) | PostgreSQL |
| [`PowerTraces.MongoDb`](https://www.nuget.org/packages/PowerTraces.MongoDb) | MongoDB |
| [`PowerTraces.MySQL`](https://www.nuget.org/packages/PowerTraces.MySQL) | MySQL / MariaDB |
| [`PowerTraces.Sqlite`](https://www.nuget.org/packages/PowerTraces.Sqlite) | SQLite (a local file, no database server) |
| [`PowerTraces.ClickHouse`](https://www.nuget.org/packages/PowerTraces.ClickHouse) | ClickHouse (large volumes; retention through ClickHouse's TTL) |

And to see what's collected, add [`PowerTraces.Dashboard`](https://www.nuget.org/packages/PowerTraces.Dashboard)
— an embedded traces/logs viewer UI you mount with one line.

## Quick start

```csharp
// after: dotnet add package PowerTraces.MSSQL
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddPowerTracesMsSqlExporter(connectionString))
    .WithLogging(l => l.AddPowerTracesMsSqlExporter(connectionString));
```

That's it — spans and logs start landing in SQL Server under the `powertraces` schema, tables created
automatically.

## Exceptions with source snapshots

`Activity.RecordExceptionWithSource(ex)` records an exception with its frames and the code around
each of the app's own lines. `.AddSourceSnapshots()` on `AddPowerTraces(...)` (or
`AddPowerTracesSourceSnapshots()` on the tracer) does the same for every exception recorded with
`Activity.AddException`, including the instrumentation's. Both work without a database package, so
an app that sends its telemetry over OTLP to PowerTraces.Collector gets them too.

## Tracing your own services

`.AddServiceTracing<T>()` (one service, by its interface or class) and `.AddAssemblyTracing<T>()`
(every service of `T`'s assembly) on `AddPowerTraces(...)` record a span for every call through the
services' interfaces (`IOrderService.PlaceAsync`), with failures and, optionally, arguments. Call
them as often as needed, after registering the services; see the
[main README](https://github.com/powertraces/power-traces-sdk#tracing-your-own-services).
In an [ABP Framework](https://abp.io) app, add
[`PowerTraces.Abp`](https://www.nuget.org/packages/PowerTraces.Abp) so they work through ABP's
interceptors, auto API controllers included.

## Extending to another database

Implement `IStorageWriter` (write side) and, if you also want dashboard support, `IDashboardStore`
(read side) — both defined in this package. Then either call the generic entry point directly:

```csharp
tracing.AddPowerTracesExporter(new MyStorageWriter(options), options);
```

or package it up the same way the built-in providers do: a small `AddPowerTracesMyDbExporter(...)`
extension method, plus `AddPowerTracesMyDbDashboard(...)` registering your `IDashboardStore` under a
DI key so `PowerTraces.Dashboard` can resolve it.

Optional pieces the built-in providers all implement:

- `IIgnoreRuleSource` on the writer (and `IIgnoreRuleStore` on the dashboard store) — the exporter
  then applies ignore rules created from the dashboard. Read them through `IgnoreRuleCache` so an
  export doesn't cost a query.
- `IStorageWriter.DeleteTracesAsync` — purges spans already written for a trace whose root turns
  out to be ignored.
- `IDashboardStore.GetOverviewAsync` — the Overview page's charts.

For another **SQL** database, most of this is already written: derive from `SqlDashboardStore` with
your own `SqlDialect` (quoting, paging, LIKE escaping, time bucketing) and reuse `SqlIgnoreRules`;
only the writer and the DDL are yours to write. `TraceSummary.FromBatch` gives you the per-trace
summary rows the shared queries read, and `SqlAttributeKeys.RecordAsync` keeps the attribute-key
list up to date. Your dialect's `JsonAttributeText` is how attribute filters read the JSON.

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
