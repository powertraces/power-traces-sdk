using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using PowerTraces.Diagnostics;
using Volo.Abp;

namespace PowerTraces.Abp;

/// <summary>Records a span for each call to a traced application service made as an auto API
/// controller. ABP's interceptors only see virtual methods when a class is called directly, as MVC
/// does, so this covers every action, virtual or not.</summary>
internal sealed class PowerTracesAbpActionFilter(ServiceTracingState state) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor action
            || !typeof(IRemoteService).IsAssignableFrom(action.ControllerTypeInfo)
            || AbpTracing.TracedBy(state, action.ControllerTypeInfo.AsType()) is null)
        {
            await next();
            return;
        }

        var parameters = action.MethodInfo.GetParameters();
        var args = parameters.Select(p => context.ActionArguments.TryGetValue(p.Name ?? "", out var value) ? value : null).ToArray();
        using var activity = ServiceTracingProxy.StartCall(state.Settings, action.ControllerTypeInfo.AsType(), action.MethodInfo, args);
        if (activity is null)
        {
            await next();
            return;
        }

        activity.SetCustomProperty(AbpTracing.CallProperty, action.MethodInfo);
        var executed = await next();
        if (executed.Exception is { } exception)
        {
            ServiceTracingProxy.Fail(activity, exception);
        }
    }
}
