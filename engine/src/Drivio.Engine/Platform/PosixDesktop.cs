using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.Runtime;
using Drivio.Engine.Settings;

namespace Drivio.Engine.Platform;

internal sealed class PosixFileManagerLauncher(ILogger<PosixFileManagerLauncher> logger) : IFileManagerLauncher
{
    public async ValueTask<bool> OpenAsync(string path, bool select, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return false;
        }

        bool mac = OperatingSystem.IsMacOS();
        var info = new ProcessStartInfo(mac ? "/usr/bin/open" : "xdg-open") { UseShellExecute = false };
        if (select && mac)
        {
            info.ArgumentList.Add("-R");
        }

        info.ArgumentList.Add(select && !mac ? Path.GetDirectoryName(path) ?? path : path);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using Process? process = Process.Start(info);
            if (process is null)
            {
                return false;
            }

            using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            grace.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                return process.ExitCode == 0;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The file manager is still running; leave it with the user.
                return true;
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            logger.LogDebug("The desktop file opener was unavailable ({Error}).", exception.GetType().Name);
            return false;
        }
    }
}

internal sealed class PosixProcessEnvironment : IProcessEnvironment
{
    public int ProcessId => Environment.ProcessId;
    public int SessionId => 0;
    public string UserName => Environment.UserName;
    public string? UserSid => null;
    public bool IsElevated => UserName == "root";
    public string? GetRemotePath(char letter) => null;

    public bool IsProcessAlive(int processId) => new PosixProcessResolver().Resolve(processId) is not null;

    public (long WorkingSet, long ManagedMemory, int Threads, int Handles) GetResourceFigures()
    {
        using Process process = Process.GetCurrentProcess();
        return (process.WorkingSet64, GC.GetTotalMemory(forceFullCollection: false), process.Threads.Count, 0);
    }
}

internal sealed class PosixProcessResolver : IProcessResolver
{
    public ProcessIdentity? Resolve(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        try
        {
            using Process process = Process.GetProcessById(processId);
            var identity = new ProcessIdentity
            {
                ProcessId = processId,
                ImageName = process.ProcessName,
                StartTime = process.StartTime.ToUniversalTime(),
                ParentProcessId = LinuxParent(processId),
            };
            try
            {
                string? path = process.MainModule?.FileName;
                return identity with { ImagePath = path, ImageName = path is null ? identity.ImageName : Path.GetFileName(path) };
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return identity;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    public IReadOnlyList<ProcessIdentity> GetAncestors(int processId)
    {
        var ancestors = new List<ProcessIdentity>();
        var seen = new HashSet<int> { processId };
        ProcessIdentity? child = Resolve(processId);
        while (child?.ParentProcessId is { } id && seen.Add(id) && ancestors.Count < 32)
        {
            if (Resolve(id) is not { } parent || parent.StartTime > child.StartTime)
            {
                break;
            }

            ancestors.Add(parent);
            child = parent;
        }

        return ancestors;
    }

    private static int? LinuxParent(int processId)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            string stat = File.ReadAllText($"/proc/{processId}/stat");
            int nameEnd = stat.LastIndexOf(')');
            string[] fields = stat[(nameEnd + 1)..].Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
            return nameEnd >= 0 && fields.Length > 1 && int.TryParse(fields[1], out int parent) && parent > 0 ? parent : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal sealed class PosixIdleTimeSource : IIdleTimeSource
{
    public TimeSpan GetIdleTime() => TimeSpan.Zero;
}

internal sealed class PosixDesktopSettings : IAutostartRegistration, ISystemProxyReader, IInstalledBrowserSource
{
    public bool IsSupported => false;
    public AutostartState GetState() => AutostartState.NotRegistered;
    public void SetEnabled(bool enabled) => throw new PlatformNotSupportedException();
    public IReadOnlyList<InstalledBrowser> GetBrowsers() => [];

    public ProxyEndpoint? ReadSystemProxy()
    {
        string? address = Environment.GetEnvironmentVariable("https_proxy")
            ?? Environment.GetEnvironmentVariable("HTTPS_PROXY")
            ?? Environment.GetEnvironmentVariable("http_proxy")
            ?? Environment.GetEnvironmentVariable("HTTP_PROXY");
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? proxy) || proxy.Host.Length == 0
            || proxy.UserInfo.Length != 0 || proxy.Port is < 0 or > ProxyEndpoint.MaxPort)
        {
            return null;
        }

        ProxyKind kind = proxy.Scheme switch
        {
            "http" => ProxyKind.Http,
            "socks5" => ProxyKind.Socks5,
            _ => ProxyKind.None,
        };
        return kind == ProxyKind.None || proxy.Port == 0
            ? null
            : new ProxyEndpoint { Kind = kind, Host = proxy.IdnHost, Port = proxy.Port };
    }
}
