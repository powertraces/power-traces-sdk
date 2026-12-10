using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Grpc.AspNetCore.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PowerTraces.Collector.Internal;

namespace PowerTraces.Collector;

public static class PowerTracesCollectorExtensions
{
    /// <summary>Adds an OTLP receiver that writes the traces and logs other apps send to the
    /// databases added to <c>AddPowerTraces()</c> (or with a provider package's
    /// <c>AddPowerTracesXxxDashboard</c>), the same ones the dashboard shows. Settings come from the
    /// <c>PowerTraces:Collector</c> section, then
    /// <c>services.Configure&lt;PowerTracesCollectorOptions&gt;</c>, then
    /// <paramref name="configure"/>, read when the collector is first used. Then call
    /// <see cref="MapPowerTracesCollector"/>; <c>AddPowerTraces().AddCollector()</c> does both.</summary>
    /// <remarks>Adding it again replaces <paramref name="configure"/> rather than registering a
    /// second collector.</remarks>
    public static IServiceCollection AddPowerTracesCollector(this IServiceCollection services, Action<PowerTracesCollectorOptions>? configure = null)
    {
        var firstCall = !services.Any(d => d.ServiceType == typeof(CollectorSetup));
        services.AddSingleton(new CollectorSetup(configure));
        if (!firstCall)
        {
            return services;
        }

        var settings = PowerTracesSettings.GetOrAdd(services, configuration: null, PowerTracesConfiguration.DefaultSectionName);
        services.AddSingleton(sp =>
        {
            var code = sp.GetServices<CollectorSetup>().LastOrDefault()?.Configure;
            var options = PowerTracesSettings.Build(sp, settings.GetSection(sp)?.GetSection("Collector"), Microsoft.Extensions.Options.Options.DefaultName, code);
            options.Check(PowerTracesProblems.For(sp));
            return options;
        });
        services.AddPowerTracesRetentionSweep();
        services.TryAddSingleton<CollectorStores>();
        services.TryAddSingleton<CollectorHandler>();
        services.TryAddSingleton<PowerTraces.Dashboard.IPowerTracesCollectorCheck, CollectorCheck>();

        // Per-service limits, so the host's own gRPC services keep theirs.
        services.AddGrpc();
        services.AddOptions<GrpcServiceOptions<OtlpTraceGrpcService>>()
            .Configure<PowerTracesCollectorOptions>((o, collector) => o.MaxReceiveMessageSize = collector.MaxRequestBytes);
        services.AddOptions<GrpcServiceOptions<OtlpLogsGrpcService>>()
            .Configure<PowerTracesCollectorOptions>((o, collector) => o.MaxReceiveMessageSize = collector.MaxRequestBytes);

        return services;
    }

    /// <summary>The last <c>AddPowerTracesCollector</c>/<c>AddCollector</c> call's <c>configure</c>.</summary>
    private sealed record CollectorSetup(Action<PowerTracesCollectorOptions>? Configure);

    /// <summary>Serves OTLP: the gRPC <c>TraceService</c>/<c>LogsService</c>, and
    /// <c>POST {HttpPrefix}/v1/traces</c> and <c>/v1/logs</c> over HTTP. The returned builder applies to every collector endpoint,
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
                "Add .AddCollector() to services.AddPowerTraces().");
            return new CompositeConventionBuilder([]);
        }

        var options = handler.Options;
        if (options.Disabled)
        {
            endpoints.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("PowerTraces").LogInformation(
                "The PowerTraces collector is turned off (Collector:Disabled is true): none of it is mapped.");
            return new PowerTracesNothingMapped();
        }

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

        handler.Mapped = true;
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
