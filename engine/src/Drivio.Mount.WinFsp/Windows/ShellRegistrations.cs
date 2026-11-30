using System.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Mount.WinFsp.Interop;

namespace Drivio.Mount.WinFsp.Windows;

/// <summary>
/// What one mount registered in the current user's settings so that the file manager shows its icon and
/// label, with what was there before. Serialised into the mount journal so that a crashed run can be
/// cleaned up.
/// </summary>
internal sealed record ShellRegistrationRecord
{
    /// <summary>The drive id written as ownership marker.</summary>
    public Guid DriveId { get; init; }

    /// <summary>The letter whose icon was registered, when one was.</summary>
    public char? IconLetter { get; init; }

    /// <summary>The icon reference written.</summary>
    public string? IconValue { get; init; }

    /// <summary>The icon reference that was there before, restored at removal.</summary>
    public string? PreviousIconValue { get; init; }

    /// <summary>Keys (below the current user's root) created for the icon, outermost first.</summary>
    public IReadOnlyList<string> CreatedIconKeys { get; init; } = [];

    /// <summary>The label key (below the current user's root), when a label was registered.</summary>
    public string? LabelKey { get; init; }

    /// <summary>The label written.</summary>
    public string? LabelValue { get; init; }

    /// <summary>The label that was there before, restored at removal.</summary>
    public string? PreviousLabelValue { get; init; }

    /// <summary>True when the label key was created by this registration.</summary>
    public bool CreatedLabelKey { get; init; }

    /// <summary>True when nothing was registered.</summary>
    public bool IsEmpty => IconLetter is null && LabelKey is null;
}

/// <summary>
/// The per-user registry entries of the file manager for a drive: the per-letter icon
/// (<c>HKCU\Software\Classes\Applications\Explorer.exe\Drives\&lt;letter&gt;\DefaultIcon</c>) and, for network
/// drives, the display label of the UNC name
/// (<c>HKCU\...\Explorer\MountPoints2\##server#share</c>, value <c>_LabelFromReg</c>).
/// </summary>
internal static class ShellRegistrations
{
    /// <summary>The value that marks a drive-icon key as written by this product.</summary>
    public const string OwnerValueName = "DrivioDriveId";

    /// <summary>The value the file manager reads as display label of a network location.</summary>
    public const string LabelValueName = "_LabelFromReg";

    private const string DrivesKey = @"Software\Classes\Applications\Explorer.exe\Drives";
    private const string MountPointsKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2";

    /// <summary>The icon key of a letter below the current user's root.</summary>
    /// <param name="letter">The letter.</param>
    /// <returns>The key path.</returns>
    public static string IconKey(char letter) => $@"{DrivesKey}\{letter}";

    /// <summary>The label key of a UNC name below the current user's root.</summary>
    /// <param name="prefix">The UNC name.</param>
    /// <returns>The key path.</returns>
    public static string LabelKey(UncPrefix prefix) => $@"{MountPointsKey}\##{prefix.Server}#{prefix.Share}";

    /// <summary>Formats an icon reference the way the file manager reads it.</summary>
    /// <param name="icon">The icon.</param>
    /// <returns><c>path,index</c>.</returns>
    public static string FormatIcon(DriveIcon icon) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{icon.ResourcePath},{icon.Index}");

    /// <summary>Registers the icon of a letter.</summary>
    /// <param name="record">The record to extend.</param>
    /// <param name="letter">The letter.</param>
    /// <param name="icon">The icon.</param>
    /// <returns>The extended record.</returns>
    /// <exception cref="IOException">The registry refused the change.</exception>
    public static ShellRegistrationRecord RegisterIcon(ShellRegistrationRecord record, char letter, DriveIcon icon)
    {
        if (!DriveIconFile.IsLocalResource(icon.ResourcePath))
        {
            return record;
        }

        string value = FormatIcon(icon);
        var created = new List<string>();
        string iconKey = IconKey(letter);
        string defaultIconKey = iconKey + @"\DefaultIcon";

        string? previous;
        try
        {
            CreateTracked(defaultIconKey, created);
            using RegistryKey defaultIcon = Registry.CurrentUser.OpenSubKey(defaultIconKey, writable: true)
                ?? throw new IOException("The icon key could not be opened.");
            previous = defaultIcon.GetValue(null) as string;
            defaultIcon.SetValue(null, value, RegistryValueKind.String);

            using RegistryKey letterKey = Registry.CurrentUser.OpenSubKey(iconKey, writable: true)
                ?? throw new IOException("The drive key could not be opened.");
            letterKey.SetValue(OwnerValueName, record.DriveId.ToString("D"), RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new IOException("The icon could not be registered: " + ex.Message, ex);
        }

        return record with
        {
            IconLetter = letter,
            IconValue = value,
            PreviousIconValue = previous,
            CreatedIconKeys = created,
        };
    }

    /// <summary>Registers the display label of a UNC name.</summary>
    /// <param name="record">The record to extend.</param>
    /// <param name="prefix">The UNC name.</param>
    /// <param name="label">The label.</param>
    /// <returns>The extended record.</returns>
    /// <exception cref="IOException">The registry refused the change.</exception>
    public static ShellRegistrationRecord RegisterLabel(ShellRegistrationRecord record, UncPrefix prefix, string label)
    {
        string key = LabelKey(prefix);
        bool existed;
        string? previous = null;
        try
        {
            using (RegistryKey? existing = Registry.CurrentUser.OpenSubKey(key))
            {
                existed = existing is not null;
                previous = existing?.GetValue(LabelValueName) as string;
            }

            using RegistryKey target = Registry.CurrentUser.CreateSubKey(key, writable: true)
                ?? throw new IOException("The label key could not be created.");
            target.SetValue(LabelValueName, label, RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new IOException("The label could not be registered: " + ex.Message, ex);
        }

        return record with
        {
            LabelKey = key,
            LabelValue = label,
            PreviousLabelValue = previous,
            CreatedLabelKey = !existed,
        };
    }

    /// <summary>Reads the current display label of a registered label key.</summary>
    /// <param name="labelKey">The key path.</param>
    /// <returns>The label, or <see langword="null"/> when the value is absent.</returns>
    public static string? ReadLabel(string labelKey)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(labelKey);
        return key?.GetValue(LabelValueName) as string;
    }

    /// <summary>Removes what a record registered and restores what was there before.</summary>
    /// <param name="record">The record.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>A description of each failed step; empty when everything was removed.</returns>
    public static IReadOnlyList<string> Remove(ShellRegistrationRecord record, ILogger logger)
    {
        var failures = new List<string>();
        if (record.IconLetter is { } letter)
            Try(() => RemoveIcon(record, letter), "icon", failures, logger);
        if (record.LabelKey is { } labelKey)
            Try(() => RemoveLabel(record, labelKey), "label", failures, logger);
        return failures;
    }

    private static void RemoveIcon(ShellRegistrationRecord record, char letter)
    {
        string iconKey = IconKey(letter);

        using (RegistryKey? letterKey = Registry.CurrentUser.OpenSubKey(iconKey, writable: true))
        {
            if (letterKey is null)
                return;

            // Only a key that still carries this drive's mark is ours to change.
            if (!string.Equals(letterKey.GetValue(OwnerValueName) as string, record.DriveId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                return;

            using (RegistryKey? defaultIcon = letterKey.OpenSubKey("DefaultIcon", writable: true))
            {
                if (defaultIcon is not null && string.Equals(defaultIcon.GetValue(null) as string, record.IconValue, StringComparison.Ordinal))
                {
                    if (record.PreviousIconValue is { } previous)
                        defaultIcon.SetValue(null, previous, RegistryValueKind.String);
                    else
                        defaultIcon.DeleteValue(string.Empty, throwOnMissingValue: false);
                }
            }

            letterKey.DeleteValue(OwnerValueName, throwOnMissingValue: false);
        }

        // Created keys go innermost first, and only while empty.
        for (int i = record.CreatedIconKeys.Count - 1; i >= 0; i--)
            DeleteIfEmpty(record.CreatedIconKeys[i]);
    }

    private static void RemoveLabel(ShellRegistrationRecord record, string labelKey)
    {
        if (record.CreatedLabelKey)
        {
            Registry.CurrentUser.DeleteSubKeyTree(labelKey, throwOnMissingSubKey: false);
            return;
        }

        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(labelKey, writable: true);
        if (key is null)
            return;

        if (record.PreviousLabelValue is { } previous)
            key.SetValue(LabelValueName, previous, RegistryValueKind.String);
        else
            key.DeleteValue(LabelValueName, throwOnMissingValue: false);
    }

    private static void CreateTracked(string path, List<string> created)
    {
        string[] parts = path.Split('\\');
        string current = string.Empty;
        foreach (string part in parts)
        {
            current = current.Length == 0 ? part : current + "\\" + part;
            using RegistryKey? existing = Registry.CurrentUser.OpenSubKey(current);
            if (existing is not null)
                continue;

            using RegistryKey? made = Registry.CurrentUser.CreateSubKey(current, writable: true)
                ?? throw new IOException("A registry key could not be created.");
            created.Add(current);
        }
    }

    private static void DeleteIfEmpty(string path)
    {
        using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(path))
        {
            if (key is null)
                return;
            if (key.SubKeyCount > 0 || key.ValueCount > 0)
                return;
        }

        Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
    }

    private static void Try(Action action, string what, List<string> failures, ILogger logger)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or ArgumentException)
        {
            Log.RegistrationRemovalFailed(logger, what, ex);
            failures.Add($"The {what} registration could not be removed: {ex.Message}");
        }
    }
}

/// <summary>
/// Watches the display label of a network drive in the current user's settings and reports changes the
/// user made in the file manager. Uses a thread-agnostic registry notification.
/// </summary>
internal sealed class DisplayLabelWatcher : IDisposable
{
    private readonly string _keyPath;
    private readonly Action<string> _changed;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly AutoResetEvent _signal = new(false);
    private RegistryKey? _key;
    private RegisteredWaitHandle? _wait;
    private string? _known;
    private bool _disposed;

    private DisplayLabelWatcher(string keyPath, string? known, Action<string> changed, ILogger logger)
    {
        _keyPath = keyPath;
        _known = known;
        _changed = changed;
        _logger = logger;
    }

    /// <summary>Starts watching a label key.</summary>
    /// <param name="keyPath">The key below the current user's root; it must exist.</param>
    /// <param name="known">The label registered by the mounter (not reported).</param>
    /// <param name="changed">Receives a new label; empty when the user removed it.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>The watcher, or <see langword="null"/> when the key cannot be watched.</returns>
    public static DisplayLabelWatcher? Start(string keyPath, string? known, Action<string> changed, ILogger logger)
    {
        var watcher = new DisplayLabelWatcher(keyPath, known, changed, logger);
        if (!watcher.Arm())
        {
            watcher.Dispose();
            return null;
        }

        watcher._wait = ThreadPool.RegisterWaitForSingleObject(watcher._signal, static (state, _) => ((DisplayLabelWatcher)state!).OnSignal(), watcher, Timeout.Infinite, executeOnlyOnce: false);
        return watcher;
    }

    private bool Arm()
    {
        lock (_gate)
        {
            if (_disposed)
                return false;

            try
            {
                _key ??= Registry.CurrentUser.OpenSubKey(_keyPath, RegistryKeyPermissionCheck.ReadSubTree, System.Security.AccessControl.RegistryRights.Notify | System.Security.AccessControl.RegistryRights.ReadKey);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
            {
                Log.LabelWatchFailed(_logger, ex.Message);
                return false;
            }

            if (_key is null)
                return false;

            int result = NativeMethods.RegNotifyChangeKeyValue(
                _key.Handle,
                watchSubtree: false,
                NativeMethods.REG_NOTIFY_CHANGE_LAST_SET | NativeMethods.REG_NOTIFY_CHANGE_NAME | NativeMethods.REG_NOTIFY_THREAD_AGNOSTIC,
                _signal.SafeWaitHandle,
                asynchronous: true);
            if (result != 0)
            {
                Log.LabelWatchFailed(_logger, $"error {result}");
                return false;
            }

            return true;
        }
    }

    private void OnSignal()
    {
        string? current;
        lock (_gate)
        {
            if (_disposed)
                return;

            try
            {
                current = _key?.GetValue(ShellRegistrations.LabelValueName) as string;
            }
            catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
            {
                Log.LabelWatchFailed(_logger, ex.Message);
                return;
            }
        }

        string reported = current ?? string.Empty;
        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(reported, _known ?? string.Empty, StringComparison.Ordinal);
            if (changed)
                _known = reported;
        }

        if (changed)
        {
            try
            {
                _changed(reported);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.EventHandlerFailed(_logger, "DisplayLabelChanged", ex);
            }
        }

        Arm();
    }

    /// <summary>Records a label the mounter itself wrote, so that it is not reported.</summary>
    /// <param name="label">The label.</param>
    public void SetKnown(string? label)
    {
        lock (_gate)
            _known = label;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _wait?.Unregister(null);
        lock (_gate)
        {
            _key?.Dispose();
            _key = null;
        }

        _signal.Dispose();
    }
}
