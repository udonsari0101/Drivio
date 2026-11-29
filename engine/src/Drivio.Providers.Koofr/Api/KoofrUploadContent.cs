using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Providers.Koofr.Api;

/// <summary>
/// The body of <c>files/put</c>: a <c>multipart/form-data</c> document with one part named <c>file</c> that
/// carries exactly the given number of bytes of a stream, sent with a known length (no chunked encoding).
/// </summary>
/// <remarks>
/// The content reports the bytes of the file part as they are written (at most a few times per second, and
/// once at the end) and kicks an <see cref="InactivityWatchdog"/> on every write, so that a long upload is
/// limited by the time without progress, not by its total duration. Over a seekable stream the content can be
/// sent again (the pipeline repeats a request after a refreshed token); it rewinds to the position it found.
/// </remarks>
internal sealed class KoofrUploadContent : HttpContent
{
    private const int BufferSize = 81920;
    private static readonly long ProgressInterval = Stopwatch.Frequency / 4;

    private readonly Stream _source;
    private readonly long _length;
    private readonly long _start;
    private readonly IProgress<long>? _progress;
    private readonly byte[] _head;
    private readonly byte[] _tail;
    private InactivityWatchdog? _watchdog;
    private int _sends;

    /// <summary>Creates the body.</summary>
    /// <param name="source">The bytes to send, read from the current position. Not disposed.</param>
    /// <param name="length">Exactly how many bytes the part carries.</param>
    /// <param name="contentType">MIME type of the part; <c>null</c> for <c>application/octet-stream</c>.</param>
    /// <param name="progress">Receives the cumulative number of bytes of the part that were sent; may be <c>null</c>.</param>
    public KoofrUploadContent(Stream source, long length, string? contentType, IProgress<long>? progress)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _source = source;
        _length = length;
        _start = source.CanSeek ? source.Position : -1;
        _progress = progress;
        Boundary = "drivio-" + Guid.NewGuid().ToString("N");

        string partType = MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsed) ? parsed.ToString() : "application/octet-stream";
        _head = Encoding.UTF8.GetBytes(
            $"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"file\"\r\nContent-Type: {partType}\r\n\r\n");
        _tail = Encoding.ASCII.GetBytes($"\r\n--{Boundary}--\r\n");

        var type = new MediaTypeHeaderValue("multipart/form-data");
        type.Parameters.Add(new NameValueHeaderValue("boundary", Boundary));
        Headers.ContentType = type;
        Headers.ContentLength = _head.Length + _length + _tail.Length;
    }

    /// <summary>The multipart boundary.</summary>
    public string Boundary { get; }

    /// <summary>
    /// The failure the body itself raised (the source ended before the announced length); the HTTP stack
    /// reports it only as a broken transfer.
    /// </summary>
    public StorageException? Failure { get; private set; }

    /// <summary>Whether the body can be produced again (the source stream is seekable).</summary>
    public bool CanResend => _start >= 0;

    /// <summary>Links the body to the watchdog of the request it belongs to.</summary>
    /// <param name="watchdog">The watchdog to kick while bytes move.</param>
    public void Attach(InactivityWatchdog watchdog) => _watchdog = watchdog;

    /// <inheritdoc />
    protected override bool TryComputeLength(out long length)
    {
        length = _head.Length + _length + _tail.Length;
        return true;
    }

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    /// <inheritdoc />
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _sends) > 1)
        {
            if (_start < 0)
            {
                throw new InvalidOperationException("The upload body cannot be sent twice: its source stream is not seekable.");
            }

            _source.Position = _start;
        }

        _watchdog?.Kick();
        await stream.WriteAsync(_head, cancellationToken).ConfigureAwait(false);

        byte[] buffer = new byte[BufferSize];
        long sent = 0;
        long lastReport = Stopwatch.GetTimestamp();
        _progress?.Report(0);
        while (sent < _length)
        {
            int wanted = (int)Math.Min(buffer.Length, _length - sent);
            int read = await _source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                var failure = new StorageException(
                    StorageErrorKind.Integrity,
                    string.Create(CultureInfo.InvariantCulture, $"The content ended after {sent} of the announced {_length} bytes."));
                Failure = failure;
                throw failure;
            }

            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            sent += read;
            _watchdog?.Kick();
            long now = Stopwatch.GetTimestamp();
            if (_progress is not null && now - lastReport >= ProgressInterval)
            {
                lastReport = now;
                _progress.Report(sent);
            }
        }

        await stream.WriteAsync(_tail, cancellationToken).ConfigureAwait(false);
        _watchdog?.Kick();
        _progress?.Report(sent);
    }
}

/// <summary>
/// Limits a request by the time it makes no progress: the token is cancelled when <see cref="Kick"/> was not
/// called for the time limit, or when the caller's token is cancelled.
/// </summary>
internal sealed class InactivityWatchdog : IDisposable
{
    private readonly CancellationTokenSource _timer;
    private readonly CancellationTokenSource _linked;
    private readonly TimeSpan _timeout;

    /// <summary>Starts the watchdog.</summary>
    /// <param name="timeout">The longest time without progress; <see cref="Timeout.InfiniteTimeSpan"/> or zero for none.</param>
    /// <param name="clock">The clock the limit runs on.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    public InactivityWatchdog(TimeSpan timeout, TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _timeout = timeout > TimeSpan.Zero ? timeout : Timeout.InfiniteTimeSpan;
        _timer = _timeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(_timeout, clock);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timer.Token);
    }

    /// <summary>The token to send the request with.</summary>
    public CancellationToken Token => _linked.Token;

    /// <summary>Whether the time limit (rather than the caller) ended the request.</summary>
    public bool Expired => _timer.IsCancellationRequested;

    /// <summary>Restarts the time limit; progress was made.</summary>
    public void Kick()
    {
        if (_timeout == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        try
        {
            _timer.CancelAfter(_timeout);
        }
        catch (ObjectDisposedException)
        {
            // The request is over.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _linked.Dispose();
        _timer.Dispose();
    }
}
