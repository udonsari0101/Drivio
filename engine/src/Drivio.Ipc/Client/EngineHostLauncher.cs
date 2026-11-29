using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Hosting;

namespace Drivio.Ipc.Client;

/// <summary>Starts the background engine process when its control pipe is absent.</summary>
public interface IEngineHostLauncher
{
    /// <summary>Starts the engine process and returns once it was started (not when its pipe is open).</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>A task that completes when the process was started.</returns>
    /// <exception cref="InvalidOperationException">The process could not be started.</exception>
    ValueTask LaunchAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Starts the engine executable with a command line of the hosting contract
/// (<see cref="HostCommandLine.ForApp"/>): without a window, with the same instance and data root as the
/// user interface. A process that ends at once because an engine of the same scope is running already
/// (<see cref="ExitCodes.AlreadyRunning"/>) counts as started: the client then reaches that engine.
/// </summary>
public sealed class ProcessEngineHostLauncher : IEngineHostLauncher
{
    private readonly string _executablePath;
    private readonly HostCommandLine _commandLine;
    private readonly ILogger _logger;

    /// <summary>Creates the launcher.</summary>
    /// <param name="executablePath">The absolute path of the engine executable; must not be <see langword="null"/> or empty.</param>
    /// <param name="commandLine">The command line to start it with; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; <see langword="null"/> for none.</param>
    /// <exception cref="ArgumentException"><paramref name="executablePath"/> is <see langword="null"/>, empty or not absolute.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="commandLine"/> is <see langword="null"/>.</exception>
    public ProcessEngineHostLauncher(string executablePath, HostCommandLine commandLine, ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        ArgumentNullException.ThrowIfNull(commandLine);
        if (!Path.IsPathFullyQualified(executablePath))
        {
            throw new ArgumentException("The path of the engine executable must be absolute.", nameof(executablePath));
        }

        _executablePath = executablePath;
        _commandLine = commandLine;
        _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger("Drivio.Ipc.Client");
    }

    /// <summary>The process started last; <see langword="null"/> before the first start. For diagnostics.</summary>
    public int? LastProcessId { get; private set; }

    /// <inheritdoc />
    public ValueTask LaunchAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(_executablePath)
        {
            // Launch the windowless executable without inheriting the CLI caller's captured stream handles.
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(_executablePath) ?? AppContext.BaseDirectory,
        };
        foreach (string argument in _commandLine.ToArguments())
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using Process process = Process.Start(start)
                ?? throw new InvalidOperationException("The engine process could not be started.");
            LastProcessId = process.Id;
            ClientLog.HostLaunched(_logger, process.Id);
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException("The engine process could not be started.", exception);
        }

        return ValueTask.CompletedTask;
    }
}
