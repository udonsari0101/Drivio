using Microsoft.Extensions.Logging;

namespace Drivio.Ipc.Client;

/// <summary>Log messages of the engine client. No payload is ever logged.</summary>
internal static partial class ClientLog
{
    [LoggerMessage(EventId = 300, Level = LogLevel.Information, Message = "Attached to engine {InstanceId} (version {ProductVersion}, protocol {ProtocolVersion}).")]
    public static partial void Attached(ILogger logger, Guid instanceId, string productVersion, int protocolVersion);

    [LoggerMessage(EventId = 301, Level = LogLevel.Warning, Message = "The connection to the engine was lost ({Reason}; closing reason {ClosingReason}).")]
    public static partial void ChannelLost(ILogger logger, string reason, string closingReason);

    [LoggerMessage(EventId = 302, Level = LogLevel.Information, Message = "The control pipe is absent; starting the engine.")]
    public static partial void StartingHost(ILogger logger);

    [LoggerMessage(EventId = 303, Level = LogLevel.Information, Message = "Engine process {ProcessId} started.")]
    public static partial void HostLaunched(ILogger logger, int processId);

    [LoggerMessage(EventId = 304, Level = LogLevel.Information, Message = "Restoring the connection to the engine, attempt {Attempt} of {Attempts}.")]
    public static partial void Reconnecting(ILogger logger, int attempt, int attempts);

    [LoggerMessage(EventId = 305, Level = LogLevel.Warning, Message = "The connection to the engine could not be restored.")]
    public static partial void ReconnectFailed(ILogger logger);

    [LoggerMessage(EventId = 306, Level = LogLevel.Warning, Message = "A handler of the engine event {EventName} failed.")]
    public static partial void HandlerFailed(ILogger logger, string eventName, Exception exception);

    [LoggerMessage(EventId = 307, Level = LogLevel.Warning, Message = "The engine event {EventName} could not be read and was ignored.")]
    public static partial void EventUnreadable(ILogger logger, string eventName, Exception exception);

    [LoggerMessage(EventId = 308, Level = LogLevel.Warning, Message = "The engine did not answer {Method} within {TimeoutSeconds} s.")]
    public static partial void RequestTimedOut(ILogger logger, string method, double timeoutSeconds);

    [LoggerMessage(EventId = 309, Level = LogLevel.Warning, Message = "No frame from the engine for {Seconds} s; the connection is given up.")]
    public static partial void ConnectionSilent(ILogger logger, long seconds);

    [LoggerMessage(EventId = 310, Level = LogLevel.Warning, Message = "Restoring {What} after a reconnect failed.")]
    public static partial void RestoreFailed(ILogger logger, string what, Exception exception);

    [LoggerMessage(EventId = 311, Level = LogLevel.Debug, Message = "Answering interaction {InteractionId} ({Outcome}).")]
    public static partial void InteractionAnswered(ILogger logger, Guid interactionId, string outcome);

    [LoggerMessage(EventId = 312, Level = LogLevel.Warning, Message = "The answer to interaction {InteractionId} could not be sent.")]
    public static partial void InteractionAnswerFailed(ILogger logger, Guid interactionId, Exception exception);

    [LoggerMessage(EventId = 313, Level = LogLevel.Warning, Message = "The engine refused the hello: {Kind}.")]
    public static partial void HelloRefused(ILogger logger, string kind);

    [LoggerMessage(EventId = 314, Level = LogLevel.Debug, Message = "Reading {What} after attaching failed.")]
    public static partial void PrefetchFailed(ILogger logger, string what, Exception exception);

    [LoggerMessage(EventId = 315, Level = LogLevel.Warning, Message = "The engine ended the connection with {Code}: it could not read a frame of this client.")]
    public static partial void RefusedByEngine(ILogger logger, string code);
}
