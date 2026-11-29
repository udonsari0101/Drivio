using Drivio.Core.Hosting;

namespace Drivio.App.Shell;

/// <summary>
/// The application-level actions every surface (window, tray, second launch, notices) may ask for. Implemented
/// by <see cref="ShellHost"/>; replaced in tests. Members run on the user-interface thread.
/// </summary>
internal interface IShellHost
{
    /// <summary>Shows the main window in the foreground, at a position computed from the work area under the mouse pointer.</summary>
    void ShowMainWindow();

    /// <summary>Hides the main window to the notification area; the process and the drives keep running.</summary>
    void HideMainWindow();

    /// <summary>Exits the application: asks when drives are in use, shuts the engine down with the saving flush, and ends the process.</summary>
    /// <param name="ask">Whether to ask the user first when drives are connected or uploads are pending.</param>
    /// <returns><see langword="true"/> when the exit goes ahead; <see langword="false"/> when the user or the engine called it off.</returns>
    Task<bool> ExitAsync(bool ask = true);

    /// <summary>Locks the application (when a PIN is set).</summary>
    /// <returns>A task that completes when the lock request ended.</returns>
    Task LockAsync();

    /// <summary>Carries out a command of the command line or of a second launch.</summary>
    /// <param name="command">The command.</param>
    /// <param name="background">True when a plain command came from a launch with the background switch (then the window is not shown).</param>
    /// <returns>The answer for the second launch.</returns>
    Task<ActivationResponse> ExecuteAsync(AppCommand command, bool background);
}

/// <summary>Marks the view model of the drive list, which the drives package supplies.</summary>
internal interface IDriveListContent
{
}

/// <summary>Marks the view model of the lock screen, which the lock package supplies.</summary>
internal interface ILockScreenContent
{
    /// <summary>Called on the user-interface thread when the lock screen becomes visible, so that it starts fresh (empty PIN box, current message).</summary>
    void OnShown();
}
