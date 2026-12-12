using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Content;

/// <summary>The lifetimes and bounds that decide which cached content may stay.</summary>
internal sealed record ContentRetention
{
    public TimeSpan ReadLifetime { get; init; }

    public TimeSpan WriteLifetime { get; init; }

    public bool RetainAcrossSessions { get; init; }

    public TimeSpan RetainedLifetime { get; init; }

    public bool RetainPreviewContent { get; init; }

    public long? MaxBytes { get; init; }

    public static ContentRetention From(VolumeCacheOptions cache) => new()
    {
        ReadLifetime = cache.ReadLifetime,
        WriteLifetime = cache.WriteLifetime,
        RetainAcrossSessions = cache.RetainAcrossSessions,
        RetainedLifetime = cache.RetainedLifetime,
        RetainPreviewContent = cache.RetainPreviewContent,
        MaxBytes = cache.MaxBytes,
    };
}

/// <summary>
/// The downloaded content of one drive (<c>blocks\</c>): one <see cref="CacheEntry"/> per remote file version,
/// the index that finds an entry by item, and the rules that drop content (lifetimes counted from the last
/// close, an optional size bound, the session rules at connect and disconnect).
/// </summary>
/// <remarks>Thread-safe. Never touches an entry that is in use or downloading.</remarks>
internal sealed class ContentStore
{
    /// <summary>Entries larger than this are never treated as preview content.</summary>
    public const long PreviewMaxBytes = 16L << 20;

    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CacheEntry> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<ItemId, CacheEntry> _byId = [];

    public ContentStore(string directory, TimeProvider time, ILogger logger)
    {
        _directory = directory;
        _time = time;
        _logger = logger;
    }

    public string Directory => _directory;

    /// <summary>Reads the entries left by an earlier session and drops what the session rules do not keep.</summary>
    public CacheDeleteResult LoadExisting(ContentRetention retention, bool sessionStart)
    {
        int deleted = 0;
        int failed = 0;
        long freed = 0;
        if (!System.IO.Directory.Exists(_directory))
            return new CacheDeleteResult();

        DateTimeOffset now = _time.GetUtcNow();
        int leftovers = AtomicFile.DeleteLeftovers(_directory);
        if (leftovers > 0)
            _logger.LogDebug("{Count} temporary files of an interrupted session were deleted from the content cache.", leftovers);
        foreach (string meta in System.IO.Directory.EnumerateFiles(_directory, "*.json"))
        {
            CacheEntry? entry = CacheEntry.Load(_directory, meta);
            if (entry is null)
            {
                string data = Path.ChangeExtension(meta, ".dat");
                AtomicFile.TryDelete(meta);
                AtomicFile.TryDelete(data);
                continue;
            }

            if (sessionStart && !IsRetainedAcrossSessions(entry, retention, now))
            {
                long bytes = entry.PresentBytes;
                if (entry.Discard())
                {
                    deleted++;
                    freed += bytes;
                }
                else
                {
                    failed++;
                }

                continue;
            }

            lock (_gate)
            {
                if (_byId.TryGetValue(entry.Id, out CacheEntry? older))
                {
                    // Two entries for one item: keep the newer one.
                    if (older.CreatedAt >= entry.CreatedAt)
                    {
                        entry.Discard();
                        continue;
                    }

                    _byKey.Remove(older.Key);
                    older.Discard();
                }

                _byKey[entry.Key] = entry;
                _byId[entry.Id] = entry;
            }
        }

        // Data files without description: half-created entries of a crash.
        foreach (string data in System.IO.Directory.EnumerateFiles(_directory, "*.dat"))
        {
            string key = Path.GetFileNameWithoutExtension(data);
            bool known;
            lock (_gate)
                known = _byKey.ContainsKey(key);
            if (!known && !File.Exists(Path.ChangeExtension(data, ".json")))
                AtomicFile.TryDelete(data);
        }

        return new CacheDeleteResult { DeletedFiles = deleted, FreedBytes = freed, FailedFiles = failed };
    }

    public static bool IsRetainedAcrossSessions(CacheEntry entry, ContentRetention retention, DateTimeOffset now)
    {
        bool expired = now - entry.LastClosed > retention.RetainedLifetime;
        if (expired)
            return false;
        if (retention.RetainAcrossSessions)
            return true;
        return retention.RetainPreviewContent && entry.PreviewOnly && entry.Size <= PreviewMaxBytes && !entry.FromUpload;
    }

    /// <summary>
    /// Returns the entry for a remote file version: the existing one when identity, version, size and modified
    /// time still match, otherwise a new, empty one (an outdated entry is dropped).
    /// </summary>
    /// <param name="id">The item.</param>
    /// <param name="version">The content version.</param>
    /// <param name="size">The size.</param>
    /// <param name="remoteModified">The remote modified time.</param>
    /// <param name="blockSize">The block size of a new entry.</param>
    /// <param name="path">The seam path, for the cached-file list.</param>
    /// <param name="attachUnless">With <paramref name="attach"/>: the entry the file already uses, which is not counted again.</param>
    /// <param name="attach">
    /// True when a file attaches to the returned entry in the same step (its <see cref="CacheEntry.Users"/> count
    /// grows), so that no other thread can see the entry unused in between (see <see cref="AdoptFile"/>).
    /// </param>
    public CacheEntry GetOrCreate(ItemId id, string? version, long size, DateTimeOffset? remoteModified, int blockSize, string path, CacheEntry? attachUnless = null, bool attach = false)
    {
        CacheEntry? outdated = null;
        CacheEntry entry;
        lock (_gate)
        {
            if (_byId.TryGetValue(id, out CacheEntry? existing) && !existing.Discarded && Matches(existing, version, size, remoteModified))
            {
                existing.LastPath = path;
                if (attach && !ReferenceEquals(existing, attachUnless))
                {
                    lock (existing.Gate)
                        existing.Users++;
                }

                return existing;
            }

            if (existing is not null)
            {
                outdated = existing;
                _byId.Remove(id);
                _byKey.Remove(existing.Key);
            }

            entry = CacheEntry.Create(_directory, NewKey(), id, version, size, remoteModified, blockSize, _time.GetUtcNow());
            entry.LastPath = path;
            if (attach)
                entry.Users = 1;
            _byKey.Add(entry.Key, entry);
            _byId[id] = entry;
        }

        if (outdated is not null)
        {
            _logger.LogDebug("Cached content of item {Key} is outdated and was dropped.", outdated.Key);
            outdated.Discard();
        }

        return entry;
    }

    public CacheEntry? TryGet(ItemId id)
    {
        lock (_gate)
            return _byId.TryGetValue(id, out CacheEntry? entry) && !entry.Discarded ? entry : null;
    }

    public CacheEntry? TryGetByKey(string key)
    {
        lock (_gate)
            return _byKey.TryGetValue(key, out CacheEntry? entry) && !entry.Discarded ? entry : null;
    }

    /// <summary>The item behind an entry got a new handle (path-addressed storage after a rename).</summary>
    public void Rekey(ItemId oldId, ItemId newId, string newPath)
    {
        if (oldId == newId)
            return;
        CacheEntry? displaced = null;
        lock (_gate)
        {
            if (!_byId.Remove(oldId, out CacheEntry? entry))
                return;
            if (_byId.Remove(newId, out displaced))
                _byKey.Remove(displaced.Key);
            entry.Id = newId;
            entry.LastPath = newPath;
            entry.MarkDirty();
            _byId[newId] = entry;
        }

        displaced?.Discard();
    }

    /// <summary>Drops the entry of an item, if any. Returns the bytes freed.</summary>
    public long Discard(ItemId id)
    {
        CacheEntry? entry;
        lock (_gate)
        {
            if (!_byId.Remove(id, out entry))
                return 0;
            _byKey.Remove(entry.Key);
        }

        long bytes = entry.PresentBytes;
        entry.Discard();
        return bytes;
    }

    public void Discard(CacheEntry entry)
    {
        lock (_gate)
        {
            if (_byKey.Remove(entry.Key))
            {
                if (_byId.TryGetValue(entry.Id, out CacheEntry? current) && ReferenceEquals(current, entry))
                    _byId.Remove(entry.Id);
            }
        }

        entry.Discard();
    }

    /// <summary>
    /// Turns an uploaded staging file into complete cached content of the item's new version (it then lives for
    /// the write-cache lifetime). The source file is moved.
    /// </summary>
    /// <remarks>
    /// The hand-over races with Windows: the close of the writer's handle and the next program's open of the
    /// same file arrive on different threads of the driver, so a reader may already have attached an entry of
    /// its own (and be downloading into it) when the uploaded copy arrives. An entry that is in use is never
    /// replaced: the reader keeps it and the uploaded copy is deleted instead.
    /// </remarks>
    /// <returns>The entry that now holds the item's content: the adopted one, or the one in use.</returns>
    public CacheEntry AdoptFile(string sourcePath, ItemId id, string? version, long size, DateTimeOffset? remoteModified, int blockSize, string path)
    {
        lock (_gate)
        {
            if (_byId.TryGetValue(id, out CacheEntry? current) && !current.Discarded && IsInUse(current))
            {
                AtomicFile.TryDelete(sourcePath);
                _logger.LogDebug("The uploaded copy of item {Key} was not kept: a reader already uses cached content of it.", current.Key);
                return current;
            }
        }

        if (new FileInfo(sourcePath).Length != size)
            throw new IOException("The uploaded copy does not match the reported file size.");
        string key = NewKey();
        DateTimeOffset now = _time.GetUtcNow();
        var entry = CacheEntry.Create(_directory, key, id, version, size, remoteModified, blockSize, now);
        entry.LastPath = path;
        entry.FromUpload = true;
        entry.PreviewOnly = false;
        File.Move(sourcePath, entry.DataPath, overwrite: true);
        entry.MarkAllPresent();
        entry.Persist(closeFile: true);

        CacheEntry? replaced;
        lock (_gate)
        {
            if (_byId.TryGetValue(id, out CacheEntry? current) && !current.Discarded && IsInUse(current))
            {
                // A reader attached while the copy was being moved in: it wins.
                replaced = entry;
            }
            else
            {
                _byId.Remove(id, out replaced);
                if (replaced is not null)
                    _byKey.Remove(replaced.Key);
                _byKey.Add(key, entry);
                _byId[id] = entry;
            }
        }

        if (ReferenceEquals(replaced, entry))
        {
            entry.Discard();
            lock (_gate)
                return _byId.TryGetValue(id, out CacheEntry? winner) ? winner : entry;
        }

        replaced?.Discard();
        return entry;
    }

    /// <summary>True while a file uses the entry or blocks of it are being downloaded.</summary>
    private static bool IsInUse(CacheEntry entry)
    {
        lock (entry.Gate)
            return entry.Users > 0 || entry.Inflight.Count > 0;
    }

    public IReadOnlyList<CacheEntry> Snapshot()
    {
        lock (_gate)
            return [.. _byKey.Values];
    }

    public void PersistAll(bool closeFiles)
    {
        foreach (CacheEntry entry in Snapshot())
        {
            try
            {
                entry.Persist(closeFiles);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "The description of cache entry {Key} could not be written.", entry.Key);
            }
        }
    }

    /// <summary>
    /// One maintenance pass: drops entries whose lifetime ended and, with a size bound, the entries closed
    /// longest ago until the bound holds. Entries in use or downloading are left alone.
    /// </summary>
    public CacheDeleteResult Trim(ContentRetention retention, Func<CacheEntry, bool> isProtected, bool sessionEnd)
    {
        DateTimeOffset now = _time.GetUtcNow();
        int deleted = 0;
        int failed = 0;
        int skipped = 0;
        long freed = 0;

        var candidates = new List<(CacheEntry Entry, long Bytes)>();
        long total = 0;
        foreach (CacheEntry entry in Snapshot())
        {
            long bytes = entry.PresentBytes;
            total += bytes;
            bool busy;
            lock (entry.Gate)
                busy = entry.Users > 0 || entry.Inflight.Count > 0;
            if (busy || isProtected(entry))
            {
                skipped++;
                continue;
            }

            bool expired = sessionEnd
                ? !IsRetainedAcrossSessions(entry, retention, now)
                : now - entry.LastClosed >= GetLifetime(entry, retention);
            if (expired)
            {
                if (Drop(entry))
                {
                    deleted++;
                    freed += bytes;
                    total -= bytes;
                }
                else
                {
                    failed++;
                }
            }
            else
            {
                candidates.Add((entry, bytes));
            }
        }

        if (retention.MaxBytes is { } max && total > max)
        {
            foreach ((CacheEntry entry, long bytes) in candidates.OrderBy(c => c.Entry.LastClosed))
            {
                if (total <= max)
                    break;
                if (Drop(entry))
                {
                    deleted++;
                    freed += bytes;
                    total -= bytes;
                }
                else
                {
                    failed++;
                }
            }
        }

        return new CacheDeleteResult { DeletedFiles = deleted, FreedBytes = freed, FailedFiles = failed, SkippedFiles = 0 };
    }

    public static TimeSpan GetLifetime(CacheEntry entry, ContentRetention retention)
    {
        if (retention.RetainAcrossSessions)
            return Max(retention.RetainedLifetime, entry.FromUpload ? retention.WriteLifetime : retention.ReadLifetime);
        TimeSpan lifetime = entry.FromUpload ? retention.WriteLifetime : retention.ReadLifetime;
        if (retention.RetainPreviewContent && entry.PreviewOnly && !entry.FromUpload && entry.Size <= PreviewMaxBytes)
            lifetime = Max(lifetime, retention.RetainedLifetime);
        return lifetime;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>Drops one entry unless it came into use in the meantime.</summary>
    public bool Drop(CacheEntry entry)
    {
        lock (entry.Gate)
        {
            if (entry.Users > 0 || entry.Inflight.Count > 0)
                return false;
        }

        lock (_gate)
        {
            _byKey.Remove(entry.Key);
            if (_byId.TryGetValue(entry.Id, out CacheEntry? current) && ReferenceEquals(current, entry))
                _byId.Remove(entry.Id);
        }

        return entry.Discard();
    }

    private static bool Matches(CacheEntry entry, string? version, long size, DateTimeOffset? remoteModified)
    {
        if (entry.Size != size)
            return false;
        if (!string.Equals(entry.Version, version, StringComparison.Ordinal))
            return false;
        if (entry.RemoteModified is { } cached && remoteModified is { } current && cached != current)
            return false;
        return true;
    }

    private static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
}
