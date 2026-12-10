namespace PowerTraces.Dashboard;

/// <summary>The dashboard's settings for <c>services.AddPowerTraces().AddDashboard(o =&gt; ...)</c>,
/// also read from configuration: the <c>PowerTraces:Dashboard</c> section holds <see cref="Disabled"/>,
/// <see cref="Path"/>, <see cref="Hosts"/>, the settings of <see cref="Ui"/> and the dashboard's
/// <c>AllowedNetworks</c> and <c>ShowBlockedAddressPage</c>, side by side; the
/// <c>PowerTraces:Security</c> section holds the sign-in (<c>Admins</c>, <c>SigningKey</c>,
/// <c>TokenLifetime</c>, <c>MaxFailedLogins</c>, <c>LockoutDuration</c>):
/// <c>"Security": { "Admins": { "admin": "..." } }, "Dashboard": { "Path": "/otel", "Title": "Orders" }</c>.</summary>
public sealed class PowerTracesDashboardMountOptions
{
    /// <summary>Turns the dashboard off (default <see langword="false"/>): <see langword="true"/>
    /// maps none of it, neither the page nor its API, so every address under it answers 404, as if
    /// it weren't installed. The collector, if added, keeps working with the API keys already made.</summary>
    public bool Disabled { get; set; }

    /// <summary>The path the dashboard is served under (default "/otel").</summary>
    public string Path { get; set; } = PowerTracesConfiguration.DefaultDashboardPath;

    /// <summary>Hosts (and ports) the dashboard answers on, e.g. <c>"*:5000"</c> or
    /// <c>"ops.example.com"</c>. Empty (the default): any.</summary>
    public IList<string> Hosts { get; } = new List<string>();

    /// <summary>Branding (in configuration, directly under <c>Dashboard</c>).</summary>
    public PowerTracesDashboardUiOptions Ui { get; } = new();

    /// <summary>Sign-in accounts (in configuration, under <c>Security</c>) and allowed networks
    /// (directly under <c>Dashboard</c>).</summary>
    public PowerTracesDashboardSecurityOptions Security { get; } = new();

    /// <summary>Set when the configuration is wrong in a way that must not leave the dashboard
    /// open; the dashboard is then locked (503) and this is reported.</summary>
    internal string? LockedBecause { get; set; }
}
