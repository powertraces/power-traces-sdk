using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

namespace PowerTraces.Dashboard.Internal;

internal static class SpaEndpoints
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public static void MapSpa(this IEndpointRouteBuilder group, string mountPrefix, IFileProvider fileProvider, DashboardIndexHtml indexHtml, PowerTracesDashboardUiOptions uiOptions, bool loginEnabled)
    {
        // The page's base depends on where the app is served from (a sub-folder, a route group),
        // which only the request knows; each base's page is rendered once and kept. Bases come
        // from the server's own setup, so there are only ever a few.
        var shells = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        IResult Shell(HttpContext context, string? path)
        {
            var basePath = MountBase.Of(context.Request, path, mountPrefix);
            var html = shells.Count < 32
                ? shells.GetOrAdd(basePath, b => indexHtml.Render(b, uiOptions, loginEnabled))
                : shells.TryGetValue(basePath, out var cached) ? cached : indexHtml.Render(basePath, uiOptions, loginEnabled);
            return Results.Text(html, "text/html", System.Text.Encoding.UTF8);
        }

        group.MapGet("/", (HttpContext context) => Shell(context, null));

        group.MapGet("/{**path}", (string? path, HttpContext context) =>
        {
            if (!string.IsNullOrEmpty(path))
            {
                var file = fileProvider.GetFileInfo(path);
                if (file.Exists && !file.IsDirectory)
                {
                    var contentType = ContentTypes.TryGetContentType(file.Name, out var type)
                        ? type
                        : "application/octet-stream";
                    return Results.Stream(file.CreateReadStream(), contentType);
                }
            }

            // Not a known asset — treat it as a client-side route (e.g. /otel/traces/abcd) and let
            // React Router take it from there.
            return Shell(context, path);
        });
    }
}
