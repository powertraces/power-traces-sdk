using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Diagnostics;
using Volo.Abp.AspNetCore.Mvc;
using Volo.Abp.Modularity;

namespace PowerTraces.Abp;

/// <summary>Makes <c>AddServiceTracing&lt;T&gt;()</c> and <c>AddAssemblyTracing&lt;T&gt;()</c> work
/// the ABP way: through ABP's own interceptors instead of interface proxies, so application services
/// called as auto API controllers, services injected by their class, and the calls between them all
/// get spans. Add it to your module's <c>[DependsOn]</c>; the app must use Autofac
/// (<c>UseAutofac()</c>), as ABP's interceptors need it.</summary>
/// <example><code>
/// [DependsOn(typeof(PowerTracesAbpModule), ...)]
/// public class MyAppModule : AbpModule
/// {
///     public override void ConfigureServices(ServiceConfigurationContext context)
///     {
///         context.Services.AddPowerTraces(context.Services.GetConfiguration())
///             .AddAssemblyTracing&lt;MyAppApplicationModule&gt;()
///             .AddAssemblyTracing&lt;MyAppDomainModule&gt;();
///     }
/// }
/// </code></example>
[DependsOn(typeof(AbpAspNetCoreMvcModule))]
public class PowerTracesAbpModule : AbpModule
{
    public override void PreConfigureServices(ServiceConfigurationContext context)
    {
        var services = context.Services;
        var state = ServiceTracingState.GetOrAdd(services, PowerTracesProblems.For(services));
        state.UseExternalInterception();

        services.AddTransient<PowerTracesAbpInterceptor>();
        services.AddTransient<PowerTracesAbpActionFilter>();

        // ABP runs these when the container is built, so the tracing calls can come before or after
        // the services are registered, in any module or in Program.cs.
        services.OnRegistered(registration =>
        {
            if (AbpTracing.TracedBy(state, registration.ImplementationType) is { } reason)
            {
                registration.Interceptors.TryAdd<PowerTracesAbpInterceptor>();
                state.MarkFound(reason);
            }
        });
    }

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        Configure<MvcOptions>(options => options.Filters.AddService<PowerTracesAbpActionFilter>());
    }
}
