using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PowerTraces.Dashboard.Internal;

/// <summary>The dashboard's own JSON Web Tokens: HS256 only, issued and checked by this package, so
/// it needs no JWT library and no authentication scheme registered in the host app. Validation
/// accepts exactly the header this class writes, which rules out "alg: none" and algorithm
/// confusion by construction.</summary>
internal sealed class JwtTokens(byte[] key, string issuer, string audience)
{
    // {"alg":"HS256","typ":"JWT"}, the only header ever issued or accepted.
    private static readonly string Header = Base64Url(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);
    private const int MaxTokenLength = 4096;

    public string Issue(string subject, string tokenId, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        var payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["iss"] = issuer,
            ["aud"] = audience,
            ["sub"] = subject,
            ["jti"] = tokenId,
            ["iat"] = issuedAt.ToUnixTimeSeconds(),
            ["nbf"] = issuedAt.ToUnixTimeSeconds(),
            ["exp"] = expiresAt.ToUnixTimeSeconds(),
        });

        var unsigned = Header + "." + Base64Url(Encoding.UTF8.GetBytes(payload));
        return unsigned + "." + Base64Url(Sign(unsigned));
    }

    /// <summary>The token's claims when its signature, issuer, audience and lifetime check out;
    /// otherwise <see langword="null"/>.</summary>
    public TokenClaims? Validate(string token, DateTimeOffset now)
    {
        if (token.Length > MaxTokenLength)
        {
            return null;
        }

        var parts = token.Split('.');
        if (parts.Length != 3 || !string.Equals(parts[0], Header, StringComparison.Ordinal))
        {
            return null;
        }

        var signature = FromBase64Url(parts[2]);
        if (signature is null || !CryptographicOperations.FixedTimeEquals(signature, Sign(parts[0] + "." + parts[1])))
        {
            return null;
        }

        var payload = FromBase64Url(parts[1]);
        if (payload is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || GetString(root, "iss") != issuer
                || GetString(root, "aud") != audience
                || GetString(root, "sub") is not { Length: > 0 } subject
                || GetString(root, "jti") is not { Length: > 0 } tokenId
                || GetSeconds(root, "exp") is not { } exp
                || GetSeconds(root, "nbf") is not { } nbf)
            {
                return null;
            }

            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(exp);
            if (now - ClockSkew >= expiresAt || now + ClockSkew < DateTimeOffset.FromUnixTimeSeconds(nbf))
            {
                return null;
            }

            return new TokenClaims(subject, tokenId, expiresAt);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private byte[] Sign(string unsigned)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.ASCII.GetBytes(unsigned));
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? GetSeconds(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds)
            ? seconds
            : null;

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? FromBase64Url(string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        var base64 = text.Replace('-', '+').Replace('_', '/');
        switch (base64.Length % 4)
        {
            case 2: base64 += "=="; break;
            case 3: base64 += "="; break;
            case 1: return null;
        }

        try
        {
            return Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

internal sealed record TokenClaims(string Username, string TokenId, DateTimeOffset ExpiresAt);
