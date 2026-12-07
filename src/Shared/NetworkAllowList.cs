using System.Net;
using System.Net.Sockets;

namespace PowerTraces.Internal;

/// <summary>The addresses and CIDR ranges a dashboard mount or collector answers (their
/// <c>AllowedNetworks</c> options). Its own matcher rather than an IPNetwork type, because the
/// framework's differs between ASP.NET Core 6 and 10. Linked into PowerTraces.Dashboard and
/// PowerTraces.Collector, each compiling its own internal copy.</summary>
internal sealed class NetworkAllowList
{
    private readonly List<(byte[] Prefix, int Bits)> _networks = [];

    public NetworkAllowList(IEnumerable<string> entries)
    {
        foreach (var raw in entries)
        {
            var entry = raw.Trim();
            var slash = entry.IndexOf('/');
            var addressText = slash < 0 ? entry : entry[..slash];

            if (!IPAddress.TryParse(addressText, out var address))
            {
                throw new InvalidOperationException($"AllowedNetworks: '{raw}' is not an IP address or CIDR range (e.g. \"10.0.0.0/8\").");
            }

            var bytes = Normalize(address).GetAddressBytes();
            var maxBits = bytes.Length * 8;
            var bits = maxBits;
            if (slash >= 0 && (!int.TryParse(entry[(slash + 1)..], out bits) || bits < 0 || bits > maxBits))
            {
                throw new InvalidOperationException($"AllowedNetworks: '{raw}' has a prefix length outside 0-{maxBits}.");
            }

            _networks.Add((bytes, bits));
        }
    }

    public bool IsEmpty => _networks.Count == 0;

    public bool Contains(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        var bytes = Normalize(address).GetAddressBytes();
        foreach (var (prefix, bits) in _networks)
        {
            if (prefix.Length == bytes.Length && Matches(prefix, bytes, bits))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Kestrel reports IPv4 clients on a dual-stack socket as "::ffff:10.1.2.3"; compare
    /// those as the IPv4 address they are, so "10.0.0.0/8" matches them.</summary>
    public static IPAddress Normalize(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool Matches(byte[] prefix, byte[] address, int bits)
    {
        var whole = bits / 8;
        for (var i = 0; i < whole; i++)
        {
            if (prefix[i] != address[i])
            {
                return false;
            }
        }

        var rest = bits % 8;
        if (rest == 0)
        {
            return true;
        }

        var mask = (byte)(0xFF << (8 - rest));
        return (prefix[whole] & mask) == (address[whole] & mask);
    }
}
