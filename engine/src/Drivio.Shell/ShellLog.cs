using Microsoft.Extensions.Logging;

namespace Drivio.Shell;

/// <summary>The log messages of the shell channel. No message carries a path, a payload or a secret.</summary>
internal static partial class ShellLog
{
    [LoggerMessage(EventId = 7100, Level = LogLevel.Information, Message = "Shell channel started for drive {DriveId} on pipe {PipeName}.")]
    public static partial void PipeStarted(ILogger logger, Guid driveId, string pipeName);

    [LoggerMessage(EventId = 7101, Level = LogLevel.Information, Message = "Shell channel of drive {DriveId} stopped.")]
    public static partial void PipeStopped(ILogger logger, Guid driveId);

    [LoggerMessage(EventId = 7102, Level = LogLevel.Warning, Message = "Shell channel of drive {DriveId} could not be started.")]
    public static partial void PipeStartFailed(ILogger logger, Guid driveId, Exception exception);

    [LoggerMessage(EventId = 7103, Level = LogLevel.Debug, Message = "The engine could not say what drive {DriveId} offers ({Reason}); the last known capabilities stay published.")]
    public static partial void CapabilitiesUnavailable(ILogger logger, Guid driveId, string reason);

    [LoggerMessage(EventId = 7104, Level = LogLevel.Warning, Message = "The drives could not be read for the shell channel.")]
    public static partial void DriveScanFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7105, Level = LogLevel.Debug, Message = "Shell channel host started.")]
    public static partial void HostStarted(ILogger logger);

    [LoggerMessage(EventId = 7106, Level = LogLevel.Debug, Message = "Shell channel host stopped.")]
    public static partial void HostStopped(ILogger logger);

    [LoggerMessage(EventId = 7110, Level = LogLevel.Debug, Message = "Shell request {Method} of process {ProcessId} on drive {DriveId}: {Outcome}.")]
    public static partial void RequestServed(ILogger logger, Guid driveId, string method, int processId, string outcome);

    [LoggerMessage(EventId = 7111, Level = LogLevel.Information, Message = "Shell request {Method} was refused: {Problem}.")]
    public static partial void RequestRejected(ILogger logger, string method, string problem);

    [LoggerMessage(EventId = 7112, Level = LogLevel.Error, Message = "Shell request {Method} failed in the engine.")]
    public static partial void RequestFailed(ILogger logger, string method, Exception exception);

    [LoggerMessage(EventId = 7113, Level = LogLevel.Information, Message = "A frame on the shell pipe of drive {DriveId} broke the rules ({Status}, {Length} bytes); the connection was closed.")]
    public static partial void FrameRejected(ILogger logger, Guid driveId, string status, int length);

    [LoggerMessage(EventId = 7114, Level = LogLevel.Debug, Message = "A client of the shell pipe of drive {DriveId} stopped reading; its last answers were dropped.")]
    public static partial void WriterStalled(ILogger logger, Guid driveId);

    [LoggerMessage(EventId = 7115, Level = LogLevel.Debug, Message = "A connection to the shell pipe of drive {DriveId} could not be accepted.")]
    public static partial void AcceptFailed(ILogger logger, Guid driveId, Exception exception);

    [LoggerMessage(EventId = 7116, Level = LogLevel.Warning, Message = "The shell pipe of drive {DriveId} can no longer accept connections.")]
    public static partial void PipeLost(ILogger logger, Guid driveId, Exception exception);

    [LoggerMessage(EventId = 7117, Level = LogLevel.Warning, Message = "A connection of the shell pipe of drive {DriveId} ended with an error.")]
    public static partial void ConnectionFailed(ILogger logger, Guid driveId, Exception exception);

    [LoggerMessage(EventId = 7118, Level = LogLevel.Warning, Message = "The observer of shell requests failed.")]
    public static partial void ObserverFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7119, Level = LogLevel.Warning, Message = "Reconciling the shell channel of drive {DriveId} failed.")]
    public static partial void ReconcileFailed(ILogger logger, Guid driveId, Exception exception);
}
