using System.Security.Cryptography;
using System.Text;

namespace Drivio.Providers.BackblazeB2;

/// <summary>Streams a known-length body followed by its SHA1 in the native upload format.</summary>
internal sealed class B2Sha1TrailerStream : Stream
{
    private readonly Stream _source;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
    private readonly IProgress<long>? _progress;
    private readonly string? _expectedSha1;
    private readonly long _length;
    private byte[]? _trailer;
    private long _read;
    private int _trailerOffset;

    public B2Sha1TrailerStream(Stream source, long length, string? expectedSha1, IProgress<long>? progress)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _source = source;
        _length = length;
        _expectedSha1 = expectedSha1;
        _progress = progress;
    }

    public string? CalculatedSha1 { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => checked(_length + 40);
    public override long Position { get => _read + _trailerOffset; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_read < _length)
        {
            int wanted = (int)Math.Min(buffer.Length, _length - _read);
            int count = _source.Read(buffer[..wanted]);
            Append(buffer[..count], count);
            return count;
        }

        return ReadTrailer(buffer);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_read < _length)
        {
            int wanted = (int)Math.Min(buffer.Length, _length - _read);
            int count = await _source.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false);
            Append(buffer.Span[..count], count);
            return count;
        }

        return ReadTrailer(buffer.Span);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private void Append(ReadOnlySpan<byte> bytes, int count)
    {
        if (count == 0)
        {
            throw new EndOfStreamException("The upload stream ended before its declared length.");
        }

        _hash.AppendData(bytes);
        _read += count;
        _progress?.Report(_read);
    }

    private int ReadTrailer(Span<byte> buffer)
    {
        if (_trailer is null)
        {
            CalculatedSha1 = Convert.ToHexStringLower(_hash.GetHashAndReset());
            _trailer = Encoding.ASCII.GetBytes(_expectedSha1 ?? CalculatedSha1);
        }

        int count = Math.Min(buffer.Length, _trailer.Length - _trailerOffset);
        _trailer.AsSpan(_trailerOffset, count).CopyTo(buffer);
        _trailerOffset += count;
        return count;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }
}
