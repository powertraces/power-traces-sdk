using OpenTelemetry;

namespace PowerTraces.ClickHouse;

/// <summary>Creates the library's database and tables in ClickHouse if they don't already exist.
/// Every statement is <c>IF NOT EXISTS</c>, so it's safe for several instances to run it at once.
///
/// <see cref="PowerTracesExporterOptions.Schema"/> is the ClickHouse database the tables live in
/// (<c>CREATE DATABASE IF NOT EXISTS `schema`</c>), as on MySQL.
///
/// How the tables are laid out:
/// <list type="bullet">
/// <item><b>Telemetry</b> (<c>Spans</c>, <c>Logs</c>, the <c>Traces</c> summary and the two indexes
/// beside it) is partitioned by week, never by day, so the part count stays low. Every row
/// carries an <c>ExpiresAt</c> worked out from the retention policy when it's written, and the
/// table's TTL removes it then: there's no retention sweep to run.</item>
/// <item><b>Traces</b> is an AggregatingMergeTree with one row per trace and batch, which
/// ClickHouse folds together (earliest start, latest end, any error, span count, the root span's
/// fields); reads group by trace, so they see the folded result even before a merge.</item>
/// <item><b>Small tables</b> (<c>Settings</c>, <c>IgnoreRules</c>, <c>PinnedTraces</c>) are
/// ReplacingMergeTrees with a version and a deleted flag: a change or a delete inserts a newer
/// version, and reads use <c>FINAL</c>.</item>
/// </list></summary>
public static class ClickHouseSchemaInitializer
{
    /// <summary>Trace start times by time, so a time-bounded trace list finds its traces without
    /// reading the whole <c>Traces</c> summary (which is ordered by trace id).</summary>
    internal const string TraceTimesTable = "TraceTimes";

    private static readonly SchemaInitGate Gate = new();

    public static Task EnsureCreatedAsync(string connectionString, CancellationToken ct = default)
        => EnsureCreatedAsync(connectionString, PowerTracesSchema.DefaultSchemaName, ct);

    public static Task EnsureCreatedAsync(string connectionString, string schema, CancellationToken ct = default)
    {
        PowerTracesSchema.ValidateSchemaName(schema);
        return Gate.RunOnceAsync(connectionString, schema, ct2 => EnsureCreatedCoreAsync(connectionString, schema, ct2), ct);
    }

    private static async Task EnsureCreatedCoreAsync(string connectionString, string schema, CancellationToken ct)
    {
        // The DDL shouldn't show up as traces when the host instruments its HTTP calls.
        using var _ = SuppressInstrumentationScope.Begin();

        await ClickHouseDb.ExecuteAsync(connectionString, $"CREATE DATABASE IF NOT EXISTS `{schema}`", null, ct).ConfigureAwait(false);
        foreach (var ddl in Ddl(schema))
        {
            await ClickHouseDb.ExecuteAsync(connectionString, ddl, null, ct).ConfigureAwait(false);
        }
    }

    internal static IEnumerable<string> Ddl(string schema)
    {
        string T(string table) => ClickHouseDb.Table(schema, table);

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.SpansTable)}
            (
                TraceId String CODEC(ZSTD(1)),
                SpanId String CODEC(ZSTD(1)),
                ParentSpanId String CODEC(ZSTD(1)),
                ServiceName LowCardinality(String),
                Name String CODEC(ZSTD(1)),
                Kind LowCardinality(String),
                StartTime DateTime64(6, 'UTC') CODEC(ZSTD(1)),
                EndTime Nullable(DateTime64(6, 'UTC')) CODEC(ZSTD(1)),
                Status LowCardinality(String),
                StatusMessage String CODEC(ZSTD(1)),
                HasError Bool,
                HttpStatus LowCardinality(String),
                AttributesJson String CODEC(ZSTD(3)),
                ScopeLibraryName LowCardinality(String),
                ScopeLibraryVersion LowCardinality(String),
                EventsJson String CODEC(ZSTD(3)),
                LinksJson String CODEC(ZSTD(3)),
                ExpiresAt DateTime('UTC')
            )
            ENGINE = MergeTree
            PARTITION BY toMonday(StartTime)
            ORDER BY (TraceId, SpanId)
            TTL ExpiresAt
            SETTINGS non_replicated_deduplication_window = 100
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.TracesTable)}
            (
                TraceId String,
                StartTime SimpleAggregateFunction(min, DateTime64(6, 'UTC')),
                EndTime SimpleAggregateFunction(max, DateTime64(6, 'UTC')),
                HasError SimpleAggregateFunction(max, UInt8),
                SpanCount SimpleAggregateFunction(sum, UInt64),
                Root SimpleAggregateFunction(max, String) CODEC(ZSTD(3)),
                Services SimpleAggregateFunction(groupUniqArrayArray, Array(String)),
                ExpiresAt SimpleAggregateFunction(max, DateTime('UTC'))
            )
            ENGINE = AggregatingMergeTree
            ORDER BY TraceId
            TTL ExpiresAt
            SETTINGS non_replicated_deduplication_window = 100
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(TraceTimesTable)}
            (
                StartTime DateTime64(6, 'UTC'),
                TraceId String,
                ExpiresAt DateTime('UTC')
            )
            ENGINE = MergeTree
            PARTITION BY toMonday(StartTime)
            ORDER BY (StartTime, TraceId)
            TTL ExpiresAt
            SETTINGS non_replicated_deduplication_window = 100
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.SearchTermsTable)}
            (
                Term String,
                StartTime DateTime64(6, 'UTC'),
                TraceId String,
                ExpiresAt DateTime('UTC')
            )
            ENGINE = MergeTree
            PARTITION BY toMonday(StartTime)
            ORDER BY (Term, StartTime, TraceId)
            TTL ExpiresAt
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.LogsTable)}
            (
                Id Int64,
                Timestamp DateTime64(6, 'UTC') CODEC(Delta, ZSTD(1)),
                ObservedTimestamp Nullable(DateTime64(6, 'UTC')) CODEC(ZSTD(1)),
                ServiceName LowCardinality(String),
                TraceId String CODEC(ZSTD(1)),
                SpanId String CODEC(ZSTD(1)),
                SeverityNumber UInt8,
                SeverityText LowCardinality(String),
                Body String CODEC(ZSTD(1)),
                AttributesJson String CODEC(ZSTD(3)),
                Attributes Map(LowCardinality(String), String) CODEC(ZSTD(1)),
                ScopeLibraryName LowCardinality(String),
                ScopeLibraryVersion LowCardinality(String),
                SchemaUrl LowCardinality(String),
                ExpiresAt DateTime('UTC'),
                INDEX idx_id Id TYPE minmax GRANULARITY 1,
                INDEX idx_trace_id TraceId TYPE bloom_filter(0.001) GRANULARITY 1,
                INDEX idx_body lowerUTF8(Body) TYPE ngrambf_v1(3, 65536, 3, 0) GRANULARITY 1,
                INDEX idx_attribute_keys mapKeys(Attributes) TYPE bloom_filter(0.01) GRANULARITY 1,
                INDEX idx_attribute_values mapValues(Attributes) TYPE bloom_filter(0.01) GRANULARITY 1
            )
            ENGINE = MergeTree
            PARTITION BY toMonday(Timestamp)
            ORDER BY (Timestamp, Id)
            TTL ExpiresAt
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.ResourcesTable)}
            (
                ServiceName String,
                AttributesJson String,
                SchemaUrl String,
                LastSeenAt DateTime64(3, 'UTC')
            )
            ENGINE = ReplacingMergeTree(LastSeenAt)
            ORDER BY ServiceName
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.AttributeKeysTable)}
            (
                Source LowCardinality(String),
                Key String,
                FirstSeenAt DateTime64(3, 'UTC')
            )
            ENGINE = ReplacingMergeTree
            ORDER BY (Source, Key)
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.SettingsTable)}
            (
                Key String,
                Value String,
                UpdatedAt DateTime64(3, 'UTC'),
                Version UInt64,
                IsDeleted UInt8
            )
            ENGINE = ReplacingMergeTree(Version, IsDeleted)
            ORDER BY Key
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.IgnoreRulesTable)}
            (
                Kind LowCardinality(String),
                Name String,
                Id UUID,
                CreatedAt DateTime64(3, 'UTC'),
                Version UInt64,
                IsDeleted UInt8
            )
            ENGINE = ReplacingMergeTree(Version, IsDeleted)
            ORDER BY (Kind, Name)
            """;

        yield return $"""
            CREATE TABLE IF NOT EXISTS {T(PowerTracesSchema.PinnedTracesTable)}
            (
                TraceId String,
                RootName String,
                ServiceName String,
                StartTime Nullable(DateTime64(6, 'UTC')),
                HasError Bool,
                PinnedAt DateTime64(3, 'UTC'),
                Version UInt64,
                IsDeleted UInt8
            )
            ENGINE = ReplacingMergeTree(Version, IsDeleted)
            ORDER BY TraceId
            """;
    }

    private static long _lastVersion;

    /// <summary>A version for the ReplacingMergeTree tables: the current time in ticks, and never
    /// the same twice in this process, so a later write always wins.</summary>
    internal static ulong NextVersion()
    {
        while (true)
        {
            var last = Interlocked.Read(ref _lastVersion);
            var next = Math.Max(DateTime.UtcNow.Ticks, last + 1);
            if (Interlocked.CompareExchange(ref _lastVersion, next, last) == last)
            {
                return (ulong)next;
            }
        }
    }
}
