using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using PowerTraces.Dashboard;
using PowerTraces.Exporters;
using PowerTraces.Storage;

namespace PowerTraces;

public static class PowerTracesBuilderExporterExtensions
{
    private const string Part = "Exporter";

    /// <summary>Writes this app's own traces and logs to the registered stores (all of them, or
    /// those named in <see cref="PowerTracesExporterOptions.Stores"/>), with settings from the
    /// <c>Exporter</c> section and then <paramref name="configure"/>. No
    /// <c>AddPowerTracesXxxExporter</c> inside <c>WithTracing</c>/<c>WithLogging</c> is needed: it
    /// joins the app's OpenTelemetry setup by itself (keep using <c>AddOpenTelemetry()</c> for the
    /// instrumentation you want, such as <c>AddAspNetCoreInstrumentation()</c>). Requests to the
    /// dashboard and the collector are left out.</summary>
    /// <remarks>Calling it again replaces the settings; it never adds a second exporter. A database
    /// that already has an exporter (e.g. <c>AddPowerTracesXxxExporter</c> in <c>WithTracing</c>)
    /// isn't given another one. A setting that's wrong is skipped and reported (log and dashboard),
    /// never thrown.</remarks>
    public static PowerTracesBuilder AddExporter(this PowerTracesBuilder builder, Action<PowerTracesExporterOptions>? configure = null)
    {
        var template = new PowerTracesExporterOptions();
        builder.Section?.GetSection("Exporter").Bind(template);
        configure?.Invoke(template);
        RemoveInvalidPatterns(template, builder.Problems);

        var firstCall = builder.State.ExporterTemplate is null;
        builder.State.ExporterTemplate = template;
        if (!firstCall)
        {
            return builder;
        }

        PowerTracesExportRegistry.Register(builder.Services);

        // Makes sure a tracer and a logger provider exist even if the app only set up one of them.
        builder.Services.AddOpenTelemetry().WithTracing(_ => { }).WithLogging(_ => { });

        var state = builder.State;
        builder.Services.ConfigureOpenTelemetryTracerProvider((sp, tracing) =>
        {
            foreach (var (writer, options) in Targets(sp, state.ExporterTemplate!))
            {
                tracing.AddProcessor(PowerTracesExportRegistry.TraceProcessor(sp, writer, options));
            }
        });

        builder.Services.ConfigureOpenTelemetryLoggerProvider((sp, logging) =>
        {
            foreach (var (writer, options) in Targets(sp, state.ExporterTemplate!))
            {
                logging.AddProcessor(PowerTracesExportRegistry.LogProcessor(sp, writer, options));
            }
        });

        return builder;
    }

    /// <summary>A writer and the exporter's settings for each store the app writes its own
    /// telemetry to. Problems are reported and the store skipped.</summary>
    private static List<(Func<IServiceProvider, IStorageWriter> Writer, PowerTracesExporterOptions Options)> Targets(IServiceProvider services, PowerTracesExporterOptions template)
    {
        var problems = PowerTracesProblems.For(services);
        var sources = PowerTracesDashboardSources.GetSources(services);
        var registrations = services.GetServices<PowerTracesStoreRegistration>().ToList();
        var targets = new List<(Func<IServiceProvider, IStorageWriter>, PowerTracesExporterOptions)>();

        var unknown = template.Stores.Where(n => !sources.Any(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Error,
                $"Exporter:Stores names {string.Join(", ", unknown.Select(n => $"\"{n}\""))}, which isn't a registered store, so nothing is written there. " +
                $"Registered stores: {(sources.Count == 0 ? "none" : string.Join(", ", sources.Select(s => $"\"{s.Name}\"")))}.");
        }

        var chosen = sources.Where(s => template.Stores.Count == 0 || template.Stores.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (chosen.Count == 0)
        {
            if (template.Stores.Count == 0)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    "This app's own traces and logs aren't stored: there's no store to write to. Add one to AddPowerTraces(...), e.g. .AddSqlServer() " +
                    "with PowerTraces:ConnectionString, or .AddSqlServer(\"Main\", connectionString).");
            }

            return targets;
        }

        var ownEndpoints = services.GetServices<PowerTracesOwnEndpoint>().Select(e => e.PathPattern).Distinct().ToList();
        foreach (var source in chosen)
        {
            var registration = registrations.LastOrDefault(r => r.Name == source.Name);
            if (registration?.CreateWriter is not { } createWriter)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error, $"Store \"{source.Name}\" can't be written to (it was registered without a writer), so it's skipped.");
                continue;
            }

            var options = template.CopyFor(registration.Options.ConnectionString, registration.Options.Schema);
            options.StoreName = source.Name;
            foreach (var pattern in ownEndpoints.Where(p => !options.ExcludePaths.Contains(p)))
            {
                options.ExcludePaths.Add(pattern);
            }

            targets.Add((_ => createWriter(options), options));
        }

        return targets;
    }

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
