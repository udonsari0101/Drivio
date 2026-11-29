using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Drivio.Core.Hosting;

namespace Drivio.Service.Security;

/// <summary>
/// The security descriptors of what the service creates: its pipe and its machine-wide data folder.
/// </summary>
public static class ServiceAccessControl
{
    /// <summary>The pipe buffer sizes: 64 KiB in both directions.</summary>
    public const int PipeBufferBytes = 64 * 1024;

    /// <summary>
    /// The rights an interactive user gets on the service pipe: read and write data, read attributes and the
    /// security descriptor. Not the right to create pipe instances, so that nobody but the service can serve
    /// the pipe's name and receive another caller's request.
    /// </summary>
    public const PipeAccessRights ClientRights =
        PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes
        | PipeAccessRights.ReadExtendedAttributes | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Interactive = new(WellKnownSidType.InteractiveSid, null);
    private static readonly SecurityIdentifier Network = new(WellKnownSidType.NetworkSid, null);

    /// <summary>
    /// Builds the descriptor of the service pipe: no network logon (deny), full control for the operating
    /// system, the administrators and the service's own account, <see cref="ClientRights"/> for interactive
    /// users, owner the service's account. Inherited entries are not used.
    /// </summary>
    /// <param name="serviceAccount">The account the service runs as (Local System for the real service).</param>
    /// <returns>A new descriptor.</returns>
    public static PipeSecurity CreatePipeSecurity(SecurityIdentifier serviceAccount)
    {
        ArgumentNullException.ThrowIfNull(serviceAccount);
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(Network, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(LocalSystem, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(Administrators, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (!serviceAccount.Equals(LocalSystem) && !serviceAccount.Equals(Administrators))
        {
            security.AddAccessRule(new PipeAccessRule(serviceAccount, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(Interactive, ClientRights, AccessControlType.Allow));
        security.SetOwner(serviceAccount);
        return security;
    }

    /// <summary>
    /// Creates one listening instance of the service pipe: byte mode, duplex, asynchronous, the descriptor of
    /// <see cref="CreatePipeSecurity"/>. The first instance is created with "first instance" so that the
    /// service fails loudly instead of joining a pipe of the same name somebody else created first.
    /// </summary>
    /// <param name="pipeName">The pipe name without the <c>\\.\pipe\</c> prefix.</param>
    /// <param name="first">True for the first instance of the service's run.</param>
    /// <param name="maxInstances">The largest number of instances (the client limit).</param>
    /// <returns>The server stream, waiting for a connection.</returns>
    /// <exception cref="ArgumentException">The pipe name is not valid.</exception>
    /// <exception cref="UnauthorizedAccessException">The name is taken by a pipe the service may not join.</exception>
    /// <exception cref="IOException">The pipe could not be created.</exception>
    public static NamedPipeServerStream CreatePipeInstance(string pipeName, bool first, int maxInstances)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        if (!InstanceNames.IsValidPipeName(pipeName))
        {
            throw new ArgumentException("The pipe name is not valid.", nameof(pipeName));
        }

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier account = identity.User ?? throw new InvalidOperationException("The service's token names no user.");
        PipeOptions options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            Math.Clamp(maxInstances, 1, 254),
            PipeTransmissionMode.Byte,
            options,
            PipeBufferBytes,
            PipeBufferBytes,
            CreatePipeSecurity(account));
    }

    /// <summary>
    /// Builds the descriptor of the machine-wide data folder: full control for the operating system and the
    /// administrators, inherited by everything below, nothing for anybody else; owner the administrators.
    /// </summary>
    /// <returns>A new descriptor.</returns>
    public static DirectorySecurity CreateDataDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(Administrators);
        return security;
    }
}

/// <summary>Makes a folder private to the operating system and the administrators.</summary>
public interface IDataDirectoryGuard
{
    /// <summary>Creates the folder when it is missing and applies the protected descriptor to it.</summary>
    /// <param name="path">The folder.</param>
    void Secure(string path);
}

/// <summary>Applies <see cref="ServiceAccessControl.CreateDataDirectorySecurity"/>; used by the real service only.</summary>
public sealed class AclDataDirectoryGuard : IDataDirectoryGuard
{
    /// <inheritdoc />
    public void Secure(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            directory.Create(ServiceAccessControl.CreateDataDirectorySecurity());
        }
        else
        {
            directory.SetAccessControl(ServiceAccessControl.CreateDataDirectorySecurity());
        }
    }
}

/// <summary>Only creates the folder; for a service run in a console against a private test folder.</summary>
public sealed class PlainDataDirectoryGuard : IDataDirectoryGuard
{
    /// <inheritdoc />
    public void Secure(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Directory.CreateDirectory(path);
    }
}
