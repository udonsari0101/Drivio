using Drivio.Core.Engine;
using Drivio.Engine;

namespace Drivio.Shell.Dispatch;

/// <summary>What the dispatcher needs to know about the drive a pipe belongs to.</summary>
internal interface IShellDrive
{
    /// <summary>The drive.</summary>
    Guid DriveId { get; }

    /// <summary>The engine that owns the drive.</summary>
    IDrivioEngine Engine { get; }

    /// <summary>What the drive offers, as last published; its roots decide which paths lie on the drive.</summary>
    DriveItemCapabilities Capabilities { get; }

    /// <summary>True while the drive has a working connection (connected, or saving its pending uploads).</summary>
    bool IsConnected { get; }

    /// <summary>Asks the engine for what the drive offers now, publishes it and returns it.</summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The capabilities; the last published ones when the engine cannot say.</returns>
    ValueTask<DriveItemCapabilities> RefreshCapabilitiesAsync(CancellationToken cancellationToken);
}

/// <summary>One request being served.</summary>
/// <param name="Drive">The drive of the pipe.</param>
/// <param name="RequestId">The id of the request on its connection.</param>
/// <param name="Progress">Receives the progress of a method that reports progress; <see langword="null"/> otherwise.</param>
internal sealed record ShellCall(IShellDrive Drive, long RequestId, IProgress<ItemOperationProgress>? Progress)
{
    /// <summary>
    /// The item service the shell channel serves: the engine's view of it without the application lock
    /// (<see cref="IShellChannelItems"/>, CR-136), or the item service itself for an engine that has no such view.
    /// </summary>
    public IDriveItemService Items => (Drive.Engine.Items as IShellChannelItems)?.ShellChannelView ?? Drive.Engine.Items;

    /// <summary>The language the caller shows its menus in; set when the request was read.</summary>
    public string? Language { get; set; }

    /// <summary>The process id the caller named; set when the request was read.</summary>
    public int ProcessId { get; set; }

    /// <summary>The Windows session the caller named; set when the request was read.</summary>
    public int SessionId { get; set; }
}
