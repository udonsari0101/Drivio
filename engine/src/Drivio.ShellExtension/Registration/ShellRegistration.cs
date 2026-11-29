using Drivio.ShellExtension.Com;
using Drivio.ShellExtension.Interop;
using Drivio.Core.Hosting;

namespace Drivio.ShellExtension.Registration;

/// <summary>One value the registration writes, relative to the user's registry root.</summary>
/// <param name="SubKey">The key, relative to the root (for the current user: HKEY_CURRENT_USER).</param>
/// <param name="ValueName">The value name; <see langword="null"/> for the key's default value.</param>
/// <param name="Value">The text written.</param>
public sealed record RegistryValue(string SubKey, string? ValueName, string Value);

/// <summary>
/// The per-user registration of the extension (EXP-001): the in-process COM classes, the context-menu handler
/// for files, folders, folder backgrounds, drives and internet shortcuts, the drag-and-drop handler for folders
/// and drives, and the user's list of approved extensions. Everything is written below the user's own root,
/// so that no elevation is needed; unregistration removes every value and every key the registration created.
/// </summary>
/// <remarks>
/// No overlay icon, property page, thumbnail, preview, column or copy-hook handler is registered. The command
/// of the modern menu (<see cref="ShellExtensionClasses.ExplorerCommand"/>) is registered as a COM class only;
/// Windows shows it at the top level only for an application with package identity.
/// </remarks>
public static class ShellRegistration
{
    /// <summary>The name of the handler keys.</summary>
    public const string HandlerName = ExplorerIntegrationIdentity.HandlerName;

    /// <summary>The description of the classes.</summary>
    public const string Description = "Drivio shell extension";

    /// <summary>The key of the classes, relative to the user's root.</summary>
    public const string ClassesKey = @"Software\Classes";

    /// <summary>The key of the user's approved extensions, relative to the user's root.</summary>
    public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";

    /// <summary>The classes the context-menu handler is registered for.</summary>
    public static IReadOnlyList<string> ContextMenuClasses { get; } = ["*", "Directory", @"Directory\Background", "Folder", "Drive", "InternetShortcut"];

    /// <summary>The classes the drag-and-drop handler is registered for.</summary>
    public static IReadOnlyList<string> DragDropClasses { get; } = ["Directory", "Folder", "Drive"];

    /// <summary>Every value the registration writes.</summary>
    /// <param name="modulePath">The full path of the native DLL.</param>
    /// <returns>The values, keys before their sub-keys.</returns>
    public static IReadOnlyList<RegistryValue> Plan(string modulePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulePath);
        string handler = ShellExtensionClasses.ContextMenuHandler.ToString("B").ToUpperInvariant();
        string command = ShellExtensionClasses.ExplorerCommand.ToString("B").ToUpperInvariant();
        var values = new List<RegistryValue>
        {
            new($@"{ClassesKey}\CLSID\{handler}", null, Description),
            new($@"{ClassesKey}\CLSID\{handler}\InprocServer32", null, modulePath),
            new($@"{ClassesKey}\CLSID\{handler}\InprocServer32", "ThreadingModel", "Apartment"),
            new($@"{ClassesKey}\CLSID\{command}", null, "Drivio Explorer command"),
            new($@"{ClassesKey}\CLSID\{command}\InprocServer32", null, modulePath),
            new($@"{ClassesKey}\CLSID\{command}\InprocServer32", "ThreadingModel", "Apartment"),
        };

        foreach (string shellClass in ContextMenuClasses)
        {
            values.Add(new($@"{ClassesKey}\{shellClass}\shellex\ContextMenuHandlers\{HandlerName}", null, handler));
        }

        foreach (string shellClass in DragDropClasses)
        {
            values.Add(new($@"{ClassesKey}\{shellClass}\shellex\DragDropHandlers\{HandlerName}", null, handler));
        }

        values.Add(new(ApprovedKey, handler, Description));
        return values;
    }

    /// <summary>Writes the registration below a root key.</summary>
    /// <param name="root">The root: HKEY_CURRENT_USER, or a key standing in for it in tests.</param>
    /// <param name="modulePath">The full path of the native DLL.</param>
    /// <returns>S_OK, or SELFREG_E_CLASS after a write failed (what was written is removed again).</returns>
    public static int Register(nint root, string modulePath)
    {
        foreach (RegistryValue value in Plan(modulePath))
        {
            if (!Write(root, value))
            {
                Unregister(root);
                return Win32.SELFREG_E_CLASS;
            }
        }

        return Win32.S_OK;
    }

    /// <summary>Removes the registration below a root key: the handler keys that name the extension's class, the classes, the approval, and every key that is empty afterwards and was created for the registration.</summary>
    /// <param name="root">The root.</param>
    /// <returns>S_OK (also when nothing was registered).</returns>
    public static int Unregister(nint root)
    {
        string handler = ShellExtensionClasses.ContextMenuHandler.ToString("B").ToUpperInvariant();
        string command = ShellExtensionClasses.ExplorerCommand.ToString("B").ToUpperInvariant();
        IEnumerable<string> handlerKeys = ContextMenuClasses.Select(shellClass => $@"{ClassesKey}\{shellClass}\shellex\ContextMenuHandlers\{HandlerName}")
            .Concat(DragDropClasses.Select(shellClass => $@"{ClassesKey}\{shellClass}\shellex\DragDropHandlers\{HandlerName}"));
        foreach (string key in handlerKeys)
        {
            string? current = ReadDefault(root, key);
            if (current is not null && string.Equals(current, handler, StringComparison.OrdinalIgnoreCase))
            {
                Win32.RegDeleteTree(root, key);
                Win32.RegDeleteKey(root, key);
                RemoveEmptyParents(root, key);
            }
        }

        foreach (string classId in new[] { handler, command })
        {
            string key = $@"{ClassesKey}\CLSID\{classId}";
            Win32.RegDeleteTree(root, key);
            Win32.RegDeleteKey(root, key);
        }

        if (Win32.RegOpenKeyEx(root, ApprovedKey, 0, Win32.KEY_ALL_ACCESS, out nint approved) == Win32.ERROR_SUCCESS)
        {
            Win32.RegDeleteValue(approved, handler);
            Win32.RegCloseKey(approved);
        }

        return Win32.S_OK;
    }

    /// <summary>Tells whether the extension is registered below a root: its class names a DLL that exists.</summary>
    /// <param name="root">The root.</param>
    /// <returns>True when registered.</returns>
    public static bool IsRegistered(nint root)
    {
        string handler = ShellExtensionClasses.ContextMenuHandler.ToString("B").ToUpperInvariant();
        string? path = ReadDefault(root, $@"{ClassesKey}\CLSID\{handler}\InprocServer32");
        return path is not null && File.Exists(path);
    }

    private static unsafe bool Write(nint root, RegistryValue value)
    {
        if (Win32.RegCreateKeyEx(root, value.SubKey, 0, null, 0, Win32.KEY_ALL_ACCESS, 0, out nint key, out _) != Win32.ERROR_SUCCESS)
        {
            return false;
        }

        try
        {
            fixed (char* data = value.Value)
            {
                return Win32.RegSetValueEx(key, value.ValueName, 0, Win32.REG_SZ, data, (value.Value.Length + 1) * sizeof(char)) == Win32.ERROR_SUCCESS;
            }
        }
        finally
        {
            Win32.RegCloseKey(key);
        }
    }

    /// <summary>Reads the default value of a key as text.</summary>
    internal static unsafe string? ReadDefault(nint root, string subKey)
    {
        if (Win32.RegOpenKeyEx(root, subKey, 0, Win32.KEY_READ, out nint key) != Win32.ERROR_SUCCESS)
        {
            return null;
        }

        try
        {
            int bytes = 0;
            if (Win32.RegQueryValueEx(key, null, 0, out int type, null, ref bytes) != Win32.ERROR_SUCCESS || type != Win32.REG_SZ || bytes <= 0)
            {
                return null;
            }

            byte[] buffer = new byte[bytes + 2];
            fixed (byte* data = buffer)
            {
                if (Win32.RegQueryValueEx(key, null, 0, out _, data, ref bytes) != Win32.ERROR_SUCCESS)
                {
                    return null;
                }

                return new string((char*)data).TrimEnd('\0');
            }
        }
        finally
        {
            Win32.RegCloseKey(key);
        }
    }

    private static void RemoveEmptyParents(nint root, string key)
    {
        string current = key;
        while (true)
        {
            int slash = current.LastIndexOf('\\');
            if (slash <= 0)
            {
                return;
            }

            current = current[..slash];
            if (current.Length <= ClassesKey.Length || !IsEmpty(root, current))
            {
                return;
            }

            if (Win32.RegDeleteKey(root, current) != Win32.ERROR_SUCCESS)
            {
                return;
            }
        }
    }

    private static bool IsEmpty(nint root, string subKey)
    {
        if (Win32.RegOpenKeyEx(root, subKey, 0, Win32.KEY_READ, out nint key) != Win32.ERROR_SUCCESS)
        {
            return false;
        }

        try
        {
            return Win32.RegQueryInfoKey(key, 0, 0, 0, out int subKeys, 0, 0, out int values, 0, 0, 0, 0) == Win32.ERROR_SUCCESS
                && subKeys == 0 && values == 0;
        }
        finally
        {
            Win32.RegCloseKey(key);
        }
    }
}
