using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>
/// The "no progress" time limit of a request with a body: cancels the request when nothing moved for the
/// configured time - between two chunks of the body and until the answer arrives. A transfer that keeps
/// moving is never cut off, however long it takes.
/// </summary>
internal sealed class RequestWatch : IDisposable
{
    private readonly CancellationTokenSource _idle;
    private readonly CancellationTokenSource _linked;
    private readonly TimeSpan _limit;

    public RequestWatch(TimeSpan limit, TimeProvider clock, CancellationToken cancellationToken)
    {
        _limit = limit > TimeSpan.Zero ? limit : Timeout.InfiniteTimeSpan;
        _idle = _limit == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(_limit, clock);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _idle.Token);
    }

    /// <summary>The token to pass to the request.</summary>
    public CancellationToken Token => _linked.Token;

    /// <summary>Whether the limit ran out (as opposed to the caller cancelling).</summary>
    public bool TimedOut => _idle.IsCancellationRequested;

    /// <summary>Restarts the limit: something moved.</summary>
    public void Kick()
    {
        if (_limit == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        try
        {
            _idle.CancelAfter(_limit);
        }
        catch (ObjectDisposedException)
        {
            // The request is over; a late write of the body has nothing left to keep alive.
        }
    }

    public void Dispose()
    {
        _linked.Dispose();
        _idle.Dispose();
    }
}

/// <summary>
/// Forwards cumulative byte counts to a caller's progress sink at most every
/// <see cref="UlozToConstants.ProgressInterval"/>, always including the final count.
/// </summary>
internal sealed class ProgressThrottle
{
    private readonly IProgress<long>? _sink;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _reported = -1;
    private long _current;
    private long _lastTimestamp;

    public ProgressThrottle(IProgress<long>? sink, TimeProvider clock, long start = 0)
    {
        _sink = sink;
        _clock = clock;
        _current = start;
    }

    /// <summary>Adds bytes to the running total and reports when due.</summary>
    public void Add(long bytes)
    {
        if (_sink is null || bytes <= 0)
        {
            return;
        }

        long report;
        lock (_gate)
        {
            _current += bytes;
            long now = _clock.GetTimestamp();
            if (_reported >= 0 && _clock.GetElapsedTime(_lastTimestamp, now) < UlozToConstants.ProgressInterval)
            {
                return;
            }

            _lastTimestamp = now;
            _reported = _current;
            report = _current;
        }

        _sink.Report(report);
    }

    /// <summary>Reports the final total when it was not reported yet.</summary>
    public void Flush()
    {
        if (_sink is null)
        {
            return;
        }

        long report;
        lock (_gate)
        {
            if (_reported == _current)
            {
                return;
            }

            _reported = _current;
            report = _current;
        }

        _sink.Report(report);
    }
}

/// <summary>
/// The body of an upload request: exactly <c>length</c> bytes of the caller's stream, with a known length so
/// that the request is never sent in chunked encoding. Every write restarts the request's time limit, feeds
/// the progress sink and, when asked, an MD5 digest of what was sent. A source that ends early fails the
/// request instead of sending a short file; the failure is kept in <see cref="Failure"/>, because the HTTP
/// stack reports it as a broken connection.
/// </summary>
internal sealed class UploadBodyContent : HttpContent
{
    private readonly Stream _source;
    private readonly long _length;
    private readonly ProgressThrottle? _progress;
    private readonly IncrementalHash? _digest;
    private readonly long _origin;
    private RequestWatch? _watch;
    private int _sends;

    public UploadBodyContent(Stream source, long length, ProgressThrottle? progress, IncrementalHash? digest = null)
    {
        _source = source;
        _length = length;
        _progress = progress;
        _digest = digest;
        _origin = source.CanSeek ? source.Position : -1;
        Headers.ContentLength = length;
    }

    /// <summary>The failure of the source, when the body could not be produced.</summary>
    public StorageException? Failure { get; private set; }

    /// <summary>Whether the whole body went out exactly once (so that the digest covers it).</summary>
    public bool SentOnce { get; private set; }

    /// <summary>Attaches the time limit of the request that is about to send this body.</summary>
    public void Attach(RequestWatch watch) => _watch = watch;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        int send = Interlocked.Increment(ref _sends);
        if (send > 1)
        {
            // A second send of the same body (a redirect of the HTTP stack) needs the source again.
            if (_origin < 0)
            {
                Failure = new StorageException(StorageErrorKind.Transient, "The upload content cannot be sent a second time.");
                throw new IOException(Failure.Message);
            }

            _source.Position = _origin;
            SentOnce = false;
        }

        byte[] buffer = new byte[(int)Math.Min(UlozToConstants.TransferBufferSize, Math.Max(1, _length))];
        long remaining = _length;
        _watch?.Kick();
        while (remaining > 0)
        {
            int wanted = (int)Math.Min(buffer.Length, remaining);
            int read = await _source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                Failure = StorageException.Integrity(
                    string.Create(CultureInfo.InvariantCulture, $"the content ended after {_length - remaining} of {_length} bytes"));
                throw new IOException(Failure.Message);
            }

            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            remaining -= read;
            _watch?.Kick();
            if (send == 1)
            {
                _digest?.AppendData(buffer, 0, read);
                _progress?.Add(read);
            }
        }

        SentOnce = send == 1;
        _progress?.Flush();
        _watch?.Kick();
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }
}

/// <summary>
/// The stream <see cref="IStorageProvider.OpenReadAsync"/> returns: the body of a download response, cut to
/// the requested range. When the content server ignored the range request and sent the whole file, the bytes
/// before the offset are skipped here. Disposing it releases the connection.
/// </summary>
internal sealed class DownloadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private long _skip;
    private long? _remaining;
    private int _disposed;

    public DownloadStream(HttpResponseMessage response, Stream body, long skip, long? length)
    {
        _response = response;
        _body = body;
        _skip = skip;
        _remaining = length;
    }

    public override bool CanRead => _disposed == 0;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length == 0 || _remaining == 0)
        {
            return 0;
        }

        while (_skip > 0)
        {
            byte[] discard = new byte[(int)Math.Min(UlozToConstants.TransferBufferSize, _skip)];
            int skipped = await ReadBodyAsync(discard, cancellationToken).ConfigureAwait(false);
            if (skipped == 0)
            {
                _skip = 0;
                _remaining = 0;
                return 0;
            }

            _skip -= skipped;
        }

        Memory<byte> target = _remaining is { } left && left < buffer.Length ? buffer[..(int)left] : buffer;
        int read = await ReadBodyAsync(target, cancellationToken).ConfigureAwait(false);
        if (_remaining is not null)
        {
            _remaining -= read;
        }

        return read;
    }

    private async ValueTask<int> ReadBodyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await _body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw StorageException.From(exception, "Reading the file");
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _body.Dispose();
            _response.Dispose();
        }

        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
