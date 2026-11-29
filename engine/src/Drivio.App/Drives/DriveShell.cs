using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Drivio.App.Shell.Interactions;
using Drivio.Core.Engine;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;

namespace Drivio.App.Drives;

/// <summary>
/// The operating-system actions of the drive screens: open a folder in the file manager, open an address in the
/// browser, show the Windows properties of a mounted drive, read a private-key file. A seam so that tests run
/// without touching the desktop.
/// </summary>
internal interface IDriveShell
{
    /// <summary>Opens a folder in the file manager (the fallback when the engine cannot open windows in the user's session).</summary>
    /// <param name="path">The folder.</param>
    /// <returns><see langword="true"/> when the file manager was started.</returns>
    bool OpenFolder(string path);

    /// <summary>Opens an http or https address in the default browser.</summary>
    /// <param name="address">The address.</param>
    /// <returns><see langword="true"/> when the browser was started.</returns>
    bool OpenAddress(Uri address);

    /// <summary>Opens an existing sign-in interaction's page again with its chosen browser and private-window setting.</summary>
    /// <param name="request">The still-active sign-in request.</param>
    /// <param name="browser">The selected browser, or <see langword="null"/> for Windows' default handler.</param>
    /// <returns><see langword="true"/> when the browser was started.</returns>
    bool OpenSignInPage(BrowserSignInRequest request, InstalledBrowser? browser);

    /// <summary>Shows the Windows properties sheet of a mounted drive (DRV-033).</summary>
    /// <param name="rootPath">The drive's root (<c>R:\</c> or the mount folder).</param>
    /// <returns><see langword="true"/> when the sheet was opened.</returns>
    bool ShowProperties(string rootPath);

    /// <summary>Reads a private-key file whose content is stored with the drive.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The content.</returns>
    /// <exception cref="IOException">The file cannot be read, or is larger than <see cref="MaxKeyFileBytes"/>.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be opened.</exception>
    Task<string> ReadKeyFileAsync(string path, CancellationToken cancellationToken);

    /// <summary>The largest private-key file that is accepted, in bytes.</summary>
    const int MaxKeyFileBytes = 64 * 1024;
}

/// <summary>The operating-system actions on Windows.</summary>
internal sealed partial class WindowsDriveShell : IDriveShell
{
    private const uint SeeMaskInvokeIdList = 0x0000000C;
    private const uint SeeMaskFlagNoUi = 0x00000400;
    private const int SwShow = 5;

    /// <inheritdoc />
    public bool OpenFolder(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false });
    }

    /// <inheritdoc />
    public bool OpenAddress(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        return Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
    }

    /// <inheritdoc />
    public bool OpenSignInPage(BrowserSignInRequest request, InstalledBrowser? browser)
    {
        ArgumentNullException.ThrowIfNull(request);
        return BrowserSignInLaunch.Create(request, browser) is { } start && Start(start);
    }

    /// <inheritdoc />
    public bool ShowProperties(string rootPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);
        IntPtr verb = Marshal.StringToHGlobalUni("properties");
        IntPtr file = Marshal.StringToHGlobalUni(rootPath);
        try
        {
            var info = new ShellExecuteInfo
            {
                Size = Marshal.SizeOf<ShellExecuteInfo>(),
                Mask = SeeMaskInvokeIdList | SeeMaskFlagNoUi,
                Verb = verb,
                File = file,
                Show = SwShow,
            };
            return ShellExecuteEx(ref info);
        }
        finally
        {
            Marshal.FreeHGlobal(verb);
            Marshal.FreeHGlobal(file);
        }
    }

    /// <inheritdoc />
    public async Task<string> ReadKeyFileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            throw new FileNotFoundException("The key file does not exist.", path);
        }

        if (file.Length > IDriveShell.MaxKeyFileBytes)
        {
            throw new IOException("The key file is too large to be a private key.");
        }

        return await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
    }

    private static bool Start(ProcessStartInfo start)
    {
        try
        {
            using Process? process = Process.Start(start);
            return process is not null;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellExecuteEx(ref ShellExecuteInfo info);

    /// <summary>SHELLEXECUTEINFOW, blittable: the strings are passed as pointers to native copies.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ShellExecuteInfo
    {
        public int Size;
        public uint Mask;
        public IntPtr Window;
        public IntPtr Verb;
        public IntPtr File;
        public IntPtr Parameters;
        public IntPtr Directory;
        public int Show;
        public IntPtr InstanceApp;
        public IntPtr IdList;
        public IntPtr Class;
        public IntPtr KeyClass;
        public uint HotKey;
        public IntPtr IconOrMonitor;
        public IntPtr Process;
    }
}
