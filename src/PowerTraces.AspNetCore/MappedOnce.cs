using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace PowerTraces;

/// <summary>Remembers what a part mapped on an app (or route group), so mapping it again — e.g.
/// <c>MapPowerTracesCollector()</c> and <c>MapPowerTraces()</c> both — returns the first mapping
/// instead of adding the same routes twice, which ASP.NET would answer with 500
/// (AmbiguousMatchException) on every request. Used by the dashboard and the collector.</summary>
public static class PowerTracesMappedOnce
{
    private static readonly ConditionalWeakTable<IEndpointRouteBuilder, Dictionary<string, IEndpointConventionBuilder>> Mapped = new();

    /// <summary>The endpoints mapped under <paramref name="key"/> on <paramref name="endpoints"/>,
    /// mapping them with <paramref name="map"/> the first time.</summary>
    public static IEndpointConventionBuilder GetOrMap(IEndpointRouteBuilder endpoints, string key, Func<IEndpointConventionBuilder> map)
    {
        var parts = Mapped.GetValue(endpoints, _ => new Dictionary<string, IEndpointConventionBuilder>(StringComparer.Ordinal));
        lock (parts)
        {
            if (!parts.TryGetValue(key, out var builder))
            {
                builder = map();
                parts[key] = builder;
            }

            return builder;
        }
    }
}

/// <summary>What a part turned off in its settings (<c>Enabled: false</c>) returns from its
/// <c>Map...</c>: no endpoints, so conventions added to it do nothing.</summary>
public sealed class PowerTracesNothingMapped : IEndpointConventionBuilder
{
    public void Add(Action<EndpointBuilder> convention)
    {
    }

#if NET7_0_OR_GREATER
    public void Finally(Action<EndpointBuilder> finallyConvention)
    {
    }
#endif
}
