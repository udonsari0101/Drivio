using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc.Server;

/// <summary>A failure a handler reports with a specific envelope error instead of a result.</summary>
internal sealed class IpcFailureException : Exception
{
    public IpcFailureException(IpcError error)
        : base(error.Message)
    {
        Error = error;
    }

    public IpcError Error { get; }
}

/// <summary>Log messages of the server. No payload is ever logged; requests are named by method and id.</summary>
internal static partial class ServerLog
{
    [LoggerMessage(EventId = 200, Level = LogLevel.Information, Message = "Control pipe opened for engine clients (instance pipe {PipeName}).")]
    public static partial void Listening(ILogger logger, string pipeName);

    [LoggerMessage(EventId = 201, Level = LogLevel.Information, Message = "Control pipe closed.")]
    public static partial void Stopped(ILogger logger);

    [LoggerMessage(EventId = 202, Level = LogLevel.Debug, Message = "Connection {ConnectionId} opened.")]
    public static partial void ConnectionOpened(ILogger logger, long connectionId);

    [LoggerMessage(EventId = 203, Level = LogLevel.Information, Message = "Client attached on connection {ConnectionId}: {ClientKind}, process {ProcessId}, protocol {ProtocolVersion}; {ClientCount} attached.")]
    public static partial void ClientAttached(ILogger logger, long connectionId, EngineClientKind clientKind, int processId, int protocolVersion, int clientCount);

    [LoggerMessage(EventId = 204, Level = LogLevel.Warning, Message = "Hello on connection {ConnectionId} refused: {Reason}.")]
    public static partial void HelloRefused(ILogger logger, long connectionId, string reason);

    [LoggerMessage(EventId = 205, Level = LogLevel.Information, Message = "Connection {ConnectionId} closed ({Reason}); {ClientCount} attached.")]
    public static partial void ConnectionClosed(ILogger logger, long connectionId, string reason, int clientCount);

    [LoggerMessage(EventId = 206, Level = LogLevel.Debug, Message = "Request {RequestId} {Method} on connection {ConnectionId} answered in {ElapsedMilliseconds} ms ({Outcome}).")]
    public static partial void RequestServed(ILogger logger, long requestId, string method, long connectionId, long elapsedMilliseconds, string outcome);

    [LoggerMessage(EventId = 207, Level = LogLevel.Error, Message = "Request {RequestId} {Method} on connection {ConnectionId} failed inside the engine.")]
    public static partial void RequestFailed(ILogger logger, long requestId, string method, long connectionId, Exception exception);

    [LoggerMessage(EventId = 208, Level = LogLevel.Warning, Message = "Connection {ConnectionId} violated the protocol: {Problem}.")]
    public static partial void ProtocolViolation(ILogger logger, long connectionId, string problem);

    [LoggerMessage(EventId = 209, Level = LogLevel.Warning, Message = "Connection {ConnectionId} does not read its frames; it is disconnected ({Dropped} activity batches dropped, {Coalesced} events coalesced).")]
    public static partial void ClientTooSlow(ILogger logger, long connectionId, long dropped, long coalesced);

    [LoggerMessage(EventId = 210, Level = LogLevel.Warning, Message = "The event {EventName} could not be encoded and was not sent.")]
    public static partial void EventNotEncoded(ILogger logger, string eventName, Exception exception);

    [LoggerMessage(EventId = 211, Level = LogLevel.Warning, Message = "Accepting a pipe connection failed; retrying.")]
    public static partial void AcceptFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 212, Level = LogLevel.Warning, Message = "Connection {ConnectionId} refused: {OpenConnections} connections are open already.")]
    public static partial void ConnectionRefused(ILogger logger, long connectionId, int openConnections);

    [LoggerMessage(EventId = 213, Level = LogLevel.Warning, Message = "The response to {Method} ({RequestId}) is larger than the frame limit and was replaced by an error.")]
    public static partial void ResponseTooLarge(ILogger logger, string method, long requestId);

    [LoggerMessage(EventId = 214, Level = LogLevel.Warning, Message = "Releasing a resource of connection {ConnectionId} failed.")]
    public static partial void CleanupFailed(ILogger logger, long connectionId, Exception exception);

    [LoggerMessage(EventId = 215, Level = LogLevel.Information, Message = "The engine was shut down through the control pipe ({Outcome}).")]
    public static partial void EngineStopped(ILogger logger, ShutdownOutcome outcome);

    [LoggerMessage(EventId = 216, Level = LogLevel.Debug, Message = "Interaction {InteractionId} handed to connection {ConnectionId}.")]
    public static partial void InteractionRouted(ILogger logger, Guid interactionId, long connectionId);

    [LoggerMessage(EventId = 217, Level = LogLevel.Debug, Message = "Interaction {InteractionId}: no client can carry it out.")]
    public static partial void InteractionUnavailable(ILogger logger, Guid interactionId);

    [LoggerMessage(EventId = 218, Level = LogLevel.Debug, Message = "Connection {ConnectionId} closing with {Reason}.")]
    public static partial void Closing(ILogger logger, long connectionId, ChannelCloseReason reason);

    [LoggerMessage(EventId = 219, Level = LogLevel.Debug, Message = "The engine was told that the client of connection {ConnectionId} has gone.")]
    public static partial void ClientDetached(ILogger logger, long connectionId);

    [LoggerMessage(EventId = 220, Level = LogLevel.Warning, Message = "The engine could not be told that the client of connection {ConnectionId} has gone.")]
    public static partial void DetachFailed(ILogger logger, long connectionId, Exception exception);
}
