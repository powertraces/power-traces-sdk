using System.Text.Json;
using System.Text.RegularExpressions;

namespace PowerTraces;

/// <summary>Options for exporting traces/logs straight to a database via connection string — no
/// EF Core, no migrations. Tables/collections are created automatically on first use. Which
/// database is fixed by which package's extension method you call (e.g.
/// <c>AddPowerTracesMsSqlExporter</c> from PowerTraces.MSSQL) — these options
/// just carry the connection details common to all of them.</summary>
public sealed class PowerTracesExporterOptions
{
    /// <summary>Connection string for the database the calling package's extension method targets.
    /// Required.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>Namespace the library's tables/collections live under — a SQL schema for
    /// SQL Server/PostgreSQL/MySQL, a collection-name prefix for MongoDB. Defaults to "powertraces" so
    /// it stays out of the way of the host application's own data.</summary>
    public string Schema { get; set; } = PowerTracesSchema.DefaultSchemaName;

    /// <summary>Command timeout (seconds) for writes.</summary>
    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>Called when a batch fails to write (e.g. DB unreachable). The batch is dropped
    /// either way — this is only a hook for surfacing the failure to the host's own logging.</summary>
    public Action<Exception>? OnExportError { get; set; }

    /// <summary>Regular expressions for request paths to drop from export (case-insensitive),
    /// matched against both the span's "url.path" (the actual path, e.g. "/orders/42" or
    /// "/assets/site.css") and its "http.route" (the endpoint template, e.g. "/orders/{id}"); a
    /// match on either drops the whole trace. A pattern matches anywhere in the path unless anchored
    /// with <c>^</c>/<c>$</c>: <c>"^/health$"</c>, <c>"\.(css|js|png|ico|svg|woff2?)$"</c>,
    /// <c>"^/api/v1/internal/"</c>. Add the dashboard's own mount here (<c>"^/otel(/|$)"</c>) so
    /// browsing it doesn't fill the trace list with its own requests; the <c>IConfiguration</c>
    /// overloads do that for you. An invalid pattern stops the app at startup.</summary>
    public IList<string> ExcludePaths { get; } = [];

    /// <summary>With <c>AddPowerTraces(...).AddExporter()</c>: the names of the registered stores
    /// this app's own telemetry is written to. Empty (the default): all of them. Not used by the
    /// <c>AddPowerTracesXxxExporter(connectionString)</c> methods, which write to the one database
    /// they're given.</summary>
    public IList<string> Stores { get; } = [];

    /// <summary>How long one <see cref="ExcludePaths"/> pattern may take on one path before it's
    /// treated as not matching (default 100 ms), so a badly written pattern can't stall export.</summary>
    public TimeSpan ExcludePathMatchTimeout { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>How attribute values that are .NET objects (e.g. a request model set as a tag, or
    /// logged as <c>{@Body}</c>) are written as JSON. Defaults to ASP.NET Core's web settings
    /// (camelCase property names). Pass your app's own options (for example the ones configured
    /// with <c>ConfigureHttpJsonOptions</c>) to store objects exactly the way your API writes them.
    /// Attribute keys, string values (such as a captured raw JSON body) and parsed JSON
    /// (<c>JsonElement</c>/<c>JsonNode</c>) are always stored exactly as given, whatever the case.</summary>
    public JsonSerializerOptions? AttributeJsonOptions { get; set; }

    /// <summary>Adds source snapshots to exceptions recorded by anything else — instrumentation
    /// (e.g. ASP.NET Core's or HttpClient's <c>RecordException</c>) or OpenTelemetry's own
    /// <c>Activity.AddException</c>/<c>RecordException</c>: the exporter reads the frames from the
    /// <c>exception.stacktrace</c> text and attaches the code around each of the app's own lines,
    /// as <see cref="ActivityExceptionExtensions.RecordExceptionWithSource"/> does. Off by default:
    /// it puts source code into the telemetry database. Source comes from PDB-embedded sources
    /// (<c>&lt;EmbedAllSources&gt;true&lt;/EmbedAllSources&gt;</c>) or the files on disk.
    /// <c>AddPowerTraces(...).AddSourceSnapshots()</c> does this in the app instead, from the
    /// exception itself, whatever the spans are exported with (OTLP to the collector included);
    /// exceptions it already covered are left as they are here.</summary>
    public bool CaptureSourceSnapshots { get; set; }

    /// <summary>Lines of source before and after the line that ran, for
    /// <see cref="CaptureSourceSnapshots"/>.</summary>
    public int SourceSnapshotLines { get; set; } = 5;

    /// <summary>How many of the app's own frames per exception get a snapshot, for
    /// <see cref="CaptureSourceSnapshots"/>.</summary>
    public int SourceSnapshotFrames { get; set; } = 3;

    /// <summary>The registered store these settings write to, when known (set by
    /// <c>AddPowerTraces().AddExporter()</c>), for naming it in reported problems.</summary>
    internal string? StoreName { get; set; }

    /// <summary>Called after each batch is written; set by the exporter registry to clear a
    /// "can't be reached" problem once writes work again.</summary>
    internal Action? OnExportSucceeded { get; set; }

    /// <summary>These settings, for one store's database.</summary>
    internal PowerTracesExporterOptions CopyFor(string connectionString, string schema)
    {
        var copy = new PowerTracesExporterOptions
        {
            ConnectionString = connectionString,
            Schema = schema,
            CommandTimeoutSeconds = CommandTimeoutSeconds,
            OnExportError = OnExportError,
            AttributeJsonOptions = AttributeJsonOptions,
            CaptureSourceSnapshots = CaptureSourceSnapshots,
            SourceSnapshotLines = SourceSnapshotLines,
            SourceSnapshotFrames = SourceSnapshotFrames,
            ExcludePathMatchTimeout = ExcludePathMatchTimeout,
        };
        foreach (var pattern in ExcludePaths)
        {
            copy.ExcludePaths.Add(pattern);
        }

        return copy;
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new InvalidOperationException(
                $"{nameof(PowerTracesExporterOptions)}.{nameof(ConnectionString)} must be set.");
        }

        PowerTracesSchema.ValidateSchemaName(Schema);
        _ = CompileExcludePaths();
    }

    /// <summary><see cref="ExcludePaths"/> as compiled regexes; throws naming the bad pattern.</summary>
    internal Regex[] CompileExcludePaths()
    {
        var timeout = ExcludePathMatchTimeout > TimeSpan.Zero ? ExcludePathMatchTimeout : TimeSpan.FromMilliseconds(100);
        return ExcludePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(pattern =>
            {
                try
                {
                    return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, timeout);
                }
                catch (ArgumentException ex)
                {
                    throw new InvalidOperationException(
                        $"{nameof(PowerTracesExporterOptions)}.{nameof(ExcludePaths)}: '{pattern}' isn't a valid regular expression ({ex.Message}).", ex);
                }
            })
            .ToArray();
    }
}
