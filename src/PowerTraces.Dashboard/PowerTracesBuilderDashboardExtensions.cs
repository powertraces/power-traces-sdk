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
    /// settings from the <c>Dashboard</c> section (<c>Disabled</c>, <c>Path</c>, <c>Title</c>,
    /// <c>AllowedNetworks</c>, ... side by side) and the sign-in from the <c>Security</c> section
    /// (<c>Admins</c>, <c>SigningKey</c>, ...), then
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
            var root = builder.GetSection(sp);
            var section = root?.GetSection("Dashboard");
            var code = sp.GetServices<DashboardSetup>().LastOrDefault()?.Configure;
            return builder.GetOptions(sp, "Dashboard", code, before: o =>
            {
                // "Dashboard": the page (Disabled, Path, Hosts, Title, Subtitle) and who may reach it
                // (AllowedNetworks, ShowBlockedAddressPage), side by side.
                if (section is not null && section.Value is null)
                {
                    section.Bind(o.Ui);
                    var misplaced = SignInKeys.Where(k => section.GetSection(k).Value is not null || section.GetSection(k).GetChildren().Any()).ToList();
                    if (misplaced.Count > 0)
                    {
                        // Fails closed: a sign-in set in the wrong place mustn't leave the dashboard open.
                        o.LockedBecause = $"{string.Join(", ", misplaced)} go under PowerTraces:Security, not PowerTraces:Dashboard.";
                    }

                    section.GetSection(nameof(PowerTracesDashboardSecurityOptions.AllowedNetworks)).Bind(o.Security.AllowedNetworks);
                    if (bool.TryParse(section[nameof(PowerTracesDashboardSecurityOptions.ShowBlockedAddressPage)], out var showBlocked))
                    {
                        o.Security.ShowBlockedAddressPage = showBlocked;
                    }
                }

                // "Security": the sign-in (admins, the signing key, token lifetime, lockout).
                var security = root?.GetSection("Security");
                if (security is not null && security.Value is null && security.GetChildren().Any())
                {
                    var read = new PowerTracesDashboardSecurityOptions();
                    security.Bind(read);
                    foreach (var admin in read.Admins)
                    {
                        o.Security.Admins[admin.Key] = admin.Value;
                    }

                    o.Security.SigningKey = read.SigningKey ?? o.Security.SigningKey;
                    o.Security.TokenLifetime = read.TokenLifetime;
                    o.Security.MaxFailedLogins = read.MaxFailedLogins;
                    o.Security.LockoutDuration = read.LockoutDuration;
                    if (security.GetSection(nameof(PowerTracesDashboardSecurityOptions.AllowedNetworks)).GetChildren().Any()
                        || security[nameof(PowerTracesDashboardSecurityOptions.ShowBlockedAddressPage)] is not null)
                    {
                        builder.Problems.Report("Dashboard", PowerTracesProblemSeverity.Warning,
                            "AllowedNetworks and ShowBlockedAddressPage go under PowerTraces:Dashboard (the dashboard's) or PowerTraces:Collector (the collector's), not PowerTraces:Security; they're ignored there.");
                    }
                }
            });
        });
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPowerTracesEndpointMapper, DashboardEndpointMapper>());
        builder.AddRetentionSweep();

        // So .AddExporter() doesn't record the dashboard's own requests.
        builder.Services.AddSingleton(sp =>
        {
            var mount = sp.GetRequiredService<PowerTracesDashboardMountOptions>();
            var path = mount.Path;
            return new PowerTracesOwnEndpoint(mount.Disabled || string.IsNullOrWhiteSpace(path.Trim('/'))
                ? PowerTracesOwnEndpoint.Nothing
                : PowerTracesBuilderExporterExtensions.PrefixPattern(path));
        });

        return builder;
    }

    /// <summary>Adds conventions to the dashboard's endpoints only, e.g.
    /// <c>.WithDashboard(e =&gt; e.RequireAuthorization("Admins"))</c>.</summary>
    public static PowerTracesEndpoints WithDashboard(this PowerTracesEndpoints endpoints, Action<IEndpointConventionBuilder> configure) =>
        endpoints.With(DashboardEndpointMapper.PartName, "Add .AddDashboard() to services.AddPowerTraces().", configure);

    private static readonly string[] SignInKeys =
    [
        nameof(PowerTracesDashboardSecurityOptions.Admins), nameof(PowerTracesDashboardSecurityOptions.SigningKey),
        nameof(PowerTracesDashboardSecurityOptions.TokenLifetime), nameof(PowerTracesDashboardSecurityOptions.MaxFailedLogins),
        nameof(PowerTracesDashboardSecurityOptions.LockoutDuration),
    ];

    /// <summary>The last <c>AddDashboard</c> call's <c>configure</c>.</summary>
    private sealed record DashboardSetup(Action<PowerTracesDashboardMountOptions>? Configure);

    private sealed class DashboardEndpointMapper : IPowerTracesEndpointMapper
    {
        public const string PartName = "Dashboard";

        public string Part => PartName;

        public IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints) => endpoints.MapPowerTracesDashboard();
    }
}
