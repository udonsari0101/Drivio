using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Drives;
using Drivio.Core.Engine;

namespace Drivio.Ipc.Client;

/// <summary>How an <see cref="EngineClient"/> finds, starts and talks to the engine.</summary>
/// <remarks>Every time limit has the value of the wire contract by default; tests narrow them.</remarks>
public sealed record EngineClientOptions
{
    /// <summary>The control pipe to connect to, without <see cref="IpcProtocol.PipePathPrefix"/>; <see langword="null"/> for the pipe of the current user, session and <see cref="Instance"/> (<see cref="Transport.ControlPipeName.ForCurrentUser"/>).</summary>
    public string? PipeName { get; init; }

    /// <summary>The instance name (<c>--instance</c>); <see langword="null"/> for the default instance. Used for the pipe name when <see cref="PipeName"/> is not given.</summary>
    public string? Instance { get; init; }

    /// <summary>
    /// What the client tells the engine about itself; <see langword="null"/> for a description of this process as
    /// the user interface. Without a <see cref="EngineClientInfo.ClientInstanceId"/> the client object chooses one
    /// when it is created and sends it with every hello, also after a reconnect.
    /// </summary>
    public EngineClientInfo? Client { get; init; }

    /// <summary>The logger factory. Default: no logging.</summary>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    /// <summary>The clock for time limits, pings and back-off. Default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Starts the engine process when its pipe is absent - at the first connection and when a lost
    /// connection is restored; <see langword="null"/> to never start one (the client then only waits for the pipe).
    /// </summary>
    public IEngineHostLauncher? HostLauncher { get; init; }

    /// <summary>How long the client waits for the pipe to accept its connection before it concludes that no engine is running. Default <see cref="IpcProtocol.ConnectTimeout"/>.</summary>
    public TimeSpan ConnectTimeout { get; init; } = IpcProtocol.ConnectTimeout;

    /// <summary>With a <see cref="HostLauncher"/>: how long the pipe may stay absent before the engine is started. Default 500 milliseconds.</summary>
    public TimeSpan AbsentPipeGrace { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a freshly started engine may take to open its pipe. Default 30 seconds.</summary>
    public TimeSpan HostStartTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the client waits for the answer to its hello. Default <see cref="IpcProtocol.HandshakeTimeout"/>.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = IpcProtocol.HandshakeTimeout;

    /// <summary>The time limit of a request whose method has none of its own and is not long-running. Default <see cref="IpcProtocol.DefaultRequestTimeout"/>.</summary>
    public TimeSpan DefaultRequestTimeout { get; init; } = IpcProtocol.DefaultRequestTimeout;

    /// <summary>How long the client keeps waiting for the answer to a request it cancelled before it gives up on it. Default 10 seconds.</summary>
    public TimeSpan CancelGracePeriod { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>After how long without a frame from the engine the client pings. Default <see cref="IpcProtocol.PingInterval"/>.</summary>
    public TimeSpan PingInterval { get; init; } = IpcProtocol.PingInterval;

    /// <summary>After how long without any frame from the engine the client gives the connection up. Default <see cref="IpcProtocol.ConnectionLostAfter"/>.</summary>
    public TimeSpan ConnectionLostAfter { get; init; } = IpcProtocol.ConnectionLostAfter;

    /// <summary>
    /// Whether a connection that dropped without a shutdown of the engine is restored by itself: the client
    /// waits for each pause of <see cref="ReconnectDelays"/>, connects (starting the engine when its pipe is
    /// absent and a <see cref="HostLauncher"/> is given) and attaches again. Default <see langword="true"/>.
    /// </summary>
    public bool AutoReconnect { get; init; } = true;

    /// <summary>The pauses before the attempts to restore a lost connection. Default <see cref="IpcProtocol.EngineRestartDelays"/> (1, 3 and 10 seconds).</summary>
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } = IpcProtocol.EngineRestartDelays;

    /// <summary>
    /// Answers the remote lists of the drive form while the engine cannot be reached (the call would fail with
    /// <see cref="EngineErrorKind.EngineUnavailable"/>); <see langword="null"/> (the default) for none.
    /// </summary>
    public IOfflineDraftQueries? OfflineDraftQueries { get; init; }

    /// <summary>The unsolicited events wanted. Default <see cref="IpcEventTopics.All"/>.</summary>
    public IpcEventTopics Topics { get; init; } = IpcEventTopics.All;

    /// <summary>
    /// Where the engine events are raised. <see langword="null"/> (the default): on the client's event thread
    /// - one thread-pool work item at a time, in the order the engine sent them. Otherwise each event is
    /// posted to this context, in order (a user-interface dispatcher).
    /// </summary>
    public SynchronizationContext? EventContext { get; init; }

    /// <summary>The protocol version the client announces. Always <see cref="IpcProtocol.Version"/> outside tests.</summary>
    internal int ProtocolVersion { get; init; } = IpcProtocol.Version;

    /// <summary>A hook that sees every frame body the client receives; for tests only.</summary>
    internal Transport.FrameTap? ReceivedFrameTap { get; init; }
}

/// <summary>Where an <see cref="EngineClient"/> stands with its engine.</summary>
public enum EngineConnectionState
{
    /// <summary>Attached to a running engine.</summary>
    Connected = 0,

    /// <summary>The connection dropped without a shutdown; the client restores it (and starts the engine again when it is gone). Calls fail with <see cref="EngineErrorKind.EngineUnavailable"/> meanwhile.</summary>
    Reconnecting = 1,

    /// <summary>The connection could not be restored; <see cref="EngineClient.ReconnectAsync"/> tries again. Calls fail with <see cref="EngineErrorKind.EngineUnavailable"/>.</summary>
    Unavailable = 2,

    /// <summary>The engine was shut down (by this or another client); the client does not restore the connection by itself.</summary>
    EngineStopped = 3,

    /// <summary>The client was disposed.</summary>
    Disposed = 4,
}

/// <summary>Data of <see cref="EngineClient.ConnectionStateChanged"/>.</summary>
public sealed class EngineConnectionStateChangedEventArgs : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="previous">The state before.</param>
    /// <param name="current">The state now.</param>
    /// <param name="engineRestarted">True when the client attached to another engine instance than before (it reloads its state).</param>
    /// <param name="error">Why the connection is not available, for <see cref="EngineConnectionState.Reconnecting"/> and <see cref="EngineConnectionState.Unavailable"/>; otherwise <see langword="null"/>.</param>
    public EngineConnectionStateChangedEventArgs(
        EngineConnectionState previous, EngineConnectionState current, bool engineRestarted, EngineError? error)
    {
        Previous = previous;
        Current = current;
        EngineRestarted = engineRestarted;
        Error = error;
    }

    /// <summary>The state before.</summary>
    public EngineConnectionState Previous { get; }

    /// <summary>The state now.</summary>
    public EngineConnectionState Current { get; }

    /// <summary>True when the client attached to another engine instance than before; everything the user interface shows must be read again.</summary>
    public bool EngineRestarted { get; }

    /// <summary>Why the connection is not available; <see langword="null"/> when it is.</summary>
    public EngineError? Error { get; }
}
