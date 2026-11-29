using System.Buffers;
using System.Net;
using System.Net.Http.Headers;

namespace Drivio.Providers.Dropbox.Api;

/// <summary>
/// The body of a content upload: exactly <c>length</c> bytes read from the caller's stream (which is neither
/// disposed nor read further), with progress, an optional content hash of what was sent, and a callback on
/// every chunk that keeps the transfer's stall watchdog quiet. A seekable source can be sent again (after a
/// refreshed token or a short rate-limit wait); the hash and the progress then start over.
/// </summary>
internal sealed class UploadBody : HttpContent
{
    private const int BufferSize = 128 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private readonly Stream? _source;
    private readonly long _length;
    private readonly long _start;
    private readonly IProgress<long>? _progress;
    private readonly bool _computeHash;
    private readonly Action? _onChunk;
    private readonly TimeProvider _clock;
    private int _serializations;
    private long _reported = -1;

    /// <summary>Creates the body.</summary>
    /// <param name="source">The bytes, read from the current position; <c>null</c> for an empty body.</param>
    /// <param name="length">The number of bytes to send.</param>
    /// <param name="progress">Receives the cumulative number of bytes sent; may be <c>null</c>.</param>
    /// <param name="computeHash">Whether to compute the service's content hash of the bytes sent.</param>
    /// <param name="onChunk">Called after every chunk was handed to the connection; may be <c>null</c>.</param>
    /// <param name="clock">The clock that paces the progress reports.</param>
    public UploadBody(Stream? source, long length, IProgress<long>? progress, bool computeHash, Action? onChunk, TimeProvider clock)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (source is null && length > 0)
        {
            throw new ArgumentNullException(nameof(source));
        }

        _source = source;
        _length = length;
        _start = source is { CanSeek: true } ? source.Position : -1;
        _progress = progress;
        _computeHash = computeHash;
        _onChunk = onChunk;
        _clock = clock;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        Headers.ContentLength = length;
    }

    /// <summary>Whether the body can be sent more than once.</summary>
    public bool CanResend => _source is null || _length == 0 || _start >= 0;

    /// <summary>The content hash of the bytes of the last complete sending; <c>null</c> before that or without hashing.</summary>
    public string? ContentHash { get; private set; }

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    /// <inheritdoc />
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _serializations) > 1)
        {
            if (!CanResend)
            {
                throw new InvalidOperationException("The upload content cannot be sent a second time.");
            }

            if (_source is not null && _length > 0)
            {
                _source.Position = _start;
            }
        }

        ContentHash = null;
        using DropboxContentHasher? hasher = _computeHash ? new DropboxContentHasher() : null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(BufferSize, Math.Max(1, _length)));
        try
        {
            long sent = 0;
            long lastReport = _clock.GetTimestamp();
            while (sent < _length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int want = (int)Math.Min(buffer.Length, _length - sent);
                int read;
                try
                {
                    read = await _source!.ReadAsync(buffer.AsMemory(0, want), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw new UploadSourceException("The content to upload could not be read.", exception);
                }

                if (read == 0)
                {
                    throw new UploadSourceException($"The content ended after {sent} of {_length} bytes.", null) { EndedEarly = true };
                }

                hasher?.Append(buffer.AsSpan(0, read));
                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                sent += read;
                _onChunk?.Invoke();
                if (_progress is not null && _clock.GetElapsedTime(lastReport) >= ProgressInterval)
                {
                    Report(sent);
                    lastReport = _clock.GetTimestamp();
                }
            }

            Report(sent);
            ContentHash = hasher?.Finish();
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

    private void Report(long sent)
    {
        if (_progress is null)
        {
            return;
        }

        // Cumulative and never backwards, also when the body is sent a second time.
        long value = Math.Max(sent, Interlocked.Read(ref _reported));
        if (Interlocked.Exchange(ref _reported, value) != value)
        {
            _progress.Report(value);
        }
    }
}

/// <summary>The caller's content stream failed or ended before the announced length.</summary>
internal sealed class UploadSourceException : IOException
{
    public UploadSourceException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Whether the stream ended early (rather than failing).</summary>
    public bool EndedEarly { get; init; }

    /// <summary>Finds an instance in an exception's chain of inner exceptions.</summary>
    public static UploadSourceException? Find(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is UploadSourceException source)
            {
                return source;
            }
        }

        return null;
    }
}
