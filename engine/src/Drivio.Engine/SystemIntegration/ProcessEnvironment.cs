using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace Drivio.Engine.Runtime;

/// <summary>The real process environment.</summary>
internal sealed class ProcessEnvironment : IProcessEnvironment
{
    private readonly Lazy<(string? Sid, bool Elevated)> _identity = new(ReadIdentity);

    public int ProcessId => Environment.ProcessId;

    public int SessionId => NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) ? (int)session : 0;

    public string UserName => Environment.UserName;

    public string? UserSid => _identity.Value.Sid;

    public bool IsElevated => _identity.Value.Elevated;

    public string? GetRemotePath(char letter)
    {
        var buffer = new StringBuilder(512);
        int length = buffer.Capacity;
        int result = NativeMethods.WNetGetConnection(char.ToUpperInvariant(letter) + ":", buffer, ref length);
        return result == 0 && buffer.Length > 0 ? buffer.ToString() : null;
    }

    public bool IsProcessAlive(int processId)
    {
        if (processId <= 0)
        {
            return false;
        }

        IntPtr handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            const uint stillActive = 259;
            return NativeMethods.GetExitCodeProcess(handle, out uint code) && code == stillActive;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    public (long WorkingSet, long ManagedMemory, int Threads, int Handles) GetResourceFigures()
    {
        using Process current = Process.GetCurrentProcess();
        return (current.WorkingSet64, GC.GetTotalMemory(false), current.Threads.Count, current.HandleCount);
    }

    private static (string? Sid, bool Elevated) ReadIdentity()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return (identity.User?.Value, principal.IsInRole(WindowsBuiltInRole.Administrator));
    }
}
