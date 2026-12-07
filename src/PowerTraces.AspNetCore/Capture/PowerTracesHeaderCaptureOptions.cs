namespace PowerTraces;

/// <summary>Settings for <c>AddPowerTraces(...).AddHeaderCapture()</c>: recording request and
/// response headers on spans, as <c>http.request.header.&lt;name&gt;</c> and
/// <c>http.response.header.&lt;name&gt;</c> (OpenTelemetry's names: lower case, each a list of
/// values). From configuration: the <c>PowerTraces:HeaderCapture</c> section.</summary>
public sealed class PowerTracesHeaderCaptureOptions
{
    /// <summary>Record the headers of requests this app receives, and of its replies (default
    /// <see langword="true"/>).</summary>
    public bool Incoming { get; set; } = true;

    /// <summary>Record the headers of calls this app makes through <c>IHttpClientFactory</c>, and
    /// of their replies (default <see langword="true"/>).</summary>
    public bool Outgoing { get; set; } = true;

    /// <summary>The headers to record, by name, ignoring case. Empty (the default): all of them.</summary>
    public IList<string> Headers { get; } = [];

    /// <summary>Headers whose values are replaced with <c>***</c> (the header is still listed).
    /// Added to <see cref="DefaultHiddenHeaders"/> unless <see cref="UseDefaultHiddenHeaders"/> is off.</summary>
    public IList<string> HiddenHeaders { get; } = [];

    /// <summary>Also hide <see cref="DefaultHiddenHeaders"/> (default <see langword="true"/>).</summary>
    public bool UseDefaultHiddenHeaders { get; set; } = true;

    /// <summary>Regular expressions for paths whose headers aren't recorded, matched like
    /// <see cref="PowerTracesBodyCaptureOptions.ExcludePaths"/>. The dashboard's and the
    /// collector's own paths are always left out.</summary>
    public IList<string> ExcludePaths { get; } = [];

    /// <summary>Headers hidden by default.</summary>
    public static IReadOnlyList<string> DefaultHiddenHeaders { get; } =
    [
        "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie", "X-Api-Key", "Api-Key", "X-Auth-Token",
        "X-Csrf-Token", "X-Xsrf-Token",
    ];
}
