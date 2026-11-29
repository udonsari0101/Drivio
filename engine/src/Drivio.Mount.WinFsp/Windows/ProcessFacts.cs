using System.Diagnostics;
using System.Security.Principal;

namespace Drivio.Mount.WinFsp.Windows;

/// <summary>Facts about the current process that decide what it can mount. Read once.</summary>
internal sealed record ProcessFacts
{
    /// <summary>True when the process token is elevated (member of the administrators group in effect).</summary>
    public required bool IsElevated { get; init; }

    /// <summary>The Windows session the process runs in.</summary>
    public required int SessionId { get; init; }

    /// <summary>The SID text of the user the process runs as.</summary>
    public required string UserSid { get; init; }

    /// <summary>The account name without domain.</summary>
    public required string UserName { get; init; }

    /// <summary>The process id.</summary>
    public required int ProcessId { get; init; }

    /// <summary>When the process started (UTC).</summary>
    public required DateTime StartUtc { get; init; }

    /// <summary>Reads the facts of the current process.</summary>
    /// <returns>The facts.</returns>
    public static ProcessFacts Current()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        using Process process = Process.GetCurrentProcess();
        string name = identity.Name;
        int slash = name.LastIndexOf('\\');
        return new ProcessFacts
        {
            IsElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
            SessionId = process.SessionId,
            UserSid = identity.User?.Value ?? string.Empty,
            UserName = slash >= 0 ? name[(slash + 1)..] : name,
            ProcessId = process.Id,
            StartUtc = process.StartTime.ToUniversalTime(),
        };
    }
}
