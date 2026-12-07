using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PowerTraces.Collector;

namespace PowerTraces;

public static class PowerTracesBuilderCollectorExtensions
{
    /// <summary>Adds the OTLP collector, writing to the stores added to <c>AddPowerTraces(...)</c>,
    /// with settings from the <c>Collector</c> section and then <paramref name="configure"/>.
    /// <c>app.MapPowerTraces()</c> serves it.</summary>
    public static PowerTracesBuilder AddCollector(this PowerTracesBuilder builder, Action<PowerTracesCollectorOptions>? configure = null)
    {
        PowerTracesCollectorOptions? added = null;
        builder.Services.AddPowerTracesCollector(o =>
        {
            builder.Section?.GetSection("Collector").Bind(o);
            configure?.Invoke(o);
            added = o;
        });

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPowerTracesEndpointMapper, CollectorEndpointMapper>());

        // So .AddExporter() doesn't record each OTLP request this app receives as a trace of its own.
        var httpPrefix = string.IsNullOrWhiteSpace(added!.HttpPrefix.Trim('/')) ? "" : "/" + added.HttpPrefix.Trim('/');
        builder.Services.AddSingleton(new PowerTracesOwnEndpoint("^" + System.Text.RegularExpressions.Regex.Escape(httpPrefix) + "/v1/(traces|logs)$"));
        builder.Services.AddSingleton(new PowerTracesOwnEndpoint(@"^/opentelemetry\.proto\.collector\."));

        return builder;
    }

    /// <summary>Adds conventions to the collector's endpoints only, e.g.
    /// <c>.WithCollector(e =&gt; e.RequireHost("*:4317", "*:4318"))</c>.</summary>
    public static PowerTracesEndpoints WithCollector(this PowerTracesEndpoints endpoints, Action<IEndpointConventionBuilder> configure) =>
        endpoints.With(CollectorEndpointMapper.PartName, "Add .AddCollector() to services.AddPowerTraces(...).", configure);

    private sealed class CollectorEndpointMapper : IPowerTracesEndpointMapper
    {
        public const string PartName = "Collector";

        public string Part => PartName;

        public IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints) => endpoints.MapPowerTracesCollector();
    }
}
