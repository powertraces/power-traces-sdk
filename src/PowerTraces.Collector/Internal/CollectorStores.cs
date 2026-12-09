using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Accounts;
using PowerTraces.Exporters;
using PowerTraces.Storage;

namespace PowerTraces.Collector.Internal;

/// <summary>One store the collector writes to, with the state the exporter keeps per writer:
/// which traces were found to be ignored (so their later spans are dropped too) and which traces
/// already have spans stored (so they can be purged once their root turns out to be ignored); and
/// the API keys admins added to it on the dashboard, the only keys it accepts.</summary>
internal sealed class CollectorStore(string name, PowerTracesDatabaseProvider provider, IStorageWriter writer, int maxConcurrentWrites, PowerTracesAccounts? accounts)
{
    private const int RecentTraceCapacity = 10_000;

    // The keys as last read (the accounts cache them, so this reads the database at most every
    // PowerTracesAccounts.CacheFor): kept when the database can't be read for a while, so senders
    // aren't turned away because of it. Null until read once.
    private ApiKeyIndex? _keys;
    private DateTime _retryKeysAt;

    public string Name { get; } = name;
    public PowerTracesDatabaseProvider Provider { get; } = provider;
    public IStorageWriter Writer { get; } = writer;
    public SemaphoreSlim WriteSlots { get; } = new(maxConcurrentWrites, maxConcurrentWrites);
    public RecentTraceIds IgnoredTraces { get; } = new(RecentTraceCapacity);
    public RecentTraceIds TracesWithStoredChildren { get; } = new(RecentTraceCapacity);

    /// <summary>This store's API keys, indexed by hash; the last ones read when its database can't
    /// be reached; null when they were never read. Empty for a store without a Settings table.</summary>
    public async Task<ApiKeyIndex?> KeysAsync(CancellationToken ct)
    {
        if (accounts is null)
        {
            return ApiKeyIndex.Empty;
        }

        if (_keys is not null && DateTime.UtcNow < _retryKeysAt)
        {
            return _keys;
        }

        try
        {
            _keys = await accounts.ApiKeyIndexAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not every request should wait on a database that's down: try again in a few seconds.
            _retryKeysAt = DateTime.UtcNow.AddSeconds(5);
        }

        return _keys;
    }
}

/// <summary>Finds the databases the collector writes to — every one added to
/// <c>AddPowerTraces()</c>, narrowed by <see cref="PowerTracesCollectorOptions.Databases"/> — and
/// writes to them.</summary>
internal sealed class CollectorStores
{
    private const string Part = "Collector";
    private readonly PowerTracesCollectorOptions _options;
    private readonly ILogger _logger;
    private readonly Regex[] _excludePaths;
    private readonly Lazy<IReadOnlyList<CollectorStore>> _stores;
    private readonly PowerTracesProblems _problems;

    public CollectorStores(IServiceProvider services, PowerTracesCollectorOptions options, ILogger<CollectorStores> logger)
    {
        _options = options;
        _problems = PowerTracesProblems.For(services);
        _logger = logger;
        _excludePaths = options.CompileExcludePaths();
        _stores = new Lazy<IReadOnlyList<CollectorStore>>(() => Resolve(services, options));
    }

    public IReadOnlyList<CollectorStore> All => _stores.Value;

    /// <summary>The stores a request goes to: those named in the store header, or all of them.
    /// <see langword="null"/> with <paramref name="error"/> when the header names a store the
    /// collector doesn't write to.</summary>
    public IReadOnlyList<CollectorStore>? Select(string? headerValue, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(_options.StoreHeader) || string.IsNullOrWhiteSpace(headerValue))
        {
            return All;
        }

        var selected = new List<CollectorStore>();
        foreach (var name in headerValue!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var store = All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (store is null)
            {
                error = $"Unknown store \"{name}\" in {_options.StoreHeader}. This collector writes to: {string.Join(", ", All.Select(s => s.Name))}.";
                return null;
            }

            if (!selected.Contains(store))
            {
                selected.Add(store);
            }
        }

        return selected;
    }

    /// <summary>Writes to every store in <paramref name="stores"/> at once. Returns how many
    /// stores failed; the caller asks the sender to retry only when all of them did, since a
    /// retry would duplicate the data in the stores that succeeded.</summary>
    public async Task<int> WriteSpansAsync(IReadOnlyList<CollectorStore> stores, IReadOnlyList<OtlpMapper.SpanBatch> batches)
    {
        var results = await Task.WhenAll(stores.Select(store => WriteSpansAsync(store, batches))).ConfigureAwait(false);
        return results.Count(ok => !ok);
    }

    public async Task<int> WriteLogsAsync(IReadOnlyList<CollectorStore> stores, IReadOnlyList<OtlpMapper.LogBatch> batches)
    {
        var results = await Task.WhenAll(stores.Select(store => WriteLogsAsync(store, batches))).ConfigureAwait(false);
        return results.Count(ok => !ok);
    }

    private async Task<bool> WriteSpansAsync(CollectorStore store, IReadOnlyList<OtlpMapper.SpanBatch> batches)
    {
        await store.WriteSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            var rules = await LoadRulesAsync(store).ConfigureAwait(false);

            // Pass 1: roots that mark their whole trace as ignored.
            var newlyIgnored = new List<string>();
            foreach (var row in batches.SelectMany(b => b.Rows))
            {
                if (row.ParentSpanId.Length == 0 && (rules.TraceRootNames.Contains(row.Name) || IsExcludedPath(row)))
                {
                    if (!store.IgnoredTraces.Contains(row.TraceId))
                    {
                        store.IgnoredTraces.Add(row.TraceId);
                        newlyIgnored.Add(row.TraceId);
                    }
                }
            }

            // Pass 2: write what survives, per resource. Writes go out whole, even if the sender
            // has gone, so a retry can't leave half a batch behind.
            var childTraceIds = new List<string>();
            foreach (var batch in batches)
            {
                var rows = batch.Rows
                    .Where(r => !store.IgnoredTraces.Contains(r.TraceId) && !rules.SpanNames.Contains(r.Name) && !IsExcludedPath(r))
                    .ToList();
                if (rows.Count == 0)
                {
                    continue;
                }

                await store.Writer.WriteSpansAsync(rows, batch.Resource, CancellationToken.None).ConfigureAwait(false);
                childTraceIds.AddRange(rows.Where(r => r.ParentSpanId.Length > 0).Select(r => r.TraceId));
            }

            foreach (var traceId in childTraceIds)
            {
                store.TracesWithStoredChildren.Add(traceId);
            }

            _problems.Clear(PowerTracesProblems.StoreKey(store.Name));

            // Child spans usually end, and arrive, before their root: remove the ones already
            // stored for traces this request revealed as ignored.
            var toDelete = newlyIgnored.Where(store.TracesWithStoredChildren.Contains).ToList();
            if (toDelete.Count > 0)
            {
                try
                {
                    await store.Writer.DeleteTracesAsync(toDelete, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Report(store, ex, "removing ignored traces from");
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Report(store, ex, "writing spans to");
            return false;
        }
        finally
        {
            store.WriteSlots.Release();
        }
    }

    private async Task<bool> WriteLogsAsync(CollectorStore store, IReadOnlyList<OtlpMapper.LogBatch> batches)
    {
        await store.WriteSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var batch in batches)
            {
                await store.Writer.WriteLogsAsync(batch.Rows, batch.Resource, CancellationToken.None).ConfigureAwait(false);
            }

            _problems.Clear(PowerTracesProblems.StoreKey(store.Name));
            return true;
        }
        catch (Exception ex)
        {
            Report(store, ex, "writing logs to");
            return false;
        }
        finally
        {
            store.WriteSlots.Release();
        }
    }

    private async Task<IgnoreRuleSet> LoadRulesAsync(CollectorStore store)
    {
        if (!_options.ApplyIgnoreRules || store.Writer is not IIgnoreRuleSource source)
        {
            return IgnoreRuleSet.Empty;
        }

        try
        {
            return IgnoreRuleSet.From(await source.ListIgnoreRulesAsync(CancellationToken.None).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            // Can't read the rules: store everything rather than lose the batch; a real outage
            // shows up on the write itself.
            Report(store, ex, "reading ignore rules from");
            return IgnoreRuleSet.Empty;
        }
    }

    private bool IsExcludedPath(SpanRow row)
    {
        if (_excludePaths.Length == 0 || row.AttributeValues is null)
        {
            return false;
        }

        foreach (var (key, value) in row.AttributeValues)
        {
            if (key is not ("url.path" or "http.route") || string.IsNullOrEmpty(value))
            {
                continue;
            }

            foreach (var pattern in _excludePaths)
            {
                try
                {
                    if (pattern.IsMatch(value))
                    {
                        return true;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    // Too slow on this path: not a match.
                }
            }
        }

        return false;
    }

    private void Report(CollectorStore store, Exception ex, string action)
    {
        _logger.LogError(ex, "PowerTraces collector: failed {Action} store \"{Store}\".", action, store.Name);
        _problems.Report("Databases", PowerTracesProblemSeverity.Error,
            $"Store \"{store.Name}\" can't be reached: {PowerTracesConnectionStrings.SafeReason(ex, store.Provider)} (while the collector was {action} it)", PowerTracesProblems.StoreKey(store.Name));
        try
        {
            _options.OnWriteError?.Invoke(ex);
        }
        catch (Exception callbackError)
        {
            _logger.LogError(callbackError, "PowerTraces collector: OnWriteError threw.");
        }
    }

    /// <summary>The stores to write to. Problems (an unknown name, no store at all) are reported;
    /// with no store, the collector answers 503 until one is set up.</summary>
    private static IReadOnlyList<CollectorStore> Resolve(IServiceProvider services, PowerTracesCollectorOptions options)
    {
        var problems = PowerTracesProblems.For(services);
        var registered = PowerTracesDashboardSources.GetSources(services);

        var unknown = options.Databases.Where(n => !registered.Any(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Error,
                $"Collector:{nameof(PowerTracesCollectorOptions.Databases)} names {string.Join(", ", unknown.Select(n => $"\"{n}\""))}, which isn't a database that was added, so nothing " +
                $"is written there. Databases: {(registered.Count == 0 ? "none" : string.Join(", ", registered.Select(s => $"\"{s.Name}\"")))}.");
        }

        var stores = new List<CollectorStore>();
        foreach (var source in registered.Where(s => options.Databases.Count == 0 || options.Databases.Contains(s.Name, StringComparer.OrdinalIgnoreCase)))
        {
            var writer = PowerTracesDashboardSources.GetWriter(services, source.Name);
            if (writer is null)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error, $"Database \"{source.Name}\" can't be written to (it was registered without a writer), so it's skipped.");
                continue;
            }

            var accounts = PowerTracesDashboardSources.GetStore(services, source.Name) is { } store ? PowerTracesAccounts.For(store) : null;
            if (accounts is null)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Warning,
                    $"Database \"{source.Name}\" can't keep API keys (it has no Settings table), so the collector never writes to it.");
            }

            stores.Add(new CollectorStore(source.Name, source.Provider, writer, options.MaxConcurrentWritesPerStore, accounts));
        }

        if (stores.Count == 0)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Error,
                "The collector has no database to write to, so it refuses telemetry (503) until one is set up. Add one to AddPowerTraces() " +
                "(e.g. .AddSqlServer() with PowerTraces:SqlServer set), and check Collector:Databases. " +
                $"Databases: {(registered.Count == 0 ? "none" : string.Join(", ", registered.Select(s => $"{s.Name} ({s.Provider})")))}.");
        }

        return stores;
    }
}
