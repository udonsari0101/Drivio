using System.Buffers;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Crypto;

namespace Drivio.Providers.Mega;

/// <summary>
/// The content side of one upload: a fresh file key, the encryption (AES-CTR from byte 0), the chunk MACs
/// and the fingerprint computed while the plaintext streams by, and the requests to the upload address the
/// service handed out (<c>&lt;address&gt;/&lt;offset&gt;</c>, at most <see cref="MegaConstants.MaxUploadRequestBytes"/>
/// per request, cut at chunk boundaries). The request that completes the content is answered with the
/// completion handle the node is then created from. Sequential; not thread-safe.
/// </summary>
internal sealed class MegaUpload : IDisposable
{
    private readonly MegaApi _api;
    private readonly Uri _address;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly MegaContentCipher _cipher;
    private readonly MegaMacCalculator _mac;
    private readonly MegaFingerprintBuilder _fingerprint;
    private readonly string _label;

    public MegaUpload(MegaApi api, Uri address, long length, TimeSpan idleTimeout, TimeProvider clock, ILogger logger, string label)
    {
        _api = api;
        _address = address;
        Length = length;
        _idleTimeout = idleTimeout > TimeSpan.Zero ? idleTimeout : Timeout.InfiniteTimeSpan;
        _clock = clock;
        _logger = logger;
        _label = label;
        (AesKey, Nonce) = MegaCrypto.NewFileKey();
        _cipher = new MegaContentCipher(AesKey, Nonce);
        _mac = new MegaMacCalculator(AesKey, Nonce);
        _fingerprint = new MegaFingerprintBuilder(length);
    }

    /// <summary>The total length of the content.</summary>
    public long Length { get; }

    /// <summary>The AES key of the new file.</summary>
    public byte[] AesKey { get; }

    /// <summary>The nonce of the new file.</summary>
    public byte[] Nonce { get; }

    /// <summary>How many bytes from the start the upload server has.</summary>
    public long Committed { get; private set; }

    /// <summary>The completion handle, once the upload server has the whole content.</summary>
    public string? CompletionHandle { get; private set; }

    /// <summary>
    /// Sends the next <paramref name="count"/> bytes of <paramref name="content"/> (from its current position),
    /// at <see cref="Committed"/>. On failure nothing is counted as committed and the MAC and fingerprint go
    /// back to where they were, so that the same bytes can be sent again.
    /// </summary>
    /// <param name="content">The plaintext.</param>
    /// <param name="count">How many bytes to send.</param>
    /// <param name="progress">Receives cumulative counts of sent bytes, starting from <paramref name="progressBase"/>.</param>
    /// <param name="progressBase">The count progress starts from.</param>
    /// <param name="cancellationToken">Cancels the transfer.</param>
    public async Task SendAsync(Stream content, long count, IProgress<long>? progress, long progressBase, CancellationToken cancellationToken)
    {
        long start = Committed;
        long end = start + count;
        if (end > Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "The content is longer than the upload.");
        }

        MegaMacCalculator.State saved = _mac.Save();
        string? handle = CompletionHandle;
        var reporter = new ProgressReporter(progress, progressBase, _clock);
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, Math.Min(MegaConstants.MaxUploadRequestBytes, Math.Max(count, 1))));
        try
        {
            long position = start;
            if (Length == 0)
            {
                handle = await PostAsync(0, buffer, 0, reporter, cancellationToken).ConfigureAwait(false) ?? handle;
            }

            while (position < end)
            {
                long pieceEnd = MegaChunks.PieceEnd(position, MegaConstants.MaxUploadRequestBytes, end);
                int size = (int)(pieceEnd - position);
                try
                {
                    await content.ReadExactlyAsync(buffer.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
                }
                catch (EndOfStreamException exception)
                {
                    throw new StorageException(StorageErrorKind.Integrity, "The content ended before the length the upload was started with.", exception);
                }

                _mac.Append(buffer.AsSpan(0, size));
                _fingerprint.Append(position, buffer.AsSpan(0, size));
                _cipher.Transform(position, buffer.AsSpan(0, size));
                MegaLog.UploadPiece(_logger, _label, position, size);
                string? answer = await PostAsync(position, buffer, size, reporter, cancellationToken).ConfigureAwait(false);
                handle = answer ?? handle;
                position = pieceEnd;
                reporter.Base += size;
            }

            Committed = end;
            CompletionHandle = handle;
        }
        catch
        {
            _mac.Restore(saved);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The condensed MAC of the content (all of it must have been sent).</summary>
    public byte[] FinishMac() => _mac.Finish();

    /// <summary>The fingerprint of the content with a modification time.</summary>
    public string BuildFingerprint(DateTimeOffset modified) => _fingerprint.Build(modified.ToUnixTimeSeconds());

    public void Dispose()
    {
        _cipher.Dispose();
        _mac.Dispose();
    }

    /// <summary>Posts one piece; returns the completion handle when the answer carries one.</summary>
    private async Task<string?> PostAsync(long position, byte[] buffer, int size, ProgressReporter reporter, CancellationToken cancellationToken)
    {
        using var watchdog = _idleTimeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(_idleTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watchdog.Token);
        var body = new PieceContent(buffer, size, sent =>
        {
            if (_idleTimeout != Timeout.InfiniteTimeSpan)
            {
                watchdog.CancelAfter(_idleTimeout);
            }

            reporter.Report(sent, force: sent == size);
        });

        string answer;
        try
        {
            answer = await _api.SendContentAsync(_address, position, body, _label, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (watchdog.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw StorageException.Timeout("MEGA upload", exception);
        }

        if (answer.Length == 0)
        {
            return null;
        }

        if (answer[0] == '-' && int.TryParse(answer, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int code))
        {
            throw MegaErrors.Create(code, "upload", MegaErrorContext.Upload, _label);
        }

        if (!MegaBase64.TryDecode(answer, out _))
        {
            throw MegaApi.InvalidAnswer("upload");
        }

        return answer;
    }

    /// <summary>A request body over a buffer, written in blocks so that progress and the idle watch follow it.</summary>
    private sealed class PieceContent : HttpContent
    {
        private readonly byte[] _buffer;
        private readonly int _length;
        private readonly Action<long> _sent;

        public PieceContent(byte[] buffer, int length, Action<long> sent)
        {
            _buffer = buffer;
            _length = length;
            _sent = sent;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            int written = 0;
            while (written < _length)
            {
                int block = Math.Min(MegaConstants.TransferBlockSize, _length - written);
                await stream.WriteAsync(_buffer.AsMemory(written, block), cancellationToken).ConfigureAwait(false);
                written += block;
                _sent(written);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }

    /// <summary>Reports cumulative progress at most a few times per second (and always at the end of a piece).</summary>
    private sealed class ProgressReporter(IProgress<long>? progress, long start, TimeProvider clock)
    {
        private long _last = long.MinValue;

        public long Base { get; set; } = start;

        public void Report(long withinPiece, bool force)
        {
            if (progress is null)
            {
                return;
            }

            long now = clock.GetTimestamp();
            if (!force && _last != long.MinValue && clock.GetElapsedTime(_last, now) < TimeSpan.FromMilliseconds(200))
            {
                return;
            }

            _last = now;
            progress.Report(Base + withinPiece);
        }
    }
}
