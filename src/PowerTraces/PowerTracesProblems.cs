using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PowerTraces;

public enum PowerTracesProblemSeverity
{
    /// <summary>Something was skipped or adjusted (a duplicate exporter, an invalid pattern);
    /// everything else works.</summary>
    Warning,

    /// <summary>A part, or a store, is turned off until the setting is fixed.</summary>
    Error,
}

/// <summary>A setup problem PowerTraces found and worked around instead of stopping the app.</summary>
/// <param name="Part">Which part: "Databases", "Exporter", "Dashboard", "Collector".</param>
/// <param name="Severity">Whether something is turned off (Error) or only skipped (Warning).</param>
/// <param name="Message">What's wrong and how to fix it. Never contains secrets or connection strings.</param>
/// <param name="At">When it was found.</param>
public sealed record PowerTracesProblem(string Part, PowerTracesProblemSeverity Severity, string Message, DateTimeOffset At)
{
    /// <summary>Set for problems that can go away by themselves (a store that can't be reached):
    /// reporting the same key again updates the entry, and <see cref="PowerTracesProblems.Clear"/>
    /// removes it once things work again.</summary>
    public string? Key { get; init; }
}

/// <summary>Setup problems found while the app starts and runs. A PowerTraces setting that's wrong
/// never stops the app: the part it affects is turned off (or the bad entry skipped), the
/// problem is logged, and it's listed here, which the dashboard shows to signed-in users. A
/// broken security setting always fails closed: the part it protects refuses requests rather than
/// opening up.</summary>
public sealed class PowerTracesProblems
{
    private readonly object _gate = new();
    private readonly List<PowerTracesProblem> _problems = [];
    private readonly List<PowerTracesProblem> _unlogged = [];
    private ILogger? _logger;

    /// <summary>Every problem found so far, oldest first.</summary>
    public IReadOnlyList<PowerTracesProblem> All
    {
        get
        {
            lock (_gate)
            {
                return _problems.ToArray();
            }
        }
    }

    /// <summary>Records a problem (once: the same part and message again is ignored) and logs it.
    /// With <paramref name="key"/>, it replaces an earlier problem with that key, and
    /// <see cref="Clear"/> removes it when the cause goes away.</summary>
    public void Report(string part, PowerTracesProblemSeverity severity, string message, string? key = null)
    {
        PowerTracesProblem problem;
        ILogger? logger;
        lock (_gate)
        {
            if (_problems.Any(p => p.Part == part && p.Message == message))
            {
                return;
            }

            if (key is not null)
            {
                _problems.RemoveAll(p => p.Key == key);
            }

            problem = new PowerTracesProblem(part, severity, message, DateTimeOffset.UtcNow) { Key = key };
            _problems.Add(problem);
            logger = _logger;
            if (logger is null)
            {
                // Found while the app is being built, before logging is up: logged at startup.
                _unlogged.Add(problem);
            }
        }

        if (logger is not null)
        {
            Log(logger, problem);
        }
    }

    /// <summary>Removes the problem reported with <paramref name="key"/>, if any: its cause is
    /// gone (e.g. the store can be reached again). Logged once when it does.</summary>
    public void Clear(string key)
    {
        PowerTracesProblem? removed;
        ILogger? logger;
        lock (_gate)
        {
            removed = _problems.FirstOrDefault(p => p.Key == key);
            if (removed is null)
            {
                return;
            }

            _problems.Remove(removed);
            logger = _logger;
        }

        logger?.LogInformation("PowerTraces {Part}: resolved — {Message}", removed.Part, removed.Message);
    }

    /// <summary>The key for "this store can't be reached" problems, shared by the dashboard, the
    /// collector and the exporter, so a store has one entry whoever noticed.</summary>
    public static string StoreKey(string store) => "store:" + store;

    internal void AttachLogger(ILogger logger)
    {
        PowerTracesProblem[] pending;
        lock (_gate)
        {
            _logger = logger;
            pending = _unlogged.ToArray();
            _unlogged.Clear();
        }

        foreach (var problem in pending)
        {
            Log(logger, problem);
        }
    }

    private static void Log(ILogger logger, PowerTracesProblem problem)
    {
        if (problem.Severity == PowerTracesProblemSeverity.Error)
        {
            logger.LogError("PowerTraces {Part}: {Message}", problem.Part, problem.Message);
        }
        else
        {
            logger.LogWarning("PowerTraces {Part}: {Message}", problem.Part, problem.Message);
        }
    }

    /// <summary>The app's problem list, registering it (and the startup logging) the first time.
    /// For use while services are being registered.</summary>
    public static PowerTracesProblems For(IServiceCollection services)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(PowerTracesProblems))?.ImplementationInstance is PowerTracesProblems existing)
        {
            return existing;
        }

        var problems = new PowerTracesProblems();
        services.AddSingleton(problems);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PowerTracesProblemsLogger>());
        return problems;
    }

    /// <summary>The app's problem list, from built services. An app that never registered one gets
    /// a list of its own, so reporting always works.</summary>
    public static PowerTracesProblems For(IServiceProvider services) =>
        services.GetService<PowerTracesProblems>() ?? Unregistered;

    private static readonly PowerTracesProblems Unregistered = new();
}

/// <summary>Logs the problems found before logging was available, once the app starts, and every
/// later one as it's found.</summary>
internal sealed class PowerTracesProblemsLogger(PowerTracesProblems problems, ILoggerFactory loggers) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        problems.AttachLogger(loggers.CreateLogger("PowerTraces"));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
