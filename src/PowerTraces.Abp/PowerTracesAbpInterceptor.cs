using System.Diagnostics;
using PowerTraces.Diagnostics;
using Volo.Abp.DynamicProxy;

namespace PowerTraces.Abp;

/// <summary>Records a span for each call to a traced ABP service: <c>{Class}.{Method}</c>, ending
/// when the call does. A failure marks the span and records the exception.</summary>
internal sealed class PowerTracesAbpInterceptor(ServiceTracingState state) : AbpInterceptor
{
    public override async Task InterceptAsync(IAbpMethodInvocation invocation)
    {
        // An auto API controller call already has the action filter's span.
        if (AbpTracing.IsSpanFor(Activity.Current, invocation.Method))
        {
            await invocation.ProceedAsync();
            return;
        }

        var type = invocation.TargetObject is { } target ? ProxyHelper.GetUnProxiedType(target) : invocation.Method.DeclaringType!;
        using var activity = ServiceTracingProxy.StartCall(state.Settings, type, invocation.Method, invocation.Arguments);
        if (activity is null)
        {
            await invocation.ProceedAsync();
            return;
        }

        try
        {
            await invocation.ProceedAsync();
        }
        catch (Exception ex)
        {
            ServiceTracingProxy.Fail(activity, ex);
            throw;
        }
    }
}
