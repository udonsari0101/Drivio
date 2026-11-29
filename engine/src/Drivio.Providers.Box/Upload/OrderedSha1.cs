using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Drivio.Providers.Box.Upload;

/// <summary>
/// The SHA-1 of a whole file whose parts arrive in any order, as the commit of an upload session needs it.
/// Bytes that continue the hashed prefix are hashed at once; bytes ahead of it are kept in a temporary file
/// (deleted on close) until the gap before them is filled. Bytes that were hashed already (a part sent a second
/// time) are ignored. Thread-safe.
/// </summary>
internal sealed class OrderedSha1 : IAsyncDisposable
{
    private readonly long _total;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
    private readonly List<Segment> _pending = [];
    private SafeFileHandle? _spool;
    private long _spoolLength;
    private long _hashed;
    private byte[]? _result;
    private int _disposed;

    /// <summary>Creates the hasher for a file of <paramref name="total"/> bytes.</summary>
    public OrderedSha1(long total)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(total);
        _total = total;
    }

    /// <summary>Bytes of the file, from its start, that are hashed.</summary>
    public long HashedBytes
    {
        get
        {
            _gate.Wait();
            try
            {
                return _hashed;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    /// <summary>Bytes currently waiting in the temporary file (for tests and diagnostics).</summary>
    public long SpooledBytes => Volatile.Read(ref _spoolLength);

    /// <summary>Adds bytes at a position of the file.</summary>
    /// <param name="offset">Position of the first byte.</param>
    /// <param name="data">The bytes.</param>
    /// <param name="cancellationToken">Cancels waiting for the gate and the temporary file.</param>
    public async Task AppendAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (data.IsEmpty)
        {
            return;
        }

        long end = offset + data.Length;
        if (end > _total)
        {
            throw new ArgumentOutOfRangeException(nameof(data), "The bytes reach beyond the end of the file.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (end <= _hashed)
            {
                return;
            }

            if (offset <= _hashed)
            {
                _hash.AppendData(data.Span[(int)(_hashed - offset)..]);
                _hashed = end;
                await DrainAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            foreach (Segment segment in _pending)
            {
                if (segment.Start <= offset && segment.End >= end)
                {
                    return;
                }
            }

            _spool ??= OpenSpool();
            long position = _spoolLength;
            await RandomAccess.WriteAsync(_spool, data, position, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _spoolLength, position + data.Length);
            _pending.Add(new Segment(offset, end, position));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The digest of the whole file, once every byte was added; <c>null</c> before.</summary>
    public byte[]? TryGetHash()
    {
        _gate.Wait();
        try
        {
            if (_hashed < _total)
            {
                return null;
            }

            return _result ??= _hash.GetHashAndReset();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Hashes the waiting segments that now continue the prefix.</summary>
    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            _pending.RemoveAll(segment => segment.End <= _hashed);
            Segment? next = null;
            foreach (Segment segment in _pending)
            {
                if (segment.Start <= _hashed)
                {
                    next = segment;
                    break;
                }
            }

            if (next is not { } found)
            {
                break;
            }

            long from = found.SpoolPosition + (_hashed - found.Start);
            long remaining = found.End - _hashed;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BoxConstants.CopyBufferSize);
            try
            {
                while (remaining > 0)
                {
                    int wanted = (int)Math.Min(buffer.Length, remaining);
                    int read = await RandomAccess.ReadAsync(_spool!, buffer.AsMemory(0, wanted), from, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new IOException("The temporary upload file is shorter than expected.");
                    }

                    _hash.AppendData(buffer, 0, read);
                    from += read;
                    remaining -= read;
                    _hashed += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            _pending.Remove(found);
        }

        if (_pending.Count == 0 && _spool is not null)
        {
            // Nothing waits any more: give the disk space back.
            _spool.Dispose();
            _spool = null;
            Volatile.Write(ref _spoolLength, 0);
        }
    }

    private static SafeFileHandle OpenSpool()
    {
        string path = Path.Combine(Path.GetTempPath(), "drivio-box-" + Guid.NewGuid().ToString("N") + ".tmp");
        return File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _spool?.Dispose();
            _spool = null;
            _pending.Clear();
            _hash.Dispose();
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }

    private readonly record struct Segment(long Start, long End, long SpoolPosition);
}
