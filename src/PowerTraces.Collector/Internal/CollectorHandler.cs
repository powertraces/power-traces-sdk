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
    private readonly Lazy<PowerTracesAccounts?> _accounts;

    // The keys admins added on the dashboard, as last read: kept when the database can't be read
    // for a while, so senders aren't turned away because of it. Null until read once.
    private byte[][]? _storedKeyHashes;
    private DateTime _retryStoredKeysAt;

    public CollectorHandler(PowerTracesCollectorOptions options, CollectorStores stores, IServiceProvider services)
    {
        _options = options;
        _stores = stores;
        // A broken entry already turned the collector off (DisabledReason); an empty list then
        // keeps the constructor from throwing.
        _networks = options.DisabledReason is null ? new NetworkAllowList(options.AllowedNetworks) : new NetworkAllowList([]);
        _keyHashes = options.ApiKeys.Select(Hash).ToArray();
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
        var (refused, stores) = await CheckAsync(context).ConfigureAwait(false);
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
        var (refused, stores) = await CheckAsync(context).ConfigureAwait(false);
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

    /// <summary>Network, then API key, then the store header. Null when the request may go on.</summary>
    private async Task<((CollectorOutcome Outcome, string Error)? Refused, IReadOnlyList<CollectorStore>? Stores)> CheckAsync(HttpContext context)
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
        var stored = await StoredKeyHashesAsync(context.RequestAborted).ConfigureAwait(false);
        var given = GivenKey(context.Request);
        var matches = given is not null && (Matches(given, _keyHashes) | (stored is not null && Matches(given, stored)));
        if (!matches)
        {
            if (stored is null)
            {
                // The stored keys were never read: whether a key is needed, and which, isn't known yet.
                return ((CollectorOutcome.Unavailable, "The collector can't check API keys right now. Try again later."), null);
            }

            if (_keyHashes.Length > 0 || stored.Length > 0)
            {
                return ((CollectorOutcome.Unauthenticated, "A valid API key is required (x-api-key or Authorization: Bearer)."), null);
            }
        }

        var header = string.IsNullOrEmpty(_options.StoreHeader) ? null : context.Request.Headers[_options.StoreHeader].ToString();
        var stores = _stores.Select(header, out var error);
        return stores is null ? ((CollectorOutcome.BadRequest, error!), null) : (null, stores);
    }

    /// <summary>Hashes of the keys admins added on the dashboard (cached by the account store); the
    /// last ones read when the database can't be reached; null when they were never read.</summary>
    private async Task<byte[][]?> StoredKeyHashesAsync(CancellationToken ct)
    {
        if (_accounts.Value is not { } accounts)
        {
            return [];
        }

        if (_storedKeyHashes is not null && DateTime.UtcNow < _retryStoredKeysAt)
        {
            return _storedKeyHashes;
        }

        try
        {
            _storedKeyHashes = (await accounts.ApiKeyHashesAsync(ct).ConfigureAwait(false)).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not every request should wait on a database that's down: try again in a few seconds.
            _retryStoredKeysAt = DateTime.UtcNow.AddSeconds(5);
        }

        return _storedKeyHashes;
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

    private static bool Matches(string key, byte[][] hashes)
    {
        // Every key is compared, in constant time, so timing reveals nothing.
        var given = Hash(key);
        var match = false;
        foreach (var expected in hashes)
        {
            match |= CryptographicOperations.FixedTimeEquals(given, expected);
        }

        return match;
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
