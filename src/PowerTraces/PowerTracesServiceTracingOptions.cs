namespace PowerTraces;

/// <summary>Settings for <c>AddServiceTracing&lt;T&gt;()</c> and <c>AddAssemblyTracing&lt;T&gt;()</c>:
/// a span for every call to the app's own services, through their interfaces. What is traced is
/// chosen by type only, with those calls; these settings say how. They're shared by every call:
/// read from the <c>PowerTraces:ServiceTracing</c> section, then changed by each call's
/// <c>configure</c>.</summary>
public sealed class PowerTracesServiceTracingOptions
{
    /// <summary>What isn't traced: patterns matched, ignoring case, against an interface's full
    /// name (<c>MyApp.Orders.IOrderCache</c>), which leaves it out of
    /// <c>AddAssemblyTracing&lt;T&gt;()</c>, or a method's (<c>MyApp.Orders.IOrderService.Ping</c>,
    /// <c>*.Ping</c>), which is never traced. <c>*</c> matches anything. Added to by every call.</summary>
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
