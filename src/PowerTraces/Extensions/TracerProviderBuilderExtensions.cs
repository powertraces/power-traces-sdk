using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Trace;
using PowerTraces.Diagnostics;
using PowerTraces.Exporters;
using PowerTraces.Storage;

namespace PowerTraces.Extensions;

public static class TracerProviderBuilderExtensions
{
    /// <summary>Exports spans straight to <paramref name="writer"/>'s database — no collector, no
    /// EF Core, tables/collections created automatically. Batches on a background thread via
    /// BatchActivityExportProcessor, same as the OTLP/Console exporters. This is the extensibility
    /// point every provider package (PowerTraces.MSSQL, .PostgreSQL, .MySQL,
    /// .MongoDb) builds its own <c>AddPowerTracesXxxExporter(connectionString)</c> convenience on top
    /// of — call it directly yourself, with your own <see cref="IStorageWriter"/>, to plug in a
    /// database none of them cover.</summary>
    /// <remarks>One exporter per database: adding the same database again (here or through
    /// <c>AddPowerTraces(...).AddExporter()</c>) is skipped and reported, so nothing is written
    /// twice. Invalid options don't stop the app either: the exporter is skipped and the problem
    /// logged and shown on the dashboard.</remarks>
    public static TracerProviderBuilder AddPowerTracesExporter(this TracerProviderBuilder builder, IStorageWriter writer, PowerTracesExporterOptions options) =>
        builder.AddPowerTracesExporter(_ => writer, options);

    public static TracerProviderBuilder AddPowerTracesExporter(this TracerProviderBuilder builder, Func<IServiceProvider, IStorageWriter> writer, PowerTracesExporterOptions options)
    {
        builder.ConfigureServices(PowerTracesExportRegistry.Register);
        return builder.AddProcessor(sp => PowerTracesExportRegistry.TraceProcessor(sp, writer, options));
    }

    /// <summary>Adds source snapshots to every exception recorded with <c>Activity.AddException</c>,
    /// whatever exporter the spans go to (OTLP to PowerTraces.Collector included). The same as
    /// <c>AddPowerTraces(...).AddSourceSnapshots()</c>, for apps that set OpenTelemetry up without
    /// it. It applies to the whole process; calling it again replaces the settings.</summary>
    public static TracerProviderBuilder AddPowerTracesSourceSnapshots(this TracerProviderBuilder builder, Action<PowerTracesSourceSnapshotOptions>? configure = null)
    {
        var options = new PowerTracesSourceSnapshotOptions();
        configure?.Invoke(options);
        try
        {
            builder.ConfigureServices(services =>
            {
                options.Check(PowerTracesProblems.For(services));
                SourceSnapshotRecorder.Enable(options.Lines, options.Frames);
            });
        }
        catch (NotSupportedException)
        {
            // Called once the services were built (inside ConfigureOpenTelemetryTracerProvider):
            // nowhere to report, so values out of range are brought back quietly.
            options.Check(null);
            SourceSnapshotRecorder.Enable(options.Lines, options.Frames);
        }

        return builder;
    }
}
