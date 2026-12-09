namespace PowerTraces.Dashboard;

/// <summary>Sends a test request to the app's own collector, the way another app would: over HTTP,
/// through its routes, its API key check and the database write. Registered by
/// <c>AddCollector()</c> (PowerTraces.Collector); the dashboard's API keys page runs it.</summary>
public interface IPowerTracesCollectorCheck
{
    /// <summary>Sends one test span (<paramref name="signal"/> <c>traces</c>) or log record
    /// (<c>logs</c>) to <paramref name="database"/>, with <paramref name="apiKey"/> as
    /// <c>x-api-key</c> (none: only checks that the collector answers).</summary>
    Task<PowerTracesCollectorCheckResult> RunAsync(string database, string? apiKey, string signal, CancellationToken ct);
}

/// <summary>What the test request got back.</summary>
/// <param name="Ok">The collector took the test data and wrote it.</param>
/// <param name="StatusCode">The HTTP status the collector answered with, when it answered.</param>
/// <param name="Message">What happened, and what to do about it, for a person.</param>
/// <param name="Url">The address the test was sent to.</param>
/// <param name="TraceId">The test span's trace id, after a trace was written.</param>
public sealed record PowerTracesCollectorCheckResult(bool Ok, int? StatusCode, string Message, string? Url, string? TraceId);
