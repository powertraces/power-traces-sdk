using Microsoft.AspNetCore.Http;

namespace PowerTraces.Dashboard.Internal;

/// <summary>Where the dashboard is, as the browser sees it. The mount prefix ("/otel") alone isn't
/// enough: the app can be served from a sub-folder (an IIS sub-application, a proxy forwarding
/// "/myapp", <c>UsePathBase</c>) and the dashboard can be mapped inside a route group
/// (<c>app.MapGroup("/admin").MapPowerTraces()</c>). So the base is worked out from each request:
/// its full path (PathBase + Path) minus the part below the dashboard.</summary>
internal static class MountBase
{
    /// <summary>E.g. "/myapp/admin/otel" for a request to "/myapp/admin/otel/traces/abc" with
    /// <paramref name="belowMount"/> "traces/abc"; "" when the dashboard is the site's root.</summary>
    public static string Of(HttpRequest request, string? belowMount, string mountPrefix)
    {
        var full = (request.PathBase + request.Path).Value?.TrimEnd('/') ?? "";
        var below = (belowMount ?? "").Trim('/');

        string candidate;
        if (below.Length == 0)
        {
            candidate = full;
        }
        else if (full.EndsWith("/" + below, StringComparison.OrdinalIgnoreCase))
        {
            candidate = full[..^(below.Length + 1)];
        }
        else
        {
            candidate = Fallback(request, mountPrefix);
        }

        // Whatever comes in front, the base always ends with the mount itself.
        return candidate.EndsWith(mountPrefix, StringComparison.OrdinalIgnoreCase) ? candidate : Fallback(request, mountPrefix);
    }

    private static string Fallback(HttpRequest request, string mountPrefix) =>
        (request.PathBase + new PathString(mountPrefix.Length == 0 ? null : mountPrefix)).Value?.TrimEnd('/') ?? "";
}
