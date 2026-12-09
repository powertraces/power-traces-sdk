using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;

namespace PowerTraces.Capture;

/// <summary>What <c>AddBodyCapture</c>, <c>AddHeaderCapture</c> and <c>AddUserCapture</c> set up,
/// shared by the request middleware and the HttpClient handler. One per service collection; calling
/// an <c>AddXxxCapture</c> again replaces that part's settings. The settings are worked out from
/// configuration and code once services are built (<see cref="Load"/>).</summary>
internal sealed class CaptureState
{
    public const string ActivitySourceName = "PowerTraces.Http";

    public static readonly ActivitySource Source = new(ActivitySourceName);

    private readonly object _gate = new();
    private Regex[]? _ownPaths;
    private volatile bool _loaded;

    /// <summary>Where the settings are read from.</summary>
    public PowerTracesBuilder? Builder { get; set; }

    /// <summary>A <c>AddBodyCapture</c> call: its <c>configure</c>, run after configuration.</summary>
    public Setup<PowerTracesBodyCaptureOptions>? BodySetup { get; set; }

    public Setup<PowerTracesHeaderCaptureOptions>? HeaderSetup { get; set; }

    /// <summary>The default resolver's settings, when <c>AddUserCapture(o =&gt; ...)</c> was the
    /// last user call.</summary>
    public Setup<PowerTracesUserCaptureOptions>? UserSetup { get; set; }

    public BodySettings? Body { get; private set; }

    public HeaderSettings? Headers { get; private set; }

    /// <summary>The claims to record for a request: the default resolver (every claim but the
    /// hidden ones) or the app's own.</summary>
    public Func<Microsoft.AspNetCore.Http.HttpContext, ValueTask<IEnumerable<System.Security.Claims.Claim>?>>? User { get; set; }

    /// <summary>Works the settings out, once: each part's configuration section, then
    /// <c>services.Configure</c>, then its <c>configure</c>. Every user of this state calls it
    /// before reading.</summary>
    public CaptureState Load(IServiceProvider services)
    {
        if (_loaded)
        {
            return this;
        }

        lock (_gate)
        {
            if (_loaded)
            {
                return this;
            }

            var problems = PowerTracesProblems.For(services);
            var builder = Builder!;
            if (BodySetup is { } body)
            {
                Body = BodySettings.From(builder.GetOptions(services, "BodyCapture", body.Configure), problems);
            }

            if (HeaderSetup is { } headers)
            {
                Headers = HeaderSettings.From(builder.GetOptions(services, "HeaderCapture", headers.Configure), problems);
            }

            if (UserSetup is { } user)
            {
                var options = builder.GetOptions(services, "UserCapture", user.Configure);
                var hidden = new HashSet<string>(options.HiddenClaims.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
                User = context => new ValueTask<IEnumerable<System.Security.Claims.Claim>?>(context.User.Claims.Where(c => !UserClaims.IsHidden(c, hidden)));
            }

            _loaded = true;
        }

        return this;
    }

    /// <summary>One <c>AddXxxCapture</c> call's <c>configure</c>.</summary>
    public sealed record Setup<T>(Action<T>? Configure);

    public bool CapturesOutgoing => Body?.Outgoing == true || Headers?.Outgoing == true;

    public static CaptureState GetOrAdd(IServiceCollection services)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(CaptureState))?.ImplementationInstance is CaptureState existing)
        {
            return existing;
        }

        var state = new CaptureState();
        services.AddSingleton(state);
        return state;
    }

    /// <summary>The dashboard's and the collector's own paths, never recorded.</summary>
    public bool IsOwnPath(IServiceProvider services, string path)
    {
        var patterns = _ownPaths ??= services.GetServices<PowerTracesOwnEndpoint>()
            .Select(e => Compile(e.PathPattern))
            .OfType<Regex>()
            .ToArray();
        return Matches(patterns, path);
    }

    public static Regex? Compile(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static bool Matches(Regex[] patterns, string value)
    {
        foreach (var pattern in patterns)
        {
            try
            {
                if (pattern.IsMatch(value))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Too slow on this value: not a match.
            }
        }

        return false;
    }

    /// <summary>Compiles <paramref name="patterns"/>, reporting and leaving out the ones that
    /// aren't regular expressions.</summary>
    public static Regex[] CompilePaths(IEnumerable<string> patterns, string part, PowerTracesProblems problems)
    {
        var compiled = new List<Regex>();
        foreach (var pattern in patterns.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (Compile(pattern) is { } regex)
            {
                compiled.Add(regex);
            }
            else
            {
                problems.Report(part, PowerTracesProblemSeverity.Warning, $"ExcludePaths: '{pattern}' isn't a valid regular expression and is ignored.");
            }
        }

        return compiled.ToArray();
    }
}

/// <summary><see cref="PowerTracesBodyCaptureOptions"/>, checked and ready to use.</summary>
internal sealed class BodySettings
{
    public required bool Incoming { get; init; }

    public required bool Outgoing { get; init; }

    public required Regex[] ContentTypes { get; init; }

    public required int MaxBytes { get; init; }

    public required HashSet<string> HiddenFields { get; init; }

    public required Regex[] ExcludePaths { get; init; }

    /// <summary>Whether a body with this content type is recorded.</summary>
    public bool Captures(string? contentType)
    {
        if (BodyText.MediaType(contentType) is not { } media || !BodyText.IsText(media))
        {
            return false;
        }

        return ContentTypes.Length == 0 || CaptureState.Matches(ContentTypes, media);
    }

    public static BodySettings From(PowerTracesBodyCaptureOptions options, PowerTracesProblems problems)
    {
        const string Part = "BodyCapture";
        if (!options.Incoming && !options.Outgoing)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning, "Incoming and Outgoing are both off, so no body is recorded.");
        }

        var maxBytes = options.MaxBytes;
        if (maxBytes < 1)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning, $"MaxBytes must be at least 1 (found {maxBytes}); using the default, 16 KB.");
            maxBytes = 16 * 1024;
        }

        foreach (var type in options.ContentTypes.Where(t => !string.IsNullOrWhiteSpace(t) && !t.Contains('*')))
        {
            if (BodyText.MediaType(type) is not { } media || !BodyText.IsText(media))
            {
                problems.Report(Part, PowerTracesProblemSeverity.Warning,
                    $"ContentTypes: '{type}' isn't a text format, so its bodies aren't recorded. Only text formats (JSON, XML, form posts, text/*) can be.");
            }
        }

        return new BodySettings
        {
            Incoming = options.Incoming,
            Outgoing = options.Outgoing,
            ContentTypes = options.ContentTypes.Where(t => !string.IsNullOrWhiteSpace(t)).Select(BodyText.ContentTypePattern).ToArray(),
            MaxBytes = maxBytes,
            HiddenFields = new HashSet<string>(
                (options.UseDefaultHiddenFields ? PowerTracesBodyCaptureOptions.DefaultHiddenFields : [])
                    .Concat(options.HiddenFields)
                    .Where(f => !string.IsNullOrWhiteSpace(f))
                    .Select(BodyText.NormalizeName),
                StringComparer.Ordinal),
            ExcludePaths = CaptureState.CompilePaths(options.ExcludePaths, Part, problems),
        };
    }
}

/// <summary><see cref="PowerTracesHeaderCaptureOptions"/>, checked and ready to use.</summary>
internal sealed class HeaderSettings
{
    public required bool Incoming { get; init; }

    public required bool Outgoing { get; init; }

    /// <summary>Empty: every header.</summary>
    public required HashSet<string> Headers { get; init; }

    public required HashSet<string> Hidden { get; init; }

    public required Regex[] ExcludePaths { get; init; }

    /// <summary>Records <paramref name="headers"/> on <paramref name="activity"/> as
    /// <c>{prefix}&lt;name&gt;</c>: a string for one value (the usual case), a list only when the
    /// header came more than once.</summary>
    public void Record(Activity activity, string prefix, IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        foreach (var (name, values) in headers)
        {
            if (Headers.Count > 0 && !Headers.Contains(name))
            {
                continue;
            }

            if (Hidden.Contains(name))
            {
                activity.SetTag(prefix + name.ToLowerInvariant(), BodyText.Mask);
                continue;
            }

            var all = values.ToArray();
            if (all.Length > 0)
            {
                activity.SetTag(prefix + name.ToLowerInvariant(), all.Length == 1 ? all[0] : all);
            }
        }
    }

    public static HeaderSettings From(PowerTracesHeaderCaptureOptions options, PowerTracesProblems problems)
    {
        const string Part = "HeaderCapture";
        if (!options.Incoming && !options.Outgoing)
        {
            problems.Report(Part, PowerTracesProblemSeverity.Warning, "Incoming and Outgoing are both off, so no header is recorded.");
        }

        return new HeaderSettings
        {
            Incoming = options.Incoming,
            Outgoing = options.Outgoing,
            Headers = new HashSet<string>(options.Headers.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()), StringComparer.OrdinalIgnoreCase),
            Hidden = new HashSet<string>(
                (options.UseDefaultHiddenHeaders ? PowerTracesHeaderCaptureOptions.DefaultHiddenHeaders : [])
                    .Concat(options.HiddenHeaders)
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .Select(h => h.Trim()),
                StringComparer.OrdinalIgnoreCase),
            ExcludePaths = CaptureState.CompilePaths(options.ExcludePaths, Part, problems),
        };
    }
}
