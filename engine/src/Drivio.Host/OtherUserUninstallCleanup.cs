using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Drivio.Core.Hosting;

namespace Drivio.Host;

/// <summary>A local Windows profile listed by the profile service.</summary>
internal sealed record CleanupUserProfile(string Sid, string ProfilePath);

/// <summary>The machine operations of the optional other-user purge; tests substitute a private hive and fake profiles.</summary>
internal interface IOtherUserCleanupPlatform
{
    bool IsLocalSystem { get; }
    string ProfilesDirectory { get; }
    IReadOnlyList<CleanupUserProfile> Profiles();
    bool IsLoaded(string sid);
    bool IsOwnedBy(string path, string sid);
    RegistryKey OpenOfflineHive(string path);
    bool RemoveOwnedSparsePackages(IReadOnlyList<string> sids, string installationRoot, Action<string> report);
}

/// <summary>
/// The second, SYSTEM-only half of opt-in uninstall cleanup. Loaded, ambiguous, reparse-point and foreign-owned
/// profiles are left intact. It never follows cache paths stored in another user's settings.
/// </summary>
internal sealed class OtherUserUninstallCleanup
{
    private static readonly string[] OwnFolders =
    [
        AppPathLayout.ConfigFolderName,
        AppPathLayout.SecretsFolderName,
        AppPathLayout.CacheFolderName,
        AppPathLayout.LogsFolderName,
        AppPathLayout.CrashDumpsFolderName,
        AppPathLayout.RuntimeFolderName,
        AppPathLayout.BrowserProfileFolderName,
    ];

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const int MaxPreflightEntries = 100_000;

    private readonly IOtherUserCleanupPlatform _platform;
    private readonly string _installationRoot;
    private readonly Action<string> _report;

    public OtherUserUninstallCleanup(IOtherUserCleanupPlatform platform, string installationRoot, Action<string> report)
    {
        _platform = platform;
        _installationRoot = Path.GetFullPath(installationRoot);
        _report = report;
    }

    public int Run()
    {
        if (!_platform.IsLocalSystem)
        {
            _report("Other-user cleanup requires the LocalSystem installation context.");
            return ExitCodes.MaintenanceFailed;
        }

        IReadOnlyList<CleanupUserProfile> profiles;
        string profilesDirectory;
        try
        {
            profiles = _platform.Profiles();
            profilesDirectory = _platform.ProfilesDirectory;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or Win32Exception)
        {
            _report("Could not enumerate user profiles: " + exception.Message);
            return ExitCodes.MaintenanceFailed;
        }

        bool complete = true;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        foreach (CleanupUserProfile profile in profiles)
        {
            if (!seen.Add(profile.Sid) || !TryProfilePath(profile, profilesDirectory, out string? root))
            {
                complete = false;
                _report("Skipped an invalid or duplicate user profile: " + profile.Sid);
                continue;
            }

            try
            {
                bool cleaned = CleanProfile(profile.Sid, root!);
                complete &= cleaned;
                if (cleaned)
                {
                    candidates.Add(profile.Sid);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or System.Security.SecurityException or Win32Exception or ArgumentException)
            {
                _report("Could not clean user profile " + profile.Sid + ": " + exception.Message);
                complete = false;
            }
        }

        try
        {
            if (candidates.Count > 0)
            {
                var stillSafe = new List<string>();
                foreach (string sid in candidates)
                {
                    if (_platform.IsLoaded(sid))
                    {
                        _report("Skipped shell package removal for a newly loaded user profile " + sid + ".");
                        complete = false;
                    }
                    else
                    {
                        stillSafe.Add(sid);
                    }
                }

                if (stillSafe.Count > 0)
                    complete &= _platform.RemoveOwnedSparsePackages(stillSafe, _installationRoot, _report);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _report("Could not check other-user shell package registrations: " + exception.Message);
            complete = false;
        }

        return complete ? ExitCodes.Success : ExitCodes.MaintenanceFailed;
    }

    private bool CleanProfile(string sid, string root)
    {
        if (_platform.IsLoaded(sid))
        {
            _report("Skipped loaded user profile " + sid + ".");
            return false;
        }

        if (!SafeAncestorChain(root) || !_platform.IsOwnedBy(root, sid))
        {
            _report("Skipped user profile with an unsafe path or owner: " + sid);
            return false;
        }

        string local = Path.Combine(root, "AppData", "Local");
        string dataRoot = Path.Combine(local, AppPathLayout.ProductFolderName);
        string hivePath = Path.Combine(root, "NTUSER.DAT");
        bool complete = true;

        if (File.Exists(hivePath))
        {
            if (IsReparsePoint(hivePath) || !_platform.IsOwnedBy(hivePath, sid))
            {
                _report("Skipped an unsafe user registry hive: " + sid);
                complete = false;
            }
            else
            {
                using RegistryKey hive = _platform.OpenOfflineHive(hivePath);
                if (_platform.IsLoaded(sid))
                {
                    _report("Skipped a user profile loaded during cleanup: " + sid);
                    return false;
                }

                Drivio.Engine.Platform.RegistryAutostartRegistration.RemoveProfileTask(
                    hive, sid, Path.Combine(_installationRoot, "Drivio.App.exe"));
                RemoveOwnedRunEntry(hive);
                complete &= RemoveOwnedShellRegistration(hive);
            }
        }

        if (!Directory.Exists(dataRoot))
        {
            return complete;
        }

        foreach (string path in new[] { Path.Combine(root, "AppData"), local, dataRoot })
        {
            if (!SafeDirectory(path) || !_platform.IsOwnedBy(path, sid))
            {
                _report("Skipped user data with an unsafe path or owner: " + sid);
                return false;
            }
        }

        var folders = new List<string>();
        foreach (string folder in OwnFolders)
        {
            string path = Path.Combine(dataRoot, folder);
            if (!Directory.Exists(path))
            {
                continue;
            }

            if (!PreflightTree(path, sid))
            {
                _report("Skipped user data containing a reparse point or foreign-owned entry: " + sid);
                return false;
            }

            folders.Add(path);
        }

        if (_platform.IsLoaded(sid))
        {
            _report("Skipped user data because the profile became loaded: " + sid);
            return false;
        }

        foreach (string folder in folders)
        {
            // A second check narrows the interval in which another process could replace an entry.
            // Directory.Delete does not recurse through reparse points; live VM validation is still required.
            if (_platform.IsLoaded(sid) || !PreflightTree(folder, sid))
            {
                _report("Skipped user data changed during cleanup: " + sid);
                return false;
            }

            Directory.Delete(folder, recursive: true);
            _report("Removed " + folder);
        }

        if (!Directory.EnumerateFileSystemEntries(dataRoot).Any())
        {
            Directory.Delete(dataRoot);
            _report("Removed " + dataRoot);
        }

        return complete;
    }

    private void RemoveOwnedRunEntry(RegistryKey hive)
    {
        using RegistryKey? run = hive.OpenSubKey(RunKey, writable: true);
        string expected = AutostartContract.BuildCommandLine(Path.Combine(_installationRoot, "Drivio.App.exe"));
        if (run?.GetValue(AutostartContract.RunValueName) is not string command
            || !string.Equals(command, expected, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        run.DeleteValue(AutostartContract.RunValueName, throwOnMissingValue: false);
        using RegistryKey? approved = hive.OpenSubKey(ApprovedKey, writable: true);
        approved?.DeleteValue(AutostartContract.RunValueName, throwOnMissingValue: false);
        _report("Removed an installation-owned start-up entry.");
    }

    private bool RemoveOwnedShellRegistration(RegistryKey hive)
    {
        string dll = Path.Combine(_installationRoot, "shell", "Drivio.ShellExtension.dll");
        string context = ExplorerIntegrationIdentity.ContextMenuHandler.ToString("B").ToUpperInvariant();
        string command = ExplorerIntegrationIdentity.ExplorerCommand.ToString("B").ToUpperInvariant();
        bool complete = true;

        if (OwnedComClass(hive, context, dll, "Drivio shell extension"))
        {
            foreach (string shellClass in new[] { "*", "Directory", @"Directory\Background", "Folder", "Drive", "InternetShortcut" })
            {
                complete &= RemoveHandlerKey(hive,
                    $@"Software\Classes\{shellClass}\shellex\ContextMenuHandlers\{ExplorerIntegrationIdentity.HandlerName}", context);
            }

            foreach (string shellClass in new[] { "Directory", "Folder", "Drive" })
            {
                complete &= RemoveHandlerKey(hive,
                    $@"Software\Classes\{shellClass}\shellex\DragDropHandlers\{ExplorerIntegrationIdentity.HandlerName}", context);
            }

            using RegistryKey? approved = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved", writable: true);
            if (string.Equals(approved?.GetValue(context) as string, "Drivio shell extension", StringComparison.Ordinal))
            {
                approved!.DeleteValue(context, throwOnMissingValue: false);
            }

            hive.DeleteSubKeyTree($@"Software\Classes\CLSID\{context}", throwOnMissingSubKey: false);
            _report("Removed an installation-owned classic File Explorer class.");
        }

        if (OwnedComClass(hive, command, dll, "Drivio Explorer command"))
        {
            hive.DeleteSubKeyTree($@"Software\Classes\CLSID\{command}", throwOnMissingSubKey: false);
            _report("Removed an installation-owned File Explorer command class.");
        }

        return complete;
    }

    private bool RemoveHandlerKey(RegistryKey hive, string path, string classId)
    {
        bool exists;
        bool owned;
        using (RegistryKey? key = hive.OpenSubKey(path, writable: false))
        {
            exists = key is not null;
            owned = key is not null && string.Equals(key.GetValue(null) as string, classId, StringComparison.OrdinalIgnoreCase)
                && key.GetValueNames().Length == 1 && key.GetSubKeyNames().Length == 0;
        }

        if (owned)
        {
            hive.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
        else if (exists)
        {
            _report("Preserved an ambiguous File Explorer handler: " + path);
        }

        return !exists || owned;
    }

    private static bool OwnedComClass(RegistryKey hive, string classId, string dll, string description)
    {
        using RegistryKey? root = hive.OpenSubKey($@"Software\Classes\CLSID\{classId}", writable: false);
        using RegistryKey? server = root?.OpenSubKey("InprocServer32", writable: false);
        return root is not null && server is not null
            && string.Equals(root.GetValue(null) as string, description, StringComparison.Ordinal)
            && string.Equals(server.GetValue(null) as string, dll, StringComparison.OrdinalIgnoreCase)
            && string.Equals(server.GetValue("ThreadingModel") as string, "Apartment", StringComparison.Ordinal)
            && root.GetValueNames().Length == 1
            && root.GetSubKeyNames() is ["InprocServer32"]
            && server.GetValueNames().Length == 2
            && server.GetSubKeyNames().Length == 0;
    }

    private bool PreflightTree(string root, string sid)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        int count = 0;
        while (pending.TryPop(out string? path))
        {
            if (++count > MaxPreflightEntries || IsReparsePoint(path) || !_platform.IsOwnedBy(path, sid))
            {
                return false;
            }

            if (Directory.Exists(path))
            {
                foreach (string child in Directory.EnumerateFileSystemEntries(path))
                {
                    pending.Push(child);
                }
            }
        }

        return true;
    }

    private static bool IsUserSid(string sid) => System.Text.RegularExpressions.Regex.IsMatch(
        sid, @"^S-1-5-21-(?:\d+-){3}\d+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool TryProfilePath(CleanupUserProfile profile, string profilesDirectory, out string? root)
    {
        root = null;
        if (!IsUserSid(profile.Sid) || string.IsNullOrWhiteSpace(profile.ProfilePath))
        {
            return false;
        }

        try
        {
            string expanded = Environment.ExpandEnvironmentVariables(profile.ProfilePath);
            if (expanded.Contains('%') || expanded.StartsWith(@"\\", StringComparison.Ordinal)
                || !Path.IsPathFullyQualified(expanded))
            {
                return false;
            }

            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profilesDirectory));
            string? volume = Path.GetPathRoot(root);
            return volume is not null && volume.Length == 3 && volume[1] == ':'
                && !string.Equals(root, volume, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetDirectoryName(root), parent, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool SafeDirectory(string path) => Directory.Exists(path) && !IsReparsePoint(path);

    private static bool SafeAncestorChain(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (!SafeDirectory(current))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}

/// <summary>Windows profile service, ACL and private-hive implementation. Used only by the MSI's SYSTEM action.</summary>
internal sealed class WindowsOtherUserCleanupPlatform : IOtherUserCleanupPlatform
{
    private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    public bool IsLocalSystem => WindowsIdentity.GetCurrent().User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;

    public string ProfilesDirectory
    {
        get
        {
            uint size = 0;
            GetProfilesDirectory(null, ref size);
            if (size is 0 or > 32768)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The Windows profiles directory is unavailable.");
            }

            var buffer = new char[checked((int)size)];
            if (!GetProfilesDirectory(buffer, ref size))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The Windows profiles directory is unavailable.");
            }

            int end = Array.IndexOf(buffer, '\0');
            if (end < 0)
            {
                throw new IOException("The Windows profiles directory is malformed.");
            }

            return new string(buffer, 0, end);
        }
    }

    public IReadOnlyList<CleanupUserProfile> Profiles()
    {
        var result = new List<CleanupUserProfile>();
        using RegistryKey? list = Registry.LocalMachine.OpenSubKey(ProfileListKey, writable: false);
        if (list is null)
        {
            throw new IOException("The Windows profile list is unavailable.");
        }

        foreach (string sid in list.GetSubKeyNames())
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(sid, @"^S-1-5-21-(?:\d+-){3}\d+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            {
                continue;
            }

            using RegistryKey? profile = list.OpenSubKey(sid, writable: false);
            if (profile?.GetValue("ProfileImagePath") is string path)
            {
                result.Add(new CleanupUserProfile(sid, path));
            }
        }

        return result;
    }

    public bool IsLoaded(string sid)
    {
        using RegistryKey? hive = Registry.Users.OpenSubKey(sid, writable: false);
        return hive is not null;
    }

    public bool IsOwnedBy(string path, string sid)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        FileSystemSecurity security = info is DirectoryInfo directory
            ? directory.GetAccessControl(AccessControlSections.Owner)
            : ((FileInfo)info).GetAccessControl(AccessControlSections.Owner);
        return security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner
            && string.Equals(owner.Value, sid, StringComparison.OrdinalIgnoreCase);
    }

    public RegistryKey OpenOfflineHive(string path)
    {
        const int KeyAllAccess = 0xF003F;
        int result = RegLoadAppKey(path, out nint handle, KeyAllAccess, 0, 0);
        if (result != 0)
        {
            throw new Win32Exception(result, "The offline user registry hive could not be opened.");
        }

        var safe = new SafeRegistryHandle(handle, ownsHandle: true);
        try
        {
            return RegistryKey.FromHandle(safe);
        }
        catch
        {
            safe.Dispose();
            throw;
        }
    }

    public bool RemoveOwnedSparsePackages(IReadOnlyList<string> sids, string installationRoot, Action<string> report) =>
        SparsePackageRegistration.RemoveOwnedPackagesForUsers(sids, installationRoot, report, IsLoaded);

    [DllImport("advapi32.dll", EntryPoint = "RegLoadAppKeyW", CharSet = CharSet.Unicode)]
    private static extern int RegLoadAppKey(string file, out nint key, int desired, int options, int reserved);

    [DllImport("userenv.dll", EntryPoint = "GetProfilesDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProfilesDirectory([Out] char[]? buffer, ref uint size);
}
