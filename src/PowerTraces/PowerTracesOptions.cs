namespace PowerTraces;

/// <summary>Settings shared by every part, from the root of the <c>PowerTraces</c> section, or in
/// code with <c>AddPowerTraces().Configure(o =&gt; ...)</c> or
/// <c>services.Configure&lt;PowerTracesOptions&gt;(...)</c>.</summary>
public sealed class PowerTracesOptions
{
    /// <summary>The schema every database's tables live in (a collection-name prefix on MongoDB,
    /// the database on ClickHouse), unless a database sets its own. Default <c>powertraces</c>.</summary>
    public string? Schema { get; set; }

}
