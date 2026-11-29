using System.Runtime.InteropServices;

namespace Drivio.Shell;

/// <summary>
/// Registers and unregisters the natively compiled Explorer extension for the current Windows user by calling
/// the DLL's own <c>DllRegisterServer</c> / <c>DllUnregisterServer</c> (what <c>regsvr32</c> would call), for
/// the background process's <c>--register-shell</c> and <c>--unregister-shell</c> commands and for the
/// installer. The registration is per user (HKEY_CURRENT_USER); no elevation is involved.
/// </summary>
/// <remarks>
/// The DLL is loaded into the calling process and stays loaded (a natively compiled .NET library cannot be
/// unloaded); call this from a short-lived maintenance process, not from the engine.
/// </remarks>
public static unsafe class ShellExtensionInstaller
{
    /// <summary>The file name of the native extension.</summary>
    public const string DllFileName = "Drivio.ShellExtension.dll";

    /// <summary>The usual place of the native extension: the folder <c>shell</c> next to the given executable folder.</summary>
    /// <param name="applicationFolder">The folder of the product's executables.</param>
    /// <returns>The full path of the DLL.</returns>
    public static string DefaultDllPath(string applicationFolder) => Path.Combine(applicationFolder, "shell", DllFileName);

    /// <summary>Registers the extension for the current user.</summary>
    /// <param name="dllPath">The full path of the native DLL; must exist.</param>
    /// <returns>The HRESULT of <c>DllRegisterServer</c>: 0 on success.</returns>
    /// <exception cref="FileNotFoundException">The DLL does not exist.</exception>
    /// <exception cref="DllNotFoundException">The file is not a loadable DLL.</exception>
    /// <exception cref="EntryPointNotFoundException">The DLL has no registration export (it is not the native extension).</exception>
    public static int Register(string dllPath) => Call(dllPath, "DllRegisterServer");

    /// <summary>Removes the registration of the extension for the current user.</summary>
    /// <param name="dllPath">The full path of the native DLL; must exist.</param>
    /// <returns>The HRESULT of <c>DllUnregisterServer</c>: 0 on success.</returns>
    /// <exception cref="FileNotFoundException">The DLL does not exist.</exception>
    /// <exception cref="DllNotFoundException">The file is not a loadable DLL.</exception>
    /// <exception cref="EntryPointNotFoundException">The DLL has no registration export.</exception>
    public static int Unregister(string dllPath) => Call(dllPath, "DllUnregisterServer");

    private static int Call(string dllPath, string export)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dllPath);
        string full = Path.GetFullPath(dllPath);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException("The Explorer extension was not found.", full);
        }

        nint module = NativeLibrary.Load(full);
        var entry = (delegate* unmanaged[Stdcall]<int>)NativeLibrary.GetExport(module, export);
        return entry();
    }
}
