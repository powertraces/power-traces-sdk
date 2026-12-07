using System.Collections.Concurrent;
using System.Data.Common;
using System.Text;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;

namespace PowerTraces.ClickHouse;

/// <summary>One <see cref="ClickHouseClient"/> per connection string, shared by every writer and
/// dashboard store in the process. The client talks HTTP and is thread-safe, so sharing it shares
/// its connection pool.</summary>
internal static class ClickHouseDb
{
    private static readonly ConcurrentDictionary<string, ClickHouseClient> Clients = new(StringComparer.Ordinal);

    /// <summary>Rows that never expire: retention off, a pinned trace, or a kept error. Well inside
    /// the range of ClickHouse's <c>DateTime</c> (which ends in 2106).</summary>
    public static readonly DateTime Never = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static ClickHouseClient Client(string connectionString) =>
        Clients.GetOrAdd(connectionString, static cs => new ClickHouseClient(cs));

    /// <summary>A table of the PowerTraces database: <c>`schema`.`Table`</c>. The schema name is
    /// validated by <see cref="PowerTracesSchema.ValidateSchemaName"/> before it gets here.</summary>
    public static string Table(string schema, string table) => $"`{schema}`.`{table}`";

    public static async Task ExecuteAsync(string connectionString, string sql, ClickHouseParameterCollection? parameters, CancellationToken ct,
        IReadOnlyDictionary<string, object>? settings = null)
    {
        var options = settings is null ? new QueryOptions() : new QueryOptions { CustomSettings = settings.ToDictionary(s => s.Key, s => s.Value) };

        await Client(connectionString).ExecuteNonQueryAsync(sql, parameters ?? new ClickHouseParameterCollection(), options, ct).ConfigureAwait(false);
    }

    public static async Task<List<T>> QueryAsync<T>(string connectionString, string sql, ClickHouseParameterCollection? parameters, Func<DbDataReader, T> read, CancellationToken ct)
    {
        var list = new List<T>();
        using var reader = await Client(connectionString)
            .ExecuteReaderAsync(sql, parameters ?? new ClickHouseParameterCollection(), new QueryOptions(), ct)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(read(reader));
        }

        return list;
    }

    public static Task<List<T>> QueryAsync<T>(string connectionString, ClickHouseSql sql, Func<DbDataReader, T> read, CancellationToken ct) =>
        QueryAsync(connectionString, sql.ToString(), sql.Parameters, read, ct);

    public static Task InsertAsync(string connectionString, string table, IReadOnlyList<string> columns, IEnumerable<object?[]> rows, CancellationToken ct) =>
        Client(connectionString).InsertBinaryAsync(table, columns, rows!, new InsertOptions { UseSchemaCache = true }, ct);

    // ------------------------------------------------------------------ values

    private static readonly long EpochTicks = DateTime.UnixEpoch.Ticks;

    /// <summary>Times go to and from ClickHouse as microseconds since the epoch (selected with
    /// <c>toUnixTimestamp64Micro</c>, bound through <c>fromUnixTimestamp64Micro</c>), so no
    /// time-zone conversion happens anywhere in between.</summary>
    public static long Micros(DateTime value) => (Utc(value).Ticks - EpochTicks) / 10;

    public static DateTime FromMicros(long micros) => new(EpochTicks + micros * 10, DateTimeKind.Utc);

    /// <summary>A time as a UTC <see cref="DateTime"/>; one without a kind is taken as UTC already.</summary>
    public static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>Whole seconds, for the <c>DateTime</c> expiry columns.</summary>
    public static DateTime Seconds(DateTime value)
    {
        var utc = Utc(value);
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }

    /// <summary>A ClickHouse string literal. Only for statements that can't take query parameters
    /// (mutations and lightweight deletes); everything else binds values.</summary>
    public static string Literal(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '\'': sb.Append(@"\'"); break;
                case '\0': sb.Append(@"\0"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': sb.Append(@"\r"); break;
                default: sb.Append(c); break;
            }
        }

        return sb.Append('\'').ToString();
    }

    /// <summary>An optional string column: empty means null.</summary>
    public static string? Text(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var value = Convert.ToString(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    public static string String(DbDataReader reader, int ordinal) => Text(reader, ordinal) ?? "";

    public static long Long(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : Convert.ToInt64(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public static int Int(DbDataReader reader, int ordinal) => (int)Math.Clamp(Long(reader, ordinal), int.MinValue, int.MaxValue);

    public static double Double(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : Convert.ToDouble(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public static bool Bool(DbDataReader reader, int ordinal) =>
        !reader.IsDBNull(ordinal) && Convert.ToBoolean(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public static DateTime Time(DbDataReader reader, int ordinal) => FromMicros(Long(reader, ordinal));

    public static DateTime? OptionalTime(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : FromMicros(Long(reader, ordinal));
}

/// <summary>A statement being built, with its values bound as ClickHouse query parameters
/// (<c>{p0:String}</c>) rather than spliced into the text.</summary>
internal sealed class ClickHouseSql
{
    private readonly StringBuilder _text = new();
    private int _next;

    public ClickHouseParameterCollection Parameters { get; } = new();

    public ClickHouseSql(string? text = null)
    {
        if (text is not null)
        {
            _text.Append(text);
        }
    }

    public ClickHouseSql Append(string text)
    {
        _text.Append(text);
        return this;
    }

    /// <summary>Binds <paramref name="value"/> as <paramref name="type"/> and returns its placeholder.</summary>
    public string Bind(string type, object? value)
    {
        var name = "p" + _next++;
        Parameters.Add(new ClickHouseDbParameter { ParameterName = name, ClickHouseType = type, Value = value });
        return "{" + name + ":" + type + "}";
    }

    public string String(string value) => Bind("String", value);

    public string Strings(IEnumerable<string> values) => Bind("Array(String)", values.ToArray());

    public string Int64(long value) => Bind("Int64", value);

    /// <summary>A time, bound as microseconds and turned back into a <c>DateTime64(6)</c>.</summary>
    public string Time(DateTime value) => $"fromUnixTimestamp64Micro({Int64(ClickHouseDb.Micros(value))}, 'UTC')";

    public override string ToString() => _text.ToString();
}
