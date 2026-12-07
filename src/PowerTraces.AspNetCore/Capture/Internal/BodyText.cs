using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PowerTraces.Capture;

/// <summary>Turns the first bytes of a body into the text recorded on a span: decoded (charset,
/// and gzip/deflate/br when the body is compressed), cut to the limit, with hidden fields replaced.</summary>
internal static class BodyText
{
    public const string Mask = "***";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex JsonPair = new(
        """
        "((?:[^"\\]|\\.)*)"(\s*:\s*)("(?:[^"\\]|\\.)*"?|[^,}\]\s]*)
        """,
        RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex XmlOpenTag = new(
        @"<((?:[\w.-]+:)?([\w.-]+))(\s[^>]*)?>",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex XmlAttribute = new(
        """((?:[\w.-]+:)?([\w.-]+))(\s*=\s*)("[^"]*"?|'[^']*'?)""",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    /// <summary>The media type (<c>application/json</c>), lower case, without parameters.</summary>
    public static string? MediaType(string? contentType) =>
        contentType is not null && MediaTypeHeaderValue.TryParse(contentType, out var parsed) && parsed.MediaType is { } media
            ? media.ToLowerInvariant()
            : null;

    /// <summary>Whether a body of this media type is text, and so can be recorded.</summary>
    public static bool IsText(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.Ordinal)
        || mediaType.EndsWith("+json", StringComparison.Ordinal)
        || mediaType.EndsWith("+xml", StringComparison.Ordinal)
        || mediaType is "application/json" or "application/xml" or "application/x-www-form-urlencoded" or "application/graphql"
            or "application/javascript" or "application/x-ndjson" or "application/jsonl" or "application/x-yaml" or "application/yaml"
            or "application/soap+xml" or "application/csp-report";

    /// <summary>A <c>ContentTypes</c> entry as a regex: <c>*</c> matches anything.</summary>
    public static Regex ContentTypePattern(string pattern) =>
        new("^" + Regex.Escape(pattern.Trim().ToLowerInvariant()).Replace(@"\*", ".*") + "$", RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>Field and header names compare ignoring case, <c>_</c> and <c>-</c>.</summary>
    public static string NormalizeName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is not ('_' or '-'))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>The text to record from the first <paramref name="length"/> bytes of a body.
    /// <paramref name="cut"/>: there was more than that. Returns the text and whether it's
    /// incomplete; <see langword="null"/> when there's nothing to record.</summary>
    public static (string Text, bool Truncated)? Read(byte[] buffer, int length, bool cut, string? contentType, string? contentEncoding, int maxBytes, BodySettings settings)
    {
        if (length == 0)
        {
            return null;
        }

        var bytes = buffer;
        var count = length;
        var truncated = cut;
        if (!string.IsNullOrWhiteSpace(contentEncoding) && !contentEncoding!.Trim().Equals("identity", StringComparison.OrdinalIgnoreCase))
        {
            if (Decompress(buffer, length, contentEncoding.Trim().ToLowerInvariant(), maxBytes) is not { } decoded)
            {
                return null;
            }

            (bytes, count) = (decoded.Bytes, decoded.Count);
            truncated |= decoded.Cut;
        }

        var text = Decode(bytes, count, Charset(contentType), complete: !truncated);
        var media = MediaType(contentType) ?? "";
        return (Hide(text, media, settings.HiddenFields, truncated), truncated);
    }

    /// <summary>Replaces the values of hidden fields, for the formats that have fields.</summary>
    public static string Hide(string text, string mediaType, HashSet<string> hidden, bool truncated)
    {
        if (hidden.Count == 0 || text.Length == 0)
        {
            return text;
        }

        try
        {
            if (mediaType is "application/x-ndjson" or "application/jsonl")
            {
                return string.Join("\n", text.Split('\n').Select(line => HideJson(line, hidden, truncated)));
            }

            if (mediaType is "application/json" || mediaType.EndsWith("+json", StringComparison.Ordinal))
            {
                return HideJson(text, hidden, truncated);
            }

            if (mediaType is "application/x-www-form-urlencoded")
            {
                return HideForm(text, hidden);
            }

            if (mediaType is "application/xml" or "text/xml" || mediaType.EndsWith("+xml", StringComparison.Ordinal))
            {
                return HideXml(text, hidden);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Too slow to check: record nothing rather than something that may hold a secret.
            return Mask;
        }

        return text;
    }

    private static string HideJson(string text, HashSet<string> hidden, bool truncated)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var ranges = new List<(int Start, int End)>();
        try
        {
            var reader = new Utf8JsonReader(bytes, isFinalBlock: !truncated, new JsonReaderState(new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            }));

            var hideNext = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    hideNext = hidden.Contains(NormalizeName(reader.GetString() ?? ""));
                    continue;
                }

                if (!hideNext)
                {
                    continue;
                }

                hideNext = false;
                var start = (int)reader.TokenStartIndex;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
                {
                    ranges.Add((start, bytes.Length));
                    break;
                }

                ranges.Add((start, (int)reader.BytesConsumed));
            }

            // The text was cut inside a hidden value: hide what's left of it.
            if (hideNext)
            {
                var start = (int)reader.BytesConsumed;
                while (start < bytes.Length && (bytes[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)':'))
                {
                    start++;
                }

                ranges.Add((start, bytes.Length));
            }
        }
        catch (JsonException)
        {
            // Not valid JSON (or cut somewhere the reader can't resume from): find the pairs by pattern.
            return JsonPair.Replace(text, m => hidden.Contains(NormalizeName(Regex.Unescape(m.Groups[1].Value)))
                ? $"\"{m.Groups[1].Value}\"{m.Groups[2].Value}\"{Mask}\""
                : m.Value);
        }

        if (ranges.Count == 0)
        {
            return text;
        }

        var output = new List<byte>(bytes.Length);
        var position = 0;
        var mask = Encoding.UTF8.GetBytes($"\"{Mask}\"");
        foreach (var (start, end) in ranges.Where(r => r.End > r.Start))
        {
            if (start < position)
            {
                continue;
            }

            output.AddRange(new ArraySegment<byte>(bytes, position, start - position));
            output.AddRange(mask);
            position = end;
        }

        output.AddRange(new ArraySegment<byte>(bytes, position, bytes.Length - position));
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static string HideForm(string text, HashSet<string> hidden) =>
        string.Join("&", text.Split('&').Select(pair =>
        {
            var equals = pair.IndexOf('=');
            var key = equals < 0 ? pair : pair.Substring(0, equals);
            string name;
            try
            {
                name = Uri.UnescapeDataString(key.Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                name = key;
            }

            return hidden.Contains(NormalizeName(name)) ? $"{key}={Mask}" : pair;
        }));

    private static string HideXml(string text, HashSet<string> hidden)
    {
        // The content of each hidden element, whatever it holds (text or other elements), up to
        // its closing tag, or to the end when the text was cut before it.
        var output = new StringBuilder(text.Length);
        var position = 0;
        foreach (Match tag in XmlOpenTag.Matches(text))
        {
            if (tag.Index < position || tag.Value.EndsWith("/>", StringComparison.Ordinal) || !hidden.Contains(NormalizeName(tag.Groups[2].Value)))
            {
                continue;
            }

            var contentStart = tag.Index + tag.Length;
            var close = text.IndexOf("</" + tag.Groups[1].Value, contentStart, StringComparison.Ordinal);
            output.Append(text, position, contentStart - position).Append(Mask);
            position = close < 0 ? text.Length : close;
        }

        output.Append(text, position, text.Length - position);
        return XmlAttribute.Replace(output.ToString(), m => hidden.Contains(NormalizeName(m.Groups[2].Value))
            ? $"{m.Groups[1].Value}{m.Groups[3].Value}\"{Mask}\""
            : m.Value);
    }

    private static string? Charset(string? contentType) =>
        contentType is not null && MediaTypeHeaderValue.TryParse(contentType, out var parsed) ? parsed.CharSet?.Trim('"') : null;

    private static string Decode(byte[] bytes, int count, string? charset, bool complete)
    {
        Encoding encoding;
        try
        {
            encoding = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset!);
        }
        catch (ArgumentException)
        {
            encoding = Encoding.UTF8;
        }

        // A body cut in the middle of a character leaves the incomplete bytes out, rather than
        // ending in a replacement character.
        var decoder = encoding.GetDecoder();
        var chars = new char[encoding.GetMaxCharCount(count)];
        var written = decoder.GetChars(bytes, 0, count, chars, 0, flush: complete);
        var start = written > 0 && chars[0] == '﻿' ? 1 : 0;
        return new string(chars, start, written - start);
    }

    private static (byte[] Bytes, int Count, bool Cut)? Decompress(byte[] buffer, int length, string encoding, int maxBytes)
    {
        using var input = new MemoryStream(buffer, 0, length, writable: false);
        Stream? decompressor = encoding switch
        {
            "gzip" or "x-gzip" => new GZipStream(input, CompressionMode.Decompress),
            "deflate" => new ZLibStream(input, CompressionMode.Decompress),
            "br" => new BrotliStream(input, CompressionMode.Decompress),
            _ => null,
        };

        if (decompressor is null)
        {
            return null;
        }

        using (decompressor)
        {
            var output = new byte[maxBytes + 1];
            var count = 0;
            try
            {
                int read;
                while (count < output.Length && (read = decompressor.Read(output, count, output.Length - count)) > 0)
                {
                    count += read;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                // The compressed bytes were cut at the limit: keep what decoded.
            }

            return count == 0 ? null : (output, Math.Min(count, maxBytes), count > maxBytes);
        }
    }
}
