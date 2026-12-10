using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using PowerTraces.Dashboard.Internal;
using PowerTraces.Dashboard.Query;

namespace PowerTraces.Dashboard;

public static class PowerTracesDashboardEndpointRouteBuilderExtensions
{
    /// <summary>Mounts the PowerTraces dashboard (traces/logs UI + its query API) at
    /// <paramref name="prefix"/> (default "/otel") over every store registered with a provider
    /// package's <c>AddPowerTracesXxxDashboard(...)</c> (e.g. PowerTraces.MSSQL's
    /// <c>AddPowerTracesMsSqlDashboard</c>): the mount doesn't need to know where the data is. With
    /// more than one store the sidebar gets a picker, listing each by
    /// <see cref="PowerTracesDashboardOptions.Name"/>, and the chosen one is part of the page's
    /// address so links open on the same store.</summary>
    /// <param name="endpoints">The app (or route group) to mount on.</param>
    /// <param name="prefix">The path the dashboard is served under, e.g. "/otel".</param>
    /// <param name="configureUi">Branding.</param>
    /// <param name="configureSecurity">Who may open the dashboard: sign-in accounts (a signed token
    /// after login, instead of a password on every request) and the networks it answers.</param>
    public static IEndpointConventionBuilder MapPowerTracesDashboard(
        this IEndpointRouteBuilder endpoints, string prefix = PowerTracesConfiguration.DefaultDashboardPath,
        Action<PowerTracesDashboardUiOptions>? configureUi = null,
        Action<PowerTracesDashboardSecurityOptions>? configureSecurity = null)
    {
        var ui = new PowerTracesDashboardUiOptions();
        configureUi?.Invoke(ui);
        var security = new PowerTracesDashboardSecurityOptions();
        configureSecurity?.Invoke(security);
        return Mount(endpoints, prefix, [], () => DiscoverSources(endpoints.ServiceProvider), ui, security, lockedBecause: null);
    }

    /// <summary>Mounts the dashboard with the settings given to
    /// <c>services.AddPowerTraces().AddDashboard(...)</c> (path, branding, sign-in, allowed
    /// networks, hosts), over every database added. Without <c>.AddDashboard()</c>, it's the
    /// dashboard at "/otel" with default settings. <c>app.MapPowerTraces()</c> calls this for you.</summary>
    /// <param name="endpoints">The app (or route group) to mount on.</param>
    public static IEndpointConventionBuilder MapPowerTracesDashboard(this IEndpointRouteBuilder endpoints)
    {
        var mount = endpoints.ServiceProvider.GetService<PowerTracesDashboardMountOptions>();
        if (mount is null)
        {
            return endpoints.MapPowerTracesDashboard(PowerTracesConfiguration.DefaultDashboardPath, configureUi: null, configureSecurity: null);
        }

        if (mount.Disabled)
        {
            return PowerTracesMappedOnce.GetOrMap(endpoints, "dashboard:disabled", () =>
            {
                endpoints.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("PowerTraces").LogInformation(
                    "The PowerTraces dashboard is turned off (Dashboard:Disabled is true): none of it is mapped.");
                return new PowerTracesNothingMapped();
            });
        }

        return Mount(endpoints, mount.Path, mount.Hosts, () => DiscoverSources(endpoints.ServiceProvider), mount.Ui, mount.Security, mount.LockedBecause);
    }

    private static List<(string Name, PowerTracesDatabaseProvider? Provider, IDashboardStore Store)> DiscoverSources(IServiceProvider services)
    {
        // Names are already unique: the catalog keeps the first of two with one name and reports it.
        var entries = PowerTracesDashboardSources.GetSources(services);
        if (entries.Count == 0)
        {
            PowerTracesProblems.For(services).Report(Part, PowerTracesProblemSeverity.Error,
                "The dashboard has no database to show. Add one to services.AddPowerTraces() (e.g. .AddSqlServer() with PowerTraces:SqlServer set to a connection string), " +
                "or call a provider package's AddPowerTracesXxxDashboard(...).");
        }

        return entries
            .Select(e => (e.Name, (PowerTracesDatabaseProvider?)e.Provider, Store: PowerTracesDashboardSources.GetStore(services, e.Name)))
            .Where(e => e.Store is not null)
            .Select(e => (e.Name, e.Item2, e.Store!))
            .ToList();
    }

    /// <summary>Mounts the dashboard over the one store registered under
    /// <paramref name="provider"/>, without a source picker. Kept for existing apps;
    /// <see cref="MapPowerTracesDashboard(IEndpointRouteBuilder, string, Action{PowerTracesDashboardUiOptions}?, Action{PowerTracesDashboardSecurityOptions}?)"/>
    /// finds the stores by itself.</summary>
    /// <param name="endpoints">The app (or route group) to mount on.</param>
    /// <param name="prefix">The path the dashboard is served under, e.g. "/otel".</param>
    /// <param name="provider">Which registered <see cref="IDashboardStore"/> to browse.</param>
    /// <param name="username">With <paramref name="password"/>: one account for the login page,
    /// the same as adding it to <see cref="PowerTracesDashboardSecurityOptions.Admins"/>.</param>
    /// <param name="password">See <paramref name="username"/>.</param>
    /// <param name="configureUi">Branding.</param>
    /// <param name="configureSecurity">Who may open the dashboard: sign-in accounts and the
    /// networks it answers.</param>
    public static IEndpointConventionBuilder MapPowerTracesDashboard(
        this IEndpointRouteBuilder endpoints, string prefix, PowerTracesDatabaseProvider provider,
        string? username = null, string? password = null, Action<PowerTracesDashboardUiOptions>? configureUi = null,
        Action<PowerTracesDashboardSecurityOptions>? configureSecurity = null)
    {
        // Half a login (a user without a password, or the reverse) locks the dashboard rather than
        // leaving it open.
        var lockedBecause = string.IsNullOrEmpty(username) != string.IsNullOrEmpty(password)
            ? $"set both {nameof(username)} and {nameof(password)} to require a login, or leave both unset."
            : null;

        var services = endpoints.ServiceProvider;
        IReadOnlyList<(string, PowerTracesDatabaseProvider?, IDashboardStore)> Sources()
        {
            var entry = PowerTracesDashboardSources.GetSources(services).LastOrDefault(e => e.Provider == provider);
            if (entry is null || PowerTracesDashboardSources.GetStore(services, entry.Name) is not { } store)
            {
                PowerTracesProblems.For(services).Report(Part, PowerTracesProblemSeverity.Error,
                    $"The dashboard at {prefix} shows nothing: no {provider} database was added. Add one (e.g. .Add{provider}() on AddPowerTraces()).");
                return [];
            }

            return [(entry.Name, provider, store)];
        }

        var ui = new PowerTracesDashboardUiOptions();
        configureUi?.Invoke(ui);
        var security = new PowerTracesDashboardSecurityOptions();
        if (!string.IsNullOrEmpty(username))
        {
            security.AddAdmin(username, password!);
        }

        configureSecurity?.Invoke(security);
        return Mount(endpoints, prefix, [], Sources, ui, security, lockedBecause);
    }

    private const string Part = "Dashboard";

    /// <summary>Maps a dashboard once per app and prefix: mapping the same one again (e.g.
    /// <c>MapPowerTracesDashboard()</c> and <c>MapPowerTraces()</c> both) returns the first mapping
    /// instead of adding its routes twice. Setup problems never stop the app; a broken sign-in or
    /// network setting locks the dashboard instead of opening it.</summary>
    private static IEndpointConventionBuilder Mount(
        IEndpointRouteBuilder endpoints, string prefix, IList<string> hosts,
        Func<IReadOnlyList<(string Name, PowerTracesDatabaseProvider? Provider, IDashboardStore Store)>> sources,
        PowerTracesDashboardUiOptions uiOptions, PowerTracesDashboardSecurityOptions securityOptions, string? lockedBecause)
    {
        var mountPrefix = NormalizePrefix(prefix);
        return PowerTracesMappedOnce.GetOrMap(endpoints, "dashboard:" + mountPrefix, () =>
        {
            var problems = PowerTracesProblems.For(endpoints.ServiceProvider);
            DashboardSecurity? security = null;
            if (lockedBecause is null)
            {
                try
                {
                    security = new DashboardSecurity(mountPrefix, securityOptions, uiOptions.Title);
                }
                catch (InvalidOperationException ex)
                {
                    lockedBecause = ex.Message;
                }
            }

            IEndpointConventionBuilder builder;
            if (security is null)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    $"The dashboard at {(mountPrefix.Length == 0 ? "/" : mountPrefix)} is locked (it answers 503 to everyone) until its sign-in or network settings are fixed: {lockedBecause}");
                builder = MapLocked(endpoints, mountPrefix);
            }
            else
            {
                builder = MapDashboard(endpoints, mountPrefix, sources(), uiOptions, security, problems);
            }

            if (hosts.Count > 0)
            {
                builder.RequireHost(hosts.ToArray());
            }

            return builder;
        });
    }

    /// <summary>A dashboard whose security settings are broken: every request gets 503 and a short
    /// page saying so. The details are only in the app's log, not shown to whoever asks.</summary>
    private static IEndpointConventionBuilder MapLocked(IEndpointRouteBuilder endpoints, string mountPrefix)
    {
#if NET7_0_OR_GREATER
        var group = endpoints.MapGroup(mountPrefix);
#else
        var group = RouteGroupCompat.Create(endpoints, mountPrefix);
#endif
        IResult Locked(HttpContext context)
        {
            context.Response.Headers["Cache-Control"] = "no-store";
            var html = context.Request.Headers["Accept"].ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
            return html
                ? Results.Content(LockedPage, "text/html; charset=utf-8", System.Text.Encoding.UTF8)
                : Results.Text("The PowerTraces dashboard is unavailable: its settings have a problem. Details are in the app's log.");
        }

        group.Map("/", (Func<HttpContext, IResult>)(context => WithStatus(context, Locked(context))));
        group.Map("/{**path}", (Func<HttpContext, IResult>)(context => WithStatus(context, Locked(context))));
        return group;
    }

    private static IResult WithStatus(HttpContext context, IResult result)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return result;
    }

    private const string LockedPage = """
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Dashboard unavailable</title>
        <style>:root{color-scheme:light dark}body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;padding:16px;font:14px/1.5 system-ui,sans-serif;background:Canvas;color:CanvasText}main{max-width:440px;border:1px solid color-mix(in srgb,CanvasText 15%,transparent);border-radius:12px;padding:24px}h1{margin:0 0 6px;font-size:16px}p{margin:0;opacity:.75}</style>
        </head><body><main><h1>The dashboard is unavailable</h1><p>Its sign-in or network settings have a problem, so it stays closed until they're fixed. The details are in the app's log.</p></main></body></html>
        """;

    /// <summary>The mount itself. The first source answers on <c>/api/...</c> (as a single-store
    /// mount always has, so scripts keep working) and every source, the first included, on
    /// <c>/api/src/{slug}/...</c>; <c>/api/sources</c> lists them for the UI and
    /// <c>/api/problems</c> the setup problems found.</summary>
    private static IEndpointConventionBuilder MapDashboard(
        IEndpointRouteBuilder endpoints, string mountPrefix,
        IReadOnlyList<(string Name, PowerTracesDatabaseProvider? Provider, IDashboardStore Store)> sourceList,
        PowerTracesDashboardUiOptions uiOptions,
        DashboardSecurity security,
        PowerTracesProblems problems)
    {
        var sources = DashboardDataSource.Create(sourceList);
        foreach (var source in sources)
        {
            if (source.Store is ISearchIndexBackfill backfill)
            {
                SearchIndexBackfiller.Start(endpoints.ServiceProvider, source.Store, backfill);
            }
        }

        var fileProvider = new ManifestEmbeddedFileProvider(typeof(PowerTracesDashboardEndpointRouteBuilderExtensions).Assembly, "wwwroot");
        var indexHtml = new DashboardIndexHtml(fileProvider);

#if NET7_0_OR_GREATER
        var group = endpoints.MapGroup(mountPrefix);

        // The network check sits on the parent group so it covers the page, its files and the API
        // alike (nested route groups inherit their parent's filters); the token check only on the
        // API, since the page has to load for anyone to reach its login form.
        if (security.NetworkRestricted)
        {
            group.AddEndpointFilter(DashboardFilter.Create(security.CheckNetwork));
        }

        if (security.LoginEnabled)
        {
            group.AddEndpointFilter(DashboardFilter.Create(context =>
            {
                security.AddResponseHeaders(context);
                return null;
            }));
        }

        IEndpointRouteBuilder ApiFor(string path, DashboardDataSource? source) =>
            group.MapGroup(path).AddEndpointFilter(DashboardFilter.CreateAsync(security.CheckTokenAsync)).AddEndpointFilter(async (ctx, next) =>
            {
                if (source is null)
                {
                    return await next(ctx).ConfigureAwait(false);
                }

                if (!security.CanAccess(ctx.HttpContext, source.Name))
                {
                    return NoAccess(source);
                }

                try
                {
                    // Cheap after the first call — each IDashboardStore guards its own schema/index
                    // creation so this is a no-op once warm, not a per-request DB round-trip.
                    await source.Store.EnsureSchemaAsync(ctx.HttpContext.RequestAborted).ConfigureAwait(false);
                    var result = await next(ctx).ConfigureAwait(false);
                    problems.Clear(PowerTracesProblems.StoreKey(source.Name));
                    return result;
                }
                catch (Exception ex) when (StoreFailed(ex, ctx.HttpContext))
                {
                    return Unreachable(source, ex);
                }
            });
#else
        // ASP.NET Core 6 has no route groups or endpoint filters: RouteGroupCompat does the same
        // job (prefix + per-endpoint filters, parent group's filters running first).
        var group = RouteGroupCompat.Create(endpoints, mountPrefix);

        if (security.NetworkRestricted)
        {
            group.AddFilter(DashboardFilter.Create(security.CheckNetwork));
        }

        if (security.LoginEnabled)
        {
            group.AddFilter(DashboardFilter.Create(context =>
            {
                security.AddResponseHeaders(context);
                return null;
            }));
        }

        IEndpointRouteBuilder ApiFor(string path, DashboardDataSource? source) =>
            RouteGroupCompat.Create(group, path).AddFilter(DashboardFilter.CreateAsync(security.CheckTokenAsync)).AddFilter(async (context, next) =>
            {
                if (source is null)
                {
                    await next(context).ConfigureAwait(false);
                    return;
                }

                if (!security.CanAccess(context, source.Name))
                {
                    await NoAccess(source).ExecuteAsync(context).ConfigureAwait(false);
                    return;
                }

                try
                {
                    await source.Store.EnsureSchemaAsync(context.RequestAborted).ConfigureAwait(false);
                    await next(context).ConfigureAwait(false);
                    problems.Clear(PowerTracesProblems.StoreKey(source.Name));
                }
                catch (Exception ex) when (StoreFailed(ex, context) && !context.Response.HasStarted)
                {
                    await Unreachable(source, ex).ExecuteAsync(context).ConfigureAwait(false);
                }
            });
#endif
        // Endpoints that read no store: they keep answering even when a store can't be reached.
        var api = ApiFor("/api", null);
        // Only the stores the signed-in account may open: an admin, all; a user, those they signed in to.
        api.MapGet("/sources", (HttpContext context) => Results.Ok(sources
            .Where(s => security.CanAccess(context, s.Name))
            .Select(s => new { s.Name, s.Slug, Provider = s.Provider?.ToString(), KeepsAccounts = security.KeepsAccounts(s.Name) })));

        // Setup problems PowerTraces worked around instead of stopping the app; only for signed-in users.
        api.MapGet("/problems", () => Results.Ok(problems.All.Select(p => new { p.Part, Severity = p.Severity.ToString(), p.Message, p.At })));
        security.UseAccounts(sources.Select(s => (s.Name, s.Store)), problems);
        security.MapAuthEndpoints(group, api);

        // The first store also answers on /api/..., as a single-store mount always has. Each store
        // keeps its own users and API keys, managed under its own api/.../admin.
        if (sources.Count > 0)
        {
            var first = ApiFor("/api", sources[0]);
            first.MapQueryEndpoints(sources[0].Store);
            security.MapAdminEndpoints(first, sources[0].Name);
        }

        foreach (var source in sources)
        {
            var storeApi = ApiFor("/api/src/" + source.Slug, source);
            storeApi.MapQueryEndpoints(source.Store);
            security.MapAdminEndpoints(storeApi, source.Name);
        }

        // Anything else under /api is a mistake (an unknown store, a typo), not a page of the app:
        // answer 404 rather than letting the page's catch-all below serve its HTML.
        api.Map("/{**rest}", () => Results.NotFound());

        group.MapSpa(mountPrefix, fileProvider, indexHtml, uiOptions, security.LoginEnabled);

        return group;

        // A store the signed-in user didn't sign in to: as if it weren't there.
        static IResult NoAccess(DashboardDataSource source) =>
            Results.Json(new { error = $"You can't open \"{source.Name}\"." }, statusCode: StatusCodes.Status403Forbidden);

        // A store that can't be reached (wrong password, database down) answers 503 with what's
        // wrong instead of a bare 500, and is listed with the setup problems until it works again.
        IResult Unreachable(DashboardDataSource source, Exception ex)
        {
            var message = $"Store \"{source.Name}\" can't be reached: {PowerTracesConnectionStrings.SafeReason(ex, source.Provider)}";
            problems.Report("Databases", PowerTracesProblemSeverity.Error, message, PowerTracesProblems.StoreKey(source.Name));
            return Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>A failure of the store, not of the request: the browser leaving (a superseded
    /// search) isn't one.</summary>
    private static bool StoreFailed(Exception ex, HttpContext context) =>
        !(ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested);

    private static string NormalizePrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix == "/")
        {
            return "";
        }

        return "/" + prefix.Trim('/');
    }
}
