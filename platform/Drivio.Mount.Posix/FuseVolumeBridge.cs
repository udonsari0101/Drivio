using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Drivio.Core.FileSystem;
using static Drivio.Platform.Posix.FuseNative;

namespace Drivio.Platform.Posix;

internal sealed class FuseVolumeBridge(IVirtualVolume volume, MountOptions options)
{
    private sealed class Handle(IVirtualFile file, bool append)
    {
        internal IVirtualFile File { get; } = file;
        internal bool Append { get; } = append;
        internal volatile bool DescriptorFlushed;
        internal int Releasing;
        internal List<string> DirectoryNames { get; } = [];
    }

    private readonly ConcurrentDictionary<ulong, Handle> _handles = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _nextHandle;
    private int _inFlight;
    private long _requests;
    private long _timedOut;
    private long _exceptions;

    internal Task Ready => _ready.Task;

    internal MountStatistics Statistics => new()
    {
        OpenDescriptors = _handles.Count,
        RequestsInFlight = Volatile.Read(ref _inFlight),
        TotalRequests = Interlocked.Read(ref _requests),
        TimedOutRequests = Interlocked.Read(ref _timedOut),
        TranslatedExceptions = Interlocked.Read(ref _exceptions),
    };

    internal unsafe nint Open(string path, nint context, out int error) =>
        FuseNative.Open(path, options.IsEffectivelyReadOnly(volume.Facts) ? 1 : 0,
            OperatingSystem.IsMacOS() ? GetMacOptions() : null, &DispatchNative, context, out error);

    private string GetMacOptions()
    {
        const string fileName = "drivio-drive.icns";
        string label = options.GetEffectiveLabel(volume.Facts);
        if (string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl))
            label = "Drivio";

        string basePath = AppContext.BaseDirectory;
        string? icon = new[]
        {
            Path.Combine(basePath, fileName),
            Path.GetFullPath(Path.Combine(basePath, "..", "Resources", fileName)),
            Path.GetFullPath(Path.Combine(basePath, "..", fileName)),
        }.FirstOrDefault(File.Exists);
        string nameOption = $"volname={EscapeOptionValue(label)}";
        return icon is null ? nameOption : $"{nameOption},volicon={EscapeOptionValue(icon)}";
    }

    private static string EscapeOptionValue(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int DispatchNative(nint context, Request* request)
    {
        try
        {
            return ((FuseVolumeBridge)GCHandle.FromIntPtr(context).Target!).Dispatch(*request);
        }
        catch (OutOfMemoryException)
        {
            return -(int)Error.Resource;
        }
        catch
        {
            // Managed exceptions must never unwind through libfuse.
            return -(int)Error.Io;
        }
    }

    private unsafe int Dispatch(Request request)
    {
        if (request.Operation == Operation.Initialize)
        {
            _ready.TrySetResult();
            return 0;
        }

        Interlocked.Increment(ref _requests);
        Interlocked.Increment(ref _inFlight);
        using var budget = new CancellationTokenSource();
        try
        {
            switch (request.Operation)
            {
                case Operation.Lookup:
                    return Lookup(request, budget);
                case Operation.Open:
                case Operation.Create:
                    return OpenItem(request, budget);
                case Operation.Read:
                case Operation.Write:
                    return Transfer(request, budget);
                case Operation.Flush:
                    return ForHandle(request, handle =>
                    {
                        if (request.Flags.HasFlag(OpenFlags.Sync))
                            return Translate(Wait(handle.File.SyncAsync(budget.Token), budget).Status);
                        var result = Wait(handle.File.FlushClosingDescriptorAsync(budget.Token), budget);
                        handle.DescriptorFlushed = result.IsSuccess;
                        return Translate(result.Status);
                    });
                case Operation.Release:
                    return Release(request.Handle, budget);
                case Operation.List:
                    return ForHandle(request, handle => ListDirectory(request, handle, budget));
                case Operation.Mkdir:
                    return ModifyPath(request, FileAccessRights.ReadAttributes, CreateDisposition.Create, CreateOptions.DirectoryFile, budget,
                        _ => 0);
                case Operation.Remove:
                    return Remove(request, budget);
                case Operation.Rename:
                    return Rename(request, budget);
                case Operation.Truncate:
                    return WithMetadataHandle(request, FileAccessRights.WriteData, budget,
                        file => Translate(Wait(file.SetLengthAsync(request.Length, budget.Token), budget).Status));
                case Operation.SetTimes:
                    if (!TryReadTimes(*(Times*)request.Data, out BasicInfo info))
                        return -(int)Error.Invalid;
                    return WithMetadataHandle(request, FileAccessRights.WriteAttributes, budget,
                        file => Translate(Wait(file.SetBasicInfoAsync(info, budget.Token), budget).Status));
                case Operation.SetMode:
                    var mode = new BasicInfo { PosixMode = checked((int)request.Length) };
                    return WithMetadataHandle(request, FileAccessRights.WriteAttributes, budget,
                        file => Translate(Wait(file.SetBasicInfoAsync(mode, budget.Token), budget).Status));
                case Operation.Space:
                    VolumeFacts facts = volume.Facts;
                    ReportedVolumeSpace space = volume.GetReportedSpace(options.CapacityOverrideBytes, facts.AllocationUnitSize);
                    *(Space*)request.Data = new Space
                    {
                        Total = space.TotalBytes,
                        Free = space.FreeBytes,
                        AllocationUnit = facts.AllocationUnitSize,
                        NameLimit = facts.MaxComponentLength,
                    };
                    return 0;
                default:
                    return -(int)Error.NotSupported;
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            Interlocked.Increment(ref _timedOut);
            return -(int)Error.Timeout;
        }
        catch (ArgumentException)
        {
            return -(int)Error.Invalid;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _exceptions);
            return -(int)Error.Io;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private unsafe int Lookup(Request request, CancellationTokenSource budget)
    {
        NodeInfo info;
        if (request.Handle != 0)
        {
            if (!_handles.TryGetValue(request.Handle, out Handle? handle))
                return -(int)Error.BadHandle;
            VfsResult<NodeInfo> value = Wait(handle.File.GetInfoAsync(budget.Token), budget);
            if (!value.IsSuccess)
                return Translate(value.Status);
            info = value.Value!;
        }
        else
        {
            VfsResult<DirectoryEntry> value = Wait(volume.LookupAsync(SeamPath(request.Path), Caller(request), budget.Token), budget);
            if (!value.IsSuccess)
            {
                // A POSIX lookup can probe a name the mounted storage cannot create, such as Git's HEAD:path.
                return value.Status == VfsStatus.ObjectNameInvalid ? -(int)Error.NotFound : Translate(value.Status);
            }
            info = value.Value.Info;
        }
        *(Attributes*)request.Data = new Attributes
        {
            Size = info.Size,
            Allocation = info.AllocationSize,
            AccessSeconds = info.LastAccessTime.ToUnixTimeSeconds(),
            WriteSeconds = info.LastWriteTime.ToUnixTimeSeconds(),
            ChangeSeconds = info.ChangeTime.ToUnixTimeSeconds(),
            Inode = info.IndexNumber,
            Directory = info.IsDirectory ? 1 : 0,
            Mode = info.PosixMode ?? (info.IsDirectory ? options.PosixDirectoryMode : options.PosixFileMode),
            ReadOnly = options.IsEffectivelyReadOnly(volume.Facts) || (info.Attributes & NodeAttributes.ReadOnly) != 0 ? 1 : 0,
        };
        return 0;
    }

    private unsafe int OpenItem(Request request, CancellationTokenSource budget)
    {
        OpenFlags flags = request.Flags;
        bool directory = flags.HasFlag(OpenFlags.Directory);
        FileAccessRights access = FileAccessRights.ReadAttributes;
        if (flags.HasFlag(OpenFlags.Read))
            access |= FileAccessRights.ReadData;
        if (flags.HasFlag(OpenFlags.Write))
            access |= FileAccessRights.WriteData | FileAccessRights.AppendData;

        CreateDisposition disposition = request.Operation == Operation.Create
            ? flags.HasFlag(OpenFlags.Exclusive) ? CreateDisposition.Create : CreateDisposition.OpenIf
            : CreateDisposition.Open;
        CreateOptions createOptions = directory ? CreateOptions.DirectoryFile : CreateOptions.NonDirectoryFile;
        if (flags.HasFlag(OpenFlags.Sync))
            createOptions |= CreateOptions.WriteThrough;

        VfsResult<OpenResult> result = Wait(volume.OpenAsync(SeamPath(request.Path),
            NewOpenRequest(request, access, disposition, createOptions), budget.Token), budget);
        if (!result.IsSuccess)
            return Translate(result.Status);

        IVirtualFile file = result.Value!.File;
        bool kept = false;
        try
        {
            if (flags.HasFlag(OpenFlags.Truncate) && !directory)
            {
                VfsStatus status = Wait(file.SetLengthAsync(0, budget.Token), budget).Status;
                if (status != VfsStatus.Success)
                    return Translate(status);
            }

            ulong identifier = (ulong)Interlocked.Increment(ref _nextHandle);
            if (identifier == 0 || !_handles.TryAdd(identifier, new Handle(file, flags.HasFlag(OpenFlags.Append))))
                return -(int)Error.Resource;
            *(ulong*)request.Data = identifier;
            kept = true;
            return 0;
        }
        finally
        {
            if (!kept)
                Close(file, CleanupIntent.None, budget);
        }
    }

    private unsafe int Transfer(Request request, CancellationTokenSource budget)
    {
        if (!_handles.TryGetValue(request.Handle, out Handle? handle))
            return -(int)Error.BadHandle;
        handle.DescriptorFlushed = false;
        if (request.Length is < 0 or > int.MaxValue || request.Offset < 0 || (request.Length != 0 && request.Data == 0))
            return -(int)Error.Invalid;
        using var buffer = new BorrowedBuffer((byte*)request.Data, (int)request.Length);
        if (request.Operation == Operation.Read)
        {
            VfsResult<int> result = Wait(handle.File.ReadAsync(buffer.Memory, request.Offset, budget.Token), budget);
            return result.IsSuccess ? result.Value : result.Status == VfsStatus.EndOfFile ? 0 : Translate(result.Status);
        }
        VfsResult<WriteResult> written = Wait(handle.File.WriteAsync(buffer.Memory, request.Offset,
            handle.Append ? WriteMode.Append : WriteMode.Normal, budget.Token), budget);
        return written.IsSuccess ? written.Value.BytesWritten : Translate(written.Status);
    }

    private int Remove(Request request, CancellationTokenSource budget)
    {
        string path = SeamPath(request.Path);
        if (WaitForClosingHandles(path))
            return -(int)Error.Busy;
        CreateOptions kind = request.Flags.HasFlag(OpenFlags.Directory) ? CreateOptions.DirectoryFile : CreateOptions.NonDirectoryFile;
        return ModifyPath(request, FileAccessRights.ReadAttributes | FileAccessRights.Delete, CreateDisposition.Open, kind, budget,
            file =>
            {
                VfsResult allowed = Wait(file.CanDeleteAsync(budget.Token), budget);
                VfsResult finished = Wait(file.CleanupAsync(allowed.IsSuccess ? CleanupIntent.Delete : CleanupIntent.None, budget.Token), budget);
                return Translate(allowed.IsSuccess ? finished.Status : allowed.Status);
            }, alreadyCleaned: true);
    }

    private int Rename(Request request, CancellationTokenSource budget)
    {
        string source = SeamPath(request.Path);
        string target = SeamPath(request.Target);
        bool noReplace = (int)request.Flags != 0;
        if (!noReplace && !PathsEqual(target, source) && WaitForClosingHandles(target))
            return -(int)Error.Busy;
        // A just-closed source may still be handing its staged data to the cache.
        // Let that finish before the move rekeys the cache. Renaming a live source
        // remains valid and must not require the writer to close it.
        if (WaitForClosingHandles(source, allowLive: true))
            return -(int)Error.Busy;
        return ModifyPath(request, FileAccessRights.ReadAttributes | FileAccessRights.Delete,
            CreateDisposition.Open, CreateOptions.None, budget,
            file => Translate(Wait(file.RenameAsync(target, !noReplace, budget.Token), budget).Status));
    }

    private int Release(ulong key, CancellationTokenSource budget)
    {
        if (!_handles.TryGetValue(key, out Handle? handle) || Interlocked.Exchange(ref handle.Releasing, 1) != 0)
            return 0;
        try { return Close(handle.File, CleanupIntent.None, budget); }
        finally
        {
            lock (handle)
            {
                _handles.TryRemove(key, out _);
                Monitor.PulseAll(handle);
            }
        }
    }

    // Returns true when a handle still blocks this operation.
    private bool WaitForClosingHandles(string path, bool allowLive = false)
    {
        // close(2) can return after FLUSH but before the kernel delivers RELEASE.
        // A duplicate descriptor may still be live. Only RELEASE proves it is safe
        // to remove or replace the file, never FLUSH or an elapsed timeout.
        long until = Environment.TickCount64 + 750;
        foreach ((ulong key, Handle handle) in _handles)
        {
            if (!PathsEqual(handle.File.Path, path))
                continue;
            lock (handle)
            {
                while (_handles.ContainsKey(key))
                {
                    if (!handle.DescriptorFlushed && Volatile.Read(ref handle.Releasing) == 0)
                    {
                        if (allowLive)
                            break;
                        return true;
                    }
                    long left = until - Environment.TickCount64;
                    if (left <= 0)
                    {
                        if (allowLive && Volatile.Read(ref handle.Releasing) == 0)
                            break;
                        return true;
                    }
                    Monitor.Wait(handle, (int)left);
                }
            }
        }
        return false;
    }

    private bool PathsEqual(string left, string right) =>
        string.Equals(left, right, volume.Facts.CaseSensitiveSearch ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private int WithMetadataHandle(Request request, FileAccessRights access, CancellationTokenSource budget, Func<IVirtualFile, int> change) =>
        request.Handle != 0 ? ForHandle(request, handle => change(handle.File))
            : ModifyPath(request, access | FileAccessRights.ReadAttributes, CreateDisposition.Open, CreateOptions.None, budget, change);

    private int ModifyPath(Request request, FileAccessRights access, CreateDisposition disposition, CreateOptions createOptions,
        CancellationTokenSource budget, Func<IVirtualFile, int> change, bool alreadyCleaned = false)
    {
        VfsResult<OpenResult> result = Wait(volume.OpenAsync(SeamPath(request.Path),
            NewOpenRequest(request, access, disposition, createOptions), budget.Token), budget);
        if (!result.IsSuccess)
            return Translate(result.Status);
        IVirtualFile file = result.Value!.File;
        try { return change(file); }
        finally
        {
            if (alreadyCleaned)
                file.DisposeAsync().AsTask().GetAwaiter().GetResult();
            else
                Close(file, CleanupIntent.None, budget);
        }
    }

    private int Close(IVirtualFile file, CleanupIntent intent, CancellationTokenSource budget)
    {
        try { return Translate(Wait(file.CleanupAsync(intent, budget.Token), budget).Status); }
        finally { file.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    internal async Task CloseOutstandingAsync()
    {
        foreach ((ulong key, Handle handle) in _handles)
        {
            if (_handles.TryRemove(key, out _))
            {
                try
                {
                    using var cancellation = new CancellationTokenSource(options.Timeouts.SynchronousOperation);
                    await handle.File.CleanupAsync(CleanupIntent.None, cancellation.Token).ConfigureAwait(false);
                }
                catch { Interlocked.Increment(ref _exceptions); }
                finally { await handle.File.DisposeAsync().ConfigureAwait(false); }
            }
        }
    }

    private int ListDirectory(Request request, Handle handle, CancellationTokenSource budget)
    {
        if (!handle.File.IsDirectory)
            return -(int)Error.NotDirectory;
        lock (handle.DirectoryNames)
        {
            long offset = request.Offset;
            List<string> names = handle.DirectoryNames;
            if (offset < 0 || offset > names.Count + 2L)
                return -(int)Error.Invalid;
            if (offset == 0)
            {
                names.Clear();
                if (!Fill(request.Data, ".", ++offset))
                    return 0;
            }
            if (offset == 1 && !Fill(request.Data, "..", ++offset))
                return 0;

            int index = (int)offset - 2;
            while (true)
            {
                VfsResult<DirectoryPage> result = Wait(handle.File.ReadDirectoryAsync(new DirectoryQuery
                {
                    Marker = index == 0 ? null : names[index - 1],
                    MaxEntries = 128,
                }, budget.Token), budget);
                if (!result.IsSuccess)
                    return result.Status == VfsStatus.NoMoreFiles ? 0 : Translate(result.Status);
                DirectoryPage page = result.Value!;
                foreach (DirectoryEntry entry in page.Entries)
                {
                    if (!Fill(request.Data, entry.Name, index + 3L))
                        return 0;
                    if (index == names.Count)
                        names.Add(entry.Name);
                    else if (names[index] != entry.Name)
                    {
                        names.RemoveRange(index, names.Count - index);
                        names.Add(entry.Name);
                    }
                    index++;
                }
                if (page.EndOfDirectory || page.Entries.Count == 0)
                    return 0;
            }
        }
    }

    private static unsafe bool Fill(nint sink, string name, long offset)
    {
        int length = Encoding.UTF8.GetByteCount(name);
        Span<byte> bytes = length <= 512 ? stackalloc byte[length + 1] : new byte[length + 1];
        Encoding.UTF8.GetBytes(name, bytes);
        bytes[length] = 0;
        fixed (byte* pointer = bytes)
            return FillDirectory(sink, pointer, offset) == 0;
    }

    private int ForHandle(Request request, Func<Handle, int> action) =>
        _handles.TryGetValue(request.Handle, out Handle? handle) ? action(handle) : -(int)Error.BadHandle;

    private static OpenRequest NewOpenRequest(Request request, FileAccessRights access, CreateDisposition disposition, CreateOptions creation) =>
        new()
        {
            Caller = Caller(request),
            Disposition = disposition,
            GrantedAccess = access,
            ShareAccess = FileShareMode.Read | FileShareMode.Write | FileShareMode.Delete,
            Options = creation,
        };

    private static OperationContext Caller(Request request) => OperationContext.FromProcess(request.Process);

    private static string SeamPath(nint pointer)
    {
        string path = Marshal.PtrToStringUTF8(pointer) ?? throw new ArgumentNullException(nameof(pointer));
        if (path.Length == 0 || path[0] != '/' || path.Contains('\\'))
            throw new ArgumentException("The requested path cannot be represented.");
        return path.Replace('/', VfsPath.Separator);
    }

    private static bool TryReadTimes(Times times, out BasicInfo info)
    {
        if (!TryReadTime(times.AccessSeconds, times.AccessNanoseconds, out DateTimeOffset? access)
            || !TryReadTime(times.WriteSeconds, times.WriteNanoseconds, out DateTimeOffset? write))
        {
            info = new BasicInfo();
            return false;
        }
        info = new BasicInfo { LastAccessTime = access, LastWriteTime = write };
        return true;
    }

    private static bool TryReadTime(long seconds, long nanoseconds, out DateTimeOffset? date)
    {
        date = null;
        if (nanoseconds == -2)
            return true;
        if (nanoseconds == -1)
        {
            date = DateTimeOffset.UtcNow;
            return true;
        }
        if (nanoseconds is < 0 or >= 1_000_000_000)
            return false;
        date = DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanoseconds / 100);
        return true;
    }

    private T Wait<T>(ValueTask<T> operation, CancellationTokenSource budget)
    {
        if (operation.IsCompletedSuccessfully)
            return operation.Result;
        budget.CancelAfter(options.Timeouts.SynchronousOperation);
        return operation.AsTask().GetAwaiter().GetResult();
    }

    internal static int Translate(VfsStatus status)
    {
        if (status == VfsStatus.Success)
            return 0;
        return -(int)(status switch
        {
            VfsStatus.ObjectNameNotFound or VfsStatus.ObjectPathNotFound or VfsStatus.NoSuchFile or VfsStatus.FileDeleted or VfsStatus.DeletePending => Error.NotFound,
            VfsStatus.ObjectNameCollision => Error.Exists,
            VfsStatus.InvalidParameter or VfsStatus.ObjectNameInvalid or VfsStatus.ObjectPathInvalid => Error.Invalid,
            VfsStatus.NameTooLong => Error.NameTooLong,
            VfsStatus.NotADirectory => Error.NotDirectory,
            VfsStatus.FileIsADirectory => Error.IsDirectory,
            VfsStatus.AccessDenied or VfsStatus.NetworkAccessDenied or VfsStatus.CannotDelete or VfsStatus.LogonFailure => Error.Denied,
            VfsStatus.SharingViolation or VfsStatus.DeviceBusy or VfsStatus.FileLockConflict or VfsStatus.LockNotGranted => Error.Busy,
            VfsStatus.DirectoryNotEmpty => Error.NotEmpty,
            VfsStatus.MediaWriteProtected => Error.ReadOnly,
            VfsStatus.DiskFull => Error.Full,
            VfsStatus.QuotaExceeded or VfsStatus.DiskQuotaExceeded => Error.Quota,
            VfsStatus.FileTooLarge => Error.TooLarge,
            VfsStatus.InvalidHandle or VfsStatus.FileClosed => Error.BadHandle,
            VfsStatus.NotSupported or VfsStatus.NotImplemented or VfsStatus.InvalidDeviceRequest => Error.NotSupported,
            VfsStatus.Cancelled or VfsStatus.RequestAborted => Error.Cancelled,
            VfsStatus.IoTimeout => Error.Timeout,
            VfsStatus.NetworkUnreachable or VfsStatus.HostUnreachable or VfsStatus.ConnectionDisconnected => Error.Offline,
            VfsStatus.InsufficientResources => Error.Resource,
            VfsStatus.Retry => Error.Retry,
            VfsStatus.TooManyOpenedFiles => Error.TooManyFiles,
            VfsStatus.NotSameDevice => Error.CrossDevice,
            _ => Error.Io,
        });
    }

    private sealed unsafe class BorrowedBuffer(byte* buffer, int length) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => new(buffer, length);
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > (uint)length)
                throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return new MemoryHandle(buffer + elementIndex);
        }
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }
}
