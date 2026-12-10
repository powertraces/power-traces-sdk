using System.Text.RegularExpressions;

namespace PowerTraces.Collector;

/// <summary>Settings for <c>AddPowerTraces().AddCollector()</c>: which databases received telemetry
/// goes to, which protocols and signals are accepted, and who may send. Every setting can also come
/// from the <c>PowerTraces:Collector</c> configuration section.</summary>
public sealed class PowerTracesCollectorOptions
{
    /// <summary>Turns the collector off (default <see langword="false"/>): <see langword="true"/>
    /// maps none of its endpoints, gRPC or HTTP, so senders get 404, as if it weren't installed.</summary>
    public bool Disabled { get; set; }

    /// <summary>Only write to the databases with these names (the keys under
    /// <c>PowerTraces:SqlServer</c>, ..., case-insensitive). Empty (the default): every database
    /// added. A name that isn't one is reported.</summary>
    public IList<string> Databases { get; } = [];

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

    /// <summary>The address senders reach the collector on, e.g. <c>https://otel.example.com</c>
    /// (with the app's path when it's a sub application: <c>https://example.com/myapp</c>), shown
    /// on the dashboard's API keys page (with <see cref="HttpPrefix"/> added) and used to test new keys. Set it when
    /// senders come through a proxy or load balancer, whose address the app can't know. Default: the
    /// address the dashboard is opened on (on a port from <see cref="Hosts"/>, when those are set).</summary>
    public string? PublicUrl { get; set; }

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

        if (!string.IsNullOrWhiteSpace(PublicUrl)
            && !(Uri.TryCreate(PublicUrl.Trim(), UriKind.Absolute, out var publicUrl) && publicUrl.Scheme is "http" or "https"))
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning, $"{nameof(PublicUrl)} must be an http:// or https:// address, like https://otel.example.com; it's ignored.");
            PublicUrl = null;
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
