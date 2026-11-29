using Drivio.Core.Engine;

namespace Drivio.Engine;

/// <summary>
/// Offered by the item service of this engine (<see cref="IDrivioEngine.Items"/>): the view of it that the
/// file-manager integration's channel serves. The shell channel is not subject to the application lock - its
/// verbs are file operations on a mounted drive, which stays usable to every program while the application is
/// locked - so the view answers every member without the lock check of
/// <see cref="Drivio.Core.Security.GuardedOperation.ItemOperations"/>; everything else (addressing, the
/// drive's capabilities, the storage's answers) is the same as the item service's.
/// </summary>
/// <remarks>
/// Only the host of the shell pipes uses it (<c>Drivio.Shell</c>, in the engine's own process); it is not
/// reachable through the control channel, whose clients keep getting the guarded item service. The view shares
/// the item service's state (the locks it keeps alive), so both see the same items.
/// </remarks>
public interface IShellChannelItems
{
    /// <summary>The item service without the application lock, for the shell channel.</summary>
    IDriveItemService ShellChannelView { get; }
}
