using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drivio.Ipc.Server;

/// <summary>How an <see cref="EngineServer"/> serves the control pipe.</summary>
/// <remarks>Every limit has the value of the wire contract by default; tests narrow them.</remarks>
public sealed record EngineServerOptions
{
    /// <summary>The smallest accepted <see cref="MaxQueuedFrames"/>: 16.</summary>
    public const int MinQueuedFrames = 16;

    /// <summary>
    /// The name of the pipe to serve, without <see cref="IpcProtocol.PipePathPrefix"/>: normally
    /// <see cref="Transport.ControlPipeName.ForCurrentUser"/>, or the name given with <c>--pipe</c>.
    /// </summary>
    public required string PipeName { get; init; }

    /// <summary>The logger factory the server logs through. Default: no logging.</summary>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    /// <summary>The clock for time limits. Default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The largest number of attached clients. Default <see cref="IpcProtocol.MaxControlClients"/>; a further client's hello is refused with <c>TooManyClients</c>.</summary>
    public int MaxClients { get; init; } = IpcProtocol.MaxControlClients;

    /// <summary>How long a new connection may take to send its hello. Default <see cref="IpcProtocol.HandshakeTimeout"/>.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = IpcProtocol.HandshakeTimeout;

    /// <summary>
    /// The longest a client refused for its protocol version may take to send the one request it may still
    /// send (the engine's shutdown) before the connection is closed. Default <see cref="IpcProtocol.HandshakeTimeout"/>.
    /// </summary>
    public TimeSpan RefusedHelloGrace { get; init; } = IpcProtocol.HandshakeTimeout;

    /// <summary>
    /// The capacity of a connection's send queue in frames. Default 1,024. Above a quarter of it, snapshot
    /// events are coalesced per subject and activity batches are dropped; a queue that is still full
    /// disconnects its client (<see cref="Messages.ChannelCloseReason.ClientTooSlow"/>).
    /// </summary>
    public int MaxQueuedFrames { get; init; } = 1024;

    /// <summary>The capacity of a connection's send queue in bytes. Default 64 MiB.</summary>
    public long MaxQueuedBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>The largest number of requests of one connection that run at the same time; a further request is answered with an error at once. Default 128.</summary>
    public int MaxRequestsInFlight { get; init; } = 128;

    /// <summary>How long the server waits for a closing connection to take its last frames (the closing event) before it cuts the pipe. Default 2 seconds.</summary>
    public TimeSpan CloseGrace { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The product version reported in a refusal when the engine cannot describe itself; <see langword="null"/> for the version of this assembly.</summary>
    public string? ProductVersion { get; init; }
}
