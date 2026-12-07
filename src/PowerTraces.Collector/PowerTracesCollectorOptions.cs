using System.Text.RegularExpressions;
using PowerTraces.Dashboard;

namespace PowerTraces.Collector;

/// <summary>Settings for <c>AddPowerTracesCollector</c>: which stores received telemetry goes to,
/// which protocols and signals are accepted, and who may send. Every setting can also come from
/// the <c>PowerTraces:Collector</c> configuration section.</summary>
public sealed class PowerTracesCollectorOptions
{
    /// <summary>Only write to stores of these databases (e.g. <c>SqlServer</c>, <c>PostgreSql</c>).
    /// Empty (the default): any registered store.</summary>
    public IList<PowerTracesDatabaseProvider> SupportedProviders { get; } = [];

    /// <summary>Only write to the stores with these names (<see cref="PowerTracesDashboardOptions.Name"/>,
    /// case-insensitive). Empty (the default): every registered store that
    /// <see cref="SupportedProviders"/> allows. A name that isn't registered stops the app at
    /// startup.</summary>
    public IList<string> Stores { get; } = [];

    /// <summary>Accept traces (default <see langword="true"/>).</summary>
    public bool AcceptTraces { get; set; } = true;

    /// <summary>Accept logs (default <see langword="true"/>).</summary>
    public bool AcceptLogs { get; set; } = true;

    /// <summary>Serve OTLP over gRPC (default <see langword="true"/>). gRPC needs HTTP/2: on
    /// plain HTTP, the endpoint must be configured for HTTP/2 only (OTLP's usual port is 4317).</summary>
    public bool EnableGrpc { get; set; } = true;

    /// <summary>Serve OTLP over HTTP, protobuf or JSON, at <c>{HttpPrefix}/v1/traces</c> and
    /// <c>{HttpPrefix}/v1/logs</c> (default <see langword="true"/>; OTLP's usual port is 4318).</summary>
    public bool EnableHttp { get; set; } = true;

    /// <summary>Hosts (and ports) the collector answers on, e.g. <c>"*:4317"</c> and
    /// <c>"*:4318"</c>, so it can share an app with other endpoints on other ports. Empty (the
    /// default): any.</summary>
    public IList<string> Hosts { get; } = [];

    /// <summary>Path in front of the HTTP endpoints, e.g. <c>"/otlp"</c> for
    /// <c>/otlp/v1/traces</c>. Default: none, as OTLP clients expect. gRPC always uses its fixed
    /// service paths.</summary>
    public string HttpPrefix { get; set; } = "";

    /// <summary>Keys that senders must present, as <c>x-api-key: &lt;key&gt;</c> or
    /// <c>Authorization: Bearer &lt;key&gt;</c> (set them on the sending side with
    /// <c>OTEL_EXPORTER_OTLP_HEADERS</c>). Admins can also add keys on the dashboard (kept in the
    /// database, see <see cref="ApiKeyStore"/>): both kinds are accepted. With none of either, no
    /// key is needed. Read keys from configuration or a secret store, never from source.</summary>
    public IList<string> ApiKeys { get; } = [];

    /// <summary>The store (by name) whose Settings table holds the API keys admins add on the
    /// dashboard. Leave unset for the first registered store, as the dashboard does; when the
    /// dashboard's <c>AccountStore</c> is set, set the same name here.</summary>
    public string? ApiKeyStore { get; set; }

    /// <summary>The only addresses allowed to send: single addresses or CIDR ranges
    /// (<c>"10.0.0.0/8"</c>). Empty (the default): any address. Behind a proxy, the app must apply
    /// forwarded headers, or every sender looks like the proxy.</summary>
    public IList<string> AllowedNetworks { get; } = [];

    /// <summary>Request header a sender can use to pick which of the collector's stores its data
    /// goes to, by name, comma-separated (e.g. <c>x-powertraces-store: Production</c>). Without
    /// it, data goes to every store the collector writes to. Default
    /// <c>"x-powertraces-store"</c>; <see langword="null"/> or empty turns the choice off.</summary>
    public string? StoreHeader { get; set; } = "x-powertraces-store";

    /// <summary>Largest request accepted, after decompression (default 8 MB). Bigger requests
    /// are refused rather than buffered.</summary>
    public int MaxRequestBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>Apply each store's ignore rules (set on the dashboard's Ignore rules page) to what
    /// it receives, as the exporter does (default <see langword="true"/>).</summary>
    public bool ApplyIgnoreRules { get; set; } = true;

    /// <summary>Regular expressions for request paths to drop, matched like the exporter's
    /// <c>ExcludePaths</c> against each span's "url.path" and "http.route" attributes; a match on
    /// a trace's root span drops the whole trace.</summary>
    public IList<string> ExcludePaths { get; } = [];

    /// <summary>How many writes to one store may run at once (default 4). Further requests wait,
    /// so a burst from many senders can't exhaust the database's connections.</summary>
    public int MaxConcurrentWritesPerStore { get; set; } = 4;

    /// <summary>Called when writing to a store fails. The failure is also logged.</summary>
    public Action<Exception>? OnWriteError { get; set; }

    /// <summary>Why the collector refuses every request, when a security setting is broken (it
    /// fails closed); <see langword="null"/> when it's fine. Set by <see cref="Check"/>.</summary>
    internal string? DisabledReason { get; private set; }

    /// <summary>The patterns that compiled (bad ones are dropped by <see cref="Check"/>).</summary>
    internal Regex[] CompileExcludePaths() =>
        ExcludePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(pattern =>
            {
                try
                {
                    return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
                }
                catch (ArgumentException)
                {
                    return null;
                }
            })
            .OfType<Regex>()
            .ToArray();

    /// <summary>Fixes what can be fixed and reports it, instead of stopping the app: invalid limits
    /// go back to their defaults, invalid patterns are dropped. A broken security setting (an empty
    /// API key, a network that isn't an address) turns the collector off — it refuses every request
    /// rather than accept them unchecked.</summary>
    internal void Check(PowerTracesProblems problems)
    {
        const string Part = "Collector";
        if (!EnableGrpc && !EnableHttp)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Error, $"{nameof(EnableGrpc)} and {nameof(EnableHttp)} are both off, so the collector serves nothing.");
        }

        if (!AcceptTraces && !AcceptLogs)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Error, $"{nameof(AcceptTraces)} and {nameof(AcceptLogs)} are both off, so the collector accepts nothing.");
        }

        if (MaxRequestBytes < 1024)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning, $"{nameof(MaxRequestBytes)} must be at least 1024; using the default, 8 MB.");
            MaxRequestBytes = 8 * 1024 * 1024;
        }

        if (MaxConcurrentWritesPerStore < 1)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning, $"{nameof(MaxConcurrentWritesPerStore)} must be at least 1; using the default, 4.");
            MaxConcurrentWritesPerStore = 4;
        }

        foreach (var pattern in ExcludePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList())
        {
            try
            {
                _ = new Regex(pattern);
            }
            catch (ArgumentException ex)
            {
                ExcludePaths.Remove(pattern);
                problems.Report(Part, PowerTracesProblemSeverity.Warning, $"ExcludePaths: '{pattern}' isn't a valid regular expression and is ignored ({ex.Message}).");
            }
        }

        if (ApiKeys.Any(string.IsNullOrWhiteSpace))
        {
            Disable(problems, $"{nameof(ApiKeys)} has an empty key (a secret that wasn't supplied?). Fill it in (user secrets, environment variable) or remove it.");
        }

        try
        {
            _ = new PowerTraces.Internal.NetworkAllowList(AllowedNetworks);
        }
        catch (InvalidOperationException ex)
        {
            Disable(problems, ex.Message);
        }
    }

    private void Disable(PowerTracesProblems problems, string why)
    {
        DisabledReason ??= why;
        problems.Report("Collector", PowerTracesProblemSeverity.Error, $"The collector refuses all telemetry until this is fixed: {why}");
    }
}
