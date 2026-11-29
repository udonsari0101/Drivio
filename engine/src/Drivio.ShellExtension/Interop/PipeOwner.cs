namespace Drivio.ShellExtension.Interop;

/// <summary>
/// Checks that a pipe the extension connected to belongs to the current Windows user - or to the local system
/// account, under which the machine-wide service serves the shell pipes of the public drives it runs for their
/// owner (CR-132) - so that a pipe of the same name created by somebody else is never mistaken for the engine.
/// Only the system itself (or an administrator, who controls the machine anyway) can create an object owned by
/// the local system account.
/// </summary>
internal static unsafe class PipeOwner
{
    private const int WinLocalSystemSid = 22;

    private const int SE_KERNEL_OBJECT = 6;
    private const uint OWNER_SECURITY_INFORMATION = 1;
    private const uint TOKEN_QUERY = 0x8;
    private const int TokenUser = 1;
    private const int TokenOwner = 4;

    /// <summary>Tells whether the owner of a handle's object is the user (or the default owner) of this process's token, or the local system account.</summary>
    /// <param name="handle">A handle of a connected pipe.</param>
    /// <returns>True when the owner is one of those.</returns>
    public static bool IsTrustedServer(nint handle)
    {
        if (Win32.GetSecurityInfo(handle, SE_KERNEL_OBJECT, OWNER_SECURITY_INFORMATION, out nint owner, 0, 0, 0, out nint descriptor) != 0)
        {
            return false;
        }

        try
        {
            if (IsLocalSystem(owner))
            {
                return true;
            }

            if (!Win32.OpenProcessToken(Win32.GetCurrentProcess(), TOKEN_QUERY, out nint token))
            {
                return false;
            }

            try
            {
                return Matches(token, TokenUser, owner) || Matches(token, TokenOwner, owner);
            }
            finally
            {
                Win32.CloseHandle(token);
            }
        }
        finally
        {
            Win32.LocalFree(descriptor);
        }
    }

    /// <summary>Tells whether a security identifier is the local system account's.</summary>
    /// <param name="sid">A pointer to a valid security identifier.</param>
    /// <returns>True for the local system account.</returns>
    internal static bool IsLocalSystem(nint sid) => sid != 0 && Win32.IsWellKnownSid(sid, WinLocalSystemSid);

    private static bool Matches(nint token, int informationClass, nint owner)
    {
        byte* buffer = stackalloc byte[256];
        if (!Win32.GetTokenInformation(token, informationClass, buffer, 256, out _))
        {
            return false;
        }

        // TOKEN_USER and TOKEN_OWNER both start with a pointer to the SID.
        nint sid = *(nint*)buffer;
        return sid != 0 && Win32.EqualSid(sid, owner);
    }
}
