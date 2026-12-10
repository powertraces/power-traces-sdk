# PowerTraces.Collector

An [OpenTelemetry](https://opentelemetry.io/) (OTLP) receiver for
[PowerTraces](https://www.nuget.org/packages/PowerTraces). Other apps and services send their traces
and logs to it with any standard OTLP exporter, in any language, and it writes them straight to the
stores you registered with the provider packages: the same stores the dashboard shows. No separate
collector process.

- OTLP over **gRPC** and over **HTTP**, as binary protobuf or JSON, gzip-compressed or not.
- **Finds the stores by itself**, the same way the dashboard does, and writes to all of them or
  only the ones you allow, by database type or by name.
- Each store's **ignore rules** (from the dashboard) apply to what it receives, as they do to the
  in-process exporter.
- **API keys** and an **IP allow-list** decide who may send.

Runs on ASP.NET Core 8 and later (`net8.0` through `net11.0` builds).

## Install

```
dotnet add package PowerTraces.Collector
dotnet add package PowerTraces.MSSQL   # or whichever provider(s) you store to
```

## Set it up

```csharp
using Microsoft.AspNetCore.Server.Kestrel.Core;
using PowerTraces;

var builder = WebApplication.CreateBuilder(args);

// OTLP's usual ports: 4317 for gRPC (which needs HTTP/2), 4318 for HTTP.
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(4317, o => o.Protocols = HttpProtocols.Http2);
    k.ListenAnyIP(4318, o => o.Protocols = HttpProtocols.Http1AndHttp2);
});

builder.Services.AddPowerTraces()
    .AddSqlServer()      // the database(s) to write to: PowerTraces:SqlServer
    .AddCollector();     // settings from PowerTraces:Collector, or .AddCollector(o => ...)

var app = builder.Build();
app.MapPowerTraces();
app.Run();
```

Point any app's OTLP exporter at it:

```
OTEL_EXPORTER_OTLP_ENDPOINT=http://collector-host:4317      # gRPC
OTEL_EXPORTER_OTLP_ENDPOINT=http://collector-host:4318      # HTTP (OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf)
```

`ConfigureKestrel` with `Listen...` replaces the ports the app would otherwise use. If the app also
serves other things, such as its own pages or the dashboard, list those ports too, and keep each
part on its own port with `Hosts`:

```csharp
builder.Services.AddPowerTraces()
    .AddSqlServer()
    .AddDashboard(o => o.Hosts.Add("*:5000"))
    .AddCollector(o => { o.Hosts.Add("*:4317"); o.Hosts.Add("*:4318"); });
```

The collector and the dashboard can run in the same app, which gives you a complete telemetry
server: data comes in on 4317/4318, and you browse it on the dashboard. With `.AddExporter()` too,
the app's own requests to the collector and the dashboard aren't recorded.

## Which databases it writes to

By default, every database added to `AddPowerTraces()`. Narrow it down by name:

```json
{
  "PowerTraces": {
    "SqlServer": { "Production": "...", "Staging": "..." },
    "PostgreSql": { "Analytics": "..." },
    "Collector": { "Databases": [ "Production", "Staging" ] }
  }
}
```

Each request goes to **all** of the collector's databases, unless the sender names some in the
`x-powertraces-store` header (comma-separated, case-insensitive):

```
OTEL_EXPORTER_OTLP_HEADERS=x-powertraces-store=Staging
```

This lets one collector serve several environments, each app sending to its own database. A name the
collector doesn't write to is refused (HTTP 400, gRPC `INVALID_ARGUMENT`), so a typo shows up
straight away. Set `StoreHeader = null` to turn the choice off.

## Who may send

```csharp
.AddCollector(o => o.AllowedNetworks.Add("10.0.0.0/8"))
```

- **API keys:** every request must carry one, as `x-api-key: <key>` or
  `Authorization: Bearer <key>`; on the sending side, `OTEL_EXPORTER_OTLP_HEADERS=x-api-key=<key>`.
  An admin creates and revokes them on the dashboard's **API keys** page (see the
  [dashboard README](../PowerTraces.Dashboard#users-and-api-keys)). Each database keeps its own
  keys, so there's nothing to configure:
  - A request goes only to the databases that keep its key (of those it would go to). A database
    without any key gets nothing from the collector; until a key is added somewhere, the collector
    accepts nothing. The app's own exporter writes to its databases directly and needs no key.
  - A sender that names a database in `x-powertraces-store` whose keys don't include its key is
    refused (HTTP 403 / gRPC `PERMISSION_DENIED`). Without a key, or with one no database keeps,
    the answer is HTTP 401 or gRPC `UNAUTHENTICATED`.
  - A key added or revoked on the dashboard counts within 30 seconds (at once when the dashboard
    runs in the same app). Checking a key doesn't read the database: each database's keys are
    cached, indexed by hash, and read again at most every 30 seconds.
- **Server and frontend keys:** a key added on the dashboard is either for servers or for a web
  app's frontend.
  - A **server key** is accepted from any sender and may send traces and logs.
  - A **frontend key** sits in the page, where anyone can read it, so it's limited three ways.
    - **Sites** (required), such as `app.example.com`, `localhost:5173` or `*.example.com` (every
      subdomain); without a port, any port matches. The key is accepted only when the request's
      `Origin` (or, without one, its `Referer`) is one of them.
    - **What it may send:** traces, logs or both (traces by default).
    - **A rate limit** (60 requests a minute by default).

    From another site, or for something it may not send, the answer is HTTP 403 / gRPC
    `PERMISSION_DENIED`. For its sites only, the HTTP endpoints also answer the browser's CORS
    preflight, so the page can post to the collector from another origin. Server keys don't open
    the collector to browsers.

    The site limit stops other websites from using the key, but a script outside a browser can set
    any `Origin`. The rate limit is what bounds the damage of a copied key.
  - **Rate limit:** any key added on the dashboard can have one (a server key has none unless you
    set it). Once a key's allowance is used up, the collector answers HTTP 429 / gRPC
    `RESOURCE_EXHAUSTED` with `Retry-After`. The allowance refills evenly over the minute. It's
    counted in memory on each server, so with several collector servers, each allows the full
    rate.
- **`AllowedNetworks`:** single addresses or CIDR ranges. Other senders get HTTP 403 or gRPC
  `PERMISSION_DENIED`. Behind a proxy or load balancer, apply forwarded headers
  (`UseForwardedHeaders`, trusting only your proxy), or every sender looks like the proxy.
- Serve it over HTTPS (or keep it on a private network): API keys travel in a header.
- `app.MapPowerTraces().WithCollector(e => e.RequireAuthorization(...))` works too, for apps that
  already authenticate callers (e.g. with client certificates).

## Settings

| Setting | Default | What it does |
|---|---|---|
| `Disabled` | `false` | `true` turns the collector off without changing code: none of it is mapped, gRPC or HTTP, so senders get 404. |
| `Databases` | all | Only the databases with these names. A name that isn't one is reported and skipped. |
| `AcceptTraces` / `AcceptLogs` | `true` | Which signals to accept. Metrics aren't stored, so they aren't served. |
| `EnableGrpc` / `EnableHttp` | `true` | Which OTLP transports to serve. |
| `Hosts` | any | Hosts and ports the collector answers on, e.g. `*:4317` and `*:4318`. |
| `HttpPrefix` | none | Path in front of `/v1/traces` and `/v1/logs`, e.g. `"/otlp"`. gRPC paths are fixed. |
| `PublicUrl` | none | The address senders reach the collector on, e.g. `https://otel.example.com` (with the app's path in an IIS sub application: `https://example.com/myapp`), shown on the dashboard's API keys page. Set it behind a proxy or load balancer; otherwise the page shows the address the dashboard is opened on (on a port from `Hosts`, when set). |
| `AllowedNetworks` | any | Addresses and CIDR ranges allowed to send. |
| `StoreHeader` | `x-powertraces-store` | Header a sender uses to pick databases; `null` turns it off. |
| `MaxRequestBytes` | 8 MB | Largest request, after decompression. |
| `ApplyIgnoreRules` | `true` | Apply each database's ignore rules from the dashboard. |
| `ExcludePaths` | none | Regular expressions for request paths to drop, like the exporter's `ExcludePaths`. |
| `MaxConcurrentWritesPerStore` | 4 | Writes to one database at once; further requests wait. |
| `OnWriteError` | none | Called when a write fails (failures are also logged). |

## From appsettings.json

```json
{
  "PowerTraces": {
    "SqlServer": { "Production": "" },
    "Collector": {
      "Hosts": [ "*:4317", "*:4318" ],
      "Databases": [ "Production" ],
      "AllowedNetworks": [ "10.0.0.0/8" ],
      "ExcludePaths": [ "^/health$" ],
      "MaxConcurrentWritesPerStore": 4
    }
  }
}
```

The API keys aren't in the settings: they're kept in each database, so when the collector runs in
another app than the dashboard, both see the same keys as long as they use the same databases. The
collector keeps accepting them when the dashboard is disabled (`Dashboard:Disabled`); adding new
ones needs the dashboard on somewhere.

An app with the collector also runs the retention cleanup (see the
[main README](../../README.md#retention)); `PowerTraces:RetentionSweepInterval: "00:00:00"` turns
that off in this app.

Setup problems never stop the app, and nothing is checked at startup: a missing database, an
unknown database name or an invalid pattern is logged and shown on the dashboard, and the collector answers 503 (gRPC `UNAVAILABLE`) until
it's set up. Mapping it twice (e.g. `MapPowerTracesCollector()` and `MapPowerTraces()`) maps it
once.

The older calls still work: `services.AddPowerTracesCollector(...)` with `app.MapPowerTracesCollector()`,
over stores registered with `AddPowerTracesXxxDashboard(...)`.

## How failures are reported

| What happened | HTTP | gRPC | Does the sender retry? |
|---|---|---|---|
| Stored | 200 | `OK` | — |
| Some spans had no valid trace/span id | 200 with `partialSuccess` | `OK` with `partial_success` | No; the rest were stored. |
| Every store failed to write | 503 (`Retry-After`) | `UNAVAILABLE` | Yes |
| Some stores failed, others didn't | 200 | `OK` | No: a retry would duplicate the data in the stores that succeeded. The failure is logged and `OnWriteError` is called. |
| Wrong or missing key | 401 | `UNAUTHENTICATED` | No |
| Address not allowed | 403 | `PERMISSION_DENIED` | No |
| Frontend key from another site, or sending what it may not | 403 | `PERMISSION_DENIED` | No |
| Key's rate limit used up | 429 (`Retry-After`) | `RESOURCE_EXHAUSTED` | Yes, after `Retry-After` |
| Unknown store in the header | 400 | `INVALID_ARGUMENT` | No |
| Not OTLP / not protobuf or JSON / too large | 400 / 415 / 413 | — | No |

## What's stored

Exactly what the in-process exporter stores: the same attribute, event and link JSON, the resource's
`service.name`, the instrumentation scope, span kind and status, and the HTTP status code. Logs keep
their trace and span ids, so the dashboard links them to their trace. A log's body is stored as
text: structured bodies as JSON.

The collector can't read the sending apps' source, so it can't add source snapshots to exceptions
itself. Snapshots that a sending app recorded (`RecordExceptionWithSource`, or any exception once
the app calls `.AddSourceSnapshots()` or `AddPowerTracesSourceSnapshots()`) arrive in
`exception.details` and are stored as they are. The sending app needs only the `PowerTraces`
package for that, next to its OTLP exporter.

Bodies, headers and the signed-in user work the same way: an ASP.NET Core app that adds
`.AddBodyCapture()`, `.AddHeaderCapture()` or `.AddUserCapture()` (package PowerTraces.AspNetCore)
records them on its spans before they're sent, and the collector stores them as they arrive.

The OTLP definitions are the official ones (open-telemetry/opentelemetry-proto v1.11.0,
Apache-2.0; the license ships in the package as `opentelemetry-proto-LICENSE.txt`).

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
