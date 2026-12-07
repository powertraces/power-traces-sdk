using Microsoft.Extensions.Configuration;
using PowerTraces.Diagnostics;

namespace PowerTraces;

public static class PowerTracesBuilderSourceSnapshotExtensions
{
    /// <summary>Adds source snapshots to every exception the app records with
    /// <c>Activity.AddException</c> — OpenTelemetry's <c>RecordException</c>, the ASP.NET Core and
    /// HttpClient instrumentation, and your own calls — as
    /// <see cref="ActivityExceptionExtensions.RecordExceptionWithSource"/> does. It runs in the app,
    /// so it works whatever the spans are sent with: <c>.AddExporter()</c>, or OTLP to
    /// PowerTraces.Collector, where nothing else can read the app's source. Settings come from the
    /// <c>SourceSnapshots</c> section, then <paramref name="configure"/>.</summary>
    /// <remarks>Snapshots put source code into the telemetry, so this is opt-in. Calling it again
    /// replaces the settings and never records anything twice. A value out of range is brought
    /// back into it and reported.</remarks>
    public static PowerTracesBuilder AddSourceSnapshots(this PowerTracesBuilder builder, Action<PowerTracesSourceSnapshotOptions>? configure = null)
    {
        var options = new PowerTracesSourceSnapshotOptions();
        builder.Section?.GetSection("SourceSnapshots").Bind(options);
        configure?.Invoke(options);
        options.Check(builder.Problems);
        SourceSnapshotRecorder.Enable(options.Lines, options.Frames);
        return builder;
    }
}
