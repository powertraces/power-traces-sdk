namespace PowerTraces.Dashboard;

/// <summary>Sends a test request to the app's own collector, the way another app would: over HTTP,
/// through its routes, its API key check and the database write. Registered by
/// <c>AddCollector()</c> (PowerTraces.Collector); the dashboard's API keys page runs it.</summary>
public interface IPowerTracesCollectorCheck
{
    /// <summary>Sends one test span (<paramref name="signal"/> <c>traces</c>) or log record
    /// (<c>logs</c>) to <paramref name="database"/>, with <paramref name="apiKey"/> as
    /// <c>x-api-key</c> (none: only checks that the collector answers). It goes to the address
    /// <see cref="GetEndpoints"/> gives, as a sender would; when the app can't reach that from
    /// itself, to the address it listens on.</summary>
    Task<PowerTracesCollectorCheckResult> RunAsync(string database, string? apiKey, string signal, PowerTracesRequestAddress dashboard, CancellationToken ct);

    /// <summary>Where senders should send to, for a dashboard opened at
    /// <paramref name="dashboard"/> (as the browser sees it).</summary>
    PowerTracesCollectorEndpoints GetEndpoints(PowerTracesRequestAddress dashboard);
}

/// <summary>The collector's addresses, as a sender should use them.</summary>
/// <param name="HttpUrl">The base for OTLP/HTTP, with the HTTP prefix: senders post to
/// <c>{HttpUrl}/v1/traces</c> and <c>/v1/logs</c>. Null when HTTP is off.</param>
/// <param name="GrpcUrl">The address for OTLP/gRPC. Null when gRPC is off.</param>
/// <param name="Source">Where the addresses come from: <c>settings</c> (Collector:PublicUrl),
/// <c>dashboard</c> (the address the dashboard is open on) or <c>hosts</c> (its host, on a port
/// from Collector:Hosts).</param>
/// <param name="AcceptTraces">Traces are accepted.</param>
/// <param name="AcceptLogs">Logs are accepted.</param>
/// <param name="StoreHeader">The header a sender may name a database in, if the choice is on.</param>
/// <param name="Problem">Why nothing can be sent, when that's the case (e.g. not mapped).</param>
public sealed record PowerTracesCollectorEndpoints(
    string? HttpUrl, string? GrpcUrl, string Source, bool AcceptTraces, bool AcceptLogs, string? StoreHeader, string? Problem);

/// <summary>The address a request to the dashboard came in on: its scheme, host (with the port)
/// and the app's path base (e.g. <c>/myapp</c> for an IIS sub application).</summary>
public sealed record PowerTracesRequestAddress(string Scheme, string Host, string PathBase);

/// <summary>What the test request got back.</summary>
/// <param name="Ok">The collector took the test data and wrote it.</param>
/// <param name="StatusCode">The HTTP status the collector answered with, when it answered.</param>
/// <param name="Message">What happened, and what to do about it, for a person.</param>
/// <param name="Url">The address the test was sent to.</param>
/// <param name="TraceId">The test span's trace id, after a trace was written.</param>
public sealed record PowerTracesCollectorCheckResult(bool Ok, int? StatusCode, string Message, string? Url, string? TraceId);
