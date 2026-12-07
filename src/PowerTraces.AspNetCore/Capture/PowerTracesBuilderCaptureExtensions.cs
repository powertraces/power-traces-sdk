using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using OpenTelemetry.Trace;
using PowerTraces.Capture;

namespace PowerTraces;

/// <summary>Recording more of each request on its span: bodies, headers and who made it. Each runs
/// in the app, so it works whatever the spans are sent with: <c>.AddExporter()</c>, or OTLP to
/// PowerTraces.Collector. Each is off until its <c>AddXxxCapture</c> is called; calling it again
/// replaces its settings and never records anything twice.</summary>
public static class PowerTracesBuilderCaptureExtensions
{
    /// <summary>The <c>ActivitySource</c> of the spans <see cref="PowerTracesCaptureHandler"/>
    /// records calls on. Added to the app's OpenTelemetry setup by itself; add it yourself with
    /// <c>AddSource</c> when you build the tracer without <c>AddOpenTelemetry()</c>.</summary>
    public const string ActivitySourceName = CaptureState.ActivitySourceName;

    /// <summary>Records request and response bodies: of requests the app receives, on the ASP.NET
    /// Core request span, and of calls it makes through <c>IHttpClientFactory</c>, on a span of
    /// their own (see <see cref="PowerTracesCaptureHandler"/>). Settings come from the
    /// <c>BodyCapture</c> section, then <paramref name="configure"/>.</summary>
    /// <remarks>Bodies can hold personal data: <see cref="PowerTracesBodyCaptureOptions.HiddenFields"/>
    /// hides the values of fields such as passwords and tokens.</remarks>
    public static PowerTracesBuilder AddBodyCapture(this PowerTracesBuilder builder, Action<PowerTracesBodyCaptureOptions>? configure = null)
    {
        var options = new PowerTracesBodyCaptureOptions();
        builder.Section?.GetSection("BodyCapture").Bind(options);
        configure?.Invoke(options);

        var state = Setup(builder);
        state.Body = BodySettings.From(options, builder.Problems);
        if (state.Body.Outgoing)
        {
            SetupOutgoing(builder);
        }

        return builder;
    }

    /// <summary>Records request and response headers, as <c>http.request.header.&lt;name&gt;</c>
    /// and <c>http.response.header.&lt;name&gt;</c>: of requests the app receives, and of calls it
    /// makes through <c>IHttpClientFactory</c>. Settings come from the <c>HeaderCapture</c>
    /// section, then <paramref name="configure"/>.</summary>
    /// <remarks>Credentials such as <c>Authorization</c> and <c>Cookie</c> are hidden by default
    /// (<see cref="PowerTracesHeaderCaptureOptions.HiddenHeaders"/>).</remarks>
    public static PowerTracesBuilder AddHeaderCapture(this PowerTracesBuilder builder, Action<PowerTracesHeaderCaptureOptions>? configure = null)
    {
        var options = new PowerTracesHeaderCaptureOptions();
        builder.Section?.GetSection("HeaderCapture").Bind(options);
        configure?.Invoke(options);

        var state = Setup(builder);
        state.Headers = HeaderSettings.From(options, builder.Problems);
        if (state.Headers.Outgoing)
        {
            SetupOutgoing(builder);
        }

        return builder;
    }

    /// <summary>Records who made each request the app receives — <c>user.id</c>,
    /// <c>user.name</c>, <c>user.email</c>, <c>user.roles</c> — once the request has run, so after
    /// authentication. By default from the signed-in user's claims; set
    /// <see cref="PowerTracesUserCaptureOptions.Resolver"/> to work it out yourself. Settings come
    /// from the <c>UserCapture</c> section, then <paramref name="configure"/>.</summary>
    public static PowerTracesBuilder AddUserCapture(this PowerTracesBuilder builder, Action<PowerTracesUserCaptureOptions>? configure = null)
    {
        var options = new PowerTracesUserCaptureOptions();
        builder.Section?.GetSection("UserCapture").Bind(options);
        configure?.Invoke(options);

        Setup(builder).User = options;
        return builder;
    }

    private static CaptureState Setup(PowerTracesBuilder builder)
    {
        var state = CaptureState.GetOrAdd(builder.Services);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, CaptureStartupFilter>());
        return state;
    }

    private static void SetupOutgoing(PowerTracesBuilder builder)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(IHttpMessageHandlerBuilderFilter) && d.ImplementationType == typeof(CaptureHandlerFilter)))
        {
            return;
        }

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, CaptureHandlerFilter>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, HttpDiagnosticsCapture>());
        builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddSource(CaptureState.ActivitySourceName));
    }
}
