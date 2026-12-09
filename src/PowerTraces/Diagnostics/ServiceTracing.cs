using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PowerTraces.Diagnostics;

/// <summary>What <c>AddServiceTracing</c> and <c>AddAssemblyTracing</c> set up, one per service
/// collection: the services and assemblies from every call (they add up), the settings from the
/// last, and which registrations were wrapped.</summary>
internal sealed class ServiceTracingState(IServiceCollection services, PowerTracesProblems problems)
{
    public const string ActivitySourceName = "PowerTraces.Services";

    public static readonly ActivitySource Source = new(ActivitySourceName);

    private const string Part = "ServiceTracing";

    private readonly List<Regex> _exclude = [];
    private readonly HashSet<string> _excludePatterns = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<ServiceDescriptor> _wrapped = [];

    /// <summary>Each wrapped registration's original and the keyed copy made of it, so
    /// <see cref="UseExternalInterception"/> can put them back.</summary>
    private readonly Dictionary<ServiceDescriptor, (ServiceDescriptor Original, ServiceDescriptor Keyed)> _originals = [];
    private readonly HashSet<Type> _reportedOpenGenerics = [];

    /// <summary>Interfaces from <c>AddServiceTracing&lt;IService&gt;()</c>.</summary>
    private readonly HashSet<Type> _services = [];

    /// <summary>Classes from <c>AddServiceTracing&lt;Service&gt;()</c>, traced through the
    /// interfaces they're registered as.</summary>
    private readonly HashSet<Type> _implementations = [];

    /// <summary>Assemblies from <c>AddAssemblyTracing&lt;T&gt;()</c>.</summary>
    private readonly HashSet<Assembly> _assemblies = [];

    /// <summary>Which of <see cref="_services"/> and <see cref="_implementations"/> have had a
    /// registration wrapped.</summary>
    private readonly HashSet<Type> _found = [];

    /// <summary>Set by an integration that intercepts calls itself (PowerTraces.Abp): nothing is
    /// wrapped here, and the integration asks <see cref="TracedBy(Type, Type?, bool)"/> what to trace.</summary>
    public bool External { get; private set; }

    /// <summary>Whether the first <c>AddServiceTracing</c>/<c>AddAssemblyTracing</c> has
    /// registered the startup check and the <c>ActivitySource</c>.</summary>
    public bool SetUp { get; set; }

    /// <summary>The settings every call shares and changes, from code only: configuration is read
    /// at startup (<see cref="Reload"/>).</summary>
    public PowerTracesServiceTracingOptions Options { get; } = new();

    /// <summary>Each call's <c>configure</c>, in order, replayed over the configuration's settings
    /// at startup.</summary>
    public List<Action<PowerTracesServiceTracingOptions>> Configures { get; } = [];

    /// <summary><see cref="Options"/>, checked: read by every proxy at each call.</summary>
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

    public void AddService(Type service, PowerTracesServiceTracingOptions options)
    {
        if (service.IsGenericTypeDefinition)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning,
                $"AddServiceTracing<{Name(service)}>(): an open generic can't be traced. Name a closed type, such as IRepository<Order>.");
        }
        else if (service.IsInterface)
        {
            _services.Add(service);
        }
        else
        {
            _implementations.Add(service);
        }

        Apply(options);
    }

    public void AddAssembly(Assembly assembly, PowerTracesServiceTracingOptions options)
    {
        _assemblies.Add(assembly);
        Apply(options);
    }

    private void Apply(PowerTracesServiceTracingOptions options)
    {
        // Patterns known now also decide which interfaces of an assembly are wrapped; ones only in
        // configuration are applied at each call (see Reload).
        foreach (var pattern in options.Exclude.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (_excludePatterns.Add(pattern.Trim()))
            {
                _exclude.Add(Pattern(pattern));
            }
        }

        Settings = Check(options);
        Wrap();
    }

    /// <summary>The settings again, now that configuration can be read: the
    /// <c>ServiceTracing</c> section, then <c>services.Configure</c>, then every call's
    /// <c>configure</c> in order.</summary>
    public void Reload(IServiceProvider services, IConfigurationSection? section)
    {
        var options = PowerTracesSettings.Build<PowerTracesServiceTracingOptions>(
            services, section, Microsoft.Extensions.Options.Options.DefaultName,
            o => { foreach (var configure in Configures) { configure(o); } });
        Settings = Check(options);
    }

    private ServiceTracingSettings Check(PowerTracesServiceTracingOptions options)
    {
        if (options.MaxArgumentLength < 1)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning, $"MaxArgumentLength must be at least 1 (found {options.MaxArgumentLength}); using the default, 1024.");
            options.MaxArgumentLength = 1024;
        }

        var exclude = new List<Regex>();
        foreach (var pattern in options.Exclude.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                exclude.Add(Pattern(pattern));
            }
            catch (ArgumentException ex)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Warning, $"Exclude: '{pattern}' can't be used and is ignored ({ex.Message}).");
            }
        }

        return new ServiceTracingSettings(
            options.RecordArguments,
            new HashSet<string>(
                (options.UseDefaultHiddenArguments ? PowerTracesServiceTracingOptions.DefaultHiddenArguments : [])
                    .Concat(options.HiddenArguments)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(ServiceTracingSettings.NormalizeName),
                StringComparer.Ordinal),
            options.MaxArgumentLength,
            exclude.ToArray());
    }

    /// <summary>Hands tracing to an integration that intercepts calls itself, putting back any
    /// registration wrapped so far.</summary>
    public void UseExternalInterception()
    {
        External = true;
        foreach (var (replacement, (original, keyed)) in _originals)
        {
            var index = services.IndexOf(replacement);
            if (index >= 0)
            {
                services[index] = original;
            }

            services.Remove(keyed);
        }

        _originals.Clear();
        _wrapped.Clear();
        _found.Clear();
    }

    /// <summary>Notes that a registration for <paramref name="reason"/> (from
    /// <see cref="TracedBy(Type, Type?, bool)"/>) is traced.</summary>
    public void MarkFound(Type reason)
    {
        lock (_found)
        {
            _found.Add(reason);
        }
    }

    /// <summary>Wraps every registration of a traced interface that isn't wrapped yet.</summary>
    private void Wrap()
    {
        if (External)
        {
            return;
        }

        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (_wrapped.Contains(descriptor) || descriptor.IsKeyedService || TracedBy(descriptor) is not { } reason)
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

            // The original registration moves under a key of its own, so the container still
            // creates, shares and disposes the real service exactly as before; the interface then
            // resolves to a proxy around it.
            var key = new object();
            var serviceType = descriptor.ServiceType;
            var keyed = Keyed(descriptor, key);
            services.Add(keyed);
            var replacement = new ServiceDescriptor(
                serviceType,
                provider => ServiceTracingProxy.Create(serviceType, provider.GetRequiredKeyedService(serviceType, key), this),
                descriptor.Lifetime);
            services[i] = replacement;
            _wrapped.Add(replacement);
            _originals[replacement] = (descriptor, keyed);
            _found.Add(reason);
        }
    }

    /// <summary>Traced interfaces registered after the last call, which therefore aren't traced.</summary>
    public List<Type> Missed() => External ? [] :
        services
            .Where(d => !d.IsKeyedService && !_wrapped.Contains(d) && !d.ServiceType.IsGenericTypeDefinition && TracedBy(d) is not null)
            .Select(d => d.ServiceType)
            .Distinct()
            .ToList();

    /// <summary>Services and classes given to <c>AddServiceTracing&lt;T&gt;()</c> that nothing was
    /// wrapped for.</summary>
    public List<Type> NotFound()
    {
        var pending = External ? [] : services
            .Where(d => !d.IsKeyedService && !_wrapped.Contains(d))
            .Select(TracedBy)
            .ToList();
        return _services.Concat(_implementations).Where(t => !_found.Contains(t) && !pending.Contains(t)).ToList();
    }

    /// <summary>Why <paramref name="descriptor"/> is traced: the interface or class it was named
    /// by, or the assembly's marker (<see cref="Assembly"/>); <see langword="null"/> when it isn't.</summary>
    private Type? TracedBy(ServiceDescriptor descriptor) =>
        TracedBy(descriptor.ServiceType, descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType(), classes: false);

    /// <summary>Why a registration of <paramref name="type"/>, made with
    /// <paramref name="implementation"/>, is traced: the interface or class it was named by, or
    /// <see cref="Assembly"/> for a whole assembly; <see langword="null"/> when it isn't.
    /// <paramref name="classes"/>: whether a class registered as itself can be traced.</summary>
    public Type? TracedBy(Type type, Type? implementation, bool classes)
    {
        if (!type.IsInterface && !classes)
        {
            return null;
        }

        if (_services.Contains(type))
        {
            return type;
        }

        if (implementation is not null && _implementations.Contains(implementation))
        {
            return implementation;
        }

        // A whole assembly: the interface is declared in it, or the class registered for it is.
        if (_assemblies.Count > 0
            && (_assemblies.Contains(type.Assembly) || (implementation is not null && _assemblies.Contains(implementation.Assembly)))
            && !_exclude.Any(p => p.IsMatch(Name(type))))
        {
            return typeof(Assembly);
        }

        return null;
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

        return type.IsGenericType && !type.IsGenericTypeDefinition
            ? $"{name}<{string.Join(", ", type.GetGenericArguments().Select(a => Name(a, full: false)))}>"
            : name;
    }

    /// <summary>An <c>Exclude</c> pattern as a regex: <c>*</c> matches anything.</summary>
    public static Regex Pattern(string pattern) =>
        new("^" + Regex.Escape(pattern.Trim()).Replace(@"\*", ".*") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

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

/// <summary>Reads the settings from configuration, then reports, at startup, traced interfaces that were registered after
/// <c>AddServiceTracing</c>/<c>AddAssemblyTracing</c> and so aren't traced, and services given to
/// <c>AddServiceTracing&lt;T&gt;()</c> that were never registered through an interface.</summary>
internal sealed class ServiceTracingCheck(ServiceTracingState state, PowerTracesProblems problems, PowerTracesSettings settings, IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        state.Reload(services, settings.GetSection(services)?.GetSection("ServiceTracing"));
        var missed = state.Missed();
        var notFound = state.NotFound();
        if (notFound.Count > 0)
        {
            problems.Report("ServiceTracing", PowerTracesProblemSeverity.Warning,
                $"AddServiceTracing<T>(): {string.Join(", ", notFound.Select(t => ServiceTracingState.Name(t)))} " +
                (state.External
                    ? $"{(notFound.Count == 1 ? "isn't" : "aren't")} registered by ABP's conventions (ITransientDependency, an application service, ...), so nothing is traced for it."
                    : $"{(notFound.Count == 1 ? "isn't" : "aren't")} registered as an interface's service (with AddScoped<IService, Service>() or similar), " +
                      "so nothing is traced for it. A class registered as itself, or through a factory, can't be traced."));
        }

        if (missed.Count > 0)
        {
            problems.Report("ServiceTracing", PowerTracesProblemSeverity.Warning,
                $"{string.Join(", ", missed.Take(5).Select(t => ServiceTracingState.Name(t)))}{(missed.Count > 5 ? $" and {missed.Count - 5} more" : "")} " +
                $"{(missed.Count == 1 ? "was" : "were")} registered after AddServiceTracing()/AddAssemblyTracing(), so {(missed.Count == 1 ? "it isn't" : "they aren't")} traced. " +
                "Call them after registering your services.");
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

        var parent = Activity.Current;
        var activity = StartCall(_state.Settings, _interface, targetMethod, args);
        if (activity is null)
        {
            return Call(targetMethod, args);
        }

        object? result;
        try
        {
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

    /// <summary>Starts the span for a call to <paramref name="method"/> on a service known as
    /// <paramref name="type"/> (its interface, or its class): <c>{Type}.{Method}</c>, current until
    /// the caller puts its own back. <see langword="null"/> when the call isn't traced: a property
    /// accessor, <c>Dispose</c>, excluded, or not sampled.</summary>
    internal static Activity? StartCall(ServiceTracingSettings settings, Type type, MethodInfo method, object?[]? args)
    {
        // Property accessors, events and disposal pass straight through, untraced.
        if (method.IsSpecialName || method.Name is nameof(IDisposable.Dispose) or nameof(IAsyncDisposable.DisposeAsync)
            && method.GetParameters().Length == 0)
        {
            return null;
        }

        var methodName = $"{ServiceTracingState.Name(type)}.{method.Name}";
        if (settings.Exclude.Length > 0 && settings.Exclude.Any(p => p.IsMatch(methodName) || p.IsMatch(ServiceTracingState.Name(type))))
        {
            return null;
        }

        var activity = ServiceTracingState.Source.StartActivity($"{ServiceTracingState.Name(type, full: false)}.{method.Name}", ActivityKind.Internal);
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("code.function.name", methodName);
            if (settings.RecordArguments && args is not null)
            {
                RecordArguments(activity, method.GetParameters(), args, settings);
            }
        }

        return activity;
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

    /// <summary>Marks the span by how <paramref name="task"/> ended, and ends it.</summary>
    internal static void Finish(Activity activity, Task task)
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

    /// <summary>Marks the span as failed with <paramref name="exception"/>, and records it.</summary>
    internal static void Fail(Activity activity, Exception exception)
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
