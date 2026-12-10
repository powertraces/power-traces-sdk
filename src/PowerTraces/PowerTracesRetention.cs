using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PowerTraces.Dashboard.Query;

namespace PowerTraces;

public static class PowerTracesRetention
{
    /// <summary>Applies each database's retention policy in this app, at startup and then every
    /// <see cref="PowerTracesOptions.RetentionSweepInterval"/> (default one hour). <c>.AddDashboard()</c>
    /// and <c>.AddCollector()</c> already add it; call it in an app with neither that should keep
    /// the databases tidy. One app per database is enough: the policy is stored in the database.</summary>
    public static PowerTracesBuilder AddRetentionSweep(this PowerTracesBuilder builder)
    {
        builder.Services.AddPowerTracesRetentionSweep();
        return builder;
    }

    /// <summary>The same as <see cref="AddRetentionSweep(PowerTracesBuilder)"/>, for parts added
    /// to the service collection directly.</summary>
    public static IServiceCollection AddPowerTracesRetentionSweep(this IServiceCollection services)
    {
        PowerTracesSettings.GetOrAdd(services, configuration: null, PowerTracesConfiguration.DefaultSectionName);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RetentionSweeper>());
        return services;
    }
}
