using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PowerTraces.Internal;

namespace PowerTraces.Dashboard.Internal;

/// <summary>One mount's <see cref="PowerTracesDashboardSecurityOptions"/>, checked and ready to use:
/// the network check for the whole mount, and the token login for its API.</summary>
/// <remarks>
/// The page and its script/style files stay reachable without a login (they hold no telemetry, and
/// the login page is part of them); every API endpoint except sign-in and sign-out needs a valid
/// token. The token travels in an HttpOnly, SameSite=Strict cookie, or in an
/// <c>Authorization: Bearer</c> header. Cookie requests that change something (and sign-in itself)
/// must also carry the <see cref="RequestHeader"/> header, which a form or link on another site
/// can't add, so neither SameSite gaps (sibling subdomains) nor older browsers allow cross-site
/// request forgery.
/// </remarks>
internal sealed class DashboardSecurity
{
    public const string RequestHeader = "X-PowerTraces-Request";
    private const string Issuer = "PowerTraces.Dashboard";
    private const string UsernameItem = "PowerTraces.Dashboard.Username";
    private const string ExpiresItem = "PowerTraces.Dashboard.ExpiresAt";
    private static readonly TimeSpan MaxTokenLifetime = TimeSpan.FromDays(7);

    private readonly Dictionary<string, byte[]> _passwordHashes;
    private readonly JwtTokens? _tokens;
    private readonly TimeSpan _tokenLifetime;
    private readonly NetworkAllowList _networks;
    private readonly LoginThrottle _throttle;
    private readonly string _cookieName;
    private readonly string _cookiePath;

    // Signed-out tokens, until they would have expired anyway. Per process, like the random key.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revoked = new();

    private readonly string _apiPrefix;
    private readonly bool _showBlockedPage;
    private readonly string _title;

    public DashboardSecurity(string mountPrefix, PowerTracesDashboardSecurityOptions options, string title)
    {
        _networks = new NetworkAllowList(options.AllowedNetworks);
        _apiPrefix = mountPrefix + "/api";
        _showBlockedPage = options.ShowBlockedAddressPage;
        _title = title;

        _passwordHashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (username, password) in options.Users)
        {
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
            {
                throw new InvalidOperationException("PowerTraces dashboard users need both a user name and a password.");
            }

            _passwordHashes[username] = Hash(password);
        }

        if (options.TokenLifetime <= TimeSpan.Zero || options.TokenLifetime > MaxTokenLifetime)
        {
            throw new InvalidOperationException($"{nameof(PowerTracesDashboardSecurityOptions.TokenLifetime)} must be more than zero and at most 7 days.");
        }

        if (options.MaxFailedLogins < 1 || options.LockoutDuration < TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{nameof(PowerTracesDashboardSecurityOptions.MaxFailedLogins)} must be at least 1 and {nameof(PowerTracesDashboardSecurityOptions.LockoutDuration)} not negative.");
        }

        _tokenLifetime = options.TokenLifetime;
        _throttle = new LoginThrottle(options.MaxFailedLogins, options.LockoutDuration);

        if (_passwordHashes.Count > 0)
        {
            byte[] key;
            if (options.SigningKey is { } configured)
            {
                key = Encoding.UTF8.GetBytes(configured);
                if (key.Length < 32)
                {
                    throw new InvalidOperationException($"{nameof(PowerTracesDashboardSecurityOptions.SigningKey)} must be at least 32 characters long.");
                }
            }
            else
            {
                key = RandomNumberGenerator.GetBytes(32);
            }

            // The audience is the mount, so a token issued at "/otel/prod" isn't accepted at
            // "/otel/staging" even when both share a signing key.
            _tokens = new JwtTokens(key, Issuer, mountPrefix.Length == 0 ? "/" : mountPrefix);
        }

        _cookiePath = mountPrefix.Length == 0 ? "/" : mountPrefix;
        _cookieName = "powertraces_auth" + (mountPrefix.Length == 0
            ? ""
            : "_" + new string(mountPrefix.Trim('/').Select(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') ? c : '_').ToArray()));
    }

    public bool LoginEnabled => _tokens is not null;

    public bool NetworkRestricted => !_networks.IsEmpty;

    /// <summary>Requests from outside <see cref="PowerTracesDashboardSecurityOptions.AllowedNetworks"/>
    /// are refused: API calls and the dashboard's files always with a 404; a browser opening a page
    /// gets <see cref="BlockedAddressPage"/> (403) instead when
    /// <see cref="PowerTracesDashboardSecurityOptions.ShowBlockedAddressPage"/> is on.</summary>
    public IResult? CheckNetwork(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (_networks.IsEmpty || _networks.Contains(address))
        {
            return null;
        }

        var request = context.Request;
        // Contains rather than StartsWith: in a route group the path has the group's prefix in front.
        var path = request.Path.Value ?? "";
        var isApi = path.Contains(_apiPrefix + "/", StringComparison.OrdinalIgnoreCase) || path.EndsWith(_apiPrefix, StringComparison.OrdinalIgnoreCase);
        var isPageNavigation = HttpMethods.IsGet(request.Method) && request.Headers["Accept"].ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
        if (!_showBlockedPage || isApi || !isPageNavigation)
        {
            return Results.NotFound();
        }

        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return new BlockedAddressPage(_title, address is null ? "unknown" : NetworkAllowList.Normalize(address).ToString());
    }

    /// <summary>Headers for every response of a mount with a login: no framing (the login page
    /// can't be overlaid by another site), no MIME sniffing, no referrer leaving the site.</summary>
    public void AddResponseHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers["X-Frame-Options"] = "DENY";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        if (context.Request.Path.Value?.Contains("/api/", StringComparison.Ordinal) == true)
        {
            headers["Cache-Control"] = "no-store";
        }
    }

    /// <summary>The API's gate: <see langword="null"/> when the request carries a valid token (the
    /// user is then on <see cref="HttpContext.User"/>), else the 401/403 to send.</summary>
    public IResult? CheckToken(HttpContext context)
    {
        if (_tokens is null)
        {
            return null;
        }

        var fromCookie = false;
        string? token = null;
        var authorization = context.Request.Headers["Authorization"].ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authorization["Bearer ".Length..].Trim();
        }
        else if (context.Request.Cookies.TryGetValue(_cookieName, out var cookie))
        {
            token = cookie;
            fromCookie = true;
        }

        if (string.IsNullOrEmpty(token) || Validate(token) is not { } claims)
        {
            return Results.Unauthorized();
        }

        if (fromCookie && !IsSafeMethod(context.Request.Method) && !HasRequestHeader(context))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        context.Items[UsernameItem] = claims.Username;
        context.Items[ExpiresItem] = claims.ExpiresAt;
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, claims.Username), new Claim("jti", claims.TokenId)], "PowerTraces.Dashboard"));
        return null;
    }

    /// <summary>Sign-in, sign-out and "who am I", under <c>api/auth</c>. Sign-in and sign-out are
    /// mapped on <paramref name="open"/> (no token needed), the session on
    /// <paramref name="protectedApi"/>.</summary>
    public void MapAuthEndpoints(IEndpointRouteBuilder open, IEndpointRouteBuilder protectedApi)
    {
        open.MapPost("/api/auth/login", (LoginRequest request, HttpContext context) => Login(request, context));
        open.MapPost("/api/auth/logout", (HttpContext context) => Logout(context));

        protectedApi.MapGet("/auth/session", (HttpContext context) => Results.Ok(new SessionResponse(
            (string)context.Items[UsernameItem]!, (DateTimeOffset)context.Items[ExpiresItem]!)));
    }

    private IResult Login(LoginRequest request, HttpContext context)
    {
        if (_tokens is null)
        {
            return Results.NotFound();
        }

        if (!HasRequestHeader(context))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var now = DateTimeOffset.UtcNow;
        var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_throttle.RetryAfter(address, now) is { } wait)
        {
            var seconds = (int)Math.Ceiling(wait.TotalSeconds);
            context.Response.Headers["Retry-After"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(new ErrorResponse("Too many failed sign-ins. Try again later.", seconds), statusCode: StatusCodes.Status429TooManyRequests);
        }

        if (!CheckPassword(request.Username, request.Password))
        {
            _throttle.RecordFailure(address, now);
            return Results.Json(new ErrorResponse("Wrong user name or password.", null), statusCode: StatusCodes.Status401Unauthorized);
        }

        _throttle.RecordSuccess(address);

        var expiresAt = now + _tokenLifetime;
        var token = _tokens.Issue(request.Username!, Guid.NewGuid().ToString("N"), now, expiresAt);
        context.Response.Cookies.Append(_cookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = CookiePath(context),
            Expires = expiresAt,
            IsEssential = true,
        });

        return Results.Ok(new LoginResponse(request.Username!, expiresAt, token));
    }

    private IResult Logout(HttpContext context)
    {
        if (_tokens is null)
        {
            return Results.NotFound();
        }

        if (!HasRequestHeader(context))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var authorization = context.Request.Headers["Authorization"].ToString();
        var token = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorization["Bearer ".Length..].Trim()
            : context.Request.Cookies.TryGetValue(_cookieName, out var cookie) ? cookie : null;

        if (!string.IsNullOrEmpty(token) && Validate(token) is { } claims)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (id, expires) in _revoked)
            {
                if (expires <= now)
                {
                    _revoked.TryRemove(id, out _);
                }
            }

            _revoked[claims.TokenId] = claims.ExpiresAt;
        }

        context.Response.Cookies.Delete(_cookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = CookiePath(context),
        });
        return Results.NoContent();
    }

    /// <summary>The cookie covers the dashboard where the browser sees it, sub-folder and route group
    /// included (from the sign-in or sign-out request's own path), so the browser sends it back.</summary>
    private string CookiePath(HttpContext context)
    {
        var below = context.Request.Path.Value?.EndsWith("/logout", StringComparison.OrdinalIgnoreCase) == true ? "api/auth/logout" : "api/auth/login";
        var basePath = MountBase.Of(context.Request, below, _cookiePath == "/" ? "" : _cookiePath);
        return basePath.Length == 0 ? "/" : basePath;
    }

    private TokenClaims? Validate(string token)
    {
        var claims = _tokens!.Validate(token, DateTimeOffset.UtcNow);

        // A user removed from the configuration loses access at once, not when their token expires.
        return claims is not null && _passwordHashes.ContainsKey(claims.Username) && !_revoked.ContainsKey(claims.TokenId)
            ? claims
            : null;
    }

    private bool CheckPassword(string? username, string? password)
    {
        // Hash and compare even for an unknown user, so response time doesn't tell which names exist.
        var given = Hash(password ?? "");
        byte[]? stored = null;
        var known = username is not null && _passwordHashes.TryGetValue(username, out stored);
        var matches = CryptographicOperations.FixedTimeEquals(given, stored ?? UnknownUserHash);
        return known && matches && !string.IsNullOrEmpty(password);
    }

    private static readonly byte[] UnknownUserHash = RandomNumberGenerator.GetBytes(32);

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static bool HasRequestHeader(HttpContext context) =>
        context.Request.Headers.ContainsKey(RequestHeader);

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    internal sealed record LoginRequest(string? Username, string? Password);

    private sealed record LoginResponse(string Username, DateTimeOffset ExpiresAt, string Token);

    private sealed record SessionResponse(string Username, DateTimeOffset ExpiresAt);

    private sealed record ErrorResponse(string Error, int? RetryAfterSeconds);
}
