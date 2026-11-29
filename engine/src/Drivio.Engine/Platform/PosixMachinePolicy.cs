using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Drivio.Engine.Platform;

internal static class PosixMachinePolicy
{
    public static ProgramDataMachinePolicySource Create(ILogger logger) =>
        new(logger, OperatingSystem.IsMacOS() ? "/private/etc" : "/etc", IsRootWriteOnly, "drivio");

    private static bool IsRootWriteOnly(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return false;
        }

        const UnixFileMode untrustedWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        for (FileSystemInfo? entry = new FileInfo(path); entry is not null;
             entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
        {
            if (entry.LinkTarget is not null || (File.GetUnixFileMode(entry.FullName) & untrustedWrite) != 0
                || !IsRootOwner(entry.FullName))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsRootOwner(string path)
    {
        var command = new ProcessStartInfo("/usr/bin/stat")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        command.ArgumentList.Add(OperatingSystem.IsMacOS() ? "-f" : "-c");
        command.ArgumentList.Add("%u");
        command.ArgumentList.Add(path);

        using Process? process = Process.Start(command);
        if (process is null)
        {
            return false;
        }

        if (!process.WaitForExit(2_000))
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            return false;
        }

        return process.ExitCode == 0 && process.StandardOutput.ReadToEnd().Trim() == "0";
    }
}
