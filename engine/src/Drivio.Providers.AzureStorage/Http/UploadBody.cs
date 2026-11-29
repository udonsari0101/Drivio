using System.Buffers;
using System.Net;
using System.Security.Cryptography;

namespace Drivio.Providers.AzureStorage.Http;

/// <summary>
/// A failure of the caller's content stream while a body was sent. It is not a failure of the storage: the
/// client unwraps it and rethrows the original exception.
/// </summary>
internal sealed class SourceStreamException(Exception inner) : Exception("Reading the content to upload failed.", inner);

/// <summary>
/// Reports the cumulative number of bytes sent at most every 250 ms (and always the final count), from any
/// number of concurrent senders.
/// </summary>
internal sealed class ProgressThrottle
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private readonly IProgress<long>? _target;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _total;
    private long _lastReportTimestamp;
    private bool _reportedOnce;
    private long _lastValue = -1;

    public ProgressThrottle(IProgress<long>? target, TimeProvider clock)
    {
        _target = target;
        _clock = clock;
    }

    /// <summary>The bytes counted so far.</summary>
    public long Total => Interlocked.Read(ref _total);

    /// <summary>Counts sent bytes.</summary>
    public void Add(long bytes)
    {
        long total = Interlocked.Add(ref _total, bytes);
        if (_target is null)
        {
            return;
        }

        lock (_gate)
        {
            long now = _clock.GetTimestamp();
            if (_reportedOnce && _clock.GetElapsedTime(_lastReportTimestamp, now) < Interval)
            {
                return;
            }

            _reportedOnce = true;
            _lastReportTimestamp = now;
            ReportLocked(total);
        }
    }

    /// <summary>Takes bytes back that have to be sent again.</summary>
    public void Subtract(long bytes) => Interlocked.Add(ref _total, -bytes);

    /// <summary>Reports the final count.</summary>
    public void Flush()
    {
        if (_target is null)
        {
            return;
        }

        lock (_gate)
        {
            ReportLocked(Total);
        }
    }

    private void ReportLocked(long value)
    {
        // Never backwards, never the same value twice.
        if (value <= _lastValue)
        {
            return;
        }

        _lastValue = value;
        _target?.Report(value);
    }
}

/// <summary>
/// A request body read from the caller's stream: exactly <see cref="Length"/> bytes from the stream's current
/// position. Counts progress, keeps the request's inactivity limit alive while bytes move, optionally
/// computes an MD5 digest of what was read, and fails when the stream ends early.
/// </summary>
internal sealed class UploadBody
{
    private readonly Stream _source;
    private readonly ProgressThrottle? _progress;
    private IncrementalHash? _md5;
    private long _sent;

    public UploadBody(Stream source, long length, ProgressThrottle? progress, bool computeMd5 = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _source = source;
        Length = length;
        _progress = progress;
        _md5 = computeMd5 ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
    }

    public long Length { get; }

    /// <summary>The bytes read from the source so far.</summary>
    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>The MD5 of the body once it was read completely; <c>null</c> otherwise or when not requested.</summary>
    public byte[]? Md5 { get; private set; }

    /// <summary>Creates the content of one attempt; <paramref name="watchdog"/> is kicked while bytes move.</summary>
    public HttpContent CreateContent(InactivityWatchdog watchdog) => new Content(this, watchdog);

    private async Task CopyAsync(Stream target, InactivityWatchdog watchdog, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max(Length, 1), 81920));
        try
        {
            long remaining = Length;
            while (remaining > 0)
            {
                int wanted = (int)Math.Min(buffer.Length, remaining);
                int read;
                try
                {
                    read = await _source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw new SourceStreamException(exception);
                }

                if (read == 0)
                {
                    throw new SourceStreamException(new EndOfStreamException(
                        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The content ended after {Length - remaining} of {Length} bytes.")));
                }

                _md5?.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
                Interlocked.Add(ref _sent, read);
                _progress?.Add(read);
                watchdog.Kick();
            }

            if (_md5 is { } md5)
            {
                Md5 = md5.GetHashAndReset();
                md5.Dispose();
                _md5 = null;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class Content : HttpContent
    {
        private readonly UploadBody _body;
        private readonly InactivityWatchdog _watchdog;

        public Content(UploadBody body, InactivityWatchdog watchdog)
        {
            _body = body;
            _watchdog = watchdog;
            Headers.ContentLength = body.Length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            _body.CopyAsync(stream, _watchdog, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = _body.Length;
            return true;
        }
    }
}
