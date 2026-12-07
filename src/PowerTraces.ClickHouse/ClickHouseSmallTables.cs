using System.Collections.Concurrent;
using PowerTraces.Dashboard.Query;
using PowerTraces.Storage;
using PowerTraces.Storage.Sql;

namespace PowerTraces.ClickHouse;

/// <summary>The Settings table: one ReplacingMergeTree row per key, read with <c>FINAL</c>.</summary>
internal static class ClickHouseSettings
{
    public static async Task<(string Value, DateTime UpdatedAt)?> ReadAsync(string connectionString, string schema, string key, CancellationToken ct)
    {
        var sql = new ClickHouseSql();
        sql.Append($"SELECT Value, toUnixTimestamp64Micro(UpdatedAt) FROM {ClickHouseDb.Table(schema, PowerTracesSchema.SettingsTable)} FINAL WHERE Key = {sql.String(key)} AND IsDeleted = 0 LIMIT 1");
        var rows = await ClickHouseDb.QueryAsync(connectionString, sql, r => (ClickHouseDb.String(r, 0), ClickHouseDb.Time(r, 1)), ct).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task WriteAsync(string connectionString, string schema, string key, string value, CancellationToken ct) =>
        ClickHouseDb.InsertAsync(connectionString, ClickHouseDb.Table(schema, PowerTracesSchema.SettingsTable),
            ["Key", "Value", "UpdatedAt", "Version", "IsDeleted"],
            [[key, value, DateTime.UtcNow, ClickHouseSchemaInitializer.NextVersion(), (byte)0]], ct);
}

/// <summary>Reads/edits the ignore rules through <see cref="IgnoreRuleCache"/> — shared by the
/// writer (which applies them) and the dashboard store (which edits them). The table is ordered by
/// (kind, name), so a rule added twice is one row; a delete inserts a newer, deleted version.</summary>
internal static class ClickHouseIgnoreRules
{
    private static string CacheKey(string connectionString, string schema) => IgnoreRuleCache.KeyFor("clickhouse", connectionString, schema);

    private static string Table(string schema) => ClickHouseDb.Table(schema, PowerTracesSchema.IgnoreRulesTable);

    private static readonly string[] Columns = ["Kind", "Name", "Id", "CreatedAt", "Version", "IsDeleted"];

    public static Task<IReadOnlyList<IgnoreRuleDto>> ListAsync(string connectionString, string schema, CancellationToken ct) =>
        IgnoreRuleCache.GetAsync(CacheKey(connectionString, schema), async loadCt =>
            (IReadOnlyList<IgnoreRuleDto>)await ReadAsync(connectionString, schema, null, loadCt).ConfigureAwait(false), ct);

    public static async Task AddAsync(string connectionString, string schema, IgnoreRuleKind kind, string name, CancellationToken ct)
    {
        var kindText = kind.ToString().ToLowerInvariant();
        var existing = await ReadAsync(connectionString, schema, null, ct).ConfigureAwait(false);
        if (!existing.Any(r => r.Kind == kindText && r.Name == name))
        {
            await ClickHouseDb.InsertAsync(connectionString, Table(schema), Columns,
                [[kindText, name, Guid.NewGuid(), DateTime.UtcNow, ClickHouseSchemaInitializer.NextVersion(), (byte)0]], ct).ConfigureAwait(false);
        }

        IgnoreRuleCache.Invalidate(CacheKey(connectionString, schema));
    }

    public static async Task DeleteAsync(string connectionString, string schema, Guid id, CancellationToken ct)
    {
        foreach (var rule in await ReadAsync(connectionString, schema, id, ct).ConfigureAwait(false))
        {
            await ClickHouseDb.InsertAsync(connectionString, Table(schema), Columns,
                [[rule.Kind, rule.Name, rule.Id, rule.CreatedAt, ClickHouseSchemaInitializer.NextVersion(), (byte)1]], ct).ConfigureAwait(false);
        }

        IgnoreRuleCache.Invalidate(CacheKey(connectionString, schema));
    }

    private static Task<List<IgnoreRuleDto>> ReadAsync(string connectionString, string schema, Guid? id, CancellationToken ct)
    {
        var sql = new ClickHouseSql($"SELECT Id, Kind, Name, toUnixTimestamp64Micro(CreatedAt) FROM {Table(schema)} FINAL WHERE IsDeleted = 0");
        if (id is { } value)
        {
            sql.Append($" AND Id = {sql.Bind("UUID", value)}");
        }

        sql.Append(" ORDER BY CreatedAt DESC");
        return ClickHouseDb.QueryAsync(connectionString, sql,
            r => new IgnoreRuleDto(Guid.Parse(ClickHouseDb.String(r, 0)), ClickHouseDb.String(r, 1), ClickHouseDb.String(r, 2), ClickHouseDb.Time(r, 3)), ct);
    }
}

/// <summary>The AttributeKeys and Resources tables: what the attribute picker and the service
/// filter list. The writer records a key or service the first time this process sees it; the
/// tables are ReplacingMergeTrees, so recording one twice (another process, a restart) leaves one
/// row once merged, and reads use <c>DISTINCT</c> or <c>FINAL</c> anyway.</summary>
internal static class ClickHouseCatalog
{
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> Known = new(StringComparer.Ordinal);

    private static ConcurrentDictionary<string, byte> KnownFor(string connectionString, string schema) =>
        Known.GetOrAdd(IgnoreRuleCache.KeyFor("clickhouse", connectionString, schema), static _ => new(StringComparer.Ordinal));

    public static async Task RecordKeysAsync(string connectionString, string schema, AttributeScope scope, IEnumerable<string> keys, CancellationToken ct)
    {
        var source = SqlAttributeKeys.SourceOf(scope);
        var known = KnownFor(connectionString, schema);
        var fresh = keys
            .Select(k => AttributeText.Truncate(k, AttributeText.MaxKeyLength))
            .Distinct(StringComparer.Ordinal)
            .Where(k => !known.ContainsKey($"k:{source}:{k}"))
            .ToList();
        if (fresh.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        await ClickHouseDb.InsertAsync(connectionString, ClickHouseDb.Table(schema, PowerTracesSchema.AttributeKeysTable),
            ["Source", "Key", "FirstSeenAt"], fresh.Select(k => new object?[] { source, k, now }), ct).ConfigureAwait(false);
        foreach (var key in fresh)
        {
            known.TryAdd($"k:{source}:{key}", 0);
        }
    }

    public static async Task RecordServiceAsync(string connectionString, string schema, ResourceInfo resource, CancellationToken ct)
    {
        var name = resource.ServiceName ?? "";
        var known = KnownFor(connectionString, schema);
        if (known.ContainsKey("s:" + name))
        {
            return;
        }

        await ClickHouseDb.InsertAsync(connectionString, ClickHouseDb.Table(schema, PowerTracesSchema.ResourcesTable),
            ["ServiceName", "AttributesJson", "SchemaUrl", "LastSeenAt"],
            [[name, resource.AttributesJson, resource.SchemaUrl ?? "", DateTime.UtcNow]], ct).ConfigureAwait(false);
        known.TryAdd("s:" + name, 0);
    }
}
