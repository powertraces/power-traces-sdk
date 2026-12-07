namespace PowerTraces.Dashboard;

/// <summary>Who may open a dashboard mount, passed to
/// <c>MapPowerTracesDashboard(..., configureSecurity: s => ...)</c>. Unset, the dashboard is open to
/// anyone who can reach the app, as it always was.</summary>
/// <remarks>
/// Two independent locks, either or both of which can be turned on:
/// <list type="bullet">
/// <item><b>Login</b> (<see cref="Users"/>, the admins; other users are added by an admin on the
/// dashboard): people sign in on the dashboard's own login page and
/// get a signed JSON Web Token (HS256), kept in an HttpOnly, SameSite=Strict cookie scoped to the
/// mount, so page scripts can't read it and other sites can't send it. Scripts and other tools can
/// send the same token as <c>Authorization: Bearer …</c> instead (the login response returns it).
/// The token expires after <see cref="TokenLifetime"/>; signing out revokes it.</item>
/// <item><b>Network</b> (<see cref="AllowedNetworks"/>): the API refuses every other address
/// before any login is checked. Opening the dashboard from such an address shows a page with that
/// address on it, so the person can ask for it to be added (turn off with
/// <see cref="ShowBlockedAddressPage"/>).</item>
/// </list>
/// </remarks>
public sealed class PowerTracesDashboardSecurityOptions
{
    /// <summary>The admin accounts: user name → password (case-sensitive). Leave empty for no login.
    /// Admins can do everything, and add the other users (and the collector's API keys) from the
    /// dashboard; those are kept in the database (see <see cref="AccountStore"/>), not here. Read
    /// passwords from configuration or a secret store, never from source.</summary>
    public IDictionary<string, string> Users { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Adds an account to <see cref="Users"/>.</summary>
    public PowerTracesDashboardSecurityOptions AddUser(string username, string password)
    {
        Users[username] = password;
        return this;
    }

    /// <summary>The store (by its name, as in the dashboard's store picker) that keeps the users and
    /// collector API keys admins add from the dashboard. Leave unset for the first registered
    /// store. When the collector runs in another app, set its
    /// <c>PowerTracesCollectorOptions.ApiKeyStore</c> to the same database.</summary>
    public string? AccountStore { get; set; }

    /// <summary>The secret the tokens are signed with: at least 32 characters, from configuration
    /// or a secret store. Set it whenever the app runs on more than one server, or people should
    /// stay signed in across restarts. Left unset, each process picks a random key at startup:
    /// everyone signs in again after a restart, and a token from one server isn't accepted by
    /// another.</summary>
    public string? SigningKey { get; set; }

    /// <summary>How long a sign-in lasts (default 8 hours, at most 7 days).</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>The only addresses the dashboard answers: single addresses (<c>"192.168.1.20"</c>,
    /// <c>"::1"</c>) or ranges in CIDR form (<c>"10.0.0.0/8"</c>, <c>"fd00::/8"</c>). Leave empty to
    /// accept every address. Behind a reverse proxy or load balancer, the app must use
    /// <c>UseForwardedHeaders</c> with that proxy listed in <c>KnownProxies</c>/<c>KnownNetworks</c>,
    /// otherwise every request seems to come from the proxy's own address.</summary>
    public IList<string> AllowedNetworks { get; } = new List<string>();

    /// <summary>When a machine outside <see cref="AllowedNetworks"/> opens the dashboard, show it a
    /// page with its own address, as the server sees it, to send to whoever manages the list
    /// (default <see langword="true"/>). Set to <see langword="false"/> to answer 404 instead, as if
    /// nothing were mounted here. Either way the API and the dashboard's files stay closed to that
    /// address.</summary>
    public bool ShowBlockedAddressPage { get; set; } = true;

    /// <summary>Failed sign-ins from one address before that address must wait
    /// <see cref="LockoutDuration"/> (default 5).</summary>
    public int MaxFailedLogins { get; set; } = 5;

    /// <summary>How long an address is refused after <see cref="MaxFailedLogins"/> failed sign-ins
    /// (default 15 minutes).</summary>
    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);
}
