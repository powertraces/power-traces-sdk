using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PowerTraces.Diagnostics;

namespace PowerTraces;

public static class PowerTracesBuilderSourceSnapshotExtensions
{
    /// <summary>Adds source snapshots to every exception the app records with
    /// <c>Activity.AddException</c> — OpenTelemetry's <c>RecordException</c>, the ASP.NET Core and
    /// HttpClient instrumentation, and your own calls — as
    /// <see cref="ActivityExceptionExtensions.RecordExceptionWithSource"/> does. It runs in the app,
    /// so it works whatever the spans are sent with: <c>.AddExporter()</c>, or OTLP to
    /// PowerTraces.Collector, where nothing else can read the app's source. With
    /// <c>.AddExporter()</c>, exceptions recorded some other way get them too, from their stack
    /// trace text. Settings come from the <c>SourceSnapshots</c> section, then
    /// <paramref name="configure"/>.</summary>
    /// <remarks>Snapshots put source code into the telemetry, so this is opt-in. Calling it again
    /// replaces the settings and never records anything twice. A value out of range is brought
    /// back into it and reported.</remarks>
    public static PowerTracesBuilder AddSourceSnapshots(this PowerTracesBuilder builder, Action<PowerTracesSourceSnapshotOptions>? configure = null)
    {
        // On straight away with the code's settings; configuration is read once the app starts.
        var options = new PowerTracesSourceSnapshotOptions();
        configure?.Invoke(options);
        options.Check(builder.Problems);
        SourceSnapshotRecorder.Enable(options.Lines, options.Frames);

        builder.Services.AddSingleton(new SourceSnapshotSetup(configure));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SourceSnapshotSettingsLoader>());
        return builder;
    }
}

/// <summary>One <c>AddSourceSnapshots</c> call's <c>configure</c>; the last one is used.</summary>
internal sealed record SourceSnapshotSetup(Action<PowerTracesSourceSnapshotOptions>? Configure);

/// <summary>Applies the <c>SourceSnapshots</c> section at startup, under the code's settings.</summary>
internal sealed class SourceSnapshotSettingsLoader(IServiceProvider services, PowerTracesSettings settings, PowerTracesProblems problems) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var code = services.GetServices<SourceSnapshotSetup>().LastOrDefault()?.Configure;
        var options = PowerTracesSettings.Build(services, settings.GetSection(services)?.GetSection("SourceSnapshots"), Options.DefaultName, code);
        options.Check(problems);
        SourceSnapshotRecorder.Enable(options.Lines, options.Frames);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
