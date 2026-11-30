using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Drivio.Mount.WinFsp.Interop;

namespace Drivio.Mount.WinFsp.Windows;

/// <summary>What the mounter tells the shell. Abstracted so that tests can observe the announcements.</summary>
internal interface IShellNotifier
{
    /// <summary>Announces a drive letter or a mount folder that appeared.</summary>
    /// <param name="rootPath">The root with a trailing backslash.</param>
    /// <param name="letter">The letter, for letter mounts.</param>
    /// <param name="isNetwork">True for a network drive.</param>
    /// <param name="cancellationToken">Bounds the wait for the broadcast.</param>
    /// <returns>A task that completes when the announcement was handed to the shell.</returns>
    Task AnnounceArrivalAsync(string rootPath, char? letter, bool isNetwork, CancellationToken cancellationToken);

    /// <summary>Announces a drive letter or a mount folder that went away.</summary>
    /// <param name="rootPath">The root with a trailing backslash.</param>
    /// <param name="letter">The letter, for letter mounts.</param>
    /// <param name="isNetwork">True for a network drive.</param>
    /// <param name="cancellationToken">Bounds the wait for the broadcast.</param>
    /// <returns>A task that completes when the announcement was handed to the shell.</returns>
    Task AnnounceRemovalAsync(string rootPath, char? letter, bool isNetwork, CancellationToken cancellationToken);

    /// <summary>Asks file-manager windows showing a folder to refresh.</summary>
    /// <param name="folderPath">A Windows path of a folder.</param>
    void RefreshFolder(string folderPath);

    /// <summary>Asks the shell to reread the properties of the mounted drive or folder.</summary>
    /// <param name="rootPath">The mount path.</param>
    void RefreshMountProperties(string rootPath) => RefreshFolder(rootPath);

    /// <summary>Closes the file-manager windows that show a location below a root.</summary>
    /// <param name="rootPath">The root with a trailing backslash.</param>
    /// <param name="cancellationToken">Bounds the operation.</param>
    /// <returns>The number of windows closed.</returns>
    Task<int> CloseWindowsBelowAsync(string rootPath, CancellationToken cancellationToken);

    /// <summary>Asks every file-manager window that shows a location below a root to refresh.</summary>
    /// <param name="rootPath">The root with a trailing backslash.</param>
    /// <param name="cancellationToken">Bounds the operation.</param>
    /// <returns>The number of windows asked.</returns>
    Task<int> RefreshWindowsBelowAsync(string rootPath, CancellationToken cancellationToken);
}

/// <summary>
/// The standard shell announcements: <c>SHChangeNotify</c> drive-added / drive-removed / update-folder
/// events, the device-arrival and device-removal broadcast, and the Explorer windows found through the
/// shell-windows automation object (each step with its own time limit).
/// </summary>
internal sealed class ShellNotifier : IShellNotifier
{
    private static readonly TimeSpan BroadcastLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WindowsLimit = TimeSpan.FromSeconds(3);

    private readonly ILogger _logger;

    /// <summary>Creates the notifier.</summary>
    /// <param name="logger">The logger.</param>
    public ShellNotifier(ILogger logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task AnnounceArrivalAsync(string rootPath, char? letter, bool isNetwork, CancellationToken cancellationToken)
    {
        if (letter is null)
        {
            RefreshFolder(Path.GetDirectoryName(rootPath.TrimEnd('\\')) ?? rootPath);
            return Task.CompletedTask;
        }

        NativeMethods.SHChangeNotify(NativeMethods.SHCNE_DRIVEADD, NativeMethods.SHCNF_PATHW | NativeMethods.SHCNF_FLUSHNOWAIT, rootPath, null);
        return BroadcastAsync(letter.Value, isNetwork, NativeMethods.DBT_DEVICEARRIVAL, cancellationToken);
    }

    /// <inheritdoc/>
    public Task AnnounceRemovalAsync(string rootPath, char? letter, bool isNetwork, CancellationToken cancellationToken)
    {
        if (letter is null)
        {
            RefreshFolder(Path.GetDirectoryName(rootPath.TrimEnd('\\')) ?? rootPath);
            return Task.CompletedTask;
        }

        NativeMethods.SHChangeNotify(NativeMethods.SHCNE_DRIVEREMOVED, NativeMethods.SHCNF_PATHW | NativeMethods.SHCNF_FLUSHNOWAIT, rootPath, null);
        return BroadcastAsync(letter.Value, isNetwork, NativeMethods.DBT_DEVICEREMOVECOMPLETE, cancellationToken);
    }

    /// <inheritdoc/>
    public void RefreshFolder(string folderPath) =>
        NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEDIR, NativeMethods.SHCNF_PATHW | NativeMethods.SHCNF_FLUSHNOWAIT, folderPath, null);

    /// <inheritdoc/>
    public void RefreshMountProperties(string rootPath) =>
        NativeMethods.SHChangeNotify(NativeMethods.SHCNE_UPDATEITEM, NativeMethods.SHCNF_PATHW | NativeMethods.SHCNF_FLUSHNOWAIT, rootPath, null);

    /// <inheritdoc/>
    public Task<int> CloseWindowsBelowAsync(string rootPath, CancellationToken cancellationToken) =>
        RunOnStaAsync(() => VisitWindowsBelow(rootPath, close: true, locations: null), cancellationToken);

    /// <inheritdoc/>
    public async Task<int> RefreshWindowsBelowAsync(string rootPath, CancellationToken cancellationToken)
    {
        var locations = new List<string>();
        await RunOnStaAsync(() => VisitWindowsBelow(rootPath, close: false, locations), cancellationToken).ConfigureAwait(false);

        RefreshFolder(rootPath);
        string[] distinct;
        lock (locations)
            distinct = [.. locations.Distinct(StringComparer.OrdinalIgnoreCase)];
        foreach (string location in distinct)
            RefreshFolder(location);
        return distinct.Length;
    }

    private async Task<int> RunOnStaAsync(Func<int> work, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(work());
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or ArgumentException
                or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException or NotSupportedException)
            {
                Log.ShellWindowsUnavailable(_logger, ex);
                completion.TrySetResult(0);
            }
        })
        {
            IsBackground = true,
            Name = "Drivio shell windows",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        try
        {
            return await completion.Task.WaitAsync(WindowsLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Log.ShellWindowsTimedOut(_logger);
            return 0;
        }
    }

    private static int VisitWindowsBelow(string rootPath, bool close, List<string>? locations)
    {
        Type? shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: false);
        if (shellType is null)
            return 0;

        dynamic? shell = Activator.CreateInstance(shellType);
        if (shell is null)
            return 0;

        int visited = 0;
        try
        {
            dynamic windows = shell.Windows();
            int count = windows.Count;
            var matching = new List<dynamic>();
            for (int i = 0; i < count; i++)
            {
                dynamic? window = windows.Item(i);
                if (window is null)
                    continue;

                string? location = TryGetLocation(window);
                if (location is not null && IsBelow(location, rootPath))
                {
                    if (locations is not null)
                    {
                        lock (locations)
                            locations.Add(location);
                    }

                    matching.Add(window);
                }
                else
                {
                    Marshal.ReleaseComObject(window);
                }
            }

            foreach (dynamic window in matching)
            {
                try
                {
                    if (close)
                        window.Quit();
                    visited++;
                }
                catch (COMException)
                {
                    // The window went away on its own.
                }
                finally
                {
                    Marshal.ReleaseComObject(window);
                }
            }

            Marshal.ReleaseComObject(windows);
        }
        finally
        {
            Marshal.ReleaseComObject(shell);
        }

        return visited;
    }

    private static string? TryGetLocation(dynamic window)
    {
        try
        {
            string? url = window.LocationURL as string;
            if (!string.IsNullOrEmpty(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.IsFile)
                return uri.LocalPath;

            dynamic? document = window.Document;
            string? path = document?.Folder?.Self?.Path as string;
            return string.IsNullOrEmpty(path) ? null : path;
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException)
        {
            return null;
        }
    }

    private static bool IsBelow(string location, string rootPath)
    {
        string root = rootPath.TrimEnd('\\');
        return location.Equals(root, StringComparison.OrdinalIgnoreCase)
            || location.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private Task BroadcastAsync(char letter, bool isNetwork, nint eventType, CancellationToken cancellationToken)
    {
        Task broadcast = Task.Run(() => Broadcast(letter, isNetwork, eventType), CancellationToken.None);
        return broadcast.WaitAsync(BroadcastLimit, cancellationToken).ContinueWith(
            static (finished, state) =>
            {
                if (finished.IsFaulted && finished.Exception?.GetBaseException() is TimeoutException)
                    Log.BroadcastSlow((ILogger)state!);
            },
            _logger,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private unsafe void Broadcast(char letter, bool isNetwork, nint eventType)
    {
        var volume = new NativeMethods.DEV_BROADCAST_VOLUME
        {
            dbcv_size = (uint)sizeof(NativeMethods.DEV_BROADCAST_VOLUME),
            dbcv_devicetype = NativeMethods.DBT_DEVTYP_VOLUME,
            dbcv_unitmask = 1u << (letter - 'A'),
            dbcv_flags = isNetwork ? NativeMethods.DBTF_NET : (ushort)0,
        };

        uint recipients = NativeMethods.BSM_APPLICATIONS;
        int result = NativeMethods.BroadcastSystemMessage(
            NativeMethods.BSF_IGNORECURRENTTASK | NativeMethods.BSF_NOHANG | NativeMethods.BSF_FORCEIFHUNG,
            ref recipients,
            NativeMethods.WM_DEVICECHANGE,
            eventType,
            (nint)(&volume));
        if (result <= 0)
            Log.BroadcastFailed(_logger, Marshal.GetLastPInvokeError());
    }
}
