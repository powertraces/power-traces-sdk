using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Logs;
using PowerTraces.Exporters;
using PowerTraces.Storage;

namespace PowerTraces.Extensions;

public static class LoggerProviderBuilderExtensions
{
    /// <summary>Exports log records straight to <paramref name="writer"/>'s database — no
    /// collector, no EF Core, tables/collections created automatically. Batches on a background
    /// thread via BatchLogRecordExportProcessor, same as the OTLP/Console exporters. This is the
    /// extensibility point every provider package builds its own
    /// <c>AddPowerTracesXxxExporter(connectionString)</c> convenience on top of.</summary>
    /// <remarks>One exporter per database, as for traces; invalid options are reported, not
    /// thrown.</remarks>
    public static LoggerProviderBuilder AddPowerTracesExporter(this LoggerProviderBuilder builder, IStorageWriter writer, PowerTracesExporterOptions options) =>
        builder.AddPowerTracesExporter(_ => writer, options);

    public static LoggerProviderBuilder AddPowerTracesExporter(this LoggerProviderBuilder builder, Func<IServiceProvider, IStorageWriter> writer, PowerTracesExporterOptions options)
    {
        builder.ConfigureServices(PowerTracesExportRegistry.Register);
        return builder.AddProcessor(sp => PowerTracesExportRegistry.LogProcessor(sp, writer, options));
    }
}
