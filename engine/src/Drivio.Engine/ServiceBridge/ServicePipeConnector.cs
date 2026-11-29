using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Drivio.Ipc;

namespace Drivio.Engine.ServiceBridge;

/// <summary>Why a pipe that answered under the service's name was not accepted as the service.</summary>
public sealed class ServiceNotTrustedException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What was found; contains no secret.</param>
    public ServiceNotTrustedException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Opens the service pipe the way a client of the machine-wide service must: with exactly the rights a client
/// needs (read, write, read the security descriptor - never the right to create pipe instances, which the
/// service's descriptor does not grant), identification-level impersonation only (the service may read who
/// the caller is but cannot act as the caller), and a check that the pipe belongs to the operating system or
/// the administrators, so that a pipe of the same name created by an ordinary user is never taken for the
/// service and never receives a secret.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ServicePipeConnector
{
    private const uint FileReadData = 0x0001;
    private const uint FileWriteData = 0x0002;
    private const uint FileReadAttributes = 0x0080;
    private const uint ReadControl = 0x0002_0000;
    private const uint Synchronize = 0x0010_0000;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x4000_0000;
    private const uint SecuritySqosPresent = 0x0010_0000;
    private const uint SecurityIdentification = 1 << 16;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorPipeBusy = 231;
    private const int ErrorSemTimeout = 121;

    /// <summary>The rights the client asks for.</summary>
    internal const uint ClientAccess = FileReadData | FileWriteData | FileReadAttributes | ReadControl | Synchronize;

    /// <summary>Opens the pipe.</summary>
    /// <param name="pipeName">The pipe name without the <c>\\.\pipe\</c> prefix.</param>
    /// <param name="trustedOwners">The security identifiers one of which must own the pipe.</param>
    /// <param name="timeout">How long a busy pipe may keep the client waiting.</param>
    /// <param name="time">The clock.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>The connected stream, or <see langword="null"/> when no such pipe exists (the service is not running).</returns>
    /// <exception cref="ServiceNotTrustedException">The pipe exists but belongs to somebody else, or refuses this user.</exception>
    /// <exception cref="IOException">The pipe could not be opened for another reason.</exception>
    public static async ValueTask<PipeStream?> OpenAsync(
        string pipeName, IReadOnlyCollection<SecurityIdentifier> trustedOwners, TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        string path = IpcProtocol.PipePathPrefix + pipeName;
        long started = time.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafePipeHandle handle = CreateFile(
                path, ClientAccess, 0, IntPtr.Zero, OpenExisting, FileFlagOverlapped | SecuritySqosPresent | SecurityIdentification, IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                return Wrap(handle, trustedOwners);
            }

            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            switch (error)
            {
                case ErrorFileNotFound or ErrorPathNotFound:
                    return null;
                case ErrorAccessDenied:
                    throw new ServiceNotTrustedException("The service pipe refuses this Windows user.");
                case ErrorPipeBusy:
                    TimeSpan left = timeout - time.GetElapsedTime(started);
                    if (left <= TimeSpan.Zero)
                    {
                        throw new IOException("The service pipe stayed busy.", new Win32Exception(error));
                    }

                    // Every instance is serving another client: wait briefly for one to be free, without blocking a pool thread for long.
                    if (!WaitNamedPipe(path, (uint)Math.Clamp((int)left.TotalMilliseconds, 1, 100)))
                    {
                        int waitError = Marshal.GetLastPInvokeError();
                        if (waitError is ErrorFileNotFound or ErrorPathNotFound)
                        {
                            return null;
                        }

                        if (waitError != ErrorSemTimeout)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(20), time, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    continue;
                default:
                    throw new IOException("The service pipe could not be opened.", new Win32Exception(error));
            }
        }
    }

    /// <summary>The owners a pipe of the real service has: the operating system or the administrators group.</summary>
    /// <returns>Local System and the built-in administrators group.</returns>
    public static IReadOnlyList<SecurityIdentifier> DefaultTrustedOwners() =>
    [
        new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
        new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
    ];

    private static PipeStream Wrap(SafePipeHandle handle, IReadOnlyCollection<SecurityIdentifier> trustedOwners)
    {
        NamedPipeClientStream stream;
        try
        {
            stream = new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        try
        {
            IdentityReference? owner = stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            if (owner is not SecurityIdentifier ownerSid || !trustedOwners.Contains(ownerSid))
            {
                throw new ServiceNotTrustedException("The service pipe is not owned by the operating system or the administrators.");
            }

            return stream;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException)
        {
            stream.Dispose();
            throw new ServiceNotTrustedException("The owner of the service pipe cannot be read.");
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipe(string name, uint timeoutMilliseconds);
}
