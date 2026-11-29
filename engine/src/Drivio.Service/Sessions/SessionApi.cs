using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Drivio.Service.Interop;
using Drivio.Service.Security;

namespace Drivio.Service.Sessions;

/// <summary>The token of one logon session of a signed-in user, kept open while the service works with it.</summary>
public interface ILogonSessionToken : IDisposable
{
    /// <summary>The logon session (authentication id).</summary>
    long LogonId { get; }

    /// <summary>The token's user (security identifier in text form).</summary>
    string UserSid { get; }

    /// <summary>True for the elevated token of a user who can elevate.</summary>
    bool IsElevated { get; }
}

/// <summary>
/// The Windows functions behind per-session drive letters: the tokens of a Windows session's user (the
/// standard one and its linked elevated one), and the DOS-device namespace of a logon session.
/// </summary>
/// <remarks>
/// Drive letters belong to a logon session; a user who can elevate has two in each Windows session. The
/// service reaches a logon session's namespace by impersonating a token of that logon session.
/// </remarks>
public interface ISessionApi
{
    /// <summary>Returns the tokens of the user signed in to a Windows session: the session's token and, when it has one, its linked token.</summary>
    /// <param name="windowsSessionId">The Windows session.</param>
    /// <returns>The tokens; empty when nobody is signed in there or the tokens cannot be obtained. The caller disposes them.</returns>
    IReadOnlyList<ILogonSessionToken> GetUserTokens(int windowsSessionId);

    /// <summary>Reads where a drive letter leads in a logon session (its own definition, or the machine-wide one it sees).</summary>
    /// <param name="token">A token of the logon session.</param>
    /// <param name="letter">The letter, upper case.</param>
    /// <returns>The target device path, or <see langword="null"/> when the letter is free there.</returns>
    string? QueryDosDevice(ILogonSessionToken token, char letter);

    /// <summary>Defines or removes a drive letter in a logon session.</summary>
    /// <param name="token">A token of the logon session.</param>
    /// <param name="letter">The letter, upper case.</param>
    /// <param name="targetPath">The device path.</param>
    /// <param name="remove">True to remove the definition that leads exactly to <paramref name="targetPath"/>.</param>
    /// <returns>0 on success; otherwise the Win32 error.</returns>
    int DefineDosDevice(ILogonSessionToken token, char letter, string targetPath, bool remove);
}

/// <summary>The real session functions. Needs the rights of the operating system (the service's account).</summary>
public sealed class WindowsSessionApi : ISessionApi
{
    private static readonly object ImpersonationGate = new();

    /// <inheritdoc />
    public IReadOnlyList<ILogonSessionToken> GetUserTokens(int windowsSessionId)
    {
        if (windowsSessionId < 0 || !NativeMethods.WTSQueryUserToken((uint)windowsSessionId, out SafeAccessTokenHandle primary))
        {
            return [];
        }

        var tokens = new List<ILogonSessionToken>(2);
        if (Wrap(primary) is { } first)
        {
            tokens.Add(first);
        }

        if (ReadLinkedToken(primary) is { } linked && Wrap(linked) is { } second)
        {
            tokens.Add(second);
        }

        return tokens;
    }

    /// <inheritdoc />
    public string? QueryDosDevice(ILogonSessionToken token, char letter)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Impersonated((SessionToken)token, () =>
        {
            char[] buffer = new char[1024];
            uint length = NativeMethods.QueryDosDevice(letter + ":", buffer, (uint)buffer.Length);
            if (length == 0)
            {
                return null;
            }

            int end = Array.IndexOf(buffer, '\0');
            return new string(buffer, 0, end < 0 ? (int)length : end);
        });
    }

    /// <inheritdoc />
    public int DefineDosDevice(ILogonSessionToken token, char letter, string targetPath, bool remove)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentException.ThrowIfNullOrEmpty(targetPath);
        uint flags = NativeMethods.DddRawTargetPath | NativeMethods.DddNoBroadcastSystem
            | (remove ? NativeMethods.DddRemoveDefinition | NativeMethods.DddExactMatchOnRemove : 0);
        return Impersonated((SessionToken)token, () =>
            NativeMethods.DefineDosDevice(flags, letter + ":", targetPath) ? NativeMethods.ErrorSuccess : Marshal.GetLastPInvokeError());
    }

    private static T Impersonated<T>(SessionToken token, Func<T> action)
    {
        // Impersonation belongs to the thread: the whole block runs synchronously and is reverted before
        // the thread does anything else.
        lock (ImpersonationGate)
        {
            if (!NativeMethods.ImpersonateLoggedOnUser(token.Handle))
            {
                throw Win32Errors.Last();
            }

            try
            {
                return action();
            }
            finally
            {
                if (!NativeMethods.RevertToSelf())
                {
                    Environment.FailFast("The service could not stop impersonating a logon session.");
                }
            }
        }
    }

    private static SafeAccessTokenHandle? ReadLinkedToken(SafeAccessTokenHandle token)
    {
        int size = IntPtr.Size;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TokenLinkedTokenClass, buffer, size, out _))
            {
                return null;
            }

            IntPtr linked = Marshal.ReadIntPtr(buffer);
            return linked == IntPtr.Zero ? null : new SafeAccessTokenHandle(linked);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static SessionToken? Wrap(SafeAccessTokenHandle handle)
    {
        SecurityIdentifier? user = TokenReader.ReadUser(handle);
        long? logonId = TokenReader.ReadLogonId(handle);
        if (user is null || logonId is null)
        {
            handle.Dispose();
            return null;
        }

        return new SessionToken(handle, logonId.Value, user.Value, TokenReader.ReadInt32(handle, NativeMethods.TokenElevationClass) is > 0);
    }

    private sealed class SessionToken(SafeAccessTokenHandle handle, long logonId, string userSid, bool isElevated) : ILogonSessionToken
    {
        public SafeAccessTokenHandle Handle { get; } = handle;

        public long LogonId { get; } = logonId;

        public string UserSid { get; } = userSid;

        public bool IsElevated { get; } = isElevated;

        public void Dispose() => Handle.Dispose();
    }
}
