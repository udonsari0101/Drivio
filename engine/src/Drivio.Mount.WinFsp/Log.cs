using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;

namespace Drivio.Mount.WinFsp;

/// <summary>
/// The log messages of the mount layer. Messages at Information level and above carry no item path, no
/// UNC name and no secret; item paths appear only at Debug level and below.
/// </summary>
internal static partial class Log
{
    // ------------------------------------------------------------------ mounter (1000-1099)

    [LoggerMessage(1000, LogLevel.Information, "Drive {DriveId} mounted ({Target}, {Appearance}) in {ElapsedMilliseconds} ms")]
    public static partial void Mounted(ILogger logger, Guid driveId, MountTargetKind target, MountAppearance appearance, long elapsedMilliseconds);

    [LoggerMessage(1001, LogLevel.Warning, "Drive {DriveId} could not be mounted: {Kind} ({Detail})")]
    public static partial void MountFailed(ILogger logger, Guid driveId, MountErrorKind kind, string detail);

    [LoggerMessage(1002, LogLevel.Error, "Mounting drive {DriveId} failed unexpectedly")]
    public static partial void MountCrashed(ILogger logger, Guid driveId, Exception exception);

    [LoggerMessage(1003, LogLevel.Information, "Drive {DriveId} unmounted ({Reason})")]
    public static partial void Unmounted(ILogger logger, Guid driveId, UnmountReason reason);

    [LoggerMessage(1004, LogLevel.Warning, "Drive {DriveId} was dismounted without a request ({Reason})")]
    public static partial void MountLost(ILogger logger, Guid driveId, UnmountReason reason);

    [LoggerMessage(1005, LogLevel.Warning, "The driver did not release drive {DriveId} in time; the unmount completes in the background")]
    public static partial void UnmountTimedOut(ILogger logger, Guid driveId);

    [LoggerMessage(1006, LogLevel.Error, "The driver's mount call did not return after the mount was abandoned")]
    public static partial void MountCallStuck(ILogger logger);

    [LoggerMessage(1007, LogLevel.Information, "A leftover drive letter {Letter}: of an earlier run was removed")]
    public static partial void StaleLetterRemoved(ILogger logger, char letter);

    [LoggerMessage(1008, LogLevel.Warning, "The driver could not be probed")]
    public static partial void DriverProbeFailed(ILogger logger, Exception exception);

    [LoggerMessage(1009, LogLevel.Warning, "The driver's library cannot be used")]
    public static partial void DriverLibraryUnusable(ILogger logger, Exception exception);

    [LoggerMessage(1010, LogLevel.Warning, "The volume did not answer through its mount point in time (last error {Win32Error}); announcing it anyway")]
    public static partial void VolumeNotAnswering(ILogger logger, int win32Error);

    [LoggerMessage(1011, LogLevel.Warning, "The flush before the unmount ended with {Status}")]
    public static partial void FlushBeforeUnmount(ILogger logger, VfsStatus status);

    [LoggerMessage(1012, LogLevel.Warning, "A clean-up step of the mount layer failed")]
    public static partial void DisposeFailed(ILogger logger, Exception exception);

    [LoggerMessage(1013, LogLevel.Error, "The volume threw from its unmounted notification")]
    public static partial void VolumeUnmountCallbackFailed(ILogger logger, Exception exception);

    [LoggerMessage(1014, LogLevel.Error, "A handler of {EventName} threw")]
    public static partial void EventHandlerFailed(ILogger logger, string eventName, Exception exception);

    [LoggerMessage(1015, LogLevel.Information, "{Count} file-manager window(s) on the drive were closed")]
    public static partial void WindowsClosed(ILogger logger, int count);

    [LoggerMessage(1016, LogLevel.Warning, "The mount journal could not be read")]
    public static partial void JournalUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(1017, LogLevel.Warning, "The mount journal could not be written")]
    public static partial void JournalUnwritable(ILogger logger, Exception exception);

    [LoggerMessage(1018, LogLevel.Debug, "Drive {DriveId} is mounted for every session; its icon and label are presented by each user's engine")]
    public static partial void PresentationLeftToUsers(ILogger logger, Guid driveId);

    // ------------------------------------------------------------------ adapter (1100-1199)

    [LoggerMessage(1100, LogLevel.Debug, "The driver unmounted the file system")]
    public static partial void DriverUnmounted(ILogger logger);

    [LoggerMessage(1101, LogLevel.Debug, "The dispatcher stopped (normally: {Normally})")]
    public static partial void DispatcherStopped(ILogger logger, bool normally);

    [LoggerMessage(1102, LogLevel.Warning, "A cancellation callback of a volume call threw")]
    public static partial void CancellationCallbackFailed(ILogger logger, Exception exception);

    [LoggerMessage(1103, LogLevel.Warning, "{Count} deferred request(s) did not finish before the unmount")]
    public static partial void DeferredRequestsDidNotFinish(ILogger logger, int count);

    [LoggerMessage(1104, LogLevel.Error, "A volume handle threw while being disposed")]
    public static partial void HandleDisposeFailed(ILogger logger, Exception exception);

    [LoggerMessage(1105, LogLevel.Information, "The volume label was changed through the file manager")]
    public static partial void VolumeLabelChanged(ILogger logger);

    [LoggerMessage(1106, LogLevel.Error, "The volume returned handle id {HandleId} twice")]
    public static partial void DuplicateHandleId(ILogger logger, long handleId);

    [LoggerMessage(1107, LogLevel.Debug, "Cleanup of descriptor {HandleId} ended with {Status}")]
    public static partial void CleanupFailed(ILogger logger, long handleId, VfsStatus status);

    [LoggerMessage(1108, LogLevel.Warning, "The volume returned an empty listing page without the end mark")]
    public static partial void EmptyPageWithoutEnd(ILogger logger);

    [LoggerMessage(1109, LogLevel.Debug, "A request arrived for descriptor {HandleId}, which is already closed")]
    public static partial void RequestOnClosedDescriptor(ILogger logger, long handleId);

    [LoggerMessage(1110, LogLevel.Debug, "The calling process could not be determined")]
    public static partial void ProcessIdUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(1111, LogLevel.Warning, "A {Operation} request exceeded its limit of {LimitMilliseconds} ms and was answered with a time-out")]
    public static partial void RequestTimedOut(ILogger logger, string operation, long limitMilliseconds);

    [LoggerMessage(1112, LogLevel.Error, "The answer to a deferred request could not be sent")]
    public static partial void DeferredAnswerFailed(ILogger logger, Exception exception);

    [LoggerMessage(1113, LogLevel.Error, "The volume threw from a {Operation} call; answered with {Status}")]
    public static partial void VolumeThrew(ILogger logger, string operation, VfsStatus status, Exception exception);

    [LoggerMessage(1114, LogLevel.Warning, "An advanced volume parameter could not be applied: {Detail}")]
    public static partial void VolumeParametersUnavailable(ILogger logger, string detail);

    [LoggerMessage(1115, LogLevel.Error, "A receiver of change batches threw")]
    public static partial void ChangeObserverFailed(ILogger logger, Exception exception);

    [LoggerMessage(1116, LogLevel.Warning, "A change notification was refused by the driver (0x{Status:X8})")]
    public static partial void ChangeNotificationFailed(ILogger logger, int status);

    [LoggerMessage(1117, LogLevel.Trace, "{Operation} started on thread {ThreadId}")]
    public static partial void RequestStarted(ILogger logger, string operation, int threadId);

    [LoggerMessage(1118, LogLevel.Trace, "{Operation} finished on thread {ThreadId}")]
    public static partial void RequestFinished(ILogger logger, string operation, int threadId);

    // ------------------------------------------------------------------ shell (1200-1299)

    [LoggerMessage(1200, LogLevel.Debug, "The shell windows could not be enumerated")]
    public static partial void ShellWindowsUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(1201, LogLevel.Debug, "The shell windows did not answer in time")]
    public static partial void ShellWindowsTimedOut(ILogger logger);

    [LoggerMessage(1202, LogLevel.Debug, "The device broadcast is taking longer than expected")]
    public static partial void BroadcastSlow(ILogger logger);

    [LoggerMessage(1203, LogLevel.Debug, "The device broadcast failed (error {Win32Error})")]
    public static partial void BroadcastFailed(ILogger logger, int win32Error);

    [LoggerMessage(1204, LogLevel.Warning, "The {What} registration could not be removed")]
    public static partial void RegistrationRemovalFailed(ILogger logger, string what, Exception exception);

    [LoggerMessage(1205, LogLevel.Debug, "The display label cannot be watched: {Detail}")]
    public static partial void LabelWatchFailed(ILogger logger, string detail);
}
