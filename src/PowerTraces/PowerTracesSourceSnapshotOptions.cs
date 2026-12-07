namespace PowerTraces;

/// <summary>Settings for adding source snapshots to every exception recorded with
/// <c>Activity.AddException</c> (see <c>AddPowerTraces(...).AddSourceSnapshots()</c>). From
/// configuration: the <c>PowerTraces:SourceSnapshots</c> section.</summary>
public sealed class PowerTracesSourceSnapshotOptions
{
    /// <summary>Highest accepted <see cref="Lines"/>.</summary>
    public const int MaxLines = 50;

    /// <summary>Highest accepted <see cref="Frames"/>.</summary>
    public const int MaxFrames = 20;

    /// <summary>Lines of source before and after the line that ran (default 5, at most
    /// <see cref="MaxLines"/>).</summary>
    public int Lines { get; set; } = 5;

    /// <summary>How many of the app's own frames per exception get a snapshot (default 3, at most
    /// <see cref="MaxFrames"/>). 0 records the frames without code.</summary>
    public int Frames { get; set; } = 3;

    /// <summary>Brings values out of range back into it, reporting each, instead of stopping the app.</summary>
    internal void Check(PowerTracesProblems? problems)
    {
        const string Part = "SourceSnapshots";
        if (Lines < 0 || Lines > MaxLines)
        {
            var fixedValue = Math.Clamp(Lines, 0, MaxLines);
            problems?.Report(Part, PowerTracesProblemSeverity.Warning, $"{nameof(Lines)} must be between 0 and {MaxLines} (found {Lines}); using {fixedValue}.");
            Lines = fixedValue;
        }

        if (Frames < 0 || Frames > MaxFrames)
        {
            var fixedValue = Math.Clamp(Frames, 0, MaxFrames);
            problems?.Report(Part, PowerTracesProblemSeverity.Warning, $"{nameof(Frames)} must be between 0 and {MaxFrames} (found {Frames}); using {fixedValue}.");
            Frames = fixedValue;
        }
    }
}
