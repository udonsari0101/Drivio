using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using Drivio.Core.Storage;

namespace Drivio.Providers.Box.Http;

/// <summary>
/// A request body of exactly <c>length</c> bytes read from the caller's stream, with cumulative progress,
/// optional SHA-1 of what was sent, and a time-limit heartbeat per block. A body over a seekable stream can be
/// sent again (the pipeline repeats requests after a rejected token or a short <c>Retry-After</c>): every send
/// starts from the stream position the content was created at.
/// </summary>
internal sealed class UploadContent : HttpContent
{
    private readonly Stream _source;
    private readonly long _start;
    private readonly long _length;
    private readonly bool _computeSha1;
    private readonly ProgressThrottle? _progress;
    private readonly TransferWatchdog? _watchdog;
    private int _sends;
    private string? _sha1;

    /// <summary>Creates the body.</summary>
    /// <param name="source">The bytes; read from its current position.</param>
    /// <param name="length">Exactly this many bytes are sent.</param>
    /// <param name="computeSha1">Compute the SHA-1 of the bytes sent (<see cref="Sha1Hex"/>).</param>
    /// <param name="progress">Receives the cumulative number of bytes sent; may be <c>null</c>.</param>
    /// <param name="watchdog">Told about every block written; may be <c>null</c>.</param>
    /// <param name="clock">The clock of the progress throttle.</param>
    public UploadContent(Stream source, long length, bool computeSha1, IProgress<long>? progress, TransferWatchdog? watchdog, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _source = source;
        _start = source.CanSeek ? source.Position : 0;
        _length = length;
        _computeSha1 = computeSha1;
        _progress = progress is null ? null : new ProgressThrottle(progress, clock);
        _watchdog = watchdog;
        Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
    }

    /// <summary>Whether the body can be sent more than once.</summary>
    public bool CanResend => _source.CanSeek;

    /// <summary>The lower-case hexadecimal SHA-1 of the bytes of the last complete send; <c>null</c> before one or when not computed.</summary>
    public string? Sha1Hex => Volatile.Read(ref _sha1);

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    /// <inheritdoc />
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _sends) > 1)
        {
            if (!_source.CanSeek)
            {
                throw new InvalidOperationException("The upload content cannot be sent a second time: its stream cannot seek.");
            }

            _source.Position = _start;
        }

        using IncrementalHash? hash = _computeSha1 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BoxConstants.CopyBufferSize);
        try
        {
            long sent = 0;
            _progress?.Report(0, force: true);
            while (sent < _length)
            {
                int wanted = (int)Math.Min(buffer.Length, _length - sent);
                int read = await _source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new StorageException(
                        StorageErrorKind.Conflict,
                        $"The content ended after {sent} of {_length} bytes; it changed while it was being uploaded.");
                }

                hash?.AppendData(buffer, 0, read);
                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                sent += read;
                _watchdog?.Touch();
                _progress?.Report(sent, force: sent == _length);
            }

            if (hash is not null)
            {
                Volatile.Write(ref _sha1, Convert.ToHexStringLower(hash.GetHashAndReset()));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }
}

/// <summary>Passes cumulative progress on at most a few times per second, always the first and the last value.</summary>
internal sealed class ProgressThrottle
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private readonly IProgress<long> _target;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _lastTicks = long.MinValue;
    private long _lastValue = -1;

    public ProgressThrottle(IProgress<long> target, TimeProvider clock)
    {
        _target = target;
        _clock = clock;
    }

    /// <summary>
    /// Reports <paramref name="value"/> when enough time passed since the last report, or when forced. Values
    /// below the last report (a body sent a second time) are not reported, so that progress never goes back.
    /// </summary>
    public void Report(long value, bool force = false)
    {
        lock (_gate)
        {
            long now = _clock.GetTimestamp();
            if (value <= _lastValue || (!force && _lastTicks != long.MinValue && _clock.GetElapsedTime(_lastTicks, now) < Interval))
            {
                return;
            }

            _lastTicks = now;
            _lastValue = value;
        }

        _target.Report(value);
    }
}
