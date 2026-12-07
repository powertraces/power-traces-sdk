using Microsoft.AspNetCore.Http;

namespace PowerTraces.Dashboard.Internal;

/// <summary>Turns a check — <see langword="null"/> to let the request through, or the response to
/// send instead — into an endpoint filter (ASP.NET Core 7+) or a <c>RouteGroupCompat</c>
/// filter (ASP.NET Core 6), so the dashboard's security checks are written once.</summary>
internal static class DashboardFilter
{
#if NET7_0_OR_GREATER
    public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Create(Func<HttpContext, IResult?> check) =>
        async (context, next) => check(context.HttpContext) is { } refused
            ? refused
            : await next(context).ConfigureAwait(false);

    public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> CreateAsync(Func<HttpContext, Task<IResult?>> check) =>
        async (context, next) => await check(context.HttpContext).ConfigureAwait(false) is { } refused
            ? refused
            : await next(context).ConfigureAwait(false);
#else
    public static Func<HttpContext, RequestDelegate, Task> Create(Func<HttpContext, IResult?> check) =>
        (context, next) => check(context) is { } refused ? refused.ExecuteAsync(context) : next(context);

    public static Func<HttpContext, RequestDelegate, Task> CreateAsync(Func<HttpContext, Task<IResult?>> check) =>
        async (context, next) =>
        {
            if (await check(context).ConfigureAwait(false) is { } refused)
            {
                await refused.ExecuteAsync(context).ConfigureAwait(false);
            }
            else
            {
                await next(context).ConfigureAwait(false);
            }
        };
#endif
}
