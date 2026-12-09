using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using PowerTraces.Dashboard;
using PowerTraces.Exporters;
using PowerTraces.Storage;

namespace PowerTraces;

public static class PowerTracesBuilderExporterExtensions
{
    private const string Part = "Exporter";

    /// <summary>Writes this app's own traces and logs to the databases added (all of them, or those
    /// named in <see cref="PowerTracesExporterOptions.Databases"/>), with settings from the
    /// <c>Exporter</c> section, then <c>services.Configure&lt;PowerTracesExporterOptions&gt;</c>, then
    /// <paramref name="configure"/>. No <c>AddPowerTracesXxxExporter</c> inside
    /// <c>WithTracing</c>/<c>WithLogging</c> is needed: it joins the app's OpenTelemetry setup by
    /// itself (keep using <c>AddOpenTelemetry()</c> for the instrumentation you want, such as
    /// <c>AddAspNetCoreInstrumentation()</c>). Requests to the dashboard and the collector are left
    /// out.</summary>
    /// <remarks>Calling it again replaces <paramref name="configure"/>; it never adds a second
    /// exporter. A database that already has an exporter (e.g. <c>AddPowerTracesXxxExporter</c> in
    /// <c>WithTracing</c>) isn't given another one. Settings are read when the app's tracing starts;
    /// one that's wrong is skipped and reported (log and dashboard), never thrown.</remarks>
    public static PowerTracesBuilder AddExporter(this PowerTracesBuilder builder, Action<PowerTracesExporterOptions>? configure = null)
    {
        var firstCall = !builder.Services.Any(d => d.ServiceType == typeof(ExporterSetup));
        builder.Services.AddSingleton(new ExporterSetup(configure));
        if (!firstCall)
        {
            return builder;
        }

        PowerTracesExportRegistry.Register(builder.Services);

        // Makes sure a tracer and a logger provider exist even if the app only set up one of them.
        builder.Services.AddOpenTelemetry().WithTracing(_ => { }).WithLogging(_ => { });
        builder.Services.AddSingleton(sp => new ExporterTargets(Targets(sp)));

        builder.Services.ConfigureOpenTelemetryTracerProvider((sp, tracing) =>
        {
            foreach (var (writer, options) in sp.GetRequiredService<ExporterTargets>().List)
            {
                tracing.AddProcessor(PowerTracesExportRegistry.TraceProcessor(sp, writer, options));
            }
        });

        builder.Services.ConfigureOpenTelemetryLoggerProvider((sp, logging) =>
        {
            foreach (var (writer, options) in sp.GetRequiredService<ExporterTargets>().List)
            {
                logging.AddProcessor(PowerTracesExportRegistry.LogProcessor(sp, writer, options));
            }
        });

        return builder;
    }

    /// <summary>A writer and the exporter's settings for each database the app writes its own
    /// telemetry to. Problems are reported and the database skipped.</summary>
    private static List<(Func<IServiceProvider, IStorageWriter> Writer, PowerTracesExporterOptions Options)> Targets(IServiceProvider services)
    {
        var problems = PowerTracesProblems.For(services);
        var settings = services.GetRequiredService<PowerTracesSettings>();
        var code = services.GetServices<ExporterSetup>().LastOrDefault()?.Configure;
        var template = PowerTracesSettings.Build(services, settings.GetSection(services)?.GetSection("Exporter"), Options.DefaultName, code);
        RemoveInvalidPatterns(template, problems);

        var entries = PowerTracesDashboardSources.Catalog(services)?.Entries ?? [];
        var targets = new List<(Func<IServiceProvider, IStorageWriter>, PowerTracesExporterOptions)>();

        var unknown = template.Databases.Where(n => !entries.Any(e => string.Equals(e.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Error,
                $"Exporter:Databases names {string.Join(", ", unknown.Select(n => $"\"{n}\""))}, which isn't a database that was added, so nothing is written there. " +
                $"Databases: {(entries.Count == 0 ? "none" : string.Join(", ", entries.Select(e => $"\"{e.Name}\"")))}.");
        }

        var chosen = entries.Where(e => template.Databases.Count == 0 || template.Databases.Contains(e.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (chosen.Count == 0)
        {
            if (template.Databases.Count == 0)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    "This app's own traces and logs aren't stored: there's no database to write to. Add one to AddPowerTraces(), e.g. .AddSqlServer() " +
                    "with PowerTraces:SqlServer set to a connection string.");
            }

            return targets;
        }

        var ownEndpoints = services.GetServices<PowerTracesOwnEndpoint>().Select(e => e.PathPattern).Where(p => p != PowerTracesOwnEndpoint.Nothing).Distinct().ToList();
        foreach (var entry in chosen)
        {
            if (!entry.CanWrite)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error, $"Database \"{entry.Name}\" can't be written to (it was registered without a writer), so it's skipped.");
                continue;
            }

            var options = template.CopyFor(entry.Options.ConnectionString, entry.Options.Schema);
            options.StoreName = entry.Name;
            foreach (var pattern in ownEndpoints.Where(p => !options.ExcludePaths.Contains(p)))
            {
                options.ExcludePaths.Add(pattern);
            }

            var provider = entry.Provider;
            targets.Add((_ => provider.CreateWriter(options), options));
        }

        return targets;
    }

    /// <summary>The last <c>AddExporter</c> call's <c>configure</c>.</summary>
    private sealed record ExporterSetup(Action<PowerTracesExporterOptions>? Configure);

    /// <summary>Worked out once, shared by the tracer and the logger provider.</summary>
    private sealed record ExporterTargets(List<(Func<IServiceProvider, IStorageWriter> Writer, PowerTracesExporterOptions Options)> List);

    /// <summary>Drops patterns that aren't valid regular expressions, reporting each, so one typo
    /// doesn't stop the exporter.</summary>
    private static void RemoveInvalidPatterns(PowerTracesExporterOptions options, PowerTracesProblems problems)
    {
        foreach (var pattern in options.ExcludePaths.ToList())
        {
            try
            {
                _ = new Regex(pattern);
            }
            catch (ArgumentException ex)
            {
                options.ExcludePaths.Remove(pattern);
                problems.Report(Part, PowerTracesProblemSeverity.Warning, $"ExcludePaths: '{pattern}' isn't a valid regular expression and is ignored ({ex.Message}).");
            }
        }
    }

    /// <summary>A regex matching <paramref name="prefix"/> and everything under it, e.g.
    /// <c>"^/otel(/|$)"</c> — for <see cref="PowerTracesOwnEndpoint"/>s. Don't use it for an
    /// empty prefix (the site root), which would match every path.</summary>
    public static string PrefixPattern(string prefix) =>
        "^" + Regex.Escape("/" + prefix.Trim('/')) + "(/|$)";
}
