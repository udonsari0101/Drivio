using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Storage;

namespace Drivio.Engine.ServiceBridge;

/// <summary>
/// Tells the file manager of the user's own session about public mounts, removals and capacity changes.
/// The service runs in a session without a desktop: its own announcements never reach the user's file
/// manager, so each per-user engine announces the service's drives in its session.
/// </summary>
/// <remarks>Only drives mounted on a letter are announced; the announcement is a hint and never fails.</remarks>
[SupportedOSPlatform("windows")]
public sealed class PublicDriveShellAnnouncer
{
    private const int ShcneDriveAdd = 0x0000_0100;
    private const int ShcneDriveRemoved = 0x0000_0080;
    private const int ShcneUpdateItem = 0x0000_2000;
    private const uint ShcnfPathW = 0x0005;
    private const uint ShcnfFlushNoWait = 0x3000;

    private readonly ILogger _logger;
    private readonly Action<bool, string> _notify;
    private readonly Action<string> _refresh;
    private readonly Dictionary<Guid, AnnouncedDrive> _announced = [];
    private readonly object _gate = new();

    /// <summary>Creates the announcer.</summary>
    /// <param name="logger">The logger; must not be <see langword="null"/>.</param>
    public PublicDriveShellAnnouncer(ILogger logger)
        : this(logger, Notify, Refresh)
    {
    }

    /// <summary>Creates the announcer with another way to reach the shell (tests).</summary>
    /// <param name="logger">The logger.</param>
    /// <param name="notify">Called with true and the drive root for an arrival, with false for a removal.</param>
    /// <param name="refresh">Called with the drive root when its capacity changes.</param>
    internal PublicDriveShellAnnouncer(ILogger logger, Action<bool, string> notify, Action<string>? refresh = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(notify);
        _logger = logger;
        _notify = notify;
        _refresh = refresh ?? (_ => { });
    }

    /// <summary>Follows one change of the service's drive list.</summary>
    /// <param name="change">The change; must not be <see langword="null"/>.</param>
    public void OnDriveChanged(DriveChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Kind == DriveChangeKind.Reset)
        {
            Reset();
            return;
        }

        AnnouncedDrive? current = change.Kind != DriveChangeKind.Removed
            && change.Drive is { Status: { State: DriveState.Connected, Mount: { Letter: not null } mount } status }
            ? new AnnouncedDrive(mount.RootPath, status.Space)
            : null;
        AnnouncedDrive? previous;
        lock (_gate)
        {
            _announced.TryGetValue(change.DriveId, out previous);
            if (current is null)
            {
                _announced.Remove(change.DriveId);
            }
            else
            {
                _announced[change.DriveId] = current;
            }
        }

        if (!string.Equals(previous?.Root, current?.Root, StringComparison.OrdinalIgnoreCase))
        {
            if (previous is not null)
                Send(() => _notify(false, previous.Root));
            if (current is not null)
                Send(() => _notify(true, current.Root));
        }
        else if (current is not null && current.Capacity != previous?.Capacity)
        {
            Send(() => _refresh(current.Root));
        }
    }

    /// <summary>Forgets every announced drive and announces its removal (the service went away).</summary>
    public void Reset()
    {
        List<string> roots;
        lock (_gate)
        {
            roots = [.. _announced.Values.Select(drive => drive.Root)];
            _announced.Clear();
        }

        foreach (string root in roots)
        {
            Send(() => _notify(false, root));
        }
    }

    private static void Notify(bool arrived, string root) =>
        SHChangeNotify(arrived ? ShcneDriveAdd : ShcneDriveRemoved, ShcnfPathW | ShcnfFlushNoWait, root, IntPtr.Zero);

    private static void Refresh(string root) =>
        SHChangeNotify(ShcneUpdateItem, ShcnfPathW | ShcnfFlushNoWait, root, IntPtr.Zero);

    private void Send(Action notify)
    {
        try
        {
            notify();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The file manager could not be told about a public drive.");
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    private sealed record AnnouncedDrive(string Root, SpaceInfo? Capacity);
}
