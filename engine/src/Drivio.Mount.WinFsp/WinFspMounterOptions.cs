using Drivio.Core.Hosting;

namespace Drivio.Mount.WinFsp;

/// <summary>Settings of a <see cref="WinFspVolumeMounter"/> that do not belong to a single mount.</summary>
public sealed record WinFspMounterOptions
{
    /// <summary>
    /// The folder of the mount journal: a small file in which the mounter records the letters, folders and
    /// shell registrations it made in the current Windows session, so that the leftovers of a crashed run can
    /// be proven to be this product's own (<see cref="Core.FileSystem.IVolumeMounter.CleanupStaleMountsAsync"/>).
    /// <see langword="null"/> (the default) uses the instance-record folder of the default data root
    /// (<c>%LocalAppData%\Drivio\run</c>, or the folder named by <see cref="AppPathLayout.DataRootEnvironmentVariable"/>);
    /// the engine passes <see cref="IAppPaths.RuntimeDirectory"/>. The file exists only while something is recorded.
    /// </summary>
    public string? JournalDirectory { get; init; }

    /// <summary>When false, no journal is kept and the stale-mount clean-up finds nothing to prove. Default true.</summary>
    public bool UseJournal { get; init; } = true;

    /// <summary>
    /// How often each mount checks that its mount point still exists, to notice a mount that was taken away
    /// (<see cref="Core.FileSystem.IMountedVolume.Dismounted"/>). Default 2 seconds; must be positive.
    /// </summary>
    public TimeSpan MountPointCheckInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a driver probe is reused by mounts and preflights before the driver is asked again. Default 5 seconds.</summary>
    public TimeSpan DriverProbeLifetime { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether the mounter works for the machine-wide service: public drives then mount as network drive letters
    /// and folders for every account and service, and drives can be mounted before anybody signs in. A letter
    /// the service defines lives in the global name space of the machine, so every session sees it; per-user
    /// presentation (drive icon and label in the user's registry) is left to the user's own engine.
    /// <see langword="null"/> (the default) decides from the process: a process of Windows session 0, where
    /// services run, is the service.
    /// </summary>
    public bool? ServiceMode { get; init; }

    /// <summary>The clock of the mounter (watchdog, time limits). Default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Returns the journal folder in force.</summary>
    /// <returns>The folder, or <see langword="null"/> when the journal is off.</returns>
    internal string? ResolveJournalDirectory()
    {
        if (!UseJournal)
            return null;
        if (!string.IsNullOrWhiteSpace(JournalDirectory))
            return Path.GetFullPath(JournalDirectory);

        string? overrideRoot = Environment.GetEnvironmentVariable(AppPathLayout.DataRootEnvironmentVariable);
        string root = !string.IsNullOrWhiteSpace(overrideRoot) && Path.IsPathFullyQualified(overrideRoot)
            ? overrideRoot
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPathLayout.ProductFolderName);
        return Path.Combine(root, AppPathLayout.RuntimeFolderName);
    }
}
