using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using PowerTraces.Dashboard.Accounts;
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
    /// <summary>A frontend key sent from a site it isn't for (or from no site), or with telemetry
    /// it may not send.</summary>
    WrongSite,
    /// <summary>The key's rate limit is used up for now.</summary>
    RateLimited,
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
    private readonly KeyRateLimiter _rateLimiter = new();

    public CollectorHandler(PowerTracesCollectorOptions options, CollectorStores stores)
    {
        _options = options;
        _stores = stores;
        // A broken entry already turned the collector off (DisabledReason); an empty list then
        // keeps the constructor from throwing.
        _networks = options.DisabledReason is null ? new NetworkAllowList(options.AllowedNetworks) : new NetworkAllowList([]);
    }

    public PowerTracesCollectorOptions Options => _options;

    /// <summary>Set once the endpoints are mapped (<c>MapPowerTracesCollector</c>).</summary>
    public bool Mapped { get; set; }

    public async Task<CollectorResult<ExportTraceServiceResponse>> ExportTracesAsync(ExportTraceServiceRequest request, HttpContext context)
    {
        var (refused, stores) = await CheckAsync(context, ApiKeySignals.Traces).ConfigureAwait(false);
        if (refused is { } r)
        {
            return new(r.Outcome, null, r.Error);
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
        var (refused, stores) = await CheckAsync(context, ApiKeySignals.Logs).ConfigureAwait(false);
        if (refused is { } r)
        {
            return new(r.Outcome, null, r.Error);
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

    /// <summary>Network, then the store header, then the API key: each store accepts only the keys
    /// added to it on the dashboard (and, for a frontend key, only from its sites, for what it may
    /// send, within its rate limit). The request goes to the stores whose key it is. Null when the
    /// request may go on.</summary>
    private async Task<((CollectorOutcome Outcome, string Error)? Refused, IReadOnlyList<CollectorStore>? Stores)> CheckAsync(HttpContext context, string signal)
    {
        if (_options.DisabledReason is not null || _stores.All.Count == 0)
        {
            // No details for the sender: they're in the app's log and on the dashboard.
            return ((CollectorOutcome.NotReady, "The collector isn't set up yet. Details are in the receiving app's log and on its PowerTraces dashboard."), null);
        }

        if (!_networks.IsEmpty && !_networks.Contains(context.Connection.RemoteIpAddress))
        {
            return ((CollectorOutcome.Forbidden, "This address may not send telemetry here."), null);
        }

        var header = string.IsNullOrEmpty(_options.StoreHeader) ? null : context.Request.Headers[_options.StoreHeader].ToString();
        var named = !string.IsNullOrWhiteSpace(header);
        var candidates = _stores.Select(header, out var error);
        if (candidates is null)
        {
            return ((CollectorOutcome.BadRequest, error!), null);
        }

        if (GivenKey(context.Request) is not { } given)
        {
            return ((CollectorOutcome.Unauthenticated, "An API key is required (x-api-key or Authorization: Bearer)."), null);
        }

        var hash = Hash(given);
        var allowed = new List<CollectorStore>();
        (CollectorOutcome Outcome, string Error)? firstRefusal = null;
        var unknown = false;
        foreach (var store in candidates)
        {
            var keys = await store.KeysAsync(context.RequestAborted).ConfigureAwait(false);
            if (keys is null)
            {
                // This store's keys were never read: whether the key is one of them isn't known yet.
                unknown = true;
                continue;
            }

            if (keys.Find(hash) is not { } key)
            {
                if (named)
                {
                    firstRefusal ??= (CollectorOutcome.WrongSite, $"This API key can't send to \"{store.Name}\".");
                }

                continue;
            }

            // A frontend key is only good from its sites (see ApiKeyHosts), for what it may send.
            if (key.Frontend && !ApiKeyHosts.Allows(key.Hosts, RequestOrigin(context.Request)))
            {
                firstRefusal ??= (CollectorOutcome.WrongSite, "This API key can't be used from this site.");
                continue;
            }

            if (!key.AllowsSignal(signal))
            {
                firstRefusal ??= (CollectorOutcome.WrongSite, $"This API key may not send {signal}.");
                continue;
            }

            if (key.RequestsPerMinute is { } limit && !_rateLimiter.TryAcquire(key.Id, limit, out var retryAfter))
            {
                context.Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                firstRefusal ??= (CollectorOutcome.RateLimited, $"This API key's limit of {limit} requests a minute is used up. Try again later.");
                continue;
            }

            allowed.Add(store);
        }

        // Every store named in the header, or at least one store, must take the key.
        if (named && firstRefusal is { } refusedNamed)
        {
            return (refusedNamed, null);
        }

        if (allowed.Count > 0 && !(named && unknown))
        {
            return (null, allowed);
        }

        if (unknown)
        {
            return ((CollectorOutcome.Unavailable, "The collector can't check API keys right now. Try again later."), null);
        }

        return (firstRefusal ?? (CollectorOutcome.Unauthenticated, "A valid API key is required (x-api-key or Authorization: Bearer)."), null);
    }

    /// <summary>Whether a browser on <paramref name="origin"/> may send here (CORS): only when a
    /// frontend key added on the dashboard, to any store, is for that site. Server keys don't open
    /// the collector to every website.</summary>
    public async Task<bool> AllowsBrowserOriginAsync(string origin, CancellationToken ct)
    {
        if (_options.DisabledReason is not null)
        {
            return false;
        }

        foreach (var store in _stores.All)
        {
            if (await store.KeysAsync(ct).ConfigureAwait(false) is not { } keys)
            {
                continue;
            }

            foreach (var key in keys.Keys)
            {
                if (key.Frontend && key.Hosts.Count > 0 && ApiKeyHosts.Allows(key.Hosts, origin))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The site a request comes from: its Origin, or its Referer without one.</summary>
    private static string? RequestOrigin(HttpRequest request)
    {
        var origin = request.Headers["Origin"].ToString();
        return string.IsNullOrEmpty(origin) ? request.Headers["Referer"].ToString() : origin;
    }

    private static string? GivenKey(HttpRequest request)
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

        return string.IsNullOrEmpty(key) ? null : key;
    }

    internal static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
