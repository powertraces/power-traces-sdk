using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PowerTraces.Dashboard;

namespace PowerTraces;

public static class PowerTracesBuilderDashboardExtensions
{
    /// <summary>Adds the dashboard, over every database added to <c>AddPowerTraces()</c>, with
    /// settings from the <c>Dashboard</c> section (<c>Path</c>, <c>Title</c>, <c>Admins</c>,
    /// <c>AllowedNetworks</c>, ... side by side), then
    /// <c>services.Configure&lt;PowerTracesDashboardMountOptions&gt;</c>, then
    /// <paramref name="configure"/>. <c>app.MapPowerTraces()</c> serves it.</summary>
    /// <remarks>Calling it again replaces <paramref name="configure"/>. Settings are read when the
    /// dashboard is mapped.</remarks>
    public static PowerTracesBuilder AddDashboard(this PowerTracesBuilder builder, Action<PowerTracesDashboardMountOptions>? configure = null)
    {
        var firstCall = !builder.Services.Any(d => d.ServiceType == typeof(DashboardSetup));
        builder.Services.AddSingleton(new DashboardSetup(configure));
        if (!firstCall)
        {
            return builder;
        }

        builder.Services.AddSingleton(sp =>
        {
            var section = builder.GetSection(sp)?.GetSection("Dashboard");
            var code = sp.GetServices<DashboardSetup>().LastOrDefault()?.Configure;
            return builder.GetOptions(sp, "Dashboard", code, before: o =>
            {
                // One flat section: the page's and the sign-in settings sit beside Path.
                if (section is not null && section.Value is null)
                {
                    section.Bind(o.Ui);
                    section.Bind(o.Security);
                }
            });
        });
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPowerTracesEndpointMapper, DashboardEndpointMapper>());

        // So .AddExporter() doesn't record the dashboard's own requests.
        builder.Services.AddSingleton(sp =>
        {
            var path = sp.GetRequiredService<PowerTracesDashboardMountOptions>().Path;
            return new PowerTracesOwnEndpoint(string.IsNullOrWhiteSpace(path.Trim('/'))
                ? PowerTracesOwnEndpoint.Nothing
                : PowerTracesBuilderExporterExtensions.PrefixPattern(path));
        });

        return builder;
    }

    /// <summary>Adds conventions to the dashboard's endpoints only, e.g.
    /// <c>.WithDashboard(e =&gt; e.RequireAuthorization("Admins"))</c>.</summary>
    public static PowerTracesEndpoints WithDashboard(this PowerTracesEndpoints endpoints, Action<IEndpointConventionBuilder> configure) =>
        endpoints.With(DashboardEndpointMapper.PartName, "Add .AddDashboard() to services.AddPowerTraces().", configure);

    /// <summary>The last <c>AddDashboard</c> call's <c>configure</c>.</summary>
    private sealed record DashboardSetup(Action<PowerTracesDashboardMountOptions>? Configure);

    private sealed class DashboardEndpointMapper : IPowerTracesEndpointMapper
    {
        public const string PartName = "Dashboard";

        public string Part => PartName;

        public IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints) => endpoints.MapPowerTracesDashboard();
    }
}
