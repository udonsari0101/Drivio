using System.Diagnostics;
using System.Net;
using Drivio.Core.Storage;

namespace Drivio.Providers.YandexDisk.Http;

/// <summary>
/// The body of an upload: exactly <c>length</c> bytes from the caller's stream, sent with a known length. Every
/// chunk that leaves is counted for the progress report (at most a few reports per second, the last one when
/// the body is complete); the shared pipeline's time limit restarts with every chunk as well.
/// </summary>
/// <remarks>
/// A failure of the caller's stream - it ends before the declared length or cannot be read - is kept in
/// <see cref="Failure"/>, because the HTTP stack reports any failure of a body as a broken connection.
/// </remarks>
internal sealed class UploadBody : HttpContent
{
    private const int BufferSize = 128 * 1024;
    private static readonly long ReportIntervalTicks = Stopwatch.Frequency / 4;

    private readonly Stream _source;
    private readonly long _length;
    private readonly IProgress<long>? _progress;
    private int _sent;

    public UploadBody(Stream source, long length, IProgress<long>? progress)
    {
        _source = source;
        _length = length;
        _progress = progress;
        Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
    }

    /// <summary>The failure of the caller's stream, when that is what broke the request.</summary>
    public StorageException? Failure { get; private set; }

    /// <summary>The number of bytes that left.</summary>
    public long BytesSent { get; private set; }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _sent, 1) != 0)
        {
            // The caller's stream may not be seekable: a body is sent once and never repeated.
            Failure = StorageException.Transient("The upload body cannot be sent a second time.");
            throw new InvalidOperationException(Failure.Message);
        }

        byte[] buffer = new byte[(int)Math.Min(BufferSize, Math.Max(1, _length))];
        long remaining = _length;
        long lastReport = Stopwatch.GetTimestamp();
        _progress?.Report(0);
        while (remaining > 0)
        {
            int read;
            try
            {
                read = await _source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && exception is not OutOfMemoryException)
            {
                Failure = new StorageException(StorageErrorKind.Unknown, "The content to upload could not be read.", exception);
                throw;
            }

            if (read == 0)
            {
                Failure = StorageException.Integrity(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"the content to upload ended after {_length - remaining} of {_length} bytes"));
                throw new IOException(Failure.Message);
            }

            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            remaining -= read;
            BytesSent += read;
            if (_progress is not null && Stopwatch.GetTimestamp() - lastReport >= ReportIntervalTicks)
            {
                lastReport = Stopwatch.GetTimestamp();
                _progress.Report(BytesSent);
            }
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        _progress?.Report(BytesSent);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }
}
