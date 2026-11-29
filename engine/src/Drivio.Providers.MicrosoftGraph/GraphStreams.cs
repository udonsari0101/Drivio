using System.Net;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>Reports cumulative byte counts at most a few times per second, and always the last one.</summary>
internal sealed class ProgressThrottle
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    private readonly IProgress<long>? _progress;
    private readonly TimeProvider _clock;
    private readonly long _base;
    private long _lastReported = -1;
    private long _lastTimestamp;

    /// <summary>Creates the throttle.</summary>
    /// <param name="progress">The receiver; <c>null</c> for none.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="baseValue">Added to every count (bytes sent before this transfer).</param>
    public ProgressThrottle(IProgress<long>? progress, TimeProvider clock, long baseValue = 0)
    {
        _progress = progress;
        _clock = clock;
        _base = baseValue;
    }

    /// <summary>Reports <paramref name="value"/> when enough time passed or <paramref name="force"/> is set.</summary>
    public void Report(long value, bool force = false)
    {
        if (_progress is null || value == _lastReported)
        {
            return;
        }

        long now = _clock.GetTimestamp();
        if (!force && _lastReported >= 0 && _clock.GetElapsedTime(_lastTimestamp, now) < Interval)
        {
            return;
        }

        _lastReported = value;
        _lastTimestamp = now;
        _progress.Report(_base + value);
    }
}

/// <summary>
/// A request body of a known length: an in-memory buffer (which can be sent again after a 401 or a
/// <c>Retry-After</c>) or a window of a caller's stream (sent once), with progress.
/// </summary>
internal sealed class UploadBodyContent : HttpContent
{
    private readonly byte[]? _buffer;
    private readonly Stream? _source;
    private readonly long _length;
    private readonly ProgressThrottle _progress;
    private readonly CancellationToken _cancellationToken;
    private bool _consumed;

    private UploadBodyContent(byte[]? buffer, Stream? source, long length, ProgressThrottle progress, CancellationToken cancellationToken)
    {
        _buffer = buffer;
        _source = source;
        _length = length;
        _progress = progress;
        _cancellationToken = cancellationToken;
        Headers.ContentLength = length;
        Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
    }

    /// <summary>Whether the body can be sent more than once.</summary>
    public bool IsReplayable => _buffer is not null;

    /// <summary>A body over a buffer; replayable.</summary>
    public static UploadBodyContent FromBuffer(byte[] buffer, int length, ProgressThrottle progress, CancellationToken cancellationToken) =>
        new(buffer, null, length, progress, cancellationToken);

    /// <summary>A body that reads exactly <paramref name="length"/> bytes from the current position of a stream; sent once.</summary>
    public static UploadBodyContent FromStream(Stream source, long length, ProgressThrottle progress, CancellationToken cancellationToken) =>
        new(null, source, length, progress, cancellationToken);

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    /// <inheritdoc />
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationToken);
        CancellationToken token = linked.Token;
        if (_buffer is not null)
        {
            int sent = 0;
            while (sent < _length)
            {
                token.ThrowIfCancellationRequested();
                int chunk = (int)Math.Min(81920, _length - sent);
                await stream.WriteAsync(_buffer.AsMemory(sent, chunk), token).ConfigureAwait(false);
                sent += chunk;
                _progress.Report(sent, sent == _length);
            }

            if (_length == 0)
            {
                _progress.Report(0, force: true);
            }

            return;
        }

        if (_consumed)
        {
            throw new InvalidOperationException("The upload body was already sent and its stream cannot be read again.");
        }

        _consumed = true;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long remaining = _length;
            long done = 0;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int read = await _source!.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token).ConfigureAwait(false);
                if (read == 0)
                {
                    throw StorageException.Integrity($"the content ended after {done} of {_length} bytes");
                }

                await stream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                remaining -= read;
                done += read;
                _progress.Report(done, remaining == 0);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }
}

/// <summary>
/// The body of a download answer as the caller's stream: skips bytes the server sent although they were not
/// asked for (a range that was ignored), ends after the requested length, and disposes the answer with itself.
/// </summary>
internal sealed class DownloadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _inner;
    private long _skip;
    private long? _remaining;
    private int _disposed;

    private DownloadStream(HttpResponseMessage response, Stream inner, long skip, long? remaining)
    {
        _response = response;
        _inner = inner;
        _skip = skip;
        _remaining = remaining;
    }

    /// <summary>Wraps an answer; takes ownership of it.</summary>
    public static async Task<Stream> CreateAsync(HttpResponseMessage response, long skip, long? length, CancellationToken cancellationToken)
    {
        try
        {
            Stream inner = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new DownloadStream(response, inner, skip, length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || _remaining == 0)
        {
            return 0;
        }

        if (_skip > 0)
        {
            byte[] scratch = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                while (_skip > 0)
                {
                    int read = await _inner.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, _skip)), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        _remaining = 0;
                        return 0;
                    }

                    _skip -= read;
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        if (_remaining is { } remaining && buffer.Length > remaining)
        {
            buffer = buffer[..(int)remaining];
        }

        int count = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (_remaining is not null)
        {
            _remaining -= count;
        }

        return count;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _inner.Dispose();
            _response.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            _response.Dispose();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
