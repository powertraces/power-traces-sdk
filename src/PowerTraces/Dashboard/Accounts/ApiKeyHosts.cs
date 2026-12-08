namespace PowerTraces.Dashboard.Accounts;

/// <summary>The sites a frontend API key (one a web app's frontend sends with, see
/// <see cref="ApiKeySettings.Frontend"/>) may be used from. The collector accepts such a key only
/// on requests whose <c>Origin</c> (or, without one, <c>Referer</c>) is one of them; a server key
/// has no sites and is accepted from any sender.
///
/// Each entry is a host, optionally with a port: <c>app.example.com</c>,
/// <c>localhost:5173</c>, or <c>*.example.com</c> for every subdomain (not example.com itself).
/// Without a port, any port matches. A full address such as <c>https://app.example.com/</c> is
/// accepted and kept as its host.
///
/// This stops other websites from sending with a key copied out of your frontend. It is not a
/// secret: a script outside a browser can set any <c>Origin</c> it likes.</summary>
public static class ApiKeyHosts
{
    private const int MaxHostLength = 253;

    /// <summary>Whether a request from <paramref name="origin"/> (an <c>Origin</c> header, or a
    /// <c>Referer</c> address) may use a key limited to <paramref name="hosts"/>. True for any
    /// request when <paramref name="hosts"/> is empty.</summary>
    public static bool Allows(IReadOnlyList<string> hosts, string? origin)
    {
        if (hosts.Count == 0)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(origin) || !Uri.TryCreate(origin!.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.Host))
        {
            // No origin ("null" from a sandboxed page or a file, or none at all): not one of the sites.
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        foreach (var entry in hosts)
        {
            if (Matches(entry, host, uri.Port))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The sites as stored: trimmed, lower case, without scheme or path, duplicates
    /// removed; null when there are none. Throws <see cref="AccountException"/> for one that isn't
    /// a host.</summary>
    public static List<string>? Normalize(IEnumerable<string>? hosts)
    {
        if (hosts is null)
        {
            return null;
        }

        var result = new List<string>();
        foreach (var raw in hosts)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var entry = NormalizeOne(raw.Trim());
            if (!result.Contains(entry, StringComparer.Ordinal))
            {
                result.Add(entry);
            }
        }

        if (result.Count > PowerTracesAccounts.MaxHostsPerKey)
        {
            throw new AccountException($"A key can be limited to at most {PowerTracesAccounts.MaxHostsPerKey} sites.");
        }

        return result.Count == 0 ? null : result;
    }

    private static string NormalizeOne(string value)
    {
        var entry = value;
        var scheme = entry.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            entry = entry[(scheme + 3)..];
        }

        var path = entry.IndexOfAny(['/', '?', '#']);
        if (path >= 0)
        {
            entry = entry[..path];
        }

        entry = entry.ToLowerInvariant();
        if (!TrySplit(entry, out var host, out var port) || !IsHost(host))
        {
            throw new AccountException($"\"{value}\" isn't a site. Use a host such as app.example.com, localhost:5173 or *.example.com.");
        }

        return port is null ? host : $"{host}:{port}";
    }

    private static bool Matches(string entry, string host, int port)
    {
        if (!TrySplit(entry, out var pattern, out var entryPort) || (entryPort is { } p && p != port))
        {
            return false;
        }

        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            // "*.example.com": any subdomain, at any depth, but not example.com itself.
            return host.Length > pattern.Length - 1 && host.EndsWith(pattern[1..], StringComparison.Ordinal);
        }

        return string.Equals(pattern, host, StringComparison.Ordinal);
    }

    /// <summary>Splits <c>host[:port]</c>; IPv6 hosts are written in brackets, <c>[::1]:8080</c>.</summary>
    private static bool TrySplit(string entry, out string host, out int? port)
    {
        host = entry;
        port = null;
        var colon = entry.LastIndexOf(':');
        if (colon < 0 || (entry.StartsWith("[", StringComparison.Ordinal) && colon < entry.IndexOf(']')))
        {
            return entry.Length > 0;
        }

        if (!int.TryParse(entry[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            || number is < 1 or > 65535)
        {
            return false;
        }

        host = entry[..colon];
        port = number;
        return host.Length > 0;
    }

    private static bool IsHost(string host)
    {
        if (host.Length > MaxHostLength)
        {
            return false;
        }

        if (host.StartsWith("[", StringComparison.Ordinal) && host.EndsWith("]", StringComparison.Ordinal))
        {
            return Uri.CheckHostName(host[1..^1]) == UriHostNameType.IPv6;
        }

        var wildcard = host.StartsWith("*.", StringComparison.Ordinal);
        var kind = Uri.CheckHostName(wildcard ? host[2..] : host);
        return kind == UriHostNameType.Dns || (!wildcard && kind == UriHostNameType.IPv4);
    }
}
