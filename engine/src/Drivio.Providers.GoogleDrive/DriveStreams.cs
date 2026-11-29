using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>Raised by <see cref="UploadSourceStream"/> when the caller's content ends before the announced length.</summary>
internal sealed class ContentTooShortException(long expected, long actual)
    : IOException($"The content ended after {actual} of {expected} bytes.")
{
    public long Expected { get; } = expected;

    public long Actual { get; } = actual;
}

/// <summary>
/// The body of an upload request: exactly <c>length</c> bytes of the caller's stream, which is neither disposed
/// nor read beyond that length, with cumulative progress at most every 200 ms and once at the end.
/// </summary>
internal sealed class UploadSourceStream : Stream
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(200);

    private readonly Stream _source;
    private readonly long _length;
    private readonly long _progressBase;
    private readonly IProgress<long>? _progress;
    private readonly TimeProvider _clock;
    private long _read;
    private long _lastReportTicks;

    public UploadSourceStream(Stream source, long length, IProgress<long>? progress, long progressBase, TimeProvider clock)
    {
        _source = source;
        _length = length;
        _progress = progress;
        _progressBase = progressBase;
        _clock = clock;
        _lastReportTicks = clock.GetTimestamp();
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int wanted = Wanted(buffer.Length);
        if (wanted == 0)
        {
            return 0;
        }

        int read = _source.Read(buffer[..wanted]);
        return Account(read);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int wanted = Wanted(buffer.Length);
        if (wanted == 0)
        {
            return 0;
        }

        int read = await _source.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false);
        return Account(read);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Wanted(int capacity)
    {
        long remaining = _length - _read;
        if (remaining <= 0)
        {
            Report(force: true);
            return 0;
        }

        return (int)Math.Min(capacity, remaining);
    }

    private int Account(int read)
    {
        if (read == 0)
        {
            throw new ContentTooShortException(_length, _read);
        }

        _read += read;
        Report(force: _read == _length);
        return read;
    }

    private void Report(bool force)
    {
        if (_progress is null)
        {
            return;
        }

        long now = _clock.GetTimestamp();
        if (force || _clock.GetElapsedTime(_lastReportTicks, now) >= ReportInterval)
        {
            _lastReportTicks = now;
            _progress.Report(_progressBase + _read);
        }
    }
}

/// <summary>
/// The content of a download: owns the HTTP answer, skips the bytes before the wanted offset when the service
/// ignored the range, and stops after the wanted length.
/// </summary>
internal sealed class DriveDownloadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _inner;
    private long _skip;
    private long? _remaining;
    private int _disposed;

    private DriveDownloadStream(HttpResponseMessage response, Stream inner, long skip, long? remaining)
    {
        _response = response;
        _inner = inner;
        _skip = skip;
        _remaining = remaining;
    }

    /// <summary>Wraps an answer; disposes it when the stream is disposed (also when wrapping fails).</summary>
    public static async Task<Stream> CreateAsync(HttpResponseMessage response, long skip, long? limit, CancellationToken cancellationToken)
    {
        try
        {
            Stream inner = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new DriveDownloadStream(response, inner, skip, limit);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public override bool CanRead => true;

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

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length == 0)
        {
            return 0;
        }

        while (_skip > 0)
        {
            byte[] scratch = new byte[(int)Math.Min(81920, _skip)];
            int skipped = await _inner.ReadAsync(scratch, cancellationToken).ConfigureAwait(false);
            if (skipped == 0)
            {
                return 0;
            }

            _skip -= skipped;
        }

        if (_remaining is 0)
        {
            return 0;
        }

        Memory<byte> target = _remaining is { } remaining && remaining < buffer.Length ? buffer[..(int)remaining] : buffer;
        int read = await _inner.ReadAsync(target, cancellationToken).ConfigureAwait(false);
        if (_remaining is not null)
        {
            _remaining -= read;
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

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
            _inner.Dispose();
            _response.Dispose();
        }

        base.Dispose(disposing);
    }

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

/// <summary>Helpers around exceptions of transfers.</summary>
internal static class TransferFailures
{
    /// <summary>The <see cref="ContentTooShortException"/> somewhere in an exception chain, or <c>null</c>.</summary>
    public static ContentTooShortException? FindTooShort(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ContentTooShortException tooShort)
            {
                return tooShort;
            }
        }

        return null;
    }

    /// <summary>The failure reported for content that ended early.</summary>
    public static StorageException TooShort(ContentTooShortException exception) =>
        new(StorageErrorKind.Integrity, $"The content to upload ended after {exception.Actual} of {exception.Expected} bytes.", exception);
}
