using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav.Http;

/// <summary>
/// The body of an upload: exactly <c>length</c> bytes of the caller's stream (or all of it when the length is
/// unknown), with throttled progress reports and a kick of the inactivity watchdog for every chunk sent.
/// </summary>
/// <remarks>
/// The body can be sent again when it has not started yet (the server answered before the body, as it does
/// with "Expect: 100-continue") or when the source can seek back to where it started. The caller's stream is
/// never disposed.
/// </remarks>
internal sealed class UploadContent : HttpContent
{
    private const int BufferSize = 128 * 1024;
    private static readonly long ProgressInterval = Stopwatch.Frequency / 5;

    private readonly Stream _source;
    private readonly long? _length;
    private readonly long _startPosition;
    private readonly IProgress<long>? _progress;
    private readonly bool _verifyOnDisconnect;
    private InactivityWatchdog? _watchdog;
    private int _started;
    private long _sent;

    public UploadContent(Stream source, long? length, IProgress<long>? progress, bool verifyOnDisconnect = false)
    {
        _source = source;
        _length = length;
        _progress = progress;
        _verifyOnDisconnect = verifyOnDisconnect;
        _startPosition = source.CanSeek ? source.Position : -1;
    }

    /// <summary>Whether a second attempt can send the same bytes.</summary>
    public bool CanReplay => Volatile.Read(ref _started) == 0 || _startPosition >= 0;

    /// <summary>Whether any byte of the body has been read from the source.</summary>
    public bool Started => Volatile.Read(ref _started) == 1;

    /// <summary>Bytes sent by the last attempt.</summary>
    public long BytesSent => Interlocked.Read(ref _sent);

    /// <summary>Digest of a complete request body, cleared when the transport replays a request.</summary>
    public byte[]? CompletedDigest { get; private set; }

    /// <summary>The watchdog to kick while bytes move; set per attempt.</summary>
    public void Attach(InactivityWatchdog? watchdog) => _watchdog = watchdog;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        CompletedDigest = null;
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            if (_startPosition < 0)
            {
                throw new InvalidOperationException("The upload body was already sent and its source cannot seek back.");
            }

            _source.Position = _startPosition;
        }

        Interlocked.Exchange(ref _sent, 0);
        using IncrementalHash? hash = _verifyOnDisconnect ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long remaining = _length ?? long.MaxValue;
            long lastReport = Stopwatch.GetTimestamp();
            while (remaining > 0)
            {
                int wanted = (int)Math.Min(buffer.Length, remaining);
                int read = await _source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    if (_length is not null)
                    {
                        throw StorageException.Integrity("the content ended before the announced length");
                    }

                    break;
                }

                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash?.AppendData(buffer, 0, read);
                remaining -= read;
                long sent = Interlocked.Add(ref _sent, read);
                _watchdog?.Kick();
                long now = Stopwatch.GetTimestamp();
                if (_progress is not null && now - lastReport >= ProgressInterval)
                {
                    lastReport = now;
                    _progress.Report(sent);
                }
            }
            CompletedDigest = hash?.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // Include the tail since the last throttled callback if a PUT is interrupted.
            _progress?.Report(Interlocked.Read(ref _sent));
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length ?? 0;
        return _length is not null;
    }
}
