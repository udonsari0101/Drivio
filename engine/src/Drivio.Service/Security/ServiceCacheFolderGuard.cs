using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Drivio.Service.Security;

/// <summary>Checks whether a caller-selected folder can safely hold machine-service cache content.</summary>
public interface IServiceCacheFolderGuard
{
    /// <summary>Returns true for a fixed NTFS directory private to administrators and SYSTEM whose path cannot be replaced by a standard user.</summary>
    /// <param name="path">The absolute folder requested by the drive owner.</param>
    /// <returns>Whether the service may put cache content there.</returns>
    bool IsTrusted(string path);
}

/// <summary>Requires an administrator-prepared, non-reparse NTFS folder that ordinary users cannot write or replace.</summary>
[SupportedOSPlatform("windows")]
public sealed class SecureServiceCacheFolderGuard : IServiceCacheFolderGuard
{
    /// <inheritdoc />
    public bool IsTrusted(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            if (root is null || !Directory.Exists(full))
            {
                return false;
            }

            if (full.Length > root.Length)
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool leaf = true;
            for (DirectoryInfo? directory = new(full); directory is not null; directory = directory.Parent)
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 || !TrustedAcl(directory, leaf))
                {
                    return false;
                }

                leaf = false;
            }

            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException
            or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool TrustedAcl(DirectoryInfo directory, bool leaf)
    {
        DirectorySecurity security = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !TrustedOwner(owner, leaf))
        {
            return false;
        }

        // Windows grants Users folder creation in C:\ProgramData. That does not let them replace the already
        // protected Drivio child. On an ancestor, only deletion or ACL control of that ancestor matters.
        const FileSystemRights Replace = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x10000000;
        // The cache may contain private file contents, so the selected folder also disallows ordinary read
        // grants, whereas ancestors need only be protected against replacing a path component.
        const FileSystemRights LeafAccess = FileSystemRights.FullControl
            | (FileSystemRights)0x10000000 | (FileSystemRights)0x20000000
            | (FileSystemRights)0x40000000 | (FileSystemRights)unchecked((int)0x80000000);
        foreach (AuthorizationRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule is FileSystemAccessRule { AccessControlType: AccessControlType.Allow } access
                && (access.PropagationFlags & PropagationFlags.InheritOnly) == 0
                && (access.FileSystemRights & (leaf ? LeafAccess : Replace)) != 0
                && (access.IdentityReference is not SecurityIdentifier sid || !Trusted(sid)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Trusted(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid);

    private static bool TrustedOwner(SecurityIdentifier sid, bool leaf) => Trusted(sid)
        || !leaf && string.Equals(sid.Value,
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", StringComparison.Ordinal);
}
