using Drivio.App.Engine;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;

namespace Drivio.App.Shell;

/// <summary>What the content region of the main window shows. Exactly one state at a time.</summary>
public enum ShellContentState
{
    /// <summary>The engine is being started or reached, or runs its start checks: a busy indicator with the stage.</summary>
    EngineConnecting = 0,

    /// <summary>The engine is unreachable after every attempt, or refused this window: the reason and a retry button.</summary>
    EngineUnavailable = 1,

    /// <summary>Pending uploads are being saved before a disconnect or the exit: note, sizes, progress, and the choices.</summary>
    Saving = 2,

    /// <summary>The application is locked: the lock screen.</summary>
    Locked = 3,

    /// <summary>Nothing can be mounted (the file-system driver is missing, too old or waits for a restart; the configuration cannot be read): the blocker with its remedy.</summary>
    Blocked = 4,

    /// <summary>No drive is defined: the hint with the arrow towards Add.</summary>
    Empty = 5,

    /// <summary>The drive list.</summary>
    DriveList = 6,
}

/// <summary>Everything the choice of the content state depends on.</summary>
internal sealed record ShellSnapshot
{
    /// <summary>Where the session stands with its engine.</summary>
    public EngineConnectionState Connection { get; init; }

    /// <summary>The engine's status.</summary>
    public EngineStatus Status { get; init; } = EngineStatus.Stopped;

    /// <summary>The lock.</summary>
    public AppLockStatus Lock { get; init; } = AppLockStatus.Disabled;

    /// <summary>The saving state.</summary>
    public SaveStatus Save { get; init; } = SaveStatus.Idle;

    /// <summary>The number of drives defined.</summary>
    public int DriveCount { get; init; }

    /// <summary>True when the window was started to show only the saving screen (<c>--saving</c>).</summary>
    public bool SavingScreenOnly { get; init; }
}

/// <summary>Chooses the content state. Pure.</summary>
internal static class ContentStateSelector
{
    /// <summary>The problems that block mounting and have their own blocker screen.</summary>
    private static readonly EngineErrorKind[] DriverProblems =
    [
        EngineErrorKind.DriverNotInstalled,
        EngineErrorKind.DriverVersionUnsupported,
        EngineErrorKind.DriverRebootRequired,
        EngineErrorKind.DriverFailure,
    ];

    /// <summary>Chooses the state.</summary>
    /// <param name="snapshot">The facts.</param>
    /// <returns>
    /// In this order: connecting while there is no attached engine (or it is being started again);
    /// unavailable when it cannot be reached or refused this window; saving while pending uploads are saved
    /// (and for the saving-only start); locked; connecting while the engine runs its start checks; blocked
    /// when the engine is blocked; the empty hint when no drive is defined; otherwise the drive list.
    /// </returns>
    public static ShellContentState Select(ShellSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        switch (snapshot.Connection)
        {
            case EngineConnectionState.Unavailable:
            case EngineConnectionState.Refused:
                return ShellContentState.EngineUnavailable;
            case EngineConnectionState.NotStarted:
            case EngineConnectionState.Connecting:
            case EngineConnectionState.Reconnecting:
                return snapshot.SavingScreenOnly ? ShellContentState.Saving : ShellContentState.EngineConnecting;
        }

        if (snapshot.Save.IsSaving || snapshot.Status.IsSaving || snapshot.SavingScreenOnly)
        {
            return ShellContentState.Saving;
        }

        if (snapshot.Lock.IsLocked)
        {
            return ShellContentState.Locked;
        }

        if (snapshot.Status.State is EngineReadyState.Starting or EngineReadyState.Stopped or EngineReadyState.ShuttingDown)
        {
            return ShellContentState.EngineConnecting;
        }

        if (snapshot.Status.State == EngineReadyState.Blocked)
        {
            return ShellContentState.Blocked;
        }

        return snapshot.DriveCount == 0 ? ShellContentState.Empty : ShellContentState.DriveList;
    }

    /// <summary>The problem a blocked engine shows: the first driver problem, otherwise the first problem.</summary>
    /// <param name="status">The engine's status.</param>
    /// <returns>The problem; <see langword="null"/> when there is none.</returns>
    public static EngineError? GetBlockingProblem(EngineStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.Problems.FirstOrDefault(problem => DriverProblems.Contains(problem.Kind)) ?? status.Problems.FirstOrDefault();
    }

    /// <summary>The driver state a blocking problem stands for, for the blocker's title and remedy.</summary>
    /// <param name="problem">The problem.</param>
    /// <param name="facts">The machine facts.</param>
    /// <returns>The driver state; <see cref="DriverState.Ready"/> when the problem is not about the driver.</returns>
    public static DriverState GetDriverState(EngineError? problem, Drivio.Core.Capabilities.MachineFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return problem?.Kind switch
        {
            EngineErrorKind.DriverNotInstalled => DriverState.NotInstalled,
            EngineErrorKind.DriverVersionUnsupported => DriverState.VersionUnsupported,
            EngineErrorKind.DriverRebootRequired => DriverState.RebootRequired,
            EngineErrorKind.DriverFailure => DriverState.Unusable,
            _ => facts.Driver == DriverState.Ready || problem is not null ? DriverState.Ready : facts.Driver,
        };
    }
}
