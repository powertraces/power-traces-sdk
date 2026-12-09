using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry;
using OpenTelemetry.Logs;
using PowerTraces.Storage;

namespace PowerTraces.Exporters;

/// <summary>Makes sure each database gets one exporter per signal, however many times it was
/// added (<c>.AddExporter()</c>, <c>AddPowerTracesXxxExporter</c> inside <c>WithTracing</c>, or
/// both): the first one wins, the rest are skipped and reported, so nothing is written twice. Also
/// where a bad exporter setting turns into a reported problem instead of a startup failure.</summary>
internal sealed class PowerTracesExportRegistry
{
    private const string Part = "Exporter";
    private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public static void Register(IServiceCollection services)
    {
        services.TryAddSingleton<PowerTracesExportRegistry>();
        PowerTracesProblems.For(services);
    }

    public static BaseProcessor<Activity> TraceProcessor(IServiceProvider services, Func<IServiceProvider, IStorageWriter> writer, PowerTracesExporterOptions options) =>
        Claim(services, "traces", options) && TryWriter(services, writer, out var w)
            ? new BatchActivityExportProcessor(new PowerTracesTraceExporter(w!, options))
            : new NoOpProcessor<Activity>();

    public static BaseProcessor<LogRecord> LogProcessor(IServiceProvider services, Func<IServiceProvider, IStorageWriter> writer, PowerTracesExporterOptions options) =>
        Claim(services, "logs", options) && TryWriter(services, writer, out var w)
            ? new BatchLogRecordExportProcessor(new PowerTracesLogExporter(w!, options))
            : new NoOpProcessor<LogRecord>();

    /// <summary>True when this is the first exporter of <paramref name="signal"/> for the
    /// options' database, and the options are valid.</summary>
    private static bool Claim(IServiceProvider services, string signal, PowerTracesExporterOptions options)
    {
        var problems = PowerTracesProblems.For(services);
        try
        {
            options.Validate();
        }
        catch (InvalidOperationException ex)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Error, $"An exporter was skipped: {ex.Message}");
            return false;
        }

        // Whichever exporter wins, requests to the dashboard and the collector stay out of the
        // app's own telemetry.
        lock (options.ExcludePaths)
        {
            foreach (var pattern in services.GetServices<PowerTracesOwnEndpoint>().Select(e => e.PathPattern))
            {
                if (!options.ExcludePaths.Contains(pattern))
                {
                    options.ExcludePaths.Add(pattern);
                }
            }
        }

        var registry = services.GetService<PowerTracesExportRegistry>() ?? Fallback;
        var key = $"{signal}\n{options.ConnectionString}\n{options.Schema}";
        lock (registry._gate)
        {
            if (registry._claimed.Add(key))
            {
                ReportWriteFailures(options, problems);
                return true;
            }
        }

        problems.Report(Part, PowerTracesProblemSeverity.Warning,
            $"The same database (schema \"{options.Schema}\") was given a {signal} exporter more than once — e.g. both .AddExporter() and " +
            $"AddPowerTracesXxxExporter(...) inside With{(signal == "traces" ? "Tracing" : "Logging")}. Only the first is used, so nothing is " +
            "written twice; remove the other to silence this.");
        return false;
    }

    /// <summary>A database the exporter can't write to (down, wrong password) is listed with the
    /// setup problems, and cleared again by the next batch that's written. The app's own
    /// <see cref="PowerTracesExporterOptions.OnExportError"/> still runs.</summary>
    private static void ReportWriteFailures(PowerTracesExporterOptions options, PowerTracesProblems problems)
    {
        lock (options)
        {
            if (options.OnExportSucceeded is not null)
            {
                return;   // already hooked up by the other signal's exporter
            }

            var key = options.StoreName is { } name ? PowerTracesProblems.StoreKey(name) : $"export:{options.Schema}:{options.ConnectionString.GetHashCode()}";
            var what = options.StoreName is { } store ? $"Store \"{store}\"" : $"The exporter's database (schema \"{options.Schema}\")";
            var appCallback = options.OnExportError;
            options.OnExportError = ex =>
            {
                // A connection string the driver can't even read gets a plain explanation instead
                // of the driver's ("...does not conform to specification starting at index 0").
                var reason = PowerTracesConnectionStrings.SafeReason(ex, null, options.ConnectionString);
                problems.Report("Databases", PowerTracesProblemSeverity.Error, $"{what} can't be reached: {reason} (while the exporter was writing this app's telemetry to it)", key);
                appCallback?.Invoke(ex);
            };
            options.OnExportSucceeded = () => problems.Clear(key);
        }
    }

    private static bool TryWriter(IServiceProvider services, Func<IServiceProvider, IStorageWriter> create, out IStorageWriter? writer)
    {
        try
        {
            writer = create(services);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PowerTracesProblems.For(services).Report(Part, PowerTracesProblemSeverity.Error, $"An exporter was skipped: its database writer couldn't be created ({ex.Message}).");
            writer = null;
            return false;
        }
    }

    private static readonly PowerTracesExportRegistry Fallback = new();

    private sealed class NoOpProcessor<T> : BaseProcessor<T>;
}
