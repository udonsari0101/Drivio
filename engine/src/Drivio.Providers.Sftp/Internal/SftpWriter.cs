using System.Buffers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>A failure of the stream the caller handed in, as opposed to a failure of the server.</summary>
internal sealed class SourceStreamException(Exception inner) : Exception("Reading the content to upload failed.", inner);

/// <summary>
/// Sends content to an open remote file with several write requests in flight, so that the transfer is not
/// bound to one round trip per request.
/// </summary>
internal static class SftpWriter
{
    /// <summary>
    /// Writes the content of <paramref name="content"/> from its current position to the remote file starting
    /// at <paramref name="offset"/>: exactly <paramref name="length"/> bytes when given, else up to the end of
    /// the stream.
    /// </summary>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="SourceStreamException">Reading <paramref name="content"/> failed.</exception>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Integrity"/> when the content ends before <paramref name="length"/> bytes.</exception>
    public static async Task<long> WriteAsync(
        SftpRawSession raw,
        byte[] handle,
        long offset,
        Stream content,
        long? length,
        IProgress<long>? progress,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        int chunk = Math.Max(1024, raw.OptimalWriteLength(SftpDefaults.WriteChunkSize, handle));
        var inFlight = new Queue<(Task Write, byte[] Buffer, int Length)>(SftpDefaults.WritesInFlight);
        long sent = 0;
        long acknowledged = 0;
        long lastReport = clock.GetTimestamp();
        try
        {
            while (length is null || sent < length)
            {
                int wanted = length is { } total ? (int)Math.Min(chunk, total - sent) : chunk;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(chunk);
                int read;
                try
                {
                    read = await content.ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    throw;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    throw new SourceStreamException(exception);
                }

                if (read == 0)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    break;
                }

                Task write = raw.WriteAsync(handle, offset + sent, buffer, read, cancellationToken);
                inFlight.Enqueue((write, buffer, read));
                sent += read;

                while (inFlight.Count >= SftpDefaults.WritesInFlight || (inFlight.Count > 0 && inFlight.Peek().Write.IsCompleted))
                {
                    acknowledged += await CompleteOldestAsync(inFlight).ConfigureAwait(false);
                    Report(progress, acknowledged, clock, ref lastReport, final: false);
                }

                if (read < wanted)
                {
                    break;
                }
            }

            while (inFlight.Count > 0)
            {
                acknowledged += await CompleteOldestAsync(inFlight).ConfigureAwait(false);
                Report(progress, acknowledged, clock, ref lastReport, final: false);
            }

            if (length is { } expected && sent != expected)
            {
                throw StorageException.Integrity($"the content ended after {sent} of {expected} bytes");
            }

            return sent;
        }
        finally
        {
            // After a failure the requests still in flight are waited for, so that their buffers can be reused
            // and their outcome is observed; the first failure is the one reported.
            while (inFlight.Count > 0)
            {
                (Task write, byte[] buffer, int pendingLength) = inFlight.Dequeue();
                try
                {
                    await write.ConfigureAwait(false);
                    acknowledged += pendingLength;
                }
                catch (Exception)
                {
                    // Already failing: this request's own failure adds nothing to the one being reported.
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            Report(progress, acknowledged, clock, ref lastReport, final: true);
        }
    }

    private static async Task<int> CompleteOldestAsync(Queue<(Task Write, byte[] Buffer, int Length)> inFlight)
    {
        (Task write, byte[] buffer, int length) = inFlight.Dequeue();
        try
        {
            await write.ConfigureAwait(false);
            return length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void Report(IProgress<long>? progress, long value, TimeProvider clock, ref long lastReport, bool final)
    {
        if (progress is null)
        {
            return;
        }

        long now = clock.GetTimestamp();
        if (final || clock.GetElapsedTime(lastReport, now) >= SftpDefaults.ProgressInterval)
        {
            lastReport = now;
            progress.Report(value);
        }
    }
}
