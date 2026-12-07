using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PowerTraces.Dashboard;

namespace PowerTraces;

public static class PowerTracesBuilderDashboardExtensions
{
    /// <summary>Adds the dashboard, over every store added to <c>AddPowerTraces(...)</c>, with
    /// settings from the <c>Dashboard</c> section and then <paramref name="configure"/>.
    /// <c>app.MapPowerTraces()</c> serves it.</summary>
    public static PowerTracesBuilder AddDashboard(this PowerTracesBuilder builder, Action<PowerTracesDashboardMountOptions>? configure = null)
    {
        var options = new PowerTracesDashboardMountOptions();
        builder.Section?.GetSection("Dashboard").Bind(options);
        configure?.Invoke(options);

        builder.Services.RemoveAll<PowerTracesDashboardMountOptions>();
        builder.Services.AddSingleton(options);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPowerTracesEndpointMapper, DashboardEndpointMapper>());

        // So .AddExporter() doesn't record the dashboard's own requests.
        if (!string.IsNullOrWhiteSpace(options.Prefix.Trim('/')))
        {
            builder.Services.AddSingleton(new PowerTracesOwnEndpoint(PowerTracesBuilderExporterExtensions.PrefixPattern(options.Prefix)));
        }

        return builder;
    }

    /// <summary>Adds conventions to the dashboard's endpoints only, e.g.
    /// <c>.WithDashboard(e =&gt; e.RequireAuthorization("Admins"))</c>.</summary>
    public static PowerTracesEndpoints WithDashboard(this PowerTracesEndpoints endpoints, Action<IEndpointConventionBuilder> configure) =>
        endpoints.With(DashboardEndpointMapper.PartName, "Add .AddDashboard() to services.AddPowerTraces(...).", configure);

    private sealed class DashboardEndpointMapper : IPowerTracesEndpointMapper
    {
        public const string PartName = "Dashboard";

        public string Part => PartName;

        public IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints) => endpoints.MapPowerTracesDashboard();
    }
}
