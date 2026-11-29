using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging;
using Drivio.Core.Hosting;

namespace Drivio.App.Hosting;

/// <summary>Runs the installed Host's per-user File Explorer maintenance command.</summary>
internal interface IShellMaintenanceRunner
{
    /// <summary>Runs <c>--register-shell</c> without elevation or a visible console window.</summary>
    Task<int> RegisterAsync(string hostPath, CancellationToken cancellationToken);
}

/// <summary>The production subprocess used only when the App and shell DLL are installed together.</summary>
internal sealed class ProcessShellMaintenanceRunner : IShellMaintenanceRunner
{
    public async Task<int> RegisterAsync(string hostPath, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(hostPath)!,
        };
        start.ArgumentList.Add("--register-shell");
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("The shell maintenance Host did not start.");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }
}

/// <summary>
/// Registers shell integration for the current user before the engine reads its machine facts. Development,
/// automation, fake-engine, named-instance and self-test starts never run maintenance commands.
/// </summary>
internal static class AppShellRegistration
{
    private static readonly TimeSpan RegistrationAllowance = TimeSpan.FromSeconds(30);

    public static Task<bool> RegisterIfInstalledAsync(
        StartupPlan plan, string baseDirectory, ILogger logger, CancellationToken cancellationToken) =>
        RegisterIfInstalledAsync(plan, baseDirectory, new ProcessShellMaintenanceRunner(), File.Exists, logger, cancellationToken);

    internal static async Task<bool> RegisterIfInstalledAsync(
        StartupPlan plan, string baseDirectory, IShellMaintenanceRunner runner, Func<string, bool> fileExists,
        ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(fileExists);
        ArgumentNullException.ThrowIfNull(logger);

        if (plan.IsPortable || plan.Engine != EngineSourceKind.Host || plan.IsSelfTest || plan.CommandLine.Automation || plan.Instance is not null)
        {
            return false;
        }

        string hostPath = Path.Combine(baseDirectory, "Drivio.Host.exe");
        string shellPath = Path.Combine(baseDirectory, "shell", "Drivio.ShellExtension.dll");
        if (!fileExists(hostPath) || !fileExists(shellPath))
        {
            return false;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RegistrationAllowance);
            int result = await runner.RegisterAsync(hostPath, timeout.Token).ConfigureAwait(false);
            if (result != ExitCodes.Success)
            {
                logger.LogWarning("The File Explorer maintenance command exited with {ExitCode}.", result);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The File Explorer maintenance command could not complete.");
            return false;
        }
    }
}
