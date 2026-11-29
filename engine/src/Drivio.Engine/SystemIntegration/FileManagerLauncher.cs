using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Drivio.Engine.Runtime;

/// <summary>
/// Opens folders in Explorer. A folder that an Explorer window already shows is brought forward instead of
/// being opened a second time; an item to reveal is selected in its parent folder through the shell's
/// "open folder and select items" function, which reuses an existing window as well.
/// </summary>
internal sealed class FileManagerLauncher : IFileManagerLauncher
{
    private const int ShowRestore = 9;
    private readonly ILogger _logger;

    public FileManagerLauncher(ILogger<FileManagerLauncher> logger) => _logger = logger;

    public async ValueTask<bool> OpenAsync(string path, bool select, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(OpenOnShellThread(path, select));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                completion.TrySetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "Drivio file manager request",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        try
        {
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The file manager did not answer in time.");
            return false;
        }
    }

    private bool OpenOnShellThread(string path, bool select)
    {
        int initialized = NativeMethods.CoInitializeEx(IntPtr.Zero, 0x2 /* apartment threaded */);
        try
        {
            if (select)
            {
                if (SelectInParent(path))
                {
                    return true;
                }
            }
            else if (BringExistingWindowForward(path))
            {
                return true;
            }

            using Process? process = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = select ? "/select,\"" + path + "\"" : "\"" + path + "\"",
                UseShellExecute = false,
            });
            return process is not null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(exception, "The file manager could not be started.");
            return false;
        }
        finally
        {
            if (initialized >= 0)
            {
                NativeMethods.CoUninitialize();
            }
        }
    }

    private bool SelectInParent(string path)
    {
        if (NativeMethods.SHParseDisplayName(path, IntPtr.Zero, out IntPtr pidl, 0, out _) != 0 || pidl == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            // With no child items, the function opens the parent of the given item and selects the item.
            int result = NativeMethods.SHOpenFolderAndSelectItems(pidl, 0, null, 0);
            if (result != 0)
            {
                _logger.LogDebug("The shell refused to reveal the item (0x{Result:X8}).", result);
            }

            return result == 0;
        }
        finally
        {
            NativeMethods.CoTaskMemFree(pidl);
        }
    }

    private bool BringExistingWindowForward(string path)
    {
        Type? shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null)
        {
            return false;
        }

        object? shell = null;
        object? windows = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return false;
            }

            windows = Invoke(shell, "Windows", BindingFlags.InvokeMethod);
            if (windows is null)
            {
                return false;
            }

            string wanted = Normalize(new Uri(path).AbsoluteUri);
            int count = Convert.ToInt32(Invoke(windows, "Count", BindingFlags.GetProperty), System.Globalization.CultureInfo.InvariantCulture);
            for (int index = 0; index < count; index++)
            {
                object? window = Invoke(windows, "Item", BindingFlags.InvokeMethod, index);
                if (window is null)
                {
                    continue;
                }

                try
                {
                    if (Invoke(window, "LocationURL", BindingFlags.GetProperty) is string location
                        && string.Equals(Normalize(location), wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        long handle = Convert.ToInt64(Invoke(window, "HWND", BindingFlags.GetProperty), System.Globalization.CultureInfo.InvariantCulture);
                        IntPtr hwnd = new(handle);
                        ShowWindow(hwnd, ShowRestore);
                        SetForegroundWindow(hwnd);
                        return true;
                    }
                }
                finally
                {
                    Release(window);
                }
            }

            return false;
        }
        catch (Exception exception) when (exception is COMException or TargetInvocationException or InvalidCastException or UriFormatException or MissingMethodException)
        {
            _logger.LogDebug(exception, "The open Explorer windows could not be enumerated.");
            return false;
        }
        finally
        {
            Release(windows);
            Release(shell);
        }

        static string Normalize(string url) => url.TrimEnd('/');
    }

    private static object? Invoke(object target, string member, BindingFlags kind, params object[] arguments) =>
        target.GetType().InvokeMember(member, kind, null, target, arguments, System.Globalization.CultureInfo.InvariantCulture);

    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);
}
