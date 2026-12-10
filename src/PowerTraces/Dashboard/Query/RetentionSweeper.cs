using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;

namespace PowerTraces.Dashboard.Query;

/// <summary>Applies each database's retention policy (set on the dashboard's Retention page and
/// stored in that database) once the host has started, then every
/// <see cref="PowerTracesOptions.RetentionSweepInterval"/>, until the host stops. Added by
/// <c>.AddDashboard()</c> and <c>.AddCollector()</c>, whether or not they're turned off, and by
/// <see cref="PowerTracesRetention.AddRetentionSweep(PowerTracesBuilder)"/> in any other app.</summary>
internal sealed class RetentionSweeper(IServiceProvider services, PowerTracesOptions options, IHostApplicationLifetime lifetime, ILoggerFactory loggers) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.RetentionSweepInterval is not { } interval || interval <= TimeSpan.Zero)
        {
            return Task.CompletedTask;
        }

        var logger = loggers.CreateLogger("PowerTraces.Retention");
        lifetime.ApplicationStarted.Register(() => _ = RunAsync(interval, logger, lifetime.ApplicationStopping));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RunAsync(TimeSpan interval, ILogger logger, CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                await SweepAllAsync(logger, stopping).ConfigureAwait(false);
                await Task.Delay(interval, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Host is stopping — expected.
        }
    }

    private async Task SweepAllAsync(ILogger logger, CancellationToken ct)
    {
        foreach (var source in PowerTracesDashboardSources.GetSources(services))
        {
            if (PowerTracesDashboardSources.GetStore(services, source.Name) is { } store and IRetentionStore retention)
            {
                await SweepOnceAsync(source.Name, store, retention, logger, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task SweepOnceAsync(string name, IDashboardStore store, IRetentionStore retention, ILogger logger, CancellationToken ct)
    {
        // The sweep's own database calls shouldn't show up as traces.
        using var _ = SuppressInstrumentationScope.Begin();
        try
        {
            await store.EnsureSchemaAsync(ct).ConfigureAwait(false);
            var run = await retention.ApplyRetentionAsync(ct).ConfigureAwait(false);
            if (run?.Error is { } error)
            {
                logger.LogWarning("PowerTraces retention sweep of {Database} failed: {Error}", name, error);
            }
            else if (run is not null && run.TracesDeleted + run.LogsDeleted > 0)
            {
                logger.LogInformation("PowerTraces retention removed {Traces} traces and {Logs} logs from {Database}", run.TracesDeleted, run.LogsDeleted, name);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "PowerTraces retention sweep of {Database} failed", name);
        }
    }
}
