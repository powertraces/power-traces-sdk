using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Accounts;
using PowerTraces.Dashboard.Query;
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
    // The keys from the settings, as base64 SHA-256 hashes: a key is checked by one lookup.
    private readonly HashSet<string> _keyHashes;
    private readonly Lazy<PowerTracesAccounts?> _accounts;

    // The keys admins added on the dashboard, as last read (the account store caches them, so this
    // reads the database at most every PowerTracesAccounts.CacheFor): kept when the database can't
    // be read for a while, so senders aren't turned away because of it. Null until read once.
    private ApiKeyIndex? _storedKeys;
    private DateTime _retryStoredKeysAt;
    private readonly KeyRateLimiter _rateLimiter = new();

    public CollectorHandler(PowerTracesCollectorOptions options, CollectorStores stores, IServiceProvider services)
    {
        _options = options;
        _stores = stores;
        // A broken entry already turned the collector off (DisabledReason); an empty list then
        // keeps the constructor from throwing.
        _networks = options.DisabledReason is null ? new NetworkAllowList(options.AllowedNetworks) : new NetworkAllowList([]);
        _keyHashes = new HashSet<string>(options.ApiKeys.Select(k => Convert.ToBase64String(Hash(k))), StringComparer.Ordinal);
        _accounts = new Lazy<PowerTracesAccounts?>(() =>
        {
            var registered = PowerTracesDashboardSources.GetSources(services)
                .Select(s => (s.Name, Store: services.GetKeyedService<IDashboardStore>(PowerTracesDashboardSources.StoreKey(s.Name))))
                .Where(s => s.Store is not null)
                .Select(s => (s.Name, s.Store!));
            var accounts = PowerTracesAccounts.Pick(registered, options.ApiKeyStore, out var problem, out _);
            if (problem is not null && !string.IsNullOrWhiteSpace(options.ApiKeyStore))
            {
                PowerTracesProblems.For(services).Report("Collector", PowerTracesProblemSeverity.Warning,
                    problem + $" Only the {nameof(PowerTracesCollectorOptions.ApiKeys)} from the settings are accepted.");
            }

            return accounts;
        });
    }

    public PowerTracesCollectorOptions Options => _options;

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

    /// <summary>Network, then API key (and, for a key with settings, its site, signals and rate
    /// limit), then the store header. Null when the request may go on.</summary>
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

        // A key is needed once there's any: from the settings, or added by an admin on the dashboard.
        var stored = await StoredKeysAsync(context.RequestAborted).ConfigureAwait(false);
        var given = GivenKey(context.Request);
        var matches = false;
        if (given is not null)
        {
            var hash = Hash(given);
            if (_keyHashes.Contains(Convert.ToBase64String(hash)))
            {
                matches = true;
            }
            else if (stored?.Find(hash) is { } key)
            {
                // A frontend key is only good from its sites (see ApiKeyHosts), for what it may send.
                if (key.Frontend && !ApiKeyHosts.Allows(key.Hosts, RequestOrigin(context.Request)))
                {
                    return ((CollectorOutcome.WrongSite, "This API key can't be used from this site."), null);
                }

                if (!key.AllowsSignal(signal))
                {
                    return ((CollectorOutcome.WrongSite, $"This API key may not send {signal}."), null);
                }

                if (key.RequestsPerMinute is { } limit && !_rateLimiter.TryAcquire(key.Id, limit, out var retryAfter))
                {
                    context.Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return ((CollectorOutcome.RateLimited, $"This API key's limit of {limit} requests a minute is used up. Try again later."), null);
                }

                matches = true;
            }
        }

        if (!matches)
        {
            if (stored is null)
            {
                // The stored keys were never read: whether a key is needed, and which, isn't known yet.
                return ((CollectorOutcome.Unavailable, "The collector can't check API keys right now. Try again later."), null);
            }

            if (_keyHashes.Count > 0 || stored.Count > 0)
            {
                return ((CollectorOutcome.Unauthenticated, "A valid API key is required (x-api-key or Authorization: Bearer)."), null);
            }
        }

        var header = string.IsNullOrEmpty(_options.StoreHeader) ? null : context.Request.Headers[_options.StoreHeader].ToString();
        var stores = _stores.Select(header, out var error);
        return stores is null ? ((CollectorOutcome.BadRequest, error!), null) : (null, stores);
    }

    /// <summary>Whether a browser on <paramref name="origin"/> may send here (CORS): only when a
    /// frontend key added on the dashboard is for that site. Server keys don't open the collector
    /// to every website.</summary>
    public async Task<bool> AllowsBrowserOriginAsync(string origin, CancellationToken ct)
    {
        if (_options.DisabledReason is not null || await StoredKeysAsync(ct).ConfigureAwait(false) is not { } stored)
        {
            return false;
        }

        foreach (var key in stored.Keys)
        {
            if (key.Frontend && key.Hosts.Count > 0 && ApiKeyHosts.Allows(key.Hosts, origin))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The keys admins added on the dashboard, indexed by hash (cached by the account
    /// store); the last ones read when the database can't be reached; null when they were never
    /// read.</summary>
    private async Task<ApiKeyIndex?> StoredKeysAsync(CancellationToken ct)
    {
        if (_accounts.Value is not { } accounts)
        {
            return ApiKeyIndex.Empty;
        }

        if (_storedKeys is not null && DateTime.UtcNow < _retryStoredKeysAt)
        {
            return _storedKeys;
        }

        try
        {
            _storedKeys = await accounts.ApiKeyIndexAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not every request should wait on a database that's down: try again in a few seconds.
            _retryStoredKeysAt = DateTime.UtcNow.AddSeconds(5);
        }

        return _storedKeys;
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

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
