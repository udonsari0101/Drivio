namespace Drivio.Core.FileSystem;

/// <summary>
/// Every string key the file-system contracts produce: the texts and titles of notifications, the captions
/// of the actions a notification offers, the messages of mount failures, the texts of file-system statuses,
/// and the descriptions of the built-in behaviour rules.
/// </summary>
/// <remarks>
/// Keys are dot-separated lower-case words of letters and digits. Most of them are derived from an
/// enumeration (the kind's name, split into words) rather than declared as constants; <see cref="All"/>
/// lists them all, for the test that checks the resources of every language. The contracts carry keys
/// only; the user interface owns the texts.
/// </remarks>
public static class FileSystemStringKeys
{
    /// <summary>The suffix that turns the key of a notification's text into the key of its title.</summary>
    public const string TitleSuffix = ".title";

    /// <summary>Every key introduced by the file-system contracts, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = BuildAll();

    /// <summary>The key of the title of a notification: its message key followed by <see cref="TitleSuffix"/>.</summary>
    /// <param name="kind">The kind of notification.</param>
    /// <returns>For example <c>notification.upload.kept.for.retry.title</c>.</returns>
    public static string NotificationTitle(EngineNotificationKind kind) => EngineNotification.GetMessageKey(kind) + TitleSuffix;

    /// <summary>The caption key of the button for one action of a notification.</summary>
    /// <param name="action">A single flag of <see cref="NotificationActions"/>.</param>
    /// <returns>A key of <see cref="Actions"/>; <see langword="null"/> for <see cref="NotificationActions.None"/>, a combination of flags, or an undefined value.</returns>
    public static string? ActionLabel(NotificationActions action) => action switch
    {
        NotificationActions.RetryUpload => Actions.RetryUpload,
        NotificationActions.SaveCopy => Actions.SaveCopy,
        NotificationActions.DiscardUpload => Actions.DiscardUpload,
        NotificationActions.SignIn => Actions.SignIn,
        NotificationActions.OpenCacheSettings => Actions.OpenCacheSettings,
        NotificationActions.OpenFolder => Actions.OpenFolder,
        NotificationActions.ReviewProcessAccess => Actions.ReviewProcessAccess,
        NotificationActions.Reconnect => Actions.Reconnect,
        NotificationActions.FixDriver => Actions.FixDriver,
        _ => null,
    };

    /// <summary>
    /// The names of the placeholders the text of a notification kind may use, in a fixed order: first the
    /// typed members the kind carries (<c>path</c>, <c>process</c>, <c>status</c>), then the keys of
    /// <see cref="EngineNotification.Arguments"/> documented for the kind. The title of a notification uses
    /// no placeholder.
    /// </summary>
    /// <param name="kind">The kind of notification.</param>
    /// <returns>The names; empty for a kind without placeholders. Never <see langword="null"/>.</returns>
    public static IReadOnlyList<string> GetNotificationArguments(EngineNotificationKind kind) => kind switch
    {
        EngineNotificationKind.CacheDiskNearlyFull or EngineNotificationKind.CacheDiskFull => [Arguments.FreeBytes, Arguments.Directory],
        EngineNotificationKind.CacheFailure => [Arguments.Directory],
        EngineNotificationKind.UploadFailed or EngineNotificationKind.UploadKeptForRetry or EngineNotificationKind.UploadDiscarded
            or EngineNotificationKind.DownloadFailed => [Arguments.Path, Arguments.Status, Arguments.SizeBytes],
        EngineNotificationKind.UploadConflictKeptBoth => [Arguments.Path, Arguments.ConflictName],
        EngineNotificationKind.UploadConflictNeedsDecision => [Arguments.Path, Arguments.SizeBytes],
        EngineNotificationKind.PendingUploadsRecovered => [Arguments.Count, Arguments.Bytes],
        EngineNotificationKind.UploadRecovered or EngineNotificationKind.ContentBlockedByStorage
            or EngineNotificationKind.RemoteFileChangedDuringRead or EngineNotificationKind.StorageQuotaExceeded => [Arguments.Path],
        EngineNotificationKind.StorageRateLimited => [Arguments.RetryAfterSeconds],
        EngineNotificationKind.FileTooLargeForStorage => [Arguments.Path, Arguments.LimitBytes],
        EngineNotificationKind.FileLockedByOther => [Arguments.Path, Arguments.Owner],
        EngineNotificationKind.ProcessAccessDenied => [Arguments.Process, Arguments.Path],
        EngineNotificationKind.ListingRefreshOverloaded => [Arguments.Process, Arguments.QueueLength],
        EngineNotificationKind.QuickOperationCompleted =>
            [Arguments.Operation, Arguments.Total, Arguments.Succeeded, Arguments.Failed, Arguments.Skipped],
        EngineNotificationKind.QuickOperationItemFailed or EngineNotificationKind.FileLockFailed
            or EngineNotificationKind.FileLockReleaseFailed => [Arguments.Path, Arguments.Status, Arguments.Operation],
        EngineNotificationKind.VolumeLabelChanged => [Arguments.Label],
        EngineNotificationKind.DriveInUseOnDisconnect => [Arguments.OpenFiles, Arguments.PendingUploads],
        _ => [],
    };

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (EngineNotificationKind kind in Enum.GetValues<EngineNotificationKind>())
        {
            keys.Add(EngineNotification.GetMessageKey(kind));
            keys.Add(NotificationTitle(kind));
        }

        foreach (MountErrorKind kind in Enum.GetValues<MountErrorKind>())
        {
            keys.Add(MountError.GetMessageKey(kind));
        }

        foreach (VfsStatus status in Enum.GetValues<VfsStatus>())
        {
            keys.Add(status.GetMessageKey());
        }

        foreach (FilePolicyRule rule in FilePolicySet.Default.Rules)
        {
            if (rule.DescriptionKey is { } description)
            {
                keys.Add(description);
            }
        }

        foreach (string key in Actions.All.Concat(Policies.All).Concat(Fallbacks.All))
        {
            keys.Add(key);
        }

        return Array.AsReadOnly(keys.ToArray());
    }

    /// <summary>Captions of the buttons a notification offers (<see cref="NotificationActions"/>).</summary>
    public static class Actions
    {
        /// <summary>Button: retry the failed upload.</summary>
        public const string RetryUpload = "notification.action.retry.upload";

        /// <summary>Button: save the data that could not be uploaded to a local file.</summary>
        public const string SaveCopy = "notification.action.save.copy";

        /// <summary>Button: discard the data that could not be uploaded.</summary>
        public const string DiscardUpload = "notification.action.discard.upload";

        /// <summary>Button: sign in to the storage again.</summary>
        public const string SignIn = "notification.action.sign.in";

        /// <summary>Button: open the cache settings.</summary>
        public const string OpenCacheSettings = "notification.action.open.cache.settings";

        /// <summary>Button: open the folder that contains the item.</summary>
        public const string OpenFolder = "notification.action.open.folder";

        /// <summary>Button: review which programs may use the drive.</summary>
        public const string ReviewProcessAccess = "notification.action.review.process.access";

        /// <summary>Button: reconnect the drive.</summary>
        public const string Reconnect = "notification.action.reconnect";

        /// <summary>Button: install or repair the file-system driver.</summary>
        public const string FixDriver = "notification.action.fix.driver";

        internal static IReadOnlyList<string> All { get; } =
        [
            RetryUpload, SaveCopy, DiscardUpload, SignIn, OpenCacheSettings, OpenFolder, ReviewProcessAccess,
            Reconnect, FixDriver,
        ];
    }

    /// <summary>One-line descriptions of the built-in behaviour rules (<see cref="FilePolicySet.Default"/>), for the settings of a drive.</summary>
    public static class Policies
    {
        /// <summary>Rule description: housekeeping files of file managers (desktop.ini, thumbnail databases) stay on this computer.</summary>
        public const string ShellMetadata = "policy.builtin.shell.metadata";

        /// <summary>Rule description: "in use" marker files of office and drawing programs stay on this computer.</summary>
        public const string EditorLockFiles = "policy.builtin.editor.lock.files";

        /// <summary>Rule description: temporary files that editors create while saving stay on this computer.</summary>
        public const string EditorTempFiles = "policy.builtin.editor.temp.files";

        /// <summary>Rule description: the search indexer and the anti-malware service read only what is already on this computer.</summary>
        public const string BackgroundScanners = "policy.builtin.background.scanners";

        internal static IReadOnlyList<string> All { get; } = [ShellMetadata, EditorLockFiles, EditorTempFiles, BackgroundScanners];
    }

    /// <summary>Keys used where an enumeration value has no key of its own.</summary>
    public static class Fallbacks
    {
        /// <summary>Text of a notification whose kind this version does not know.</summary>
        public const string UnknownNotification = "notification.unknown";

        /// <summary>Message of a mount failure whose kind this version does not know.</summary>
        public const string UnknownMountError = "mount.error.unknown";

        /// <summary>Text of a file-system status this version does not know.</summary>
        public const string UnknownStatus = "status.unknown";

        internal static IReadOnlyList<string> All { get; } = [UnknownNotification, UnknownMountError, UnknownStatus];
    }

    /// <summary>The placeholder names of notification texts (keys of <see cref="EngineNotification.Arguments"/>, and the names under which the typed members are offered to a text).</summary>
    public static class Arguments
    {
        /// <summary>The path of the item concerned (<see cref="EngineNotification.Path"/>).</summary>
        public const string Path = "path";

        /// <summary>The program concerned (<see cref="EngineNotification.ProcessName"/>).</summary>
        public const string Process = "process";

        /// <summary>The text of the status behind the notification (<see cref="EngineNotification.Status"/>).</summary>
        public const string Status = "status";

        /// <summary>Free bytes on the cache disk.</summary>
        public const string FreeBytes = "free.bytes";

        /// <summary>The cache folder.</summary>
        public const string Directory = "directory";

        /// <summary>The size of the file concerned, in bytes.</summary>
        public const string SizeBytes = "size.bytes";

        /// <summary>The name under which the local version of a conflicting file was stored.</summary>
        public const string ConflictName = "conflict.name";

        /// <summary>A number of files.</summary>
        public const string Count = "count";

        /// <summary>A number of bytes.</summary>
        public const string Bytes = "bytes";

        /// <summary>Seconds the storage asked to wait.</summary>
        public const string RetryAfterSeconds = "retry.after.seconds";

        /// <summary>The largest size the storage accepts, in bytes.</summary>
        public const string LimitBytes = "limit.bytes";

        /// <summary>Who holds the lock.</summary>
        public const string Owner = "owner";

        /// <summary>The length of the background refresh queue.</summary>
        public const string QueueLength = "queue.length";

        /// <summary>The operation concerned: <c>copy</c>, <c>move</c>, <c>delete</c>, <c>lock</c>, <c>check.out</c>, <c>unlock</c>, <c>check.in</c> or <c>undo.check.out</c>.</summary>
        public const string Operation = "operation";

        /// <summary>Items an operation covered.</summary>
        public const string Total = "total";

        /// <summary>Items processed successfully.</summary>
        public const string Succeeded = "succeeded";

        /// <summary>Items that failed.</summary>
        public const string Failed = "failed";

        /// <summary>Items that were skipped.</summary>
        public const string Skipped = "skipped";

        /// <summary>The new volume label.</summary>
        public const string Label = "label";

        /// <summary>The number of files programs hold open.</summary>
        public const string OpenFiles = "open.files";

        /// <summary>The number of files waiting to be uploaded.</summary>
        public const string PendingUploads = "pending.uploads";
    }
}
