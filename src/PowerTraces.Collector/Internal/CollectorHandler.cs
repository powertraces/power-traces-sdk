using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using PowerTraces.Internal;

namespace PowerTraces.Collector.Internal;

internal enum CollectorOutcome
{
    Ok,
    /// <summary>The sender's address isn't in AllowedNetworks.</summary>
    Forbidden,
    /// <summary>No API key, or a wrong one.</summary>
    Unauthenticated,
    /// <summary>The store header names a store this collector doesn't write to.</summary>
    BadRequest,
    /// <summary>Every store failed; the sender should retry.</summary>
    Unavailable,
    /// <summary>The collector isn't set up (no store, or a broken security setting): see the
    /// dashboard's problem list or the log.</summary>
    NotReady,
}

internal sealed record CollectorResult<T>(CollectorOutcome Outcome, T? Response, string? Error);

/// <summary>What gRPC and HTTP requests have in common once decoded: who may send, which stores
/// the data goes to, and writing it.</summary>
internal sealed class CollectorHandler
{
    private readonly PowerTracesCollectorOptions _options;
    private readonly CollectorStores _stores;
    private readonly NetworkAllowList _networks;
    private readonly byte[][] _keyHashes;

    public CollectorHandler(PowerTracesCollectorOptions options, CollectorStores stores)
    {
        _options = options;
        _stores = stores;
        // A broken entry already turned the collector off (DisabledReason); an empty list then
        // keeps the constructor from throwing.
        _networks = options.DisabledReason is null ? new NetworkAllowList(options.AllowedNetworks) : new NetworkAllowList([]);
        _keyHashes = options.ApiKeys.Select(Hash).ToArray();
    }

    public PowerTracesCollectorOptions Options => _options;

    public async Task<CollectorResult<ExportTraceServiceResponse>> ExportTracesAsync(ExportTraceServiceRequest request, HttpContext context)
    {
        if (Check(context, out var stores) is { } refused)
        {
            return new(refused.Outcome, null, refused.Error);
        }

        var (batches, rejected) = OtlpMapper.MapTraces(request);
        var response = new ExportTraceServiceResponse();
        if (rejected > 0)
        {
            response.PartialSuccess = new ExportTracePartialSuccess
            {
                RejectedSpans = rejected,
                ErrorMessage = $"{rejected} span(s) had no valid trace or span id.",
            };
        }

        if (batches.Count == 0)
        {
            return new(CollectorOutcome.Ok, response, null);
        }

        var failed = await _stores.WriteSpansAsync(stores!, batches).ConfigureAwait(false);
        return failed == stores!.Count
            ? new(CollectorOutcome.Unavailable, null, "The telemetry couldn't be stored. Try again later.")
            : new(CollectorOutcome.Ok, response, null);
    }

    public async Task<CollectorResult<ExportLogsServiceResponse>> ExportLogsAsync(ExportLogsServiceRequest request, HttpContext context)
    {
        if (Check(context, out var stores) is { } refused)
        {
            return new(refused.Outcome, null, refused.Error);
        }

        var batches = OtlpMapper.MapLogs(request);
        if (batches.Count == 0)
        {
            return new(CollectorOutcome.Ok, new ExportLogsServiceResponse(), null);
        }

        var failed = await _stores.WriteLogsAsync(stores!, batches).ConfigureAwait(false);
        return failed == stores!.Count
            ? new(CollectorOutcome.Unavailable, null, "The telemetry couldn't be stored. Try again later.")
            : new(CollectorOutcome.Ok, new ExportLogsServiceResponse(), null);
    }

    /// <summary>Network, then API key, then the store header. Null when the request may go on.</summary>
    private (CollectorOutcome Outcome, string Error)? Check(HttpContext context, out IReadOnlyList<CollectorStore>? stores)
    {
        stores = null;
        if (_options.DisabledReason is not null || _stores.All.Count == 0)
        {
            // No details for the sender: they're in the app's log and on the dashboard.
            return (CollectorOutcome.NotReady, "The collector isn't set up yet. Details are in the receiving app's log and on its PowerTraces dashboard.");
        }

        if (!_networks.IsEmpty && !_networks.Contains(context.Connection.RemoteIpAddress))
        {
            return (CollectorOutcome.Forbidden, "This address may not send telemetry here.");
        }

        if (_keyHashes.Length > 0 && !HasValidKey(context.Request))
        {
            return (CollectorOutcome.Unauthenticated, "A valid API key is required (x-api-key or Authorization: Bearer).");
        }

        var header = string.IsNullOrEmpty(_options.StoreHeader) ? null : context.Request.Headers[_options.StoreHeader].ToString();
        stores = _stores.Select(header, out var error);
        return stores is null ? (CollectorOutcome.BadRequest, error!) : null;
    }

    private bool HasValidKey(HttpRequest request)
    {
        var key = request.Headers["x-api-key"].ToString();
        if (string.IsNullOrEmpty(key))
        {
            var authorization = request.Headers["Authorization"].ToString();
            if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                key = authorization["Bearer ".Length..].Trim();
            }
        }

        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        // Every configured key is compared, in constant time, so timing reveals nothing.
        var given = Hash(key);
        var match = false;
        foreach (var expected in _keyHashes)
        {
            match |= CryptographicOperations.FixedTimeEquals(given, expected);
        }

        return match;
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
