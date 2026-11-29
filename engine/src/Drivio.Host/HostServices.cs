using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Drivio.Core.Hosting;
using Drivio.Ipc;

namespace Drivio.Host;

/// <summary>
/// The single-instance object of the engine executable (<see cref="InstanceNames.GetInstanceObjectName"/>):
/// one engine per Windows user, session and instance name. A second engine of the same scope exits at once
/// with <see cref="ExitCodes.AlreadyRunning"/>.
/// </summary>
internal sealed class HostInstanceGuard : IDisposable
{
    private readonly EventWaitHandle _handle;

    private HostInstanceGuard(EventWaitHandle handle, bool isPrimary, string name)
    {
        _handle = handle;
        IsPrimary = isPrimary;
        Name = name;
    }

    /// <summary>True when this process holds the object first.</summary>
    public bool IsPrimary { get; }

    /// <summary>The object's name.</summary>
    public string Name { get; }

    /// <summary>Acquires the object of a scope.</summary>
    /// <param name="userSid">The user's security identifier.</param>
    /// <param name="instance">The instance name; <see langword="null"/> for the default instance.</param>
    /// <returns>The guard; dispose it at exit.</returns>
    public static HostInstanceGuard Acquire(string userSid, string? instance)
    {
        string name = InstanceNames.GetInstanceObjectName(ProcessRole.Host, userSid, instance);
        var handle = new EventWaitHandle(false, EventResetMode.ManualReset, name, out bool createdNew);
        return new HostInstanceGuard(handle, createdNew, name);
    }

    /// <summary>Tells whether a process of a role holds its single-instance object right now.</summary>
    /// <param name="role">The role.</param>
    /// <param name="userSid">The user's security identifier.</param>
    /// <param name="instance">The instance name.</param>
    /// <returns>True when the object exists.</returns>
    public static bool IsRunning(ProcessRole role, string userSid, string? instance)
    {
        string name = InstanceNames.GetInstanceObjectName(role, userSid, instance);
        try
        {
            if (EventWaitHandle.TryOpenExisting(name, out EventWaitHandle? existing))
            {
                existing.Dispose();
                return true;
            }

            if (Mutex.TryOpenExisting(name, out Mutex? mutex))
            {
                mutex.Dispose();
                return true;
            }

            return false;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // An object of another type holds the name: the process runs.
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public void Dispose() => _handle.Dispose();
}

/// <summary>The instance record of the engine process (<see cref="IAppPaths.GetInstanceFile"/>), written at start and removed at a clean exit.</summary>
internal static class HostInstanceRecord
{
    /// <summary>Writes the record (atomically: a temporary file renamed over the target).</summary>
    /// <param name="path">The record's path.</param>
    /// <param name="record">The record.</param>
    public static void Write(string path, InstanceRecord record)
    {
        PrivateFolders.Ensure(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(record, IpcJsonContext.Default.InstanceRecord);
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Reads a record; <see langword="null"/> when there is none or it cannot be read.</summary>
    /// <param name="path">The record's path.</param>
    /// <returns>The record.</returns>
    public static InstanceRecord? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), IpcJsonContext.Default.InstanceRecord) : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Removes the record.</summary>
    /// <param name="path">The record's path.</param>
    public static void Remove(string path) => File.Delete(path);
}

/// <summary>
/// The last resort of the engine process: an unhandled exception is logged, a crash dump is written to
/// <see cref="IAppPaths.CrashDumpsDirectory"/> (the newest <see cref="AppPathLayout.RetainedCrashDumps"/> are
/// kept), and the process ends with <see cref="ExitCodes.Crashed"/>.
/// </summary>
internal sealed class CrashHandler : IDisposable
{
    private const uint MiniDumpWithHandleData = 0x00000004;
    private const uint MiniDumpWithUnloadedModules = 0x00000020;
    private const uint MiniDumpWithThreadInfo = 0x00001000;

    private readonly IAppPaths _paths;
    private readonly ILogger _logger;
    private readonly Action _flush;
    private int _crashed;

    private CrashHandler(IAppPaths paths, ILogger logger, Action flush)
    {
        _paths = paths;
        _logger = logger;
        _flush = flush;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    /// <summary>Installs the handler.</summary>
    /// <param name="paths">The paths.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="flush">Writes what the log buffers.</param>
    /// <returns>The handler; dispose it to uninstall.</returns>
    public static CrashHandler Install(IAppPaths paths, ILogger logger, Action flush) => new(paths, logger, flush);

    /// <summary>Writes a dump of this process.</summary>
    /// <param name="paths">The paths.</param>
    /// <returns>The dump file, or <see langword="null"/> when none could be written.</returns>
    public static string? WriteDump(IAppPaths paths)
    {
        using var process = Process.GetCurrentProcess();
        string file = paths.GetCrashDumpFile(ProcessRole.Host, DateTimeOffset.UtcNow, process.Id);
        PrivateFolders.Ensure(paths.CrashDumpsDirectory);
        bool written;
        using (FileStream stream = new(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            written = MiniDumpWriteDump(
                process.Handle, (uint)process.Id, stream.SafeFileHandle,
                MiniDumpWithHandleData | MiniDumpWithUnloadedModules | MiniDumpWithThreadInfo,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }

        if (!written)
        {
            File.Delete(file);
            return null;
        }

        PruneDumps(paths);
        return file;
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
    }

    private static void PruneDumps(IAppPaths paths)
    {
        string pattern = AppPathLayout.FileNamePrefix + AppPathLayout.GetRoleName(ProcessRole.Host) + "-*" + AppPathLayout.CrashDumpExtension;
        FileInfo[] dumps = new DirectoryInfo(paths.CrashDumpsDirectory).GetFiles(pattern)
            .OrderByDescending(file => file.CreationTimeUtc)
            .ToArray();
        foreach (FileInfo old in dumps.Skip(AppPathLayout.RetainedCrashDumps))
        {
            old.Delete();
        }
    }

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(
        IntPtr process, uint processId, SafeFileHandle file, uint dumpType, IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (Interlocked.Exchange(ref _crashed, 1) != 0)
        {
            return;
        }

        try
        {
            HostLog.Crashed(_logger, e.ExceptionObject as Exception);
            string? dump = WriteDump(_paths);
            HostLog.DumpWritten(_logger, dump is null ? "none" : Path.GetFileName(dump));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            HostLog.DumpFailed(_logger, failure);
        }
        finally
        {
            _flush();
        }

        Environment.Exit(ExitCodes.Crashed);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        HostLog.UnobservedTaskException(_logger, e.Exception);
        e.SetObserved();
    }
}
