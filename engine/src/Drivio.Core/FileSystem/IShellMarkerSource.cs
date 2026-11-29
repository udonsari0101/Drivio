namespace Drivio.Core.FileSystem;

/// <summary>
/// Supplies the content of the marker file through which the Explorer integration recognises a folder of a
/// drive (<see cref="EngineLimits.ShellMarkerFileName"/>). Implemented by the engine, which owns the wire
/// format of the marker and knows what the drive offers right now; handed to the volume when the volume is
/// created, like <see cref="IProcessResolver"/>.
/// </summary>
/// <remarks>
/// <para><b>Why a seam.</b> The volume serves the marker - it is the volume that answers an open of the
/// marker's name in every folder - but it knows neither the record that is written into the file nor what
/// the drive's storage and the application settings allow. The engine knows both. The volume therefore
/// treats the content as opaque bytes.</para>
/// <para><b>What the volume does with it.</b> With <see cref="ShellIntegrationOptions.Enabled"/> on, a
/// lookup or an open of the marker's name in a folder of the drive asks this source. Content means: the
/// name exists there as a hidden, read-only file of that length whose reads return those bytes; it is
/// never listed, never cached, never uploaded, and cannot be created, changed, renamed or deleted
/// (<see cref="VfsStatus.AccessDenied"/>). No content means: the name does not exist
/// (<see cref="VfsStatus.ObjectNameNotFound"/>). The volume asks again for every open, so that a marker
/// appears and disappears without a reconnect.</para>
/// <para><b>Threading.</b> Called on arbitrary threads from inside the volume's request path, possibly
/// concurrently. An implementation answers from memory, never blocks, never calls back into the volume
/// and never throws.</para>
/// </remarks>
public interface IShellMarkerSource
{
    /// <summary>Returns the content of the marker file for one folder of a mounted drive.</summary>
    /// <param name="mount">Where and how the drive is mounted, as the volume learned it in <see cref="IVirtualVolume.OnMountedAsync"/>; never <see langword="null"/>.</param>
    /// <param name="isRootFolder">True when the marker is asked for in the root folder of the drive.</param>
    /// <returns>
    /// The bytes of the file: one JSON object in UTF-8 without a byte-order mark, at most
    /// <see cref="EngineLimits.ShellMarkerMaxBytes"/> bytes. Empty when the drive offers nothing to the
    /// integration right now; the folder then has no marker.
    /// </returns>
    ReadOnlyMemory<byte> GetMarkerContent(VolumeMountInfo mount, bool isRootFolder);
}
