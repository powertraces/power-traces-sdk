namespace PowerTraces.Dashboard;

/// <summary>Per-mount options passed to <c>MapPowerTracesDashboard(..., configureUi: o => ...)</c>:
/// the UI shell's branding. Unset values keep the defaults below, so an unconfigured mount looks exactly as it always has.</summary>
public sealed class PowerTracesDashboardUiOptions
{
    public string Title { get; set; } = "PowerTraces";
    public string Subtitle { get; set; } = "Telemetry";
}
