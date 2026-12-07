using System.IO.Pipelines;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace PowerTraces.Capture;

/// <summary>The first <c>max</c> bytes that went through a stream, and how many went through in all.</summary>
internal sealed class CaptureBuffer(int max)
{
    private readonly byte[] _bytes = new byte[max];

    public int Length { get; private set; }

    public long Total { get; private set; }

    public bool Cut => Total > Length;

    public byte[] Bytes => _bytes;

    public void Add(ReadOnlySpan<byte> data)
    {
        var room = _bytes.Length - Length;
        if (room > 0)
        {
            var take = Math.Min(room, data.Length);
            data.Slice(0, take).CopyTo(_bytes.AsSpan(Length));
            Length += take;
        }

        Total += data.Length;
    }

    public void Reset()
    {
        Length = 0;
        Total = 0;
    }
}

/// <summary>A request body that keeps a copy of what the app reads from it, up to the limit.
/// Nothing is read ahead: a body the app never reads isn't recorded.</summary>
internal sealed class CaptureReadStream(Stream inner, int max) : Stream
{
    public CaptureBuffer Captured { get; } = new(max);

    public Stream Inner => inner;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Captured.Add(buffer.AsSpan(offset, read));
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        Captured.Add(buffer.Slice(0, read));
        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        Captured.Add(buffer.AsSpan(offset, read));
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Captured.Add(buffer.Span.Slice(0, read));
        return read;
    }

    public override void Flush() => inner.Flush();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A response body that writes straight through to the client and keeps a copy of the
/// first bytes, up to the limit: nothing is held back, so streaming replies still stream. Whether
/// to copy is decided at the first write, once the content type is known; when it isn't recorded,
/// files still go out through the server's own send-file.</summary>
internal sealed class CaptureResponseBody(IHttpResponseBodyFeature inner, int max, Func<bool> captures) : Stream, IHttpResponseBodyFeature
{
    private PipeWriter? _writer;
    private bool? _capturing;

    public CaptureBuffer Captured { get; } = new(max);

    public bool Capturing => _capturing == true;

    private bool ShouldCapture => _capturing ??= captures();

    // ------------------------------------------------------------ IHttpResponseBodyFeature

    Stream IHttpResponseBodyFeature.Stream => this;

    public PipeWriter Writer => _writer ??= PipeWriter.Create(this, new StreamPipeWriterOptions(leaveOpen: true));

    public void DisableBuffering() => inner.DisableBuffering();

    public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);

    public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
        ShouldCapture
            ? SendFileFallback.SendFileAsync(this, path, offset, count, cancellationToken)
            : inner.SendFileAsync(path, offset, count, cancellationToken);

    public async Task CompleteAsync()
    {
        await FlushWriterAsync().ConfigureAwait(false);
        await inner.CompleteAsync().ConfigureAwait(false);
    }

    /// <summary>Sends on anything still waiting in <see cref="Writer"/>.</summary>
    public async Task FlushWriterAsync()
    {
        if (_writer is not null)
        {
            await _writer.FlushAsync().ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------ Stream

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
        Copy(buffer.AsSpan(offset, count));
        inner.Stream.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Copy(buffer);
        inner.Stream.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Copy(buffer.AsSpan(offset, count));
        return inner.Stream.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Copy(buffer.Span);
        return inner.Stream.WriteAsync(buffer, cancellationToken);
    }

    public override void Flush() => inner.Stream.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.Stream.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private void Copy(ReadOnlySpan<byte> data)
    {
        if (data.Length > 0 && ShouldCapture)
        {
            Captured.Add(data);
        }
    }
}
