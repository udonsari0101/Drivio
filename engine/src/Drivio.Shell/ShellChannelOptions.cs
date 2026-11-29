using Microsoft.Extensions.Logging;
using Drivio.Ipc;

namespace Drivio.Shell;

/// <summary>How <see cref="ShellChannelHost"/> serves the shell pipes of an engine's drives.</summary>
public sealed record ShellChannelOptions
{
    /// <summary>The largest number of connections one drive's pipe serves at the same time: 32. A further client waits until a connection ends.</summary>
    public const int DefaultMaxConnectionsPerDrive = 32;

    /// <summary>How long a drive's pipe gives running requests to finish when the drive goes away before it cancels them: 5 seconds.</summary>
    public static TimeSpan DefaultStopGrace { get; } = TimeSpan.FromSeconds(5);

    /// <summary>How long the host waits for the engine's answer about a drive's capabilities before it publishes what it knows without it: 2 seconds.</summary>
    public static TimeSpan DefaultCapabilityTimeout { get; } = TimeSpan.FromSeconds(2);

    /// <summary>The logger factory; must not be <see langword="null"/>.</summary>
    public required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>The clock of the progress pace and of the time limits. Default the system clock.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// The marker source to fill with the content of the drives' marker files; <see langword="null"/> for a
    /// new one (<see cref="ShellChannelHost.Markers"/>). Pass the instance that was handed to the volumes
    /// (through <see cref="ShellVolumeFactory"/> or the engine) when the host is created after the engine.
    /// </summary>
    public ShellMarkerSource? Markers { get; init; }

    /// <summary>The pipe name of a drive; <see langword="null"/> for the product's naming rule (<see cref="IpcProtocol.GetShellPipeName"/>).</summary>
    public Func<Guid, string>? PipeNameOf { get; init; }

    /// <summary>The largest number of connections one drive's pipe serves at the same time. Default <see cref="DefaultMaxConnectionsPerDrive"/>.</summary>
    public int MaxConnectionsPerDrive { get; init; } = DefaultMaxConnectionsPerDrive;

    /// <summary>How long a drive's pipe gives running requests to finish when the drive goes away. Default <see cref="DefaultStopGrace"/>.</summary>
    public TimeSpan StopGrace { get; init; } = DefaultStopGrace;

    /// <summary>How long the host waits for the engine's capabilities of a drive. Default <see cref="DefaultCapabilityTimeout"/>.</summary>
    public TimeSpan CapabilityTimeout { get; init; } = DefaultCapabilityTimeout;

    /// <summary>
    /// The security identifiers (text form) of further Windows users who may open the drives' pipes, besides the
    /// user the host runs as; empty (the default) for nobody else. The machine-wide service names the owner of
    /// the public drives it serves here: it runs in session 0 as LocalSystem while the owner's File Explorer
    /// runs in the owner's logon session (CR-132). Each user gets the client rights of
    /// <see cref="Drivio.Ipc.Transport.IpcPipeSecurity.ClientAccessRights"/>; network logons stay denied.
    /// </summary>
    public IReadOnlyList<string> AdditionalPipeUsers { get; init; } = [];

    /// <summary>Receives a record of every request a pipe answered, for diagnostics and tests; <see langword="null"/> for none. Called on arbitrary threads; must not block or throw.</summary>
    public Action<ShellRequestRecord>? RequestObserved { get; init; }
}

/// <summary>A request a drive's shell pipe answered. Carries no path and no payload.</summary>
/// <param name="DriveId">The drive whose pipe answered.</param>
/// <param name="RequestId">The id of the request on its connection.</param>
/// <param name="Method">The method name on the wire.</param>
/// <param name="ProcessId">The process id the caller named; 0 when the request could not be read.</param>
/// <param name="SessionId">The Windows session the caller named; 0 when the request could not be read.</param>
/// <param name="Error">The envelope error of the answer; <see langword="null"/> when the answer carried a payload.</param>
/// <param name="ProgressEvents">The number of progress events sent before the answer.</param>
public sealed record ShellRequestRecord(Guid DriveId, long RequestId, string Method, int ProcessId, int SessionId, IpcErrorCode? Error, int ProgressEvents);
