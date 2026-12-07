using OpenTelemetry;
using PowerTraces.Dashboard.Query;
using PowerTraces.Search;
using PowerTraces.Storage;

namespace PowerTraces.ClickHouse;

/// <summary>Writes batches of spans/logs to ClickHouse: makes sure the tables exist (once,
/// lazily), then bulk-inserts in ClickHouse's binary row format. A span batch is four inserts —
/// the spans, one summary row per trace (folded into the trace's other rows by the
/// AggregatingMergeTree), the traces' start times and their search terms — with nothing read back
/// first. Every row carries the time it expires (see <see cref="ClickHouseExpiry"/>). One instance
/// is shared by both exporters for a given options instance.</summary>
public sealed class ClickHouseStorageWriter(PowerTracesExporterOptions options) : IStorageWriter, IIgnoreRuleSource
{
    private static readonly string[] SpanColumns =
    [
        "TraceId", "SpanId", "ParentSpanId", "ServiceName", "Name", "Kind", "StartTime", "EndTime", "Status", "StatusMessage",
        "HasError", "HttpStatus", "AttributesJson", "ScopeLibraryName", "ScopeLibraryVersion", "EventsJson", "LinksJson", "ExpiresAt",
    ];

    private static readonly string[] TraceColumns = ["TraceId", "StartTime", "EndTime", "HasError", "SpanCount", "Root", "Services", "ExpiresAt"];

    private static readonly string[] TraceTimeColumns = ["StartTime", "TraceId", "ExpiresAt"];

    private static readonly string[] TermColumns = ["Term", "StartTime", "TraceId", "ExpiresAt"];

    private static readonly string[] LogColumns =
    [
        "Id", "Timestamp", "ObservedTimestamp", "ServiceName", "TraceId", "SpanId", "SeverityNumber", "SeverityText", "Body",
        "AttributesJson", "Attributes", "ScopeLibraryName", "ScopeLibraryVersion", "SchemaUrl", "ExpiresAt",
    ];

    private string Table(string table) => ClickHouseDb.Table(options.Schema, table);

    public Task EnsureSchemaAsync(CancellationToken ct) =>
        ClickHouseSchemaInitializer.EnsureCreatedAsync(options.ConnectionString, options.Schema, ct);

    public async Task<IReadOnlyList<IgnoreRuleDto>> ListIgnoreRulesAsync(CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        return await ClickHouseIgnoreRules.ListAsync(options.ConnectionString, options.Schema, ct).ConfigureAwait(false);
    }

    /// <summary>Lightweight deletes (<c>DELETE FROM</c>): the rows disappear from reads at once and
    /// from disk at the next merge.</summary>
    public async Task DeleteTracesAsync(IReadOnlyCollection<string> traceIds, CancellationToken ct)
    {
        if (traceIds.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        using var _ = SuppressInstrumentationScope.Begin();
        foreach (var chunk in traceIds.Distinct(StringComparer.Ordinal).Chunk(500))
        {
            var list = string.Join(", ", chunk.Select(ClickHouseDb.Literal));
            foreach (var table in new[] { PowerTracesSchema.SpansTable, PowerTracesSchema.TracesTable, ClickHouseSchemaInitializer.TraceTimesTable, PowerTracesSchema.SearchTermsTable })
            {
                await ClickHouseDb.ExecuteAsync(options.ConnectionString, $"DELETE FROM {Table(table)} WHERE TraceId IN ({list})", null, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task WriteSpansAsync(IReadOnlyList<SpanRow> rows, ResourceInfo resource, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        using var _ = SuppressInstrumentationScope.Begin();
        using var timeout = CreateTimeoutSource(ct);
        var innerCt = timeout.Token;
        var cs = options.ConnectionString;

        var policy = await ClickHouseExpiry.GetAsync(cs, options.Schema, innerCt).ConfigureAwait(false);
        var summaries = TraceSummary.FromBatch(rows, resource);
        var expiries = summaries.ToDictionary(
            s => s.TraceId,
            s => policy.TraceExpiry(s.TraceId, s.StartTime, s.HasError),
            StringComparer.Ordinal);
        var service = resource.ServiceName ?? "";

        await ClickHouseDb.InsertAsync(cs, Table(PowerTracesSchema.SpansTable), SpanColumns, rows.Select(r => new object?[]
        {
            r.TraceId, r.SpanId, r.ParentSpanId, service, r.Name, r.Kind ?? "",
            ClickHouseDb.Utc(r.StartTime), r.EndTime is { } end ? ClickHouseDb.Utc(end) : null,
            r.Status ?? "", r.StatusMessage ?? "", r.HasError, r.HttpStatus ?? "", r.AttributesJson,
            r.ScopeLibraryName ?? "", r.ScopeLibraryVersion ?? "", r.EventsJson, r.LinksJson, expiries[r.TraceId],
        }), innerCt).ConfigureAwait(false);

        string[] services = service.Length == 0 ? [] : [service];
        await ClickHouseDb.InsertAsync(cs, Table(PowerTracesSchema.TracesTable), TraceColumns, summaries.Select(s => new object?[]
        {
            s.TraceId, ClickHouseDb.Utc(s.StartTime), ClickHouseDb.Utc(s.EndTime), (byte)(s.HasError ? 1 : 0), (ulong)s.SpanCount,
            ClickHouseTraceRoot.Encode(s), services, expiries[s.TraceId],
        }), innerCt).ConfigureAwait(false);

        await ClickHouseDb.InsertAsync(cs, Table(ClickHouseSchemaInitializer.TraceTimesTable), TraceTimeColumns, summaries.Select(s => new object?[]
        {
            ClickHouseDb.Utc(s.StartTime), s.TraceId, expiries[s.TraceId],
        }), innerCt).ConfigureAwait(false);

        var terms = SearchTerms.FromBatch(rows)
            .SelectMany(t => t.Terms.Select(term => new object?[] { term, ClickHouseDb.Utc(t.StartTime), t.TraceId, expiries[t.TraceId] }))
            .ToList();
        if (terms.Count > 0)
        {
            await ClickHouseDb.InsertAsync(cs, Table(PowerTracesSchema.SearchTermsTable), TermColumns, terms, innerCt).ConfigureAwait(false);
        }

        await ClickHouseCatalog.RecordServiceAsync(cs, options.Schema, resource, innerCt).ConfigureAwait(false);
        await ClickHouseCatalog.RecordKeysAsync(cs, options.Schema, AttributeScope.Traces, SearchTerms.FieldKeys(rows), innerCt).ConfigureAwait(false);
    }

    public async Task WriteLogsAsync(IReadOnlyList<LogRow> rows, ResourceInfo resource, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        using var _ = SuppressInstrumentationScope.Begin();
        using var timeout = CreateTimeoutSource(ct);
        var innerCt = timeout.Token;
        var cs = options.ConnectionString;

        var policy = await ClickHouseExpiry.GetAsync(cs, options.Schema, innerCt).ConfigureAwait(false);
        var ids = ClickHouseLogIds.Next(rows.Count);
        var service = resource.ServiceName ?? "";
        var keys = new HashSet<string>(StringComparer.Ordinal);

        var values = new List<object?[]>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in AttributeText.ValuesOf(r))
            {
                attributes.TryAdd(pair.Key, pair.Value);
                keys.Add(pair.Key);
            }

            values.Add(
            [
                ids[i], ClickHouseDb.Utc(r.Timestamp), r.ObservedTimestamp is { } observed ? ClickHouseDb.Utc(observed) : null,
                service, r.TraceId ?? "", r.SpanId ?? "", (byte)Math.Clamp(r.SeverityNumber, 0, 255), r.SeverityText ?? "", r.Body ?? "",
                r.AttributesJson, attributes, r.ScopeLibraryName ?? "", r.ScopeLibraryVersion ?? "", r.SchemaUrl ?? "",
                policy.LogExpiry(r.TraceId, r.Timestamp, r.SeverityNumber),
            ]);
        }

        await ClickHouseDb.InsertAsync(cs, Table(PowerTracesSchema.LogsTable), LogColumns, values, innerCt).ConfigureAwait(false);

        await ClickHouseCatalog.RecordServiceAsync(cs, options.Schema, resource, innerCt).ConfigureAwait(false);
        await ClickHouseCatalog.RecordKeysAsync(cs, options.Schema, AttributeScope.Logs, keys, innerCt).ConfigureAwait(false);
    }

    private CancellationTokenSource CreateTimeoutSource(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(options.CommandTimeoutSeconds));
        return cts;
    }
}
