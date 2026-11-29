using Drivio.Ipc;

namespace Drivio.Service.Security;

/// <summary>What the authorisation rules decided about one request.</summary>
public enum AuthorizationDecision
{
    /// <summary>The request may run.</summary>
    Allowed = 0,

    /// <summary>The caller may not use the service at all (not an interactive user, the operating system or an administrator).</summary>
    CallerNotAdmitted = 1,

    /// <summary>The method is not one the service answers.</summary>
    UnknownMethod = 2,

    /// <summary>The request concerns a drive the caller neither owns nor may manage.</summary>
    NotOwner = 3,
}

/// <summary>
/// The authorisation rules of the service channel. Pure: they work on the caller as the connection
/// identified it, the method, and the owner of the drive concerned.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Admitted callers: interactive users, administrators and the operating system. A token without the
/// interactive group (a network logon, a service account) is refused, even when the pipe's descriptor
/// would let it in.</description></item>
/// <item><description>Only the documented methods are served: those of <see cref="ServiceMethods.All"/> and
/// <see cref="ServiceMethods.Forwarded"/>.</description></item>
/// <item><description>Methods about one drive of the list (change, remove, connect, disconnect, cancel, shares, the
/// open-files question, and every forwarded method) are allowed to the drive's owner and to callers who may
/// manage any drive. Registering a new drive is allowed to every admitted caller, who becomes its owner.</description></item>
/// <item><description>Reading the status and the list, handing over one's own settings, defining letters in one's own
/// logon sessions and answering one's own interactions are allowed to every admitted caller; the handlers
/// limit them to the caller's own data.</description></item>
/// </list>
/// </remarks>
public static class ServiceAuthorization
{
    /// <summary>Tells whether a caller may use the service at all.</summary>
    /// <param name="caller">The caller; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for interactive users, administrators and the operating system.</returns>
    public static bool IsAdmitted(ServiceCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.IsInteractive || caller.IsAdministrator || caller.IsSystem;
    }

    /// <summary>Tells whether a method is about one existing drive of the list, so that ownership must be checked.</summary>
    /// <param name="method">The method; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for the drive-scoped methods.</returns>
    public static bool IsDriveScoped(IpcMethod method)
    {
        ArgumentNullException.ThrowIfNull(method);
        return ReferenceEquals(method, ServiceMethods.RemoveDrive)
            || ReferenceEquals(method, ServiceMethods.ConnectDrive)
            || ReferenceEquals(method, ServiceMethods.DisconnectDrive)
            || ReferenceEquals(method, ServiceMethods.CancelDrive)
            || ReferenceEquals(method, ServiceMethods.CanDisconnect)
            || ReferenceEquals(method, ServiceMethods.CreateLanShare)
            || ReferenceEquals(method, ServiceMethods.RemoveLanShare)
            || ServiceMethods.Forwarded.Contains(method);
    }

    /// <summary>Decides about a request.</summary>
    /// <param name="caller">The caller; must not be <see langword="null"/>.</param>
    /// <param name="method">The method; <see langword="null"/> when the name named no method of the service.</param>
    /// <param name="driveOwnerSid">
    /// For a drive-scoped method (and for replacing an existing drive): the owner of the drive concerned;
    /// <see langword="null"/> when the request concerns no existing drive.
    /// </param>
    /// <returns>The decision.</returns>
    public static AuthorizationDecision Decide(ServiceCaller caller, IpcMethod? method, string? driveOwnerSid)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!IsAdmitted(caller))
        {
            return AuthorizationDecision.CallerNotAdmitted;
        }

        if (method is null || ServiceMethods.Find(method.Name) is not { } known || !ReferenceEquals(known, method))
        {
            return AuthorizationDecision.UnknownMethod;
        }

        if (driveOwnerSid is null)
        {
            return AuthorizationDecision.Allowed;
        }

        return MayManage(caller, driveOwnerSid) ? AuthorizationDecision.Allowed : AuthorizationDecision.NotOwner;
    }

    /// <summary>Tells whether a caller may change, connect, disconnect or remove a drive.</summary>
    /// <param name="caller">The caller; must not be <see langword="null"/>.</param>
    /// <param name="ownerSid">The drive's owner; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for the owner, administrators and the operating system.</returns>
    public static bool MayManage(ServiceCaller caller, string ownerSid)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(ownerSid);
        return caller.MayManageAnyDrive || string.Equals(caller.UserSid, ownerSid, StringComparison.OrdinalIgnoreCase);
    }
}
