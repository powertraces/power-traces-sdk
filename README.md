# PowerTraces

A .NET library that exports [OpenTelemetry](https://opentelemetry.io/) traces and logs straight to
a database via a connection string, plus an embedded UI to browse them — no collector process, no
EF Core, no migrations. Point it at SQL Server, PostgreSQL, MongoDB, MySQL, SQLite or ClickHouse and it creates its
own tables/collections on first use.

```csharp
builder.Services.AddPowerTraces()
    .AddSqlServer()      // the database: PowerTraces:SqlServer in appsettings.json
    .AddExporter()       // this app's own traces and logs
    .AddDashboard();     // the UI

var app = builder.Build();
app.MapPowerTraces();
```

That's the whole setup. Open `/otel` for an overview of traffic, errors and latency, a waterfall
trace view (critical-path highlighting, grouped/humanized attributes, sensitive-value masking), a
filterable log stream, ignore rules and retention — in a light or dark theme.

## Packages

| Package | What it is |
|---|---|
| [`PowerTraces`](src/PowerTraces) | Base package — `IStorageWriter`/`IDashboardStore` abstractions, shared exporter plumbing. Everything else depends on this. |
| [`PowerTraces.MSSQL`](src/PowerTraces.MSSQL) | SQL Server provider |
| [`PowerTraces.PostgreSQL`](src/PowerTraces.PostgreSQL) | PostgreSQL provider |
| [`PowerTraces.MongoDb`](src/PowerTraces.MongoDb) | MongoDB provider |
| [`PowerTraces.MySQL`](src/PowerTraces.MySQL) | MySQL / MariaDB provider |
| [`PowerTraces.Sqlite`](src/PowerTraces.Sqlite) | SQLite provider — a local file, no database server |
| [`PowerTraces.ClickHouse`](src/PowerTraces.ClickHouse) | ClickHouse provider — for large volumes; retention through ClickHouse's own TTL |
| [`PowerTraces.Dashboard`](src/PowerTraces.Dashboard) | Embedded traces/logs viewer UI + query API |
| [`PowerTraces.Collector`](src/PowerTraces.Collector) | OTLP receiver (gRPC and HTTP): other apps send their traces and logs, and they're written to the same stores |
| [`PowerTraces.Abp`](src/PowerTraces.Abp) | Service tracing for [ABP Framework](https://abp.io) apps, through ABP's own interceptors |
| [`PowerTraces.AspNetCore`](src/PowerTraces.AspNetCore) | `app.MapPowerTraces()`; comes with the dashboard and the collector, never installed on its own |

You need the base package (pulled in transitively), **one** provider package for whatever database
you use, and the dashboard package if you want the UI. Each package has its own README with
install instructions and a quick-start snippet.

## Supported .NET versions

| Package | Target frameworks | Runs on |
|---|---|---|
| `PowerTraces` and every provider package except ClickHouse | `netstandard2.1`, `net8.0` | .NET 5 and later (plus .NET Core 3.x, Mono, Unity — anything that implements .NET Standard 2.1) |
| `PowerTraces.Dashboard`, `PowerTraces.AspNetCore` | `net6.0`, `net7.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0` | ASP.NET Core 6 and later |
| `PowerTraces.Collector` | `net8.0`, `net9.0`, `net10.0`, `net11.0` | ASP.NET Core 8 and later (the gRPC server's minimum) |
| `PowerTraces.Abp` | `net8.0`, `net9.0`, `net10.0`, `net11.0` | ABP 8 and later (each build against the ABP version for that .NET) |
| `PowerTraces.ClickHouse` | `net8.0` | .NET 8 and later (the ClickHouse driver has no .NET Standard build) |

Apps on .NET 8 or later get the `net8.0` build, which uses the framework's own APIs; older runtimes
get the `netstandard2.1` build, which has small built-in fallbacks for the APIs they lack. The
dashboard needs Minimal APIs, so it can't run on .NET 5 or older. .NET Framework isn't supported
(it doesn't implement .NET Standard 2.1).

On the netstandard2.1 build, PostgreSQL uses Npgsql 8.0.x (the last line with a .NET Standard
build); everything else uses the same dependency versions on every target.

**.NET 5, 6 and 7 apps:** OpenTelemetry 1.15.3 and later (every earlier release has a known
vulnerability) depends on `Microsoft.Extensions.*` 10.x, whose packages print a build warning such as
*"Microsoft.Extensions.Logging.Abstractions 10.0.0 doesn't support net6.0 and has not been tested
with it"* on runtimes older than .NET 8. The packages work there (they load their
.NET Standard builds); to hide the warning, add this to your app's `.csproj`:

```xml
<PropertyGroup>
  <SuppressTfmSupportBuildWarnings>true</SuppressTfmSupportBuildWarnings>
</PropertyGroup>
```

Don't see your database? Implement `IStorageWriter` (and `IDashboardStore` for dashboard support)
yourself — both are public interfaces in the base package, and the four built-in providers are
ordinary implementations of the same contract, not special-cased internally.

## Setting it up

Everything goes through one builder. Each package adds its own methods to it, so you only see the
parts you installed:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation());   // the instrumentation you want, as usual

builder.Services.AddPowerTraces()
    .AddSqlServer()        // PowerTraces.MSSQL — the databases (one .AddXxx() per kind you use)
    .AddPostgreSql()       // PowerTraces.PostgreSQL
    .AddExporter()         // this app's own traces and logs
    .AddDashboard()        // PowerTraces.Dashboard
    .AddCollector();       // PowerTraces.Collector — other apps' telemetry, over OTLP

var app = builder.Build();
app.MapPowerTraces();      // maps the dashboard and the collector, whichever were added
```

`AddPowerTraces()` reads the `PowerTraces` section of the app's own configuration
(`appsettings.json`, environment variables, user secrets, a key vault, ...), so there's nothing to
pass it. Each part reads its settings when it's first used, not while services are registered, and
nothing is checked at startup: a mistake is reported, never thrown (see below).

| Method | Package | What it adds |
|---|---|---|
| `AddPowerTraces()` | `PowerTraces` | The builder. Reads the `PowerTraces` section; `AddPowerTraces(configuration, "Section")` reads another one. |
| `.AddSqlServer()`, `.AddPostgreSql()`, `.AddMySql()`, `.AddMongoDb()`, `.AddSqlite()`, `.AddClickHouse()` | that database's package | The databases of that kind listed in configuration, or one in code: `.AddSqlServer("Main", connectionString)`. |
| `.AddExporter(o => ...)` | `PowerTraces` | Writes this app's traces and logs to the databases. It joins the app's OpenTelemetry setup by itself: no `AddPowerTracesXxxExporter` inside `WithTracing`/`WithLogging`. |
| `.AddBodyCapture()`, `.AddHeaderCapture()`, `.AddUserCapture()` | `PowerTraces.AspNetCore` | Record request and response bodies, headers and the signed-in user's claims on spans, for requests the app receives and calls it makes (see its [README](src/PowerTraces.AspNetCore)). |
| `.AddSourceSnapshots(o => ...)` | `PowerTraces` | Adds the code around each line to every exception the app records, whatever the spans are sent with (see [Exceptions with source snapshots](#exceptions-with-source-snapshots)). |
| `.AddServiceTracing<T>()`, `.AddAssemblyTracing<T>()` | `PowerTraces` | A span for every call to one service, or to every service of an assembly, through their interfaces (see [Tracing your own services](#tracing-your-own-services)). |
| `.AddDashboard(o => ...)` | `PowerTraces.Dashboard` | The UI, over every database. |
| `.AddCollector(o => ...)` | `PowerTraces.Collector` | An OTLP receiver writing to the databases. |
| `app.MapPowerTraces()` | `PowerTraces.AspNetCore` (comes with the two above) | Serves the dashboard and the collector. |

Settings go in configuration, in `services.Configure<T>(...)`, or in `.AddXxx(o => ...)`, applied
in that order. What the endpoints need (a policy, a host, a rate limit) goes on
`MapPowerTraces()`, for one part or for all of them:

```csharp
app.MapPowerTraces()
   .WithDashboard(e => e.RequireAuthorization("Admins"))
   .WithCollector(e => e.RequireHost("*:4317", "*:4318"));
```

Call `MapPowerTraces()` where you'd call any `Map...`, after `UseForwardedHeaders`,
`UseAuthentication` and the like, so they apply to it.

### The databases

Each database package reads the section named after its kind: `SqlServer`, `PostgreSql`, `MySql`,
`MongoDb`, `Sqlite` or `ClickHouse`. One database is just its connection string:

```json
{
  "PowerTraces": {
    "SqlServer": "Server=...;Database=Telemetry;..."
  }
}
```

Several are listed by name; the name is what the dashboard's source picker shows, and what
`Exporter:Databases` and `Collector:Databases` refer to. A database that needs more
than its connection string is an object:

```json
{
  "PowerTraces": {
    "SqlServer": {
      "Production": "Server=...",
      "Staging": "Server=..."
    },
    "ClickHouse": {
      "Analytics": { "ConnectionString": "Host=...", "Schema": "otel", "MaxConcurrentQueries": 4 }
    }
  }
}
```

Each kind in configuration needs its `.AddXxx()` in code, and the other way round; a kind that's
missing either is reported. With a single kind, `ConnectionStrings:PowerTraces` works too, and
SQLite without either uses a local `powertraces.db`. A database can also be added in code only:
`.AddSqlServer("Main", connectionString, o => o.Schema = "otel")`.

### Everything in appsettings.json

```json
{
  "PowerTraces": {
    "SqlServer": { "Production": "", "Staging": "" },
    "Schema": "powertraces",
    "RetentionSweepInterval": "01:00:00",
    "Exporter": {
      "Databases": [ "Production" ],
      "ExcludePaths": [ "^/health$", "\\.(css|js|png|ico)$" ],
      "CommandTimeoutSeconds": 30
    },
    "SourceSnapshots": { "Lines": 5, "Frames": 3 },
    "BodyCapture": { "MaxBytes": 16384, "HiddenFields": [ "ssn" ], "ExcludePaths": [ "^/account/" ] },
    "HeaderCapture": { "HiddenHeaders": [ "X-Signature" ] },
    "UserCapture": { "HiddenClaims": [ "emailaddress" ] },
    "Security": {
      "Admins": { "admin": "" },
      "SigningKey": ""
    },
    "Dashboard": {
      "Path": "/otel",
      "Hosts": [ "*:5000" ],
      "Title": "Orders API",
      "Subtitle": "Production",
      "AllowedNetworks": [ "10.20.0.0/16" ]
    },
    "Collector": {
      "Hosts": [ "*:4317", "*:4318" ],
      "Databases": [ "Production" ]
    }
  }
}
```

| Key | What it holds |
|---|---|
| `SqlServer`, `PostgreSql`, `MySql`, `MongoDb`, `Sqlite`, `ClickHouse` | The databases of that kind (see [The databases](#the-databases)): a connection string, or databases by name, each a connection string or `{ ConnectionString, Schema, MaxConcurrentQueries, ... }`. |
| `Schema` | The schema for every database (a collection-name prefix on MongoDB), unless a database sets its own. Default `powertraces`. |
| `Exporter` | `PowerTracesExporterOptions`: `Databases` (which databases this app writes to; default all), `ExcludePaths`, `CommandTimeoutSeconds`, `ExcludePathMatchTimeout`. |
| `SourceSnapshots` | `PowerTracesSourceSnapshotOptions`, used by `.AddSourceSnapshots()`: `Lines` (default 5, at most 50), `Frames` (default 3, at most 20). |
| `ServiceTracing` | `PowerTracesServiceTracingOptions`, used by `.AddServiceTracing<T>()` and `.AddAssemblyTracing<T>()`: `Exclude`, `RecordArguments`, `HiddenArguments`, `UseDefaultHiddenArguments`, `MaxArgumentLength`. |
| `BodyCapture`, `HeaderCapture`, `UserCapture` | Used by `.AddBodyCapture()`, `.AddHeaderCapture()` and `.AddUserCapture()` (see the [PowerTraces.AspNetCore README](src/PowerTraces.AspNetCore)). |
| `RetentionSweepInterval` | How often this app applies each database's retention policy (default one hour; see [Retention](#retention)). It runs in apps with the dashboard or the collector, even when they're disabled; `00:00:00` (or `null`) turns it off in this app. |
| `Security` | The dashboard's sign-in: `Admins` (the admin accounts, who add other users and collector API keys on the dashboard), `SigningKey`, `TokenLifetime`, `MaxFailedLogins`, `LockoutDuration`. Left under `Dashboard` instead, they lock the dashboard (503) until moved, rather than leave it open. |
| `Dashboard` | The dashboard itself, all in one level: `Disabled` (default `false`; `true` maps none of it, page or API, so it answers 404), `Path` (default `/otel`), `Hosts`, `Title`, `Subtitle`, and who may reach it: `AllowedNetworks`, `ShowBlockedAddressPage`. |
| `Collector` | `PowerTracesCollectorOptions`: `Disabled` (default `false`; `true` maps none of it, so senders get 404), `Hosts`, `Databases`, `AllowedNetworks`, `StoreHeader`, `ExcludePaths`, ... (see its [README](src/PowerTraces.Collector)). |

Things to know:

- **What's left out of this app's own telemetry.** The exporter doesn't record requests to the
  dashboard or to the collector. Add anything else to `Exporter:ExcludePaths`: regular expressions,
  case-insensitive, checked against the real path (`/orders/42`, `/site.css`) and the route
  (`/orders/{id}`). A match drops the whole trace. In JSON, a backslash is written twice
  (`"\\.(css|js)$"`). An invalid pattern is ignored and reported.
- **Nothing is set up twice.** Each database gets one exporter per signal, however it was added
  (`.AddExporter()` twice, or with `AddPowerTracesXxxExporter` inside `WithTracing`): the first is
  used and the others are skipped, so nothing is written twice. Mapping a part again
  (`MapPowerTracesDashboard()` or `MapPowerTracesCollector()` next to `MapPowerTraces()`) returns the
  first mapping instead of adding the same routes twice.
- **A setup mistake never stops the app.** Nothing is validated at startup: each part checks its
  settings when it's first used, turns itself off or skips the bad entry, and reports why. The
  problem is logged, and the dashboard shows it to signed-in users, with how to fix it, in a bar at
  the top of every page. That covers:
  - a database kind in configuration whose `.AddXxx()` is missing, or an `.AddXxx()` with nothing
    configured; a database with no connection string, or named like another;
  - a connection string that isn't one: the name of a `ConnectionStrings` entry instead of its
    value, a file path, a URL, a placeholder that was never replaced, quotes around it, or an
    unquoted `;` inside the password. The message says which, and never repeats the string itself;
  - a name in `Exporter:Databases` or `Collector:Databases` that isn't a database;
  - an invalid `ExcludePaths` pattern;
  - a `SourceSnapshots` value out of range (it's brought back into range);
  - a `BodyCapture` content type that isn't text, or a `MaxBytes` below 1; a user resolver that throws;
  - `WithCollector(...)` without `.AddCollector()`.

  A database that can't be reached while the app runs (it's down, a wrong password) is listed the
  same way, by whichever part noticed (dashboard, collector or exporter): the dashboard answers 503
  for that database, and the entry clears itself once it works again.

  The same list is available to code as the `PowerTracesProblems` service, e.g. for a health check.
- **Turning a part off.** `Dashboard:Disabled` or `Collector:Disabled` set to `true` turns that part
  off without changing code, e.g. the dashboard on a public server and on in an internal one. A
  disabled part maps nothing and logs one line saying so. With the dashboard off, the collector keeps
  accepting the API keys already made; new keys need the dashboard on somewhere.
- **A broken security setting fails closed.** A dashboard sign-in or network setting that's wrong
  (an admin with an empty password, a `SigningKey` that's too short, an address that isn't one)
  locks the dashboard: it answers 503 to everyone, and the details are only in the log. A collector
  network entry that's wrong makes the collector refuse every request (503), and the collector
  accepts nothing until an admin adds an API key on the dashboard.
- **Settings that only code can make** go in the callbacks, which run after configuration is
  applied. That covers `OnExportError`, `AttributeJsonOptions` and `OnWriteError`:
  `.AddExporter(o => o.OnExportError = ex => logger.LogWarning(ex, "Export failed"))`. Lists such as
  `ExcludePaths` and `AllowedNetworks` keep what configuration lists *and* what code adds.
- **`services.Configure<T>`** works for every part's settings class
  (`PowerTracesExporterOptions`, `PowerTracesDashboardMountOptions`, `PowerTracesCollectorOptions`,
  ...), and, by database name, for a database's: `services.Configure<PowerTracesDashboardOptions>("Production", o => ...)`.
- **Durations** are written `hh:mm:ss`, or `d.hh:mm:ss` for days.
- **Per environment.** Put the shared values in `appsettings.json` and the differences in
  `appsettings.Production.json`. Arrays merge by position, not by value, so restate a whole list
  in the environment file rather than adding to it.
- **Without configuration** everything can be set in code:
  `AddPowerTraces().AddSqlServer("Main", connectionString).AddDashboard(o => o.Path = "/ops")`.
- **The earlier methods still work** with a connection string: `AddPowerTracesXxxExporter` inside
  `WithTracing`/`WithLogging`, `AddPowerTracesXxxDashboard`, `AddPowerTracesCollector`, and
  `MapPowerTracesDashboard` / `MapPowerTracesCollector`.

### Keep secrets out of appsettings.json

Connection strings with passwords, dashboard passwords and `SigningKey` shouldn't be committed.
Leave them empty in `appsettings.json` (as above) and supply them where the app runs. Every
configuration source fills the same keys:

```
# Development: user secrets (stored outside the repository)
dotnet user-secrets set "PowerTraces:SqlServer:Production" "Server=...;Password=..."
dotnet user-secrets set "PowerTraces:Security:Admins:admin" "a-strong-password"
dotnet user-secrets set "PowerTraces:Security:SigningKey" "at-least-32-random-characters..."

# Servers and containers: environment variables (":" becomes "__")
PowerTraces__SqlServer__Production=Server=...;Password=...
PowerTraces__Security__Admins__admin=a-strong-password
PowerTraces__Security__SigningKey=at-least-32-random-characters...
PowerTraces__Dashboard__AllowedNetworks__0=10.20.0.0/16
```

Azure Key Vault, AWS Secrets Manager and similar configuration providers work the same way,
under the same key names.

An admin listed with an empty password (a secret that wasn't supplied) locks the dashboard until
it's filled in from one of these sources, or the admin is removed. It never opens up because a
secret is missing.

## Architecture

```
PowerTraces (abstractions: IStorageWriter, IDashboardStore, options, DTOs)
  ├── PowerTraces.MSSQL       (SqlServerStorageWriter + SqlServerDashboardStore)
  ├── PowerTraces.PostgreSQL  (PostgreSqlStorageWriter + PostgreSqlDashboardStore)
  ├── PowerTraces.MongoDb     (MongoStorageWriter + MongoDashboardStore)
  ├── PowerTraces.MySQL       (MySqlStorageWriter + MySqlDashboardStore)
  ├── PowerTraces.Sqlite      (SqliteStorageWriter + SqliteDashboardStore — a local file)
  ├── PowerTraces.ClickHouse  (ClickHouseStorageWriter + ClickHouseDashboardStore)
  ├── PowerTraces.AspNetCore  (app.MapPowerTraces(): maps the parts below that were added)
  ├── PowerTraces.Dashboard   (depends only on the base package — shows whichever
  │                          IDashboardStores the provider packages registered)
  └── PowerTraces.Collector   (depends only on the base package — receives OTLP and writes to
                             the same registered stores)
```

Each provider package owns both the write side (used by the OpenTelemetry exporter) and the read
side (used by the dashboard) for its database. `PowerTraces.Dashboard` never references a specific
provider package. Each `.AddXxx()` makes its kind of database usable, the databases are listed
(from configuration and code) by name when first needed, and the dashboard shows every one, with
a picker when there's more than one. That's how one dashboard browses several databases, of the
same kind or different kinds.

## Receiving telemetry from other apps

The exporter writes an app's own telemetry. To collect from other apps and services as well, in
any language, add [`PowerTraces.Collector`](src/PowerTraces.Collector): it serves OTLP over gRPC and
HTTP and writes what it receives to the same stores the dashboard shows.

```csharp
builder.Services.AddPowerTraces()
    .AddSqlServer()
    .AddDashboard()
    .AddCollector();   // accepts only requests with an API key an admin added on the dashboard

app.MapPowerTraces();
```

Senders then use their standard OTLP exporter (`OTEL_EXPORTER_OTLP_ENDPOINT=http://host:4317`). The
collector's README covers ports, choosing databases (`Databases`, the `x-powertraces-store`
header), API keys and allowed networks.

## Ignoring noisy telemetry

Health checks, polling endpoints and chatty spans can be switched off from the dashboard (a trace's
or span's **Ignore** button, or the **Ignore rules** page) — no redeploy. Every provider stores the
rules in its own database, and the exporter applies them before writing:

- a **trace rule** drops every span of a trace whose root span has that name — including child spans
  that finished (and were exported) before the root did, which are purged once the root arrives;
- a **span rule** drops spans with that name and keeps the rest of their trace.

Rules take effect on the next export in the process that created them, and within 30 seconds in
other processes writing to the same database. Telemetry already stored is kept.
`ExcludePaths` works the same way for a request path: excluding the root excludes its whole
trace.

## Exceptions with source snapshots

Record an exception with its stack and the code around each line of your app it passed through:

```csharp
try { ... }
catch (Exception ex)
{
    Activity.Current.RecordExceptionWithSource(ex, snapshotLines: 5, maxFrames: 3);
    throw;
}
```

This writes the standard OpenTelemetry `exception` event (`exception.type`, `exception.message`,
`exception.stacktrace`, and the span marked as failed), plus `exception.details`: the exception and
its inner exceptions, each with its stack frames. Up to `maxFrames` frames of your own code per
exception also get the `snapshotLines` lines of source before and after the line that ran. The
trace page shows the frames with the code: the line that threw is marked, framework frames are
folded away, and inner exceptions are listed as "Caused by".

Source is read from the sources embedded in your PDB, or from the `.cs` file if it exists on disk.
To get snapshots in production, where source files usually aren't deployed, embed the sources:

```xml
<PropertyGroup>
  <EmbedAllSources>true</EmbedAllSources>
</PropertyGroup>
```

Without either, the frames are still recorded, just without code.

To add snapshots to exceptions that other code records (ASP.NET Core or HttpClient
instrumentation, OpenTelemetry's own `Activity.AddException` and `RecordException`), add
`.AddSourceSnapshots()`:

```csharp
builder.Services.AddPowerTraces()
    .AddSourceSnapshots(o => { o.Lines = 5; o.Frames = 3; });   // or PowerTraces:SourceSnapshots
```

It runs in the app, while the exception is recorded, so it works whatever the spans are sent with:
`.AddExporter()`, or OTLP to [PowerTraces.Collector](src/PowerTraces.Collector), which can't read
the sending app's source itself. An app that only sends over OTLP needs nothing but the
`PowerTraces` package for this, and for `RecordExceptionWithSource`; no database package. Without
`AddPowerTraces(...)`, add it to the tracer:

```csharp
builder.Services.AddOpenTelemetry().WithTracing(t => t
    .AddAspNetCoreInstrumentation(o => o.RecordException = true)
    .AddPowerTracesSourceSnapshots(o => o.Lines = 5)
    .AddOtlpExporter());
```

It applies to the whole process, and calling it again only changes the settings. It sees the real
exception, so inner exceptions get their frames and code too. An event added directly
(`new ActivityEvent("exception")`) doesn't go through `AddException` and isn't changed.

With it on, the exporter also fills in exceptions that arrive without `exception.details`, such as
those events added directly, from their `exception.stacktrace` text, with the same `Lines` and
`Frames`.

> **Note:** snapshots store your source code in the telemetry database, so anyone who can read
> that database or open the dashboard can see it. It's opt-in for that reason. The work
> runs only when an exception is recorded, never for spans that don't fail.

## Tracing your own services

`.AddServiceTracing<T>()` and `.AddAssemblyTracing<T>()` record a span for every call the app makes
to its own services through their interfaces, so a trace shows what happened inside a request, not
only the request and its database and HTTP calls. Nothing in the services changes: each traced
interface's registration is wrapped, and the interface then resolves to a proxy that starts a
span, calls the real service and ends the span when the call does (for a `Task` or `ValueTask`,
when it completes). What is traced is chosen by type only.

```csharp
builder.Services.AddScoped<IOrderService, OrderService>();
builder.Services.AddScoped<IPaymentService, PaymentService>();
// ...register the services first, then:

builder.Services.AddPowerTraces()
    .AddAssemblyTracing<OrderService>()      // every service of OrderService's assembly
    .AddServiceTracing<IPaymentService>()    // one service, by its interface...
    .AddServiceTracing<ShippingService>(o => // ...or by its class
    {
        o.Exclude.Add("MyApp.Orders.IOrderCache");  // an interface, left out of AddAssemblyTracing
        o.Exclude.Add("*.Ping");                    // methods, never traced
        o.RecordArguments = true;                   // off by default
        o.HiddenArguments.Add("nationalId");
    });
```

- **`AddServiceTracing<T>()`** traces one service. `T` is either an interface, traced whatever class
  is registered for it, or a class, traced through every interface it's registered as.
- **`AddAssemblyTracing<T>()`** traces every service of `T`'s assembly: each interface declared in
  it, and each interface a class in it is registered as.
- **Call them as often as needed.** Each call adds to what is traced, and no service is ever wrapped
  twice. The settings are shared: read once from `PowerTraces:ServiceTracing`, then each call's
  `configure` changes what it sets, so a later call without one keeps them.
- **Spans** are named `{Interface}.{Method}` (`IOrderService.PlaceAsync`), with
  `code.function.name` holding the full name, and are children of the span the call is made in.
  A call that throws, or a task that faults, marks the span as an error and records the exception,
  with source snapshots when `.AddSourceSnapshots()` is on. A canceled task marks it as canceled.
- **`Exclude`** takes patterns matched, ignoring case, against an interface's full name or a
  method's (`MyApp.Orders.IOrderService.Ping`); `*` matches anything.
- **Arguments**, with `RecordArguments`, are recorded as `code.argument.<name>`: simple values as
  they are and objects as JSON, cut at `MaxArgumentLength` (1024). Values of arguments and fields
  named like `password`, `token`, `apiKey` or `cardNumber` (`DefaultHiddenArguments`, plus
  `HiddenArguments`) are replaced with `***`.
- **Call them after registering the services.** Services are wrapped when they're called; a traced
  interface registered later isn't traced, and is reported at startup, as is a class given to
  `AddServiceTracing<T>()` that isn't registered through an interface. Only interfaces are
  traced: not classes registered as themselves or through a factory, open generics
  (`IRepository<>`; register the closed types to trace them) or keyed services. Property accessors
  and `Dispose` pass through untraced.
- The spans come from the `PowerTraces.Services` `ActivitySource`, added to the app's
  OpenTelemetry setup by itself.

**ABP Framework apps:** add [`PowerTraces.Abp`](src/PowerTraces.Abp) and `PowerTracesAbpModule` to
your module's `[DependsOn]`. The same `AddServiceTracing<T>()` and `AddAssemblyTracing<T>()` then
work through ABP's own interceptors instead of interface proxies, so application services called as
auto API controllers and services injected by their class are traced too, and the calls can go
anywhere (any module, or `Program.cs`, before or after `AddApplicationAsync`). Without it, ABP's
auto API controllers resolve application services by class, which the interface proxies never see.

> **Note:** a span costs a little for every call, so trace the services that do real work
> (handlers, application services, repositories) rather than every small helper, and use `Exclude`
> for chatty interfaces.

## Replies that say 200 but failed

Some APIs answer `200 OK` and put the failure in the body. Nothing in the trace reports an error,
so the trace page looks for what happened around each call that answered with a success status,
without assuming anything about the body's fields:

- the caller failed or threw right after the reply;
- the caller logged a warning or an error right after the reply;
- the same request was sent again right after (a retry).

When one of these shows up, the call is marked **Said 200, but failed**: the trace summary blames
the service that sent the reply, and the call lists the evidence it found and the checks that
found nothing.

The surest signal is the app's own: mark the span failed where your code reads the reply.

```csharp
var reply = await http.PostAsJsonAsync("/debit", request);
var body = await reply.Content.ReadFromJsonAsync<DebitResult>();
if (body is { IsSuccess: false })
    Activity.Current.MarkFailed(body.Message, body.ErrorCode);
```

`MarkFailed` sets the span's status to Error and records `powertraces.failure.reason`,
`powertraces.failure.code` and `powertraces.failure.source = app`. The Traces page's
**Marked failed by the app** filter finds these traces.

When response bodies are recorded (as an attribute ending in `response.body`, which
`.AddBodyCapture()` does for calls made through `IHttpClientFactory`), the trace page also
compares each reply with the replies the same call gave in the last 30 traces of the same operation
that didn't fail, from the last 7 days:

- the reply's shape (its JSON paths and value types, whatever the fields are called) against the
  usual one: fields that are usually there and aren't, and fields that usually aren't there and are;
- steps that run in at least 80% of those traces and didn't run in this one.

Each flagged reply asks **Yes, it failed** / **This was fine**. The answer is kept in the provider's
Settings table for that call and that reply shape, so the next reply like it is judged the same way.
The comparison is built on the dashboard store's search and trace lookups, so it works with every
provider; the traces it compares with are cached for 5 minutes per operation.

## Attribute key casing

Attribute keys are stored exactly as given, mixed case included, and so are string values: a
request body captured as its raw JSON text keeps every key as the client sent it. Prefer that when
you need the body exactly as received.

Values that are .NET objects (a bound request model set as a tag, or logged as `{@Body}`) have
no original JSON left to keep, so they are serialized. By default this uses ASP.NET Core's web
settings (camelCase property names, `[JsonPropertyName]` respected, dictionary keys untouched). To
store them exactly as your API writes them, pass your app's own options:

```csharp
tracing.AddPowerTracesMsSqlExporter(connectionString, o => o.AttributeJsonOptions = myApiJsonOptions);
```

## Retention

Every provider can delete old telemetry automatically. The policy is set on the dashboard's
**Retention** page and stored in the provider's own database, so all apps sharing that database
follow it:

- how many days to keep **traces** and **logs** (separately);
- whether to keep **failed traces** and **error logs** regardless of age;
- **pinned traces** — a trace's **Keep forever** button exempts it, and the logs that belong to it,
  from retention until it's unpinned.

Retention is off until someone enables it. Every app with the dashboard or the collector runs the
cleanup at startup and then hourly, even when those parts are disabled (`PowerTraces:RetentionSweepInterval`;
`00:00:00` turns it off in that app). An app with neither can run it with `.AddRetentionSweep()`.
One app per database is enough, since the policy is stored in the database. **Run cleanup now**
on the Retention page runs one on demand. Expired rows are found through the time
indexes and deleted in batches of 500, so cleanup never holds a long lock on tables the exporter is
writing to.

ClickHouse has no cleanup to run: each row is written with the time it expires, and ClickHouse's
TTL deletes it then. Saving the policy, pinning and unpinning set that time again on the rows
already stored, in the background; see the [ClickHouse README](src/PowerTraces.ClickHouse#retention).

## Performance

The trace list reads a per-trace summary maintained on write instead of grouping every span per
request, only the filters in use reach the query, and totals stop counting at 10,000. On SQL Server
with 1.2M spans, the trace list went from 2.6 s to 7 ms.

### Trace search

The Traces page has one search box. It finds traces by any word, value or field. JSON request
and response bodies are searched field by field, e.g. `http.request.body.customer.email = sara@acme.io`.

- `declined` — a word anywhere in the trace (span names, attributes, events, bodies); three
  characters or more match by prefix.
- `"card declined"` — every word of the phrase; `-health` — must not contain.
- `key=value`, `key!=value`, `key~words` — a field equals / doesn't equal a value / has words.
  Keys include `span.name` and paths inside JSON attributes.
- Endpoint, status, service and duration filters in the side panel, with counts.
- Each result shows which field matched.

Searches go through a search index written next to the spans, so a search costs about as much as
the number of matching traces, not the number of spans in the time range. On 100,000 traces, a
search for a customer's email inside the request body went from about 1 s (PostgreSQL) and 22 s
(MariaDB) to under 40 ms. How each database keeps the index:

| Database | Search index |
|---|---|
| PostgreSQL | a `tsvector` column on the trace summary, GIN-indexed |
| MySQL / MariaDB | a FULLTEXT-indexed column on the trace summary |
| SQL Server | a `SearchTerms` table clustered on (term, time, trace), page-compressed, trace ids as `BINARY(16)` |
| SQLite | a `SearchTerms` table clustered on (term, time, trace) |
| MongoDB | a multikey-indexed term array on each trace document |
| ClickHouse | a `SearchTerms` table ordered by (term, time, trace), expiring with the trace |

Large span attribute and event JSON is stored Brotli-compressed, which offsets most of the index.
On 100,000 test traces, the whole database was 17% larger than with the previous version on
PostgreSQL, 5% on MariaDB and 4% on SQL Server. Because of the compression, read span attributes
through the dashboard, not with the database's JSON functions.

On SQL Server, a deleted trace's search terms are removed by the retention sweep instead of with the
trace; searches never match them. Traces written before the index existed are indexed in the
background, newest first, by the app that mounts the dashboard.

Log attribute filters still read each log row's attribute JSON, so narrow them with a time range,
service or severity on large tables. The attribute picker reads a small `AttributeKeys` table that
lists every key ever written, including fields found inside JSON bodies.

## Upgrading from Acumency

This project was previously published as `Acumency.*`. Package IDs, namespaces and APIs moved from
`Acumency` to `PowerTraces` — e.g. `Acumency.MSSQL` → `PowerTraces.MSSQL`,
`AddAcumencyMsSqlExporter` → `AddPowerTracesMsSqlExporter`, `MapAcumencyDashboard` →
`MapPowerTracesDashboard`, `AcumencyDatabaseProvider` → `PowerTracesDatabaseProvider`.

The default schema (collection prefix for MongoDB) changed from `acumency` to `powertraces`. To keep
reading and writing existing data, set it explicitly on both sides:

```csharp
tracing.AddPowerTracesMsSqlExporter(connectionString, o => o.Schema = "acumency");
builder.Services.AddPowerTracesMsSqlDashboard(connectionString, o => o.Schema = "acumency");
```

The new tables are created, and the trace summaries backfilled from existing data, automatically
on the first start.

## Repository layout

```
src/
  PowerTraces/               core library
  PowerTraces.MSSQL/         SQL Server provider
  PowerTraces.PostgreSQL/    PostgreSQL provider
  PowerTraces.MongoDb/       MongoDB provider
  PowerTraces.MySQL/         MySQL/MariaDB provider
  PowerTraces.Sqlite/        SQLite provider (a local file, no database server)
  PowerTraces.ClickHouse/    ClickHouse provider
  PowerTraces.Dashboard/     dashboard UI + API (React SPA in ClientWeb/, embedded at build time)
  PowerTraces.Collector/     OTLP receiver
  PowerTraces.AspNetCore/    MapPowerTraces(), body/header/user capture
  PowerTraces.Abp/           service tracing for ABP Framework apps
samples/
  PowerTraces.SampleApp/     minimal end-to-end example (SQL Server)
```

## Building

Requires the **.NET 11 SDK** (it builds the `net11.0` targets; the code uses C# 14 for every target,
including the older ones). It
builds every target framework above; the reference packs for the older ones are downloaded from
NuGet automatically, so no older SDKs need to be installed.

```
dotnet build PowerTraces.sln
```

The dashboard's React SPA is checked into `src/PowerTraces.Dashboard/wwwroot/` as a built artifact, so
a plain `dotnet build`/`dotnet pack` doesn't need Node/Yarn installed. To rebuild it after changing
`ClientWeb/`:

```
cd src/PowerTraces.Dashboard/ClientWeb
yarn install
yarn build
```

## Trying it locally

`docker-compose.yml` at the repo root starts a local SQL Server instance matching the sample app's
default connection string:

```
docker compose up -d
dotnet run --project samples/PowerTraces.SampleApp
```

## Packing

```
dotnet pack PowerTraces.sln -c Release
```

Produces `.nupkg`/`.snupkg` files for the seven packages under `nupkgs/` (only the packages under
`src/` — the sample app isn't packed).

## Publishing

[`.github/workflows/publish.yml`](.github/workflows/publish.yml) builds the dashboard frontend,
packs every package, and pushes to nuget.org — triggered manually from the Actions tab (never on
push/PR, since publishing isn't reversible). Optionally pass a `version` to publish something other
than whatever's committed in `src/Directory.Build.props`, or `dry_run: true` to pack and upload the
`.nupkg`/`.snupkg` files as a workflow artifact without pushing.

Authentication is [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)
(OIDC) — no long-lived NuGet API key is stored in this repo. One-time setup:

1. On nuget.org: sign in → your username → **Trusted Publishing** → add a policy with
   **Repository Owner**/**Repository** set to this repo and **Workflow File** set to `publish.yml`
   (the filename only, not the full path). Leave **Environment** blank, or set it to `release` to
   match the workflow's `environment: release`.
2. In this repo: add a `NUGET_USER` repository secret (Settings → Secrets and variables → Actions)
   set to your nuget.org username (profile name, not your email).

A freshly created policy on a private repo starts in a 7-day "pending full activation" window —
the first successful publish makes it permanent.

## License

[PowerTraces Free License](LICENSE): free for any use, including commercial use. You may use the library and ship it unmodified inside your applications, configure it, and implement its public interfaces in your own code. You may not modify it, publish changed copies, or redistribute it on its own. Versions before 2.0.0 are MIT.
