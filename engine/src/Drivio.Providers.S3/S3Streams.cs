using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// The "no progress" time limit of one request: cancels the request when nothing moved for the configured
/// time - until the response headers arrive, and between two chunks of a request body. A transfer that keeps
/// moving is never cut off, however long it takes.
/// </summary>
internal sealed class RequestWatch : IDisposable
{
    private readonly CancellationTokenSource _idle;
    private readonly CancellationTokenSource _linked;
    private readonly TimeSpan _limit;

    public RequestWatch(TimeSpan limit, TimeProvider clock, CancellationToken cancellationToken)
    {
        _limit = limit;
        _idle = limit == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(limit, clock);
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
            // The request is over; a late read of the body has nothing left to keep alive.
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
/// <see cref="S3Constants.ProgressInterval"/>, always including the final count.
/// </summary>
internal sealed class ProgressThrottle
{
    private readonly IProgress<long>? _sink;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private long _reported = -1;
    private long _current;
    private long _lastTimestamp;

    public ProgressThrottle(IProgress<long>? sink, TimeProvider clock)
    {
        _sink = sink;
        _clock = clock;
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
            if (_reported >= 0 && _clock.GetElapsedTime(_lastTimestamp, now) < S3Constants.ProgressInterval)
            {
                return;
            }

            _lastTimestamp = now;
            _reported = _current;
            report = _current;
        }

        _sink.Report(report);
    }

    /// <summary>Removes bytes again (a part that is sent once more after a failure).</summary>
    public void Subtract(long bytes)
    {
        if (_sink is null || bytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            _current = Math.Max(0, _current - bytes);
        }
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
/// The body of an upload request: exactly <c>length</c> bytes of the caller's stream. Every read restarts
/// the request's time limit and feeds the progress sink. A source that ends early fails the request instead
/// of sending a short object.
/// </summary>
/// <remarks>
/// The stream presents itself as seekable because the client library insists on it for part bodies; it
/// really seeks only when the source can, and otherwise accepts nothing but a seek to where it already is.
/// </remarks>
internal sealed class UploadBodyStream : Stream
{
    private readonly Stream _source;
    private readonly long _length;
    private readonly ProgressThrottle? _progress;
    private readonly long _origin;
    private RequestWatch? _watch;
    private long _position;
    private long _sent;

    public UploadBodyStream(Stream source, long length, ProgressThrottle? progress)
    {
        _source = source;
        _length = length;
        _progress = progress;
        _origin = source.CanSeek ? source.Position : -1;
    }

    /// <summary>Bytes handed to the client library so far (the furthest point read).</summary>
    public long BytesRead => _sent;

    /// <summary>Attaches the time limit of the request that is about to read this body.</summary>
    public void Attach(RequestWatch watch) => _watch = watch;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => MoveTo(value);
    }

    public override long Seek(long offset, SeekOrigin origin) => MoveTo(origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => _length + offset,
    });

    private long MoveTo(long target)
    {
        if (target == _position)
        {
            return target;
        }

        if (_origin < 0 || target < 0 || target > _length)
        {
            throw new NotSupportedException("The upload content cannot be rewound.");
        }

        _source.Position = _origin + target;
        _position = target;
        return target;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int wanted = (int)Math.Min(buffer.Length, _length - _position);
        if (wanted <= 0)
        {
            return 0;
        }

        int read = _source.Read(buffer[..wanted]);
        return Account(read, wanted);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int wanted = (int)Math.Min(buffer.Length, _length - _position);
        if (wanted <= 0)
        {
            return 0;
        }

        int read = await _source.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false);
        return Account(read, wanted);
    }

    private int Account(int read, int wanted)
    {
        if (read == 0 && wanted > 0)
        {
            throw new IOException($"The content ended after {_position} of {_length} bytes.");
        }

        _position += read;
        _watch?.Kick();
        if (_position > _sent)
        {
            // Only bytes not counted before: a body read again after a rewind does not inflate the progress.
            _progress?.Add(_position - _sent);
            _sent = _position;
        }

        return read;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// The stream <see cref="IStorageProvider.OpenReadAsync"/> returns: the body of a GET response, with the
/// "no progress" time limit applied to every read and failures reported as <see cref="StorageException"/>
/// or <see cref="IOException"/>. Disposing it releases the connection.
/// </summary>
internal sealed class DownloadStream : Stream
{
    private readonly GetObjectResponse _response;
    private readonly Stream _body;
    private readonly TimeSpan _idleLimit;
    private readonly TimeProvider _clock;
    private readonly long? _length;
    private long _position;
    private int _disposed;

    public DownloadStream(GetObjectResponse response, TimeSpan idleLimit, TimeProvider clock, long? length)
    {
        _response = response;
        _body = response.ResponseStream;
        _idleLimit = idleLimit;
        _clock = clock;
        _length = length;
    }

    public override bool CanRead => _disposed == 0;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _length ?? throw new NotSupportedException();

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        try
        {
            int read = _body.Read(buffer);
            _position += read;
            return read;
        }
        catch (Exception exception) when (exception is not IOException and not StorageException and not ObjectDisposedException)
        {
            throw S3Errors.Map(exception, "Reading the object");
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        using var watch = new RequestWatch(_idleLimit, _clock, cancellationToken);
        try
        {
            int read = await _body.ReadAsync(buffer, watch.Token).ConfigureAwait(false);
            _position += read;
            return read;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (watch.TimedOut)
        {
            throw StorageException.Timeout("Reading the object", exception);
        }
        catch (Exception exception) when (exception is not IOException and not StorageException and not ObjectDisposedException)
        {
            throw S3Errors.Map(exception, "Reading the object");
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
