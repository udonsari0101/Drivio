using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Engine.Platform;
using Drivio.Ipc.Client;

namespace Drivio.Platform.Posix;

internal static class PosixEngineConnection
{
    internal static string Pipe(AppPaths paths) => "drivio-" + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName + "\n" + Path.TrimEndingDirectorySeparator(paths.DataRoot))))[..32];

    internal static async ValueTask<IDrivioEngine> OpenAsync(string? dataRoot, string host, bool autoMount,
        SynchronizationContext? events, CancellationToken token)
    {
        var paths = PosixUserPaths.Create(dataRoot);
        var options = new EngineClientOptions
        {
            PipeName = Pipe(paths), AutoReconnect = events is not null, EventContext = events,
            HostLauncher = new Launcher(host, paths.DataRoot, autoMount),
            Client = new EngineClientInfo { Kind = events is null ? EngineClientKind.CommandLine : EngineClientKind.Application,
                Name = events is null ? "drivio-cli" : "Drivio", ProcessId = Environment.ProcessId,
                ProductVersion = typeof(PosixEngineConnection).Assembly.GetName().Version!.ToString(), DisplayLanguage = System.Globalization.CultureInfo.CurrentUICulture.Name },
        };
        return await EngineClient.ConnectAsync(options, token);
    }

    private sealed class Launcher(string host, string root, bool autoMount) : IEngineHostLauncher
    {
        public ValueTask LaunchAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(host)) throw new FileNotFoundException("The Drivio CLI engine is missing.", host);
            // A terminal pipeline must reach EOF when its CLI exits, even when a drive stays mounted.
            var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            foreach (string arg in new[] { "-c", "trap '' HUP INT; exec \"$@\" </dev/null >/dev/null 2>&1", "drivio", host, "--data-root", root, autoMount ? "serve-auto" : "serve" })
                start.ArgumentList.Add(arg);
            using var child = Process.Start(start);
            return ValueTask.CompletedTask;
        }
    }
}
