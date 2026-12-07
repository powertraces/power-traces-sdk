using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace PowerTraces;

/// <summary>A part of PowerTraces that serves endpoints (the dashboard, the collector). Each part's
/// <c>.AddXxx()</c> on <see cref="PowerTracesBuilder"/> registers one, and
/// <see cref="PowerTracesEndpointRouteBuilderExtensions.MapPowerTraces"/> maps them all.</summary>
public interface IPowerTracesEndpointMapper
{
    /// <summary>The part's name, e.g. "Dashboard".</summary>
    string Part { get; }

    IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints);
}

/// <summary>What <see cref="PowerTracesEndpointRouteBuilderExtensions.MapPowerTraces"/> returns.
/// Conventions added to it apply to every part's endpoints; each part's package adds a
/// <c>WithXxx(...)</c> for its own (<c>WithDashboard</c>, <c>WithCollector</c>).</summary>
public sealed class PowerTracesEndpoints : IEndpointConventionBuilder
{
    private readonly Dictionary<string, IEndpointConventionBuilder> _parts;
    private readonly PowerTracesProblems _problems;

    internal PowerTracesEndpoints(Dictionary<string, IEndpointConventionBuilder> parts, PowerTracesProblems problems)
    {
        _parts = parts;
        _problems = problems;
    }

    /// <summary>The names of the parts that were mapped.</summary>
    public IReadOnlyCollection<string> Parts => _parts.Keys;

    /// <summary>Runs <paramref name="configure"/> on <paramref name="part"/>'s endpoints. When that
    /// part wasn't added, nothing happens and the problem is reported, with
    /// <paramref name="howToAdd"/> as the fix.</summary>
    public PowerTracesEndpoints With(string part, string howToAdd, Action<IEndpointConventionBuilder> configure)
    {
        if (_parts.TryGetValue(part, out var endpoints))
        {
            configure(endpoints);
        }
        else
        {
            _problems.Report(part, PowerTracesProblemSeverity.Warning, $"With{part}(...) was called, but the {part.ToLowerInvariant()} wasn't added, so it does nothing. {howToAdd}");
        }

        return this;
    }

    public void Add(Action<EndpointBuilder> convention)
    {
        foreach (var part in _parts.Values)
        {
            part.Add(convention);
        }
    }

#if NET7_0_OR_GREATER
    public void Finally(Action<EndpointBuilder> finallyConvention)
    {
        foreach (var part in _parts.Values)
        {
            part.Finally(finallyConvention);
        }
    }
#endif
}

public static class PowerTracesEndpointRouteBuilderExtensions
{
    /// <summary>Maps every PowerTraces part added to <c>AddPowerTraces(...)</c>, with the settings
    /// given there: the dashboard (<c>.AddDashboard()</c>), the collector (<c>.AddCollector()</c>).
    /// Call it where you'd call any <c>Map...</c>: after <c>UseForwardedHeaders</c>,
    /// <c>UseAuthentication</c> and the like, so they apply. Add conventions to one part with
    /// <c>.WithDashboard(e =&gt; ...)</c> / <c>.WithCollector(e =&gt; ...)</c>, or to all of them on the
    /// returned object.</summary>
    /// <remarks>Calling it again returns what the first call mapped, so nothing is mapped twice.
    /// With no part added, nothing is mapped and the problem is reported (log and dashboard);
    /// the app keeps running.</remarks>
    public static PowerTracesEndpoints MapPowerTraces(this IEndpointRouteBuilder endpoints)
    {
        lock (Mapped)
        {
            if (Mapped.TryGetValue(endpoints, out var existing))
            {
                return existing;
            }

            var problems = PowerTracesProblems.For(endpoints.ServiceProvider);
            var mappers = endpoints.ServiceProvider.GetServices<IPowerTracesEndpointMapper>().ToList();
            if (mappers.Count == 0)
            {
                problems.Report("Endpoints", PowerTracesProblemSeverity.Warning,
                    "MapPowerTraces() has nothing to map. Add .AddDashboard() (package PowerTraces.Dashboard) " +
                    "or .AddCollector() (package PowerTraces.Collector) to services.AddPowerTraces(...).");
            }

            var parts = new Dictionary<string, IEndpointConventionBuilder>(StringComparer.Ordinal);
            foreach (var mapper in mappers)
            {
                if (!parts.ContainsKey(mapper.Part))
                {
                    parts[mapper.Part] = mapper.Map(endpoints);
                }
            }

            var mapped = new PowerTracesEndpoints(parts, problems);
            Mapped.Add(endpoints, mapped);
            return mapped;
        }
    }

    // Per app (or route group): what MapPowerTraces mapped there, so a second call doesn't map again.
    private static readonly ConditionalWeakTable<IEndpointRouteBuilder, PowerTracesEndpoints> Mapped = new();
}
