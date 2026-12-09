using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PowerTraces.Collector;

namespace PowerTraces;

public static class PowerTracesBuilderCollectorExtensions
{
    /// <summary>Adds the OTLP collector, writing to the databases added to <c>AddPowerTraces()</c>,
    /// with settings from the <c>Collector</c> section, then
    /// <c>services.Configure&lt;PowerTracesCollectorOptions&gt;</c>, then <paramref name="configure"/>.
    /// <c>app.MapPowerTraces()</c> serves it.</summary>
    public static PowerTracesBuilder AddCollector(this PowerTracesBuilder builder, Action<PowerTracesCollectorOptions>? configure = null)
    {
        var firstCall = !builder.Services.Any(d => d.ServiceType == typeof(PowerTracesCollectorOptions));
        builder.Services.AddPowerTracesCollector(configure);
        if (!firstCall)
        {
            return builder;
        }

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPowerTracesEndpointMapper, CollectorEndpointMapper>());

        // So .AddExporter() doesn't record each OTLP request this app receives as a trace of its own.
        builder.Services.AddSingleton(sp =>
        {
            var prefix = sp.GetRequiredService<PowerTracesCollectorOptions>().HttpPrefix.Trim('/');
            var httpPrefix = string.IsNullOrWhiteSpace(prefix) ? "" : "/" + prefix;
            return new PowerTracesOwnEndpoint("^" + System.Text.RegularExpressions.Regex.Escape(httpPrefix) + "/v1/(traces|logs)$");
        });
        builder.Services.AddSingleton(new PowerTracesOwnEndpoint(@"^/opentelemetry\.proto\.collector\."));

        return builder;
    }

    /// <summary>Adds conventions to the collector's endpoints only, e.g.
    /// <c>.WithCollector(e =&gt; e.RequireHost("*:4317", "*:4318"))</c>.</summary>
    public static PowerTracesEndpoints WithCollector(this PowerTracesEndpoints endpoints, Action<IEndpointConventionBuilder> configure) =>
        endpoints.With(CollectorEndpointMapper.PartName, "Add .AddCollector() to services.AddPowerTraces().", configure);

    private sealed class CollectorEndpointMapper : IPowerTracesEndpointMapper
    {
        public const string PartName = "Collector";

        public string Part => PartName;

        public IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints) => endpoints.MapPowerTracesCollector();
    }
}
