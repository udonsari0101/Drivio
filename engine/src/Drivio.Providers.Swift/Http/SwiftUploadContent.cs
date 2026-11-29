using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using Drivio.Core.Storage;

namespace Drivio.Providers.Swift.Http;

/// <summary>
/// The bytes of one upload across its attempts: exactly <see cref="Length"/> bytes of the caller's stream (or
/// all of it when the length is unknown), the progress they feed, and the MD5 digest of what the last
/// complete attempt sent, which the provider compares with the entity tag the store answers.
/// </summary>
/// <remarks>
/// A second attempt can send the same bytes when the first one has not read anything yet (the server answered
/// before the body, as it does with "Expect: 100-continue") or when the source can seek back to where it
/// started. The caller's stream is never disposed.
/// </remarks>
internal sealed class UploadBody
{
    private int _started;
    private long _sent;
    private byte[]? _digest;

    public UploadBody(Stream source, long? length, TransferProgress progress)
    {
        Source = source;
        Length = length;
        Progress = progress;
        StartPosition = source.CanSeek ? source.Position : -1;
    }

    public Stream Source { get; }

    public long? Length { get; }

    public TransferProgress Progress { get; }

    /// <summary>The position the body starts at in a seekable source; -1 otherwise.</summary>
    public long StartPosition { get; }

    /// <summary>Whether another attempt can send the same bytes.</summary>
    public bool CanReplay => Volatile.Read(ref _started) == 0 || StartPosition >= 0;

    /// <summary>
    /// Whether the request should wait for "100 Continue" before sending the body: when the body cannot be
    /// sent twice (a rejected token must be answered before it goes), when its length is unknown, or when it
    /// is large enough that sending it into a refusal would waste time. Small bodies that can be sent again go
    /// at once, so a front end that does not answer "100 Continue" costs them no wait.
    /// </summary>
    public bool PreferContinue => StartPosition < 0 || Length is null || Length > ContinueThreshold;

    /// <summary>Bodies above this size wait for "100 Continue": 1 MiB.</summary>
    private const long ContinueThreshold = 1L << 20;

    /// <summary>Bytes the last attempt sent.</summary>
    public long BytesSent => Interlocked.Read(ref _sent);

    /// <summary>The MD5 digest (lower-case hexadecimal) of the body the last attempt sent completely; <c>null</c> before.</summary>
    public string? Md5 => Volatile.Read(ref _digest) is { } digest ? Convert.ToHexStringLower(digest) : null;

    /// <summary>The content of one attempt.</summary>
    public SwiftUploadContent CreateContent() => new(this);

    /// <summary>Called when an attempt starts reading: rewinds for a repeat and takes back the bytes counted before.</summary>
    internal void BeginAttempt()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            if (StartPosition < 0)
            {
                throw new InvalidOperationException("The upload body was already sent and its source cannot seek back.");
            }

            Source.Position = StartPosition;
        }

        Progress.Add(-Interlocked.Exchange(ref _sent, 0));
        Volatile.Write(ref _digest, null);
    }

    internal void Count(int read)
    {
        Interlocked.Add(ref _sent, read);
        Progress.Add(read);
    }

    internal void Complete(byte[] digest) => Volatile.Write(ref _digest, digest);
}

/// <summary>The HTTP body of one attempt of an <see cref="UploadBody"/>, with a kick of the inactivity watchdog for every chunk sent.</summary>
internal sealed class SwiftUploadContent : HttpContent
{
    private const int BufferSize = 128 * 1024;

    private readonly UploadBody _body;
    private InactivityWatchdog? _watchdog;

    public SwiftUploadContent(UploadBody body) => _body = body;

    /// <summary>The watchdog to kick while bytes move.</summary>
    public void Attach(InactivityWatchdog? watchdog) => _watchdog = watchdog;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        _body.BeginAttempt();
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long remaining = _body.Length ?? long.MaxValue;
            while (remaining > 0)
            {
                int wanted = (int)Math.Min(buffer.Length, remaining);
                int read = await _body.Source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    if (_body.Length is not null)
                    {
                        throw StorageException.Integrity("the content ended before the announced length");
                    }

                    break;
                }

                md5.AppendData(buffer, 0, read);
                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
                _body.Count(read);
                _watchdog?.Kick();
            }

            _body.Complete(md5.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _body.Length ?? 0;
        return _body.Length is not null;
    }
}

/// <summary>Checks the entity tag a store answered against the digest of what was sent.</summary>
internal static class UploadDigest
{
    /// <summary>
    /// Fails with <see cref="StorageErrorKind.Integrity"/> when the store reports a plain MD5 entity tag that
    /// differs from the digest of the bytes sent.
    /// </summary>
    public static void Verify(string? sentMd5, string? answeredETag, ItemId item)
    {
        if (sentMd5 is null || answeredETag is null)
        {
            return;
        }

        string etag = answeredETag.Trim().Trim('"');
        if (etag.Length == 32 && etag.All(char.IsAsciiHexDigit) && !string.Equals(etag, sentMd5, StringComparison.OrdinalIgnoreCase))
        {
            throw StorageException.Integrity("the stored content does not have the MD5 digest of the bytes sent", item);
        }
    }
}
