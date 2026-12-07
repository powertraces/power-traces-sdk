using System.Security.Claims;

namespace PowerTraces;

/// <summary>Settings for <c>AddPowerTraces(...).AddUserCapture()</c>, the default resolver: every
/// claim of the signed-in user is recorded as <c>user.&lt;claim&gt;</c>, except
/// <see cref="HiddenClaims"/>. From configuration: the <c>PowerTraces:UserCapture</c> section.</summary>
public sealed class PowerTracesUserCaptureOptions
{
    /// <summary>Claims that aren't recorded, by type, ignoring case: the full type
    /// (<c>http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress</c>) or its last
    /// part (<c>emailaddress</c>), or a short one such as <c>email</c>. Empty (the default): every
    /// claim is recorded.</summary>
    public IList<string> HiddenClaims { get; } = [];
}

/// <summary>How claims become span attributes.</summary>
internal static class UserClaims
{
    /// <summary><c>user.</c> and the claim's type, its last part when the type is a URI:
    /// <c>sub</c> → <c>user.sub</c>,
    /// <c>http://schemas.xmlsoap.org/ws/2005/05/identity/claims/role</c> → <c>user.role</c>.</summary>
    public static string Key(string claimType) => "user." + ShortType(claimType);

    public static string ShortType(string claimType)
    {
        var trimmed = claimType.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 ? trimmed : trimmed.Substring(slash + 1);
    }

    /// <summary>Whether <paramref name="claim"/> is one of <paramref name="hidden"/> (full or
    /// short types, already in the set ignoring case).</summary>
    public static bool IsHidden(Claim claim, HashSet<string> hidden) =>
        hidden.Count > 0 && (hidden.Contains(claim.Type) || hidden.Contains(ShortType(claim.Type)));

    /// <summary>The claims grouped by attribute key: one value as a string, several as a list.</summary>
    public static IEnumerable<KeyValuePair<string, object>> ToAttributes(IEnumerable<Claim> claims) =>
        claims
            .Where(c => !string.IsNullOrWhiteSpace(c.Type) && c.Value is not null)
            .GroupBy(c => Key(c.Type), StringComparer.Ordinal)
            .Select(g =>
            {
                var values = g.Select(c => c.Value).Distinct(StringComparer.Ordinal).ToArray();
                return new KeyValuePair<string, object>(g.Key, values.Length == 1 ? values[0] : values);
            });
}
