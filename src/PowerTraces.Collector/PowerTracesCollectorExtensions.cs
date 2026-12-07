using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PowerTraces.Collector.Internal;

namespace PowerTraces.Collector;

public static class PowerTracesCollectorExtensions
{
    /// <summary>Adds an OTLP receiver that writes the traces and logs other apps send to the
    /// stores registered with the provider packages (<c>AddPowerTracesXxxDashboard</c>), the same
    /// ones the dashboard shows. Then call <see cref="MapPowerTracesCollector"/>.</summary>
    public static IServiceCollection AddPowerTracesCollector(this IServiceCollection services, Action<PowerTracesCollectorOptions>? configure = null)
    {
        var options = new PowerTracesCollectorOptions();
        configure?.Invoke(options);
        options.Check(PowerTracesProblems.For(services));

        // Adding it again replaces the settings rather than registering a second collector.
        services.RemoveAll<PowerTracesCollectorOptions>();
        services.AddSingleton(options);
        services.TryAddSingleton<CollectorStores>();
        services.TryAddSingleton<CollectorHandler>();

        // Per-service limits, so the host's own gRPC services keep theirs.
        services.AddGrpc()
            .AddServiceOptions<OtlpTraceGrpcService>(o => o.MaxReceiveMessageSize = options.MaxRequestBytes)
            .AddServiceOptions<OtlpLogsGrpcService>(o => o.MaxReceiveMessageSize = options.MaxRequestBytes);

        return services;
    }

    /// <summary>Same as <see cref="AddPowerTracesCollector(IServiceCollection, Action{PowerTracesCollectorOptions}?)"/>,
    /// with the settings read from <c>{sectionName}:Collector</c> (default
    /// <c>PowerTraces:Collector</c>). <paramref name="configure"/> runs afterwards, for anything
    /// set in code such as <see cref="PowerTracesCollectorOptions.OnWriteError"/>.</summary>
    public static IServiceCollection AddPowerTracesCollector(
        this IServiceCollection services, IConfiguration configuration,
        string sectionName = PowerTracesConfiguration.DefaultSectionName,
        Action<PowerTracesCollectorOptions>? configure = null) =>
        services.AddPowerTracesCollector(o =>
        {
            configuration.GetSection(sectionName).GetSection("Collector").Bind(o);
            configure?.Invoke(o);
        });

    /// <summary>Serves OTLP: the gRPC <c>TraceService</c>/<c>LogsService</c>, and
    /// <c>POST {HttpPrefix}/v1/traces</c> and <c>/v1/logs</c> over HTTP. Stops the app at startup
    /// if there's no store to write to. The returned builder applies to every collector endpoint,
    /// e.g. <c>.RequireHost("*:4317", "*:4318")</c> to serve them only on OTLP's usual ports.</summary>
    /// <remarks>Mapping it again (also through <c>app.MapPowerTraces()</c>) returns the first
    /// mapping instead of adding the same routes twice. Setup problems never stop the app: they're
    /// logged and shown on the dashboard, and the collector answers 503 (gRPC UNAVAILABLE) until
    /// they're fixed.</remarks>
    public static IEndpointConventionBuilder MapPowerTracesCollector(this IEndpointRouteBuilder endpoints) =>
        PowerTracesMappedOnce.GetOrMap(endpoints, "collector", () => MapCollector(endpoints));

    private static IEndpointConventionBuilder MapCollector(IEndpointRouteBuilder endpoints)
    {
        var handler = endpoints.ServiceProvider.GetService<CollectorHandler>();
        if (handler is null)
        {
            PowerTracesProblems.For(endpoints.ServiceProvider).Report("Collector", PowerTracesProblemSeverity.Error,
                $"{nameof(MapPowerTracesCollector)}() was called, but the collector wasn't added, so nothing is served. " +
                "Add .AddCollector() to services.AddPowerTraces(...).");
            return new CompositeConventionBuilder([]);
        }

        var options = handler.Options;

        // Find the stores now, so their problems are reported at startup rather than at the first request.
        _ = endpoints.ServiceProvider.GetRequiredService<CollectorStores>().All;

        var builders = new List<IEndpointConventionBuilder>();
        if (options.EnableGrpc)
        {
            if (options.AcceptTraces)
            {
                builders.Add(endpoints.MapGrpcService<OtlpTraceGrpcService>());
            }

            if (options.AcceptLogs)
            {
                builders.Add(endpoints.MapGrpcService<OtlpLogsGrpcService>());
            }
        }

        if (options.EnableHttp)
        {
            var prefix = string.IsNullOrWhiteSpace(options.HttpPrefix) || options.HttpPrefix == "/" ? "" : "/" + options.HttpPrefix.Trim('/');
            var group = prefix.Length == 0 ? endpoints : endpoints.MapGroup(prefix);
            group.MapOtlpHttp(handler, builders);
        }

        var all = new CompositeConventionBuilder(builders);
        if (options.Hosts.Count > 0)
        {
            all.RequireHost(options.Hosts.ToArray());
        }

        return all;
    }

    private sealed class CompositeConventionBuilder(IReadOnlyList<IEndpointConventionBuilder> builders) : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention)
        {
            foreach (var builder in builders)
            {
                builder.Add(convention);
            }
        }

        public void Finally(Action<EndpointBuilder> finallyConvention)
        {
            foreach (var builder in builders)
            {
                builder.Finally(finallyConvention);
            }
        }
    }
}
