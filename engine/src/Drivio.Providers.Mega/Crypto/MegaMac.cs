using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Drivio.Providers.Mega.Crypto;

/// <summary>
/// The chunk layout of file content: chunk n (from 0) is 128 KiB times (n + 1) long for the first eight
/// chunks, every later chunk is 1 MiB. A MAC is computed per chunk and the chunk MACs are condensed into
/// the eight bytes every file key carries.
/// </summary>
internal static class MegaChunks
{
    /// <summary>The size of the first chunk.</summary>
    public const long FirstChunk = 128 * 1024;

    /// <summary>The size of every chunk after the eighth.</summary>
    public const long LargeChunk = 1024 * 1024;

    /// <summary>Where the growing chunks end: 128 KiB times (1 + 2 + ... + 8).</summary>
    public const long GrowingEnd = FirstChunk * 36;

    /// <summary>The end of the chunk that contains <paramref name="position"/> (the next boundary after it).</summary>
    public static long ChunkEnd(long position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        if (position >= GrowingEnd)
        {
            return GrowingEnd + (((position - GrowingEnd) / LargeChunk) + 1) * LargeChunk;
        }

        long end = 0;
        for (int index = 1; index <= 8; index++)
        {
            end += FirstChunk * index;
            if (position < end)
            {
                return end;
            }
        }

        return GrowingEnd + LargeChunk;
    }

    /// <summary>
    /// The largest chunk boundary in <c>(start, start + maxLength]</c>, or <c>start + maxLength</c> when that
    /// range holds none (then a piece ends inside a chunk, which the transfer allows).
    /// </summary>
    public static long PieceEnd(long start, long maxLength, long fileLength)
    {
        long limit = Math.Min(fileLength, start + maxLength);
        long end = ChunkEnd(start);
        if (end >= limit)
        {
            return limit;
        }

        while (true)
        {
            long next = ChunkEnd(end);
            if (next > limit)
            {
                return end;
            }

            end = next;
        }
    }
}

/// <summary>
/// Computes the MAC of file content while it streams by, in order: per chunk a CBC-MAC under the file's AES
/// key with the nonce twice as initial vector (the last block zero-padded), and over the chunk MACs a
/// CBC-MAC with a zero vector, condensed to eight bytes (words 0 xor 1, 2 xor 3). Not thread-safe; the
/// state can be saved before a part and restored when the part has to be sent again.
/// </summary>
internal sealed class MegaMacCalculator : IDisposable
{
    private readonly Aes _aes;
    private readonly byte[] _initial = new byte[16];
    private State _state;

    public MegaMacCalculator(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> nonce)
    {
        if (nonce.Length != 8)
        {
            throw new CryptographicException("The nonce of a file is eight bytes long.");
        }

        _aes = MegaCrypto.CreateAes(aesKey);
        nonce.CopyTo(_initial);
        nonce.CopyTo(_initial.AsSpan(8));
        _state = new State
        {
            Chunk = (byte[])_initial.Clone(),
            Meta = new byte[16],
            Pending = new byte[16],
            ChunkEnd = MegaChunks.ChunkEnd(0),
        };
    }

    /// <summary>How many bytes were fed so far.</summary>
    public long Position => _state.Position;

    /// <summary>Feeds the next plaintext bytes.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int take = (int)Math.Min(data.Length, _state.ChunkEnd - _state.Position);
            Absorb(data[..take]);
            data = data[take..];
            _state.Position += take;
            if (_state.Position == _state.ChunkEnd)
            {
                CloseChunk();
                _state.ChunkEnd = MegaChunks.ChunkEnd(_state.Position);
            }
        }
    }

    /// <summary>The condensed MAC of everything fed so far. The calculator stays usable (the state is not changed).</summary>
    public byte[] Finish()
    {
        State saved = Save();
        try
        {
            if (_state.ChunkHasData)
            {
                CloseChunk();
            }

            byte[] condensed = new byte[8];
            ReadOnlySpan<byte> meta = _state.Meta;
            BinaryPrimitives.WriteUInt32BigEndian(condensed, BinaryPrimitives.ReadUInt32BigEndian(meta) ^ BinaryPrimitives.ReadUInt32BigEndian(meta[4..]));
            BinaryPrimitives.WriteUInt32BigEndian(condensed.AsSpan(4), BinaryPrimitives.ReadUInt32BigEndian(meta[8..]) ^ BinaryPrimitives.ReadUInt32BigEndian(meta[12..]));
            return condensed;
        }
        finally
        {
            Restore(saved);
        }
    }

    /// <summary>A copy of the current state.</summary>
    public State Save() => _state.Copy();

    /// <summary>Goes back to a saved state.</summary>
    public void Restore(State state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state = state.Copy();
    }

    public void Dispose() => _aes.Dispose();

    private void Absorb(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        _state.ChunkHasData = true;
        if (_state.PendingCount > 0)
        {
            int fill = Math.Min(16 - _state.PendingCount, data.Length);
            data[..fill].CopyTo(_state.Pending.AsSpan(_state.PendingCount));
            _state.PendingCount += fill;
            data = data[fill..];
            if (_state.PendingCount < 16)
            {
                return;
            }

            Step(_state.Pending);
            _state.PendingCount = 0;
        }

        int whole = data.Length / 16 * 16;
        if (whole > 0)
        {
            byte[] output = ArrayPool<byte>.Shared.Rent(whole);
            try
            {
                _aes.EncryptCbc(data[..whole], _state.Chunk, output.AsSpan(0, whole), PaddingMode.None);
                output.AsSpan(whole - 16, 16).CopyTo(_state.Chunk);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(output);
            }
        }

        data[whole..].CopyTo(_state.Pending);
        _state.PendingCount = data.Length - whole;
    }

    private void Step(ReadOnlySpan<byte> block)
    {
        Span<byte> mixed = stackalloc byte[16];
        for (int index = 0; index < 16; index++)
        {
            mixed[index] = (byte)(_state.Chunk[index] ^ block[index]);
        }

        _aes.EncryptEcb(mixed, _state.Chunk, PaddingMode.None);
    }

    private void CloseChunk()
    {
        if (_state.PendingCount > 0)
        {
            _state.Pending.AsSpan(_state.PendingCount).Clear();
            Step(_state.Pending);
            _state.PendingCount = 0;
        }

        Span<byte> mixed = stackalloc byte[16];
        for (int index = 0; index < 16; index++)
        {
            mixed[index] = (byte)(_state.Meta[index] ^ _state.Chunk[index]);
        }

        _aes.EncryptEcb(mixed, _state.Meta, PaddingMode.None);
        _initial.CopyTo(_state.Chunk, 0);
        _state.ChunkHasData = false;
    }

    /// <summary>The mutable state of the calculator.</summary>
    internal sealed class State
    {
        public required byte[] Chunk { get; init; }

        public required byte[] Meta { get; init; }

        public required byte[] Pending { get; init; }

        public int PendingCount { get; set; }

        public long Position { get; set; }

        public long ChunkEnd { get; set; }

        public bool ChunkHasData { get; set; }

        public State Copy() => new()
        {
            Chunk = (byte[])Chunk.Clone(),
            Meta = (byte[])Meta.Clone(),
            Pending = (byte[])Pending.Clone(),
            PendingCount = PendingCount,
            Position = Position,
            ChunkEnd = ChunkEnd,
            ChunkHasData = ChunkHasData,
        };
    }
}
