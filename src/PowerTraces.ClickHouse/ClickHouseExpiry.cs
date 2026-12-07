using System.Collections.Concurrent;
using System.Text.Json;
using PowerTraces.Dashboard.Query;
using PowerTraces.Storage;

namespace PowerTraces.ClickHouse;

/// <summary>Retention on ClickHouse: every row is written with the time it expires
/// (<c>ExpiresAt</c>), and each table's TTL deletes it then. This works the time out from the
/// policy saved in the Settings table and the pinned traces, both cached for a short while so
/// writing doesn't read them for every batch.
///
/// A trace's spans, its summary and its index entries in one batch share one expiry, from the
/// trace's earliest start in that batch. A log expires on its own time. Never-expiring rows get
/// <see cref="ClickHouseDb.Never"/>: retention off, a pinned trace (and its logs), an error trace
/// or error log the policy keeps.
///
/// When the policy changes, or a trace is pinned or unpinned, <see cref="ReExpireAsync"/> works
/// the expiry of the rows already stored out again, as ClickHouse mutations that run in the
/// background.</summary>
internal static class ClickHouseExpiry
{
    public const string SettingsKey = "retention";

    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly ConcurrentDictionary<string, Policy> Cache = new(StringComparer.Ordinal);

    /// <summary>The policy and pinned traces as one writer sees them.</summary>
    internal sealed record Policy(RetentionSettingsDto Settings, IReadOnlySet<string> Pinned, DateTime LoadedAt)
    {
        public DateTime TraceExpiry(string traceId, DateTime start, bool hasError) =>
            !Settings.Enabled || Pinned.Contains(traceId) || (hasError && Settings.KeepErrorTraces)
                ? ClickHouseDb.Never
                : Clamp(start, Settings.TraceRetentionDays);

        public DateTime LogExpiry(string? traceId, DateTime timestamp, int severityNumber) =>
            !Settings.Enabled
            || (!string.IsNullOrEmpty(traceId) && Pinned.Contains(traceId))
            || (severityNumber >= Retention.ErrorSeverityNumber && Settings.KeepErrorLogs)
                ? ClickHouseDb.Never
                : Clamp(timestamp, Settings.LogRetentionDays);

        private static DateTime Clamp(DateTime time, int days)
        {
            var expiry = ClickHouseDb.Seconds(time).AddDays(days);
            return expiry < DateTime.UnixEpoch ? DateTime.UnixEpoch : expiry > ClickHouseDb.Never ? ClickHouseDb.Never : expiry;
        }
    }

    private static string Key(string connectionString, string schema) => IgnoreRuleCache.KeyFor("clickhouse", connectionString, schema);

    public static async Task<Policy> GetAsync(string connectionString, string schema, CancellationToken ct)
    {
        var key = Key(connectionString, schema);
        if (Cache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.LoadedAt < CacheFor)
        {
            return cached;
        }

        var settings = await ReadSettingsAsync(connectionString, schema, ct).ConfigureAwait(false);
        var pinned = await ClickHouseDb.QueryAsync(connectionString,
            $"SELECT TraceId FROM {ClickHouseDb.Table(schema, PowerTracesSchema.PinnedTracesTable)} FINAL WHERE IsDeleted = 0",
            null, r => ClickHouseDb.String(r, 0), ct).ConfigureAwait(false);

        var policy = new Policy(settings?.Settings ?? RetentionSettingsDto.Disabled, pinned.ToHashSet(StringComparer.Ordinal), DateTime.UtcNow);
        Cache[key] = policy;
        return policy;
    }

    /// <summary>Drops this process's cached policy, after the dashboard changed it.</summary>
    public static void Invalidate(string connectionString, string schema) => Cache.TryRemove(Key(connectionString, schema), out _);

    /// <summary>The saved policy and when it was saved, or null before anyone saved one.</summary>
    public static async Task<(RetentionSettingsDto Settings, DateTime UpdatedAt)?> ReadSettingsAsync(string connectionString, string schema, CancellationToken ct)
    {
        var row = (await ClickHouseSettings.ReadAsync(connectionString, schema, SettingsKey, ct).ConfigureAwait(false));
        if (row is not { } found)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RetentionSettingsDto>(found.Value, Json) is { } settings ? (settings, found.UpdatedAt) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Works out again when stored rows expire, under <paramref name="settings"/> — for every
    /// row, or with <paramref name="traceId"/> only for that trace and its logs. Each table gets one
    /// <c>ALTER TABLE ... UPDATE ExpiresAt</c>: ClickHouse queues it and rewrites the affected parts
    /// in the background, so this returns as soon as the mutations are queued.</summary>
    public static async Task ReExpireAsync(string connectionString, string schema, RetentionSettingsDto settings, string? traceId, CancellationToken ct)
    {
        string T(string table) => ClickHouseDb.Table(schema, table);
        var never = $"toDateTime('{ClickHouseDb.Never:yyyy-MM-dd HH:mm:ss}', 'UTC')";
        var pinned = $"TraceId IN (SELECT TraceId FROM {T(PowerTracesSchema.PinnedTracesTable)} FINAL WHERE IsDeleted = 0)";
        var errorTraces = $"TraceId IN (SELECT TraceId FROM {T(PowerTracesSchema.TracesTable)} GROUP BY TraceId HAVING max(HasError) = 1)";
        var where = traceId is null ? "1" : $"TraceId = {ClickHouseDb.Literal(traceId)}";

        string TraceExpiry(string start) => settings.Enabled
            ? $"multiIf({pinned}, {never}, {(settings.KeepErrorTraces ? errorTraces : "0")}, {never}, toDateTime({start}) + toIntervalDay({settings.TraceRetentionDays}))"
            : never;

        var logExpiry = settings.Enabled
            ? $"multiIf(TraceId != '' AND {pinned}, {never}, {(settings.KeepErrorLogs ? $"SeverityNumber >= {Retention.ErrorSeverityNumber}" : "0")}, {never}, toDateTime(Timestamp) + toIntervalDay({settings.LogRetentionDays}))"
            : never;

        // The subqueries read other tables, which ClickHouse only allows in a mutation when asked;
        // and the mutations run in the background rather than holding the request.
        var mutationSettings = new Dictionary<string, object> { ["allow_nondeterministic_mutations"] = 1, ["mutations_sync"] = 0 };
        foreach (var table in new[] { PowerTracesSchema.SpansTable, PowerTracesSchema.TracesTable, ClickHouseSchemaInitializer.TraceTimesTable, PowerTracesSchema.SearchTermsTable })
        {
            await ClickHouseDb.ExecuteAsync(connectionString,
                $"ALTER TABLE {T(table)} UPDATE ExpiresAt = {TraceExpiry("StartTime")} WHERE {where}", null, ct, mutationSettings).ConfigureAwait(false);
        }

        await ClickHouseDb.ExecuteAsync(connectionString,
            $"ALTER TABLE {T(PowerTracesSchema.LogsTable)} UPDATE ExpiresAt = {logExpiry} WHERE {where}", null, ct, mutationSettings).ConfigureAwait(false);
    }
}
