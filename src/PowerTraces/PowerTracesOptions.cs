namespace PowerTraces;

/// <summary>Settings shared by every part, from the root of the <c>PowerTraces</c> section, or in
/// code with <c>AddPowerTraces().Configure(o =&gt; ...)</c> or
/// <c>services.Configure&lt;PowerTracesOptions&gt;(...)</c>.</summary>
public sealed class PowerTracesOptions
{
    /// <summary>The schema every database's tables live in (a collection-name prefix on MongoDB,
    /// the database on ClickHouse), unless a database sets its own. Default <c>powertraces</c>.</summary>
    public string? Schema { get; set; }

    /// <summary>How often an app with the dashboard or the collector (or
    /// <c>.AddRetentionSweep()</c>) applies each database's retention policy, set on the
    /// dashboard's Retention page (default one hour; also once at startup). The policy is stored
    /// in the database, so one app per database is enough: set this to <see langword="null"/> or
    /// <c>00:00:00</c> in the others. Nothing is deleted while the policy is disabled, which it is
    /// until someone enables it.</summary>
    public TimeSpan? RetentionSweepInterval { get; set; } = TimeSpan.FromHours(1);
}
