using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Drivio.Service.Interop;

namespace Drivio.Service.Security;

/// <summary>
/// Who is calling the service, as read from the token of the pipe connection - never from what the caller
/// says about itself.
/// </summary>
/// <param name="UserSid">The caller's Windows user (security identifier in text form).</param>
/// <param name="SessionId">The Windows session of the caller's token.</param>
/// <param name="LogonId">The logon session (authentication id) of the caller's token: tells the standard and the elevated logon session of the same user apart.</param>
/// <param name="ProcessId">The process at the client end of the pipe.</param>
/// <param name="IsAdministrator">True when the token is an administrator's token in force (elevated): the built-in administrators group is enabled, not deny-only.</param>
/// <param name="IsElevated">True when the token is the elevated one of its user.</param>
/// <param name="IsInteractive">True when the token carries the interactive logon group.</param>
/// <param name="IsSystem">True when the caller runs as the operating system (Local System).</param>
public sealed record ServiceCaller(
    string UserSid,
    int SessionId,
    long LogonId,
    int ProcessId,
    bool IsAdministrator,
    bool IsElevated,
    bool IsInteractive,
    bool IsSystem)
{
    /// <summary>True when the caller may manage drives it does not own: administrators and the operating system.</summary>
    public bool MayManageAnyDrive => IsAdministrator || IsSystem;

    /// <summary>Returns a description without the user, for the log.</summary>
    /// <returns>Session, process and rights.</returns>
    public override string ToString() =>
        $"caller (session {SessionId}, process {ProcessId}, {(IsSystem ? "system" : IsAdministrator ? "administrator" : "user")})";
}

/// <summary>Finds out who is at the client end of a service pipe.</summary>
public interface ICallerIdentityResolver
{
    /// <summary>Identifies the caller of a connected pipe. Called after the first frame was read.</summary>
    /// <param name="pipe">The server end of the pipe.</param>
    /// <returns>The caller, or <see langword="null"/> when the token cannot be read (the connection is then refused).</returns>
    ServiceCaller? Resolve(NamedPipeServerStream pipe);
}

/// <summary>
/// Reads the caller from the pipe client's token: impersonates the client for the duration of one
/// synchronous block (identification level is enough), reads user, groups, session, logon session and
/// elevation from the thread token, and reverts.
/// </summary>
public sealed class PipeCallerIdentityResolver : ICallerIdentityResolver
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Interactive = new(WellKnownSidType.InteractiveSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    /// <inheritdoc />
    public ServiceCaller? Resolve(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        if (!NativeMethods.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint processId))
        {
            return null;
        }

        SafeAccessTokenHandle? token = null;
        try
        {
            if (!NativeMethods.ImpersonateNamedPipeClient(pipe.SafePipeHandle))
            {
                return null;
            }

            try
            {
                if (!NativeMethods.OpenThreadToken(NativeMethods.GetCurrentThread(), NativeMethods.TokenQuery, openAsSelf: true, out token))
                {
                    token?.Dispose();
                    token = null;
                }
            }
            finally
            {
                // A thread of the pool must never go on running as the caller.
                if (!NativeMethods.RevertToSelf())
                {
                    Environment.FailFast("The service could not stop impersonating a pipe client.");
                }
            }

            return token is null ? null : Read(token, (int)processId);
        }
        finally
        {
            token?.Dispose();
        }
    }

    /// <summary>Reads the caller's facts from a token.</summary>
    /// <param name="token">A token opened for query.</param>
    /// <param name="processId">The client process.</param>
    /// <returns>The caller, or <see langword="null"/> when the token cannot be read.</returns>
    internal static ServiceCaller? Read(SafeAccessTokenHandle token, int processId)
    {
        SecurityIdentifier? user = TokenReader.ReadUser(token);
        if (user is null)
        {
            return null;
        }

        bool administrator = false;
        bool interactive = false;
        foreach ((SecurityIdentifier sid, uint attributes) in TokenReader.ReadGroups(token))
        {
            bool enabled = (attributes & NativeMethods.SeGroupEnabled) != 0 && (attributes & NativeMethods.SeGroupUseForDenyOnly) == 0;
            if (enabled && sid.Equals(Administrators))
            {
                administrator = true;
            }
            else if (enabled && sid.Equals(Interactive))
            {
                interactive = true;
            }
        }

        return new ServiceCaller(
            user.Value,
            TokenReader.ReadInt32(token, NativeMethods.TokenSessionIdClass) ?? -1,
            TokenReader.ReadLogonId(token) ?? 0,
            processId,
            administrator,
            TokenReader.ReadInt32(token, NativeMethods.TokenElevationClass) is > 0,
            interactive,
            user.Equals(LocalSystem));
    }
}

/// <summary>Reads members of an access token.</summary>
internal static class TokenReader
{
    /// <summary>Reads the token's user.</summary>
    public static SecurityIdentifier? ReadUser(SafeAccessTokenHandle token)
    {
        using Buffer buffer = Query(token, NativeMethods.TokenUserClass);
        return buffer.IsEmpty ? null : new SecurityIdentifier(Marshal.ReadIntPtr(buffer.Pointer));
    }

    /// <summary>Reads the token's groups with their attributes.</summary>
    public static IReadOnlyList<(SecurityIdentifier Sid, uint Attributes)> ReadGroups(SafeAccessTokenHandle token)
    {
        using Buffer buffer = Query(token, NativeMethods.TokenGroupsClass);
        if (buffer.IsEmpty)
        {
            return [];
        }

        int count = Marshal.ReadInt32(buffer.Pointer);
        int entrySize = IntPtr.Size * 2;
        IntPtr first = buffer.Pointer + IntPtr.Size;
        var groups = new List<(SecurityIdentifier, uint)>(count);
        for (int index = 0; index < count; index++)
        {
            IntPtr entry = first + (index * entrySize);
            IntPtr sid = Marshal.ReadIntPtr(entry);
            uint attributes = (uint)Marshal.ReadInt32(entry + IntPtr.Size);
            groups.Add((new SecurityIdentifier(sid), attributes));
        }

        return groups;
    }

    /// <summary>Reads a 32-bit member (session id, elevation, elevation type).</summary>
    public static int? ReadInt32(SafeAccessTokenHandle token, int informationClass)
    {
        using Buffer buffer = Query(token, informationClass);
        return buffer.IsEmpty ? null : Marshal.ReadInt32(buffer.Pointer);
    }

    /// <summary>Reads the authentication id (logon session) of the token.</summary>
    public static long? ReadLogonId(SafeAccessTokenHandle token)
    {
        using Buffer buffer = Query(token, NativeMethods.TokenStatisticsClass);

        // TOKEN_STATISTICS: TokenId (LUID, 8 bytes), AuthenticationId (LUID, 8 bytes), ...
        return buffer.IsEmpty ? null : Marshal.ReadInt64(buffer.Pointer + 8);
    }

    private static Buffer Query(SafeAccessTokenHandle token, int informationClass)
    {
        NativeMethods.GetTokenInformation(token, informationClass, IntPtr.Zero, 0, out int needed);
        if (needed <= 0)
        {
            return default;
        }

        IntPtr memory = Marshal.AllocHGlobal(needed);
        if (!NativeMethods.GetTokenInformation(token, informationClass, memory, needed, out _))
        {
            Marshal.FreeHGlobal(memory);
            return default;
        }

        return new Buffer(memory);
    }

    /// <summary>Unmanaged memory freed on dispose.</summary>
    private readonly struct Buffer(IntPtr pointer) : IDisposable
    {
        public IntPtr Pointer { get; } = pointer;

        public bool IsEmpty => Pointer == IntPtr.Zero;

        public void Dispose()
        {
            if (Pointer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(Pointer);
            }
        }
    }
}

/// <summary>A Windows error as an exception, with its code.</summary>
internal static class Win32Errors
{
    /// <summary>The last error of the calling thread as an exception.</summary>
    public static Win32Exception Last() => new(Marshal.GetLastPInvokeError());
}
