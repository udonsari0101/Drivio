using System.Collections.Concurrent;
using System.Text.Json;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Ipc;
using Drivio.Ipc.Messages;

namespace Drivio.Shell;

/// <summary>
/// The content of the drives' marker files (<see cref="EngineLimits.ShellMarkerFileName"/>): the
/// <see cref="ShellMarker"/> record of the wire contract, written once per drive and change, served from
/// memory to the volumes.
/// </summary>
/// <remarks>
/// <para><b>Who fills it.</b> <see cref="ShellChannelHost"/> publishes a drive when its shell pipe is
/// listening and withdraws it before the pipe closes, so that a folder shows a marker exactly while a pipe
/// answers. The volumes read it through <see cref="IShellMarkerSource"/>; a drive that is not published has
/// no marker in any folder.</para>
/// <para><b>Roots.</b> The record lists the spellings of the drive's root that the engine reported, merged
/// with those the volume learned at its mount (letter root, network name, mount folder), each with a trailing
/// backslash.</para>
/// <para><b>Threading.</b> Thread-safe. <see cref="GetMarkerContent"/> answers from memory, never blocks and
/// never throws; it encodes again only when the drive's record or the mount changed.</para>
/// </remarks>
public sealed class ShellMarkerSource : IShellMarkerSource
{
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    /// <summary>Raised after a drive was published, changed or withdrawn; the argument is the drive. On the caller's thread.</summary>
    public event Action<Guid>? Changed;

    /// <summary>The drives that have a marker now.</summary>
    public IReadOnlyCollection<Guid> PublishedDrives => [.. _entries.Keys];

    /// <summary>Publishes, or replaces, the marker of a drive.</summary>
    /// <param name="pipeName">The name of the drive's shell pipe without the pipe prefix; must not be <see langword="null"/> or empty.</param>
    /// <param name="capabilities">What the drive offers; its drive id names the drive. Must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="pipeName"/> is empty or <paramref name="capabilities"/> names no drive.</exception>
    public void Publish(string pipeName, DriveItemCapabilities capabilities)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        ArgumentNullException.ThrowIfNull(capabilities);
        if (capabilities.DriveId == Guid.Empty)
        {
            throw new ArgumentException("The capabilities name no drive.", nameof(capabilities));
        }

        _entries[capabilities.DriveId] = new Entry(pipeName, capabilities);
        Changed?.Invoke(capabilities.DriveId);
    }

    /// <summary>Withdraws the marker of a drive; its folders have none from now on.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>True when the drive had a marker.</returns>
    public bool Withdraw(Guid driveId)
    {
        bool removed = _entries.TryRemove(driveId, out _);
        if (removed)
        {
            Changed?.Invoke(driveId);
        }

        return removed;
    }

    /// <summary>The capabilities a drive's marker carries now.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The capabilities, or <see langword="null"/> when the drive has no marker.</returns>
    public DriveItemCapabilities? GetCapabilities(Guid driveId) =>
        _entries.TryGetValue(driveId, out Entry? entry) ? entry.Capabilities : null;

    /// <inheritdoc />
    public ReadOnlyMemory<byte> GetMarkerContent(VolumeMountInfo mount, bool isRootFolder)
    {
        try
        {
            if (mount is null || !_entries.TryGetValue(mount.DriveId, out Entry? entry))
            {
                return ReadOnlyMemory<byte>.Empty;
            }

            Encoded encoded = entry.Get(mount);
            return isRootFolder ? encoded.Root : encoded.Folder;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            // The contract of the seam: never throw. A marker that cannot be written is no marker.
            return ReadOnlyMemory<byte>.Empty;
        }
    }

    /// <summary>Writes a marker record as the bytes of a marker file.</summary>
    /// <param name="marker">The record; must not be <see langword="null"/>.</param>
    /// <returns>UTF-8 JSON without a byte-order mark; empty when the record is longer than <see cref="EngineLimits.ShellMarkerMaxBytes"/>.</returns>
    public static byte[] Encode(ShellMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(marker, ShellJsonContext.Default.ShellMarker);
        return bytes.Length <= EngineLimits.ShellMarkerMaxBytes ? bytes : [];
    }

    /// <summary>Reads the bytes of a marker file.</summary>
    /// <param name="content">The bytes.</param>
    /// <returns>The record, or <see langword="null"/> when the bytes are empty, too long or not a marker of this protocol.</returns>
    public static ShellMarker? Decode(ReadOnlySpan<byte> content)
    {
        if (content.IsEmpty || content.Length > EngineLimits.ShellMarkerMaxBytes)
        {
            return null;
        }

        try
        {
            ShellMarker? marker = JsonSerializer.Deserialize(content, ShellJsonContext.Default.ShellMarker);
            return marker is not null && string.Equals(marker.Protocol, IpcProtocol.ShellProtocol, StringComparison.Ordinal) ? marker : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The roots of a drive: those of the capabilities and those of the mount, each with a trailing backslash, without duplicates (ignoring case).</summary>
    /// <param name="capabilities">The capabilities.</param>
    /// <param name="mount">The mount; <see langword="null"/> for none.</param>
    /// <returns>The roots.</returns>
    internal static IReadOnlyList<string> MergeRoots(DriveItemCapabilities capabilities, VolumeMountInfo? mount)
    {
        var roots = new List<string>();
        void Add(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            string normalised = root.EndsWith('\\') ? root : root + "\\";
            if (!roots.Exists(existing => string.Equals(existing, normalised, StringComparison.OrdinalIgnoreCase)))
            {
                roots.Add(normalised);
            }
        }

        foreach (string root in capabilities.Roots)
        {
            Add(root);
        }

        Add(mount?.RootPath);
        Add(mount?.UncRootPath);
        return roots;
    }

    private sealed record Encoded(VolumeMountInfo Mount, byte[] Root, byte[] Folder);

    private sealed class Entry(string pipeName, DriveItemCapabilities capabilities)
    {
        private Encoded? _encoded;

        public DriveItemCapabilities Capabilities { get; } = capabilities;

        public Encoded Get(VolumeMountInfo mount)
        {
            Encoded? current = Volatile.Read(ref _encoded);
            if (current is not null && current.Mount == mount)
            {
                return current;
            }

            DriveItemCapabilities withRoots = Capabilities with { Roots = MergeRoots(Capabilities, mount) };
            var marker = new ShellMarker { DriveId = Capabilities.DriveId, PipeName = pipeName, Capabilities = withRoots };
            var created = new Encoded(mount, Encode(marker with { IsRoot = true }), Encode(marker));
            Volatile.Write(ref _encoded, created);
            return created;
        }
    }
}
