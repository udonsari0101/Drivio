using Microsoft.Win32.SafeHandles;
using Drivio.Core.FileSystem;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Content;

/// <summary>
/// The local, authoritative copy of a file that has changes the storage does not have yet (in
/// <c>staging\</c>), or of a file kept only locally (in <c>local\</c>).
/// </summary>
/// <remarks>
/// <para>The file is sparse. Bytes below <see cref="BaseLimit"/> that are not in <see cref="Valid"/> still come
/// from the remote version the changes are based on; bytes at or above <see cref="BaseLimit"/> that are not
/// in <see cref="Valid"/> are zeros (the file was truncated or extended there). Before an upload the missing
/// base ranges are copied in (<see cref="IsMaterialized"/>), because a storage takes whole files.</para>
/// <para><b>Change tracking.</b> For a file based on a remote version, the content also records which ranges
/// differ from what the storage holds (<see cref="BeginSend"/>): the bytes programs wrote, the zeros a growth
/// added, and the lowest length the file had. A save that touched a few ranges of a large file can then change
/// the remote file in place instead of sending it whole. The tracking starts with the record
/// (<see cref="StartChangeTracking"/>), is reset by every successful upload and stops for good when it becomes
/// too fine-grained to be worth it.</para>
/// <para>Thread-safe: <see cref="Gate"/> guards the bookkeeping; content I/O is positional and may overlap.</para>
/// </remarks>
internal sealed class StagedContent : IDisposable
{
    /// <summary>Beyond this many separate changed ranges the tracking stops and the next upload sends the whole file.</summary>
    internal const int MaxTrackedRanges = 4096;

    private readonly FileStream _stream;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private bool _disposed;

    // Changes since the remote version the next upload is based on; null when not tracked (guarded by Gate).
    private RangeSet? _changed;
    private long _lowWater;

    // The changes a running upload attempt took over; given back when it fails (guarded by Gate).
    private RangeSet? _sending;
    private long _sendingLowWater;
    private long? _sendingGeneration;
    private long _lastPrefixEdit;
    private byte[]? _sendSnapshot;
    private Action? _beforeEdit;

    private StagedContent(string path, FileStream stream)
    {
        DataPath = path;
        _stream = stream;
    }

    public Lock Gate { get; } = new();

    public string DataPath { get; private set; }

    /// <summary>Promotes a local-only file without closing it or overwriting a pending edit.</summary>
    public void MoveToStaging(string path)
    {
        _ioGate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // The handle is shared for rename. On failure it remains valid at the original path.
            File.Move(DataPath, path, overwrite: false);
            DataPath = path;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>The logical length.</summary>
    public long Size { get; private set; }

    /// <summary>Bytes below this offset that are not valid locally are read from the base version.</summary>
    public long BaseLimit { get; private set; }

    /// <summary>Ranges whose bytes in the local file are authoritative.</summary>
    public RangeSet Valid { get; private set; } = new();

    /// <summary>Incremented by every change; an upload that saw an older value must be repeated.</summary>
    public long Generation { get; private set; }

    // Install while holding the upload record lock. The callback runs outside Gate, before any
    // staged bytes change, so a restart cannot reuse a server prefix from before the edit.
    public void BeforeEdit(Action invalidate)
    {
        lock (Gate)
            _beforeEdit = invalidate;
    }

    private void PrepareEdit(bool changesExistingBytes)
    {
        Action? invalidate;
        lock (Gate)
        {
            Generation++;
            if (changesExistingBytes)
                _lastPrefixEdit = Generation;
            invalidate = _beforeEdit;
        }
        invalidate?.Invoke();
        if (invalidate is not null)
        {
            lock (Gate)
                _beforeEdit = null;
        }
    }

    public bool IsCurrentSend
    {
        get
        {
            lock (Gate)
                return _sendingGeneration == Generation;
        }
    }

    /// <summary>True when the whole content is local (nothing has to come from the base version).</summary>
    public bool IsMaterialized
    {
        get
        {
            lock (Gate)
                return Valid.Contains(0, Math.Min(BaseLimit, Size));
        }
    }

    public SafeFileHandle Handle => _stream.SafeFileHandle;

    /// <summary>Creates or opens a staging file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="size">The logical length.</param>
    /// <param name="baseLimit">See <see cref="BaseLimit"/>.</param>
    /// <param name="valid">Ranges already valid; <see langword="null"/> for none.</param>
    /// <param name="truncateFile">True to empty an existing file.</param>
    /// <param name="changed">The tracked changes of an earlier run (<see cref="ChangeSnapshot"/>); <see langword="null"/> when not tracked.</param>
    /// <param name="lowWater">The lowest length since the remote version the changes are based on; with <paramref name="changed"/>.</param>
    /// <param name="recover">Open an existing journal file without silently recreating missing data.</param>
    public static StagedContent Open(string path, long size, long baseLimit, RangeSet? valid, bool truncateFile, RangeSet? changed = null, long? lowWater = null, bool recover = false)
        => OpenCore(path, size, baseLimit, valid, recover ? FileMode.Open : truncateFile ? FileMode.Create : FileMode.OpenOrCreate, changed, lowWater);

    // Even if an earlier process left a stale counter, its staged bytes must never be replaced.
    public static StagedContent CreateUpload(string path, long size, long baseLimit)
        => OpenCore(path, size, baseLimit, null, FileMode.CreateNew, null, null);

    private static StagedContent OpenCore(string path, long size, long baseLimit, RangeSet? valid, FileMode mode, RangeSet? changed, long? lowWater)
    {
        bool sparse = mode is FileMode.Create or FileMode.CreateNew || (mode == FileMode.OpenOrCreate && !File.Exists(path));
        var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.RandomAccess,
            BufferSize = 0,
        });
        if (sparse)
            NativeMethods.TrySetSparse(stream.SafeFileHandle);

        var staged = new StagedContent(path, stream)
        {
            Size = size,
            BaseLimit = Math.Min(baseLimit, size),
            Valid = valid ?? new RangeSet(),
        };
        staged.Valid.Truncate(size);
        if (changed is not null)
        {
            changed.Truncate(size);
            staged._changed = changed;
            staged._lowWater = Math.Clamp(lowWater ?? size, 0, size);
        }

        try
        {
            // A longer file can contain edits persisted just before a crash. Never resize a
            // recovery source to fit a stale checkpoint, in either direction.
            if (mode == FileMode.Open)
            {
                if (stream.Length != size)
                    throw new IOException("The staged file length differs from its upload journal entry.");
            }
            else if (stream.Length != size)
                stream.SetLength(size);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        return staged;
    }

    /// <summary>Starts tracking changes against the remote version the content is based on.</summary>
    /// <param name="lowWater">How much of that version the content still holds: its current length, or zero when the file was emptied.</param>
    public void StartChangeTracking(long lowWater)
    {
        lock (Gate)
        {
            _changed = new RangeSet();
            _lowWater = Math.Clamp(lowWater, 0, Size);
            _sending = null;
        }
    }

    /// <summary>
    /// Starts an upload attempt: hands over the changes made since the last successful upload together with the
    /// current length, and starts recording anew. <see cref="EndSend"/> ends the attempt.
    /// </summary>
    /// <returns>The changes the attempt has to send.</returns>
    public async ValueTask<ChangePlan> BeginSendAsync(CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Hold the local gate only long enough to freeze a small file. Another append or
            // editor save can then proceed without interrupting a PUT already on the wire.
            byte[]? snapshot = null;
            if (Size is > 0 and <= 64 * 1024)
            {
                snapshot = new byte[(int)Size];
                int offset = 0;
                while (offset < snapshot.Length)
                {
                    int read = await RandomAccess.ReadAsync(Handle, snapshot.AsMemory(offset), offset, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        throw new EndOfStreamException("The staged file is shorter than expected.");
                    offset += read;
                }
            }
            lock (Gate)
            {
                ChangePlan plan = BeginSend();
                _sendSnapshot = snapshot;
                return plan;
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public ChangePlan BeginSend()
    {
        lock (Gate)
        {
            _sendingGeneration = Generation;
            if (_changed is null)
            {
                _sending = null;
                return new ChangePlan(Size, null, 0, Generation);
            }

            RangeSet taken = _changed;
            long low = _lowWater;
            if (_sending is not null)
            {
                // An attempt that never ended: its changes are not lost.
                foreach ((long start, long end) in _sending.Ranges)
                    taken.Add(start, end);
                low = Math.Min(low, _sendingLowWater);
            }

            taken.Truncate(Size);
            low = Math.Min(low, Size);
            _sending = taken;
            _sendingLowWater = low;
            _changed = new RangeSet();
            _lowWater = Size;
            return new ChangePlan(Size, [.. taken.Ranges], low, Generation);
        }
    }

    /// <summary>Ends an upload attempt: after a success the handed-over changes are on the storage; after a failure they are tracked again.</summary>
    /// <param name="sent">True when the storage now holds the content the attempt sent.</param>
    public void EndSend(bool sent)
    {
        lock (Gate)
        {
            RangeSet? taken = _sending;
            _sendingGeneration = null;
            _sendSnapshot = null;
            _sending = null;
            if (sent || taken is null || _changed is null)
                return;
            foreach ((long start, long end) in taken.Ranges)
                _changed.Add(start, end);
            _changed.Truncate(Size);
            _lowWater = Math.Min(_lowWater, _sendingLowWater);
            if (_changed.Count > MaxTrackedRanges)
                _changed = null;
        }
    }

    /// <summary>The tracked changes for the journal, those of a running attempt included; <see langword="null"/> ranges when not tracked.</summary>
    public (List<long[]>? Changed, long LowWater) ChangeSnapshot()
    {
        lock (Gate)
        {
            if (_changed is null)
                return (null, 0);
            if (_sending is null)
                return (_changed.ToPairs(), _lowWater);
            RangeSet union = _changed.Clone();
            foreach ((long start, long end) in _sending.Ranges)
                union.Add(start, end);
            union.Truncate(Size);
            return (union.ToPairs(), Math.Min(_lowWater, _sendingLowWater));
        }
    }

    /// <summary>Records a changed range (the caller holds <see cref="Gate"/>).</summary>
    private void MarkChangedLocked(long start, long end)
    {
        if (_changed is null || end <= start)
            return;
        _changed.Add(start, end);
        if (_changed.Count > MaxTrackedRanges)
            _changed = null;
    }

    /// <summary>Writes data at an offset; the file grows when the write ends beyond its end.</summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, long offset, bool writeThrough, CancellationToken cancellationToken) =>
        _ = await WriteAsync(data, offset, WriteMode.Normal, writeThrough, null, cancellationToken).ConfigureAwait(false);

    public async ValueTask<(long Position, int Count)> WriteAsync(
        ReadOnlyMemory<byte> data, long offset, WriteMode mode, bool writeThrough,
        Action<long, long, int>? validateSize, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Choosing the append offset and writing must share the same gate as writes, fills and truncations.
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long size;
            lock (Gate)
                size = Size;
            if (mode == WriteMode.Append)
                offset = size;
            if (mode == WriteMode.Constrained)
            {
                if (offset >= size)
                    return (offset, 0);
                data = data[..(int)Math.Min(data.Length, size - offset)];
            }

            if (offset > long.MaxValue - data.Length)
                throw new VfsException(VfsStatus.FileTooLarge, "The write position is too large.");
            long end = offset + data.Length;
            validateSize?.Invoke(size, end, data.Length);
            cancellationToken.ThrowIfCancellationRequested();
            PrepareEdit(offset < size);
            // Positional writes extend the file. Do not publish a larger logical size or valid
            // zero ranges until the write succeeds (for example, the cache disk may be full).
            await RandomAccess.WriteAsync(_stream.SafeFileHandle, data, offset, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                if (offset > Size)
                {
                    Valid.Add(Size, offset);
                    MarkChangedLocked(Size, offset);
                }
                Size = Math.Max(Size, end);
                Valid.Add(offset, end);
                MarkChangedLocked(offset, end);
                Generation++;
            }
            if (writeThrough)
                _stream.Flush(flushToDisk: true);
            return (offset, data.Length);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>Writes base content fetched for a gap; never overwrites bytes that became valid meanwhile.</summary>
    public async ValueTask FillAsync(ReadOnlyMemory<byte> data, long offset, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long end = offset + data.Length;
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<(long Start, long End)> gaps;
            lock (Gate)
                gaps = Valid.GetMissing(offset, Math.Min(end, Math.Min(BaseLimit, Size)));

            foreach ((long start, long stop) in gaps)
            {
                await RandomAccess.WriteAsync(_stream.SafeFileHandle, data.Slice((int)(start - offset), (int)(stop - start)), start, cancellationToken).ConfigureAwait(false);
                lock (Gate)
                    Valid.Add(start, stop);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>Sets the logical length (truncate or extend with zeros).</summary>
    public void SetLength(long length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Waits only for a local write or fill of this file in progress (never for the network).
        _ioGate.Wait();
        try
        {
            SetLengthCore(length);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private void SetLengthCore(long length)
    {
        PrepareEdit(length < Size);
        lock (Gate)
        {
            _stream.SetLength(length);
            if (length < Size)
            {
                Valid.Truncate(length);
                BaseLimit = Math.Min(BaseLimit, length);
                _changed?.Truncate(length);
                _lowWater = Math.Min(_lowWater, length);
                _sendingLowWater = Math.Min(_sendingLowWater, length);
            }
            else if (length > Size)
            {
                Valid.Add(Size, length);
                MarkChangedLocked(Size, length);
            }

            Size = length;
            Generation++;
        }
    }

    /// <summary>The ranges of <c>[offset, offset + count)</c> that must come from the base version.</summary>
    public List<(long Start, long End)> GetBaseGaps(long offset, long count)
    {
        lock (Gate)
        {
            long end = Math.Min(offset + count, Math.Min(BaseLimit, Size));
            return offset >= end ? [] : Valid.GetMissing(offset, end);
        }
    }

    /// <summary>Reads local bytes, including sparse holes within the staged file's logical length.</summary>
    public async ValueTask<int> ReadLocalAsync(Memory<byte> buffer, long offset, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long size;
        lock (Gate)
            size = Size;
        if (offset >= size)
            return 0;

        int count = (int)Math.Min(buffer.Length, size - offset);
        int total = 0;
        while (total < count)
        {
            int read = await RandomAccess.ReadAsync(_stream.SafeFileHandle, buffer.Slice(total, count - total), offset + total, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                // A concurrent truncate may shorten a read. Missing bytes in
                // authoritative staging must never be silently padded with zeros.
                lock (Gate)
                {
                    if (offset + total >= Size)
                        return total;
                }
                throw new VfsException(VfsStatus.FileCorrupt, "The staged file is shorter than expected.");
            }

            total += read;
        }

        return count;
    }

    public void Flush() => _stream.Flush(flushToDisk: true);

    public (long Size, long BaseLimit, List<long[]> Valid, long Generation) Snapshot()
    {
        lock (Gate)
            return (Size, BaseLimit, Valid.ToPairs(), Generation);
    }

    /// <summary>A read-only stream over <c>[offset, offset + length)</c> of the local file, for uploads.</summary>
    public Stream OpenWindow(long offset, long length)
    {
        lock (Gate)
        {
            if (_sendSnapshot is { } snapshot)
                return new MemoryStream(snapshot, checked((int)offset), checked((int)length), writable: false);
            return new WindowStream(this, _sendingGeneration ?? Generation, offset, length, allowGrowth: _sendingGeneration.HasValue);
        }
    }

    public async ValueTask<Stream> OpenCopyAsync(CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (Gate)
                return new WindowStream(this, Generation, 0, Size);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _stream.Dispose();
    }

    /// <summary>Closes the file and deletes it.</summary>
    public void Delete()
    {
        Dispose();
        AtomicFile.TryDelete(DataPath);
    }

    /// <summary>A forward-only read window over a file, read with positional I/O.</summary>
    private sealed class WindowStream(StagedContent owner, long generation, long start, long length, bool allowGrowth = false) : Stream
    {
        private long _position;

        private int Accept(int read)
        {
            lock (owner.Gate)
            {
                // A fixed-length upload can finish while a log grows. Replacing or truncating
                // existing bytes invalidates every outstanding window, including a later part.
                if (allowGrowth ? owner._lastPrefixEdit > generation : owner.Generation != generation)
                    throw new IOException("The staged file changed during transfer.");
            }
            if (read == 0)
                throw new EndOfStreamException("The staged file is shorter than expected.");
            _position += read;
            return read;
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, length);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = (int)Math.Min(buffer.Length, length - _position);
            if (count <= 0)
                return 0;
            return Accept(RandomAccess.Read(owner.Handle, buffer[..count], start + _position));
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = (int)Math.Min(buffer.Length, length - _position);
            if (count <= 0)
                return 0;
            return Accept(await RandomAccess.ReadAsync(owner.Handle, buffer[..count], start + _position, cancellationToken).ConfigureAwait(false));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => length + offset,
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>What an upload attempt has to send of a staged file (<see cref="StagedContent.BeginSend"/>).</summary>
/// <param name="Size">The file's length when the attempt started.</param>
/// <param name="Changed">
/// The ranges that differ from the remote version the changes are based on, ascending and within
/// <paramref name="Size"/>; <see langword="null"/> when changes are not tracked (only a whole-file upload is possible).
/// </param>
/// <param name="LowWater">The lowest length the file had since that version; the remote bytes from there on are not kept.</param>
/// <param name="Generation">The exact staged revision handed to the uploader.</param>
internal sealed record ChangePlan(long Size, IReadOnlyList<(long Start, long End)>? Changed, long LowWater, long Generation)
{
    /// <summary>The number of bytes in <see cref="Changed"/>.</summary>
    public long ChangedBytes => Changed?.Sum(static range => range.End - range.Start) ?? 0;
}
