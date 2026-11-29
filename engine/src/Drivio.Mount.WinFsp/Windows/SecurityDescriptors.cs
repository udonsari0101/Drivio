using System.Security.AccessControl;
using System.Security.Principal;
using Drivio.Core.FileSystem;

namespace Drivio.Mount.WinFsp.Windows;

/// <summary>The security descriptors of a mount: the fixed one served for every item, and the mount point's.</summary>
internal static class SecurityDescriptors
{
    /// <summary>Modify rights (read, write, execute, delete) as an access mask: <c>FILE_GENERIC_READ | FILE_GENERIC_WRITE | FILE_GENERIC_EXECUTE | DELETE</c>.</summary>
    private const string ModifyMask = "0x1301bf";

    /// <summary>
    /// Builds the standard descriptor text: owned by the drive's owner, full control for the owner, the
    /// operating system and the local administrators group, and - for public mounts - modify rights for
    /// authenticated users.
    /// </summary>
    /// <param name="ownerSid">The owner's SID text.</param>
    /// <param name="scope">The mount's scope.</param>
    /// <returns>SDDL text.</returns>
    public static string BuildStandardSddl(string ownerSid, MountScope scope)
    {
        string sddl = $"O:{ownerSid}G:{ownerSid}D:P(A;;FA;;;{ownerSid})(A;;FA;;;SY)(A;;FA;;;BA)";
        return scope == MountScope.Public ? sddl + $"(A;;{ModifyMask};;;AU)" : sddl;
    }

    /// <summary>The SID text of the user the process runs as.</summary>
    /// <returns>The SID text.</returns>
    public static string CurrentUserSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("The process token has no user SID.");
    }

    /// <summary>Converts SDDL text into a self-relative binary descriptor.</summary>
    /// <param name="sddl">The text.</param>
    /// <param name="descriptor">The binary form when the method returns <see langword="true"/>.</param>
    /// <param name="problem">Why the text was refused, otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the text is a valid descriptor.</returns>
    public static bool TryConvert(string sddl, out byte[] descriptor, out string? problem)
    {
        try
        {
            var raw = new RawSecurityDescriptor(sddl);
            descriptor = new byte[raw.BinaryLength];
            raw.GetBinaryForm(descriptor, 0);
            problem = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IdentityNotMappedException or OverflowException)
        {
            descriptor = [];
            problem = ex.Message;
            return false;
        }
    }

    /// <summary>Converts a binary descriptor back to SDDL text (tests, logs).</summary>
    /// <param name="descriptor">The binary form.</param>
    /// <returns>The text.</returns>
    public static string ToSddl(byte[] descriptor) =>
        new RawSecurityDescriptor(descriptor, 0).GetSddlForm(AccessControlSections.All);
}
