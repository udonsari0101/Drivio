using System.Buffers.Binary;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;

namespace Drivio.Ipc;

/// <summary>The channels of the product. Each is a named pipe with its own trust boundary, method table and limits; all share one frame layout and one envelope.</summary>
public enum IpcChannel
{
    /// <summary>User interface (and other clients of the same Windows user) to the per-user engine.</summary>
    Control = 0,

    /// <summary>File-manager integration to the engine, one pipe per connected drive. A later addition.</summary>
    Shell = 1,

    /// <summary>Per-user engine to the optional machine-wide service. A later addition.</summary>
    Service = 2,
}

/// <summary>
/// The constants of the wire protocol: version, protocol names, frame limits, time limits and the pipe
/// naming rule. This assembly is the wire contract only; it contains no pipe code.
/// </summary>
/// <remarks>
/// <para><b>Transport.</b> A named pipe in byte mode, duplex, asynchronous. The control pipe and the shell
/// pipes are created for the current Windows user only: another user cannot open them. The service pipe
/// admits the interactive users of the machine and identifies each caller by the token of its connection.
/// No channel uses a network socket.</para>
/// <para><b>Frame.</b> Every message is one frame: a 4-byte unsigned little-endian length <c>N</c>, followed
/// by <c>N</c> bytes that are one JSON document in UTF-8 without a byte-order mark - the envelope
/// (<see cref="IpcEnvelope"/>). <c>N</c> is at least 2 and at most the channel's frame limit
/// (<see cref="GetMaxFrameBytes"/>). A frame that violates this ends the connection; nothing after it is
/// read. Frames follow each other without padding; there is no other framing, marker or checksum.</para>
/// <para><b>Conversation.</b> The client opens the pipe and sends requests and cancellations; the server
/// sends responses and events. The first frame of a control or service connection is the hello request
/// (<see cref="ControlMethods.Hello"/>, <see cref="ServiceMethods.Hello"/>), which carries the protocol name
/// and version; a server closes a connection that starts otherwise or does not start within
/// <see cref="HandshakeTimeout"/>. Shell connections have no hello: every shell request names its protocol
/// version itself, so that a menu query costs one round trip.</para>
/// <para><b>A refused hello.</b> A hello the server can read but does not accept - a version it does not
/// serve, or one client too many - is answered with a normal response: the payload is the handshake record
/// with its error member set and the server's description filled in, so that the client can say which
/// versions met. The server then sends <see cref="ControlEvents.ChannelClosing"/> and closes the
/// connection. The envelope errors <see cref="IpcErrorCode.VersionMismatch"/> and
/// <see cref="IpcErrorCode.TooManyClients"/> are used only when no handshake record can be produced: the
/// hello names another protocol or its payload cannot be read. One exception to "then closes": after a
/// refusal for the protocol version the server still accepts one request of a method marked
/// <see cref="IpcMethodTraits.AllowedAfterRefusedHello"/> (the shutdown of the engine), answers it, and
/// closes afterwards. Frame, envelope and that request are the same in every protocol version.</para>
/// <para><b>Versioning.</b> One number, <see cref="Version"/>, covers frame, envelope and tables. A server
/// serves the versions from <see cref="OldestCompatibleVersion"/> to <see cref="Version"/>. Receivers ignore
/// members of a payload they do not know and treat missing optional members as their defaults, so that
/// additions do not need a new version.</para>
/// </remarks>
public static class IpcProtocol
{
    /// <summary>The protocol version of this build. Equal to <see cref="EngineContract.ProtocolVersion"/>.</summary>
    public const int Version = EngineContract.ProtocolVersion;

    /// <summary>The oldest protocol version a server of this build serves.</summary>
    public const int OldestCompatibleVersion = EngineContract.OldestCompatibleProtocolVersion;

    /// <summary>The protocol name a client states in the hello of the control channel.</summary>
    public const string ControlProtocol = "drivio.control";

    /// <summary>The protocol name of the shell channel, stated in the drive's marker file.</summary>
    public const string ShellProtocol = "drivio.shell";

    /// <summary>The protocol name a client states in the hello of the service channel.</summary>
    public const string ServiceProtocol = "drivio.service";

    /// <summary>The prefix Windows puts before a pipe name.</summary>
    public const string PipePathPrefix = @"\\.\pipe\";

    /// <summary>The length of the frame header in bytes: 4.</summary>
    public const int FrameHeaderLength = 4;

    /// <summary>The smallest valid frame body: the two bytes of an empty JSON object.</summary>
    public const int MinFrameBytes = 2;

    /// <summary>The largest frame body of the control and service channels: 16 MiB.</summary>
    public const int MaxFrameBytes = 16 * 1024 * 1024;

    /// <summary>
    /// The largest frame body of the shell channel: 4 MiB. Sized for the largest request the item service
    /// accepts - paths of <see cref="IDriveItemService.MaxPathListLength"/> characters in total, each
    /// character at most six bytes in the JSON of this contract (non-ASCII characters are written as
    /// <c>\uXXXX</c>), plus quotes, separators and the envelope - so that a request within that limit never
    /// violates the frame rule. A client refuses a longer path list itself ("too many items") instead of
    /// sending it.
    /// </summary>
    public const int MaxShellFrameBytes = 4 * 1024 * 1024;

    /// <summary>The largest reply to a one-shot shell request (menu, state, capabilities): 64 KiB. A server keeps such replies below it.</summary>
    public const int MaxShellOneShotReplyBytes = 64 * 1024;

    /// <summary>How long the file-manager integration waits for a shell pipe to accept its connection: 300 ms. It adds nothing to a menu when the pipe is missing or does not answer.</summary>
    public const int ShellConnectTimeoutMilliseconds = 300;

    /// <summary>
    /// The shortest distance between two <see cref="ShellEvents.Progress"/> events that only carry running
    /// figures, in milliseconds: 50 (<see cref="IDriveItemService.ProgressMinIntervalMilliseconds"/>). State
    /// changes and item failures are sent at once. The same pace holds for the item progress events of the
    /// control channel.
    /// </summary>
    public const int ShellProgressMinIntervalMilliseconds = IDriveItemService.ProgressMinIntervalMilliseconds;

    /// <summary>
    /// How often a window of the file-manager integration that depends on another window (the version
    /// list of a file, opened from a menu) checks that its owner still exists, in milliseconds: 500. When
    /// the owner is gone the window closes and cancels what it was doing.
    /// </summary>
    public const int ShellOwnerWatchdogMilliseconds = 500;

    /// <summary>
    /// The largest number of clients a control pipe serves at the same time. A further client is told so in
    /// the answer to its hello - an ordinary response whose payload carries the refusal
    /// (<see cref="EngineHandshake.Error"/>, kind <see cref="Drivio.Core.Drives.EngineErrorKind.TooManyClients"/>)
    /// together with the engine's description - and is then disconnected.
    /// </summary>
    public const int MaxControlClients = EngineLimits.DefaultMaxPipeClients;

    /// <summary>How long a client waits for the control pipe to accept its connection before it concludes that no engine is running: 5 seconds.</summary>
    public static TimeSpan ConnectTimeout => TimeSpan.FromSeconds(5);

    /// <summary>How long a server waits for the hello of a new connection, and a client for its answer: 10 seconds.</summary>
    public static TimeSpan HandshakeTimeout => TimeSpan.FromSeconds(10);

    /// <summary>How long a client waits for the response to a request whose method has no time limit of its own and is not long-running: 30 seconds. After that the client sends a cancellation and reports a time-out.</summary>
    public static TimeSpan DefaultRequestTimeout => TimeSpan.FromSeconds(30);

    /// <summary>How often a client pings an idle control connection: every 15 seconds.</summary>
    public static TimeSpan PingInterval => TimeSpan.FromSeconds(15);

    /// <summary>After how long without any frame from the server (three missed pings) a client gives the connection up: 45 seconds.</summary>
    public static TimeSpan ConnectionLostAfter => TimeSpan.FromSeconds(45);

    /// <summary>
    /// The pauses before the attempts of the user interface to start a background engine again after its
    /// control connection dropped without a shutdown: 1, 3 and 10 seconds. After the last failed attempt the
    /// user interface shows "engine unavailable" with a retry button.
    /// </summary>
    public static IReadOnlyList<TimeSpan> EngineRestartDelays { get; } =
        Array.AsReadOnly(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10) });

    /// <summary>The frame limit of a channel.</summary>
    /// <param name="channel">The channel.</param>
    /// <returns><see cref="MaxShellFrameBytes"/> for the shell channel, otherwise <see cref="MaxFrameBytes"/>.</returns>
    public static int GetMaxFrameBytes(IpcChannel channel) =>
        channel == IpcChannel.Shell ? MaxShellFrameBytes : MaxFrameBytes;

    /// <summary>The name of the control pipe of an engine (see <see cref="InstanceNames"/> for the rule).</summary>
    /// <param name="userSid">The security identifier of the Windows user in text form; must not be <see langword="null"/> or empty.</param>
    /// <param name="sessionId">The Windows session id.</param>
    /// <param name="instance">The instance name; <see langword="null"/> for the default instance.</param>
    /// <returns>The pipe name without <see cref="PipePathPrefix"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="userSid"/> is <see langword="null"/> or empty, or contains a backslash.</exception>
    public static string GetControlPipeName(string userSid, int sessionId, string? instance = null) =>
        InstanceNames.GetControlPipeName(userSid, sessionId, instance);

    /// <summary>The name of the shell pipe of a connected drive.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The pipe name without <see cref="PipePathPrefix"/>.</returns>
    public static string GetShellPipeName(Guid driveId) => InstanceNames.GetShellPipeName(driveId);

    /// <summary>The name of the pipe of the optional machine-wide service.</summary>
    /// <returns><see cref="InstanceNames.ServicePipe"/>.</returns>
    public static string GetServicePipeName() => InstanceNames.ServicePipe;

    /// <summary>Tells whether a server of this build serves a client that announced the given protocol name and version.</summary>
    /// <param name="channel">The channel the hello arrived on.</param>
    /// <param name="protocol">The protocol name of the hello.</param>
    /// <param name="version">The protocol version of the hello.</param>
    /// <returns><see langword="true"/> when the name is the channel's (ordinal) and the version lies between <see cref="OldestCompatibleVersion"/> and <see cref="Version"/>.</returns>
    public static bool IsCompatible(IpcChannel channel, string? protocol, int version)
    {
        string expected = channel switch
        {
            IpcChannel.Shell => ShellProtocol,
            IpcChannel.Service => ServiceProtocol,
            _ => ControlProtocol,
        };

        return string.Equals(protocol, expected, StringComparison.Ordinal) && EngineContract.IsCompatible(version);
    }
}

/// <summary>What the header of a frame says.</summary>
public enum IpcFrameStatus
{
    /// <summary>The header is valid; the body length is known.</summary>
    Ok = 0,

    /// <summary>Fewer than <see cref="IpcProtocol.FrameHeaderLength"/> bytes were given; read more.</summary>
    Incomplete = 1,

    /// <summary>The announced body is shorter than <see cref="IpcProtocol.MinFrameBytes"/>. The connection is closed.</summary>
    TooSmall = 2,

    /// <summary>The announced body is longer than the channel's frame limit. The connection is closed without reading the body.</summary>
    TooLarge = 3,
}

/// <summary>Reads and writes frame headers. Pure: works on spans, performs no I/O.</summary>
public static class IpcFrame
{
    /// <summary>Writes the header of a frame.</summary>
    /// <param name="destination">At least <see cref="IpcProtocol.FrameHeaderLength"/> bytes.</param>
    /// <param name="bodyLength">The length of the body that follows, in bytes.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is too short.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bodyLength"/> is below <see cref="IpcProtocol.MinFrameBytes"/> or above <see cref="IpcProtocol.MaxFrameBytes"/>.</exception>
    public static void WriteHeader(Span<byte> destination, int bodyLength)
    {
        if (destination.Length < IpcProtocol.FrameHeaderLength)
        {
            throw new ArgumentException("The destination is shorter than a frame header.", nameof(destination));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(bodyLength, IpcProtocol.MinFrameBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bodyLength, IpcProtocol.MaxFrameBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)bodyLength);
    }

    /// <summary>Reads the header of a frame.</summary>
    /// <param name="header">The bytes received so far, starting at the header.</param>
    /// <param name="maxFrameBytes">The frame limit of the channel (<see cref="IpcProtocol.GetMaxFrameBytes"/>).</param>
    /// <param name="bodyLength">The length of the body when the result is <see cref="IpcFrameStatus.Ok"/>; otherwise 0.</param>
    /// <returns>What the header says.</returns>
    public static IpcFrameStatus ReadHeader(ReadOnlySpan<byte> header, int maxFrameBytes, out int bodyLength)
    {
        bodyLength = 0;
        if (header.Length < IpcProtocol.FrameHeaderLength)
        {
            return IpcFrameStatus.Incomplete;
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length < IpcProtocol.MinFrameBytes)
        {
            return IpcFrameStatus.TooSmall;
        }

        if (length > (uint)Math.Max(0, maxFrameBytes))
        {
            return IpcFrameStatus.TooLarge;
        }

        bodyLength = (int)length;
        return IpcFrameStatus.Ok;
    }
}
