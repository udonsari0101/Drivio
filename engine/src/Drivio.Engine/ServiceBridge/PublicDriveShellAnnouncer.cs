using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;

namespace Drivio.Engine.ServiceBridge;

/// <summary>
/// Tells the file manager of the user's own session about public drives the service mounted or unmounted.
/// The service runs in a session without a desktop: its own announcements never reach the user's file
/// manager, so each per-user engine announces the service's drives in its session.
/// </summary>
/// <remarks>Only drives mounted on a letter are announced; the announcement is a hint and never fails.</remarks>
[SupportedOSPlatform("windows")]
public sealed class PublicDriveShellAnnouncer
{
    private const int ShcneDriveAdd = 0x0000_0100;
    private const int ShcneDriveRemoved = 0x0000_0080;
    private const uint ShcnfPathW = 0x0005;
    private const uint ShcnfFlushNoWait = 0x3000;

    private readonly ILogger _logger;
    private readonly Action<bool, string> _notify;
    private readonly Dictionary<Guid, string> _announced = [];
    private readonly object _gate = new();

    /// <summary>Creates the announcer.</summary>
    /// <param name="logger">The logger; must not be <see langword="null"/>.</param>
    public PublicDriveShellAnnouncer(ILogger logger)
        : this(logger, Notify)
    {
    }

    /// <summary>Creates the announcer with another way to reach the shell (tests).</summary>
    /// <param name="logger">The logger.</param>
    /// <param name="notify">Called with true and the drive root for an arrival, with false for a removal.</param>
    internal PublicDriveShellAnnouncer(ILogger logger, Action<bool, string> notify)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(notify);
        _logger = logger;
        _notify = notify;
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

        string? root = change.Drive is { } drive && drive.Status.State == DriveState.Connected
            && drive.Status.Mount is { Letter: not null } mount ? mount.RootPath : null;
        string? previous;
        lock (_gate)
        {
            _announced.TryGetValue(change.DriveId, out previous);
            if (change.Kind == DriveChangeKind.Removed || root is null)
            {
                _announced.Remove(change.DriveId);
            }
            else
            {
                _announced[change.DriveId] = root;
            }
        }

        if (change.Kind != DriveChangeKind.Removed && root is not null && !string.Equals(previous, root, StringComparison.OrdinalIgnoreCase))
        {
            if (previous is not null)
            {
                Send(false, previous);
            }

            Send(true, root);
        }
        else if ((change.Kind == DriveChangeKind.Removed || root is null) && previous is not null)
        {
            Send(false, previous);
        }
    }

    /// <summary>Forgets every announced drive and announces its removal (the service went away).</summary>
    public void Reset()
    {
        List<string> roots;
        lock (_gate)
        {
            roots = [.. _announced.Values];
            _announced.Clear();
        }

        foreach (string root in roots)
        {
            Send(false, root);
        }
    }

    private static void Notify(bool arrived, string root) =>
        SHChangeNotify(arrived ? ShcneDriveAdd : ShcneDriveRemoved, ShcnfPathW | ShcnfFlushNoWait, root, IntPtr.Zero);

    private void Send(bool arrived, string root)
    {
        try
        {
            _notify(arrived, root);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The file manager could not be told about a public drive.");
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);
}
