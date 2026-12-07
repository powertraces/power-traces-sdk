using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace PowerTraces.Capture;

/// <summary>Puts <see cref="CaptureMiddleware"/> first in the app's pipeline, so it sees each
/// request's body before anything reads it and each reply as it's written. Registered once,
/// whichever <c>AddXxxCapture</c> asked for it.</summary>
internal sealed class CaptureStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseMiddleware<CaptureMiddleware>();
        next(app);
    };
}

/// <summary>Records bodies, headers and the user on the ASP.NET Core request span, as set up by
/// <c>AddBodyCapture</c>, <c>AddHeaderCapture</c> and <c>AddUserCapture</c>. Does nothing for
/// requests whose span isn't recorded.</summary>
internal sealed class CaptureMiddleware(RequestDelegate next, CaptureState state, IServiceProvider services)
{
    private readonly PowerTracesProblems _problems = PowerTracesProblems.For(services);

    public async Task InvokeAsync(HttpContext context)
    {
        var activity = context.Features.Get<IHttpActivityFeature>()?.Activity ?? Activity.Current;
        if (activity is null || !activity.IsAllDataRequested)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var path = context.Request.Path.Value ?? "/";
        var own = state.IsOwnPath(services, path);
        var body = state.Body is { Incoming: true } b && !own && !CaptureState.Matches(b.ExcludePaths, path) ? b : null;
        var headers = state.Headers is { Incoming: true } h && !own && !CaptureState.Matches(h.ExcludePaths, path) ? h : null;
        var user = own ? null : state.User;
        if (body is null && headers is null && user is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        CaptureReadStream? requestBody = null;
        if (body is not null && body.Captures(context.Request.ContentType))
        {
            requestBody = new CaptureReadStream(context.Request.Body, body.MaxBytes);
            context.Request.Body = requestBody;
        }

        IHttpResponseBodyFeature? originalResponse = null;
        CaptureResponseBody? responseBody = null;
        if (body is not null && context.Features.Get<IHttpResponseBodyFeature>() is { } feature)
        {
            originalResponse = feature;
            responseBody = new CaptureResponseBody(feature, body.MaxBytes, () => body.Captures(context.Response.ContentType));
            context.Features.Set<IHttpResponseBodyFeature>(responseBody);
        }

        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            if (requestBody is not null)
            {
                context.Request.Body = requestBody.Inner;
                Record(activity, "http.request.body", requestBody.Captured, context.Request.ContentType, context.Request.Headers["Content-Encoding"], body!);
            }

            if (responseBody is not null)
            {
                await responseBody.FlushWriterAsync().ConfigureAwait(false);
                context.Features.Set(originalResponse);
                if (responseBody.Capturing)
                {
                    Record(activity, "http.response.body", responseBody.Captured, context.Response.ContentType, context.Response.Headers["Content-Encoding"], body!);
                }
            }

            if (headers is not null)
            {
                headers.Record(activity, "http.request.header.", Pairs(context.Request.Headers));
                headers.Record(activity, "http.response.header.", Pairs(context.Response.Headers));
            }

            if (user is not null)
            {
                RecordUser(activity, context, user);
            }
        }
    }

    /// <summary>Records a body as <paramref name="key"/>, with <c>.size</c> (<paramref name="size"/>,
    /// or all the bytes that went through) and <c>.truncated</c> when it was cut.</summary>
    internal static void Record(Activity activity, string key, CaptureBuffer captured, string? contentType, StringValues contentEncoding, BodySettings settings, long? size = -1)
    {
        if (BodyText.Read(captured.Bytes, captured.Length, captured.Cut, contentType, contentEncoding.ToString(), settings.MaxBytes, settings) is not { } text)
        {
            return;
        }

        activity.SetTag(key, text.Text);
        if ((size == -1 ? captured.Total : size) is { } bytes)
        {
            activity.SetTag(key + ".size", bytes);
        }

        if (text.Truncated)
        {
            activity.SetTag(key + ".truncated", true);
        }
    }

    private void RecordUser(Activity activity, HttpContext context, PowerTracesUserCaptureOptions options)
    {
        PowerTracesUser? user;
        try
        {
            user = options.Resolver is { } resolver ? resolver(context) : PowerTracesUser.FromClaims(context.User, options);
        }
        catch (Exception ex)
        {
            _problems.Report("UserCapture", PowerTracesProblemSeverity.Warning,
                $"The user resolver threw {ex.GetType().Name}: {ex.Message}. No user is recorded for those requests.");
            return;
        }

        if (user is null)
        {
            return;
        }

        SetIfAny(activity, "user.id", user.Id);
        SetIfAny(activity, "user.name", user.Name);
        SetIfAny(activity, "user.email", user.Email);
        if (user.Roles.Count > 0)
        {
            activity.SetTag("user.roles", user.Roles.ToArray());
        }

        foreach (var (key, value) in user.Attributes)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                activity.SetTag(key, value);
            }
        }
    }

    private static void SetIfAny(Activity activity, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            activity.SetTag(key, value);
        }
    }

    private static IEnumerable<KeyValuePair<string, IEnumerable<string>>> Pairs(IHeaderDictionary headers) =>
        headers.Select(h => new KeyValuePair<string, IEnumerable<string>>(h.Key, h.Value.Where(v => v is not null).Select(v => v!)));
}
