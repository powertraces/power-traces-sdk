using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Trace;
using PowerTraces.Diagnostics;

namespace PowerTraces;

/// <summary>Spans for the app's own code: every call to its services, through their interfaces.</summary>
public static class PowerTracesBuilderServiceTracingExtensions
{
    /// <summary>The <c>ActivitySource</c> of the service spans. Added to the app's OpenTelemetry
    /// setup by itself; add it yourself with <c>AddSource</c> when you build the tracer without
    /// <c>AddOpenTelemetry()</c>.</summary>
    public const string ActivitySourceName = ServiceTracingState.ActivitySourceName;

    /// <summary>Traces the services of <typeparamref name="TMarker"/>'s assembly: adds
    /// <c>{assembly name}.*</c> to <see cref="PowerTracesServiceTracingOptions.Include"/>, so
    /// <c>AddServiceTracing&lt;OrderService&gt;()</c>, with <c>OrderService</c> in
    /// <c>MyApp.Orders</c>, traces every interface in <c>MyApp.Orders</c> and in namespaces under
    /// it. Call it once per assembly; see <see cref="AddServiceTracing(PowerTracesBuilder, Action{PowerTracesServiceTracingOptions}?)"/>.</summary>
    public static PowerTracesBuilder AddServiceTracing<TMarker>(this PowerTracesBuilder builder, Action<PowerTracesServiceTracingOptions>? configure = null) =>
        builder.AddServiceTracing(options =>
        {
            options.Include.Add(typeof(TMarker).Assembly.GetName().Name + ".*");
            configure?.Invoke(options);
        });

    /// <summary>Records a span for every call to the included services, through their interfaces:
    /// named <c>{Interface}.{Method}</c>, a child of the span the call is made in, ending when the
    /// call does (for a <c>Task</c> or <c>ValueTask</c>, when it completes). A failure marks the span
    /// as an error and records the exception, with source snapshots when
    /// <c>AddSourceSnapshots()</c> is on. Settings come from the <c>ServiceTracing</c> section, then
    /// <paramref name="configure"/>.</summary>
    /// <remarks>
    /// Services are wrapped when this is called, so call it after registering them; ones registered
    /// later aren't traced, and are reported at startup. It can be called again: each call adds its
    /// <see cref="PowerTracesServiceTracingOptions.Include"/> and
    /// <see cref="PowerTracesServiceTracingOptions.Exclude"/> patterns to the earlier ones, the
    /// other settings are the last call's, and no service is ever wrapped twice. Only interfaces
    /// are traced: a class registered as itself isn't, and neither are open generics
    /// (<c>IRepository&lt;&gt;</c>).
    /// </remarks>
    public static PowerTracesBuilder AddServiceTracing(this PowerTracesBuilder builder, Action<PowerTracesServiceTracingOptions>? configure = null)
    {
        var options = new PowerTracesServiceTracingOptions();
        builder.Section?.GetSection("ServiceTracing").Bind(options);
        configure?.Invoke(options);

        var first = !builder.Services.Any(d => d.ServiceType == typeof(ServiceTracingState));
        var state = ServiceTracingState.GetOrAdd(builder.Services, builder.Problems);
        if (first)
        {
            builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ServiceTracingCheck>());
            builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddSource(ServiceTracingState.ActivitySourceName));
        }

        state.Add(options);
        return builder;
    }
}
