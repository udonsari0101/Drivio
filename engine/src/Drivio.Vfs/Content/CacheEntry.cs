using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Content;

/// <summary>
/// The persisted description of one cache entry (<c>blocks\&lt;key&gt;.json</c>): which remote file version the
/// content belongs to and which blocks of it are present.
/// </summary>
internal sealed class CacheEntryRecord
{
    public string Key { get; set; } = string.Empty;

    public string ItemId { get; set; } = string.Empty;

    public string? Version { get; set; }

    public long Size { get; set; }

    public DateTimeOffset? RemoteModified { get; set; }

    public int BlockSize { get; set; }

    public string Present { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastClosed { get; set; }

    public bool PreviewOnly { get; set; }

    public bool FromUpload { get; set; }
}

/// <summary>
/// The local content of one version of one remote file: a sparse data file (<c>blocks\&lt;key&gt;.dat</c>) with a
/// bitmap of the blocks that are present, tagged with the item's version. A block is marked present only
/// after all of its bytes were written, so an interrupted download never leaves content that looks complete.
/// </summary>
/// <remarks>
/// Thread-safe. <see cref="Gate"/> guards the bitmap, the in-flight table and the counters; file I/O happens
/// outside it with positional reads and writes, which may run concurrently.
/// </remarks>
internal sealed class CacheEntry
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly ulong[] _present;
    private readonly Lock _persistGate = new();
    private FileStream? _stream;
    private int _streamUsers;
    private bool _metaDirty;

    private CacheEntry(string directory, string key, ItemId id, string? version, long size, DateTimeOffset? remoteModified, int blockSize, ulong[] present)
    {
        Key = key;
        DataPath = System.IO.Path.Combine(directory, key + ".dat");
        MetaPath = System.IO.Path.Combine(directory, key + ".json");
        Id = id;
        Version = version;
        Size = size;
        RemoteModified = remoteModified;
        BlockSize = blockSize;
        BlockCount = size <= 0 ? 0 : (int)Math.Min(int.MaxValue, ((size - 1) / blockSize) + 1);
        _present = present.Length >= (BlockCount + 63) / 64 ? present : new ulong[(BlockCount + 63) / 64];
    }

    public Lock Gate { get; } = new();

    public string Key { get; }

    public string DataPath { get; }

    public string MetaPath { get; }

    public ItemId Id { get; set; }

    public string? Version { get; }

    public long Size { get; }

    public DateTimeOffset? RemoteModified { get; }

    public int BlockSize { get; }

    public int BlockCount { get; }

    /// <summary>The seam path the file had when it was last used.</summary>
    public string LastPath { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastClosed { get; set; }

    /// <summary>True while every read came from thumbnail and preview generation.</summary>
    public bool PreviewOnly { get; set; } = true;

    /// <summary>True when the content came from an upload (write-cache lifetime applies).</summary>
    public bool FromUpload { get; set; }

    /// <summary>Open handles using the entry; an entry in use is never deleted.</summary>
    public int Users { get; set; }

    /// <summary>True once the entry was dropped; nothing may be read from it any more.</summary>
    public bool Discarded { get; set; }

    /// <summary>Blocks being downloaded, by block index.</summary>
    public Dictionary<int, TaskCompletionSource<bool>> Inflight { get; } = [];

    /// <summary>Cancels every download of the entry (close of the last handle, invalidation, delete, resize).</summary>
    public CancellationTokenSource Downloads { get; private set; } = new();

    /// <summary>For storages without ranged reads: the stream running from the start of the file, if any.</summary>
    public Task? SequentialRun { get; set; }

    /// <summary>
    /// The item version downloads are made conditional on (<see cref="ReadOptions.IfVersion"/>), so that one
    /// file is never assembled from two versions; <see langword="null"/> when the storage keeps a separate
    /// content version (metadata changes must not break reads) or no version at all.
    /// </summary>
    public string? ReadIfVersion { get; set; }

    /// <summary>Limits the ranged downloads of this file that run at once; set when the entry is first used.</summary>
    public SemaphoreSlim? RangeSlots { get; set; }

    public long PresentBytes
    {
        get
        {
            lock (Gate)
            {
                long total = 0;
                for (int block = 0; block < BlockCount; block++)
                {
                    if (IsPresentLocked(block))
                        total += BlockLength(block);
                }

                return total;
            }
        }
    }

    public bool IsComplete
    {
        get
        {
            lock (Gate)
            {
                for (int block = 0; block < BlockCount; block++)
                {
                    if (!IsPresentLocked(block))
                        return false;
                }

                return true;
            }
        }
    }

    public static CacheEntry Create(string directory, string key, ItemId id, string? version, long size, DateTimeOffset? remoteModified, int blockSize, DateTimeOffset now) =>
        new(directory, key, id, version, size, remoteModified, blockSize, [])
        {
            CreatedAt = now,
            LastClosed = now,
        };

    public static CacheEntry? Load(string directory, string metaPath)
    {
        CacheEntryRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<CacheEntryRecord>(File.ReadAllBytes(metaPath), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }

        // The record can only name its own data file. Do not use a different key found in a cache file to
        // construct a path for this entry's data or to delete another file during cache maintenance.
        if (record is null || string.IsNullOrEmpty(record.Key)
            || !string.Equals(record.Key, System.IO.Path.GetFileNameWithoutExtension(metaPath), StringComparison.Ordinal)
            || record.BlockSize <= 0 || record.Size < 0)
            return null;

        ulong[] bits;
        try
        {
            byte[] raw = Convert.FromBase64String(record.Present);
            bits = new ulong[raw.Length / 8];
            Buffer.BlockCopy(raw, 0, bits, 0, bits.Length * 8);
        }
        catch (FormatException)
        {
            bits = [];
        }

        var entry = new CacheEntry(directory, record.Key, new ItemId(record.ItemId), record.Version, record.Size, record.RemoteModified, record.BlockSize, bits)
        {
            LastPath = record.Path,
            CreatedAt = record.CreatedAt,
            LastClosed = record.LastClosed,
            PreviewOnly = record.PreviewOnly,
            FromUpload = record.FromUpload,
        };

        try
        {
            entry.ForgetMissingTail(new FileInfo(entry.DataPath).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return entry;
    }

    // Sparse holes inside the file are valid. No block spanning or following
    // physical EOF can be complete, even if the persisted bitmap claims it is.
    private void ForgetMissingTail(long length)
    {
        if (length >= Size)
            return;
        int block = (int)Math.Min(BlockCount, length / BlockSize);
        if (block >= BlockCount)
            return;
        lock (Gate)
        {
            int word = block >> 6;
            ulong keep = (1UL << (block & 63)) - 1;
            Span<ulong> tail = _present.AsSpan(word + 1);
            if ((_present[word] & ~keep) == 0 && !tail.ContainsAnyExcept(0UL))
                return; // Normal partially downloaded sparse file.
            _present[word] &= keep;
            tail.Clear();
            _metaDirty = true;
        }
    }

    public long BlockLength(int block) => Math.Min(BlockSize, Size - ((long)block * BlockSize));

    public bool IsPresent(int block)
    {
        lock (Gate)
            return IsPresentLocked(block);
    }

    public bool IsPresentLocked(int block) => block >= 0 && block < BlockCount && (_present[block >> 6] & (1UL << (block & 63))) != 0;

    public bool IsRangePresent(long offset, long count)
    {
        long end = Math.Min(Size, offset + count);
        if (offset >= end)
            return true;
        int first = (int)(offset / BlockSize);
        int last = (int)((end - 1) / BlockSize);
        lock (Gate)
        {
            for (int block = first; block <= last; block++)
            {
                if (!IsPresentLocked(block))
                    return false;
            }
        }

        return true;
    }

    public void MarkPresentLocked(int block)
    {
        _present[block >> 6] |= 1UL << (block & 63);
        _metaDirty = true;
    }

    public void MarkAllPresent()
    {
        lock (Gate)
        {
            for (int block = 0; block < BlockCount; block++)
                MarkPresentLocked(block);
        }
    }

    /// <summary>Replaces the download cancellation after a cancel-all, so that later reads can download again.</summary>
    public void ResetDownloads()
    {
        lock (Gate)
        {
            if (Downloads.IsCancellationRequested)
            {
                Downloads.Dispose();
                Downloads = new CancellationTokenSource();
            }
        }
    }

    /// <summary>Writes one complete block and marks it present.</summary>
    public async ValueTask WriteBlockAsync(int block, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        SafeFileHandle handle = AcquireStream().SafeFileHandle;
        try
        {
            await RandomAccess.WriteAsync(handle, data, (long)block * BlockSize, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseStream();
        }

        lock (Gate)
            MarkPresentLocked(block);
    }

    /// <summary>Reads present content. The caller made sure the range is present.</summary>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellationToken)
    {
        if (offset >= Size)
            return 0;
        int count = (int)Math.Min(buffer.Length, Size - offset);
        SafeFileHandle handle = AcquireStream().SafeFileHandle;
        try
        {
            int total = 0;
            while (total < count)
            {
                int read = await RandomAccess.ReadAsync(handle, buffer.Slice(total, count - total), offset + total, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    ForgetMissingTail(RandomAccess.GetLength(handle));
                    throw new EndOfStreamException("A cached block is shorter than expected.");
                }

                total += read;
            }

            return count;
        }
        finally
        {
            ReleaseStream();
        }
    }

    /// <summary>Opens (or shares) the data file.</summary>
    public FileStream AcquireStream()
    {
        lock (Gate)
        {
            if (Discarded)
                throw new Core.FileSystem.VfsException(Core.FileSystem.VfsStatus.FileInvalid, "The cached content was discarded.");
            if (_stream is null)
            {
                bool created = !File.Exists(DataPath);
                _stream = new FileStream(DataPath, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.ReadWrite | FileShare.Delete,
                    Options = FileOptions.Asynchronous | FileOptions.RandomAccess,
                    BufferSize = 0,
                });
                if (created)
                    NativeMethods.TrySetSparse(_stream.SafeFileHandle);
            }

            _streamUsers++;
            return _stream;
        }
    }

    public void ReleaseStream()
    {
        lock (Gate)
            _streamUsers--;
    }

    /// <summary>Closes the data file when nobody uses it and writes the description when it changed.</summary>
    /// <remarks>
    /// Callers on several threads (the close of the last handle of each file that uses the entry, cache
    /// maintenance, the end of the session) are serialised, so that descriptions are written one at a time
    /// and in the order in which they were taken: a later description is never overwritten by an earlier one.
    /// A description that could not be written is written again by the next call.
    /// </remarks>
    public void Persist(bool closeFile)
    {
        lock (_persistGate)
        {
            FileStream? toClose = null;
            CacheEntryRecord? record = null;
            lock (Gate)
            {
                if (Discarded)
                    return;
                if (closeFile && _streamUsers == 0 && Users == 0 && Inflight.Count == 0)
                {
                    toClose = _stream;
                    _stream = null;
                }

                if (_metaDirty || !File.Exists(MetaPath))
                {
                    record = ToRecordLocked();
                    _metaDirty = false;
                }

                // Data first, description second: a description never claims blocks that are not on disk.
                if (record is not null)
                    (toClose ?? _stream)?.Flush(flushToDisk: true);
            }

            toClose?.Dispose();
            if (record is null)
                return;

            try
            {
                AtomicFile.WriteJson(MetaPath, record, JsonOptions);
            }
            catch
            {
                MarkDirty();
                throw;
            }
        }
    }

    public void MarkDirty()
    {
        lock (Gate)
            _metaDirty = true;
    }

    /// <summary>Drops the entry: cancels its downloads and deletes both files. Failures to delete are reported.</summary>
    public bool Discard()
    {
        FileStream? stream;
        lock (Gate)
        {
            if (Discarded)
                return true;
            Discarded = true;
            stream = _stream;
            _stream = null;
            foreach (TaskCompletionSource<bool> waiter in Inflight.Values)
                FailBlock(waiter, new Core.FileSystem.VfsException(Core.FileSystem.VfsStatus.FileInvalid, "The cached content was discarded."));
            Inflight.Clear();
        }

        try
        {
            Downloads.Cancel();
        }
        catch (AggregateException)
        {
            // Callbacks of the cancelled downloads failed; the downloads are gone either way.
        }

        stream?.Dispose();
        bool ok = TryDelete(DataPath);
        ok &= TryDelete(MetaPath);
        return ok;
    }

    internal static void FailBlock(TaskCompletionSource<bool> waiter, Exception error)
    {
        // Read-ahead blocks may have no reader, and a reader can stop waiting before the fetch fails.
        // Observe the fault here as well; readers that do await the task still receive the same error.
        if (waiter.TrySetException(error))
            _ = waiter.Task.Exception;
    }

    public CacheEntryRecord ToRecordLocked()
    {
        byte[] raw = new byte[_present.Length * 8];
        Buffer.BlockCopy(_present, 0, raw, 0, raw.Length);
        return new CacheEntryRecord
        {
            Key = Key,
            ItemId = Id.Value,
            Version = Version,
            Size = Size,
            RemoteModified = RemoteModified,
            BlockSize = BlockSize,
            Present = Convert.ToBase64String(raw),
            Path = LastPath,
            CreatedAt = CreatedAt,
            LastClosed = LastClosed,
            PreviewOnly = PreviewOnly,
            FromUpload = FromUpload,
        };
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
