# PowerTraces.Dashboard

An embedded traces/logs viewer UI + query API for [PowerTraces](https://www.nuget.org/packages/PowerTraces)
— mount it in your ASP.NET Core app with one line. The whole SPA is embedded in the package, so
there's nothing extra to publish or build (Node/Yarn aren't required at runtime).

This package doesn't know about any specific database: it shows whichever stores the database
packages registered. Install the one(s) you use:

| Package | Adds |
|---|---|
| [`PowerTraces.MSSQL`](https://www.nuget.org/packages/PowerTraces.MSSQL) | `.AddSqlServer()` |
| [`PowerTraces.PostgreSQL`](https://www.nuget.org/packages/PowerTraces.PostgreSQL) | `.AddPostgreSql()` |
| [`PowerTraces.MongoDb`](https://www.nuget.org/packages/PowerTraces.MongoDb) | `.AddMongoDb()` |
| [`PowerTraces.MySQL`](https://www.nuget.org/packages/PowerTraces.MySQL) | `.AddMySql()` |
| [`PowerTraces.Sqlite`](https://www.nuget.org/packages/PowerTraces.Sqlite) | `.AddSqlite()` |
| [`PowerTraces.ClickHouse`](https://www.nuget.org/packages/PowerTraces.ClickHouse) | `.AddClickHouse()` |

Runs on ASP.NET Core 6 and later (`net6.0` through `net11.0` builds).

## Install

```
dotnet add package PowerTraces.Dashboard
dotnet add package PowerTraces.MSSQL   # or whichever provider you're already exporting to
```

## Mount it

```csharp
using PowerTraces;

builder.Services.AddPowerTraces()
    .AddSqlServer()      // the database: PowerTraces:SqlServer (or several; see below)
    .AddDashboard();     // the UI, at PowerTraces:Dashboard:Path (default "/otel")

var app = builder.Build();
app.MapPowerTraces();
```

Every setting below can be given in code, `.AddDashboard(o => ...)`, or in configuration: the
dashboard's own in `PowerTraces:Dashboard` and the sign-in in `PowerTraces:Security`, each at one
level (see [Settings in appsettings.json](#settings-in-appsettingsjson)).

To turn the dashboard off without changing code, set `PowerTraces:Dashboard:Disabled` to `true`:
none of it is mapped, page or API, so everything under its path answers 404. The collector, if
added, keeps accepting the API keys already made.

Open `/otel`:

- **Overview** — requests, error rate, latency and log volume over the last hour/6h/24h/7d, the
  busiest operations with their error rates, recent failures and the latest logs.
- **Traces** and **Logs** — search, time range, service, severity/error and attribute filters, and
  extra attribute columns.
- **Trace detail** — the span tree on a time axis (foldable, searchable, critical path
  highlighted) beside the selected span's details, a hotspots view (where it failed, time by
  service, slowest spans), and **Keep forever** to exempt the trace from retention.
- **Ignore rules** — stop exporting noisy traces or spans without a redeploy.
- **Retention** — how long to keep traces and logs, whether failures are kept regardless, the
  pinned traces, and the last cleanup's results.

The UI follows the OS light/dark setting, or can be pinned to either from the sidebar.

It works wherever the app is served from: a sub-folder (an IIS sub-application, a proxy that
forwards `/myapp`, `app.UsePathBase("/myapp")`) or a route group
(`app.MapGroup("/admin").MapPowerTraces()`). Its files, links, API calls and sign-in cookie follow
the address the browser uses, e.g. `/myapp/admin/otel`.

## Retention cleanup

Cleanup follows the policy saved on the Retention page (off until enabled). It runs in every app
with the dashboard or the collector, even when they're disabled: at startup, then hourly. It's set
at the top of the settings, not under `Dashboard`. When several such apps share a database, one is
enough, so turn it off in the others:

```json
"PowerTraces": { "RetentionSweepInterval": "00:00:00" }
```

In code: `AddPowerTraces().Configure(o => o.RetentionSweepInterval = null)`. An app with neither
the dashboard nor the collector can run it with `.AddRetentionSweep()`.

## Sign-in (optional)

```csharp
.AddDashboard(o =>
{
    o.Security.AddAdmin("admin", builder.Configuration["AdminPassword"]!);
    o.Security.SigningKey = builder.Configuration["SigningKey"];          // 32+ characters
    o.Security.TokenLifetime = TimeSpan.FromHours(8);                     // default
})
```

The accounts in the settings are the **admins**. Everyone else is added by an admin on the
dashboard (see [Users and API keys](#users-and-api-keys) below), so the settings only need the
admin account. With an admin set, the dashboard shows a login page. A correct sign-in returns a signed JSON Web
Token (HS256) that the browser keeps in an `HttpOnly`, `SameSite=Strict` cookie scoped to the
mount, so page scripts can't read it and other sites can't send it. The password crosses the
network once, at sign-in, instead of on every request. Every API call checks the token; the page
and its files load without one, since they hold no telemetry and the login form is part of them.

- **Expiry and sign-out.** A token lasts `TokenLifetime` (at most 7 days). **Sign out** in the
  sidebar revokes it at once. Removing an admin from the configuration locks it out at once;
  deleting a user on the dashboard, or setting their password, ends their sign-ins at once.
- **Signing key.** Set `SigningKey` whenever the app runs on more than one server or people should
  stay signed in across restarts. Without it, each process picks a random key at startup.
- **Too many wrong passwords.** After `MaxFailedLogins` failures (default 5) from one address, that
  address waits `LockoutDuration` (default 15 minutes).
- **Scripts and tools.** `POST {prefix}/api/auth/login` with the header `X-PowerTraces-Request: 1`
  and `{"username": "...", "password": "..."}` returns `{ "token": ... }`; send it as
  `Authorization: Bearer <token>` on later calls.
- **Cross-site requests.** Sign-in, and every change made with the cookie, must carry the
  `X-PowerTraces-Request` header, which forms and links on other sites can't add.
- Serve the app over HTTPS: the cookie is marked `Secure` on HTTPS requests.

### Users and API keys

Admins see two more pages:

- **Users.** Add the people who may sign in, set a new password for one, or delete one. Users see
  everything on the dashboard (traces, logs, ignore rules, retention) but not these two pages. A
  user changes their own password from the person icon next to **Sign out**. A user can't take
  the name of an admin.
- **API keys.** Create the keys apps present when they send telemetry to the
  [collector](../PowerTraces.Collector), and revoke them. A new key is shown once, to copy; only
  its first characters are kept in readable form.
  - A **server** key works from any sender.
  - A **frontend** key, for a web app that sends from the browser, needs the sites it's used from
    (`app.example.com`, `localhost:5173`, `*.example.com`). It also needs what it may send (traces,
    logs or both; traces by default) and a rate limit (60 requests a minute by default).

  Any key can have a rate limit. Change a key's settings later with **Edit**; the key itself
  stays the same.

  When the app also runs the collector, the page starts with **How to send**: the addresses
  apps should send to (from `Collector:PublicUrl`, or else the address the dashboard is open on,
  on a port from `Collector:Hosts` when those are set), and code to copy for a backend
  (OpenTelemetry's environment variables, and .NET) and for a frontend (JavaScript in the
  browser). A new key shows the same code with the key filled in.

  When the app also runs the collector, a new key is tested at once: the app sends a test span (or
  log record, for a frontend key that may send only logs) to its own collector over HTTP, as
  another app would, with the new key. So the key, the collector's routes (`Hosts`, `HttpPrefix`)
  and the write to the database are all checked, and the page links to the test trace (service
  `powertraces-collector-check`). If it fails, the page says why. **Test again** repeats it.

Each database keeps its own users and keys, in its Settings table (every built-in database has
one), so nothing is added to the configuration and every server sharing a database sees the same
users and keys (within 30 seconds; at once on the server where the change was made). Passwords are
stored as PBKDF2-SHA256 hashes with a random salt, API keys as SHA-256 hashes.

With several databases, both pages manage the one picked in the sidebar:

- **Signing in** checks the name and password against every database. The user sees only the
  databases where they matched; with no match anywhere, they can't sign in. Admins see them all.
  A user's new password is set in every database they signed in to.
- **An API key** writes only to the databases that keep it. A database with no key gets nothing
  from the collector (the app's own exporter writes to it directly and needs none).

The API behind the pages, for admins only, per database (`api/src/{slug}/admin/...`; plain
`api/admin/...` is the first): `GET`/`POST admin/users`, `PUT admin/users/{name}/password`,
`DELETE admin/users/{name}`, `GET`/`POST admin/api-keys`, `DELETE admin/api-keys/{id}` and
`GET admin/collector` (where to send) and `POST admin/collector/test` with
`{"apiKey": "...", "signal": "traces"}`. A user's own password:
`POST api/auth/password` with `{"currentPassword": "...", "newPassword": "..."}`.

The older `MapPowerTracesDashboard(path, provider, username, password)` arguments still work and
add one admin account. They give that account the login page above, not HTTP Basic Auth.

To use your organization's single sign-on (Entra ID, Okta, Keycloak, ADFS, Windows
authentication) instead, leave the accounts unset and put the app's own policy on the dashboard:

```csharp
app.MapPowerTraces()
   .WithDashboard(e => e.RequireAuthorization("PowerTracesViewers"));
```

## Restricting access to some networks or machines

```csharp
.AddDashboard(o =>
{
    o.Security.AllowedNetworks.Add("10.20.0.0/16");   // the office network
    o.Security.AllowedNetworks.Add("192.168.1.25");   // one machine
    o.Security.AllowedNetworks.Add("127.0.0.1");      // the server itself
})
```

The API refuses every other address with a 404, before any sign-in is checked. A person who opens
the dashboard from another address sees a page showing that address, as the server sees it,
with a **Copy** button, so they can send it to whoever manages the list. The dashboard's own files
stay closed to them. To answer with a plain 404 instead, as if nothing were mounted there:

```csharp
o.Security.ShowBlockedAddressPage = false;
```

Addresses can be IPv4 or IPv6, single or in CIDR form. This combines with
sign-in: set both to require an allowed machine *and* an account.

Behind a reverse proxy or load balancer, the app sees the proxy's address unless it applies the
forwarded headers. Trust only your own proxy:

```csharp
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownProxies.Add(IPAddress.Parse("10.20.0.5"));
});
// ...
app.UseForwardedHeaders();
```

## Settings in appsettings.json

```json
{
  "PowerTraces": {
    "SqlServer": "",
    "RetentionSweepInterval": "01:00:00",
    "Security": {
      "Admins": { "admin": "" },
      "SigningKey": "",
      "TokenLifetime": "08:00:00",
      "MaxFailedLogins": 5,
      "LockoutDuration": "00:15:00"
    },
    "Dashboard": {
      "Disabled": false,
      "Path": "/otel",
      "Hosts": [ "*:5000" ],
      "Title": "Orders API",
      "Subtitle": "Production",
      "AllowedNetworks": [ "10.20.0.0/16", "192.168.1.25" ],
      "ShowBlockedAddressPage": true
    }
  }
}
```

- **`Security`** is the sign-in; **`Dashboard`** is the dashboard itself and who may reach it.
  `Admins`, `SigningKey`, `TokenLifetime`, `MaxFailedLogins` or `LockoutDuration` written under
  `Dashboard` lock it (503, with the reason in the log) until they're moved to `Security`, so a
  setting in the wrong place never leaves it open. `AllowedNetworks` belongs to each part
  (`Dashboard`, `Collector`); under `Security` it's ignored and reported.
- **`Hosts`** keeps the dashboard to some hosts or ports, e.g. `"*:5000"`, when the app serves other
  things on other ports.
- **`Admins`** holds only the admins (other users are added on the dashboard); left out, there's
  no login; the users and API keys admins add are kept in each database. And **`AllowedNetworks`** left out accepts every address.
- **Callbacks.** `.AddDashboard(o => ...)` and `services.Configure<PowerTracesDashboardMountOptions>(...)`
  work alongside, for anything set in code; they run after the configuration. In code, the
  page's settings are under `o.Ui` and the sign-in ones under `o.Security`.
- **Secrets.** Keep passwords and `SigningKey` empty in the file and supply them from user secrets,
  environment variables (`PowerTraces__Security__Admins__admin=...`) or a key vault. An
  admin with an empty password locks the dashboard (503 for everyone, details in the log) until it's
  filled in; it never opens up without one.
- **Setup problems** (a database left out, the collector turned off, a duplicate exporter skipped)
  never stop the app, and nothing is checked at startup. They're shown to signed-in users in a bar
  at the top of every page. With no database at all, the dashboard says so instead of showing empty
  pages. A database that can't be reached (it's down, a wrong password) answers 503 with the
  reason, is listed the same way, and clears itself once it works again. The others keep working.

The [main README](https://github.com/powertraces/power-traces-sdk#everything-in-appsettingsjson)
covers databases, the exporter, secrets and per-environment files.

## Database connections

The dashboard uses at most `MaxConcurrentQueries` connections at a time (default 8); further
requests wait without holding one, so it can't drain the pool your application uses. Requests the
browser abandons — a superseded search, leaving the page — are cancelled on the server and free
their connection immediately.

```csharp
.AddSqlServer("Main", connectionString, o => o.MaxConcurrentQueries = 4)
```

## Multiple databases at once

The dashboard doesn't need to be told where the data is: it shows every database added to
`AddPowerTraces()`. With more than one, the sidebar gets a **Source** picker that lists them by
name, the key they're listed under. Names must be unique: when two match, only the first is used
and the problem is reported.

```json
"PowerTraces": {
  "SqlServer": {
    "Production": "",
    "Staging": ""
  },
  "PostgreSql": {
    "Analytics": ""
  }
}
```

```csharp
builder.Services.AddPowerTraces()
    .AddSqlServer()
    .AddPostgreSql()
    .AddDashboard();
```

Or in code: `.AddSqlServer("Production", prodCs).AddSqlServer("Staging", stagingCs)`.

Databases from configuration are listed by kind, in the order the `.AddXxx()` calls are made, then
in name order; databases added in code come after, in the order they're added.

- **Links.** The chosen store is part of the page's address (`/otel/s/production/traces/…`), so a
  copied link opens on the same store. An address without one, such as an older link or plain
  `/otel`, opens the store this browser used last, or the first one registered.
- **Each store is separate.** Each store has its own ignore rules, retention policy and pinned
  traces, since they live in its database, and the retention cleanup runs for each one.
- **The API.** Each store answers under `/otel/api/src/{store}/…`, e.g. `/otel/api/src/production/traces`.
  `/otel/api/…` without a store still answers, from the first registered store, so existing scripts
  keep working. `/otel/api/sources` lists the stores and their slugs.
- **One store.** With a single store, nothing changes: no picker, and no store in the address.

To serve one store per mount instead, the older call still works, without a picker:
`app.MapPowerTracesDashboard("/otel/prod", PowerTracesDatabaseProvider.SqlServer)`.

To browse stores written by different apps, register each store's connection string here. The
exporters stay in the apps that produce the telemetry.

## Excluding the dashboard's own traffic

With `.AddExporter()` in the same `AddPowerTraces()`, requests to the dashboard aren't recorded:
browsing it doesn't fill the trace list. With the older `AddPowerTracesXxxExporter(connectionString)`,
add the mount yourself: `o.ExcludePaths.Add("^/otel(/|$)")`.

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
