# PowerTraces.AspNetCore

`app.MapPowerTraces()`: maps every PowerTraces part added to `services.AddPowerTraces()` (the
[dashboard](https://www.nuget.org/packages/PowerTraces.Dashboard) and the
[collector](https://www.nuget.org/packages/PowerTraces.Collector)) in one call.

It comes with those packages; there's no need to install it yourself for that.

It also records more of each request on its span: bodies, headers and who made it. Install it for
that in any ASP.NET Core app, including one that sends its telemetry over OTLP to
[PowerTraces.Collector](https://www.nuget.org/packages/PowerTraces.Collector): it all runs in the
app, so it works whatever the spans are exported with.

```csharp
builder.Services.AddPowerTraces()
    .AddBodyCapture()      // request and response bodies
    .AddHeaderCapture()    // request and response headers
    .AddUserCapture();     // who made the request
```

Each is off until it's added, and adding it again replaces its settings. A wrong setting is
skipped and reported (log and dashboard), never thrown. Settings come from `PowerTraces:BodyCapture`,
`PowerTraces:HeaderCapture` and `PowerTraces:UserCapture`, then the callback.

## Bodies

`.AddBodyCapture(o => ...)` records `http.request.body` and `http.response.body` as text, with
`.size` (bytes) and `.truncated` (when cut).

| Setting | Default | What it does |
|---|---|---|
| `Incoming` | `true` | Requests the app receives, and its replies, on the ASP.NET Core request span. |
| `Outgoing` | `true` | Calls the app makes through `IHttpClientFactory`, and their replies (see below). |
| `ContentTypes` | empty: every text format | The types to record: `application/json`, `text/*`, `application/*+json`. Bodies that aren't text (files, images, `multipart/form-data`) are never recorded; a type listed that isn't text is reported. |
| `MaxBytes` | 16 KB | The most of each body recorded. The app still reads and sends all of it. |
| `HiddenFields` | the built-in list | Fields whose values become `***`: JSON properties, form fields, XML elements and attributes, at any depth. Names match ignoring case, `_` and `-`. Added to `password`, `secret`, `token`, `accessToken`, `refreshToken`, `apiKey`, `authorization`, `cardNumber`, `cvv`, ... |
| `UseDefaultHiddenFields` | `true` | Turn off to hide only `HiddenFields`. |
| `ExcludePaths` | none | Regular expressions for paths not to record, like `^/account/login$`. The dashboard's and the collector's paths are always left out. |

```json
"BodyCapture": {
  "ContentTypes": [ "application/json" ],
  "MaxBytes": 16384,
  "HiddenFields": [ "ssn", "iban" ],
  "ExcludePaths": [ "^/account/" ]
}
```

How it works:

- **Requests the app receives.** It sits first in the pipeline by itself (no `app.Use...`).
  It keeps a copy of what the app reads from the request body, and of what the app writes to the
  reply, up to `MaxBytes`. Nothing is read ahead or held back: streaming replies still stream, and
  a body the app never reads isn't recorded. Compressed replies (gzip, deflate, br) are decoded
  for the record.
- **Calls the app makes.** HttpClient's own span ends when the reply's headers arrive, before
  anything reads the body, so the body can't go on it. A span of its own, `HTTP {method} {host}`
  (source `PowerTraces.Http`), records the call instead: method, address (without the query
  string), status code, bodies and headers. It's added to every `IHttpClientFactory` client by
  itself, outermost, so retries show as HttpClient spans under it. It ends once the first
  `MaxBytes` of the reply have been read; the rest streams to the caller as before.
  Without `AddOpenTelemetry()`, add the source to your tracer: `.AddSource("PowerTraces.Http")`.
- **Every other `HttpClient`** (`new HttpClient()`, or one a library creates). .NET's own HTTP
  handler raises an event when each request starts and when its reply's headers arrive; that's
  how OpenTelemetry's HttpClient instrumentation sees every client. PowerTraces listens to the
  same events and records, on HttpClient's own span, the request and response headers and the
  request body when it's already in memory (`StringContent`, `ByteArrayContent`, form posts).
  The reply's body isn't: the span ends when the headers arrive, and reading the body there would
  block a thread for the download. A body written while it's sent (`JsonContent`, a stream) isn't
  either. This needs HttpClient's span, so `AddHttpClientInstrumentation()`.

  To record everything for a client you create yourself, use the handler:

  ```csharp
  var client = new HttpClient(new PowerTracesCaptureHandler(app.Services)
  {
      InnerHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) },
  });
  ```

  | | `IHttpClientFactory`, or the handler | Any other `HttpClient` |
  |---|---|---|
  | Request and response headers | ✅ | ✅ |
  | Request body | ✅ | ✅ when in memory |
  | Response body | ✅ | ❌ |

  A call is recorded once: calls through the handler are left out of the events.

Bodies can hold personal data. Hide what shouldn't be stored, and exclude paths such as sign-in.

## Headers

`.AddHeaderCapture(o => ...)` records `http.request.header.<name>` and `http.response.header.<name>`
(OpenTelemetry's names, in lower case), for the same requests and calls as bodies. A header with
one value is recorded as a string; only a header sent more than once is a list.

| Setting | Default | What it does |
|---|---|---|
| `Incoming` / `Outgoing` | `true` | As for bodies. |
| `Headers` | empty: all of them | The headers to record, by name. |
| `HiddenHeaders` | the built-in list | Headers whose values become `***`. Added to `Authorization`, `Proxy-Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`, `Api-Key`, `X-Auth-Token`, `X-Csrf-Token`, `X-Xsrf-Token`. |
| `UseDefaultHiddenHeaders` | `true` | Turn off to hide only `HiddenHeaders`. |
| `ExcludePaths` | none | As for bodies. |

## The user

Records the signed-in user's claims on the span of each request the app receives, once the
request has run (so after authentication). Each claim becomes `user.<claim>`: the claim's type, or
its last part when the type is a URI. A claim with several values becomes a list.

| Claim | Attribute |
|---|---|
| `sub` = `u-42` | `user.sub` = `u-42` |
| `http://schemas.microsoft.com/ws/2008/06/identity/claims/role` = `admin`, `ops` | `user.role` = [`admin`, `ops`] |
| `tenant` = `acme` | `user.tenant` = `acme` |

There are two ways to add it.

**Every claim, except the ones you hide:**

```csharp
.AddUserCapture(o => o.HiddenClaims.Add("password_hash"))
```

```json
"UserCapture": { "HiddenClaims": [ "emailaddress", "phone_number" ] }
```

`HiddenClaims` matches a claim's full type or its last part, ignoring case. It's empty by default,
so every claim is recorded: hide what shouldn't be stored.

**The claims your resolver returns:** a class implementing `IPowerTracesUserResolver`.

```csharp
public sealed class TenantUserResolver(ITenantStore tenants) : IPowerTracesUserResolver
{
    public async ValueTask<IEnumerable<Claim>?> ResolveAsync(HttpContext context)
    {
        if (context.User.FindFirst("sub") is not { } sub) return null;
        return [sub, new Claim("tenant", await tenants.NameOfAsync(sub.Value))];
    }
}

.AddUserCapture<TenantUserResolver>()
```

The resolver comes from the request's services, so it can take the app's own (a database context,
a tenant lookup) in its constructor, and it can be async. It's registered as scoped unless you
registered it yourself. Everything it returns is recorded as it is; nothing is hidden, so the
resolver decides what's stored. Return `null` or nothing to record no user. A resolver that throws
records no user for that request; the problem is reported, and the request goes on.

> The older `.AddUserCapture(context => ...)` still works but is obsolete: a lambda there is easily
> taken for the options overload, which makes IntelliSense and compiler errors confusing. Move the
> lambda's body into a resolver class.

## License

Free for any use, including commercial use, under the PowerTraces Free License (LICENSE.txt in this package): you may use it and ship it unmodified inside your applications, but not modify the code or publish changed copies.
