using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace PowerTraces;

/// <summary>Who made a request, as recorded on its span: <c>user.id</c>, <c>user.name</c>,
/// <c>user.email</c>, <c>user.roles</c>, plus any <see cref="Attributes"/>. Leave out what you
/// don't want recorded.</summary>
public sealed class PowerTracesUser
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Email { get; set; }

    public IList<string> Roles { get; } = [];

    /// <summary>Anything else to record on the span, such as <c>tenant.id</c>.</summary>
    public IDictionary<string, object?> Attributes { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>The user from <paramref name="principal"/>'s claims, the way the default resolver
    /// reads them with <paramref name="options"/>; <see langword="null"/> when nobody signed in.
    /// Call it from your own <see cref="PowerTracesUserCaptureOptions.Resolver"/> to add to it.</summary>
    public static PowerTracesUser? FromClaims(ClaimsPrincipal? principal, PowerTracesUserCaptureOptions? options = null)
    {
        options ??= new PowerTracesUserCaptureOptions();
        if (principal?.Identity is not { IsAuthenticated: true })
        {
            return null;
        }

        var user = new PowerTracesUser
        {
            Id = options.CaptureId ? First(principal, options.IdClaims, PowerTracesUserCaptureOptions.DefaultIdClaims) : null,
            Name = options.CaptureName ? First(principal, options.NameClaims, PowerTracesUserCaptureOptions.DefaultNameClaims) ?? principal.Identity.Name : null,
            Email = options.CaptureEmail ? First(principal, options.EmailClaims, PowerTracesUserCaptureOptions.DefaultEmailClaims) : null,
        };

        if (options.CaptureRoles)
        {
            IEnumerable<string> roleClaims = options.RoleClaims.Count > 0 ? options.RoleClaims : PowerTracesUserCaptureOptions.DefaultRoleClaims;
            foreach (var role in principal.Claims
                .Where(c => roleClaims.Contains(c.Type, StringComparer.OrdinalIgnoreCase))
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.Ordinal))
            {
                user.Roles.Add(role);
            }
        }

        return user;
    }

    private static string? First(ClaimsPrincipal principal, IList<string> configured, IReadOnlyList<string> defaults)
    {
        foreach (var type in configured.Count > 0 ? configured : (IEnumerable<string>)defaults)
        {
            if (principal.FindFirst(type)?.Value is { Length: > 0 } value)
            {
                return value;
            }
        }

        return null;
    }
}

/// <summary>Settings for <c>AddPowerTraces(...).AddUserCapture()</c>: recording who made each request
/// this app receives. From configuration: the <c>PowerTraces:UserCapture</c> section (all but
/// <see cref="Resolver"/>).</summary>
public sealed class PowerTracesUserCaptureOptions
{
    /// <summary>Works out the user from the request, once it has run (so after authentication).
    /// <see langword="null"/> (the default) reads the signed-in user's claims, as
    /// <see cref="PowerTracesUser.FromClaims"/> does. Return <see langword="null"/> to record no
    /// user for that request.</summary>
    public Func<HttpContext, PowerTracesUser?>? Resolver { get; set; }

    /// <summary>Record <c>user.id</c> (default <see langword="true"/>).</summary>
    public bool CaptureId { get; set; } = true;

    /// <summary>Record <c>user.name</c> (default <see langword="true"/>).</summary>
    public bool CaptureName { get; set; } = true;

    /// <summary>Record <c>user.email</c> (default <see langword="true"/>).</summary>
    public bool CaptureEmail { get; set; } = true;

    /// <summary>Record <c>user.roles</c> (default <see langword="true"/>).</summary>
    public bool CaptureRoles { get; set; } = true;

    /// <summary>Claims read for the id, the first one found wins. Empty: <see cref="DefaultIdClaims"/>.</summary>
    public IList<string> IdClaims { get; } = [];

    /// <summary>Claims read for the name. Empty: <see cref="DefaultNameClaims"/>, then the identity's name.</summary>
    public IList<string> NameClaims { get; } = [];

    /// <summary>Claims read for the email. Empty: <see cref="DefaultEmailClaims"/>.</summary>
    public IList<string> EmailClaims { get; } = [];

    /// <summary>Claims read for the roles, all of them. Empty: <see cref="DefaultRoleClaims"/>.</summary>
    public IList<string> RoleClaims { get; } = [];

    public static IReadOnlyList<string> DefaultIdClaims { get; } = ["sub", ClaimTypes.NameIdentifier, "oid", "uid"];

    public static IReadOnlyList<string> DefaultNameClaims { get; } = ["name", ClaimTypes.Name, "preferred_username", "unique_name"];

    public static IReadOnlyList<string> DefaultEmailClaims { get; } = ["email", ClaimTypes.Email, "upn"];

    public static IReadOnlyList<string> DefaultRoleClaims { get; } = ["role", "roles", ClaimTypes.Role];
}
