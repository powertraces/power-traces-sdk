using System.Text.Json;
using PowerTraces.Dashboard.Query;

namespace PowerTraces.ClickHouse;

/// <summary>Retention on ClickHouse is the tables' own TTL: each row is written with the time it
/// expires, and ClickHouse deletes it then (see <see cref="ClickHouseExpiry"/>). So there's nothing
/// for a sweep to delete. Saving the policy, pinning and unpinning work the expiry of the rows
/// already stored out again, as mutations ClickHouse runs in the background.</summary>
public sealed partial class ClickHouseDashboardStore : IRetentionStore, IDashboardSettingsStore
{
    public async Task<string?> GetSettingAsync(string key, CancellationToken ct) =>
        (await ClickHouseSettings.ReadAsync(Cs, options.Schema, key, ct).ConfigureAwait(false))?.Value;

    public Task SetSettingAsync(string key, string value, CancellationToken ct) =>
        ClickHouseSettings.WriteAsync(Cs, options.Schema, key, value, ct);

    /// <summary>The policy and when it was saved. There's never a last run: ClickHouse deletes
    /// expired rows by itself.</summary>
    public async Task<RetentionStateDto> GetRetentionAsync(CancellationToken ct)
    {
        var saved = await ClickHouseExpiry.ReadSettingsAsync(Cs, options.Schema, ct).ConfigureAwait(false);
        return new RetentionStateDto(saved?.Settings ?? RetentionSettingsDto.Disabled, saved?.UpdatedAt, null);
    }

    /// <summary>Saves the policy for what's written from now on, and works out again when every
    /// stored row expires under it.</summary>
    public async Task SaveRetentionSettingsAsync(RetentionSettingsDto settings, CancellationToken ct)
    {
        await ClickHouseSettings.WriteAsync(Cs, options.Schema, ClickHouseExpiry.SettingsKey, JsonSerializer.Serialize(settings, ClickHouseExpiry.Json), ct).ConfigureAwait(false);
        ClickHouseExpiry.Invalidate(Cs, options.Schema);
        await ClickHouseExpiry.ReExpireAsync(Cs, options.Schema, settings, traceId: null, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PinnedTraceDto>> ListPinnedTracesAsync(CancellationToken ct) =>
        await ReadPinnedAsync(null, ct).ConfigureAwait(false);

    public async Task<bool> IsTracePinnedAsync(string traceId, CancellationToken ct) =>
        (await ReadPinnedAsync(NormalizeTraceId(traceId), ct).ConfigureAwait(false)).Count > 0;

    /// <summary>Records the pin, then sets the trace's rows (and its logs) to never expire.</summary>
    public async Task PinTraceAsync(PinnedTraceDto trace, CancellationToken ct)
    {
        var id = NormalizeTraceId(trace.TraceId);
        if (await IsTracePinnedAsync(id, ct).ConfigureAwait(false))
        {
            return;
        }

        await WritePinAsync(trace with { TraceId = id }, deleted: false, ct).ConfigureAwait(false);
        await ReExpireTraceAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the pin, then gives the trace's rows (and its logs) the expiry the policy
    /// gives them.</summary>
    public async Task UnpinTraceAsync(string traceId, CancellationToken ct)
    {
        var id = NormalizeTraceId(traceId);
        foreach (var pin in await ReadPinnedAsync(id, ct).ConfigureAwait(false))
        {
            await WritePinAsync(pin, deleted: true, ct).ConfigureAwait(false);
        }

        await ReExpireTraceAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>Nothing to delete: ClickHouse removes expired rows itself, in the background
    /// merges. Reports an empty run while the policy is on (null while it's off, as every
    /// store does).</summary>
    public async Task<RetentionRunDto?> ApplyRetentionAsync(CancellationToken ct)
    {
        var settings = (await GetRetentionAsync(ct).ConfigureAwait(false)).Settings;
        if (!settings.Enabled)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        return new RetentionRunDto(now, now, 0, 0);
    }

    private async Task ReExpireTraceAsync(string traceId, CancellationToken ct)
    {
        ClickHouseExpiry.Invalidate(Cs, options.Schema);
        var settings = (await GetRetentionAsync(ct).ConfigureAwait(false)).Settings;
        await ClickHouseExpiry.ReExpireAsync(Cs, options.Schema, settings, traceId, ct).ConfigureAwait(false);
    }

    private Task WritePinAsync(PinnedTraceDto pin, bool deleted, CancellationToken ct) =>
        ClickHouseDb.InsertAsync(Cs, Table(PowerTracesSchema.PinnedTracesTable),
            ["TraceId", "RootName", "ServiceName", "StartTime", "HasError", "PinnedAt", "Version", "IsDeleted"],
            [[
                pin.TraceId, pin.RootName ?? "", pin.ServiceName ?? "", pin.StartTime is { } start ? ClickHouseDb.Utc(start) : null,
                pin.HasError, ClickHouseDb.Utc(pin.PinnedAt), ClickHouseSchemaInitializer.NextVersion(), (byte)(deleted ? 1 : 0),
            ]], ct);

    private Task<List<PinnedTraceDto>> ReadPinnedAsync(string? traceId, CancellationToken ct)
    {
        var sql = new ClickHouseSql($"""
            SELECT TraceId, RootName, ServiceName, toUnixTimestamp64Micro(StartTime), HasError, toUnixTimestamp64Micro(PinnedAt)
            FROM {Table(PowerTracesSchema.PinnedTracesTable)} FINAL
            WHERE IsDeleted = 0
            """);
        if (traceId is not null)
        {
            sql.Append($" AND TraceId = {sql.String(traceId)}");
        }

        sql.Append(" ORDER BY PinnedAt DESC");
        return ClickHouseDb.QueryAsync(Cs, sql, r => new PinnedTraceDto(
            ClickHouseDb.String(r, 0), ClickHouseDb.Text(r, 1), ClickHouseDb.Text(r, 2), ClickHouseDb.OptionalTime(r, 3),
            ClickHouseDb.Bool(r, 4), ClickHouseDb.Time(r, 5)), ct);
    }

    private static string NormalizeTraceId(string traceId) => traceId.Trim().ToLowerInvariant();
}
