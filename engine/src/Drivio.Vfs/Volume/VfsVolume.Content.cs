using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Monitoring;
using Drivio.Vfs.Upload;

namespace Drivio.Vfs.Volume;

/// <summary>One ranged download of contiguous blocks of one cached file.</summary>
internal sealed class DownloadRun
{
    public required CacheEntry Entry { get; init; }

    public required int FirstBlock { get; init; }

    public required int LastBlock { get; init; }

    /// <summary>The first block that only read-ahead asked for; blocks from here on may be abandoned.</summary>
    public required int SpeculativeFrom { get; init; }

    /// <summary>The completion of each block this run is responsible for.</summary>
    public Dictionary<int, TaskCompletionSource<bool>> Blocks { get; } = [];

    /// <summary>Set when the reader moved elsewhere; the run stops at the next block boundary past the needed blocks.</summary>
    public volatile bool StopRequested;

    public Task Task { get; set; } = Task.CompletedTask;
}

/// <summary>Content: reads through the block cache, writes into staging, sizes, information.</summary>
internal sealed partial class VfsVolume
{
    private const int TransferChunkBytes = 64 * 1024;

    // ------------------------------------------------------------------ information

    internal NodeInfo GetHandleInfo(VfsFileHandle handle)
    {
        if (handle.IsMarker)
            return BuildMarkerInfo(handle.Node.SyntheticContent ?? []);
        if (handle.NativeExportInfo is { } exported)
            return exported;
        return BuildInfo(handle.Node, handle.Decision.Has(FilePolicyEffects.ReportOffline));
    }

    internal string GetMarkerPath(VfsNode marker) =>
        marker.Parent is { } folder ? VfsPath.Combine(GetPath(folder), marker.Name) : VfsPath.Combine(VfsPath.Root, marker.Name);

    internal async ValueTask<VfsResult<NodeInfo>> GetInfoAsync(VfsFileHandle handle, CancellationToken cancellationToken)
    {
        VfsNode node = handle.Node;
        if (handle.IsMarker)
            return GetHandleInfo(handle);

        bool removed;
        lock (_tree)
            removed = node.Removed && node.Kind != NodeKind.LocalOnly && !ReferenceEquals(node, _root);
        if (removed)
            return VfsStatus.FileDeleted;

        if (!Options.Presentation.InstantFileProperties || node.IsDirectory || node.Kind != NodeKind.Remote)
            return GetHandleInfo(handle);

        FileState state = GetOrCreateState(node);
        long now = _time.GetTimestamp();
        lock (state.Gate)
        {
            if (state.Upload is not null || state.Staged is not null)
                return GetHandleInfo(handle);
            if (state.LastInstantCheck != 0 && _time.GetElapsedTime(state.LastInstantCheck, now) < Options.Presentation.InstantFilePropertiesMinInterval)
                return GetHandleInfo(handle);
            state.LastInstantCheck = now;
        }

        try
        {
            ItemId id = await EnsureIdAsync(node, cancellationToken).ConfigureAwait(false);
            StorageItem? item = await CallAsync((p, ct) => p.TryGetItemAsync(id, ct).AsTask(), StorageContext.Handle, cancellationToken, retries: 0).ConfigureAwait(false);
            if (item is null)
            {
                string path;
                lock (_tree)
                {
                    path = GetPathLocked(node);
                    RemoveSubtreeLocked(node);
                }

                _hub.Changes([VolumeChange.Removed(path, isDirectory: false)]);
                return VfsStatus.FileDeleted;
            }

            ApplyFreshItem(node, item);
            return GetHandleInfo(handle);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A transport failure of the check is not an error: the cached information is answered.
            _logger.LogDebug("The instant property check failed ({Type}); cached information is used.", ex.GetType().Name);
            return GetHandleInfo(handle);
        }
        catch (OperationCanceledException)
        {
            return VfsStatus.Cancelled;
        }
    }

    /// <summary>Applies remote metadata that was fetched for one item, reporting a change when it differs.</summary>
    private void ApplyFreshItem(VfsNode node, StorageItem item)
    {
        string path;
        bool changed;
        lock (_tree)
        {
            if (node.Removed)
                return;
            (bool contentChanged, bool visibleChanged) = ApplyReportedItemLocked(node, item, keepLocalTimes: HasPendingUpload(node), fromListing: false);
            changed = contentChanged || visibleChanged;
            path = GetPathLocked(node);
        }

        if (changed)
            _hub.Changes([VolumeChange.Modified(path)]);
    }

    // ------------------------------------------------------------------ read

    internal async ValueTask<VfsResult<int>> ReadAsync(VfsFileHandle handle, Memory<byte> buffer, long offset, CancellationToken cancellationToken)
    {
        if (handle.IsDirectory)
            return VfsStatus.FileIsADirectory;
        if (offset < 0)
            return VfsStatus.InvalidParameter;
        if (!handle.CanRead && !handle.CanWrite)
            return VfsStatus.AccessDenied;

        VfsNode node = handle.Node;
        string name;
        lock (_tree)
            name = node.Name;
        FilePolicyDecision decision = _policy.Evaluate(handle.Caller, name, false, PolicyOperations.Read);
        if (decision.Has(FilePolicyEffects.DenyAccess) || decision.Has(FilePolicyEffects.DenyContentRead) || handle.Decision.Has(FilePolicyEffects.DenyContentRead))
            return Refused(handle.Caller, GetPath(node), FileOperationKind.Read, decision);
        bool cachedOnly = handle.CachedOnly || decision.Has(FilePolicyEffects.CachedContentOnly) || handle.Decision.Has(FilePolicyEffects.CachedContentOnly);
        bool noReadAhead = decision.Has(FilePolicyEffects.NoReadAhead) || handle.Decision.Has(FilePolicyEffects.NoReadAhead);
        bool suppress = decision.Has(FilePolicyEffects.SuppressActivity) || handle.Decision.Has(FilePolicyEffects.SuppressActivity);

        if (buffer.Length == 0)
            return 0;

        long started = _time.GetTimestamp();
        try
        {
            if (handle.NativeExport is { } exported)
            {
                if (offset >= exported.Length)
                    return VfsStatus.EndOfFile;
                int exportCount = (int)Math.Min(buffer.Length, exported.Length - offset);
                int exportRead = 0;
                while (exportRead < exportCount)
                {
                    int part = await RandomAccess.ReadAsync(exported.Handle, buffer.Slice(exportRead, exportCount - exportRead), offset + exportRead, cancellationToken).ConfigureAwait(false);
                    if (part == 0)
                        break;
                    exportRead += part;
                }
                if (node.File is { } exportState)
                {
                    lock (exportState.Gate)
                        exportState.ReadPosition = offset + exportRead;
                }
                if (!suppress)
                {
                    MarkIo(reading: true);
                    RecordContentActivity(handle, FileOperationKind.Read, offset, exportRead, VfsStatus.Success, started);
                }

                return exportRead;
            }

            if (node.Kind == NodeKind.Synthetic || handle.IsMarker)
                return ReadSynthetic(node, buffer, offset);

            FileState state = GetOrCreateState(node);
            StagedContent? staged;
            lock (state.Gate)
                staged = state.Staged;

            long size;
            lock (_tree)
                size = staged?.Size ?? node.Size;
            if (offset >= size)
                return VfsStatus.EndOfFile;
            int count = (int)Math.Min(buffer.Length, size - offset);

            int read;
            if (staged is not null)
            {
                List<(long Start, long End)> gaps = staged.GetBaseGaps(offset, count);
                if (gaps.Count > 0)
                    await FillBaseAsync(node, state, staged, gaps, cachedOnly, handle, cancellationToken).ConfigureAwait(false);
                read = await staged.ReadLocalAsync(buffer[..count], offset, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                bool stale;
                lock (_tree)
                    stale = node.IdStale && node.Kind == NodeKind.Remote;
                if (stale)
                    await EnsureIdAsync(node, cancellationToken).ConfigureAwait(false);
                CacheEntry entry = AttachEntry(node, state);
                if (!handle.Caller.IsPreviewProcess && entry.PreviewOnly)
                {
                    entry.PreviewOnly = false;
                    entry.MarkDirty();
                }

                long readAhead = noReadAhead ? 0 : PlanReadAhead(handle, offset, count);
                if (!entry.IsRangePresent(offset, count))
                {
                    if (cachedOnly)
                        return VfsStatus.FileNotAvailable;
                    await EnsureRangeAsync(entry, node, offset, count, readAhead, handle, cancellationToken).ConfigureAwait(false);
                }
                else if (readAhead > 0 && !cachedOnly)
                {
                    // Keep the pipeline full for a sequential reader even when this read was a hit.
                    long ahead = offset + count;
                    if (ahead < entry.Size && !entry.IsRangePresent(ahead, Math.Min(readAhead, entry.Size - ahead)))
                        StartReadAhead(entry, node, ahead, readAhead, handle);
                }

                read = await ReadCachedAsync(entry, node, buffer[..count], offset, cachedOnly, handle, cancellationToken).ConfigureAwait(false);
            }

            lock (state.Gate)
                state.ReadPosition = offset + read;
            if (!suppress)
            {
                MarkIo(reading: true);
                RecordContentActivity(handle, FileOperationKind.Read, offset, read, VfsStatus.Success, started);
            }

            return read;
        }
        catch (Exception ex)
        {
            VfsStatus status = OnReadFailure(node, ex);
            if (!suppress)
                RecordContentActivity(handle, FileOperationKind.Read, offset, 0, status, started);
            return status;
        }
    }

    private static VfsResult<int> ReadSynthetic(VfsNode node, Memory<byte> buffer, long offset)
    {
        byte[] content = node.SyntheticContent ?? [];
        if (offset >= content.Length)
            return VfsStatus.EndOfFile;
        int count = (int)Math.Min(buffer.Length, content.Length - offset);
        content.AsSpan((int)offset, count).CopyTo(buffer.Span);
        return count;
    }

    private VfsStatus OnReadFailure(VfsNode node, Exception exception)
    {
        ItemFlags flags;
        string path;
        long size;
        lock (_tree)
        {
            flags = node.Remote?.Flags ?? ItemFlags.None;
            path = GetPathLocked(node);
            size = node.Size;
        }

        VfsStatus status = Fail(exception, StorageContext.Read, flags);
        switch (status)
        {
            case VfsStatus.FileInvalid:
                OnRemoteChangedDuringRead(node, path);
                break;
            case VfsStatus.VirusInfected:
                _hub.Notification(EngineNotification.Create(EngineNotificationKind.ContentBlockedByStorage, _driveId, _time) with { Path = path, Status = status });
                break;
            case VfsStatus.FileDeleted:
                lock (_tree)
                {
                    if (node.Parent is { } parent)
                        parent.ListingStale = true;
                }

                break;
            case VfsStatus.Cancelled:
            case VfsStatus.FileNotAvailable:
            case VfsStatus.DiskFull:
            case VfsStatus.VolumeDismounted:
                break;
            default:
                if (status.IsTransient() || status is VfsStatus.CrcError or VfsStatus.AccessDenied or VfsStatus.QuotaExceeded)
                {
                    _hub.Notification(EngineNotification.Create(EngineNotificationKind.DownloadFailed, _driveId, _time) with
                    {
                        Path = path,
                        Status = status,
                        Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.SizeBytes] = size.ToString(CultureInfo.InvariantCulture) },
                    });
                }

                break;
        }

        return status;
    }

    private void OnRemoteChangedDuringRead(VfsNode node, string path)
    {
        ItemId id;
        lock (_tree)
        {
            id = node.Id;
            if (node.Parent is { } parent)
                parent.ListingStale = true;
        }

        if (!id.IsEmpty)
            _content.Discard(id);
        if (node.File is { } state)
        {
            lock (state.Gate)
                state.Cache = null;
        }

        _hub.Notification(EngineNotification.Create(EngineNotificationKind.RemoteFileChangedDuringRead, _driveId, _time) with { Path = path, Status = VfsStatus.FileInvalid });
        RunBackground(async ct =>
        {
            try
            {
                StorageItem? item = await CallAsync((p, c) => p.TryGetItemAsync(id, c).AsTask(), StorageContext.Handle, ct).ConfigureAwait(false);
                if (item is not null)
                    ApplyFreshItem(node, item);
            }
            catch (Exception ex) when (ex is StorageException or VfsException)
            {
                _logger.LogDebug("Refreshing a changed item failed ({Type}).", ex.GetType().Name);
            }
        });
    }

    /// <summary>Gets the cache entry of the node's current remote version and registers the file state as its user.</summary>
    private CacheEntry AttachEntry(VfsNode node, FileState state)
    {
        ItemId id;
        string? version;
        string? precondition;
        long size;
        DateTimeOffset? modified;
        string path;
        lock (_tree)
        {
            if (node.Id.IsEmpty)
                throw new VfsException(VfsStatus.FileDeleted, "The file does not exist in the storage.");
            id = node.Id;
            version = node.Remote?.EffectiveContentVersion;
            precondition = node.Remote is { ContentVersion: null } remote ? remote.Version : null;
            size = node.Size;
            modified = node.Remote?.ModifiedUtc;
            path = GetPathLocked(node);
        }

        CacheEntry entry = AttachEntry(state, id, version, size, CacheMatchTime(version, modified), path);
        entry.ReadIfVersion = precondition;
        return entry;
    }

    /// <summary>
    /// The modification time cached content is matched with. A storage that keeps times only in item metadata
    /// (<see cref="ProviderCapabilities.ModifiedTimeNotInListings"/>) reports another time in listings than in
    /// look-ups and upload answers; where the item has a version, the version alone identifies the content.
    /// </summary>
    private DateTimeOffset? CacheMatchTime(string? version, DateTimeOffset? modified) =>
        version is not null && ProviderInfo.Can(ProviderCapabilities.ModifiedTimeNotInListings) ? null : modified;

    private CacheEntry AttachEntry(FileState state, ItemId id, string? version, long size, DateTimeOffset? modified, string path)
    {
        lock (state.Gate)
        {
            CacheEntry? current = state.Cache;
            if (current is not null && !current.Discarded && current.Id == id && current.Size == size && string.Equals(current.Version, version, StringComparison.Ordinal))
                return current;

            // Attached in the same step as it is found, so that the hand-over of an uploaded copy never replaces it.
            CacheEntry entry = _content.GetOrCreate(id, version, size, modified, BlockSize, path, attachUnless: current, attach: true);
            entry.RangeSlots ??= new SemaphoreSlim(Math.Max(1, Options.Read.MaxParallelRangesPerFile));
            entry.ResetDownloads();
            if (!ReferenceEquals(current, entry))
            {
                if (current is not null)
                {
                    lock (current.Gate)
                        current.Users = Math.Max(0, current.Users - 1);
                }

                state.Cache = entry;
            }

            return entry;
        }
    }

    /// <summary>Decides how far beyond a read the download may run, and notices seeks.</summary>
    private long PlanReadAhead(VfsFileHandle handle, long offset, int count)
    {
        int max = Options.Read.MaxReadAheadBytes;
        lock (handle.ReadGate)
        {
            bool sequential = handle.SequentialHint
                || (handle.LastReadEnd >= 0 && offset >= handle.LastReadEnd && offset <= handle.LastReadEnd + BlockSize)
                || (handle.LastReadEnd < 0 && offset == 0);
            long readAhead;
            if (handle.RandomAccessHint || max <= 0)
            {
                readAhead = 0;
            }
            else if (sequential)
            {
                readAhead = handle.ReadAhead <= 0 ? BlockSize : Math.Min((long)max, handle.ReadAhead * 2);
            }
            else
            {
                readAhead = 0;
                if (handle.LastReadEnd >= 0)
                    handle.RepositionGeneration++;
            }

            bool repositioned = !sequential && handle.LastReadEnd >= 0;
            handle.ReadAhead = readAhead;
            handle.LastReadEnd = offset + count;
            if (repositioned)
                StopSpeculativeRuns(handle);
            return readAhead;
        }
    }

    private readonly ConditionalWeakTable<VfsFileHandle, List<DownloadRun>> _speculative = new();

    private void StopSpeculativeRuns(VfsFileHandle handle)
    {
        if (!_speculative.TryGetValue(handle, out List<DownloadRun>? runs))
            return;
        lock (runs)
        {
            foreach (DownloadRun run in runs)
                run.StopRequested = true;
            runs.Clear();
        }
    }

    private async ValueTask<int> ReadCachedAsync(CacheEntry entry, VfsNode node, Memory<byte> buffer, long offset,
        bool cachedOnly, VfsFileHandle? handle, CancellationToken cancellationToken)
    {
        try
        {
            return await entry.ReadAsync(buffer, offset, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            // The cache has invalidated the truncated tail. Re-fetch it once under
            // the same version precondition before reading or staging a partial edit.
            if (cachedOnly)
                throw new VfsException(VfsStatus.FileNotAvailable, "The content is not cached.");
            await EnsureRangeAsync(entry, node, offset, buffer.Length, 0, handle, cancellationToken).ConfigureAwait(false);
            return await entry.ReadAsync(buffer, offset, cancellationToken).ConfigureAwait(false);
        }
    }

    private void StartReadAhead(CacheEntry entry, VfsNode node, long offset, long length, VfsFileHandle handle)
    {
        RunBackground(async ct =>
        {
            try
            {
                await EnsureRangeAsync(entry, node, offset, length, 0, handle, ct, speculative: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or VfsException or StorageException or IOException)
            {
                // Read-ahead is best effort; the reader fetches what it needs itself.
            }
        });
    }

    /// <summary>
    /// Makes sure <c>[offset, offset + count)</c> of an entry is present: waits for blocks already being
    /// downloaded, starts ranged downloads for the missing ones (extended by read-ahead) and waits for them.
    /// </summary>
    internal async ValueTask EnsureRangeAsync(
        CacheEntry entry,
        VfsNode node,
        long offset,
        long count,
        long readAhead,
        VfsFileHandle? handle,
        CancellationToken cancellationToken,
        bool speculative = false)
    {
        long end = Math.Min(entry.Size, offset + count);
        if (offset >= end)
            return;
        int blockSize = entry.BlockSize;
        int first = (int)(offset / blockSize);
        int last = (int)((end - 1) / blockSize);
        int aheadBlocks = readAhead <= 0 ? 0 : (int)Math.Min(int.MaxValue, (readAhead + blockSize - 1) / blockSize);
        bool ranged = ProviderInfo.Can(ProviderCapabilities.RangedRead);

        for (int round = 0; round < 1000; round++)
        {
            var waits = new List<Task>();
            var started = new List<DownloadRun>();
            lock (entry.Gate)
            {
                if (entry.Discarded)
                    throw new VfsException(VfsStatus.FileInvalid, "The cached content was dropped because the file changed.");

                var missing = new List<(int Start, int End)>();
                int? runStart = null;
                for (int block = first; block <= last; block++)
                {
                    if (entry.IsPresentLocked(block))
                    {
                        Close(ref runStart, block - 1, missing);
                        continue;
                    }

                    if (entry.Inflight.TryGetValue(block, out TaskCompletionSource<bool>? waiter))
                    {
                        waits.Add(waiter.Task);
                        Close(ref runStart, block - 1, missing);
                        continue;
                    }

                    runStart ??= block;
                }

                Close(ref runStart, last, missing);
                if (missing.Count == 0 && waits.Count == 0)
                    return;

                if (!ranged)
                {
                    if (entry.SequentialRun is { IsCompleted: false } active)
                    {
                        waits.Add(active);
                    }
                    else if (missing.Count > 0)
                    {
                        int runEnd = Math.Min(entry.BlockCount - 1, last + aheadBlocks);
                        DownloadRun run = RegisterRun(entry, 0, runEnd, speculativeFrom: speculative ? 0 : last + 1);
                        started.Add(run);
                    }
                }
                else
                {
                    for (int i = 0; i < missing.Count; i++)
                    {
                        (int start, int stop) = missing[i];
                        int speculativeFrom = speculative ? start : stop + 1;
                        if (stop == last && aheadBlocks > 0)
                        {
                            int limit = Math.Min(entry.BlockCount - 1, last + aheadBlocks);
                            while (stop < limit && !entry.IsPresentLocked(stop + 1) && !entry.Inflight.ContainsKey(stop + 1))
                                stop++;
                        }

                        foreach ((int pieceStart, int pieceEnd) in SplitForParallelism(start, stop))
                            started.Add(RegisterRun(entry, pieceStart, pieceEnd, Math.Max(pieceStart, speculativeFrom)));
                    }
                }
            }

            foreach (DownloadRun run in started)
            {
                foreach ((int block, TaskCompletionSource<bool> completion) in run.Blocks)
                {
                    if (block >= first && block <= last)
                        waits.Add(completion.Task);
                }

                run.Task = ExecuteRunAsync(run, node, handle);
                if (!ranged)
                {
                    lock (entry.Gate)
                        entry.SequentialRun = run.Task;
                }

                if (handle is not null && run.SpeculativeFrom <= run.LastBlock)
                {
                    List<DownloadRun> runs = _speculative.GetOrCreateValue(handle);
                    lock (runs)
                    {
                        runs.RemoveAll(r => r.Task.IsCompleted);
                        runs.Add(run);
                    }
                }
            }

            if (waits.Count > 0)
                await Task.WhenAll(waits).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        throw new VfsException(VfsStatus.UnexpectedIoError, "The download did not make progress.");

        static void Close(ref int? runStart, int stop, List<(int, int)> missing)
        {
            if (runStart is { } start && stop >= start)
                missing.Add((start, stop));
            runStart = null;
        }
    }

    /// <summary>Splits a long run of blocks so that several ranges of one file load in parallel.</summary>
    private List<(int Start, int End)> SplitForParallelism(int start, int end)
    {
        int parallel = Math.Max(1, Options.Read.MaxParallelRangesPerFile);
        int length = end - start + 1;
        const int MinPieceBlocks = 4;
        if (parallel == 1 || length < MinPieceBlocks * 2)
            return [(start, end)];

        int pieces = Math.Min(parallel, length / MinPieceBlocks);
        int size = (length + pieces - 1) / pieces;
        var result = new List<(int, int)>(pieces);
        for (int s = start; s <= end; s += size)
            result.Add((s, Math.Min(end, s + size - 1)));
        return result;
    }

    private static DownloadRun RegisterRun(CacheEntry entry, int first, int last, int speculativeFrom)
    {
        var run = new DownloadRun { Entry = entry, FirstBlock = first, LastBlock = last, SpeculativeFrom = speculativeFrom };
        for (int block = first; block <= last; block++)
        {
            if (entry.IsPresentLocked(block) || entry.Inflight.ContainsKey(block))
                continue;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            entry.Inflight[block] = completion;
            run.Blocks[block] = completion;
        }

        return run;
    }

    /// <summary>Downloads the blocks of one run, retrying transient failures from the block where it broke.</summary>
    private async Task ExecuteRunAsync(DownloadRun run, VfsNode node, VfsFileHandle? handle)
    {
        await Task.Yield();
        CacheEntry entry = run.Entry;
        bool ranged = ProviderInfo.Can(ProviderCapabilities.RangedRead);
        string path;
        string? remoteName;
        ItemFlags itemFlags;
        lock (_tree)
        {
            path = GetPathLocked(node);
            remoteName = node.Name != node.RemoteName ? node.RemoteName : null;
            itemFlags = node.Remote?.Flags ?? ItemFlags.None;
        }

        long totalBytes = 0;
        for (int index = run.FirstBlock; index <= run.LastBlock; index++)
            totalBytes += entry.BlockLength(index);

        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(entry.Downloads.Token, Lifetime);
        TransferTracker.Transfer transfer = _transfers.Start(TransferDirection.Download, path, remoteName, totalBytes, handle?.Caller.ProcessId ?? 0, handle?.Caller.ImageName);
        transfer.Attach(cancellation);
        CancellationToken token = cancellation.Token;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(entry.BlockSize);
        SemaphoreSlim rangeSlots = entry.RangeSlots ?? new SemaphoreSlim(1);
        bool haveRange = false;
        bool haveDrive = false;
        int block = run.FirstBlock;
        bool stopped = false;
        try
        {
            await rangeSlots.WaitAsync(token).ConfigureAwait(false);
            haveRange = true;
            await _downloadSlots.WaitAsync(token).ConfigureAwait(false);
            haveDrive = true;
            transfer.Running();

            long transferred = 0;
            int failures = 0;
            while (block <= run.LastBlock && !stopped)
            {
                try
                {
                    long startOffset = ranged ? (long)block * entry.BlockSize : 0;
                    if (!ranged)
                        block = 0;
                    long endOffset = Math.Min(entry.Size, ((long)run.LastBlock + 1) * entry.BlockSize);
                    long length = endOffset - startOffset;
                    var options = new ReadOptions { IfVersion = entry.ReadIfVersion, Sequential = length > entry.BlockSize };
                    ItemId id = entry.Id;
                    Stream stream = await CallAsync((p, ct) => p.OpenReadAsync(id, startOffset, length, options, ct), StorageContext.Read, token, retries: 0).ConfigureAwait(false);
                    await using (stream.ConfigureAwait(false))
                    {
                        while (block <= run.LastBlock)
                        {
                            if (run.StopRequested && block >= run.SpeculativeFrom)
                            {
                                stopped = true;
                                break;
                            }

                            int blockLength = (int)entry.BlockLength(block);
                            await ReadBlockAsync(stream, buffer.AsMemory(0, blockLength), transfer, transferred, token).ConfigureAwait(false);
                            transferred += blockLength;

                            if (!entry.IsPresent(block))
                            {
                                ReserveCacheSpace(blockLength);
                                await entry.WriteBlockAsync(block, buffer.AsMemory(0, blockLength), token).ConfigureAwait(false);
                            }

                            CompleteBlock(run, block, present: true);
                            block++;
                            failures = 0;
                        }
                    }
                }
                catch (Exception ex) when (IsRetryableDownload(ex) && failures++ < 3 && !token.IsCancellationRequested)
                {
                    VfsStatus status = StatusMapper.Map(ex, StorageContext.Read, itemFlags);
                    transfer.Retrying(status, ex.Message);
                    TimeSpan delay = ex is StorageException storage ? GetRetryDelay(storage, failures) : TimeSpan.FromMilliseconds(250 * failures);
                    await Task.Delay(delay, _time, token).ConfigureAwait(false);
                    transfer.Running();
                }
            }

            if (stopped)
            {
                FinishRun(run, present: false);
                transfer.Cancelled(TransferStopReason.Repositioned);
            }
            else
            {
                transfer.Completed();
            }
        }
        catch (Exception ex)
        {
            VfsStatus status = StatusMapper.Map(ex, StorageContext.Read, itemFlags);
            if (status == VfsStatus.Cancelled)
            {
                TransferStopReason reason = transfer.UserCancelled ? TransferStopReason.UserCancelled
                    : Lifetime.IsCancellationRequested ? TransferStopReason.DriveStopping
                    : entry.Discarded ? TransferStopReason.RemoteChanged
                    : TransferStopReason.HandleClosed;
                FailRun(run, new VfsException(VfsStatus.Cancelled, "The download was cancelled."));
                transfer.Cancelled(reason);
            }
            else
            {
                FailRun(run, new VfsException(status, ex.Message, ex));
                transfer.Failed(status, ex is StorageException storage ? storage.ProviderMessage ?? storage.Message : null);
                if (status == VfsStatus.FileInvalid)
                    _content.Discard(entry);
            }
        }
        finally
        {
            if (haveDrive)
                _downloadSlots.Release();
            if (haveRange)
                rangeSlots.Release();
            ArrayPool<byte>.Shared.Return(buffer);
            FinishRun(run, present: false);
        }
    }

    private static bool IsRetryableDownload(Exception exception) => exception switch
    {
        StorageException storage => storage.RetryHint is StorageRetryHint.Backoff or StorageRetryHint.AfterDelay or StorageRetryHint.Once,
        IOException => true,
        HttpRequestException => true,
        _ => false,
    };

    /// <summary>Reads exactly one block from a download stream, throttled, reporting progress.</summary>
    private async ValueTask ReadBlockAsync(Stream stream, Memory<byte> destination, TransferTracker.Transfer transfer, long transferredBefore, CancellationToken cancellationToken)
    {
        int filled = 0;
        while (filled < destination.Length)
        {
            int chunk = Math.Min(TransferChunkBytes, destination.Length - filled);
            using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(Options.RemoteRequestTimeout);
            int read;
            try
            {
                read = await stream.ReadAsync(destination.Slice(filled, chunk), idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new StorageException(StorageErrorKind.Timeout, "The download stalled.");
            }

            if (read == 0)
                throw new VfsException(VfsStatus.FileInvalid, "The remote file is shorter than expected; it changed while it was read.");
            await _downloadBucket.AcquireAsync(read, cancellationToken).ConfigureAwait(false);
            filled += read;
            transfer.Progress(transferredBefore + filled);
        }
    }

    private static void CompleteBlock(DownloadRun run, int block, bool present)
    {
        lock (run.Entry.Gate)
        {
            if (run.Blocks.Remove(block, out TaskCompletionSource<bool>? completion))
            {
                if (run.Entry.Inflight.TryGetValue(block, out TaskCompletionSource<bool>? registered) && ReferenceEquals(registered, completion))
                    run.Entry.Inflight.Remove(block);
                completion.TrySetResult(present);
            }
        }
    }

    private static void FinishRun(DownloadRun run, bool present)
    {
        lock (run.Entry.Gate)
        {
            foreach ((int block, TaskCompletionSource<bool> completion) in run.Blocks)
            {
                if (run.Entry.Inflight.TryGetValue(block, out TaskCompletionSource<bool>? registered) && ReferenceEquals(registered, completion))
                    run.Entry.Inflight.Remove(block);
                completion.TrySetResult(present);
            }

            run.Blocks.Clear();
        }
    }

    private static void FailRun(DownloadRun run, Exception exception)
    {
        lock (run.Entry.Gate)
        {
            foreach ((int block, TaskCompletionSource<bool> completion) in run.Blocks)
            {
                if (run.Entry.Inflight.TryGetValue(block, out TaskCompletionSource<bool>? registered) && ReferenceEquals(registered, completion))
                    run.Entry.Inflight.Remove(block);
                CacheEntry.FailBlock(completion, exception);
            }

            run.Blocks.Clear();
        }
    }

    /// <summary>Cancels the downloads of a file (resize, delete, last close).</summary>
    private void CancelDownloads(FileState state, TransferStopReason reason)
    {
        CacheEntry? entry;
        lock (state.Gate)
            entry = state.Cache;
        if (entry is null)
            return;
        try
        {
            entry.Downloads.Cancel();
        }
        catch (AggregateException ex)
        {
            _logger.LogDebug(ex, "Callbacks of cancelled downloads failed ({Reason}).", reason);
        }

        entry.ResetDownloads();
    }

    // ------------------------------------------------------------------ base content of staged files

    /// <summary>Copies base content for gaps of a staged file from the remote version the changes are based on.</summary>
    private async ValueTask FillBaseAsync(VfsNode node, FileState state, StagedContent staged, List<(long Start, long End)> gaps, bool cachedOnly, VfsFileHandle? handle, CancellationToken cancellationToken)
    {
        UploadRecord? record;
        lock (state.Gate)
            record = state.Upload;

        ItemId id;
        string? version;
        string? precondition;
        long size;
        DateTimeOffset? modified;
        string path;
        lock (_tree)
            path = GetPathLocked(node);
        if (record is not null)
        {
            lock (record.Gate)
            {
                id = record.Data.RemoteItemId is { Length: > 0 } remote ? new ItemId(remote) : default;
                version = record.Data.BaseContentVersion ?? record.Data.BaseVersion;
                precondition = record.Data.BaseContentVersion is null || record.Data.BaseContentVersion == record.Data.BaseVersion ? record.Data.BaseVersion : null;
                size = record.Data.RemoteSize ?? 0;
                modified = record.Data.RemoteModifiedTime;
            }
        }
        else
        {
            lock (_tree)
            {
                id = node.Id;
                version = node.Remote?.EffectiveContentVersion;
                precondition = node.Remote is { ContentVersion: null } remote ? remote.Version : null;
                size = node.Remote?.Size ?? node.Size;
                modified = node.Remote?.ModifiedUtc;
            }
        }

        if (id.IsEmpty)
            throw new VfsException(VfsStatus.FileCorrupt, "The staged file has gaps but no remote base.");

        CacheEntry entry = AttachEntry(state, id, version, size, CacheMatchTime(version, modified), path);
        entry.ReadIfVersion = precondition;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(entry.BlockSize);
        try
        {
            foreach ((long start, long end) in gaps)
            {
                long limit = Math.Min(end, entry.Size);
                for (long position = start; position < limit; position += entry.BlockSize)
                {
                    int chunk = (int)Math.Min(entry.BlockSize, limit - position);
                    if (!entry.IsRangePresent(position, chunk))
                    {
                        if (cachedOnly)
                            throw new VfsException(VfsStatus.FileNotAvailable, "The content is not cached.");
                        await EnsureRangeAsync(entry, node, position, chunk, 0, handle, cancellationToken).ConfigureAwait(false);
                    }

                    int read = await ReadCachedAsync(entry, node, buffer.AsMemory(0, chunk), position, cachedOnly, handle, cancellationToken).ConfigureAwait(false);
                    await staged.FillAsync(buffer.AsMemory(0, read), position, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ------------------------------------------------------------------ write

    /// <summary>
    /// The first change of an existing file copies the parts of the remote version it is based on into
    /// staging, while that version is current: a storage takes whole files, and a local version must never be
    /// assembled from two remote versions (the remote file may change before the upload). Later changes find
    /// nothing left to copy.
    /// </summary>
    private async ValueTask MaterializeBaseAsync(VfsNode node, FileState state, StagedContent staged, VfsFileHandle handle, CancellationToken cancellationToken)
    {
        List<(long Start, long End)> gaps = staged.GetBaseGaps(0, staged.Size);
        if (gaps.Count == 0)
            return;
        await FillBaseAsync(node, state, staged, gaps, cachedOnly: false, handle, cancellationToken).ConfigureAwait(false);

        // The journal learns at once that the staged file is complete, so that a crash never re-fills it with base content.
        staged.Flush();
        SaveRecord(state);
    }

    internal async ValueTask<VfsResult<WriteResult>> WriteAsync(VfsFileHandle handle, ReadOnlyMemory<byte> data, long offset, WriteMode mode, CancellationToken cancellationToken)
    {
        if (IsReadOnly)
            return VfsStatus.MediaWriteProtected;
        if (handle.IsDirectory)
            return VfsStatus.FileIsADirectory;
        if (offset < 0 && mode != WriteMode.Append)
            return VfsStatus.InvalidParameter;
        if (!handle.CanWrite && mode != WriteMode.Constrained)
            return VfsStatus.AccessDenied;

        VfsNode node = handle.Node;
        VfsStatus check = CheckWritable(handle, PolicyOperations.Write);
        if (check != VfsStatus.Success)
            return check;

        if (data.Length == 0)
            return new WriteResult(0, GetHandleInfo(handle));

        long started = _time.GetTimestamp();
        try
        {
            if (!await _policy.CheckAccessAsync(handle.Caller, ProcessAccessKind.Write, null, cancellationToken).ConfigureAwait(false))
                return VfsStatus.AccessDenied;

            FileState state = GetOrCreateState(node);
            StagedContent staged = EnsureStaged(node, state, handle.Caller, truncate: false, PendingUploadCauses.Written);
            await MaterializeBaseAsync(node, state, staged, handle, cancellationToken).ConfigureAwait(false);

            (long position, int count) = await staged.WriteAsync(data, offset, mode, handle.WriteThrough,
                (size, end, length) =>
                {
                    VfsStatus sizeCheck = CheckNewSize(node, size, end);
                    if (sizeCheck != VfsStatus.Success)
                        throw new VfsException(sizeCheck, "The volume cannot accept the new file size.");
                    ReserveCacheSpace(Math.Max(0, end - size) + Math.Min(length, BlockSize));
                },
                cancellationToken).ConfigureAwait(false);
            if (count == 0)
                return new WriteResult(0, GetHandleInfo(handle));
            long newEnd = position + count;
            handle.Modified = true;

            DateTimeOffset now = _time.GetUtcNow();
            lock (_tree)
            {
                node.LastWriteTime = now;
                node.ChangeTime = now;
                node.Attributes |= NodeAttributes.Archive;
                node.Size = staged.Size;
            }

            lock (state.Gate)
                state.WritePosition = newEnd;
            TouchUpload(state, PendingUploadCauses.Written);
            if (handle.WriteThrough && !SaveRecord(state))
                return VfsStatus.IoDeviceError;

            if (!handle.Decision.Has(FilePolicyEffects.SuppressActivity))
            {
                MarkIo(reading: false);
                RecordContentActivity(handle, FileOperationKind.Write, position, count, VfsStatus.Success, started);
            }

            return new WriteResult(count, BuildInfo(node, handle.Decision.Has(FilePolicyEffects.ReportOffline)));
        }
        catch (Exception ex)
        {
            VfsStatus status = ex is VfsException or StorageException or OperationCanceledException
                ? Fail(ex, StorageContext.Read)
                : StatusMapper.MapLocal(ex);
            if (status == VfsStatus.FileInvalid)
                OnRemoteChangedDuringRead(node, GetPath(node));
            return status;
        }
    }

    /// <summary>The common refusals of a change through a handle.</summary>
    private VfsStatus CheckWritable(VfsFileHandle handle, PolicyOperations operation)
    {
        VfsNode node = handle.Node;
        if (node.Kind == NodeKind.Synthetic || handle.IsMarker)
            return VfsStatus.AccessDenied;
        string name;
        lock (_tree)
        {
            if (node.DeletePending)
                return VfsStatus.DeletePending;
            if (node.Removed && node.Kind != NodeKind.LocalOnly)
                return VfsStatus.FileDeleted;
            if ((node.Flags & NodeFlags.RemoteReadOnly) != 0)
                return VfsStatus.AccessDenied;
            name = node.Name;
        }

        FilePolicyDecision decision = _policy.Evaluate(handle.Caller, name, node.IsDirectory, operation);
        if (decision.Has(FilePolicyEffects.DenyAccess) || decision.Has(FilePolicyEffects.DenyWrite) || handle.Decision.Has(FilePolicyEffects.DenyWrite))
            return VfsStatus.AccessDenied;
        return VfsStatus.Success;
    }

    /// <summary>Refuses sizes the storage cannot take.</summary>
    private VfsStatus CheckNewSize(VfsNode node, long currentSize, long newSize)
    {
        if (node.Kind == NodeKind.LocalOnly || newSize <= currentSize)
            return VfsStatus.Success;
        if (ProviderInfo.Limits.MaxFileSize is { } max && newSize > max)
        {
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.FileTooLargeForStorage, _driveId, _time) with
            {
                Path = GetPath(node),
                Status = VfsStatus.FileTooLarge,
                Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.LimitBytes] = max.ToString(CultureInfo.InvariantCulture) },
            });
            return VfsStatus.FileTooLarge;
        }

        VolumeSpace space = GetSpace();
        if (space.FreeBytes is { } free && space.TotalBytes is not null && newSize - currentSize > free)
            return VfsStatus.DiskQuotaExceeded;
        return VfsStatus.Success;
    }

    internal async ValueTask<VfsResult<NodeInfo>> OverwriteAsync(VfsFileHandle handle, NodeAttributes attributes, bool replaceAttributes, long allocationSize, CancellationToken cancellationToken)
    {
        if (IsReadOnly)
            return VfsStatus.MediaWriteProtected;
        if (handle.IsDirectory)
            return VfsStatus.FileIsADirectory;
        VfsStatus check = CheckWritable(handle, PolicyOperations.Write);
        if (check != VfsStatus.Success)
            return check;

        try
        {
            if (!await _policy.CheckAccessAsync(handle.Caller, ProcessAccessKind.Write, null, cancellationToken).ConfigureAwait(false))
                return VfsStatus.AccessDenied;
            VfsStatus status = OverwriteNode(handle.Node, attributes, replaceAttributes, allocationSize, handle.Caller);
            if (status != VfsStatus.Success)
                return status;
            handle.Modified = true;
            return GetHandleInfo(handle);
        }
        catch (Exception ex)
        {
            return ex is VfsException or OperationCanceledException ? Fail(ex, StorageContext.Change) : StatusMapper.MapLocal(ex);
        }
    }

    internal async ValueTask<VfsResult<NodeInfo>> SetLengthAsync(VfsFileHandle handle, long length, bool allocationOnly, CancellationToken cancellationToken)
    {
        if (IsReadOnly)
            return VfsStatus.MediaWriteProtected;
        if (handle.IsDirectory)
            return VfsStatus.FileIsADirectory;
        if (length < 0)
            return VfsStatus.InvalidParameter;
        VfsStatus check = CheckWritable(handle, PolicyOperations.Write);
        if (check != VfsStatus.Success)
            return check;

        VfsNode node = handle.Node;
        try
        {
            FileState state = GetOrCreateState(node);
            long current;
            StagedContent? existing;
            lock (state.Gate)
                existing = state.Staged;
            lock (_tree)
                current = existing?.Size ?? node.Size;

            if (allocationOnly && length >= current)
            {
                // A reservation beyond the length is a hint; only an impossible one is refused.
                if (ProviderInfo.Limits.MaxFileSize is { } max && length > max && node.Kind != NodeKind.LocalOnly)
                    return VfsStatus.FileTooLarge;
                if (_disk.FreeBytes is { } free && free - (length - current) < _disk.MinFreeBytes)
                    return VfsStatus.DiskFull;
                return GetHandleInfo(handle);
            }

            if (length == current)
                return GetHandleInfo(handle);

            VfsStatus sizeCheck = CheckNewSize(node, current, length);
            if (sizeCheck != VfsStatus.Success)
                return sizeCheck;
            if (!await _policy.CheckAccessAsync(handle.Caller, ProcessAccessKind.Write, null, cancellationToken).ConfigureAwait(false))
                return VfsStatus.AccessDenied;

            StagedContent staged = EnsureStaged(node, state, handle.Caller, truncate: false, PendingUploadCauses.Resized);
            await MaterializeBaseAsync(node, state, staged, handle, cancellationToken).ConfigureAwait(false);
            staged.SetLength(length);
            CancelDownloads(state, TransferStopReason.Resized);
            handle.Modified = true;

            DateTimeOffset now = _time.GetUtcNow();
            lock (_tree)
            {
                node.Size = length;
                node.LastWriteTime = now;
                node.ChangeTime = now;
                node.Attributes |= NodeAttributes.Archive;
            }

            TouchUpload(state, PendingUploadCauses.Resized);
            return GetHandleInfo(handle);
        }
        catch (Exception ex)
        {
            return ex is VfsException or OperationCanceledException ? Fail(ex, StorageContext.Change) : StatusMapper.MapLocal(ex);
        }
    }
}
