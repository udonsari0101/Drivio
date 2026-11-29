using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Drivio.Core.Storage;

namespace Drivio.Providers.MailRuCloud.Api;

/// <summary>
/// The body of an upload to a content server: exactly the given number of bytes of a stream, sent with a known
/// length, digested on the way (<see cref="MailRuHash"/>) so that the provider can check the digest the server
/// answers with.
/// </summary>
/// <remarks>
/// Reports the bytes sent (at most a few times per second, and once at the end) and kicks an
/// <see cref="InactivityWatchdog"/> on every write, so that a long upload is limited by its time without progress.
/// Over a seekable stream the body can be sent again (the pipeline repeats a request after a short
/// <c>Retry-After</c>); it rewinds to the position it found and digests afresh.
/// </remarks>
internal sealed class MailRuUploadContent : HttpContent
{
    private const int BufferSize = 81920;
    private static readonly long ProgressInterval = Stopwatch.Frequency / 4;

    private readonly Stream _source;
    private readonly long _length;
    private readonly long _start;
    private readonly IProgress<long>? _progress;
    private InactivityWatchdog? _watchdog;
    private int _sends;

    /// <summary>Creates the body.</summary>
    /// <param name="source">The bytes to send, read from the current position. Not disposed.</param>
    /// <param name="length">Exactly how many bytes the body carries.</param>
    /// <param name="progress">Receives the cumulative number of bytes sent; may be <c>null</c>.</param>
    public MailRuUploadContent(Stream source, long length, IProgress<long>? progress)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _source = source;
        _length = length;
        _start = source.CanSeek ? source.Position : -1;
        _progress = progress;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        Headers.ContentLength = length;
    }

    /// <summary>The failure the body itself raised (the source ended early); the HTTP stack reports it only as a broken transfer.</summary>
    public StorageException? Failure { get; private set; }

    /// <summary>The digest of the bytes of the last complete send; <c>null</c> before one completed.</summary>
    public string? Digest { get; private set; }

    /// <summary>Whether the body can be produced again.</summary>
    public bool CanResend => _start >= 0;

    /// <summary>Links the body to the watchdog of its request.</summary>
    public void Attach(InactivityWatchdog watchdog) => _watchdog = watchdog;

    /// <inheritdoc />
    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    /// <inheritdoc />
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _sends) > 1)
        {
            if (_start < 0)
            {
                throw new InvalidOperationException("The upload body cannot be sent twice: its source stream is not seekable.");
            }

            _source.Position = _start;
        }

        Digest = null;
        using var hash = new MailRuHash();
        byte[] buffer = new byte[BufferSize];
        long sent = 0;
        long lastReport = Stopwatch.GetTimestamp();
        _watchdog?.Kick();
        _progress?.Report(0);
        while (sent < _length)
        {
            int wanted = (int)Math.Min(buffer.Length, _length - sent);
            int read = await _source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                var failure = new StorageException(
                    StorageErrorKind.Integrity,
                    string.Create(CultureInfo.InvariantCulture, $"The content ended after {sent} of the announced {_length} bytes."));
                Failure = failure;
                throw failure;
            }

            hash.Append(buffer.AsSpan(0, read));
            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            sent += read;
            _watchdog?.Kick();
            long now = Stopwatch.GetTimestamp();
            if (_progress is not null && now - lastReport >= ProgressInterval)
            {
                lastReport = now;
                _progress.Report(sent);
            }
        }

        Digest = hash.Finish();
        _progress?.Report(sent);
    }
}

/// <summary>
/// Limits a request by the time it makes no progress: the token is cancelled when <see cref="Kick"/> was not
/// called for the time limit, or when the caller's token is cancelled.
/// </summary>
internal sealed class InactivityWatchdog : IDisposable
{
    private readonly CancellationTokenSource _timer;
    private readonly CancellationTokenSource _linked;
    private readonly TimeSpan _timeout;

    /// <summary>Starts the watchdog.</summary>
    /// <param name="timeout">The longest time without progress; <see cref="Timeout.InfiniteTimeSpan"/> or zero for none.</param>
    /// <param name="clock">The clock the limit runs on.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    public InactivityWatchdog(TimeSpan timeout, TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _timeout = timeout > TimeSpan.Zero ? timeout : Timeout.InfiniteTimeSpan;
        _timer = _timeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(_timeout, clock);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timer.Token);
    }

    /// <summary>The token to send the request with.</summary>
    public CancellationToken Token => _linked.Token;

    /// <summary>Whether the time limit (rather than the caller) ended the request.</summary>
    public bool Expired => _timer.IsCancellationRequested;

    /// <summary>Restarts the time limit; progress was made.</summary>
    public void Kick()
    {
        if (_timeout == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        try
        {
            _timer.CancelAfter(_timeout);
        }
        catch (ObjectDisposedException)
        {
            // The request is over.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _linked.Dispose();
        _timer.Dispose();
    }
}

/// <summary>
/// The forward-only stream of a download: delivers at most the requested number of bytes of a response body
/// and releases the response (and with it the pooled connection) when disposed.
/// </summary>
internal sealed class MailRuReadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _inner;
    private long? _remaining;
    private int _disposed;

    /// <summary>Wraps a response body.</summary>
    /// <param name="response">The response; owned by the stream from now on.</param>
    /// <param name="inner">The response's body stream.</param>
    /// <param name="length">How many bytes to deliver at most; <c>null</c> for all.</param>
    public MailRuReadStream(HttpResponseMessage response, Stream inner, long? length)
    {
        _response = response;
        _inner = inner;
        _remaining = length;
    }

    /// <summary>An empty stream that owns nothing.</summary>
    public static Stream Empty() => new MemoryStream([], writable: false);

    /// <inheritdoc />
    public override bool CanRead => Volatile.Read(ref _disposed) == 0;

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

    /// <summary>Reads and discards <paramref name="count"/> bytes, for a server that ignored the requested range.</summary>
    /// <returns>Whether the body had that many bytes.</returns>
    public static async Task<bool> SkipAsync(Stream stream, long count, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        while (count > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            count -= read;
        }

        return true;
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_remaining is { } remaining)
        {
            if (remaining <= 0)
            {
                return 0;
            }

            if (buffer.Length > remaining)
            {
                buffer = buffer[..(int)remaining];
            }
        }

        int read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (_remaining is not null)
        {
            _remaining -= read;
        }

        return read;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_remaining is { } remaining)
        {
            if (remaining <= 0)
            {
                return 0;
            }

            if (buffer.Length > remaining)
            {
                buffer = buffer[..(int)remaining];
            }
        }

        int read = _inner.Read(buffer);
        if (_remaining is not null)
        {
            _remaining -= read;
        }

        return read;
    }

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
