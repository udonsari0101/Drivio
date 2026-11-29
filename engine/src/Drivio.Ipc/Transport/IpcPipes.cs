using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Drivio.Ipc.Transport;

/// <summary>
/// Creates and checks the named pipes of the channels that are open to the current Windows user only (the
/// control channel and the shell channel).
/// </summary>
/// <remarks>
/// <para><b>Access.</b> The security descriptor of such a pipe grants full control to the security identifier
/// of the current Windows user and to nobody else, denies every network logon (also of the same user), and
/// names that user as the owner. Another Windows user of the same machine - also an administrator - cannot
/// open the pipe through its discretionary access list; a client on another machine cannot open it at
/// all.</para>
/// <para><b>Server identity.</b> A client checks after connecting that the pipe it reached belongs to its own
/// Windows user (<see cref="IsOwnedByCurrentUser"/>), so that a pipe of the same name created by somebody
/// else first is never mistaken for the engine.</para>
/// <para><b>Further users.</b> A server that serves another Windows user - the machine-wide service serving the
/// shell pipes of an owner's public drives, whose File Explorer runs in the owner's logon session - names that
/// user's security identifier (<see cref="CreateCurrentUserAnd"/>): the user gets the rights a client needs to
/// open the pipe and exchange frames (<see cref="ClientAccessRights"/>), not the right to create instances
/// of it or change its descriptor; network logons stay denied.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public static class IpcPipeSecurity
{
    /// <summary>The pipe buffer sizes the product uses in both directions: 64 KiB. Larger frames are written in several pieces.</summary>
    public const int PipeBufferBytes = 64 * 1024;

    /// <summary>The security identifier of the Windows user this process runs as.</summary>
    /// <returns>The user's security identifier.</returns>
    /// <exception cref="InvalidOperationException">The process token has no user (cannot happen for an ordinary process).</exception>
    public static SecurityIdentifier GetCurrentUserSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("The process token names no user.");
    }

    /// <summary>
    /// The rights a further user of a pipe gets (<see cref="CreateCurrentUserAnd"/>): read and write data and
    /// attributes, read the descriptor, wait on the handle - what a duplex client connection needs. Not the right
    /// to create instances of the pipe, to change its descriptor or to take it over.
    /// </summary>
    public const PipeAccessRights ClientAccessRights = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;

    /// <summary>Builds the security descriptor of a current-user pipe as described for the type.</summary>
    /// <returns>A new descriptor.</returns>
    public static PipeSecurity CreateCurrentUserOnly() => CreateCurrentUserAnd([]);

    /// <summary>
    /// Builds the descriptor of a pipe that the current Windows user owns and controls and that further users
    /// may open as clients (<see cref="ClientAccessRights"/>); every network logon is denied.
    /// </summary>
    /// <param name="clients">The security identifiers of the further users; must not be <see langword="null"/>. The current user and duplicates are ignored.</param>
    /// <returns>A new descriptor.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="clients"/> or one of its entries is <see langword="null"/>.</exception>
    public static PipeSecurity CreateCurrentUserAnd(IEnumerable<SecurityIdentifier> clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        SecurityIdentifier user = GetCurrentUserSid();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        var added = new HashSet<SecurityIdentifier> { user };
        foreach (SecurityIdentifier client in clients)
        {
            ArgumentNullException.ThrowIfNull(client, nameof(clients));
            if (added.Add(client))
            {
                security.AddAccessRule(new PipeAccessRule(client, ClientAccessRights, AccessControlType.Allow));
            }
        }

        security.SetOwner(user);
        return security;
    }

    /// <summary>
    /// Creates one listening instance of a current-user pipe: byte mode, duplex, asynchronous, any number of
    /// instances, with the security descriptor of <see cref="CreateCurrentUserOnly"/>.
    /// </summary>
    /// <param name="pipeName">The pipe name without <see cref="IpcProtocol.PipePathPrefix"/>; must not be <see langword="null"/> or empty.</param>
    /// <returns>The server stream, waiting for a connection.</returns>
    /// <exception cref="ArgumentException"><paramref name="pipeName"/> is <see langword="null"/>, empty or not a valid pipe name.</exception>
    /// <exception cref="UnauthorizedAccessException">A pipe of that name exists and this user may not add an instance to it.</exception>
    /// <exception cref="IOException">The pipe could not be created.</exception>
    public static NamedPipeServerStream CreateServerInstance(string pipeName) => CreateServerInstance(pipeName, CreateCurrentUserOnly());

    /// <summary>
    /// Creates one listening instance of a pipe with a given descriptor - one of <see cref="CreateCurrentUserOnly"/>
    /// or <see cref="CreateCurrentUserAnd"/>: byte mode, duplex, asynchronous, any number of instances.
    /// </summary>
    /// <param name="pipeName">The pipe name without <see cref="IpcProtocol.PipePathPrefix"/>; must not be <see langword="null"/> or empty.</param>
    /// <param name="security">The descriptor; must not be <see langword="null"/>.</param>
    /// <returns>The server stream, waiting for a connection.</returns>
    /// <exception cref="ArgumentException"><paramref name="pipeName"/> is <see langword="null"/>, empty or not a valid pipe name.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="security"/> is <see langword="null"/>.</exception>
    /// <exception cref="UnauthorizedAccessException">A pipe of that name exists and this user may not add an instance to it.</exception>
    /// <exception cref="IOException">The pipe could not be created.</exception>
    public static NamedPipeServerStream CreateServerInstance(string pipeName, PipeSecurity security)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        ArgumentNullException.ThrowIfNull(security);
        if (!Drivio.Core.Hosting.InstanceNames.IsValidPipeName(pipeName))
        {
            throw new ArgumentException("The pipe name is not valid.", nameof(pipeName));
        }

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            PipeBufferBytes,
            PipeBufferBytes,
            security);
    }

    /// <summary>Tells whether the owner of a connected pipe is the current Windows user.</summary>
    /// <param name="pipe">A connected pipe stream; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the pipe's owner is the user of this process (or the default owner of its token).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="pipe"/> is <see langword="null"/>.</exception>
    public static bool IsOwnedByCurrentUser(PipeStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        PipeSecurity security = pipe.GetAccessControl();
        IdentityReference? owner = security.GetOwner(typeof(SecurityIdentifier));
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return owner is not null && (owner.Equals(identity.User) || owner.Equals(identity.Owner));
    }
}

/// <summary>The control pipe name of the current Windows user and session (<see cref="IpcProtocol.GetControlPipeName"/>).</summary>
[SupportedOSPlatform("windows")]
public static class ControlPipeName
{
    /// <summary>The name of the control pipe an engine of this user, session and instance serves.</summary>
    /// <param name="instance">The instance name (<c>--instance</c>); <see langword="null"/> for the default instance.</param>
    /// <returns>The pipe name without <see cref="IpcProtocol.PipePathPrefix"/>.</returns>
    public static string ForCurrentUser(string? instance = null)
    {
        using var process = Process.GetCurrentProcess();
        return IpcProtocol.GetControlPipeName(IpcPipeSecurity.GetCurrentUserSid().Value, process.SessionId, instance);
    }

    /// <summary>The Windows session this process runs in.</summary>
    /// <returns>The session id.</returns>
    public static int GetCurrentSessionId()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }
}
