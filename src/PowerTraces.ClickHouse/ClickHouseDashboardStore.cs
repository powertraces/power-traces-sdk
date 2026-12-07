using System.Data.Common;
using System.Text;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Query;
using PowerTraces.Search;
using PowerTraces.Storage.Sql;

namespace PowerTraces.ClickHouse;

/// <summary>Reads the dashboard's data from ClickHouse.
///
/// The trace list reads the <c>Traces</c> summary grouped by trace (which folds the rows each batch
/// added, merged or not). A time range is found through <c>TraceTimes</c> (ordered by start time),
/// search text and field filters through <c>SearchTerms</c> (ordered by term) — the same index
/// terms, built by the same code, as on every other provider, so a search finds the same traces.
/// Logs are ordered by time, and text searches use an n-gram index on the lowercased body.</summary>
public sealed partial class ClickHouseDashboardStore(PowerTracesDashboardOptions options) : IDashboardStore, IIgnoreRuleStore
{
    private const int SummaryListSize = 20;
    private const int FieldValueScanLimit = 5_000;
    private const int FieldValueCount = 20;

    private readonly AttributeKeyCache _traceAttributeKeyCache = new(TimeSpan.FromSeconds(30));
    private readonly AttributeKeyCache _logAttributeKeyCache = new(TimeSpan.FromSeconds(30));

    private string Cs => options.ConnectionString;

    private string Table(string table) => ClickHouseDb.Table(options.Schema, table);

    public Task EnsureSchemaAsync(CancellationToken ct) =>
        ClickHouseSchemaInitializer.EnsureCreatedAsync(options.ConnectionString, options.Schema, ct);

    // ---------------------------------------------------------------- traces

    /// <summary>The original trace list query, kept for callers of the interface: it runs as a
    /// <see cref="SearchTracesAsync"/>.</summary>
    public Task<PagedResult<TraceListItemDto>> ListTracesAsync(
        DateTime? from, DateTime? to, string? service, bool? hasError, string? search,
        IReadOnlyList<AttributeFilter>? attributeFilters, int page, int pageSize, CancellationToken ct) =>
        SearchTracesAsync(new TraceSearchQuery
        {
            From = from,
            To = to,
            Services = string.IsNullOrWhiteSpace(service) ? null : [service],
            HasError = hasError,
            Text = search,
            Filters = attributeFilters?.Select(f => new FieldFilter(f.Key, f.Value, f.Contains ? FieldMatch.HasWord : FieldMatch.Equals)).ToList(),
            Page = page,
            PageSize = pageSize,
        }, ct);

    public Task<PagedResult<TraceListItemDto>> SearchTracesAsync(TraceSearchQuery query, CancellationToken ct) =>
        SearchTracesCoreAsync(query, countTotal: true, ct);

    private async Task<PagedResult<TraceListItemDto>> SearchTracesCoreAsync(TraceSearchQuery query, bool countTotal, CancellationToken ct)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 500);
        var plan = TraceSearchPlan.Build(query);
        if (plan.MatchesNothing)
        {
            return new PagedResult<TraceListItemDto>([], 0, page, pageSize);
        }

        var (total, capped) = (0, false);
        if (countTotal)
        {
            var count = new ClickHouseSql();
            var traces = TraceQuery(count, query, plan, facets: false);
            count.Append($"SELECT count() FROM (SELECT 1 FROM ({traces}) LIMIT {PagedResult<object>.CountLimit + 1})");
            (total, capped) = Capped(await ScalarAsync(count, ct).ConfigureAwait(false));
        }

        var sql = new ClickHouseSql();
        var source = TraceQuery(sql, query, plan, facets: false);
        sql.Append($"""
            SELECT TraceId, toUnixTimestamp64Micro(TStart), toUnixTimestamp64Micro(TEnd), TError, TSpans, TRoot
            FROM ({source})
            ORDER BY TStart DESC, TraceId
            LIMIT {pageSize} OFFSET {(long)(page - 1) * pageSize}
            """);
        var items = await ClickHouseDb.QueryAsync(Cs, sql, ReadTraceItem, ct).ConfigureAwait(false);

        if (items.Count > 0 && (plan.Words.Count > 0 || plan.Filters.Count > 0))
        {
            var spans = await LoadSpanFieldsAsync(items.Select(i => i.TraceId).ToList(), ct).ConfigureAwait(false);
            items = items.Select(item => spans.TryGetValue(item.TraceId, out var list)
                ? item with { Match = TraceMatchFinder.Find(plan, list.SelectMany(s => SearchTerms.Fields(s.Name, s.StatusMessage, s.AttributesJson, s.EventsJson))) }
                : item).ToList();
        }

        return new PagedResult<TraceListItemDto>(items, countTotal ? total : items.Count, page, pageSize, capped);
    }

    private static TraceListItemDto ReadTraceItem(DbDataReader r)
    {
        var start = ClickHouseDb.Time(r, 1);
        var end = ClickHouseDb.Time(r, 2);
        var (rootName, serviceName, attributes) = ClickHouseTraceRoot.Decode(ClickHouseDb.Text(r, 5));
        return new TraceListItemDto(
            ClickHouseDb.String(r, 0), rootName, serviceName, start,
            (long)(end - start).TotalMilliseconds, ClickHouseDb.Bool(r, 3), ClickHouseDb.Int(r, 4),
            JsonAttributes.Parse(attributes));
    }

    public async Task<TraceFacetsDto> GetTraceFacetsAsync(TraceSearchQuery query, CancellationToken ct)
    {
        var plan = TraceSearchPlan.Build(query);
        if (plan.MatchesNothing)
        {
            return new TraceFacetsDto([], 0, 0, false);
        }

        var sql = new ClickHouseSql();
        var source = TraceQuery(sql, query, plan, facets: true);
        sql.Append($"""
            SELECT Endpoint, TError, count()
            FROM (SELECT {ClickHouseTraceRoot.NameSql("TRoot")} AS Endpoint, TError FROM ({source}) ORDER BY TStart DESC LIMIT {TraceFacets.SampleSize})
            GROUP BY Endpoint, TError
            """);
        var groups = await ClickHouseDb.QueryAsync(Cs, sql, r => (Name: ClickHouseDb.String(r, 0), Error: ClickHouseDb.Bool(r, 1), Count: ClickHouseDb.Int(r, 2)), ct).ConfigureAwait(false);

        var endpoints = new Dictionary<string, int>(StringComparer.Ordinal);
        int errors = 0, ok = 0;
        foreach (var (name, error, count) in groups)
        {
            endpoints[name] = endpoints.GetValueOrDefault(name) + count;
            if (error)
            {
                errors += count;
            }
            else
            {
                ok += count;
            }
        }

        return new TraceFacetsDto(
            endpoints.OrderByDescending(e => e.Value).ThenBy(e => e.Key, StringComparer.Ordinal)
                .Take(TraceFacets.MaxEndpoints).Select(e => new FacetValueDto(e.Key, e.Value)).ToList(),
            errors, ok, errors + ok >= TraceFacets.SampleSize);
    }

    public async Task<IReadOnlyList<FacetValueDto>> ListFieldValuesAsync(string key, string? prefix, DateTime since, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return [];
        }

        var low = SearchTerms.Attribute(key.Trim(), prefix ?? "");
        var valueStart = SearchTerms.Attribute(key.Trim(), "").Length;
        var sql = new ClickHouseSql();
        sql.Append($"""
            SELECT Term, count() AS c
            FROM (SELECT Term FROM {Table(PowerTracesSchema.SearchTermsTable)}
                  WHERE Term >= {sql.String(low)} AND Term < {sql.String(SearchTerms.PrefixUpperBound(low))} AND StartTime >= {sql.Time(since)}
                  LIMIT {FieldValueScanLimit})
            GROUP BY Term
            ORDER BY c DESC, Term
            LIMIT {FieldValueCount}
            """);
        var groups = await ClickHouseDb.QueryAsync(Cs, sql, r => (Term: ClickHouseDb.String(r, 0), Count: ClickHouseDb.Int(r, 1)), ct).ConfigureAwait(false);
        return groups
            .Where(g => g.Term.Length > valueStart)
            .Select(g => new FacetValueDto(g.Term[valueStart..], g.Count))
            .ToList();
    }

    /// <summary>The query's matching traces as a subquery with one row per trace: <c>TraceId</c>,
    /// <c>TStart</c>, <c>TEnd</c>, <c>TError</c>, <c>TSpans</c>, <c>TRoot</c>, <c>TServices</c>.
    /// Conditions that pick whole traces (time range, trace id, index terms) narrow the summary rows
    /// before they're grouped; conditions on the folded values (start, error, endpoint, duration,
    /// services) apply after. With <paramref name="facets"/>, the endpoint and status filters are
    /// left out. <paramref name="toExclusive"/> makes <see cref="TraceSearchQuery.To"/> an open
    /// end, for the overview's buckets.</summary>
    private string TraceQuery(ClickHouseSql sql, TraceSearchQuery query, TraceSearchPlan plan, bool facets, bool toExclusive = false)
    {
        var pre = new StringBuilder();
        var post = new StringBuilder();
        var toOp = toExclusive ? "<" : "<=";

        if (query.From is { } from)
        {
            var fromSql = sql.Time(from);
            var toSql = query.To is { } upper ? sql.Time(upper) : null;
            pre.Append($" AND TraceId IN (SELECT TraceId FROM {Table(ClickHouseSchemaInitializer.TraceTimesTable)} WHERE StartTime >= {fromSql}{(toSql is null ? "" : $" AND StartTime {toOp} {toSql}")})");
            post.Append($" AND TStart >= {fromSql}");
            if (toSql is not null)
            {
                post.Append($" AND TStart {toOp} {toSql}");
            }
        }
        else if (query.To is { } to)
        {
            post.Append($" AND TStart {toOp} {sql.Time(to)}");
        }

        if (plan.TraceId is { } traceId)
        {
            pre.Append($" AND TraceId = {sql.String(traceId)}");
        }

        // Every index entry of a trace is at or after the trace's start, so the range's start also
        // bounds the index range: the lookup reads only the window's entries.
        var since = query.From is { } termsFrom ? $" AND StartTime >= {sql.Time(termsFrom)}" : "";
        var terms = Table(PowerTracesSchema.SearchTermsTable);
        foreach (var group in plan.Required)
        {
            var lookups = string.Join(" OR ", group.Select(lookup => TermPredicate(sql, lookup)));
            pre.Append($" AND TraceId IN (SELECT TraceId FROM {terms} WHERE ({lookups}){since})");
        }

        foreach (var lookup in plan.Excluded)
        {
            pre.Append($" AND TraceId NOT IN (SELECT TraceId FROM {terms} WHERE {TermPredicate(sql, lookup)}{since})");
        }

        if (!facets && query.HasError is { } hasError)
        {
            post.Append($" AND TError = {(hasError ? 1 : 0)}");
        }

        if (!facets && query.Endpoints is { Count: > 0 } endpoints)
        {
            post.Append($" AND has({sql.Strings(endpoints)}, {ClickHouseTraceRoot.NameSql("TRoot")})");
        }

        const string Duration = "intDiv(toUnixTimestamp64Micro(TEnd) - toUnixTimestamp64Micro(TStart), 1000)";
        if (query.MinDurationMs is { } min)
        {
            post.Append($" AND {Duration} >= {sql.Int64(min)}");
        }

        if (query.MaxDurationMs is { } max)
        {
            post.Append($" AND {Duration} <= {sql.Int64(max)}");
        }

        if (query.Services is { Count: > 0 } services)
        {
            post.Append($" AND hasAny(TServices, {sql.Strings(services)})");
        }

        return $"""
            SELECT TraceId, TStart, TEnd, TError, TSpans, TRoot, TServices
            FROM (
                SELECT TraceId, min(StartTime) AS TStart, max(EndTime) AS TEnd, max(HasError) AS TError,
                       sum(SpanCount) AS TSpans, max(Root) AS TRoot, groupUniqArrayArray(Services) AS TServices
                FROM {Table(PowerTracesSchema.TracesTable)}
                WHERE 1{pre}
                GROUP BY TraceId
            )
            WHERE 1{post}
            """;
    }

    /// <summary>An exact term, or a prefix as a range on the term — both a range of the
    /// SearchTerms table's order.</summary>
    private static string TermPredicate(ClickHouseSql sql, TermLookup lookup) => lookup.Prefix
        ? $"(Term >= {sql.String(lookup.Term)} AND Term < {sql.String(SearchTerms.PrefixUpperBound(lookup.Term))})"
        : $"Term = {sql.String(lookup.Term)}";

    public async Task<TraceDetailDto?> GetTraceAsync(string traceId, CancellationToken ct)
    {
        traceId = traceId.Trim().ToLowerInvariant();
        var sql = new ClickHouseSql();
        sql.Append($"""
            SELECT SpanId, ParentSpanId, Name, ServiceName, Kind, toUnixTimestamp64Micro(StartTime), toUnixTimestamp64Micro(EndTime),
                   Status, StatusMessage, HasError, HttpStatus, AttributesJson, EventsJson, LinksJson
            FROM {Table(PowerTracesSchema.SpansTable)}
            WHERE TraceId = {sql.String(traceId)}
            ORDER BY StartTime
            LIMIT 1 BY SpanId
            """);
        var spans = await ClickHouseDb.QueryAsync(Cs, sql, r =>
        {
            var start = ClickHouseDb.Time(r, 5);
            var end = ClickHouseDb.OptionalTime(r, 6);
            return new SpanDto(
                ClickHouseDb.String(r, 0), ClickHouseDb.String(r, 1), ClickHouseDb.String(r, 2), ClickHouseDb.Text(r, 3), ClickHouseDb.Text(r, 4),
                start, end, (long)((end ?? start) - start).TotalMilliseconds,
                ClickHouseDb.Text(r, 7), ClickHouseDb.Text(r, 8), ClickHouseDb.Bool(r, 9), ClickHouseDb.Text(r, 10),
                JsonAttributes.Parse(ClickHouseDb.String(r, 11)),
                JsonAttributes.ParseList<SpanEventDto>(ClickHouseDb.String(r, 12)),
                JsonAttributes.ParseList<SpanLinkDto>(ClickHouseDb.String(r, 13)));
        }, ct).ConfigureAwait(false);

        return TraceDetails.Build(traceId, spans);
    }

    private async Task<Dictionary<string, List<(string Name, string? StatusMessage, string? AttributesJson, string? EventsJson)>>> LoadSpanFieldsAsync(
        IReadOnlyList<string> traceIds, CancellationToken ct)
    {
        var sql = new ClickHouseSql();
        // Root spans first, then by start time: the explanation prefers the request itself.
        sql.Append($"""
            SELECT TraceId, Name, StatusMessage, AttributesJson, EventsJson, SpanId
            FROM {Table(PowerTracesSchema.SpansTable)}
            WHERE TraceId IN (SELECT arrayJoin({sql.Strings(traceIds)}))
            ORDER BY TraceId, ParentSpanId != '', StartTime
            LIMIT 1 BY TraceId, SpanId
            """);
        var rows = await ClickHouseDb.QueryAsync(Cs, sql, r => (
            TraceId: ClickHouseDb.String(r, 0), Name: ClickHouseDb.String(r, 1), StatusMessage: ClickHouseDb.Text(r, 2),
            AttributesJson: (string?)ClickHouseDb.String(r, 3), EventsJson: (string?)ClickHouseDb.String(r, 4)), ct).ConfigureAwait(false);

        return rows
            .GroupBy(r => r.TraceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => (r.Name, r.StatusMessage, r.AttributesJson, r.EventsJson)).ToList(), StringComparer.Ordinal);
    }

    // ---------------------------------------------------------------- logs

    public Task<PagedResult<LogListItemDto>> ListLogsAsync(
        DateTime? from, DateTime? to, string? service, int? severity, string? search,
        IReadOnlyList<AttributeFilter>? attributeFilters, int page, int pageSize, CancellationToken ct) =>
        SearchLogsCoreAsync(LogSearchQuery.FromLegacy(from, to, service, severity, search, attributeFilters, page, pageSize), countTotal: true, ct);

    public Task<PagedResult<LogListItemDto>> SearchLogsAsync(LogSearchQuery query, CancellationToken ct) =>
        SearchLogsCoreAsync(query, countTotal: true, ct);

    private async Task<PagedResult<LogListItemDto>> SearchLogsCoreAsync(LogSearchQuery query, bool countTotal, CancellationToken ct)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 500);

        var (total, capped) = (0, false);
        if (countTotal)
        {
            var count = new ClickHouseSql();
            var where = LogWhere(count, query, withSeverities: true, withServices: true);
            count.Append($"SELECT count() FROM (SELECT 1 FROM {Table(PowerTracesSchema.LogsTable)} WHERE {where} LIMIT {PagedResult<object>.CountLimit + 1})");
            (total, capped) = Capped(await ScalarAsync(count, ct).ConfigureAwait(false));
        }

        var sql = new ClickHouseSql();
        var filter = LogWhere(sql, query, withSeverities: true, withServices: true);
        sql.Append($"""
            SELECT Id, toUnixTimestamp64Micro(Timestamp), SeverityNumber, SeverityText, Body, ServiceName, TraceId, SpanId, AttributesJson
            FROM {Table(PowerTracesSchema.LogsTable)}
            WHERE {filter}
            ORDER BY Timestamp DESC, Id DESC
            LIMIT {pageSize} OFFSET {(long)(page - 1) * pageSize}
            """);
        var items = await ClickHouseDb.QueryAsync(Cs, sql, r => new LogListItemDto(
            ClickHouseDb.Long(r, 0), ClickHouseDb.Time(r, 1), ClickHouseDb.Int(r, 2), ClickHouseDb.Text(r, 3), ClickHouseDb.Text(r, 4),
            ClickHouseDb.Text(r, 5), ClickHouseDb.Text(r, 6), ClickHouseDb.Text(r, 7), JsonAttributes.Parse(ClickHouseDb.String(r, 8))), ct).ConfigureAwait(false);

        return new PagedResult<LogListItemDto>(items, countTotal ? total : items.Count, page, pageSize, capped);
    }

    /// <summary>Severity and service counts over the newest <see cref="LogFacets.SampleSize"/>
    /// matches — each with the query's own severity (or service) selection left out.</summary>
    public async Task<LogFacetsDto> GetLogFacetsAsync(LogSearchQuery query, CancellationToken ct)
    {
        var logs = Table(PowerTracesSchema.LogsTable);

        var severitySql = new ClickHouseSql();
        var severityWhere = LogWhere(severitySql, query, withSeverities: false, withServices: true);
        severitySql.Append($"SELECT SeverityNumber, count() FROM (SELECT SeverityNumber FROM {logs} WHERE {severityWhere} ORDER BY Timestamp DESC LIMIT {LogFacets.SampleSize}) GROUP BY SeverityNumber");
        var severities = await ClickHouseDb.QueryAsync(Cs, severitySql, r => (Severity: ClickHouseDb.Int(r, 0), Count: ClickHouseDb.Int(r, 1)), ct).ConfigureAwait(false);

        var serviceSql = new ClickHouseSql();
        var serviceWhere = LogWhere(serviceSql, query, withSeverities: true, withServices: false);
        serviceSql.Append($"SELECT ServiceName, count() FROM (SELECT ServiceName FROM {logs} WHERE {serviceWhere} ORDER BY Timestamp DESC LIMIT {LogFacets.SampleSize}) GROUP BY ServiceName");
        var services = await ClickHouseDb.QueryAsync(Cs, serviceSql, r => (Name: ClickHouseDb.String(r, 0), Count: ClickHouseDb.Int(r, 1)), ct).ConfigureAwait(false);

        var levels = new Dictionary<int, int>();
        foreach (var (severity, count) in severities)
        {
            var level = LogSeverity.Level(severity);
            levels[level] = levels.GetValueOrDefault(level) + count;
        }

        return new LogFacetsDto(
            levels.OrderBy(l => l.Key).Select(l => new SeverityCountDto(l.Key, l.Value)).ToList(),
            services.OrderByDescending(s => s.Count).ThenBy(s => s.Name, StringComparer.Ordinal)
                .Take(LogFacets.MaxServices).Select(s => new FacetValueDto(s.Name, s.Count)).ToList(),
            severities.Sum(s => s.Count) >= LogFacets.SampleSize || services.Sum(s => s.Count) >= LogFacets.SampleSize);
    }

    /// <summary>The query as one condition on Logs, optionally without its severity or service part
    /// (for facets). Text matches the lowercased body with <c>LIKE</c>, so the n-gram index on
    /// <c>lowerUTF8(Body)</c> can skip blocks; attribute filters read the indexed attribute map.</summary>
    private static string LogWhere(ClickHouseSql sql, LogSearchQuery query, bool withSeverities, bool withServices)
    {
        var where = new StringBuilder("1");
        if (query.From is { } from)
        {
            where.Append($" AND Timestamp >= {sql.Time(from)}");
        }

        if (query.To is { } to)
        {
            where.Append($" AND Timestamp <= {sql.Time(to)}");
        }

        if (withSeverities && LogSeverity.Levels(query.Severities) is { } levels)
        {
            where.Append(" AND (").Append(string.Join(" OR ", levels.Select(level =>
            {
                var (low, high) = LogSeverity.Range(level);
                return $"SeverityNumber BETWEEN {low} AND {high}";
            }))).Append(')');
        }

        foreach (var term in LogTextTerm.Parse(query.Text))
        {
            var bodyMatch = $"lowerUTF8(Body) LIKE {sql.String(ContainsPattern(term.Text))}";
            where.Append(term.Exclude
                ? $" AND NOT ({bodyMatch})"
                : term.IsTraceId
                    ? $" AND (TraceId = {sql.String(term.Text.ToLowerInvariant())} OR {bodyMatch})"
                    : $" AND {bodyMatch}");
        }

        if (withServices && query.Services is { Count: > 0 } services)
        {
            where.Append($" AND has({sql.Strings(services.Distinct(StringComparer.Ordinal))}, ServiceName)");
        }

        foreach (var filter in query.Filters ?? [])
        {
            if (string.IsNullOrWhiteSpace(filter.Key) || filter.Value is null)
            {
                continue;
            }

            var key = sql.String(Storage.AttributeText.Truncate(filter.Key.Trim(), Storage.AttributeText.MaxKeyLength));
            var value = sql.String(Storage.AttributeText.Truncate(filter.Value, Storage.AttributeText.MaxValueLength));
            var present = $"mapContains(Attributes, {key})";
            where.Append(filter.Match switch
            {
                FieldMatch.NotEquals => $" AND NOT ({present} AND Attributes[{key}] = {value})",
                FieldMatch.HasWord => $" AND {present} AND positionCaseInsensitiveUTF8(Attributes[{key}], {value}) > 0",
                _ => $" AND {present} AND Attributes[{key}] = {value}",
            });
        }

        return where.ToString();
    }

    /// <summary>A case-insensitive "contains" as a LIKE pattern on the lowercased body, with the
    /// text's own wildcards escaped.</summary>
    private static string ContainsPattern(string text)
    {
        var sb = new StringBuilder("%");
        foreach (var c in text.ToLowerInvariant())
        {
            if (c is '%' or '_' or '\\')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.Append('%').ToString();
    }

    public async Task<LogDetailDto?> GetLogAsync(long id, CancellationToken ct)
    {
        var sql = new ClickHouseSql();
        sql.Append($"""
            SELECT Id, toUnixTimestamp64Micro(Timestamp), toUnixTimestamp64Micro(ObservedTimestamp), SeverityNumber, SeverityText, Body,
                   ServiceName, TraceId, SpanId, ScopeLibraryName, ScopeLibraryVersion, SchemaUrl, AttributesJson
            FROM {Table(PowerTracesSchema.LogsTable)}
            WHERE Id = {sql.Int64(id)}
            LIMIT 1
            """);
        var rows = await ClickHouseDb.QueryAsync(Cs, sql, r => new LogDetailDto(
            ClickHouseDb.Long(r, 0), ClickHouseDb.Time(r, 1), ClickHouseDb.OptionalTime(r, 2), ClickHouseDb.Int(r, 3),
            ClickHouseDb.Text(r, 4), ClickHouseDb.Text(r, 5), ClickHouseDb.Text(r, 6), ClickHouseDb.Text(r, 7), ClickHouseDb.Text(r, 8),
            ClickHouseDb.Text(r, 9), ClickHouseDb.Text(r, 10), ClickHouseDb.Text(r, 11), JsonAttributes.Parse(ClickHouseDb.String(r, 12))), ct).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    // ---------------------------------------------------------------- summary / lookups

    public async Task<DashboardSummaryDto> GetSummaryAsync(CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddHours(-24);

        var logCount = new ClickHouseSql();
        logCount.Append($"SELECT count() FROM {Table(PowerTracesSchema.LogsTable)} WHERE Timestamp >= {logCount.Time(since)}");
        var logsLast24h = await ScalarAsync(logCount, ct).ConfigureAwait(false);

        var traceCount = new ClickHouseSql();
        var recent = TraceQuery(traceCount, new TraceSearchQuery { From = since }, new TraceSearchPlan(), facets: false);
        traceCount.Append($"SELECT count(), countIf(TError = 1) FROM ({recent})");
        var (tracesLast24h, errorTracesLast24h) = (await ClickHouseDb.QueryAsync(Cs, traceCount, r => (ClickHouseDb.Long(r, 0), ClickHouseDb.Long(r, 1)), ct).ConfigureAwait(false))[0];

        var errorRate = tracesLast24h == 0 ? 0 : Math.Round(100.0 * errorTracesLast24h / tracesLast24h, 1);

        var recentLogs = await SearchLogsCoreAsync(new LogSearchQuery { PageSize = SummaryListSize }, countTotal: false, ct).ConfigureAwait(false);
        var recentTraces = await SearchTracesCoreAsync(new TraceSearchQuery { From = since, PageSize = SummaryListSize }, countTotal: false, ct).ConfigureAwait(false);

        return new DashboardSummaryDto(
            (int)logsLast24h, (int)tracesLast24h, (int)errorTracesLast24h, errorRate,
            recentLogs.Items, recentTraces.Items);
    }

    /// <summary>Traces and logs per bucket, and the busiest root operations, each one grouping
    /// query over the window.</summary>
    public async Task<DashboardOverviewDto> GetOverviewAsync(DateTime from, DateTime to, int bucketCount, CancellationToken ct)
    {
        var bucketSeconds = DashboardOverview.BucketSeconds(from, to, bucketCount);
        var bucketMicros = bucketSeconds * 1_000_000L;
        var fromMicros = ClickHouseDb.Micros(from);
        var window = new TraceSearchQuery { From = from, To = to };
        const string Duration = "(toUnixTimestamp64Micro(TEnd) - toUnixTimestamp64Micro(TStart)) / 1000";

        var traceSql = new ClickHouseSql();
        var traces = TraceQuery(traceSql, window, new TraceSearchPlan(), facets: false, toExclusive: true);
        traceSql.Append($"""
            SELECT intDiv(toUnixTimestamp64Micro(TStart) - {fromMicros}, {bucketMicros}) AS b, count(), countIf(TError = 1), avg({Duration})
            FROM ({traces})
            GROUP BY b
            """);
        var traceRows = await ClickHouseDb.QueryAsync(Cs, traceSql,
            r => (ClickHouseDb.Long(r, 0), ClickHouseDb.Int(r, 1), ClickHouseDb.Int(r, 2), ClickHouseDb.Double(r, 3)), ct).ConfigureAwait(false);

        var logSql = new ClickHouseSql();
        logSql.Append($"""
            SELECT intDiv(toUnixTimestamp64Micro(Timestamp) - {fromMicros}, {bucketMicros}) AS b, count(),
                   countIf(SeverityNumber >= 13 AND SeverityNumber < {Retention.ErrorSeverityNumber}), countIf(SeverityNumber >= {Retention.ErrorSeverityNumber})
            FROM {Table(PowerTracesSchema.LogsTable)}
            WHERE Timestamp >= {logSql.Time(from)} AND Timestamp < {logSql.Time(to)}
            GROUP BY b
            """);
        var logRows = await ClickHouseDb.QueryAsync(Cs, logSql,
            r => (ClickHouseDb.Long(r, 0), ClickHouseDb.Int(r, 1), ClickHouseDb.Int(r, 2), ClickHouseDb.Int(r, 3)), ct).ConfigureAwait(false);

        var operationSql = new ClickHouseSql();
        var operationTraces = TraceQuery(operationSql, window, new TraceSearchPlan(), facets: false, toExclusive: true);
        operationSql.Append($"""
            SELECT {ClickHouseTraceRoot.NameSql("TRoot")} AS Name, {ClickHouseTraceRoot.ServiceSql("TRoot")} AS Service,
                   count() AS c, countIf(TError = 1), avg({Duration}), max({Duration})
            FROM ({operationTraces})
            GROUP BY Name, Service
            ORDER BY c DESC, Name
            LIMIT {DashboardOverview.TopOperationCount}
            """);
        var operations = await ClickHouseDb.QueryAsync(Cs, operationSql, r => new OperationStatsDto(
            ClickHouseDb.Text(r, 0) ?? "(unnamed)", ClickHouseDb.Text(r, 1), ClickHouseDb.Int(r, 2), ClickHouseDb.Int(r, 3),
            Math.Round(ClickHouseDb.Double(r, 4), 1), ClickHouseDb.Long(r, 5)), ct).ConfigureAwait(false);

        return DashboardOverview.Assemble(from, to, bucketSeconds, traceRows, logRows, operations);
    }

    public Task<IReadOnlyList<string>> ListServiceNamesAsync(CancellationToken ct) =>
        ListAsync($"SELECT DISTINCT ServiceName FROM {Table(PowerTracesSchema.ResourcesTable)} WHERE ServiceName != '' ORDER BY ServiceName", ct);

    /// <summary>Every attribute key recorded for the scope, cached briefly.</summary>
    public Task<IReadOnlyList<string>> ListAttributeKeysAsync(AttributeScope scope, CancellationToken ct)
    {
        var cache = scope == AttributeScope.Traces ? _traceAttributeKeyCache : _logAttributeKeyCache;
        return cache.GetOrRefreshAsync(refreshCt => ListAsync(
            $"SELECT DISTINCT Key FROM {Table(PowerTracesSchema.AttributeKeysTable)} WHERE Source = {ClickHouseDb.Literal(SqlAttributeKeys.SourceOf(scope))} ORDER BY Key",
            refreshCt), ct);
    }

    // ---------------------------------------------------------------- ignore rules

    public Task<IReadOnlyList<IgnoreRuleDto>> ListIgnoreRulesAsync(CancellationToken ct) =>
        ClickHouseIgnoreRules.ListAsync(Cs, options.Schema, ct);

    public Task AddIgnoreRuleAsync(IgnoreRuleKind kind, string name, CancellationToken ct) =>
        ClickHouseIgnoreRules.AddAsync(Cs, options.Schema, kind, name, ct);

    public Task DeleteIgnoreRuleAsync(Guid id, CancellationToken ct) =>
        ClickHouseIgnoreRules.DeleteAsync(Cs, options.Schema, id, ct);

    // ---------------------------------------------------------------- helpers

    private async Task<IReadOnlyList<string>> ListAsync(string sql, CancellationToken ct) =>
        await ClickHouseDb.QueryAsync(Cs, sql, null, r => ClickHouseDb.String(r, 0), ct).ConfigureAwait(false);

    private async Task<long> ScalarAsync(ClickHouseSql sql, CancellationToken ct) =>
        (await ClickHouseDb.QueryAsync(Cs, sql, r => ClickHouseDb.Long(r, 0), ct).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>A count of up to <see cref="PagedResult{T}.CountLimit"/> + 1 rows as (total, capped).</summary>
    private static (int Total, bool Capped) Capped(long count)
    {
        var limit = PagedResult<object>.CountLimit;
        return count > limit ? (limit, true) : ((int)count, false);
    }
}
