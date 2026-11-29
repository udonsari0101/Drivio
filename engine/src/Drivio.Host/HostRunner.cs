using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Drivio.Ipc;
using Drivio.Ipc.Server;
using Drivio.Ipc.Transport;

namespace Drivio.Host;

/// <summary>How <see cref="HostRunner"/> runs the engine.</summary>
internal sealed record HostRunOptions
{
    /// <summary>The parsed command line (a run command).</summary>
    public required HostCommandLine CommandLine { get; init; }

    /// <summary>The paths of the user or of the data root given at start.</summary>
    public required IAppPaths Paths { get; init; }

    /// <summary>Whether installed service and shell integrations are disabled.</summary>
    public bool IsPortable { get; init; }

    /// <summary>Where the engine comes from.</summary>
    public required HostEngineFactory EngineFactory { get; init; }

    /// <summary>The test bootstrap the engine comes from, for the log; <see langword="null"/> for the engine of this build.</summary>
    public string? Bootstrap { get; init; }

    /// <summary>The clock.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Whether the process-wide crash handler is installed (not in tests that run the host inside the test process).</summary>
    public bool InstallCrashHandler { get; init; } = true;

    /// <summary>Whether the operating-system stop signals (Ctrl+C, close, shutdown of a console) stop the engine.</summary>
    public bool HandleStopSignals { get; init; } = true;

    /// <summary>Requests a clean stop from outside (tests).</summary>
    public CancellationToken StopToken { get; init; }

    /// <summary>Called with the pipe name once clients are served (tests).</summary>
    public Action<string>? Serving { get; init; }
}

/// <summary>
/// The life of the engine process: single instance per user, session and instance; the log; the crash
/// handler; the engine; the control pipe; the instance record; and the clean stop - by a client's shutdown
/// request, by the engine stopping itself (end of the Windows session), or by a stop signal, in which case
/// the engine is shut down here, waiting for pending uploads (the "saving" state) within the engine's flush
/// allowance.
/// </summary>
internal static class HostRunner
{
    /// <summary>Runs the engine until it stops.</summary>
    /// <param name="options">What to run.</param>
    /// <returns>The exit code (<see cref="ExitCodes"/>).</returns>
    public static async Task<int> RunAsync(HostRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        HostCommandLine commandLine = options.CommandLine;
        string userSid = IpcPipeSecurity.GetCurrentUserSid().Value;
        using HostInstanceGuard guard = HostInstanceGuard.Acquire(userSid, commandLine.Common.Instance);
        if (!guard.IsPrimary)
        {
            return ExitCodes.AlreadyRunning;
        }

        HostLogging logging;
        try
        {
            logging = HostLogging.Open(options.Paths, commandLine.Common.LogLevel);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ExitCodes.Failure;
        }

        using (logging)
        {
            ILogger logger = logging.Factory.CreateLogger("Drivio.Host");
            using CrashHandler? crashHandler = options.InstallCrashHandler ? CrashHandler.Install(options.Paths, logger, logging.Flush) : null;
            HostLog.Starting(
                logger,
                Environment.ProcessId,
                HostConsole.ProductVersion,
                IpcProtocol.Version,
                ControlPipeName.GetCurrentSessionId(),
                commandLine.Common.Instance ?? "default",
                commandLine.ParentProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "nobody");
            if (options.Bootstrap is not null)
            {
                HostLog.TestBootstrap(logger, options.Bootstrap);
            }

            try
            {
                return await ServeAsync(options, logging, logger).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                HostLog.Crashed(logger, exception);
                if (options.InstallCrashHandler)
                {
                    WriteDumpQuietly(options.Paths, logger);
                }

                return ExitCodes.Crashed;
            }
            finally
            {
                logging.Flush();
            }
        }
    }

    private static async Task<int> ServeAsync(HostRunOptions options, HostLogging logging, ILogger logger)
    {
        HostCommandLine commandLine = options.CommandLine;
        IDrivioEngine engine;
        try
        {
            engine = await options.EngineFactory(
                new HostEngineContext(options.Paths, logging.Factory, commandLine, options.TimeProvider, options.IsPortable), options.StopToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            HostLog.EngineCreationFailed(logger, exception);
            return ExitCodes.EngineUnavailable;
        }

        string pipeName = commandLine.Common.PipeName ?? ControlPipeName.ForCurrentUser(commandLine.Common.Instance);
        string recordPath = options.Paths.GetInstanceFile(ProcessRole.Host, commandLine.Common.Instance);
        var server = new EngineServer(engine, new EngineServerOptions
        {
            PipeName = pipeName,
            LoggerFactory = logging.Factory,
            TimeProvider = options.TimeProvider,
            ProductVersion = HostConsole.ProductVersion,
        });

        var engineStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<EngineEventArgs<EngineStatus>> onStatus = (_, e) =>
        {
            if (e.Data.State == EngineReadyState.Stopped)
            {
                engineStopped.TrySetResult();
            }
        };
        EventHandler<AppSettingsChangedEventArgs> onSettings = (_, e) => ApplyLogging(logging, e.Current, logger);
        engine.Lifetime.StatusChanged += onStatus;
        engine.Settings.Changed += onSettings;
        bool recordWritten = false;
        int exitCode = ExitCodes.Success;
        try
        {
            ApplyLogging(logging, engine.Settings.Current, logger);
            try
            {
                server.Start();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                HostLog.PipeFailed(logger, exception);
                return ExitCodes.EngineUnavailable;
            }

            recordWritten = WriteRecord(recordPath, pipeName, engine, commandLine, logger);
            HostLog.Serving(logger, engine.Lifetime.Info?.InstanceId ?? Guid.Empty);
            options.Serving?.Invoke(pipeName);

            using var signals = new StopSignals(options.HandleStopSignals);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(options.StopToken, signals.Token);
            var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = stop.Token.Register(() => stopRequested.TrySetResult());

            Task finished = await Task.WhenAny(server.EngineStopped, engineStopped.Task, stopRequested.Task).ConfigureAwait(false);
            if (finished == server.EngineStopped)
            {
                ShutdownResult result = await server.EngineStopped.ConfigureAwait(false);
                HostLog.Stopped(logger, result.Outcome, result.PendingUploadsLeft, exitCode);
            }
            else if (finished == engineStopped.Task)
            {
                HostLog.Stopping(logger, "the engine stopped by itself");
                await server.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                HostLog.Stopping(logger, "a stop was requested");
                exitCode = await ShutdownEngineAsync(engine, signals.Reason, logger).ConfigureAwait(false);
                await server.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return exitCode;
        }
        finally
        {
            engine.Lifetime.StatusChanged -= onStatus;
            engine.Settings.Changed -= onSettings;
            await server.DisposeAsync().ConfigureAwait(false);
            try
            {
                await engine.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                HostLog.CleanupFailed(logger, "the engine", exception);
            }

            if (recordWritten)
            {
                try
                {
                    HostInstanceRecord.Remove(recordPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    HostLog.CleanupFailed(logger, "the instance record", exception);
                }
            }
        }
    }

    private static async Task<int> ShutdownEngineAsync(IDrivioEngine engine, ShutdownReason reason, ILogger logger)
    {
        var progress = new LogProgress(logger);
        try
        {
            ShutdownResult result = await engine.Lifetime.ShutdownAsync(
                new ShutdownRequest { Reason = reason, PendingUploads = PendingUploadHandling.Wait, Force = true },
                progress,
                CancellationToken.None).ConfigureAwait(false);
            HostLog.Stopped(logger, result.Outcome, result.PendingUploadsLeft, ExitCodes.Success);
            return ExitCodes.Success;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            HostLog.ShutdownFailed(logger, exception);
            return ExitCodes.Failure;
        }
    }

    private static void ApplyLogging(HostLogging logging, AppSettings settings, ILogger logger)
    {
        try
        {
            logging.Apply(settings.Logging);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            HostLog.CleanupFailed(logger, "the logging settings", exception);
        }
    }

    private static bool WriteRecord(string path, string pipeName, IDrivioEngine engine, HostCommandLine commandLine, ILogger logger)
    {
        try
        {
            HostInstanceRecord.Write(path, new InstanceRecord
            {
                Role = ProcessRole.Host,
                ProcessId = Environment.ProcessId,
                SessionId = ControlPipeName.GetCurrentSessionId(),
                StartedUtc = DateTimeOffset.UtcNow,
                ProductVersion = HostConsole.ProductVersion,
                ProtocolVersion = IpcProtocol.Version,
                PipeName = pipeName,
                EngineInstanceId = engine.Lifetime.Info?.InstanceId,
                Instance = commandLine.Common.Instance,
            });
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            HostLog.CleanupFailed(logger, "writing the instance record", exception);
            return false;
        }
    }

    private static void WriteDumpQuietly(IAppPaths paths, ILogger logger)
    {
        try
        {
            string? dump = CrashHandler.WriteDump(paths);
            HostLog.DumpWritten(logger, dump is null ? "none" : Path.GetFileName(dump));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            HostLog.DumpFailed(logger, exception);
        }
    }

    /// <summary>Writes each shutdown step to the log.</summary>
    private sealed class LogProgress(ILogger logger) : IProgress<ShutdownProgress>
    {
        public void Report(ShutdownProgress value) =>
            HostLog.ShutdownStep(logger, value.Stage, value.DrivesRemaining, value.PendingUploads, value.PendingUploadBytes);
    }

    /// <summary>The stop signals of the operating system: interrupt and break (a user exit), close, and shutdown.</summary>
    private sealed class StopSignals : IDisposable
    {
        private readonly CancellationTokenSource _signalled = new();
        private readonly List<PosixSignalRegistration> _registrations = [];

        public StopSignals(bool enabled)
        {
            if (!enabled)
            {
                return;
            }

            foreach (PosixSignal signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGHUP, PosixSignal.SIGTERM })
            {
                _registrations.Add(PosixSignalRegistration.Create(signal, OnSignal));
            }
        }

        public CancellationToken Token => _signalled.Token;

        public ShutdownReason Reason { get; private set; } = ShutdownReason.UserExit;

        public void Dispose()
        {
            foreach (PosixSignalRegistration registration in _registrations)
            {
                registration.Dispose();
            }

            _signalled.Dispose();
        }

        private void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            Reason = context.Signal == PosixSignal.SIGTERM ? ShutdownReason.SystemShutdown : ShutdownReason.UserExit;
            try
            {
                _signalled.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Stopping already.
            }
        }
    }
}
