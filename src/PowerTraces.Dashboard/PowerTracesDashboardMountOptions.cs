namespace PowerTraces.Dashboard;

/// <summary>The dashboard's settings for <c>services.AddPowerTraces(...).AddDashboard(o =&gt; ...)</c>,
/// also read from the <c>PowerTraces:Dashboard</c> configuration section.</summary>
public sealed class PowerTracesDashboardMountOptions
{
    /// <summary>The path the dashboard is served under (default "/otel").</summary>
    public string Prefix { get; set; } = PowerTracesConfiguration.DefaultDashboardPrefix;

    /// <summary>Hosts (and ports) the dashboard answers on, e.g. <c>"*:5000"</c> or
    /// <c>"ops.example.com"</c>. Empty (the default): any.</summary>
    public IList<string> Hosts { get; } = new List<string>();

    /// <summary>Branding and the retention sweep.</summary>
    public PowerTracesDashboardUiOptions Ui { get; } = new();

    /// <summary>Sign-in accounts and allowed networks.</summary>
    public PowerTracesDashboardSecurityOptions Security { get; } = new();
}
