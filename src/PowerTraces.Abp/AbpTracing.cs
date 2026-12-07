using System.Diagnostics;
using System.Reflection;
using PowerTraces.Diagnostics;
using Volo.Abp.DynamicProxy;
using Volo.Abp.Modularity;

namespace PowerTraces.Abp;

/// <summary>Which ABP services are traced, and the mark that keeps one call from getting two spans.</summary>
internal static class AbpTracing
{
    /// <summary>Set on a span the action filter started, holding the action's method, so the
    /// interceptor doesn't start a second one for the same call.</summary>
    public const string CallProperty = "PowerTraces.Abp.Call";

    /// <summary>Why <paramref name="implementation"/> is traced: the class itself, one of the
    /// interfaces it implements, or its assembly; <see langword="null"/> when it isn't, or can't be.</summary>
    public static Type? TracedBy(ServiceTracingState state, Type implementation)
    {
        if (!CanIntercept(implementation))
        {
            return null;
        }

        return state.TracedBy(implementation, implementation, classes: true)
            ?? implementation.GetInterfaces()
                .Where(i => !i.IsGenericTypeDefinition)
                .Select(i => state.TracedBy(i, implementation, classes: false))
                .FirstOrDefault(r => r is not null);
    }

    /// <summary>Whether ABP can put an interceptor on <paramref name="type"/>: not one of the types
    /// ABP leaves alone (controllers, pages, ...), not sealed, and not a module, an interceptor or
    /// an EF Core <c>DbContext</c>.</summary>
    private static bool CanIntercept(Type type)
    {
        if (type.IsSealed || type.IsAbstract || DynamicProxyIgnoreTypes.Contains(type)
            || typeof(IAbpModule).IsAssignableFrom(type) || typeof(IAbpInterceptor).IsAssignableFrom(type))
        {
            return false;
        }

        for (var t = type.BaseType; t is not null; t = t.BaseType)
        {
            if (t.FullName == "Microsoft.EntityFrameworkCore.DbContext")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether <paramref name="activity"/> is the action filter's span for
    /// <paramref name="method"/>.</summary>
    public static bool IsSpanFor(Activity? activity, MethodInfo method) =>
        activity?.GetCustomProperty(CallProperty) is MethodInfo started
        && started.MetadataToken == method.MetadataToken && started.Module == method.Module;
}
