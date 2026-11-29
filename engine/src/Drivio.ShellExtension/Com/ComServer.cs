using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Drivio.ShellExtension.Handlers;
using Drivio.ShellExtension.Interop;
using Drivio.ShellExtension.Registration;
using Drivio.Core.Hosting;

namespace Drivio.ShellExtension.Com;

/// <summary>The class identifiers of the extension.</summary>
public static class ShellExtensionClasses
{
    /// <summary>The context-menu and drag-and-drop handler of the classic menu (IShellExtInit, IContextMenu3, IObjectWithSite).</summary>
    public static readonly Guid ContextMenuHandler = ExplorerIntegrationIdentity.ContextMenuHandler;

    /// <summary>The command of the modern (Windows 11) context menu (IExplorerCommand). Registered only together with a package identity.</summary>
    public static readonly Guid ExplorerCommand = ExplorerIntegrationIdentity.ExplorerCommand;
}

/// <summary>
/// The in-process COM server: the four exports Windows calls, the class factory, and the bridge from
/// managed objects to COM pointers (source-generated, no run-time marshalling). Compiled ahead of time, the
/// exports are the native entry points of the DLL.
/// </summary>
public static unsafe class ComServer
{
    private static readonly StrategyBasedComWrappers Wrappers = new();

    /// <summary>DllGetClassObject: the class factory of one of <see cref="ShellExtensionClasses"/>.</summary>
    [UnmanagedCallersOnly(EntryPoint = "DllGetClassObject")]
    public static int DllGetClassObject(Guid* classId, Guid* interfaceId, nint* result)
    {
        if (result is null)
        {
            return Win32.E_POINTER;
        }

        *result = 0;
        if (classId is null || interfaceId is null)
        {
            return Win32.E_INVALIDARG;
        }

        try
        {
            HandlerKind kind;
            if (*classId == ShellExtensionClasses.ContextMenuHandler)
            {
                kind = HandlerKind.ContextMenu;
            }
            else if (*classId == ShellExtensionClasses.ExplorerCommand)
            {
                kind = HandlerKind.ExplorerCommand;
            }
            else
            {
                return Win32.CLASS_E_CLASSNOTAVAILABLE;
            }

            return GetInterface(new ClassFactory(kind), *interfaceId, out *result);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Win32.E_FAIL;
        }
    }

    /// <summary>
    /// DllCanUnloadNow: always "no". A natively compiled .NET library carries its own run-time, whose threads
    /// and memory cannot be torn down safely; it stays loaded for the life of the process.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "DllCanUnloadNow")]
    public static int DllCanUnloadNow() => Win32.S_FALSE;

    /// <summary>DllRegisterServer: registers the extension for the current user (HKCU), see <see cref="ShellRegistration"/>.</summary>
    [UnmanagedCallersOnly(EntryPoint = "DllRegisterServer")]
    public static int DllRegisterServer()
    {
        try
        {
            string? path = Win32.GetOwnModulePath();
            return path is null ? Win32.SELFREG_E_CLASS : ShellRegistration.Register(Win32.HKEY_CURRENT_USER, path);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Win32.SELFREG_E_CLASS;
        }
    }

    /// <summary>DllUnregisterServer: removes every key and value the registration wrote for the current user.</summary>
    [UnmanagedCallersOnly(EntryPoint = "DllUnregisterServer")]
    public static int DllUnregisterServer()
    {
        try
        {
            return ShellRegistration.Unregister(Win32.HKEY_CURRENT_USER);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Win32.SELFREG_E_CLASS;
        }
    }

    /// <summary>Hands out an interface of a managed COM object.</summary>
    /// <param name="instance">The object.</param>
    /// <param name="interfaceId">The interface wanted.</param>
    /// <param name="result">The interface pointer (one reference), or 0.</param>
    /// <returns>The result of QueryInterface.</returns>
    internal static int GetInterface(object instance, Guid interfaceId, out nint result)
    {
        nint unknown = Wrappers.GetOrCreateComInterfaceForObject(instance, CreateComInterfaceFlags.None);
        try
        {
            return Marshal.QueryInterface(unknown, interfaceId, out result);
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }
}

/// <summary>Which class a factory creates.</summary>
internal enum HandlerKind
{
    /// <summary><see cref="ContextMenuHandler"/>.</summary>
    ContextMenu = 0,

    /// <summary><see cref="ExplorerCommandRoot"/>.</summary>
    ExplorerCommand = 1,
}

/// <summary>The class factory of the extension's classes.</summary>
[GeneratedComClass]
internal sealed partial class ClassFactory(HandlerKind kind) : IClassFactory
{
    public int CreateInstance(nint outer, in Guid iid, out nint instance)
    {
        instance = 0;
        if (outer != 0)
        {
            return Win32.CLASS_E_NOAGGREGATION;
        }

        object handler = kind == HandlerKind.ContextMenu ? new ContextMenuHandler() : new ExplorerCommandRoot();
        return ComServer.GetInterface(handler, iid, out instance);
    }

    public int LockServer(int doLock) => Win32.S_OK;
}
