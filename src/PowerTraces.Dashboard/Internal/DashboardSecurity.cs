using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard.Accounts;
using PowerTraces.Dashboard.Query;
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
    private const string AdminItem = "PowerTraces.Dashboard.IsAdmin";
    private const string StoresItem = "PowerTraces.Dashboard.Stores";
    // Token ids say what kind of account signed in: "a.<id>" for an admin from the settings,
    // "u.<id>.<stores>" for a user from the databases, <stores> being each store the user signed in
    // to with their security stamp there: the token opens a store only while that stamp is still
    // the user's in it (a new password or deleting the user changes it).
    private const string AdminTokenPrefix = "a.";
    private const string UserTokenPrefix = "u.";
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
    // Each store's users and API keys (null for a store without a Settings table), in the order
    // the dashboard lists the stores.
    private IReadOnlyList<(string Name, PowerTracesAccounts? Accounts)> _stores = [];

    public DashboardSecurity(string mountPrefix, PowerTracesDashboardSecurityOptions options, string title)
    {
        _networks = new NetworkAllowList(options.AllowedNetworks);
        _apiPrefix = mountPrefix + "/api";
        _showBlockedPage = options.ShowBlockedAddressPage;
        _title = title;

        _passwordHashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (username, password) in options.Admins)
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

    /// <summary>The stores users sign in to: each keeps its own users and API keys. Only with a
    /// login: without an admin account there's no one to manage them.</summary>
    public void UseAccounts(IEnumerable<(string Name, IDashboardStore Store)> stores, PowerTracesProblems problems)
    {
        if (!LoginEnabled)
        {
            return;
        }

        _stores = stores.Select(s => (s.Name, PowerTracesAccounts.For(s.Store))).ToList();
        foreach (var (name, _) in _stores.Where(s => s.Accounts is null))
        {
            problems.Report("Dashboard", PowerTracesProblemSeverity.Warning,
                $"Database \"{name}\" can't keep dashboard users and API keys (it has no Settings table): only the admins from the settings can open it.");
        }
    }

    /// <summary>Whether the signed-in account may open the store named <paramref name="store"/>:
    /// an admin may open every store, a user the stores they signed in to. True without a login.</summary>
    public bool CanAccess(HttpContext context, string store) =>
        !LoginEnabled || IsAdmin(context) || (context.Items[StoresItem] is IReadOnlyCollection<string> allowed && allowed.Contains(store, StringComparer.Ordinal));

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
    public async Task<IResult?> CheckTokenAsync(HttpContext context)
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

        TokenClaims? claims;
        IReadOnlyList<string>? stores;
        try
        {
            (claims, stores) = string.IsNullOrEmpty(token) ? (null, null) : await ValidateAsync(token, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unavailable();
        }

        if (claims is null)
        {
            return Results.Unauthorized();
        }

        if (fromCookie && !IsSafeMethod(context.Request.Method) && !HasRequestHeader(context))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        context.Items[UsernameItem] = claims.Username;
        context.Items[ExpiresItem] = claims.ExpiresAt;
        context.Items[AdminItem] = IsAdminToken(claims);
        context.Items[StoresItem] = stores ?? [];
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, claims.Username), new Claim("jti", claims.TokenId)], "PowerTraces.Dashboard"));
        return null;
    }

    /// <summary>Sign-in, sign-out and "who am I", under <c>api/auth</c>. Sign-in and sign-out are
    /// mapped on <paramref name="open"/> (no token needed), the session on
    /// <paramref name="protectedApi"/>.</summary>
    public void MapAuthEndpoints(IEndpointRouteBuilder open, IEndpointRouteBuilder protectedApi)
    {
        open.MapPost("/api/auth/login", (LoginRequest request, HttpContext context) => LoginAsync(request, context));
        open.MapPost("/api/auth/logout", (Func<HttpContext, Task<IResult>>)LogoutAsync);

        protectedApi.MapGet("/auth/session", (HttpContext context) =>
        {
            if (!LoginEnabled)
            {
                return Results.NotFound();
            }

            var isAdmin = IsAdmin(context);
            return Results.Ok(new SessionResponse(
                (string)context.Items[UsernameItem]!, (DateTimeOffset)context.Items[ExpiresItem]!,
                isAdmin, CanChangePassword: !isAdmin,
                CanManageAccounts: isAdmin && _stores.Any(s => s.Accounts is not null),
                CanTestCollector: isAdmin && context.RequestServices.GetService<IPowerTracesCollectorCheck>() is not null));
        });

        protectedApi.MapPost("/auth/password", (ChangePasswordRequest request, HttpContext context) => ChangeOwnPasswordAsync(request, context));
    }

    /// <summary>The users and API keys of the store <paramref name="store"/>, under
    /// <c>admin</c> in that store's API, for admins only.</summary>
    public void MapAdminEndpoints(IEndpointRouteBuilder protectedApi, string store)
    {
        Task<IResult> AsAdminAsync(HttpContext context, Func<PowerTracesAccounts, Task<IResult>> action) => this.AsAdminAsync(context, store, action);

        protectedApi.MapGet("/admin/users", (Func<HttpContext, Task<IResult>>)(context => AsAdminAsync(context, async accounts => Results.Ok(new UsersResponse(
            _passwordHashes.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
            await accounts.ListUsersAsync(context.RequestAborted).ConfigureAwait(false))))));

        protectedApi.MapPost("/admin/users", (NewUserRequest request, HttpContext context) => AsAdminAsync(context, async accounts =>
        {
            await accounts.AddUserAsync(request.Username ?? "", request.Password ?? "", Username(context), _passwordHashes.Keys, context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }));

        protectedApi.MapPut("/admin/users/{username}/password", (string username, SetPasswordRequest request, HttpContext context) => AsAdminAsync(context, async accounts =>
        {
            await accounts.SetPasswordAsync(username, request.Password ?? "", context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }));

        protectedApi.MapDelete("/admin/users/{username}", (string username, HttpContext context) => AsAdminAsync(context, async accounts =>
        {
            await accounts.DeleteUserAsync(username, context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }));

        protectedApi.MapGet("/admin/api-keys", (Func<HttpContext, Task<IResult>>)(context => AsAdminAsync(context, async accounts =>
            Results.Ok(await accounts.ListApiKeysAsync(context.RequestAborted).ConfigureAwait(false)))));

        protectedApi.MapPost("/admin/api-keys", (NewApiKeyRequest request, HttpContext context) => AsAdminAsync(context, async accounts =>
            Results.Ok(await accounts.CreateApiKeyAsync(request.Name ?? "", request.Settings(), Username(context), context.RequestAborted).ConfigureAwait(false))));

        protectedApi.MapPut("/admin/api-keys/{id:guid}", (Guid id, ApiKeySettingsRequest request, HttpContext context) => AsAdminAsync(context, async accounts =>
            Results.Ok(await accounts.UpdateApiKeyAsync(id, request.Settings(), context.RequestAborted).ConfigureAwait(false))));

        // Where apps should send to, for the "How to send" part of the API keys page.
        protectedApi.MapGet("/admin/collector", (Func<HttpContext, Task<IResult>>)(context => AsAdminAsync(context, _ =>
            Task.FromResult(context.RequestServices.GetService<IPowerTracesCollectorCheck>() is { } check
                ? Results.Ok(new CollectorResponse(store, check.GetEndpoints(AddressOf(context.Request))))
                : Results.Json(new ErrorResponse("This app has no collector: add .AddCollector() to services.AddPowerTraces().", null), statusCode: StatusCodes.Status404NotFound)))));

        // Sends a test span or log to this app's own collector, as another app would, to this store.
        protectedApi.MapPost("/admin/collector/test", (CollectorTestRequest request, HttpContext context) => AsAdminAsync(context, async _ =>
        {
            if (context.RequestServices.GetService<IPowerTracesCollectorCheck>() is not { } check)
            {
                return Results.Json(new ErrorResponse("This app has no collector: add .AddCollector() to services.AddPowerTraces().", null), statusCode: StatusCodes.Status404NotFound);
            }

            var signal = string.Equals(request.Signal, ApiKeySignals.Logs, StringComparison.OrdinalIgnoreCase) ? ApiKeySignals.Logs : ApiKeySignals.Traces;
            return Results.Ok(await check.RunAsync(store, request.ApiKey, signal, AddressOf(context.Request), context.RequestAborted).ConfigureAwait(false));
        }));

        protectedApi.MapDelete("/admin/api-keys/{id:guid}", (Guid id, HttpContext context) => AsAdminAsync(context, async accounts =>
        {
            await accounts.DeleteApiKeyAsync(id, context.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }));
    }

    /// <summary>Runs <paramref name="action"/> on <paramref name="store"/>'s accounts for an admin:
    /// 404 without a login (there are no admins then), 403 for anyone else, 400 when the store can't
    /// keep accounts; a refused change is a 400 with the reason.</summary>
    private async Task<IResult> AsAdminAsync(HttpContext context, string store, Func<PowerTracesAccounts, Task<IResult>> action)
    {
        if (!LoginEnabled)
        {
            return Results.NotFound();
        }

        if (!IsAdmin(context))
        {
            return Results.Json(new ErrorResponse("Only an admin can do this.", null), statusCode: StatusCodes.Status403Forbidden);
        }

        if (AccountsOf(store) is not { } accounts)
        {
            return Results.Json(new ErrorResponse($"\"{store}\" can't keep dashboard users and API keys: it has no Settings table.", null), statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return await action(accounts).ConfigureAwait(false);
        }
        catch (AccountException ex)
        {
            return Results.Json(new ErrorResponse(ex.Message, null), statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unavailable();
        }
    }

    /// <summary>A user from the databases sets their own password, giving the current one: in
    /// every store they're signed in to where it's still the current one. Their other sessions end;
    /// this one gets a new token.</summary>
    private async Task<IResult> ChangeOwnPasswordAsync(ChangePasswordRequest request, HttpContext context)
    {
        if (!LoginEnabled)
        {
            return Results.NotFound();
        }

        if (IsAdmin(context))
        {
            return Results.Json(new ErrorResponse("This account's password is set in the app's settings.", null), statusCode: StatusCodes.Status400BadRequest);
        }

        var username = Username(context)!;
        var now = DateTimeOffset.UtcNow;
        var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_throttle.RetryAfter(address, now) is { } wait)
        {
            return TooManyAttempts(context, wait);
        }

        var signedIn = context.Items[StoresItem] as IReadOnlyList<string> ?? [];
        try
        {
            var matching = new List<(string Name, PowerTracesAccounts Accounts)>();
            foreach (var name in signedIn)
            {
                if (AccountsOf(name) is { } accounts
                    && await accounts.CheckPasswordAsync(username, request.CurrentPassword ?? "", context.RequestAborted).ConfigureAwait(false) is not null)
                {
                    matching.Add((name, accounts));
                }
            }

            if (matching.Count == 0)
            {
                _throttle.RecordFailure(address, now);
                return Results.Json(new ErrorResponse("The current password is wrong.", null), statusCode: StatusCodes.Status400BadRequest);
            }

            var stamps = new List<StoreStamp>();
            foreach (var (name, accounts) in matching)
            {
                await accounts.SetPasswordAsync(username, request.NewPassword ?? "", context.RequestAborted).ConfigureAwait(false);
                if (await accounts.StampOfAsync(username, context.RequestAborted).ConfigureAwait(false) is { } stamp)
                {
                    stamps.Add(new StoreStamp(name, stamp));
                }
            }

            return SignIn(context, username, UserTokenId(stamps));
        }
        catch (AccountException ex)
        {
            return Results.Json(new ErrorResponse(ex.Message, null), statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unavailable();
        }
    }

    /// <summary>Whether the store's database can keep users and API keys (it has a Settings table).</summary>
    public bool KeepsAccounts(string store) => AccountsOf(store) is not null;

    private PowerTracesAccounts? AccountsOf(string store) =>
        _stores.FirstOrDefault(s => string.Equals(s.Name, store, StringComparison.Ordinal)).Accounts;

    private static bool IsAdmin(HttpContext context) => context.Items[AdminItem] is true;

    private static string? Username(HttpContext context) => context.Items[UsernameItem] as string;

    private static IResult Unavailable() =>
        Results.Json(new ErrorResponse("The store that keeps the dashboard's users can't be reached right now.", null), statusCode: StatusCodes.Status503ServiceUnavailable);

    private static IResult TooManyAttempts(HttpContext context, TimeSpan wait)
    {
        var seconds = (int)Math.Ceiling(wait.TotalSeconds);
        context.Response.Headers["Retry-After"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(new ErrorResponse("Too many failed attempts. Try again later.", seconds), statusCode: StatusCodes.Status429TooManyRequests);
    }

    private async Task<IResult> LoginAsync(LoginRequest request, HttpContext context)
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
            return TooManyAttempts(context, wait);
        }

        string? tokenId;
        try
        {
            tokenId = await CheckPasswordAsync(request.Username, request.Password, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unavailable();
        }

        if (tokenId is null)
        {
            _throttle.RecordFailure(address, now);
            return Results.Json(new ErrorResponse("Wrong user name or password.", null), statusCode: StatusCodes.Status401Unauthorized);
        }

        _throttle.RecordSuccess(address);
        return SignIn(context, request.Username!, tokenId);
    }

    /// <summary>Issues a token for <paramref name="username"/> and sets the cookie.</summary>
    private IResult SignIn(HttpContext context, string username, string tokenId)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now + _tokenLifetime;
        var token = _tokens!.Issue(username, tokenId, now, expiresAt);
        context.Response.Cookies.Append(_cookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = CookiePath(context),
            Expires = expiresAt,
            IsEssential = true,
        });

        return Results.Ok(new LoginResponse(username, expiresAt, token));
    }

    private async Task<IResult> LogoutAsync(HttpContext context)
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

        TokenClaims? claims = null;
        try
        {
            claims = string.IsNullOrEmpty(token) ? null : (await ValidateAsync(token, context.RequestAborted).ConfigureAwait(false)).Claims;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The cookie is still removed below.
        }

        if (claims is not null)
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

    /// <summary>The token's claims and the stores it opens now (null for an admin: every store);
    /// no claims when it isn't valid, or opens no store any more.</summary>
    private async Task<(TokenClaims? Claims, IReadOnlyList<string>? Stores)> ValidateAsync(string token, CancellationToken ct)
    {
        var claims = _tokens!.Validate(token, DateTimeOffset.UtcNow);
        if (claims is null || _revoked.ContainsKey(claims.TokenId))
        {
            return (null, null);
        }

        // An admin removed from the configuration loses access at once, not when their token expires.
        if (IsAdminToken(claims))
        {
            return (claims, null);
        }

        // A user from the databases: in each store they signed in to, only while they still exist
        // there with the same password, and while no admin of the same name was added to the
        // settings since.
        if (_passwordHashes.ContainsKey(claims.Username) || ParseUserTokenId(claims.TokenId) is not { } signedIn)
        {
            return (null, null);
        }

        var open = new List<string>();
        Exception? failure = null;
        foreach (var (name, stamp) in signedIn)
        {
            if (AccountsOf(name) is not { } accounts)
            {
                continue;
            }

            try
            {
                var current = await accounts.StampOfAsync(claims.Username, ct).ConfigureAwait(false);
                if (current is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(current), Encoding.UTF8.GetBytes(stamp)))
                {
                    open.Add(name);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // That store's database can't be read right now: the others still open.
                failure = ex;
            }
        }

        if (open.Count == 0 && failure is not null)
        {
            throw failure;
        }

        return open.Count == 0 ? (null, null) : (claims, open);
    }

    private bool IsAdminToken(TokenClaims claims) =>
        claims.TokenId.StartsWith(AdminTokenPrefix, StringComparison.Ordinal) && _passwordHashes.ContainsKey(claims.Username);

    /// <summary>The new token's id when the password is right: an admin's from the settings, or
    /// else a user's, listing every store where the user has that name and password; null when
    /// none has. A store that can't be reached is skipped (and reported); when none can, this throws.</summary>
    private async Task<string?> CheckPasswordAsync(string? username, string? password, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        // Hash and compare even for an unknown user, so response time doesn't tell which names exist.
        var given = Hash(password);
        var isAdmin = _passwordHashes.TryGetValue(username, out var stored);
        var matches = CryptographicOperations.FixedTimeEquals(given, stored ?? UnknownUserHash);
        if (isAdmin)
        {
            return matches ? AdminTokenPrefix + Guid.NewGuid().ToString("N") : null;
        }

        var stamps = new List<StoreStamp>();
        Exception? failure = null;
        var reachable = 0;
        foreach (var (name, accounts) in _stores)
        {
            if (accounts is null)
            {
                continue;
            }

            try
            {
                if (await accounts.CheckPasswordAsync(username, password, ct).ConfigureAwait(false) is { } stamp)
                {
                    stamps.Add(new StoreStamp(name, stamp));
                }

                reachable++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure = ex;
            }
        }

        if (stamps.Count == 0 && reachable == 0 && failure is not null)
        {
            throw failure;
        }

        return stamps.Count == 0 ? null : UserTokenId(stamps);
    }

    private sealed record StoreStamp(string Store, string Stamp);

    private static string UserTokenId(IEnumerable<StoreStamp> stamps)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(stamps.Select(s => new[] { s.Store, s.Stamp }).ToArray());
        return UserTokenPrefix + Guid.NewGuid().ToString("N") + "." + Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static List<StoreStamp>? ParseUserTokenId(string tokenId)
    {
        if (!tokenId.StartsWith(UserTokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var dot = tokenId.IndexOf('.', UserTokenPrefix.Length);
        if (dot < 0)
        {
            return null;
        }

        try
        {
            var encoded = tokenId[(dot + 1)..].Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight(encoded.Length + ((4 - (encoded.Length % 4)) % 4), '=');
            var pairs = System.Text.Json.JsonSerializer.Deserialize<string[][]>(Convert.FromBase64String(encoded));
            return pairs?.Where(p => p.Length == 2).Select(p => new StoreStamp(p[0], p[1])).ToList();
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static readonly byte[] UnknownUserHash = RandomNumberGenerator.GetBytes(32);

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static bool HasRequestHeader(HttpContext context) =>
        context.Request.Headers.ContainsKey(RequestHeader);

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    internal sealed record LoginRequest(string? Username, string? Password);

    private sealed record LoginResponse(string Username, DateTimeOffset ExpiresAt, string Token);

    private sealed record SessionResponse(string Username, DateTimeOffset ExpiresAt, bool IsAdmin, bool CanChangePassword, bool CanManageAccounts, bool CanTestCollector);

    internal sealed record CollectorTestRequest(string? ApiKey, string? Signal);

    /// <summary>Where the browser reached the dashboard, the app's path base included.</summary>
    private static PowerTracesRequestAddress AddressOf(HttpRequest request) =>
        new(request.Scheme, request.Host.HasValue ? request.Host.Value! : "localhost", request.PathBase.HasValue ? request.PathBase.Value!.TrimEnd('/') : "");

    private sealed record CollectorResponse(string Database, PowerTracesCollectorEndpoints Endpoints);

    internal sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

    internal sealed record NewUserRequest(string? Username, string? Password);

    internal sealed record SetPasswordRequest(string? Password);

    internal sealed record NewApiKeyRequest(string? Name, bool Frontend, List<string>? Hosts, List<string>? Signals, int? RequestsPerMinute)
    {
        public ApiKeySettings Settings() => new(Frontend, Hosts, Signals, RequestsPerMinute);
    }

    internal sealed record ApiKeySettingsRequest(bool Frontend, List<string>? Hosts, List<string>? Signals, int? RequestsPerMinute)
    {
        public ApiKeySettings Settings() => new(Frontend, Hosts, Signals, RequestsPerMinute);
    }

    private sealed record UsersResponse(IReadOnlyList<string> Admins, IReadOnlyList<DashboardUserDto> Users);

    private sealed record ErrorResponse(string Error, int? RetryAfterSeconds);
}
