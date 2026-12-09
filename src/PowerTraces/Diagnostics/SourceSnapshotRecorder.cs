using System.Diagnostics;

namespace PowerTraces.Diagnostics;

/// <summary>Adds <see cref="ExceptionDetails.AttributeKey"/> — the exception chain, its frames and
/// the source around the app's own lines — to every exception recorded with
/// <c>Activity.AddException</c> (which OpenTelemetry's <c>RecordException</c> and the ASP.NET Core
/// and HttpClient instrumentation use), while it's being recorded. So it works in the app itself,
/// whatever the spans are exported with: the PowerTraces exporter, OTLP to the collector, or
/// anything else.
///
/// <para>One listener for the whole process; enabling it again only changes the settings, so it
/// never runs twice for one exception. Events added directly (<c>new ActivityEvent("exception")</c>)
/// don't go through <c>AddException</c> and can't be changed once added.</para></summary>
internal static class SourceSnapshotRecorder
{
    private static readonly object Gate = new();
    private static ActivityListener? _listener;
    private static volatile Settings _settings = new(5, 3);

    public static bool IsEnabled => _listener is not null;

    /// <summary>Lines of source around each line that ran.</summary>
    public static int Lines => _settings.Lines;

    /// <summary>How many of the app's own frames get a snapshot.</summary>
    public static int Frames => _settings.Frames;

    public static void Enable(int lines, int frames)
    {
        _settings = new Settings(
            Math.Clamp(lines, 0, PowerTracesSourceSnapshotOptions.MaxLines),
            Math.Clamp(frames, 0, PowerTracesSourceSnapshotOptions.MaxFrames));

        lock (Gate)
        {
            if (_listener is not null)
            {
                return;
            }

            // Listens to every source but samples nothing itself (no Sample callback), so it
            // never changes which spans are recorded; it's only asked about exceptions.
            _listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                ExceptionRecorder = Record,
            };
            ActivitySource.AddActivityListener(_listener);
        }
    }

    private static void Record(Activity activity, Exception exception, ref TagList tags)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == ExceptionDetails.AttributeKey)
            {
                return;
            }
        }

        try
        {
            var settings = _settings;
            tags.Add(ExceptionDetails.AttributeKey, ExceptionDetails.FromException(exception, settings.Lines, settings.Frames));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Telemetry must never turn one failure into two: the standard attributes are enough.
        }
    }

    private sealed record Settings(int Lines, int Frames);
}
