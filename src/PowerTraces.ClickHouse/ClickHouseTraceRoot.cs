using System.Globalization;
using System.Text.Json;
using PowerTraces.Storage;

namespace PowerTraces.ClickHouse;

/// <summary>The root fields of a trace summary (name, service, attributes) as one string that
/// sorts the way the summary picks them: the Traces table keeps the <c>max</c> of it, and a real
/// root span beats any other, then an earlier start beats a later one. The first
/// <see cref="HeaderLength"/> characters are that order — "1" or "0" for whether the batch had the
/// root, then the start time counted down, as 19 digits — and the rest is a small JSON object
/// (<c>n</c> name, <c>s</c> service, <c>a</c> attributes JSON), which queries read with
/// <c>JSONExtractString(substring(Root, 21), 'n')</c>.</summary>
internal static class ClickHouseTraceRoot
{
    public const int HeaderLength = 20;

    /// <summary>SQL for the root span's name, from a (folded) <c>Root</c> value.</summary>
    public static string NameSql(string root) => $"JSONExtractString(substring({root}, {HeaderLength + 1}), 'n')";

    /// <summary>SQL for the root span's service, from a (folded) <c>Root</c> value.</summary>
    public static string ServiceSql(string root) => $"JSONExtractString(substring({root}, {HeaderLength + 1}), 's')";

    public static string Encode(TraceSummary summary)
    {
        var startRank = long.MaxValue - Math.Max(0, ClickHouseDb.Micros(summary.StartTime));
        var payload = JsonSerializer.Serialize(new Payload(summary.RootName, summary.ServiceName ?? "", summary.RootAttributesJson));
        return (summary.HasRoot ? "1" : "0") + startRank.ToString("D19", CultureInfo.InvariantCulture) + payload;
    }

    public static (string? RootName, string? ServiceName, string AttributesJson) Decode(string? root)
    {
        if (root is null || root.Length <= HeaderLength)
        {
            return (null, null, "{}");
        }

        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(root.AsSpan(HeaderLength));
            return payload is null
                ? (null, null, "{}")
                : (NullIfEmpty(payload.n), NullIfEmpty(payload.s), string.IsNullOrEmpty(payload.a) ? "{}" : payload.a);
        }
        catch (JsonException)
        {
            return (null, null, "{}");
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

#pragma warning disable IDE1006 // Short JSON names keep every summary row small.
    private sealed record Payload(string? n, string? s, string? a);
#pragma warning restore IDE1006
}
