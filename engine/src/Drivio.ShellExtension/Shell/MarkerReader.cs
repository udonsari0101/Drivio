using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Drivio.Core.FileSystem;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.ShellExtension.Interop;

namespace Drivio.ShellExtension.Shell;

/// <summary>
/// Recognises folders of the product by their marker file (<see cref="EngineLimits.ShellMarkerFileName"/>):
/// reads at most <see cref="EngineLimits.ShellMarkerMaxBytes"/> bytes and decodes the <see cref="ShellMarker"/>
/// record. A folder without the file, or with content that is not a marker of this protocol, is not one of
/// the product's. No registry lookup is involved.
/// </summary>
/// <remarks>
/// <para><b>Cost.</b> Removable media, optical drives and paths that are not file-system folders are never
/// probed. The read runs with a time limit (<see cref="ProbeTimeout"/>), so that a folder on a slow network
/// share cannot hold Explorer's menu up; a probe that does not finish in time counts as "no marker".</para>
/// <para><b>Cache.</b> Answers - also negative ones - are kept for <see cref="CacheLifetime"/>, because Explorer
/// asks for the same folder several times while it builds one menu.</para>
/// </remarks>
internal static class MarkerReader
{
    /// <summary>How long one probe may take before it counts as "no marker": 250 ms.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>How long an answer is reused: 2 seconds.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(2);

    private const int MaxCacheEntries = 128;
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Replaces the probe (tests); <see langword="null"/> for the file system.</summary>
    internal static Func<string, ShellMarker?>? ProbeOverride { get; set; }

    /// <summary>Reads the marker of a folder.</summary>
    /// <param name="folder">A full path of a folder (with or without trailing backslash).</param>
    /// <returns>The marker, or <see langword="null"/> when the folder is not a folder of the product.</returns>
    public static ShellMarker? Read(string? folder) => Read(folder, refresh: false);

    internal static ShellMarker? Read(string? folder, bool refresh)
    {
        string? normalised = ShellPath.Normalise(folder);
        if (normalised is null)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        if (!refresh && Cache.TryGetValue(normalised, out CacheEntry? cached) && Stopwatch.GetElapsedTime(cached.Timestamp, now) < CacheLifetime)
        {
            return cached.Marker;
        }

        ShellMarker? marker = ProbeOverride is { } probe ? probe(normalised) : ProbeWithTimeout(normalised, refresh ? TimeSpan.FromSeconds(5) : ProbeTimeout);
        if (Cache.Count >= MaxCacheEntries)
        {
            Cache.Clear();
        }

        Cache[normalised] = new CacheEntry(marker, now);
        return marker;
    }

    /// <summary>Forgets every cached answer.</summary>
    public static void Forget() => Cache.Clear();

    /// <summary>Decodes the bytes of a marker file.</summary>
    /// <param name="content">The bytes.</param>
    /// <returns>The record, or <see langword="null"/> when the bytes are empty, too long, or no marker of this protocol.</returns>
    public static ShellMarker? Decode(ReadOnlySpan<byte> content)
    {
        if (content.IsEmpty || content.Length > EngineLimits.ShellMarkerMaxBytes)
        {
            return null;
        }

        try
        {
            ShellMarker? marker = JsonSerializer.Deserialize(content, ShellJsonContext.Default.ShellMarker);
            return marker is not null
                && string.Equals(marker.Protocol, IpcProtocol.ShellProtocol, StringComparison.Ordinal)
                && marker.DriveId != Guid.Empty
                && marker.DriveId == marker.Capabilities.DriveId
                && Drivio.Core.Hosting.InstanceNames.IsValidPipeName(marker.PipeName)
                ? marker
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Tells whether a path lies where a marker may be probed: a fixed, RAM or network disk, or a network share.</summary>
    /// <param name="path">A normalised full path.</param>
    /// <returns>False for removable and optical media and for paths without a usable root.</returns>
    internal static bool IsProbeable(string path)
    {
        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        if (root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return !root.StartsWith(@"\\?\", StringComparison.Ordinal) && !root.StartsWith(@"\\.\", StringComparison.Ordinal);
        }

        uint type = Win32.GetDriveType(root.EndsWith('\\') ? root : root + "\\");
        return type is Win32.DRIVE_FIXED or Win32.DRIVE_REMOTE or Win32.DRIVE_RAMDISK;
    }

    private static ShellMarker? ProbeWithTimeout(string folder, TimeSpan timeout)
    {
        if (!IsProbeable(folder))
        {
            return null;
        }

        Task<ShellMarker?> probe = Task.Run(() => ReadFile(folder));
        try
        {
            return probe.Wait(timeout) ? probe.Result : null;
        }
        catch (AggregateException)
        {
            return null;
        }
    }

    private static ShellMarker? ReadFile(string folder)
    {
        string path = Path.Join(folder, EngineLimits.ShellMarkerFileName);
        try
        {
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> buffer = stackalloc byte[EngineLimits.ShellMarkerMaxBytes + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = RandomAccess.Read(handle, buffer[total..], total);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            return Decode(buffer[..total]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed record CacheEntry(ShellMarker? Marker, long Timestamp);
}
