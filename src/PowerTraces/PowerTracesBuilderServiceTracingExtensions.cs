using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Trace;
using PowerTraces.Diagnostics;

namespace PowerTraces;

/// <summary>Spans for the app's own code: every call to its services, through their interfaces.
/// What is traced is chosen by type: one service with <c>AddServiceTracing&lt;T&gt;()</c>, a
/// whole assembly with <c>AddAssemblyTracing&lt;T&gt;()</c>. Both can be called as often as
/// needed: each adds to what is traced, and no service is ever wrapped twice. The settings are
/// shared: read once from configuration, then each call's <c>configure</c> changes what it sets,
/// so a later call without one keeps them.</summary>
/// <remarks>
/// Services are wrapped when these are called, so call them after registering the services; ones
/// registered later aren't traced, and are reported at startup. Each call becomes a span named
/// <c>{Interface}.{Method}</c>, a child of the span the call is made in, ending when the call does
/// (for a <c>Task</c> or <c>ValueTask</c>, when it completes). A failure marks the span as an error
/// and records the exception, with source snapshots when <c>AddSourceSnapshots()</c> is on.
/// Settings come from the <c>ServiceTracing</c> section, then each <c>configure</c> callback.
/// </remarks>
public static class PowerTracesBuilderServiceTracingExtensions
{
    /// <summary>The <c>ActivitySource</c> of the service spans. Added to the app's OpenTelemetry
    /// setup by itself; add it yourself with <c>AddSource</c> when you build the tracer without
    /// <c>AddOpenTelemetry()</c>.</summary>
    public const string ActivitySourceName = ServiceTracingState.ActivitySourceName;

    /// <summary>Traces one service. <typeparamref name="TService"/> is either an interface, traced
    /// whatever class is registered for it (<c>AddServiceTracing&lt;IOrderService&gt;()</c>), or a
    /// class, traced through every interface it's registered as
    /// (<c>AddServiceTracing&lt;OrderService&gt;()</c>).</summary>
    /// <remarks>A class registered as itself, or through a factory, can't be traced; that's reported
    /// at startup.</remarks>
    public static PowerTracesBuilder AddServiceTracing<TService>(this PowerTracesBuilder builder, Action<PowerTracesServiceTracingOptions>? configure = null)
        where TService : class
    {
        var (state, options) = Setup(builder, configure);
        state.AddService(typeof(TService), options);
        return builder;
    }

    /// <summary>Traces every service of <typeparamref name="TMarker"/>'s assembly: each interface
    /// declared in it, and each interface a class in it is registered as.
    /// <see cref="PowerTracesServiceTracingOptions.Exclude"/> leaves interfaces or methods out.</summary>
    public static PowerTracesBuilder AddAssemblyTracing<TMarker>(this PowerTracesBuilder builder, Action<PowerTracesServiceTracingOptions>? configure = null)
    {
        var (state, options) = Setup(builder, configure);
        state.AddAssembly(typeof(TMarker).Assembly, options);
        return builder;
    }

    private static (ServiceTracingState State, PowerTracesServiceTracingOptions Options) Setup(
        PowerTracesBuilder builder, Action<PowerTracesServiceTracingOptions>? configure)
    {
        var first = !builder.Services.Any(d => d.ServiceType == typeof(ServiceTracingState));
        var state = ServiceTracingState.GetOrAdd(builder.Services, builder.Problems);
        if (first)
        {
            builder.Section?.GetSection("ServiceTracing").Bind(state.Options);
            builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ServiceTracingCheck>());
            builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddSource(ServiceTracingState.ActivitySourceName));
        }

        configure?.Invoke(state.Options);
        return (state, state.Options);
    }
}
