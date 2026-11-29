using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;

namespace Drivio.Host;

/// <summary>Log messages of the engine process.</summary>
internal static partial class HostLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Engine process {ProcessId} starting (version {ProductVersion}, protocol {ProtocolVersion}, session {SessionId}, instance {Instance}, started by {ParentProcessId}).")]
    public static partial void Starting(ILogger logger, int processId, string productVersion, int protocolVersion, int sessionId, string instance, string parentProcessId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Engine {InstanceId} created; serving clients.")]
    public static partial void Serving(ILogger logger, Guid instanceId);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "The engine could not be created.")]
    public static partial void EngineCreationFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4, Level = LogLevel.Error, Message = "The control pipe could not be opened.")]
    public static partial void PipeFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Stopping: {Reason}.")]
    public static partial void Stopping(ILogger logger, string reason);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Shutdown step {Stage}: {DrivesRemaining} drives, {PendingUploads} pending uploads ({PendingUploadBytes} bytes).")]
    public static partial void ShutdownStep(ILogger logger, ShutdownStage stage, int drivesRemaining, int pendingUploads, long pendingUploadBytes);

    [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "Engine stopped ({Outcome}); {PendingUploadsLeft} uploads left for the next connection. Exit code {ExitCode}.")]
    public static partial void Stopped(ILogger logger, ShutdownOutcome outcome, int pendingUploadsLeft, int exitCode);

    [LoggerMessage(EventId = 8, Level = LogLevel.Critical, Message = "Unhandled exception; the engine process ends.")]
    public static partial void Crashed(ILogger logger, Exception? exception);

    [LoggerMessage(EventId = 9, Level = LogLevel.Critical, Message = "Crash dump: {DumpFile}.")]
    public static partial void DumpWritten(ILogger logger, string dumpFile);

    [LoggerMessage(EventId = 10, Level = LogLevel.Error, Message = "The crash dump could not be written.")]
    public static partial void DumpFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "An exception of a background task was not observed.")]
    public static partial void UnobservedTaskException(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "Releasing {What} failed.")]
    public static partial void CleanupFailed(ILogger logger, string what, Exception exception);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "The engine is created by the test bootstrap {Bootstrap}.")]
    public static partial void TestBootstrap(ILogger logger, string bootstrap);

    [LoggerMessage(EventId = 14, Level = LogLevel.Error, Message = "The engine did not stop cleanly.")]
    public static partial void ShutdownFailed(ILogger logger, Exception exception);
}
