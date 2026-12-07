namespace PowerTraces;

/// <summary>Settings for <c>AddPowerTraces(...).AddBodyCapture()</c>: recording request and
/// response bodies on spans. From configuration: the <c>PowerTraces:BodyCapture</c> section.</summary>
public sealed class PowerTracesBodyCaptureOptions
{
    /// <summary>Record the bodies of requests this app receives, and of its replies, on the
    /// ASP.NET Core request span (default <see langword="true"/>).</summary>
    public bool Incoming { get; set; } = true;

    /// <summary>Record the bodies of calls this app makes through <c>IHttpClientFactory</c>, and of
    /// their replies (default <see langword="true"/>). See
    /// <see cref="PowerTracesCaptureHandler"/> for where they're recorded.</summary>
    public bool Outgoing { get; set; } = true;

    /// <summary>The content types to record, such as <c>application/json</c>, <c>text/*</c> or
    /// <c>application/*+json</c> (<c>*</c> matches anything). Empty (the default): every text
    /// format — JSON, XML, form posts, plain text and the like. Bodies that aren't text (files,
    /// images, <c>multipart/form-data</c>) are never recorded.</summary>
    public IList<string> ContentTypes { get; } = [];

    /// <summary>The most of each body that's recorded, in bytes (default 16 KB). A longer body is
    /// cut there and its <c>.truncated</c> attribute set; the app still reads and sends all of it.</summary>
    public int MaxBytes { get; set; } = 16 * 1024;

    /// <summary>Fields whose values are replaced with <c>***</c>: JSON properties, form fields and
    /// XML elements or attributes with these names, at any depth. Names match ignoring case,
    /// <c>_</c> and <c>-</c> (<c>apiKey</c> also hides <c>api_key</c>). Added to the built-in list
    /// (<see cref="DefaultHiddenFields"/>) unless <see cref="UseDefaultHiddenFields"/> is off.</summary>
    public IList<string> HiddenFields { get; } = [];

    /// <summary>Also hide <see cref="DefaultHiddenFields"/> (default <see langword="true"/>).</summary>
    public bool UseDefaultHiddenFields { get; set; } = true;

    /// <summary>Regular expressions for paths whose bodies aren't recorded, such as
    /// <c>^/account/login$</c>. Matched against the request path for requests the app receives,
    /// and against the URL's path for calls it makes. The dashboard's and the collector's own
    /// paths are always left out.</summary>
    public IList<string> ExcludePaths { get; } = [];

    /// <summary>Field names hidden by default.</summary>
    public static IReadOnlyList<string> DefaultHiddenFields { get; } =
    [
        "password", "passwd", "pwd", "secret", "clientSecret", "token", "accessToken", "refreshToken", "idToken",
        "apiKey", "authorization", "cardNumber", "cvv", "cvc", "pin",
    ];
}
