namespace PowerTraces;

/// <summary>Settings for <c>AddPowerTraces(...).AddServiceTracing()</c>: a span for every call to
/// the app's own services, through their interfaces. From configuration: the
/// <c>PowerTraces:ServiceTracing</c> section.</summary>
public sealed class PowerTracesServiceTracingOptions
{
    /// <summary>Which services are traced: patterns matched against the service interface's full
    /// name (<c>MyApp.Orders.IOrderService</c>) and its assembly's name, ignoring case. <c>*</c>
    /// matches anything, and <c>MyApp.Orders.*</c> also matches the assembly <c>MyApp.Orders</c>
    /// itself. <c>AddServiceTracing&lt;T&gt;()</c> adds <c>{T's assembly}.*</c>. Added to by every
    /// call; nothing is traced until something is included.</summary>
    public IList<string> Include { get; } = [];

    /// <summary>What isn't traced, even when included: patterns matched like
    /// <see cref="Include"/> against the interface (<c>MyApp.Orders.IOrderCache</c>) or one of its
    /// methods (<c>MyApp.Orders.IOrderService.Ping</c>).</summary>
    public IList<string> Exclude { get; } = [];

    /// <summary>Record each call's arguments, as <c>code.argument.&lt;name&gt;</c> (default
    /// <see langword="false"/>). Simple values are recorded as they are, objects as JSON.</summary>
    public bool RecordArguments { get; set; }

    /// <summary>Arguments, and fields inside them, whose values are replaced with <c>***</c>.
    /// Names match ignoring case, <c>_</c> and <c>-</c>. Added to
    /// <see cref="DefaultHiddenArguments"/> unless <see cref="UseDefaultHiddenArguments"/> is off.</summary>
    public IList<string> HiddenArguments { get; } = [];

    /// <summary>Also hide <see cref="DefaultHiddenArguments"/> (default <see langword="true"/>).</summary>
    public bool UseDefaultHiddenArguments { get; set; } = true;

    /// <summary>The longest an argument's recorded value may be, in characters (default 1024);
    /// longer ones are cut.</summary>
    public int MaxArgumentLength { get; set; } = 1024;

    /// <summary>Argument and field names hidden by default.</summary>
    public static IReadOnlyList<string> DefaultHiddenArguments { get; } =
    [
        "password", "passwd", "pwd", "secret", "clientSecret", "token", "accessToken", "refreshToken", "idToken",
        "apiKey", "authorization", "cardNumber", "cvv", "cvc", "pin",
    ];
}
