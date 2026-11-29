using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Drivio.Engine.Runtime;

/// <summary>A seekable, incompressible synthetic file. Blocks are generated on demand, without using local disk.</summary>
internal sealed class SpeedTestDataStream : Stream
{
    public const int MarkerSize = 32;
    private const int AesBlockSize = 16;
    private readonly Aes _aes = Aes.Create();
    private readonly byte[] _counters = new byte[128 * 1024];
    private readonly byte[] _data = new byte[128 * 1024];
    private readonly byte[] _marker;
    private long _cachedBlock = -1;
    private long _position;

    public SpeedTestDataStream(byte[] key, long length)
    {
        _aes.Key = key;
        _marker = GetMarker(key);
        Length = length;
    }

    public static byte[] GetMarker(byte[] key) => SHA256.HashData(key);

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(Span<byte> buffer)
    {
        int total = 0;
        while (!buffer.IsEmpty && _position < Length)
        {
            long block = _position / _data.Length;
            if (_cachedBlock != block)
            {
                FillBlock(block);
            }
            int offset = (int)(_position % _data.Length);
            int count = (int)Math.Min(Length - _position, Math.Min(buffer.Length, _data.Length - offset));
            _data.AsSpan(offset, count).CopyTo(buffer);
            _position += count;
            total += count;
            buffer = buffer[count..];
        }
        return total;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<int>(cancellationToken)
            : ValueTask.FromResult(Read(buffer.Span));

    public override long Seek(long offset, SeekOrigin origin)
    {
        long start = origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        Position = checked(start + offset);
        return Position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _aes.Dispose();
        }
        base.Dispose(disposing);
    }

    private void FillBlock(long block)
    {
        long counter = block * (_data.Length / AesBlockSize);
        for (int offset = 0; offset < _counters.Length; offset += AesBlockSize)
        {
            BinaryPrimitives.WriteInt64LittleEndian(_counters.AsSpan(offset), counter++);
        }
        _aes.EncryptEcb(_counters, _data, PaddingMode.None);
        if (block == 0)
        {
            _marker.CopyTo(_data, 0);
        }
        _cachedBlock = block;
    }
}
