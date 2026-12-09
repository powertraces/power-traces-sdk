using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using OpenTelemetry;
using PowerTraces.Capture;

namespace PowerTraces;

/// <summary>Records the bodies and headers of a call the app makes, as set up by
/// <c>AddBodyCapture</c> and <c>AddHeaderCapture</c>. Added by itself to every client from
/// <c>IHttpClientFactory</c>. Every other <c>HttpClient</c> still gets its headers, and its request
/// body when it's in memory, recorded on HttpClient's own span; to record its reply's body too,
/// put this handler in front:
/// <c>new HttpClient(new PowerTracesCaptureHandler(services) { InnerHandler = new HttpClientHandler() })</c>.
///
/// <para>HttpClient's own span ends when the reply's headers arrive, before anything reads its
/// body, so the body can't be added to it. This handler records the call on a span of its own,
/// <c>HTTP {method} {host}</c> (source <c>PowerTraces.Http</c>), around HttpClient's: it ends once
/// the first <c>MaxBytes</c> of the reply have been read, and holds the method, the address, the
/// status code, the bodies and the headers. Retries inside the client show as HttpClient spans
/// under it. Only those first bytes are read ahead; the rest of the reply streams to the caller
/// as before.</para></summary>
public sealed class PowerTracesCaptureHandler : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<bool> Recorded = new("PowerTraces.Capture");

    private readonly CaptureState? _state;
    private readonly IServiceProvider _services;

    public PowerTracesCaptureHandler(IServiceProvider services)
    {
        _services = services;
        _state = services.GetService<CaptureState>()?.Load(services);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.IsAbsoluteUri == true ? request.RequestUri.AbsolutePath : request.RequestUri?.OriginalString ?? "/";
        var body = _state?.Body is { Outgoing: true } b && !CaptureState.Matches(b.ExcludePaths, path) ? b : null;
        var headers = _state?.Headers is { Outgoing: true } h && !CaptureState.Matches(h.ExcludePaths, path) ? h : null;
        if ((body is null && headers is null) || Sdk.SuppressInstrumentation || _state!.IsOwnPath(_services, path))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var uri = request.RequestUri;
        using var activity = CaptureState.Source.StartActivity($"HTTP {request.Method.Method} {uri?.Host}".TrimEnd(), ActivityKind.Internal);
        if (activity is null || !activity.IsAllDataRequested)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // HttpClient's own span is then left alone (see HttpDiagnosticsCapture).
        request.Options.Set(Recorded, true);
        activity.SetTag("http.request.method", request.Method.Method);
        if (uri is { IsAbsoluteUri: true })
        {
            activity.SetTag("server.address", uri.Host);
            activity.SetTag("server.port", uri.Port);
            activity.SetTag("url.scheme", uri.Scheme);
            activity.SetTag("url.path", uri.AbsolutePath);
            // Without the query string, which often holds keys and tokens.
            activity.SetTag("url.full", uri.GetLeftPart(UriPartial.Path));
        }

        CaptureRequestContent? requestBody = null;
        if (body is not null && request.Content is { } content && body.Captures(content.Headers.ContentType?.ToString()))
        {
            requestBody = new CaptureRequestContent(content, body.MaxBytes);
            request.Content = requestBody;
        }

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity.SetTag("error.type", ex.GetType().FullName);
            activity.SetStatus(ActivityStatusCode.Error, ex.Message);
            Finish(activity, request, null, requestBody, body, headers);
            throw;
        }

        activity.SetTag("http.response.status_code", (int)response.StatusCode);
        if ((int)response.StatusCode >= 400)
        {
            activity.SetTag("error.type", ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
            activity.SetStatus(ActivityStatusCode.Error);
        }

        if (body is not null && response.Content is { } replyContent && body.Captures(replyContent.Headers.ContentType?.ToString()))
        {
            try
            {
                var captured = await PrefixedContent.ReadAheadAsync(response, body.MaxBytes, cancellationToken).ConfigureAwait(false);
                // Only the start was read: the size is known from Content-Length, or when it all fit.
                var size = replyContent.Headers.ContentLength ?? (captured.Cut ? null : captured.Total);
                CaptureMiddleware.Record(activity, "http.response.body", captured, response.Content.Headers.ContentType?.ToString(),
                    string.Join(",", response.Content.Headers.ContentEncoding), body, size);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            {
                // The reply broke off while it was being read: the caller sees the same error when it reads.
                activity.SetTag("http.response.body.error", ex.Message);
            }
        }

        Finish(activity, request, response, requestBody, body, headers);
        return response;
    }

    /// <summary>Whether a <see cref="PowerTracesCaptureHandler"/> records this request.</summary>
    internal static bool Handles(HttpRequestMessage request) => request.Options.TryGetValue(Recorded, out var recorded) && recorded;

    private static void Finish(Activity activity, HttpRequestMessage request, HttpResponseMessage? response, CaptureRequestContent? requestBody, BodySettings? body, HeaderSettings? headers)
    {
        if (requestBody is not null)
        {
            CaptureMiddleware.Record(activity, "http.request.body", requestBody.Captured, requestBody.Headers.ContentType?.ToString(),
                string.Join(",", requestBody.Headers.ContentEncoding), body!);
        }

        if (headers is null)
        {
            return;
        }

        headers.Record(activity, "http.request.header.", request.Content is null ? request.Headers : request.Headers.Concat(request.Content.Headers));
        if (response is not null)
        {
            headers.Record(activity, "http.response.header.", response.Content is null ? response.Headers : response.Headers.Concat(response.Content.Headers));
        }
    }
}

/// <summary>Adds <see cref="PowerTracesCaptureHandler"/> to every client from
/// <c>IHttpClientFactory</c>, outermost, so a call is one span however many times it's retried.
/// The OpenTelemetry exporters' own clients are left alone.</summary>
internal sealed class CaptureHandlerFilter : IHttpMessageHandlerBuilderFilter
{
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
    {
        next(builder);
        if (builder.Name?.StartsWith("Otlp", StringComparison.OrdinalIgnoreCase) == true)
        {
            return;
        }

        if (builder.Services.GetService<CaptureState>()?.Load(builder.Services) is { CapturesOutgoing: true })
        {
            builder.AdditionalHandlers.Insert(0, new PowerTracesCaptureHandler(builder.Services));
        }
    };
}

/// <summary>A request body that's sent as it is, keeping a copy of the first bytes. Sent again on
/// a retry, it keeps the last attempt's.</summary>
internal sealed class CaptureRequestContent : HttpContent
{
    private readonly HttpContent _inner;

    public CaptureRequestContent(HttpContent inner, int max)
    {
        _inner = inner;
        Captured = new CaptureBuffer(max);
        foreach (var header in inner.Headers)
        {
            Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    public CaptureBuffer Captured { get; }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        Captured.Reset();
        await _inner.CopyToAsync(new CopyingWriteStream(stream, Captured)).ConfigureAwait(false);
    }

#if NET5_0_OR_GREATER
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        Captured.Reset();
        await _inner.CopyToAsync(new CopyingWriteStream(stream, Captured), context, cancellationToken).ConfigureAwait(false);
    }
#endif

    protected override bool TryComputeLength(out long length)
    {
        if (_inner.Headers.ContentLength is { } known)
        {
            length = known;
            return true;
        }

        length = 0;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed class CopyingWriteStream(Stream inner, CaptureBuffer captured) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            captured.Add(buffer.AsSpan(offset, count));
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            captured.Add(buffer);
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            captured.Add(buffer.AsSpan(offset, count));
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            captured.Add(buffer.Span);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>A reply whose first bytes were read ahead to be recorded: it gives the caller those
/// bytes and then the rest of the original, so the caller reads the whole reply, once, as if
/// nothing had read it.</summary>
internal sealed class PrefixedContent : HttpContent
{
    private readonly HttpContent _original;
    private readonly byte[] _prefix;
    private readonly int _prefixLength;
    private readonly Stream _rest;

    private PrefixedContent(HttpContent original, byte[] prefix, int prefixLength, Stream rest)
    {
        _original = original;
        _prefix = prefix;
        _prefixLength = prefixLength;
        _rest = rest;
        foreach (var header in original.Headers)
        {
            Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    /// <summary>Reads up to <paramref name="max"/> bytes of <paramref name="response"/>'s body,
    /// puts them back in front of the rest, and returns them.</summary>
    public static async Task<CaptureBuffer> ReadAheadAsync(HttpResponseMessage response, int max, CancellationToken cancellationToken)
    {
        var original = response.Content;
#if NET5_0_OR_GREATER
        var stream = await original.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
        var stream = await original.ReadAsStreamAsync().ConfigureAwait(false);
#endif
        // One byte more than the limit, to know whether there's more.
        var buffer = new byte[max + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            length += read;
        }

        response.Content = new PrefixedContent(original, buffer, length, stream);

        var captured = new CaptureBuffer(max);
        captured.Add(buffer.AsSpan(0, length));
        return captured;
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.WriteAsync(_prefix.AsMemory(0, _prefixLength)).ConfigureAwait(false);
        await _rest.CopyToAsync(stream).ConfigureAwait(false);
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new PrefixedStream(_prefix, _prefixLength, _rest));

    protected override bool TryComputeLength(out long length)
    {
        if (_original.Headers.ContentLength is { } known)
        {
            length = known;
            return true;
        }

        length = 0;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _rest.Dispose();
            _original.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed class PrefixedStream(byte[] prefix, int prefixLength, Stream rest) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position < prefixLength)
            {
                var take = Math.Min(buffer.Length, prefixLength - _position);
                prefix.AsSpan(_position, take).CopyTo(buffer);
                _position += take;
                return take;
            }

            return rest.Read(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < prefixLength)
            {
                var take = Math.Min(buffer.Length, prefixLength - _position);
                prefix.AsSpan(_position, take).CopyTo(buffer.Span);
                _position += take;
                return new ValueTask<int>(take);
            }

            return rest.ReadAsync(buffer, cancellationToken);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                rest.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
