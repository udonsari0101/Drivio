using System.Net;

namespace Drivio.Providers.OpenDrive.Http;

/// <summary>
/// The bytes of one upload chunk, held in memory so that the request can be sent again (after a renewed
/// session, after a smaller chunk size was asked for). Every slice written kicks the inactivity watchdog and
/// feeds the transfer's progress; a repeated attempt takes back what the earlier one counted.
/// </summary>
internal sealed class ChunkContent : HttpContent
{
    private const int SliceSize = 64 * 1024;

    private readonly ReadOnlyMemory<byte> _data;
    private readonly TransferProgress? _progress;
    private InactivityWatchdog? _watchdog;
    private long _counted;

    public ChunkContent(ReadOnlyMemory<byte> data, TransferProgress? progress)
    {
        _data = data;
        _progress = progress;
    }

    /// <summary>The watchdog to kick while bytes move.</summary>
    public void Attach(InactivityWatchdog? watchdog) => _watchdog = watchdog;

    /// <summary>Takes back the bytes this content counted (the request failed and will be sent again).</summary>
    public void Rewind()
    {
        long counted = Interlocked.Exchange(ref _counted, 0);
        if (counted != 0)
        {
            _progress?.Add(-counted);
        }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        Rewind();
        for (int offset = 0; offset < _data.Length; offset += SliceSize)
        {
            int length = Math.Min(SliceSize, _data.Length - offset);
            await stream.WriteAsync(_data.Slice(offset, length), cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _counted, length);
            _progress?.Add(length);
            _watchdog?.Kick();
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _data.Length;
        return true;
    }
}
