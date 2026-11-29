using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Drivio.Core.FileSystem;

namespace Drivio.Engine.Runtime;

/// <summary>
/// Resolves process ids with the facilities of Windows: image path, start time and session from the
/// process itself, the parent from a process snapshot. Results are cached per id and dropped when the id
/// is reused by a younger process.
/// </summary>
internal sealed class ProcessResolver : IProcessResolver
{
    private const int MaxCacheEntries = 2048;
    private readonly ConcurrentDictionary<int, ProcessIdentity> _cache = new();

    public ProcessIdentity? Resolve(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        IntPtr handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == IntPtr.Zero)
        {
            // Gone, or protected: a protected process still exists when the snapshot lists it.
            _cache.TryRemove(processId, out _);
            int? parent = FindParent(processId, out string? exeName, out bool exists);
            return exists
                ? new ProcessIdentity { ProcessId = processId, ImageName = exeName, ParentProcessId = parent }
                : null;
        }

        try
        {
            DateTimeOffset? started = NativeMethods.GetProcessTimes(handle, out NativeMethods.FileTime creation, out _, out _, out _)
                ? DateTimeOffset.FromFileTime(creation.ToInt64()).ToUniversalTime()
                : null;

            if (_cache.TryGetValue(processId, out ProcessIdentity? cached) && cached.StartTime == started)
            {
                return cached;
            }

            var buffer = new StringBuilder(1024);
            uint size = (uint)buffer.Capacity;
            string? imagePath = NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : null;
            int? session = NativeMethods.ProcessIdToSessionId((uint)processId, out uint sessionId) ? (int)sessionId : null;
            int? parentId = FindParent(processId, out string? snapshotName, out _);

            var identity = new ProcessIdentity
            {
                ProcessId = processId,
                ImagePath = imagePath,
                ImageName = imagePath is null ? snapshotName : Path.GetFileName(imagePath),
                StartTime = started,
                SessionId = session,
                ParentProcessId = parentId,
            };

            if (_cache.Count >= MaxCacheEntries)
            {
                _cache.Clear();
            }

            _cache[processId] = identity;
            return identity;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    public IReadOnlyList<ProcessIdentity> GetAncestors(int processId)
    {
        var result = new List<ProcessIdentity>();
        ProcessIdentity? child = Resolve(processId);
        var seen = new HashSet<int> { processId };
        while (child?.ParentProcessId is { } parentId && parentId > 0 && seen.Add(parentId) && result.Count < 32)
        {
            ProcessIdentity? parent = Resolve(parentId);
            if (parent is null)
            {
                break;
            }

            // A parent that started after its child is a reused id: the chain ends there.
            if (parent.StartTime is { } parentStart && child.StartTime is { } childStart && parentStart > childStart)
            {
                break;
            }

            result.Add(parent);
            child = parent;
        }

        return result;
    }

    private static int? FindParent(int processId, out string? exeName, out bool exists)
    {
        exeName = null;
        exists = false;
        IntPtr snapshot = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            var entry = new NativeMethods.ProcessEntry32 { Size = (uint)Marshal.SizeOf<NativeMethods.ProcessEntry32>() };
            if (!NativeMethods.Process32First(snapshot, ref entry))
            {
                return null;
            }

            do
            {
                if (entry.ProcessId == (uint)processId)
                {
                    exists = true;
                    exeName = entry.ExeFile;
                    return (int)entry.ParentProcessId;
                }
            }
            while (NativeMethods.Process32Next(snapshot, ref entry));

            return null;
        }
        finally
        {
            NativeMethods.CloseHandle(snapshot);
        }
    }
}
