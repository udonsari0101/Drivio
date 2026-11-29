using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;

namespace Drivio.Engine.Platform;

/// <summary>
/// Folders that belong to the current Windows user alone: the configuration, the secrets and the cache
/// root. A folder created here carries an access list that grants the current user full control and nobody
/// else, and does not inherit from its parent; another standard user cannot list or open it.
/// </summary>
/// <remarks>
/// Only folders this class creates get the access list; a folder that already exists is left as it is, so
/// that a folder the user chose for the cache keeps the rights the user gave it. Thread-safe.
/// </remarks>
public static class PrivateDirectory
{
    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OtherAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>Creates a folder, and the missing folders above it, restricted to the current Windows user.</summary>
    /// <param name="path">The absolute path of the folder; must not be <see langword="null"/>.</param>
    /// <returns>The folder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is <see langword="null"/>.</exception>
    /// <exception cref="IOException">The folder could not be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The user may not create the folder.</exception>
    public static DirectoryInfo EnsureExists(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var directory = new DirectoryInfo(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows())
        {
            return Directory.CreateDirectory(directory.FullName, PrivateMode);
        }

        if (directory.Exists)
        {
            return directory;
        }

        // Create from the top so that every folder this call creates gets the restricted list.
        var missing = new Stack<DirectoryInfo>();
        for (DirectoryInfo? current = directory; current is not null && !current.Exists; current = current.Parent)
        {
            missing.Push(current);
        }

        DirectorySecurity security = CreateSecurity();
        while (missing.Count > 0)
        {
            DirectoryInfo next = missing.Pop();
            try
            {
                next.Create(security);
            }
            catch (IOException) when (Directory.Exists(next.FullName))
            {
                // Created by another thread or process in the meantime; its creator restricted it.
            }
        }

        directory.Refresh();
        return directory;
    }

    /// <summary>
    /// Tells whether a folder's access list is the one <see cref="EnsureExists"/> gives: protected from
    /// inheritance, with access rules for the current Windows user only.
    /// </summary>
    /// <param name="path">The folder.</param>
    /// <returns><see langword="true"/> when the folder exists and only the current user has access rules.</returns>
    public static bool IsRestrictedToCurrentUser(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Directory.Exists(path))
        {
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            return new DirectoryInfo(path).LinkTarget is null && (File.GetUnixFileMode(path) & OtherAccess) == 0;
        }

        DirectorySecurity security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        if (!security.AreAccessRulesProtected)
        {
            return false;
        }

        SecurityIdentifier user = GetCurrentUser();
        AuthorizationRuleCollection rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (rules.Count == 0)
        {
            return false;
        }

        foreach (FileSystemAccessRule rule in rules)
        {
            if (!user.Equals(rule.IdentityReference))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Switches on the Windows file encryption (EFS) for a folder, so that files created in it are encrypted
    /// for the current user. Windows editions without the facility answer <see langword="false"/>.
    /// </summary>
    /// <param name="path">The folder; must exist.</param>
    /// <param name="logger">Receives the reason when encryption is not possible; may be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the folder is now marked for encryption.</returns>
    public static bool TryEnableEncryption(string path, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            File.Encrypt(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
            logger?.LogInformation(exception, "File encryption is not available for the cache folder; it stays unencrypted.");
            return false;
        }
    }

    /// <summary>The access list of a private folder: full control for the current user, inherited by everything below, nothing from above.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static DirectorySecurity CreateSecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            GetCurrentUser(),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static SecurityIdentifier GetCurrentUser()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("The current Windows account has no security identifier.");
    }
}
