using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PowerTraces.Diagnostics;

/// <summary>What <c>AddServiceTracing</c> set up, one per service collection: the patterns from
/// every call (they add up), the settings from the last, and which registrations were wrapped.</summary>
internal sealed class ServiceTracingState(IServiceCollection services, PowerTracesProblems problems)
{
    public const string ActivitySourceName = "PowerTraces.Services";

    public static readonly ActivitySource Source = new(ActivitySourceName);

    private const string Part = "ServiceTracing";

    private readonly List<Regex> _include = [];
    private readonly List<Regex> _exclude = [];
    private readonly HashSet<string> _patterns = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<ServiceDescriptor> _wrapped = [];
    private readonly HashSet<Type> _reportedOpenGenerics = [];

    /// <summary>Read by every proxy at each call, so the last <c>AddServiceTracing</c> wins.</summary>
    public volatile ServiceTracingSettings Settings = ServiceTracingSettings.Default;

    public static ServiceTracingState GetOrAdd(IServiceCollection services, PowerTracesProblems problems)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(ServiceTracingState))?.ImplementationInstance is ServiceTracingState existing)
        {
            return existing;
        }

        var state = new ServiceTracingState(services, problems);
        services.AddSingleton(state);
        return state;
    }

    public void Add(PowerTracesServiceTracingOptions options)
    {
        AddPatterns(options.Include, _include, "Include");
        AddPatterns(options.Exclude, _exclude, "Exclude");
        if (options.MaxArgumentLength < 1)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning, $"MaxArgumentLength must be at least 1 (found {options.MaxArgumentLength}); using the default, 1024.");
            options.MaxArgumentLength = 1024;
        }

        Settings = new ServiceTracingSettings(
            options.RecordArguments,
            new HashSet<string>(
                (options.UseDefaultHiddenArguments ? PowerTracesServiceTracingOptions.DefaultHiddenArguments : [])
                    .Concat(options.HiddenArguments)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(ServiceTracingSettings.NormalizeName),
                StringComparer.Ordinal),
            options.MaxArgumentLength,
            _exclude.ToArray());

        if (_include.Count == 0)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning,
                "Nothing is included, so no service is traced. Use AddServiceTracing<T>() (T's assembly), or add patterns to Include, such as \"MyApp.Orders.*\".");
        }

        Wrap();
    }

    /// <summary>Wraps every registration of an included interface that isn't wrapped yet.</summary>
    public void Wrap()
    {
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (_wrapped.Contains(descriptor) || !Traces(descriptor.ServiceType))
            {
                continue;
            }

            if (descriptor.ServiceType.IsGenericTypeDefinition)
            {
                if (_reportedOpenGenerics.Add(descriptor.ServiceType))
                {
                    problems.Report(Part, PowerTracesProblemSeverity.Warning,
                        $"{Name(descriptor.ServiceType)} is registered as an open generic, which can't be wrapped, so its calls aren't traced. " +
                        "Register the closed types you use (e.g. IRepository<Order>) to trace them.");
                }

                continue;
            }

            if (descriptor.IsKeyedService)
            {
                continue;
            }

            // The original registration moves under a key of its own, so the container still
            // creates, shares and disposes the real service exactly as before; the interface then
            // resolves to a proxy around it.
            var key = new object();
            var serviceType = descriptor.ServiceType;
            services.Add(Keyed(descriptor, key));
            var replacement = new ServiceDescriptor(
                serviceType,
                provider => ServiceTracingProxy.Create(serviceType, provider.GetRequiredKeyedService(serviceType, key), this),
                descriptor.Lifetime);
            services[i] = replacement;
            _wrapped.Add(replacement);
        }
    }

    /// <summary>Included interfaces registered after the last <c>AddServiceTracing</c>, which
    /// therefore aren't traced.</summary>
    public List<Type> Missed() =>
        services
            .Where(d => !d.IsKeyedService && !_wrapped.Contains(d) && !d.ServiceType.IsGenericTypeDefinition && Traces(d.ServiceType))
            .Select(d => d.ServiceType)
            .Distinct()
            .ToList();

    private bool Traces(Type type) =>
        _include.Count > 0 && type.IsInterface && type != typeof(ServiceTracingState)
        && (Matches(_include, type) && !Matches(_exclude, type));

    private static bool Matches(IEnumerable<Regex> patterns, Type type)
    {
        var fullName = Name(type);
        var assembly = type.Assembly.GetName().Name ?? "";
        return patterns.Any(p => p.IsMatch(fullName) || p.IsMatch(assembly));
    }

    /// <summary>The interface's name without generic arity noise: <c>MyApp.IRepository&lt;Order&gt;</c>.</summary>
    public static string Name(Type type, bool full = true)
    {
        var name = full ? $"{type.Namespace}.{type.Name}".TrimStart('.') : type.Name;
        var tick = name.IndexOf('`');
        if (tick >= 0)
        {
            name = name.Substring(0, tick);
        }

        return type.IsGenericType
            ? $"{name}<{string.Join(", ", type.GetGenericArguments().Select(a => Name(a, full: false)))}>"
            : name;
    }

    /// <summary>A pattern as a regex: <c>*</c> matches anything, and a trailing <c>.*</c> may
    /// also match nothing, so <c>MyApp.Orders.*</c> matches the assembly <c>MyApp.Orders</c>.</summary>
    public static Regex Pattern(string pattern)
    {
        var trimmed = pattern.Trim();
        var tail = trimmed.EndsWith(".*", StringComparison.Ordinal) ? @"(\..*)?" : "";
        var body = tail.Length > 0 ? trimmed.Substring(0, trimmed.Length - 2) : trimmed;
        return new Regex("^" + Regex.Escape(body).Replace(@"\*", ".*") + tail + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    private void AddPatterns(IEnumerable<string> patterns, List<Regex> target, string setting)
    {
        foreach (var pattern in patterns.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (_patterns.Add(setting + "\n" + pattern.Trim()))
            {
                target.Add(Pattern(pattern));
            }
        }
    }

    private static ServiceDescriptor Keyed(ServiceDescriptor descriptor, object key)
    {
        if (descriptor.ImplementationInstance is { } instance)
        {
            return new ServiceDescriptor(descriptor.ServiceType, key, instance);
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return new ServiceDescriptor(descriptor.ServiceType, key, (provider, _) => factory(provider), descriptor.Lifetime);
        }

        return new ServiceDescriptor(descriptor.ServiceType, key, descriptor.ImplementationType!, descriptor.Lifetime);
    }
}

/// <summary>Reports, at startup, included interfaces that were registered after
/// <c>AddServiceTracing</c> and so aren't traced.</summary>
internal sealed class ServiceTracingCheck(ServiceTracingState state, PowerTracesProblems problems) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var missed = state.Missed();
        if (missed.Count > 0)
        {
            problems.Report("ServiceTracing", PowerTracesProblemSeverity.Warning,
                $"{string.Join(", ", missed.Take(5).Select(t => ServiceTracingState.Name(t)))}{(missed.Count > 5 ? $" and {missed.Count - 5} more" : "")} " +
                $"{(missed.Count == 1 ? "was" : "were")} registered after AddServiceTracing(), so {(missed.Count == 1 ? "it isn't" : "they aren't")} traced. " +
                "Call AddServiceTracing() after registering your services.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The settings every proxy reads at each call.</summary>
internal sealed record ServiceTracingSettings(bool RecordArguments, HashSet<string> HiddenArguments, int MaxArgumentLength, Regex[] Exclude)
{
    public static readonly ServiceTracingSettings Default = new(false, new HashSet<string>(StringComparer.Ordinal), 1024, []);

    public static string NormalizeName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is not ('_' or '-'))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }
}

/// <summary>Stands in for a service: every call through its interface runs in a span named
/// <c>{Interface}.{Method}</c>, which ends when the call does — for a <c>Task</c> or
/// <c>ValueTask</c>, when it completes. A failure marks the span and records the exception
/// (<c>Activity.AddException</c>, so <c>AddSourceSnapshots()</c> adds the code).</summary>
internal class ServiceTracingProxy : DispatchProxy
{
    private const string Mask = "***";

    private static readonly ConcurrentDictionary<Type, Func<object>> Factories = new();
    private static readonly ConcurrentDictionary<Type, Func<Task, object>?> Rewrappers = new();
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 16 };

    private object _target = null!;
    private Type _interface = null!;
    private ServiceTracingState _state = null!;

    internal static object Create(Type serviceType, object target, ServiceTracingState state)
    {
        var factory = Factories.GetOrAdd(serviceType, type =>
        {
            var create = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), 2, Type.EmptyTypes)!
                .MakeGenericMethod(type, typeof(ServiceTracingProxy));
            return () => create.Invoke(null, null)!;
        });

        var proxy = (ServiceTracingProxy)factory();
        proxy._target = target;
        proxy._interface = serviceType;
        proxy._state = state;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        // Property accessors, events and disposal pass straight through, untraced.
        if (targetMethod.IsSpecialName || targetMethod.Name is nameof(IDisposable.Dispose) or nameof(IAsyncDisposable.DisposeAsync)
            && targetMethod.GetParameters().Length == 0)
        {
            return Call(targetMethod, args);
        }

        var settings = _state.Settings;
        var interfaceName = ServiceTracingState.Name(_interface);
        var methodName = $"{interfaceName}.{targetMethod.Name}";
        if (settings.Exclude.Any(p => p.IsMatch(methodName)))
        {
            return Call(targetMethod, args);
        }

        var parent = Activity.Current;
        var activity = ServiceTracingState.Source.StartActivity($"{ServiceTracingState.Name(_interface, full: false)}.{targetMethod.Name}", ActivityKind.Internal);
        if (activity is null)
        {
            return Call(targetMethod, args);
        }

        object? result;
        try
        {
            if (activity.IsAllDataRequested)
            {
                activity.SetTag("code.function.name", methodName);
                if (settings.RecordArguments && args is not null)
                {
                    RecordArguments(activity, targetMethod.GetParameters(), args, settings);
                }
            }

            result = Call(targetMethod, args);
        }
        catch (Exception ex)
        {
            Fail(activity, ex);
            activity.Dispose();
            Activity.Current = parent;
            throw;
        }

        // The span stays current inside the call (its awaits included), not for the caller.
        Activity.Current = parent;

        switch (result)
        {
            case Task task:
                task.ContinueWith(static (t, state) => Finish((Activity)state!, t), activity, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return result;

            case not null when ValueTaskAsTask(result) is { } asTask:
                asTask.Task.ContinueWith(static (t, state) => Finish((Activity)state!, t), activity, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return asTask.Rewrap(asTask.Task);

            default:
                activity.Dispose();
                return result;
        }
    }

    private object? Call(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(_target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static void Finish(Activity activity, Task task)
    {
        if (task.IsFaulted && task.Exception is { } aggregate)
        {
            Fail(activity, aggregate.InnerExceptions.Count == 1 ? aggregate.InnerExceptions[0] : aggregate);
        }
        else if (task.IsCanceled)
        {
            activity.SetTag("error.type", typeof(OperationCanceledException).FullName);
            activity.SetStatus(ActivityStatusCode.Error, "Canceled");
        }

        activity.Dispose();
    }

    private static void Fail(Activity activity, Exception exception)
    {
        activity.SetTag("error.type", exception.GetType().FullName);
        activity.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity.AddException(exception);
    }

    /// <summary>A <c>ValueTask</c> as a <c>Task</c> to watch, and how to give the caller an
    /// equivalent <c>ValueTask</c> back (a <c>ValueTask</c> can only be awaited once).</summary>
    private static (Task Task, Func<Task, object> Rewrap)? ValueTaskAsTask(object result)
    {
        if (result is ValueTask valueTask)
        {
            return (valueTask.AsTask(), static t => new ValueTask(t));
        }

        var type = result.GetType();
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(ValueTask<>))
        {
            return null;
        }

        var rewrap = Rewrappers.GetOrAdd(type, static valueTaskType =>
        {
            var taskType = typeof(Task<>).MakeGenericType(valueTaskType.GetGenericArguments()[0]);
            var constructor = valueTaskType.GetConstructor([taskType])!;
            return t => constructor.Invoke([t]);
        })!;
        var task = (Task)type.GetMethod(nameof(ValueTask<int>.AsTask))!.Invoke(result, null)!;
        return (task, rewrap);
    }

    private static void RecordArguments(Activity activity, ParameterInfo[] parameters, object?[] args, ServiceTracingSettings settings)
    {
        for (var i = 0; i < parameters.Length && i < args.Length; i++)
        {
            var name = parameters[i].Name ?? $"arg{i}";
            var value = args[i];
            if (value is CancellationToken or Delegate or Stream or IServiceProvider || parameters[i].IsOut)
            {
                continue;
            }

            activity.SetTag($"code.argument.{name}", settings.HiddenArguments.Contains(ServiceTracingSettings.NormalizeName(name))
                ? Mask
                : Describe(value, settings));
        }
    }

    private static object? Describe(object? value, ServiceTracingSettings settings)
    {
        switch (value)
        {
            case null:
                return null;
            case string s:
                return Cut(s, settings.MaxArgumentLength);
            case bool or int or long or double or float or decimal or short or byte or uint or ulong or ushort or sbyte or char:
                return value;
            case Enum or Guid or DateTime or DateTimeOffset or TimeSpan or Uri:
                return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        try
        {
            var node = JsonSerializer.SerializeToNode(value, value.GetType(), Json);
            Hide(node, settings.HiddenArguments);
            return Cut(node?.ToJsonString() ?? "null", settings.MaxArgumentLength);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException or ArgumentException)
        {
            return value.GetType().FullName;
        }
    }

    private static void Hide(JsonNode? node, HashSet<string> hidden)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    if (hidden.Contains(ServiceTracingSettings.NormalizeName(name)))
                    {
                        obj[name] = Mask;
                    }
                    else
                    {
                        Hide(obj[name], hidden);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Hide(item, hidden);
                }

                break;
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "…";
}
